using System.Runtime.CompilerServices;
using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.PCloud;

/// <summary>
/// The account's trash: <c>trash_list</c>, <c>trash_restore</c> and <c>trash_clear</c>. Items keep their ids in
/// the trash, so the handle of a trashed item is the handle it had before. The trash belongs to the whole
/// account (the drive shows the whole account).
/// </summary>
internal sealed class PCloudTrash : ITrashOperations
{
    /// <summary>How deep the original place of a trashed item is searched for the folder filter.</summary>
    private const int MaxAncestorDepth = 64;

    private readonly PCloudStorageProvider _provider;

    public PCloudTrash(PCloudStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public TrashActions SupportedActions =>
        TrashActions.List | TrashActions.Restore | TrashActions.RestoreElsewhere | TrashActions.DeleteItem | TrashActions.Empty;

    /// <inheritdoc />
    public async IAsyncEnumerable<TrashPage> ListTrashAsync(TrashListOptions? options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        PCloudApi api = _provider.Api;
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new TrashListOptions();
        if (options.ContinuationToken is not null)
        {
            throw new StorageException(StorageErrorKind.Conflict, "The continuation token does not belong to this provider.");
        }

        long? filter = options.OriginalFolder is { } folder ? PCloudStorageProvider.FolderId(folder) : null;
        JsonElement answer = await api.CallAsync("trash_list", new PCloudQuery().Add("folderid", PCloudConstants.RootFolderId), cancellationToken).ConfigureAwait(false);
        PCloudEntry trash = PCloudStorageProvider.ReadMetadata(answer, "trash_list", withContents: true);
        int pageSize = Math.Clamp(options.PageSize ?? PCloudConstants.MaxListPageSize, 1, PCloudConstants.MaxListPageSize);
        var ancestry = new Dictionary<long, bool>();
        var page = new List<TrashEntry>();
        bool any = false;
        foreach (PCloudEntry entry in trash.Contents ?? [])
        {
            if (!entry.IsFolder && PCloudConstants.IsSessionFile(entry.Name))
            {
                continue;
            }

            if (filter is { } wanted && !await IsBelowAsync(api, entry.OriginalParentFolderId, wanted, ancestry, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            page.Add(ToEntry(entry));
            if (page.Count == pageSize)
            {
                any = true;
                yield return new TrashPage(page, null);
                page = [];
            }
        }

        if (page.Count > 0 || !any)
        {
            yield return new TrashPage(page, null);
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> RestoreAsync(ItemId trashedItem, RestoreOptions? options, CancellationToken cancellationToken)
    {
        PCloudApi api = _provider.Api;
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new RestoreOptions();
        (bool isFolder, long id) = PCloudStorageProvider.ParseId(trashedItem);
        if (options.Conflict == ConflictPolicy.Replace)
        {
            throw StorageException.NotSupported("restore from the trash over an existing item");
        }

        if (options.Name is { } newName)
        {
            _provider.CheckName(newName);
        }

        long? destination = options.Parent is { } parent ? PCloudStorageProvider.FolderId(parent) : null;
        if (options.Conflict == ConflictPolicy.Fail || options.Name is not null)
        {
            // The service decides itself what happens on a taken name; the rule is checked first.
            PCloudEntry trashed = await FindInTrashAsync(api, isFolder, id, cancellationToken).ConfigureAwait(false)
                ?? throw StorageException.NotFound(trashedItem);
            long target = destination ?? trashed.OriginalParentFolderId ?? PCloudConstants.RootFolderId;
            string name = options.Name ?? trashed.Name;
            if (options.Conflict == ConflictPolicy.Fail)
            {
                try
                {
                    if (await PCloudStorageProvider.FindChildAsync(api, target, name, cancellationToken).ConfigureAwait(false) is not null)
                    {
                        throw StorageException.AlreadyExists(PCloudIds.Folder(target), name);
                    }
                }
                catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound && destination is null)
                {
                    // The original folder is gone: the service restores elsewhere, where the name is checked by the service.
                }
            }
        }

        var query = new PCloudQuery().Add(isFolder ? "folderid" : "fileid", id);
        if (destination is { } restoreTo)
        {
            query.Add("restoreto", restoreTo);
        }

        JsonElement answer = await api.CallAsync("trash_restore", query, cancellationToken, trashedItem).ConfigureAwait(false);
        PCloudEntry restored = PickRestored(answer, isFolder, id);
        if (options.Name is { } rename && !string.Equals(rename, restored.Name, StringComparison.Ordinal))
        {
            string method = isFolder ? "renamefolder" : "renamefile";
            JsonElement renamed = await api.CallAsync(
                method,
                new PCloudQuery().Add(isFolder ? "folderid" : "fileid", restored.Id).Add("toname", rename),
                cancellationToken,
                restored.ItemId).ConfigureAwait(false);
            restored = PCloudStorageProvider.ReadMetadata(renamed, method, withContents: false);
        }

        return restored.ToItem();
    }

    /// <inheritdoc />
    public async Task DeleteFromTrashAsync(ItemId trashedItem, CancellationToken cancellationToken)
    {
        PCloudApi api = _provider.Api;
        cancellationToken.ThrowIfCancellationRequested();
        if (!PCloudIds.TryParse(trashedItem.Value, out bool isFolder, out long id) || (isFolder && id == PCloudConstants.RootFolderId))
        {
            // Not a trashed item of this provider (and never the whole trash): nothing to remove.
            return;
        }

        await PCloudStorageProvider.ClearFromTrashAsync(api, isFolder, id, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task EmptyTrashAsync(CancellationToken cancellationToken)
    {
        PCloudApi api = _provider.Api;
        cancellationToken.ThrowIfCancellationRequested();

        // "If folderid='0', then all data from the Trash will be removed."
        await api.CallAsync("trash_clear", new PCloudQuery().Add("folderid", PCloudConstants.RootFolderId), cancellationToken).ConfigureAwait(false);
    }

    private static TrashEntry ToEntry(PCloudEntry entry) => new()
    {
        Item = (entry with { IsDeleted = true }).ToItem() with { ParentId = null },
        OriginalParentId = entry.OriginalParentFolderId is { } parent ? PCloudIds.Folder(parent) : null,
    };

    private static async Task<PCloudEntry?> FindInTrashAsync(PCloudApi api, bool isFolder, long id, CancellationToken cancellationToken)
    {
        JsonElement answer = await api.CallAsync("trash_list", new PCloudQuery().Add("folderid", PCloudConstants.RootFolderId), cancellationToken).ConfigureAwait(false);
        PCloudEntry trash = PCloudStorageProvider.ReadMetadata(answer, "trash_list", withContents: true);
        foreach (PCloudEntry entry in trash.Contents ?? [])
        {
            if (entry.IsFolder == isFolder && entry.Id == id)
            {
                return entry;
            }
        }

        return null;
    }

    /// <summary>The restored item from an answer that has one metadata object or a list of them.</summary>
    private static PCloudEntry PickRestored(JsonElement answer, bool isFolder, long id)
    {
        if (PCloudJson.Get(answer, "metadata") is { ValueKind: JsonValueKind.Array } list)
        {
            foreach (JsonElement element in list.EnumerateArray())
            {
                if (PCloudEntry.Parse(element) is { } candidate && candidate.IsFolder == isFolder && candidate.Id == id)
                {
                    return candidate;
                }
            }
        }

        return PCloudStorageProvider.ReadMetadata(answer, "trash_restore", withContents: false);
    }

    /// <summary>Whether a folder is the wanted folder or lies below it, walking up through the live folders.</summary>
    private static async Task<bool> IsBelowAsync(PCloudApi api, long? start, long wanted, Dictionary<long, bool> known, CancellationToken cancellationToken)
    {
        if (start is not { } folder)
        {
            return false;
        }

        var path = new List<long>();
        bool result = false;
        for (int depth = 0; depth < MaxAncestorDepth; depth++)
        {
            if (folder == wanted)
            {
                result = true;
                break;
            }

            if (known.TryGetValue(folder, out bool cached))
            {
                result = cached;
                break;
            }

            path.Add(folder);
            if (folder == PCloudConstants.RootFolderId)
            {
                break;
            }

            PCloudEntry entry;
            try
            {
                entry = await PCloudStorageProvider.ListFolderAsync(api, folder, foldersOnly: true, withContents: false, cancellationToken).ConfigureAwait(false);
            }
            catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
            {
                // The original folder is itself deleted: it cannot be attributed further.
                break;
            }

            if (entry.ParentFolderId is not { } parent)
            {
                break;
            }

            folder = parent;
        }

        foreach (long visited in path)
        {
            known[visited] = result;
        }

        return result;
    }
}
