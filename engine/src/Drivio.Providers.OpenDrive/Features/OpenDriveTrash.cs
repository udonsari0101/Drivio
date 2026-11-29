using System.Globalization;
using System.Runtime.CompilerServices;
using Drivio.Core.Storage;
using Drivio.Providers.OpenDrive.Api;

namespace Drivio.Providers.OpenDrive.Features;

/// <summary>
/// The account's trash: <c>folder/trashlist.json</c>, <c>file/restore.json</c> and <c>folder/restore.json</c>,
/// the permanent deletes, and <c>DELETE folder/trash.json</c> to empty it (API guide 4.12, 4.17, 5.8, 5.13,
/// 5.15, 5.20).
/// </summary>
/// <remarks>
/// <para>
/// The trash does not record where an item came from, so a listing cannot be narrowed to a folder: it always
/// covers the whole account (the drive shows the whole account). Entries carry the time they were trashed.
/// </para>
/// <para>
/// The service restores an item to its old folder and, when the name is taken there, renames it by adding
/// "(restored)" (API guide 4.12, 5.15). That is the "keep both" rule; under the default "fail" rule an item
/// that came back under another name goes back into the trash and the restore fails as already existing.
/// Restoring elsewhere and replacing are not offered by the service.
/// </para>
/// </remarks>
internal sealed class OpenDriveTrash : ITrashOperations
{
    private readonly OpenDriveStorageProvider _provider;

    public OpenDriveTrash(OpenDriveStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public TrashActions SupportedActions => TrashActions.List | TrashActions.Restore | TrashActions.DeleteItem | TrashActions.Empty;

    /// <inheritdoc />
    public async IAsyncEnumerable<TrashPage> ListTrashAsync(TrashListOptions? options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        OpenDriveApi api = _provider.Api;
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new TrashListOptions();
        int pageSize = Math.Clamp(options.PageSize ?? OpenDriveConstants.ListPageSize, 1, OpenDriveConstants.ListPageSize);
        long offset = 0;
        if (options.ContinuationToken is { } token
            && !long.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out offset))
        {
            throw new StorageException(StorageErrorKind.Conflict, "The continuation token of the trash listing is not one of this provider.");
        }

        while (true)
        {
            (IReadOnlyList<OdFolder> folders, IReadOnlyList<OdFile> files, long total) = await api.TrashListAsync(offset, cancellationToken).ConfigureAwait(false);
            List<TrashEntry> entries = [.. folders.Select(Entry), .. files.Select(Entry)];
            int count = folders.Count + files.Count;
            long next = offset + count;
            bool more = count > 0 && (total >= 0 ? next < total : count >= OpenDriveConstants.ListPageSize);
            for (int start = 0; start < entries.Count; start += pageSize)
            {
                int length = Math.Min(pageSize, entries.Count - start);
                bool last = start + length >= entries.Count;
                yield return new TrashPage(
                    entries.GetRange(start, length),
                    !last || more ? (offset + start + length).ToString(CultureInfo.InvariantCulture) : null);
            }

            if (!more)
            {
                yield break;
            }

            offset = next;
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> RestoreAsync(ItemId trashedItem, RestoreOptions? options, CancellationToken cancellationToken)
    {
        OpenDriveApi api = _provider.Api;
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new RestoreOptions();
        if (options.Parent is not null || options.Name is not null)
        {
            throw StorageException.NotSupported("restoring into another folder or under another name");
        }

        if (options.Conflict == ConflictPolicy.Replace)
        {
            throw StorageException.NotSupported("restoring over an existing item");
        }

        (OpenDriveItemType type, string id) = OpenDriveIds.Parse(trashedItem);
        switch (type)
        {
            case OpenDriveItemType.TrashedFile:
            {
                OdFile before = await api.FileInfoAsync(id, trashedItem, cancellationToken).ConfigureAwait(false) is { Trashed: > 0 } trashed
                    ? trashed
                    : throw StorageException.NotFound(trashedItem);
                OdFile restored = await api.RestoreFileAsync(id, trashedItem, cancellationToken).ConfigureAwait(false);
                StorageItem item = OpenDriveMapper.File(restored, null);
                if (options.Conflict == ConflictPolicy.Fail && !string.Equals(restored.Name, before.Name, StringComparison.Ordinal))
                {
                    await RollBackAsync(token => api.TrashFileAsync(restored.Id, item.Id, token)).ConfigureAwait(false);
                    throw StorageException.AlreadyExists(item.ParentId ?? OpenDriveIds.Root, before.Name);
                }

                return item;
            }

            case OpenDriveItemType.TrashedFolder:
            {
                OdFolder before = await api.FolderInfoAsync(id, trashedItem, cancellationToken).ConfigureAwait(false) is { Trashed: > 0 } trashed
                    ? trashed
                    : throw StorageException.NotFound(trashedItem);
                OdFolder restored = await api.RestoreFolderAsync(id, trashedItem, cancellationToken).ConfigureAwait(false);
                StorageItem item = OpenDriveMapper.Folder(restored, null);
                if (options.Conflict == ConflictPolicy.Fail && !string.Equals(restored.Name, before.Name, StringComparison.Ordinal))
                {
                    await RollBackAsync(token => api.TrashFolderAsync(restored.Id, item.Id, token)).ConfigureAwait(false);
                    throw StorageException.AlreadyExists(item.ParentId ?? OpenDriveIds.Root, before.Name);
                }

                return item;
            }

            default:
                throw StorageException.NotFound(trashedItem);
        }
    }

    /// <inheritdoc />
    public async Task DeleteFromTrashAsync(ItemId trashedItem, CancellationToken cancellationToken)
    {
        OpenDriveApi api = _provider.Api;
        cancellationToken.ThrowIfCancellationRequested();
        (OpenDriveItemType type, string id) = OpenDriveIds.Parse(trashedItem);
        try
        {
            switch (type)
            {
                case OpenDriveItemType.TrashedFile:
                    // Only while it is in the trash: a restored file is live again and stays.
                    if (await api.FileInfoAsync(id, trashedItem, cancellationToken).ConfigureAwait(false) is { Trashed: > 0 })
                    {
                        await api.DeleteFileAsync(id, trashedItem, cancellationToken).ConfigureAwait(false);
                    }

                    break;

                case OpenDriveItemType.TrashedFolder:
                    if (await api.FolderInfoAsync(id, trashedItem, cancellationToken).ConfigureAwait(false) is { Trashed: > 0 })
                    {
                        await api.RemoveFolderAsync(id, trashedItem, cancellationToken).ConfigureAwait(false);
                    }

                    break;
            }
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            // No longer in the trash.
        }
    }

    /// <inheritdoc />
    public async Task EmptyTrashAsync(CancellationToken cancellationToken)
    {
        OpenDriveApi api = _provider.Api;
        cancellationToken.ThrowIfCancellationRequested();
        await api.EmptyTrashAsync(cancellationToken).ConfigureAwait(false);
    }

    private static TrashEntry Entry(OdFolder folder) => new()
    {
        Item = OpenDriveMapper.TrashedFolder(folder),
        TrashedUtc = JsonFields.UnixTime(folder.Trashed),
    };

    private static TrashEntry Entry(OdFile file) => new()
    {
        Item = OpenDriveMapper.TrashedFile(file),
        TrashedUtc = JsonFields.UnixTime(file.Trashed),
    };

    private async Task RollBackAsync(Func<CancellationToken, Task<int>> trashAgain)
    {
        // The caller's token may be cancelled already; the roll-back has a time limit of its own.
        using var limit = new CancellationTokenSource(OpenDriveConstants.CleanupTimeout);
        try
        {
            await trashAgain(limit.Token).ConfigureAwait(false);
        }
        catch (StorageException exception)
        {
            OpenDriveLog.RestoreRollbackFailed(_provider.Logger, exception.Kind, exception);
        }
        catch (OperationCanceledException exception)
        {
            OpenDriveLog.RestoreRollbackFailed(_provider.Logger, StorageErrorKind.Timeout, exception);
        }
    }
}
