using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;
using Drivio.Core.Storage;
using Drivio.Vfs.Common;
using Drivio.Vfs.Content;
using Drivio.Vfs.Metadata;
using Drivio.Vfs.Policy;
using Drivio.Vfs.Upload;

namespace Drivio.Vfs.Volume;

/// <summary>Cleanup and close, delete, rename, attributes and times, flush, folder listings.</summary>
internal sealed partial class VfsVolume
{
    // ------------------------------------------------------------------ cleanup and close

    internal async ValueTask<VfsResult> CleanupAsync(VfsFileHandle handle, CleanupIntent intent, CancellationToken cancellationToken)
    {
        VfsNode node = handle.Node;
        if (handle.IsMarker)
            return VfsStatus.Success;

        long started = _time.GetTimestamp();
        try
        {
            ApplyCleanupTimes(handle, intent);

            if ((intent & CleanupIntent.Delete) != 0)
            {
                VfsStatus deleted = await DeleteNodeAsync(handle, cancellationToken).ConfigureAwait(false);
                RecordActivity(handle, FileOperationKind.Delete, GetPath(node), 0, null, deleted, started);
                return deleted;
            }

            VfsStatus status = VfsStatus.Success;
            if (handle.CanWrite && node.File is { } state)
            {
                bool lastWriter;
                UploadRecord? record;
                lock (state.Gate)
                {
                    if (!handle.WriterReleased)
                    {
                        handle.WriterReleased = true;
                        state.Writers = Math.Max(0, state.Writers - 1);
                    }

                    lastWriter = state.Writers == 0;
                    record = state.Upload;
                }

                if (lastWriter && record is not null && (Options.Write.Triggers & UploadTriggers.Cleanup) != 0)
                {
                    status = await OnLastWriterReleasedAsync(record, UploadTrigger.Cleanup, cancellationToken).ConfigureAwait(false);
                    if (status == VfsStatus.Cancelled && cancellationToken.IsCancellationRequested)
                    {
                        // Staged data is never lost by cancellation: the upload continues as a deferred one.
                        ScheduleDeferred(record);
                    }
                    else if (status != VfsStatus.Success)
                    {
                        handle.CleanupUploadFailed = true;
                    }
                }
                else if (lastWriter && record is not null)
                {
                    SaveRecord(record);
                    SetUploadState(record, PendingUploadState.Queued, clearDue: false);
                }
                else if (lastWriter)
                {
                    ReleaseFileLockIfIdle(node, state);
                }
            }

            FlushAccumulated(handle);
            RecordActivity(handle, FileOperationKind.Cleanup, GetPath(node), 0, null, status, started);
            return status;
        }
        catch (Exception ex)
        {
            return Fail(ex, StorageContext.Upload);
        }
    }

    private void ApplyCleanupTimes(VfsFileHandle handle, CleanupIntent intent)
    {
        if (intent == CleanupIntent.None || handle.Node.Kind == NodeKind.Synthetic || IsReadOnly)
            return;
        DateTimeOffset now = _time.GetUtcNow();
        lock (_tree)
        {
            VfsNode node = handle.Node;
            if ((intent & CleanupIntent.SetLastWriteTime) != 0 && handle.Modified)
                node.LastWriteTime = now;
            if ((intent & CleanupIntent.SetChangeTime) != 0)
                node.ChangeTime = now;
            if ((intent & CleanupIntent.SetLastAccessTime) != 0)
                node.LastAccessTime = now;
            if ((intent & CleanupIntent.SetArchive) != 0 && !node.IsDirectory)
                node.Attributes |= NodeAttributes.Archive;
        }
    }

    internal async ValueTask CloseAsync(VfsFileHandle handle)
    {
        VfsNode node = handle.Node;
        if (handle.IsDirectory)
        {
            Interlocked.Decrement(ref _openDirectoryHandles);
            lock (handle.ReadGate)
                handle.Snapshot = null;
            return;
        }

        if (handle.IsMarker)
            return;

        if (handle.NativeExport is { } nativeExport)
        {
            handle.NativeExport = null;
            nativeExport.Dispose();
            _disk.Check();
        }

        FlushAccumulated(handle);
        FileState? state = node.File;
        if (state is null)
            return;

        bool wasWriter;
        int remaining;
        int writers;
        UploadRecord? record;
        lock (state.Gate)
        {
            state.Handles.Remove(handle);
            wasWriter = handle.CanWrite && !handle.WriterReleased;
            if (wasWriter)
            {
                handle.WriterReleased = true;
                state.Writers = Math.Max(0, state.Writers - 1);
            }

            remaining = state.Handles.Count;
            if (remaining == 0)
            {
                lock (_activeFilesGate)
                    _activeFiles.Remove(state);
            }
            writers = state.Writers;
            record = state.Upload;
        }

        try
        {
            if (record is not null && writers == 0)
            {
                bool needsRound;
                lock (record.Gate)
                {
                    needsRound = !record.Finished && !record.Running && !record.NeedsAttention
                        && record.RoundsUsed < Options.Write.Retry.Rounds
                        && record.Data.State is PendingUploadState.Editing or PendingUploadState.Queued or PendingUploadState.Retrying
                        && record.DueAt is null;
                }

                bool closeTrigger = (Options.Write.Triggers & UploadTriggers.Close) != 0;
                if (wasWriter && needsRound && (Options.Write.Triggers & (UploadTriggers.Cleanup | UploadTriggers.Close)) != 0)
                {
                    // The cleanup of this writer never came (or did not upload): the close takes its place.
                    await OnLastWriterReleasedAsync(record, UploadTrigger.Close, Lifetime).ConfigureAwait(false);
                }
                else if (closeTrigger && needsRound && (handle.CleanupUploadFailed || record.EverFailedRound))
                {
                    // The second round after a failed cleanup upload.
                    if (ModeFor(record) == UploadMode.Deferred)
                        ScheduleDeferred(record);
                    else
                        await RunRoundAsync(record, UploadTrigger.Close, Lifetime).ConfigureAwait(false);
                }
            }

            if (handle.DeleteOnClose && remaining == 0)
                await DeleteNodeAsync(handle, Lifetime).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or VfsException)
        {
            _logger.LogDebug("The close of handle {HandleId} ended early ({Type}).", handle.HandleId, ex.GetType().Name);
        }

        if (remaining == 0)
            OnLastHandleClosed(node, state);
        RecordActivity(handle, FileOperationKind.Close, GetPath(node), 0, null, VfsStatus.Success, _time.GetTimestamp());
    }

    /// <summary>The last handle of a file closed: release cached content, stop its downloads, hand a clean staged copy to the cache.</summary>
    private void OnLastHandleClosed(VfsNode node, FileState state)
    {
        CacheEntry? entry;
        StagedContent? cleanStaged = null;
        StorageItem? cleanItem = null;
        StagedContent[] retired;
        lock (state.Gate)
        {
            if (state.Handles.Count > 0)
                return;
            retired = [.. state.RetiredCleanStaged];
            state.RetiredCleanStaged.Clear();
            entry = state.Cache;
            state.Cache = null;
            if (state.Upload is null && state.StagedCleanItem is { } item && state.Staged is { } staged)
            {
                cleanStaged = staged;
                cleanItem = item;
                state.Staged = null;
                state.StagedCleanItem = null;
            }
        }

        if (entry is not null)
        {
            try
            {
                entry.Downloads.Cancel();
            }
            catch (AggregateException ex)
            {
                _logger.LogDebug(ex, "Callbacks of cancelled downloads failed.");
            }

            entry.ResetDownloads();
            lock (entry.Gate)
            {
                entry.Users = Math.Max(0, entry.Users - 1);
                entry.LastClosed = _time.GetUtcNow();
            }

            entry.MarkDirty();
            try
            {
                entry.Persist(closeFile: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Cached content could not be saved; it is dropped.");
                _content.Discard(entry);
            }

            if (ContentStore.GetLifetime(entry, ContentRetention.From(Options.Cache)) <= TimeSpan.Zero)
                _content.Drop(entry);
        }

        if (cleanStaged is not null && cleanItem is not null)
            AdoptStaged(cleanStaged, cleanItem, GetPath(node));
        foreach (StagedContent old in retired)
            old.Delete();

        lock (_tree)
            _detachedOpen.Remove(node);
        ReleaseFileLockIfIdle(node, state);
    }

    // ------------------------------------------------------------------ delete

    internal async ValueTask<VfsResult> CanDeleteAsync(VfsFileHandle handle, CancellationToken cancellationToken)
    {
        try
        {
            return await CheckDeleteAsync(handle, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return Fail(ex, StorageContext.Lookup);
        }
    }

    private async ValueTask<VfsStatus> CheckDeleteAsync(VfsFileHandle handle, CancellationToken cancellationToken)
    {
        if (IsReadOnly)
            return VfsStatus.MediaWriteProtected;
        VfsNode node = handle.Node;
        if (ReferenceEquals(node, _root) || handle.IsMarker || node.Kind == NodeKind.Synthetic)
            return VfsStatus.CannotDelete;

        string name;
        lock (_tree)
        {
            if (node.Removed && node.Kind != NodeKind.LocalOnly)
                return VfsStatus.FileDeleted;
            if ((node.Attributes & NodeAttributes.ReadOnly) != 0)
                return VfsStatus.AccessDenied;
            if ((node.Flags & NodeFlags.LockedByOther) != 0)
                return VfsStatus.FileLockConflict;
            name = node.Name;
        }

        FilePolicyDecision decision = _policy.Evaluate(handle.Caller, name, node.IsDirectory, PolicyOperations.Delete);
        if (decision.Has(FilePolicyEffects.DenyAccess) || decision.Has(FilePolicyEffects.DenyWrite))
            return VfsStatus.AccessDenied;
        if (!await _policy.CheckAccessAsync(handle.Caller, ProcessAccessKind.Write, GetPath(node), cancellationToken).ConfigureAwait(false))
            return VfsStatus.AccessDenied;

        if (node.File?.Upload is { } record)
        {
            lock (record.Gate)
            {
                if (record.Running && record.Data.ProcessId != handle.Caller.ProcessId)
                    return VfsStatus.SharingViolation;
            }
        }

        if (node.IsDirectory)
        {
            bool listed;
            lock (_tree)
                listed = node.Listed;
            if (!listed)
                await EnsureListingAsync(node, cancellationToken, forceForeground: true, handle.Caller).ConfigureAwait(false);
            lock (_tree)
            {
                if (node.Children is { } children && children.Values.Any(c => !c.Removed))
                    return VfsStatus.DirectoryNotEmpty;
            }
        }

        return VfsStatus.Success;
    }

    internal async ValueTask<VfsResult> SetDeleteOnCleanupAsync(VfsFileHandle handle, bool deleteOnCleanup, CancellationToken cancellationToken)
    {
        VfsNode node = handle.Node;
        if (!deleteOnCleanup)
        {
            UploadRecord? held = null;
            lock (_tree)
                node.DeletePending = false;
            if (node.File is { } state)
            {
                lock (state.Gate)
                    held = state.Writers == 0 ? state.Upload : null;
            }

            if (held is not null)
                KickUploads();
            return VfsStatus.Success;
        }

        try
        {
            VfsStatus status = await CheckDeleteAsync(handle, cancellationToken).ConfigureAwait(false);
            if (status != VfsStatus.Success)
                return status;
            lock (_tree)
                node.DeletePending = true;
            return VfsStatus.Success;
        }
        catch (Exception ex)
        {
            return Fail(ex, StorageContext.Lookup);
        }
    }

    /// <summary>Removes an item from the volume at once and deletes it in the storage; restores it when the storage refuses.</summary>
    private async ValueTask<VfsStatus> DeleteNodeAsync(VfsFileHandle handle, CancellationToken cancellationToken)
    {
        VfsStatus check = await CheckDeleteAsync(handle, cancellationToken).ConfigureAwait(false);
        if (check != VfsStatus.Success)
        {
            lock (_tree)
                handle.Node.DeletePending = false;
            return check;
        }

        VfsNode node = handle.Node;
        string path = GetPath(node);
        using IDisposable pathLock = await _pathLocks.AcquireAsync(path, cancellationToken).ConfigureAwait(false);
        await RefreshStaleIdAsync(node, cancellationToken).ConfigureAwait(false);

        VfsNode? parent;
        ItemId remoteId;
        bool remote;
        PendingDelete? pending;
        lock (_tree)
        {
            parent = node.Parent;
            remote = node.Kind == NodeKind.Remote && !node.Id.IsEmpty && !node.RemoteIdentityTransferred;
            remoteId = node.Id;
            node.DeletePending = false;
            RemoveSubtreeLocked(node);
            pending = remote && parent is not null ? BeginDeleteLocked(parent) : null;
        }
        using var deleteScope = pending;

        if (node.File is { } state)
        {
            UploadRecord? record;
            StagedContent? local = null;
            lock (state.Gate)
            {
                record = state.Upload;
                if (record is null && state.Staged is { } staged)
                {
                    local = staged;
                    state.Staged = null;
                }
            }

            if (record is not null)
                DiscardRecord(record, TransferStopReason.Deleted, revertNode: false);
            local?.Delete();
            CancelDownloads(state, TransferStopReason.Deleted);
        }

        if (!remoteId.IsEmpty && remote)
            _content.Discard(remoteId);

        if (remote)
        {
            try
            {
                DeleteMode mode = DeleteModeFor();
                if (node.IsDirectory)
                    remoteId = await EnsureIdAsync(node, cancellationToken).ConfigureAwait(false);
                await CallAsync((p, ct) => p.DeleteAsync(remoteId, new DeleteOptions { Mode = mode, Recursive = false }, ct), StorageContext.Change, cancellationToken).ConfigureAwait(false);
            }
            catch (StorageException ex) when (ex.Kind == StorageErrorKind.NotFound)
            {
                // Already gone.
            }
            catch (Exception ex)
            {
                VfsStatus status = Fail(ex, StorageContext.Change);
                lock (_tree)
                {
                    if (parent is not null && !parent.Removed)
                    {
                        AttachLocked(parent, node, node.Name);
                        parent.ListingStale = true;
                    }
                }

                _logger.LogWarning("The storage refused to delete an item ({Status}); it was restored on the volume.", status);
                return status;
            }
        }

        _posixModes.ChangePath(path, null);
        ReportLocalChange(handle.Caller, VolumeChange.Removed(path, node.IsDirectory));
        RequestSpaceRefresh();
        return VfsStatus.Success;
    }

    /// <summary>
    /// Re-resolves the storage handle of a node whose handle may be dead because a folder above it was renamed
    /// or moved in a path-addressed storage, so that the next storage call reaches the item where it is now
    /// (and not its old path, which the storage answers with "not found"). An item that is gone keeps its old
    /// handle; the call that follows meets "not found" and treats the item as gone.
    /// </summary>
    internal async ValueTask RefreshStaleIdAsync(VfsNode node, CancellationToken cancellationToken)
    {
        bool stale;
        lock (_tree)
            stale = node.IdStale && node.Kind == NodeKind.Remote && !node.Id.IsEmpty && node.Parent is not null;
        if (!stale)
            return;
        try
        {
            await EnsureIdAsync(node, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException ex) when (ex.Kind == StorageErrorKind.NotFound)
        {
            _logger.LogDebug("An item below a renamed folder no longer exists in the storage.");
        }
    }

    private DeleteMode DeleteModeFor()
    {
        ProviderInfo info = ProviderInfo;
        return Options.Write.DeletePolicy switch
        {
            DeletePolicy.Permanent => info.Can(ProviderCapabilities.PermanentDelete) ? DeleteMode.Permanent : DeleteMode.Default,
            _ => info.Can(ProviderCapabilities.Trash) ? DeleteMode.Trash : DeleteMode.Default,
        };
    }

    // ------------------------------------------------------------------ attributes, times, flush

    internal async ValueTask<VfsResult<NodeInfo>> SetBasicInfoAsync(VfsFileHandle handle, BasicInfo info, CancellationToken cancellationToken)
    {
        if (info.IsEmpty)
            return GetHandleInfo(handle);
        if (info.PosixMode is < 0 or > 0x1ff)
            return VfsStatus.NotSupported;
        if (IsReadOnly)
            return VfsStatus.MediaWriteProtected;
        VfsNode node = handle.Node;
        if (handle.IsMarker || node.Kind == NodeKind.Synthetic)
            return VfsStatus.AccessDenied;
        VfsStatus check = CheckWritable(handle, PolicyOperations.SetInfo);
        if (check != VfsStatus.Success)
            return check;

        try
        {
            if (!await _policy.CheckAccessAsync(handle.Caller, ProcessAccessKind.Write, null, cancellationToken).ConfigureAwait(false))
                return VfsStatus.AccessDenied;

            if (info.PosixMode is { } mode)
                _posixModes.Set(GetPath(node), mode);

            const NodeAttributes Changeable = NodeAttributes.ReadOnly | NodeAttributes.Hidden | NodeAttributes.System
                | NodeAttributes.Archive | NodeAttributes.Temporary | NodeAttributes.NotContentIndexed;
            DateTimeOffset now = _time.GetUtcNow();
            lock (_tree)
            {
                if (info.Attributes is { } attributes)
                    node.Attributes = attributes == NodeAttributes.Normal ? NodeAttributes.None : attributes & Changeable;
                if (info.CreationTime is { } creation)
                    node.CreationTime = creation;
                if (info.LastAccessTime is { } access)
                    node.LastAccessTime = access;
                if (info.LastWriteTime is { } write)
                    node.LastWriteTime = write;
                node.ChangeTime = info.ChangeTime ?? now;
            }

            UploadRecord? record = null;
            if (node.File is { } state)
            {
                lock (state.Gate)
                    record = state.Upload;
            }

            if (record is not null)
            {
                lock (record.Gate)
                {
                    if (info.LastWriteTime is { } write)
                    {
                        record.Data.RequestedModifiedTime = write;
                        record.Data.Causes |= PendingUploadCauses.TimeChanged;
                    }

                    if (info.CreationTime is { } creation)
                        record.Data.CreationTime = creation;
                    record.JournalDirty = true;
                }

                if (info.LastWriteTime is not null && (Options.Write.Triggers & UploadTriggers.SetTime) != 0)
                {
                    if (ModeFor(record) == UploadMode.Deferred)
                    {
                        bool waiting;
                        lock (record.Gate)
                            waiting = record.DueAt is not null;
                        if (waiting)
                            ScheduleDeferred(record);
                    }
                    else
                    {
                        SaveRecord(record);
                        VfsStatus uploaded = await RunRoundAsync(record, UploadTrigger.SetTime, cancellationToken).ConfigureAwait(false);
                        if (uploaded != VfsStatus.Success)
                            return uploaded;
                    }
                }
            }
            else if (node.Kind == NodeKind.Remote && Options.Write.PreserveModifiedTime && (info.LastWriteTime is not null || info.CreationTime is not null))
            {
                await PushTimesAsync(node, info, cancellationToken).ConfigureAwait(false);
            }

            RecordActivity(handle, FileOperationKind.SetBasicInfo, GetPath(node), 0, null, VfsStatus.Success, _time.GetTimestamp());
            return GetHandleInfo(handle);
        }
        catch (Exception ex)
        {
            return Fail(ex, StorageContext.Change);
        }
    }

    /// <summary>Stores times a program set in the storage, where the storage can keep them; otherwise they stay local.</summary>
    private async ValueTask PushTimesAsync(VfsNode node, BasicInfo info, CancellationToken cancellationToken)
    {
        ProviderInfo provider = ProviderInfo;
        DateTimeOffset? modified = provider.Can(ProviderCapabilities.SetModifiedTime) ? info.LastWriteTime : null;
        DateTimeOffset? created = provider.Can(ProviderCapabilities.SetCreatedTime) ? info.CreationTime : null;
        if (modified is null && created is null)
            return;

        try
        {
            ItemId id = await EnsureIdAsync(node, cancellationToken).ConfigureAwait(false);
            StorageItem item = await CallAsync((p, ct) => p.SetTimesAsync(id, modified, created, ct), StorageContext.Change, cancellationToken).ConfigureAwait(false);
            lock (_tree)
                node.Remote = item;
        }
        catch (StorageException ex)
        {
            _logger.LogDebug("The storage did not take the times of an item ({Kind}); they are kept locally.", ex.Kind);
        }
    }

    internal async ValueTask<VfsResult<NodeInfo>> FlushHandleAsync(VfsFileHandle handle, CancellationToken cancellationToken,
        bool syncToStorage = false, bool closingDescriptor = false)
    {
        VfsNode node = handle.Node;
        if (handle.IsDirectory || IsReadOnly || handle.IsMarker || node.File is not { } state
            || (closingDescriptor && !handle.CanWrite))
            return GetHandleInfo(handle);

        try
        {
            StagedContent? staged;
            UploadRecord? record;
            lock (state.Gate)
            {
                staged = state.Staged;
                record = state.Upload;
            }

            if (record is null)
            {
                staged?.Flush();
                return GetHandleInfo(handle);
            }

            if (!SaveRecord(record, flushData: true))
                return VfsStatus.IoDeviceError;
            bool commitOnFlush = (closingDescriptor || (Options.Write.Triggers & UploadTriggers.Flush) != 0)
                && ModeFor(record) == UploadMode.Synchronous;
            if (syncToStorage || commitOnFlush)
            {
                VfsStatus status = await RunRoundAsync(record, UploadTrigger.Flush, cancellationToken).ConfigureAwait(false);
                if (status != VfsStatus.Success)
                    return status;
            }

            RecordActivity(handle, FileOperationKind.Flush, GetPath(node), 0, null, VfsStatus.Success, _time.GetTimestamp());
            return GetHandleInfo(handle);
        }
        catch (Exception ex)
        {
            return ex is VfsException or OperationCanceledException ? Fail(ex, StorageContext.Upload) : StatusMapper.MapLocal(ex);
        }
    }

    // ------------------------------------------------------------------ folder listings

    internal async ValueTask<VfsResult<DirectoryPage>> ReadDirectoryAsync(VfsFileHandle handle, DirectoryQuery query, CancellationToken cancellationToken)
    {
        if (!handle.IsDirectory)
            return VfsStatus.NotADirectory;
        if (query.MaxEntries < 0)
            return VfsStatus.InvalidParameter;
        VfsNode folder = handle.Node;
        lock (_tree)
        {
            if (folder.Removed && !ReferenceEquals(folder, _root))
                return VfsStatus.FileDeleted;
        }

        long started = _time.GetTimestamp();
        try
        {
            List<DirectoryEntry>? snapshot;
            bool fromCache;
            lock (handle.ReadGate)
            {
                snapshot = query.Marker is null ? null : handle.Snapshot;
                fromCache = handle.SnapshotFromCache;
            }

            if (snapshot is null)
            {
                if (!await _policy.CheckAccessAsync(handle.Caller, ProcessAccessKind.Read, GetPath(folder), cancellationToken).ConfigureAwait(false))
                    return VfsStatus.AccessDenied;
                (snapshot, fromCache) = await TakeSnapshotAsync(handle, cancellationToken).ConfigureAwait(false);
                lock (handle.ReadGate)
                {
                    handle.Snapshot = snapshot;
                    handle.SnapshotFromCache = fromCache;
                }
            }

            int start = 0;
            if (query.Marker is { } marker && marker is not "." and not "..")
            {
                start = snapshot.Count;
                for (int i = 0; i < snapshot.Count; i++)
                {
                    if (CompareNames(snapshot[i].Name, marker) > 0)
                    {
                        start = i;
                        break;
                    }
                }
            }

            var entries = new List<DirectoryEntry>();
            int index = start;
            for (; index < snapshot.Count; index++)
            {
                if (query.MaxEntries > 0 && entries.Count >= query.MaxEntries)
                    break;
                DirectoryEntry entry = snapshot[index];
                if (query.Pattern is { } pattern && !WildcardMatcher.IsMatch(pattern, entry.Name, Options.Names.CaseSensitive))
                    continue;
                entries.Add(entry);
            }

            bool end = index >= snapshot.Count;
            if (Options.Monitoring.IncludeMetadataOperations)
                RecordActivity(handle, FileOperationKind.ListDirectory, GetPath(folder), 0, null, VfsStatus.Success, started);
            return new DirectoryPage { Entries = entries, EndOfDirectory = end, FromCache = fromCache };
        }
        catch (Exception ex)
        {
            return Fail(ex, StorageContext.Lookup);
        }
    }

    private int CompareNames(string a, string b)
    {
        int result = _names.Compare(a, b);
        return result != 0 ? result : string.CompareOrdinal(a, b);
    }

    private async ValueTask<(List<DirectoryEntry> Entries, bool FromCache)> TakeSnapshotAsync(VfsFileHandle handle, CancellationToken cancellationToken)
    {
        VfsNode folder = handle.Node;
        bool fromCache = false;
        try
        {
            await EnsureListingAsync(folder, cancellationToken, forceForeground: false, handle.Caller).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is StorageException or VfsException && FolderListed(folder))
        {
            // The refresh failed: the last known listing is served.
            _logger.LogDebug("A folder refresh failed ({Type}); the cached listing is served.", ex.GetType().Name);
            fromCache = true;
        }

        var entries = new List<DirectoryEntry>();
        var visible = new List<VfsNode>();
        lock (_tree)
        {
            folder.LastUsed = _time.GetUtcNow();
            fromCache |= folder.RefreshQueued || IsListingExpired(folder, _time.GetUtcNow());
            if (folder.Children is not null)
            {
                foreach (VfsNode child in folder.Children.Values)
                {
                    if (!child.Removed && (child.Flags & NodeFlags.HiddenFromListing) == 0)
                        visible.Add(child);
                }
            }
        }

        foreach (VfsNode child in visible)
        {
            string name;
            lock (_tree)
                name = child.Name;
            FilePolicyDecision decision = _policy.Evaluate(handle.Caller, name, child.IsDirectory, PolicyOperations.List);
            if (decision.Has(FilePolicyEffects.ReportNotFound) || decision.Has(FilePolicyEffects.HideFromListing) || decision.Has(FilePolicyEffects.DenyAccess))
                continue;
            lock (_tree)
            {
                if (!child.Removed)
                    entries.Add(new DirectoryEntry(child.Name, BuildInfoLocked(child, decision.Has(FilePolicyEffects.ReportOffline) || handle.Decision.Has(FilePolicyEffects.ReportOffline))));
            }
        }

        entries.Sort((a, b) => CompareNames(a.Name, b.Name));
        return (entries, fromCache);
    }

    private bool FolderListed(VfsNode folder)
    {
        lock (_tree)
            return folder.Listed;
    }

    internal async ValueTask<VfsResult<DirectoryEntry>> GetChildAsync(VfsFileHandle handle, string name, CancellationToken cancellationToken)
    {
        if (!handle.IsDirectory)
            return VfsStatus.NotADirectory;
        if (name.Length == 0 || name.Contains(VfsPath.Separator, StringComparison.Ordinal))
            return VfsStatus.ObjectNameInvalid;
        string path = VfsPath.Combine(GetPath(handle.Node), name);
        return await LookupAsync(path, handle.Opener, cancellationToken).ConfigureAwait(false);
    }
}
