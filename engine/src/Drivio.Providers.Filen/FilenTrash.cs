using System.Globalization;
using System.Runtime.CompilerServices;
using Drivio.Core.Storage;
using Drivio.Providers.Filen.Api;

namespace Drivio.Providers.Filen;

/// <summary>
/// The Filen trash: listed through <c>/v3/dir/content</c> with the special uuid <c>trash</c>, restored item by item
/// to where it was (<c>/v3/file/restore</c>, <c>/v3/dir/restore</c>), purged item by item
/// (<c>…/delete/permanent</c>) and emptied (<c>/v3/trash/empty</c>, which empties the whole account's trash).
/// </summary>
/// <remarks>
/// Trashed items keep the uuid of their parent folder, which is how <see cref="TrashListOptions.OriginalFolder"/>
/// filters (direct children of that folder only: the service does not tell the path of deeper items). The service
/// cannot restore elsewhere or under another name, and offers no "replace" on restore; restoring onto a taken name
/// fails unless <see cref="ConflictPolicy.Rename"/> was asked for, in which case the restored item is renamed.
/// </remarks>
internal sealed class FilenTrash(FilenStorageProvider provider) : ITrashOperations
{
    private const string TrashUuid = "trash";
    private const string TokenPrefix = "filen-trash:1:";

    /// <inheritdoc />
    public TrashActions SupportedActions => TrashActions.List | TrashActions.Restore | TrashActions.DeleteItem | TrashActions.Empty;

    /// <inheritdoc />
    public async IAsyncEnumerable<TrashPage> ListTrashAsync(TrashListOptions? options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        FilenStorageProvider.Connection connection = provider.Enter(cancellationToken);
        options ??= new TrashListOptions();
        string? original = null;
        if (options.OriginalFolder is { } folder)
        {
            original = FilenStorageProvider.RequireFolder(folder, nameof(options));
        }

        int offset = 0;
        if (options.ContinuationToken is { } token
            && !(token.StartsWith(TokenPrefix, StringComparison.Ordinal)
                && int.TryParse(token.AsSpan(TokenPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out offset)))
        {
            throw new StorageException(StorageErrorKind.Conflict, "The trash listing token is not one of this drive.");
        }

        (List<FilenFolder> folders, List<FilenFile> files) = await provider.ReadFolderAsync(connection, TrashUuid, foldersOnly: false, cancellationToken).ConfigureAwait(false);
        var entries = new List<(long Timestamp, string Uuid, TrashEntry Entry)>(folders.Count + files.Count);
        foreach (FilenFolder entry in folders)
        {
            if (original is null || entry.Parent == original)
            {
                entries.Add((entry.Timestamp, entry.Uuid, new TrashEntry
                {
                    Item = FilenEntries.ToItem(entry, isRoot: false, ItemFlags.Trashed),
                    OriginalParentId = string.IsNullOrEmpty(entry.Parent) ? null : FilenHandle.Folder(entry.Parent),
                }));
            }
        }

        foreach (FilenFile entry in files)
        {
            if (original is null || entry.Parent == original)
            {
                entries.Add((entry.Timestamp, entry.Uuid, new TrashEntry
                {
                    Item = FilenEntries.ToItem(entry, ItemFlags.Trashed),
                    OriginalParentId = string.IsNullOrEmpty(entry.Parent) ? null : FilenHandle.Folder(entry.Parent),
                }));
            }
        }

        TrashEntry[] ordered = [.. entries.OrderByDescending(entry => entry.Timestamp).ThenBy(entry => entry.Uuid, StringComparer.Ordinal).Select(entry => entry.Entry)];
        if (offset > ordered.Length)
        {
            throw new StorageException(StorageErrorKind.Conflict, "The trash changed since the listing token was issued.");
        }

        int pageSize = Math.Clamp(options.PageSize ?? FilenStorageProvider.MaxListPageSize, 1, FilenStorageProvider.MaxListPageSize);
        for (int start = offset; start < ordered.Length; start += pageSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int end = Math.Min(start + pageSize, ordered.Length);
            yield return new TrashPage(ordered[start..end], end < ordered.Length ? TokenPrefix + end.ToString(CultureInfo.InvariantCulture) : null);
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> RestoreAsync(ItemId trashedItem, RestoreOptions? options, CancellationToken cancellationToken)
    {
        FilenStorageProvider.Connection connection = provider.Enter(cancellationToken);
        options ??= new RestoreOptions();
        if (options.Parent is not null || options.Name is not null)
        {
            throw StorageException.NotSupported("restoring a Filen item to another folder or under another name");
        }

        if (options.Conflict == ConflictPolicy.Replace)
        {
            throw StorageException.NotSupported("replacing an item while restoring it from the Filen trash");
        }

        (string uuid, bool isFolder) = FilenHandle.Parse(trashedItem, nameof(trashedItem));
        (string parent, string name) = await GetTrashedPlaceAsync(connection, uuid, isFolder, trashedItem, cancellationToken).ConfigureAwait(false);
        FilenStorageProvider.ChildRef? taken = await provider.FindChildAsync(connection, parent, name, cancellationToken).ConfigureAwait(false);
        if (taken is not null && options.Conflict == ConflictPolicy.Fail)
        {
            throw StorageException.AlreadyExists(FilenHandle.Folder(parent), name);
        }

        await provider.Api.PostAsync(
            isFolder ? "/v3/dir/restore" : "/v3/file/restore",
            new UuidRequest(uuid),
            FilenJsonContext.Default.UuidRequest,
            cancellationToken,
            trashedItem).ConfigureAwait(false);

        if (taken is not null)
        {
            string free = await provider.FreeNameAsync(connection, parent, name, cancellationToken).ConfigureAwait(false);
            await provider.RenameAsync(connection, uuid, isFolder, free, cancellationToken).ConfigureAwait(false);
        }

        return await provider.TryGetItemAsync(trashedItem, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(trashedItem);
    }

    /// <inheritdoc />
    public async Task DeleteFromTrashAsync(ItemId trashedItem, CancellationToken cancellationToken)
    {
        provider.Enter(cancellationToken);
        (string uuid, bool isFolder) = FilenHandle.Parse(trashedItem, nameof(trashedItem));
        bool inTrash = isFolder
            ? (await provider.GetFolderInfoAsync(uuid, cancellationToken).ConfigureAwait(false))?.Trash == true
            : (await provider.GetFileInfoAsync(uuid, cancellationToken).ConfigureAwait(false))?.Trash == true;
        if (!inTrash)
        {
            // No longer in the trash (purged, emptied or restored): nothing to do.
            return;
        }

        try
        {
            await provider.DeletePermanentlyAsync(uuid, isFolder, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            // Purged in the meantime.
        }
    }

    /// <inheritdoc />
    public async Task EmptyTrashAsync(CancellationToken cancellationToken)
    {
        provider.Enter(cancellationToken);
        await provider.Api.PostAsync("/v3/trash/empty", new EmptyRequest(), FilenJsonContext.Default.EmptyRequest, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(string Parent, string Name)> GetTrashedPlaceAsync(
        FilenStorageProvider.Connection connection,
        string uuid,
        bool isFolder,
        ItemId item,
        CancellationToken cancellationToken)
    {
        if (isFolder)
        {
            DirInfoResponse? info = await provider.GetFolderInfoAsync(uuid, cancellationToken).ConfigureAwait(false);
            if (info is not { Trash: true } || string.IsNullOrEmpty(info.Parent))
            {
                throw StorageException.NotFound(item);
            }

            FilenFolder folder = FilenEntries.DecryptFolder(info, connection.Keyring)
                ?? throw new StorageException(StorageErrorKind.ContentUnavailable, "The name of a trashed Filen folder cannot be decrypted.") { ItemId = item };
            return (info.Parent, folder.Name);
        }

        FileInfoResponse? fileInfo = await provider.GetFileInfoAsync(uuid, cancellationToken).ConfigureAwait(false);
        if (fileInfo is not { Trash: true } || string.IsNullOrEmpty(fileInfo.Parent))
        {
            throw StorageException.NotFound(item);
        }

        FilenFile file = FilenEntries.DecryptFile(fileInfo, connection.Keyring)
            ?? throw new StorageException(StorageErrorKind.ContentUnavailable, "The metadata of a trashed Filen file cannot be decrypted.") { ItemId = item };
        return (file.Parent, file.Name);
    }
}
