using System.Runtime.CompilerServices;
using Drivio.Core.Storage;

namespace Drivio.Providers.GoogleDrive;

/// <summary>
/// The Drive trash: items with <c>trashed = true</c> (the ones the user trashed, not their implicitly trashed
/// content), restore by clearing the flag (optionally into another folder and under another name), delete for
/// good, and <c>files.emptyTrash</c> - for the account, or for the shared drive the drive is rooted in.
/// </summary>
internal sealed class GoogleDriveTrash : ITrashOperations
{
    private readonly GoogleDriveStorageProvider _owner;

    public GoogleDriveTrash(GoogleDriveStorageProvider owner) => _owner = owner;

    /// <inheritdoc />
    public TrashActions SupportedActions
    {
        get
        {
            TrashActions actions = TrashActions.List | TrashActions.Restore | TrashActions.RestoreElsewhere | TrashActions.DeleteItem;
            DriveRootKind? kind = _owner.ConnectionOrNull?.Root.Kind;

            // The synthetic roots span several trashes (the account's and every shared drive's): no single "empty".
            return kind is DriveRootKind.SharedDrives or DriveRootKind.SharedWithMe ? actions : actions | TrashActions.Empty;
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<TrashPage> ListTrashAsync(TrashListOptions? options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        DriveRoot root = _owner.Root;
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new TrashListOptions();
        string? folderId = null;
        if (options.OriginalFolder is { } folder)
        {
            DriveHandle handle = DriveHandle.Parse(folder);
            folderId = handle.IsVirtual ? null : handle.ContentId;
        }

        string query = DriveSearch.And(DriveSearch.Trashed, folderId is null ? null : DriveSearch.InParents(folderId));
        int pageSize = Math.Clamp(options.PageSize ?? DriveLimits.MaxPageSize, 1, DriveLimits.MaxPageSize);
        string? token = options.ContinuationToken;
        do
        {
            DriveFileList list = await _owner.Api.ListFilesAsync(
                query,
                folderId,
                folderId is null && root.Kind != DriveRootKind.SharedDrives ? root.DriveId : null,
                pageSize,
                token,
                DriveFields.TrashList,
                cancellationToken,
                allDrives: folderId is null && root.Kind == DriveRootKind.SharedDrives).ConfigureAwait(false);
            var entries = new List<TrashEntry>();
            foreach (DriveFile file in list.Files ?? [])
            {
                if (file.Id is null || !file.IsTrashed || file.ExplicitlyTrashed == false)
                {
                    continue;
                }

                StorageItem item = DriveItemMapper.ToItem(file, null, _owner.Exports, trashed: true) with { Id = DriveHandle.ForFile(file.Id) };
                ItemId? parent = file.Parents is { Count: > 0 } parents && DriveHandle.IsValidFileId(parents[0]) ? DriveHandle.ForFile(parents[0]) : null;
                entries.Add(new TrashEntry
                {
                    Item = item,
                    OriginalParentId = parent,
                    TrashedUtc = file.TrashedTime?.ToUniversalTime(),
                    PurgeUtc = file.TrashedTime?.ToUniversalTime() + DriveLimits.TrashRetention,
                    DeletedBy = file.TrashingUser?.DisplayName ?? file.TrashingUser?.EmailAddress,
                });
            }

            token = list.NextPageToken;
            yield return new TrashPage(entries, token);
        }
        while (token is not null);
    }

    /// <inheritdoc />
    public async Task<StorageItem> RestoreAsync(ItemId trashedItem, RestoreOptions? options, CancellationToken cancellationToken)
    {
        _ = _owner.Root;
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new RestoreOptions();
        DriveHandle handle = DriveHandle.Parse(trashedItem);
        DriveFile file = await _owner.Api.TryGetFileAsync(handle.FileId, DriveFields.File, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(trashedItem);
        if (!file.IsTrashed)
        {
            throw new StorageException(StorageErrorKind.NotFound, "The item is not in the trash.") { ItemId = trashedItem };
        }

        List<string> parents = file.Parents ?? [];
        string? destinationId = parents.Count > 0 ? parents[0] : null;
        ItemId? destination = destinationId is null ? null : DriveHandle.ForFile(destinationId);
        if (options.Parent is { } parent)
        {
            DriveHandle target = DriveHandle.Parse(parent);
            if (target.IsVirtual)
            {
                throw StorageException.AccessDenied("restore into the root of this view", parent);
            }

            destinationId = target.ContentId;
            destination = parent;
        }

        if (destinationId is null)
        {
            throw new StorageException(StorageErrorKind.NotFound, "The folder the item was deleted from is gone; name a destination.") { ItemId = trashedItem };
        }

        DriveFile? folder = await _owner.Api.TryGetFileAsync(destinationId, DriveFields.Parents, cancellationToken).ConfigureAwait(false);
        if (folder is null || folder.IsTrashed)
        {
            throw new StorageException(StorageErrorKind.NotFound, "The folder to restore into does not exist.") { ItemId = destination };
        }

        string name = options.Name ?? file.Name ?? string.Empty;
        var destinationHandle = new DriveHandle(DriveHandleKind.File, destinationId, null);
        List<DriveFile> taken = await _owner.FindChildrenAsync(destinationHandle, name, cancellationToken).ConfigureAwait(false);
        if (taken.Count > 0)
        {
            switch (options.Conflict)
            {
                case ConflictPolicy.Fail:
                    throw StorageException.AlreadyExists(destination!.Value, name);
                case ConflictPolicy.Rename:
                    name = await _owner.UniqueNameAsync(destinationHandle, name, file.IsFolder, cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    throw StorageException.NotSupported("restoring over an existing item");
            }
        }

        bool move = !parents.Contains(destinationId, StringComparer.Ordinal);
        DriveFile restored = await _owner.Api.UpdateFileAsync(
            file.Id!,
            new DriveFileWrite { Trashed = false, Name = string.Equals(name, file.Name, StringComparison.Ordinal) ? null : name },
            move ? destinationId : null,
            move && parents.Count > 0 ? string.Join(',', parents) : null,
            "Restoring an item from the trash",
            cancellationToken).ConfigureAwait(false);
        _owner.MarkAlive(file.Id!);
        return _owner.Map(restored, destination);
    }

    /// <inheritdoc />
    public async Task DeleteFromTrashAsync(ItemId trashedItem, CancellationToken cancellationToken)
    {
        _ = _owner.Root;
        cancellationToken.ThrowIfCancellationRequested();
        if (!DriveHandle.TryParse(trashedItem, out DriveHandle handle) || handle.IsVirtual)
        {
            return;
        }

        DriveFile? file = await _owner.Api.TryGetFileAsync(handle.FileId, DriveFields.File, cancellationToken).ConfigureAwait(false);
        if (file is null || !file.IsTrashed)
        {
            // No longer in the trash (purged, or restored meanwhile): nothing to remove from it.
            return;
        }

        await _owner.Api.DeleteFileAsync(file.Id!, cancellationToken).ConfigureAwait(false);
        _owner.MarkDeleted(file.Id!);
    }

    /// <inheritdoc />
    public async Task EmptyTrashAsync(CancellationToken cancellationToken)
    {
        DriveRoot root = _owner.Root;
        cancellationToken.ThrowIfCancellationRequested();
        if (!SupportedActions.HasFlag(TrashActions.Empty))
        {
            throw StorageException.NotSupported("emptying the trash of this view");
        }

        await _owner.Api.SendAsync(
            new DriveRequest
            {
                Method = HttpMethod.Delete,
                Uri = _owner.Api.Api("files/trash", new DriveQueryString().Add("driveId", root.DriveId)),
                Operation = "Emptying the trash",
                Idempotent = true,
            },
            notFoundIsSuccess: false,
            cancellationToken).ConfigureAwait(false);
    }
}
