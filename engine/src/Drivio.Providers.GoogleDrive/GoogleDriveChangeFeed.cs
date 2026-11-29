using Drivio.Core.Storage;

namespace Drivio.Providers.GoogleDrive;

/// <summary>
/// The change feed of Drive: <c>changes.getStartPageToken</c> gives a cursor for "now", <c>changes.list</c> the
/// changes after it page by page with <c>nextPageToken</c> (more now) or <c>newStartPageToken</c> (caught up).
/// A connection rooted in a shared drive reads that drive's log only; every other one the account's log,
/// including the shared drives (as drive entries for the shared-drives root). Drive has no long poll for
/// clients without a public web hook, so <see cref="WaitForChangesAsync"/> only paces the caller.
/// </summary>
internal sealed class GoogleDriveChangeFeed : IChangeFeed
{
    private readonly GoogleDriveStorageProvider _owner;

    public GoogleDriveChangeFeed(GoogleDriveStorageProvider owner) => _owner = owner;

    /// <inheritdoc />
    public async Task<string> GetCurrentCursorAsync(CancellationToken cancellationToken)
    {
        DriveRoot root = _owner.Root;
        cancellationToken.ThrowIfCancellationRequested();
        var query = new DriveQueryString().Add("supportsAllDrives", true).Add("driveId", root.DriveId).Add("fields", "startPageToken");
        DriveStartPageToken token = await _owner.Api.SendJsonAsync(
            new DriveRequest
            {
                Method = HttpMethod.Get,
                Uri = _owner.Api.Api("changes/startPageToken", query),
                Operation = "Reading the change cursor",
                Idempotent = true,
            },
            DriveJsonContext.Default.DriveStartPageToken,
            cancellationToken).ConfigureAwait(false);
        return token.StartPageToken is { Length: > 0 } cursor
            ? cursor
            : throw new StorageException(StorageErrorKind.Transient, "Drive returned no change cursor.");
    }

    /// <inheritdoc />
    public async Task<ChangeBatch> GetChangesAsync(string cursor, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(cursor);
        DriveRoot root = _owner.Root;
        cancellationToken.ThrowIfCancellationRequested();
        bool allDrives = root.Kind is DriveRootKind.SharedDrives or DriveRootKind.SharedWithMe || root.DriveId is not null;
        var query = new DriveQueryString()
            .Add("pageToken", cursor)
            .Add("pageSize", DriveLimits.MaxPageSize)
            .Add("driveId", root.DriveId)
            .Add("includeItemsFromAllDrives", allDrives)
            .Add("supportsAllDrives", true)
            .Add("includeRemoved", true)
            .Add("fields", DriveFields.ChangeList);

        DriveChangeList list;
        try
        {
            list = await _owner.Api.SendJsonAsync(
                new DriveRequest
                {
                    Method = HttpMethod.Get,
                    Uri = _owner.Api.Api("changes", query),
                    Operation = "Reading changes",
                    Idempotent = true,
                },
                DriveJsonContext.Default.DriveChangeList,
                cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (DriveErrors.IsInvalidPageToken(exception) || exception.Kind == StorageErrorKind.NotFound)
        {
            GoogleDriveLog.ChangeCursorReset(_owner.Logger);
            string fresh = await GetCurrentCursorAsync(cancellationToken).ConfigureAwait(false);
            return new ChangeBatch([], fresh, HasMore: false, ResetRequired: true);
        }

        var changes = new List<Change>(list.Changes?.Count ?? 0);
        foreach (DriveChange change in list.Changes ?? [])
        {
            if (Map(change, root) is { } mapped)
            {
                changes.Add(mapped);
            }
        }

        string next = list.NextPageToken ?? list.NewStartPageToken ?? cursor;
        return new ChangeBatch(changes, next, HasMore: list.NextPageToken is not null);
    }

    /// <inheritdoc />
    public async Task<bool> WaitForChangesAsync(string cursor, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(cursor);
        _owner.ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (timeout > TimeSpan.Zero)
        {
            await Task.Delay(timeout, _owner.Context.Clock, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    private Change? Map(DriveChange change, DriveRoot root)
    {
        if (string.Equals(change.ChangeType, "drive", StringComparison.Ordinal))
        {
            string? driveId = change.DriveId ?? change.Drive?.Id;
            if (!DriveHandle.IsValidFileId(driveId))
            {
                return null;
            }

            ItemId id = DriveHandle.ForFile(driveId!);
            if (change.Removed == true || change.Drive is null)
            {
                return new Change(ChangeKind.Deleted, id, null);
            }

            return root.Kind == DriveRootKind.SharedDrives
                ? new Change(ChangeKind.Upserted, id, DriveItemMapper.ToItem(change.Drive, DriveHandle.SharedDrivesRoot, _owner.Endpoints.WebBase))
                : new Change(ChangeKind.Upserted, id, null);
        }

        string? fileId = change.FileId ?? change.File?.Id;
        if (!DriveHandle.IsValidFileId(fileId))
        {
            return null;
        }

        if (change.Removed == true || change.File is null || change.File.IsTrashed)
        {
            _owner.MarkDeleted(fileId!);
            ItemId gone = change.File is { } removed && removed.Id is not null ? DriveItemMapper.HandleOf(removed) : DriveHandle.ForFile(fileId!);
            return new Change(ChangeKind.Deleted, gone, null);
        }

        DriveFile file = change.File;
        _owner.Api.Remember(file);
        _owner.MarkAlive(fileId!);
        StorageItem item = _owner.Map(file);
        return new Change(ChangeKind.Upserted, item.Id, item);
    }
}
