using System.Globalization;
using System.Runtime.CompilerServices;
using Drivio.Core.Storage;

namespace Drivio.Providers.UlozTo;

/// <summary>
/// The service's trash. Documented: a deleted file goes to the trash and a second delete removes it for good;
/// a deleted folder goes there with its files; files and folders come back through their trash-restore calls;
/// the listings filter by status (<c>trash</c>, <c>trash_root</c>) at any depth.
/// </summary>
/// <remarks>
/// The listing shows what was deleted directly (status <c>trash_root</c>: a trashed folder, not every file
/// inside it), below the drive's root or below <see cref="TrashListOptions.OriginalFolder"/>, folders first.
/// The service has no "empty trash" call: emptying purges each entry. Handles of trashed items are the
/// ordinary handles; restoring keeps them.
/// </remarks>
internal sealed class UlozToTrash : ITrashOperations
{
    private readonly UlozToStorageProvider _provider;

    public UlozToTrash(UlozToStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public TrashActions SupportedActions => TrashActions.List | TrashActions.Restore | TrashActions.DeleteItem | TrashActions.Empty;

    /// <inheritdoc />
    public async IAsyncEnumerable<TrashPage> ListTrashAsync(TrashListOptions? options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        UlozToConnection connection = _provider.RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new TrashListOptions();
        string baseSlug = options.OriginalFolder is { } folder ? UlozToStorageProvider.FolderSlug(folder) : connection.RootSlug;
        int pageSize = Math.Clamp(options.PageSize ?? UlozToConstants.MaxFolderPageSize, 1, UlozToConstants.MaxFolderPageSize);
        (bool files, long offset) = ParseToken(options.ContinuationToken);
        bool yielded = false;

        if (!files)
        {
            while (true)
            {
                UlozToFolderPage page = await _provider.ListFoldersAsync(connection, baseSlug, offset, pageSize, "trash_root", -1, null, cancellationToken).ConfigureAwait(false);
                offset += page.Folders.Count;
                bool last = page.Folders.Count == 0 || offset >= page.Total;
                List<TrashEntry> entries = [.. page.Folders.Where(entry => entry.IsTrashed).Select(entry => Entry(connection, entry))];
                if (entries.Count > 0)
                {
                    yielded = true;
                    yield return new TrashPage(entries, last ? "f:0" : "d:" + offset.ToString(CultureInfo.InvariantCulture));
                }

                if (last)
                {
                    break;
                }
            }

            offset = 0;
        }

        while (true)
        {
            UlozToFilePage page = await _provider.ListFilesAsync(connection, baseSlug, offset, pageSize, "trash_root", -1, null, cancellationToken).ConfigureAwait(false);
            offset += page.Files.Count;
            bool last = page.Files.Count == 0 || offset >= page.Total;
            List<TrashEntry> entries = [.. page.Files.Where(entry => entry.IsInTrash && !entry.IsIncomplete).Select(Entry)];
            if (entries.Count > 0)
            {
                yielded = true;
                yield return new TrashPage(entries, last ? null : "f:" + offset.ToString(CultureInfo.InvariantCulture));
            }

            if (last)
            {
                break;
            }
        }

        if (!yielded)
        {
            yield return new TrashPage([], null);
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> RestoreAsync(ItemId trashedItem, RestoreOptions? options, CancellationToken cancellationToken)
    {
        UlozToConnection connection = _provider.RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new RestoreOptions();
        if (options.Parent is not null || options.Name is not null)
        {
            throw StorageException.NotSupported("restoring to another folder or under another name");
        }

        if (options.Conflict == ConflictPolicy.Replace)
        {
            throw StorageException.NotSupported("restoring over an existing item");
        }

        (bool isFolder, string slug) = UlozToStorageProvider.ParseId(trashedItem);
        string name;
        string parent;
        if (isFolder)
        {
            UlozToFolder folder = await _provider.GetFolderAsync(connection, slug, cancellationToken).ConfigureAwait(false) is { Status: "trash" } trashed
                ? trashed
                : throw StorageException.NotFound(trashedItem);
            (name, parent) = (folder.Name, folder.ParentSlug ?? connection.RootSlug);
        }
        else
        {
            UlozToFile file = await _provider.GetFileAsync(connection, slug, cancellationToken).ConfigureAwait(false) is { IsInTrash: true } trashed
                ? trashed
                : throw StorageException.NotFound(trashedItem);
            (name, parent) = (file.Name, file.FolderSlug ?? connection.RootSlug);
        }

        StorageItem? taken;
        try
        {
            taken = await _provider.FindChildAsync(connection, parent, name, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            throw new StorageException(StorageErrorKind.NotFound, "The folder the item was deleted from no longer exists.", exception) { ItemId = trashedItem };
        }

        if (taken is not null && options.Conflict == ConflictPolicy.Fail)
        {
            throw StorageException.AlreadyExists(UlozToIds.Folder(parent), name);
        }

        string path = isFolder
            ? $"v5/{connection.UserPath}/folder/{UlozToApi.Segment(slug)}/trash-restore"
            : $"v5/file/private/trash-restore/file/{UlozToApi.Segment(slug)}";
        try
        {
            await connection.Api.SendAsync(new UlozToRequest(HttpMethod.Post, path, "POST trash restore") { Item = trashedItem }, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.Conflict
            && exception.ProviderCode is { } code && (code == UlozToErrors.FileNotInTrash.ToString(CultureInfo.InvariantCulture) || code == UlozToErrors.FolderNotInTrash.ToString(CultureInfo.InvariantCulture)))
        {
            throw new StorageException(StorageErrorKind.NotFound, "The item is no longer in the trash.", exception) { ItemId = trashedItem };
        }

        StorageItem restored = await _provider.TryGetItemAsync(trashedItem, cancellationToken).ConfigureAwait(false)
            ?? throw new StorageException(StorageErrorKind.Transient, "The restored item is not visible yet.") { ItemId = trashedItem };
        if (taken is not null)
        {
            // Keep both: the restored item takes a free name.
            string free = await _provider.FreeNameAsync(connection, parent, name, cancellationToken).ConfigureAwait(false);
            restored = await _provider.MoveAsync(trashedItem, UlozToIds.Folder(parent), free, null, cancellationToken).ConfigureAwait(false);
        }

        return restored;
    }

    /// <inheritdoc />
    public async Task DeleteFromTrashAsync(ItemId trashedItem, CancellationToken cancellationToken)
    {
        UlozToConnection connection = _provider.RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        (bool isFolder, string slug) = UlozToStorageProvider.ParseId(trashedItem);
        if (isFolder)
        {
            if (await _provider.GetFolderAsync(connection, slug, cancellationToken).ConfigureAwait(false) is { Status: "trash" })
            {
                await _provider.PurgeFolderAsync(connection, slug, "trash", cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        // Only a file that is still in the trash is deleted: the same call would trash a live file.
        if (await _provider.GetFileAsync(connection, slug, cancellationToken).ConfigureAwait(false) is { IsInTrash: true, IsIncomplete: false })
        {
            await _provider.DeleteFileOnceAsync(connection, slug, cancellationToken).ConfigureAwait(false);
        }

        _provider.Links.Remove(slug);
    }

    /// <inheritdoc />
    /// <remarks>Purges every entry of the account's trash (below the account's root), page by page.</remarks>
    public async Task EmptyTrashAsync(CancellationToken cancellationToken)
    {
        UlozToConnection connection = _provider.RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        var folders = new List<string>();
        var files = new List<string>();
        await foreach (TrashPage page in ListTrashAsync(new TrashListOptions { PageSize = UlozToConstants.MaxFolderPageSize }, cancellationToken).ConfigureAwait(false))
        {
            foreach (TrashEntry entry in page.Entries)
            {
                (bool isFolder, string slug) = UlozToStorageProvider.ParseId(entry.Item.Id);
                (isFolder ? folders : files).Add(slug);
            }
        }

        foreach (string folder in folders)
        {
            await _provider.PurgeFolderAsync(connection, folder, "trash", cancellationToken).ConfigureAwait(false);
        }

        if (files.Count > 0)
        {
            await _provider.BulkDeleteFilesAsync(connection, files, cancellationToken).ConfigureAwait(false);
            foreach (string file in files)
            {
                _provider.Links.Remove(file);
            }
        }
    }

    private static TrashEntry Entry(UlozToConnection connection, UlozToFolder folder) => new()
    {
        Item = folder.ToItem(connection.RootSlug),
        OriginalParentId = folder.ParentSlug is { } parent ? UlozToIds.Folder(parent) : null,
        TrashedUtc = folder.TrashedAt,
        DeletedBy = folder.TrashedBy,
    };

    private static TrashEntry Entry(UlozToFile file) => new()
    {
        Item = file.ToItem(),
        OriginalParentId = file.FolderSlug is { } parent ? UlozToIds.Folder(parent) : null,
        TrashedUtc = file.TrashedAt,
        DeletedBy = file.TrashedBy,
    };

    private static (bool Files, long Offset) ParseToken(string? token)
    {
        if (token is null)
        {
            return (false, 0);
        }

        if (token.Length > 2 && token[1] == ':' && token[0] is 'd' or 'f'
            && long.TryParse(token.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out long offset))
        {
            return (token[0] == 'f', offset);
        }

        throw new StorageException(StorageErrorKind.Conflict, "The continuation token of the trash listing is not one this provider issued.");
    }
}
