using System.Globalization;
using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;
using Drivio.Core.Storage;
using Drivio.Vfs.Common;
using Drivio.Vfs.Content;
using Drivio.Vfs.Metadata;
using Drivio.Vfs.Policy;
using Drivio.Vfs.Upload;

namespace Drivio.Vfs.Volume;

/// <summary>Background work: the ticker (indicators, deferred uploads, journal, maintenance, health check, locks), change detection, background listing refresh.</summary>
internal sealed partial class VfsVolume
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan MaintenanceInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SpaceRefreshInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PendingSpaceRetryInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RefreshWarningInterval = TimeSpan.FromMinutes(1);

    private readonly Lock _backgroundGate = new();
    private readonly HashSet<Task> _backgroundTasks = [];
    private readonly Lock _refreshGate = new();
    private readonly LinkedList<(VfsNode Folder, string? Process)> _refreshQueue = new();
    private readonly Dictionary<string, int> _refreshPerProcess = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _refreshSignal = new(0, 1);
    private AdaptiveInterval? _pollInterval;
    private long? _lastQueueWarning;
    private long _lastHealthCheck;
    private long _lastMaintenance;
    private long _lastJournalFlush;
    private int _changesFound;

    private void StartBackground()
    {
        RunBackground(TickerLoopAsync);
        RunBackground(RefreshWorkerAsync);
        if (Options.ChangeDetection.Enabled)
            RunBackground(ChangeDetectionLoopAsync);
    }

    /// <summary>Runs work in the background until the volume stops; failures are logged, never thrown.</summary>
    internal void RunBackground(Func<CancellationToken, Task> work)
    {
        if (IsDisposed)
            return;
        Task task = Task.Run(async () =>
        {
            try
            {
                await work(Lifetime).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
            {
                // The volume stops.
            }
            catch (VfsException ex) when (ex.Status == VfsStatus.VolumeDismounted)
            {
                // The volume stops.
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Background work of drive {DriveId} failed.", _driveId);
            }
        });

        lock (_backgroundGate)
            _backgroundTasks.Add(task);
        task.ContinueWith(
            finished =>
            {
                lock (_backgroundGate)
                    _backgroundTasks.Remove(finished);
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task StopBackgroundAsync()
    {
        Task[] tasks;
        lock (_backgroundGate)
            tasks = [.. _backgroundTasks];
        lock (_refreshGate)
        {
            foreach ((VfsNode folder, _) in _refreshQueue)
                folder.RefreshQueued = false;
            _refreshQueue.Clear();
            _refreshPerProcess.Clear();
        }

        try
        {
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("Background work of drive {DriveId} did not stop in time.", _driveId);
        }
    }

    // ------------------------------------------------------------------ the ticker

    private async Task TickerLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TickInterval, _time);
        _lastMaintenance = _time.GetTimestamp();
        _lastHealthCheck = _time.GetTimestamp();
        long lastMetadataFlush = _time.GetTimestamp();
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                Tick();
                long now = _time.GetTimestamp();
                if (_time.GetElapsedTime(lastMetadataFlush, now) >= TimeSpan.FromSeconds(5))
                {
                    lastMetadataFlush = now;
                    await FlushMetadataAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "A maintenance tick of drive {DriveId} failed.", _driveId);
            }
        }
    }

    private void Tick()
    {
        long now = _time.GetTimestamp();
        DecayIndicators();
        foreach ((FileState state, _) in ActiveFiles())
        {
            VfsFileHandle[] handles;
            lock (state.Gate)
                handles = [.. state.Handles];
            foreach (VfsFileHandle handle in handles)
                FlushAccumulated(handle, onlyStale: true);
        }

        KickUploads();

        if (_time.GetElapsedTime(_lastJournalFlush, now) >= TimeSpan.FromSeconds(1))
        {
            _lastJournalFlush = now;
            foreach (UploadRecord record in UploadsSnapshot())
            {
                bool dirty;
                lock (record.Gate)
                    dirty = record.JournalDirty || (record.Staged is { } staged && staged.Size != record.Data.LocalSize);
                if (dirty)
                    SaveRecord(record);
            }
        }

        if (_time.GetElapsedTime(_lastMaintenance, now) >= MaintenanceInterval)
        {
            _lastMaintenance = now;
            RunMaintenance();
        }

        bool mounted;
        lock (_stateGate)
            mounted = _mount is not null && _pause is null;
        long lastSpace = Volatile.Read(ref _lastSpaceRefresh);
        TimeSpan spaceInterval = GetSpace().State == CapacityState.Pending ? PendingSpaceRetryInterval : SpaceRefreshInterval;
        if (mounted && ProviderInfo.Can(ProviderCapabilities.SpaceInfo)
            && (lastSpace == long.MinValue || _time.GetElapsedTime(lastSpace, now) >= spaceInterval))
            RequestSpaceRefresh();

        TimeSpan health = Options.HealthCheckInterval;
        if (health > TimeSpan.Zero && _time.GetElapsedTime(_lastHealthCheck, now) >= health && PauseReason is null)
        {
            _lastHealthCheck = now;
            RunBackground(HealthCheckAsync);
        }
    }

    /// <summary>Applies lifetimes and the size bound, releases idle listings, checks the cache disk, renews locks.</summary>
    internal CacheDeleteResult RunMaintenance()
    {
        CacheDeleteResult result = _content.Trim(ContentRetention.From(Options.Cache), IsProtected, sessionEnd: false);
        if (result.DeletedFiles > 0)
            _logger.LogDebug("Cache maintenance of drive {DriveId} dropped {Count} files.", _driveId, result.DeletedFiles);
        _content.PersistAll(closeFiles: false);
        EnforceMetadataBudget();
        MarkMetadataDirty();
        _disk.Check();
        RenewLocks();
        return result;
    }

    private bool IsProtected(CacheEntry entry)
    {
        lock (_tree)
        {
            if (_byId.TryGetValue(entry.Id, out VfsNode? node) && node.File is { } state)
            {
                lock (state.Gate)
                    return state.Handles.Count > 0 || ReferenceEquals(state.Cache, entry);
            }
        }

        return false;
    }

    private void RenewLocks()
    {
        TimeSpan lease = Options.FileLocks.LeaseDuration;
        DateTimeOffset now = _time.GetUtcNow();
        foreach ((VfsNode node, FileState state) in OpenNodes())
        {
            Core.Storage.FileLock? held;
            lock (state.Gate)
                held = state.HeldLock;
            if (held?.ExpiresUtc is not { } expires || expires - now > lease / 2)
                continue;
            IFileLockOperations? locks = _provider.Current.GetFeature<IFileLockOperations>();
            ItemId id;
            string path;
            lock (_tree)
            {
                id = node.Id;
                path = GetPathLocked(node);
            }

            if (locks is null || id.IsEmpty)
                continue;
            RunBackground(async ct =>
            {
                try
                {
                    Core.Storage.FileLock renewed = await CallAsync((_, c) => locks.RefreshLockAsync(id, held.Token, lease, c), StorageContext.Lock, ct).ConfigureAwait(false);
                    bool current;
                    lock (state.Gate)
                    {
                        current = ReferenceEquals(state.HeldLock, held);
                        if (current)
                            state.HeldLock = renewed;
                    }

                    if (current)
                        RememberHeldLock(id, path, renewed);
                }
                catch (StorageException ex) when (ex.Kind == StorageErrorKind.Conflict)
                {
                    // The lock expired or was broken: the file is no longer protected by it.
                    bool current;
                    lock (state.Gate)
                    {
                        current = ReferenceEquals(state.HeldLock, held);
                        if (current)
                            state.HeldLock = null;
                    }

                    if (current)
                    {
                        lock (_tree)
                            node.Flags &= ~NodeFlags.LockedByThisDrive;
                        ForgetHeldLock(id);
                    }

                    _logger.LogWarning("A collaboration lock of drive {DriveId} lapsed before it could be renewed.", _driveId);
                }
                catch (Exception ex) when (ex is StorageException or VfsException)
                {
                    _logger.LogWarning("A collaboration lock could not be renewed ({Type}).", ex.GetType().Name);
                }
            });
        }
    }

    private async Task HealthCheckAsync(CancellationToken cancellationToken)
    {
        try
        {
            await CallAsync((p, ct) => p.GetRootAsync(ct).AsTask(), StorageContext.Lookup, cancellationToken, retries: 0).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is StorageException or VfsException)
        {
            _logger.LogInformation("The health check of drive {DriveId} failed ({Type}).", _driveId, ex.GetType().Name);
        }
    }

    // ------------------------------------------------------------------ change detection

    private async Task ChangeDetectionLoopAsync(CancellationToken cancellationToken)
    {
        ChangeDetectionOptions options = Options.ChangeDetection;
        _pollInterval = new AdaptiveInterval(options.MinInterval, options.MaxInterval, options.Interval);
        string? cursor = MetadataCursor;
        while (!cancellationToken.IsCancellationRequested)
        {
            cursor = MetadataCursor;
            await WaitWhilePausedAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (ProviderInfo.Can(ProviderCapabilities.ChangeFeed) && _provider.Current.Changes is not null)
                {
                    if (cursor is null)
                    {
                        cursor = await CallAsync<string?>(async (provider, ct) => provider.Changes is { } feed
                            ? await feed.GetCurrentCursorAsync(ct).ConfigureAwait(false) : null, StorageContext.Lookup, cancellationToken).ConfigureAwait(false);
                        if (cursor is null)
                            continue;
                        MarkAllListingsStale();
                        SetMetadataCursor(cursor);
                        continue;
                    }

                    if (options.UsePushChannel && ProviderInfo.Can(ProviderCapabilities.ChangeLongPoll))
                    {
                        if (!await WaitForChangesOnCurrentProviderAsync(cursor, cancellationToken).ConfigureAwait(false))
                            continue;
                    }
                    else
                    {
                        await Task.Delay(_pollInterval.Current, _time, cancellationToken).ConfigureAwait(false);
                    }

                    int found = 0;
                    for (int page = 0; ; page++)
                    {
                        string from = cursor;
                        ChangeBatch? batch = await CallAsync<ChangeBatch?>(async (provider, ct) => provider.Changes is { } feed
                            ? await feed.GetChangesAsync(from, ct).ConfigureAwait(false) : null, StorageContext.Lookup, cancellationToken).ConfigureAwait(false);
                        if (batch is null)
                            break;
                        // A feed that returns no cursor, repeats the same cursor while claiming more, or never
                        // stops paging would spin forever: drop the cursor and resync from a fresh listing.
                        if (string.IsNullOrEmpty(batch.NextCursor) || (batch.HasMore && batch.NextCursor == from) || page >= 10_000)
                        {
                            _logger.LogWarning("Change detection of drive {DriveId} did not advance its cursor; it is resynced.", _driveId);
                            cursor = null;
                            SetMetadataCursor(null);
                            MarkAllListingsStale();
                            break;
                        }

                        cursor = batch.NextCursor;
                        found += ApplyChangeBatch(batch);
                        SetMetadataCursor(cursor);
                        if (!batch.HasMore)
                            break;
                    }

                    if (found > 0)
                        _pollInterval.Reset();
                    else
                        _pollInterval.OnQuiet();
                }
                else
                {
                    await Task.Delay(_pollInterval.Current, _time, cancellationToken).ConfigureAwait(false);
                    int before = Volatile.Read(ref _changesFound);
                    foreach (VfsNode folder in FoldersInUse(options.MaxInterval + options.MaxInterval))
                    {
                        if (PauseReason is not null)
                            break;
                        await EnsureListingAsync(folder, cancellationToken, forceForeground: true).ConfigureAwait(false);
                    }

                    if (Volatile.Read(ref _changesFound) != before)
                        _pollInterval.Reset();
                    else
                        _pollInterval.OnQuiet();
                }
            }
            catch (Exception ex) when (ex is StorageException or VfsException or IOException && !cancellationToken.IsCancellationRequested)
            {
                // A failing poll never disturbs the mounted drive: it is logged and retried later.
                _logger.LogWarning("Change detection of drive {DriveId} failed ({Type}); it is retried later.", _driveId, ex.GetType().Name);
                if (ex is StorageException { Kind: StorageErrorKind.Conflict })
                {
                    cursor = null;
                    SetMetadataCursor(null);
                    MarkAllListingsStale();
                }
                await Task.Delay(_pollInterval.Current, _time, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> WaitForChangesOnCurrentProviderAsync(string cursor, CancellationToken cancellationToken)
    {
        using ProviderHolder.Lease lease = _provider.Acquire();
        IStorageProvider provider = lease.Provider;
        if (!provider.Info.Can(ProviderCapabilities.ChangeLongPoll) || provider.Changes is not { } feed)
            return false;

        using CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.Retirement);
        try
        {
            await feed.WaitForChangesAsync(cursor, provider.Info.ChangeDetection.LongPollTimeout, wait.Token).ConfigureAwait(false);
            return !lease.Retirement.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (lease.Retirement.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>Applies one batch of the change feed to the tree and reports what Windows must learn.</summary>
    internal int ApplyChangeBatch(ChangeBatch batch)
    {
        if (batch.ResetRequired)
        {
            MarkAllListingsStale();
            return 1;
        }

        var changes = new List<VolumeChange>();
        var refresh = new HashSet<VfsNode>();
        bool unknownLocation = false;
        lock (_tree)
        {
            foreach (Change change in batch.Changes)
            {
                _byId.TryGetValue(change.Id, out VfsNode? node);
                if (node is not null && (node.Removed || HasPendingUpload(node) || node.DeferredRemote is not null))
                {
                    if (node.Parent is { } parentOfPending)
                        parentOfPending.ListingStale = true;
                    continue;
                }

                if (change.Kind == ChangeKind.Deleted)
                {
                    if (node is null || node.Parent is null)
                        continue;
                    string path = GetPathLocked(node);
                    VfsNode parent = node.Parent;
                    RemoveSubtreeLocked(node);
                    _content.Discard(change.Id);
                    changes.Add(VolumeChange.Removed(path, node.IsDirectory));
                    parent.Negative?.Clear();
                    continue;
                }

                StorageItem? item = change.Item;
                if (item is null)
                {
                    if (node?.Parent is { } parentToList)
                    {
                        parentToList.ListingStale = true;
                        refresh.Add(parentToList);
                    }
                    else if (node is null)
                    {
                        // The feed omitted the item's parent, so any cached folder may contain it.
                        unknownLocation = true;
                    }

                    continue;
                }

                if (node is null)
                {
                    if (item.ParentId is { } parentId && _byId.TryGetValue(parentId, out VfsNode? newParent) && newParent.Listed)
                    {
                        newParent.ListingStale = true;
                        refresh.Add(newParent);
                    }
                    else if (item.ParentId is null)
                    {
                        unknownLocation = true;
                    }

                    continue;
                }

                if (item.ParentId is null && node.Parent is not null)
                {
                    // A change without location could be a move between cached folders.
                    unknownLocation = true;
                }

                VfsNode? currentParent = node.Parent;
                bool moved = item.ParentId is { } p && currentParent is not null && currentParent.Id != p;
                bool renamed = !string.Equals(item.Name, node.RemoteName, StringComparison.Ordinal);
                if (moved || renamed)
                {
                    if (currentParent is not null)
                    {
                        currentParent.ListingStale = true;
                        refresh.Add(currentParent);
                    }

                    if (moved && item.ParentId is { } target && _byId.TryGetValue(target, out VfsNode? destination))
                    {
                        destination.ListingStale = true;
                        refresh.Add(destination);
                    }

                    continue;
                }

                // Compared with the remote facts seen last: the feed's echo of this drive's own upload is no change.
                (bool contentChanged, bool visibleChanged) = ApplyReportedItemLocked(node, item, keepLocalTimes: false, fromListing: true);
                if (contentChanged || visibleChanged)
                {
                    changes.Add(VolumeChange.Modified(GetPathLocked(node)));
                    if (contentChanged && !node.IsDirectory)
                        InvalidateContentLocked(node);
                }
            }

            foreach (VfsNode folder in refresh)
            {
                if (folder.Listed)
                    QueueRefreshLocked(folder, null);
            }

            if (unknownLocation)
                MarkAllListingsStaleLocked();
        }

        if (changes.Count > 0)
        {
            Interlocked.Increment(ref _changesFound);
            _hub.Changes(changes);
        }

        return changes.Count + refresh.Count + (unknownLocation ? 1 : 0);
    }

    // ------------------------------------------------------------------ background listing refresh

    internal int RefreshQueueLength
    {
        get
        {
            lock (_refreshGate)
                return _refreshQueue.Count;
        }
    }

    private (int Total, IReadOnlyList<ListingRefreshQueueEntry> PerProcess) RefreshQueueSnapshot()
    {
        lock (_refreshGate)
        {
            return (_refreshQueue.Count, _refreshPerProcess
                .Where(p => p.Value > 0)
                .OrderByDescending(p => p.Value)
                .Select(p => new ListingRefreshQueueEntry(p.Key.Length == 0 ? null : p.Key, p.Value))
                .ToArray());
        }
    }

    /// <summary>Queues a folder for a background refresh (the caller holds the tree lock).</summary>
    private void QueueRefreshLocked(VfsNode folder, CallerInfo? caller)
    {
        if (folder.RefreshQueued || IsDisposed)
            return;
        folder.RefreshQueued = true;
        string process = caller?.ImageName ?? string.Empty;
        int length;
        (VfsNode Folder, string? Process)? dropped = null;
        lock (_refreshGate)
        {
            if (_refreshQueue.Count == 0 && _refreshSignal.CurrentCount == 0)
                _refreshSignal.Release();

            _refreshQueue.AddLast((folder, process));
            _refreshPerProcess[process] = _refreshPerProcess.GetValueOrDefault(process) + 1;
            int limit = Options.Metadata.RefreshQueueLimit;
            if (limit > 0 && _refreshQueue.Count > limit && _refreshQueue.First is { } oldest)
            {
                dropped = oldest.Value;
                _refreshQueue.RemoveFirst();
                DecrementProcess(oldest.Value.Process);
            }

            length = _refreshQueue.Count;
        }

        if (dropped is { } item)
            item.Folder.RefreshQueued = false;
        WarnIfOverloaded(length, caller);
    }

    private void DecrementProcess(string? process)
    {
        string key = process ?? string.Empty;
        int count = _refreshPerProcess.GetValueOrDefault(key) - 1;
        if (count <= 0)
            _refreshPerProcess.Remove(key);
        else
            _refreshPerProcess[key] = count;
    }

    private void WarnIfOverloaded(int length, CallerInfo? caller)
    {
        MetadataOptions options = Options.Metadata;
        int threshold = options.RefreshQueueWarningThreshold;
        int step = Math.Max(1, options.RefreshQueueWarningStep);
        if (length < threshold || (length - threshold) % step != 0)
            return;

        string? process;
        lock (_refreshGate)
        {
            long now = _time.GetTimestamp();
            if (_lastQueueWarning is { } last && _time.GetElapsedTime(last, now) < RefreshWarningInterval)
                return;
            _lastQueueWarning = now;
            process = _refreshPerProcess.OrderByDescending(p => p.Value).FirstOrDefault().Key;
        }
        _logger.LogWarning("Drive {DriveId} has {Length} folders waiting for a background refresh, mostly for {Process}.", _driveId, length, process);
        _hub.Notification(EngineNotification.Create(EngineNotificationKind.ListingRefreshOverloaded, _driveId, _time) with
        {
            ProcessName = string.IsNullOrEmpty(process) ? caller?.ImageName : process,
            ProcessId = caller?.ProcessId,
            Arguments = new Dictionary<string, string>(StringComparer.Ordinal) { [FileSystemStringKeys.Arguments.QueueLength] = length.ToString(CultureInfo.InvariantCulture) },
        });
    }

    private async Task RefreshWorkerAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await _refreshSignal.WaitAsync(cancellationToken).ConfigureAwait(false);
            while (TakeNextRefresh() is { } folder)
            {
                await WaitWhilePausedAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (!folder.Removed)
                        await EnsureListingAsync(folder, cancellationToken, forceForeground: true, skipFresh: true).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is StorageException or VfsException && !cancellationToken.IsCancellationRequested)
                {
                    // The old listing stays; the folder is refreshed again later.
                    _logger.LogDebug("A background folder refresh failed ({Type}); it is retried.", ex.GetType().Name);
                    lock (_tree)
                        folder.ListingStale = true;
                    RunBackground(async ct =>
                    {
                        await Task.Delay(TimeSpan.FromSeconds(5), _time, ct).ConfigureAwait(false);
                        lock (_tree)
                        {
                            folder.RefreshQueued = false;
                            if (!folder.Removed && folder.Listed)
                                QueueRefreshLocked(folder, null);
                        }
                    });
                    continue;
                }

                lock (_tree)
                    folder.RefreshQueued = false;
            }
        }
    }

    private VfsNode? TakeNextRefresh()
    {
        lock (_refreshGate)
        {
            if (_refreshQueue.First is not { } first)
                return null;
            _refreshQueue.RemoveFirst();
            DecrementProcess(first.Value.Process);
            return first.Value.Folder;
        }
    }

    /// <summary>Opening a folder checks it for remote changes when its last check is older than the minimum interval.</summary>
    private void CheckFolderOnOpen(VfsNode folder, CallerInfo caller)
    {
        _pollInterval?.Reset();
        lock (_tree)
        {
            if (!folder.Listed)
                return;
            if (_time.GetUtcNow() - folder.ListedAt < Options.ChangeDetection.MinInterval)
                return;
            folder.ListingStale = true;
            if (Options.Metadata.ListingRefresh == ListingRefreshMode.Background)
                QueueRefreshLocked(folder, caller);
        }
    }

    /// <summary>Files kept only locally do not outlive the session.</summary>
    private void ClearLocalArea()
    {
        try
        {
            if (System.IO.Directory.Exists(_locations.LocalDirectory))
            {
                foreach (string file in System.IO.Directory.EnumerateFiles(_locations.LocalDirectory))
                    AtomicFile.TryDelete(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "The local-only area could not be emptied.");
        }
    }
}
