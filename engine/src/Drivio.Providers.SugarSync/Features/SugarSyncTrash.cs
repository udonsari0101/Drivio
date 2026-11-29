using System.Globalization;
using System.Runtime.CompilerServices;
using Drivio.Core.Storage;
using Drivio.Providers.SugarSync.Http;
using Drivio.Providers.SugarSync.Xml;

namespace Drivio.Providers.SugarSync.Features;

/// <summary>
/// The trash: the account's "Deleted Files" folder. A delete into the trash moves the item there (with
/// everything below it), where it can be listed, moved out again to a folder the caller names, or removed for
/// good; emptying the trash removes everything in that folder.
/// </summary>
/// <remarks>
/// The service does not remember where a deleted item came from, so an item can only be restored to a folder
/// the caller chooses (<see cref="TrashActions.RestoreElsewhere"/>), and a listing cannot be narrowed to the
/// items deleted from one folder: it returns the whole folder.
/// </remarks>
internal sealed class SugarSyncTrash : ITrashOperations
{
    private readonly SugarSyncStorageProvider _provider;

    public SugarSyncTrash(SugarSyncStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public TrashActions SupportedActions => TrashActions.List | TrashActions.RestoreElsewhere | TrashActions.DeleteItem | TrashActions.Empty;

    /// <inheritdoc />
    public IAsyncEnumerable<TrashPage> ListTrashAsync(TrashListOptions? options, CancellationToken cancellationToken)
    {
        SugarSyncStorageProvider.Connection connection = _provider.Require();
        return ListCoreAsync(connection, options ?? new TrashListOptions(), cancellationToken);
    }

    /// <inheritdoc />
    public async Task<StorageItem> RestoreAsync(ItemId trashedItem, RestoreOptions? options, CancellationToken cancellationToken)
    {
        SugarSyncStorageProvider.Connection connection = _provider.Require();
        SugarSyncHandle handle = SugarSyncHandle.Parse(trashedItem);
        options ??= new RestoreOptions();
        cancellationToken.ThrowIfCancellationRequested();
        if (options.Parent is not { } parentId)
        {
            throw StorageException.NotSupported("restoring to the original folder: the service does not remember it; name a destination");
        }

        if (options.Conflict == ConflictPolicy.Replace)
        {
            throw StorageException.NotSupported("replacing an item when restoring");
        }

        SugarSyncHandle parent = SugarSyncHandle.Parse(parentId);
        if (parent.IsFile)
        {
            throw StorageException.WrongItemType(parentId, ItemKind.Folder);
        }

        if (parent.IsRoot)
        {
            throw StorageException.AccessDenied("items cannot be restored to the top level", parentId);
        }

        if (parent.Mode == ShareMode.ReadOnly)
        {
            throw StorageException.ReadOnly("the destination belongs to a share that may only be read");
        }

        StorageItem item = await FindInTrashAsync(connection, handle, cancellationToken).ConfigureAwait(false)
            ?? throw new StorageException(StorageErrorKind.NotFound, "The item is no longer in the Deleted Files folder.") { ItemId = trashedItem };
        string name = options.Name ?? item.Name;
        SugarSyncStorageProvider.CheckName(name);
        (IReadOnlyList<StorageItem> siblings, IReadOnlyList<StorageItem> taken) =
            await _provider.FindTakenAsync(connection, parent, name, null, cancellationToken).ConfigureAwait(false);
        if (taken.Count > 0)
        {
            name = options.Conflict == ConflictPolicy.Rename
                ? SugarSyncMapper.FreeName(name, siblings.Select(sibling => sibling.Name), parentId)
                : throw StorageException.AlreadyExists(parentId, name);
        }

        await connection.Client.SendAndCloseAsync(
            new SugarSyncRequest
            {
                Method = HttpMethod.Put,
                Uri = connection.Endpoints.Resolve(handle.Path),
                Operation = "Restoring an item from the Deleted Files folder",
                Item = trashedItem,
                ErrorContext = SugarSyncErrorContext.Name,
                Content = SugarSyncClient.Xml(SugarSyncXml.Move(handle.IsFolder, name, connection.Address(parent.Path))),
            },
            cancellationToken).ConfigureAwait(false);

        StorageItem restored = await _provider.FetchItemAsync(connection, new SugarSyncHandle(handle.Path, parent.Mode), includeTrashed: false, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(trashedItem);
        connection.Children.Removed(handle.Path);
        connection.Children.Added(parent.Path, restored);
        return restored;
    }

    /// <inheritdoc />
    public async Task DeleteFromTrashAsync(ItemId trashedItem, CancellationToken cancellationToken)
    {
        SugarSyncStorageProvider.Connection connection = _provider.Require();
        SugarSyncHandle handle = SugarSyncHandle.Parse(trashedItem);
        cancellationToken.ThrowIfCancellationRequested();
        if (await FindInTrashAsync(connection, handle, cancellationToken).ConfigureAwait(false) is null)
        {
            return;
        }

        await RemoveAsync(connection, handle, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task EmptyTrashAsync(CancellationToken cancellationToken)
    {
        SugarSyncStorageProvider.Connection connection = _provider.Require();
        cancellationToken.ThrowIfCancellationRequested();
        if (connection.DeletedPath is not { } deleted)
        {
            return;
        }

        var trash = new SugarSyncHandle(deleted, ShareMode.Own);
        var entries = new List<SugarSyncHandle>();
        await foreach (SsEntry entry in _provider.ListEntriesAsync(connection, deleted + "/contents", foldersOnly: false, trash.ToItemId(), cancellationToken).ConfigureAwait(false))
        {
            if (connection.Endpoints.ToPath(entry.File?.Ref ?? entry.Collection?.Ref) is { } path)
            {
                entries.Add(trash.WithPath(path));
            }
        }

        foreach (SugarSyncHandle entry in entries)
        {
            await RemoveAsync(connection, entry, cancellationToken).ConfigureAwait(false);
        }

        SugarSyncLog.TrashEmptied(_provider.Logger, entries.Count);
    }

    private async IAsyncEnumerable<TrashPage> ListCoreAsync(
        SugarSyncStorageProvider.Connection connection,
        TrashListOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (connection.DeletedPath is not { } deleted)
        {
            yield break;
        }

        int start = 0;
        if (options.ContinuationToken is { } token && (!int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out start) || start < 0))
        {
            throw new StorageException(StorageErrorKind.Conflict, "The continuation token does not belong to the trash listing.");
        }

        int pageSize = Math.Clamp(options.PageSize ?? SugarSyncConstants.MaxPageSize, 1, SugarSyncConstants.MaxPageSize);
        var trash = new SugarSyncHandle(deleted, ShareMode.Own);
        while (true)
        {
            SsPage page = await SugarSyncStorageProvider.ReadPageAsync(connection, deleted + "/contents", start, pageSize, foldersOnly: false, trash.ToItemId(), cancellationToken).ConfigureAwait(false);
            var entries = new List<TrashEntry>(page.Entries.Count);
            foreach (SsEntry entry in page.Entries)
            {
                if (SugarSyncStorageProvider.ToItem(connection, trash, entry) is { } item)
                {
                    entries.Add(new TrashEntry { Item = item with { Flags = item.Flags | ItemFlags.Trashed } });
                }
            }

            bool more = page.HasMore && page.End >= start && page.Entries.Count > 0;
            string? next = more ? (page.End + 1).ToString(CultureInfo.InvariantCulture) : null;
            yield return new TrashPage(entries, next);
            if (next is null)
            {
                yield break;
            }

            start = page.End + 1;
        }
    }

    /// <summary>The item when it lies directly in the "Deleted Files" folder; <c>null</c> otherwise.</summary>
    private async Task<StorageItem?> FindInTrashAsync(SugarSyncStorageProvider.Connection connection, SugarSyncHandle handle, CancellationToken cancellationToken)
    {
        if (connection.DeletedPath is not { } deleted || handle.IsRoot)
        {
            return null;
        }

        StorageItem? item = await _provider.FetchItemAsync(connection, handle, includeTrashed: true, cancellationToken).ConfigureAwait(false);
        return item is not null && item.ParentId is { } parent && SugarSyncHandle.Parse(parent).Path == deleted ? item : null;
    }

    private async Task RemoveAsync(SugarSyncStorageProvider.Connection connection, SugarSyncHandle handle, CancellationToken cancellationToken)
    {
        if (handle.IsFolder)
        {
            await _provider.DeleteTreeAsync(connection, handle, cancellationToken).ConfigureAwait(false);
        }

        await SugarSyncStorageProvider.DeleteResourceAsync(connection, handle, cancellationToken).ConfigureAwait(false);
    }
}
