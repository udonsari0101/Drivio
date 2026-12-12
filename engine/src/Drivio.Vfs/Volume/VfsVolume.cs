using System.Globalization;
using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;
using Drivio.Core.Storage;
using Drivio.Vfs.Common;
using Drivio.Vfs.Content;
using Drivio.Vfs.Metadata;
using Drivio.Vfs.Monitoring;
using Drivio.Vfs.Policy;
using Drivio.Vfs.Upload;

namespace Drivio.Vfs.Volume;

/// <summary>
/// The provider-neutral virtual file system of one connected drive: the file-system seam
/// (<see cref="IVirtualVolume"/>), the engine's monitor (<see cref="IVolumeMonitor"/>) and the session
/// controls (<see cref="IVirtualVolumeSession"/>) in one object.
/// </summary>
/// <remarks>
/// <para><b>Locks.</b> <c>_tree</c> guards the metadata tree (short, in-memory sections only, never across an
/// await). Each <see cref="FileState"/> and each <see cref="UploadRecord"/> has its own gate. Operations that
/// change the namespace are serialised per path by <c>_pathLocks</c>. No lock is held across a storage call.</para>
/// <para><b>Lifetime.</b> Created by <c>VfsVolumeFactory</c>; background work (maintenance, change detection,
/// listing refresh, deferred uploads, health check) runs until disposal.</para>
/// </remarks>
internal sealed partial class VfsVolume : IVirtualVolume, IVolumeMonitor, IVirtualVolumeSession, IDriveCacheView
{
    private readonly Guid _driveId;
    private readonly VolumeCacheLocations _locations;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly ObserverHub _hub;
    private readonly TransferTracker _transfers;
    private readonly PolicyEngine _policy;
    private readonly ContentStore _content;
    private readonly UploadJournal _journal;
    private readonly CheckOutJournal _checkOutJournal;
    private readonly DiskSpaceGuard _disk;
    private readonly IShellMarkerSource? _markerSource;
    private readonly IVolumeConnectionListener? _connectionListener;
    private readonly IVolumeChangeSink? _initialSink;
    private readonly ProviderHolder _provider;
    private readonly StringComparer _names;
    private readonly Lock _tree = new();
    private readonly VfsNode _root;
    private readonly Dictionary<ItemId, VfsNode> _byId = [];
    private readonly AsyncKeyedLock _pathLocks;
    private readonly TokenBucket _downloadBucket;
    private readonly TokenBucket _uploadBucket;
    private readonly SemaphoreSlim _downloadSlots;
    private readonly SemaphoreSlim _uploadSlots;
    private readonly int _uploadConcurrency;
    private readonly Lock _uploadsGate = new();
    private readonly Dictionary<long, UploadRecord> _uploads = [];
    private readonly Lock _stateGate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _replayGate = new(1, 1);
    private readonly SemaphoreSlim _spaceReadGate = new(1, 1);
    private readonly Action<VfsVolume>? _onDisposed;
    private readonly IDisposable? _initialSinkRegistration;

    private VolumeOptions _options;
    private VolumeFacts _facts;
    private VolumeSpace _space = VolumeSpace.Unknown;
    private VolumeMountInfo? _mount;
    private VolumePauseReason? _pause;
    private TaskCompletionSource _resumed = NewSignal(completed: true);
    private bool _problemReported;
    private JournalReplayResult? _replay;
    private long _nextIndex;
    private long _nextHandle;
    private int _nodeCount;
    private int _disposed;
    private long _lastSpaceRefresh = long.MinValue;
    private DateTimeOffset _lastRateLimitNotice;

    private readonly PosixModeStore _posixModes;

    public VfsVolume(
        VirtualVolumeRequest request,
        VolumeCacheLocations locations,
        StorageItem rootItem,
        ILoggerFactory loggerFactory,
        Action<VfsVolume>? onDisposed,
        Func<string, long?>? diskProbe = null,
        MetadataSnapshot? metadataSnapshot = null,
        string? initialMetadataCursor = null)
    {
        _driveId = request.DriveId;
        _options = request.Options;
        _locations = locations;
        _metadataFingerprint = request.MetadataDefinitionFingerprint;
        _metadataHasFeed = request.Provider.Changes is not null;
        _metadataCursor = metadataSnapshot?.ChangeCursor ?? initialMetadataCursor;
        _time = request.TimeProvider;
        _logger = loggerFactory.CreateLogger("Drivio.Vfs.Volume");
        _onDisposed = onDisposed;
        _markerSource = request.ShellMarkerSource;
        _connectionListener = request.ConnectionListener;
        _initialSink = request.ChangeSink;
        _lockStore = request.LockStore;
        _provider = new ProviderHolder(request.Provider);
        _names = VfsPath.GetComparer(request.Options.Names.CaseSensitive);
        _pathLocks = new AsyncKeyedLock(_names);
        _posixModes = new PosixModeStore(locations.IndexDirectory, request.DriveId, rootItem.Id,
            request.Options.Names.CaseSensitive, _logger);
        _hub = new ObserverHub(loggerFactory.CreateLogger("Drivio.Vfs.Activity"));
        if (request.Observer is not null)
            _hub.Subscribe(request.Observer);
        if (_initialSink is not null)
            _initialSinkRegistration = _hub.SubscribeChanges(_initialSink);
        _transfers = new TransferTracker(_driveId, _hub, _time, () => Options.Monitoring.ProgressInterval);
        _policy = new PolicyEngine(_driveId, request.Options.Policies, request.Options.ProcessAccess, request.ProcessResolver, request.AccessPrompt, _hub, _time, loggerFactory.CreateLogger("Drivio.Vfs.Policy"));
        _content = new ContentStore(locations.ContentDirectory, _time, loggerFactory.CreateLogger("Drivio.Vfs.Cache"));
        _journal = new UploadJournal(locations.StagingDirectory, loggerFactory.CreateLogger("Drivio.Vfs.Journal"));
        _checkOutJournal = new CheckOutJournal(locations.StagingDirectory, loggerFactory.CreateLogger("Drivio.Vfs.CheckOutJournal"));
        _disk = new DiskSpaceGuard(locations.DriveDirectory, _time, diskProbe)
        {
            MinFreeBytes = request.Options.Cache.MinFreeDiskSpaceBytes,
            WarningBytes = request.Options.Cache.LowDiskSpaceWarningBytes,
        };
        _disk.NearlyFull += OnCacheDiskNearlyFull;
        _downloadBucket = new TokenBucket(request.Options.Bandwidth.DownloadBytesPerSecond, _time);
        _uploadBucket = new TokenBucket(request.Options.Bandwidth.UploadBytesPerSecond, _time);
        ProviderLimits limits = request.Provider.Info.Limits;
        _downloadSlots = new SemaphoreSlim(Math.Max(1, Math.Min(request.Options.Read.MaxParallelDownloads, Math.Max(limits.MaxConcurrency, 1) * 2)));
        _uploadConcurrency = Math.Clamp(limits.MaxConcurrency, 1, 4);
        _uploadSlots = new SemaphoreSlim(_uploadConcurrency, _uploadConcurrency);

        bool readOnly = request.Options.ReadOnly || request.Provider.Info.IsReadOnly;
        _facts = new VolumeFacts
        {
            Label = request.Label ?? string.Empty,
            IsReadOnly = readOnly,
            CaseSensitiveSearch = request.Options.Names.CaseSensitive,
            SerialNumber = VolumeFacts.CreateSerialNumber(_driveId),
            CreationTime = request.CreationTime,
            ReparsePoints = false,
        };

        _root = new VfsNode(NextIndex(), isDirectory: true, NodeKind.Remote)
        {
            Id = rootItem.Id,
            Remote = rootItem,
            Name = string.Empty,
            RemoteName = rootItem.Name,
            ListingLifetime = request.Options.Metadata.ListingLifetime,
        };
        ApplyRemoteMetadata(_root, rootItem, keepLocalTimes: false);
        _byId[rootItem.Id] = _root;
        _nodeCount = 1;
        if (metadataSnapshot is not null && !TryRestoreMetadata(metadataSnapshot))
        {
            MetadataSnapshotStore.Drop(_locations.IndexDirectory);
            _metadataCursor = initialMetadataCursor;
        }
    }

    public Guid DriveId => _driveId;

    public VolumeOptions Options => Volatile.Read(ref _options);

    public VolumeFacts Facts => Volatile.Read(ref _facts);

    IVirtualVolume IVirtualVolumeSession.Volume => this;

    IVolumeMonitor IVirtualVolumeSession.Monitor => this;

    IDriveCacheView IVirtualVolumeSession.Cache => this;

    /// <inheritdoc/>
    public ValueTask ReserveTransferAsync(TransferDirection direction, int bytes, CancellationToken cancellationToken) =>
        direction == TransferDirection.Upload
            ? _uploadBucket.AcquireAsync(bytes, cancellationToken)
            : _downloadBucket.AcquireAsync(bytes, cancellationToken);

    public VolumePauseReason? PauseReason
    {
        get
        {
            lock (_stateGate)
                return _pause;
        }
    }

    public IStorageProvider Provider => _provider.Current;

    internal ContentStore Content => _content;

    internal UploadJournal Journal => _journal;

    internal ObserverHub Hub => _hub;

    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    private ProviderInfo ProviderInfo => _provider.Current.Info;

    private int BlockSize => Options.Read.BlockSizeBytes;

    private int AllocationUnit => Facts.AllocationUnitSize;

    private bool IsReadOnly => Facts.IsReadOnly;

    private CancellationToken Lifetime => _lifetime.Token;

    /// <summary>Loads cached content and starts background work. Called once by the factory.</summary>
    internal void Start()
    {
        ContentRetention retention = ContentRetention.From(Options.Cache);
        CacheDeleteResult dropped = _content.LoadExisting(retention, sessionStart: true);
        if (dropped.DeletedFiles > 0)
            _logger.LogInformation("Dropped {Count} cached files of an earlier session ({Bytes} bytes).", dropped.DeletedFiles, dropped.FreedBytes);
        _disk.Check();
        StartBackground();
    }

    // ------------------------------------------------------------------ IVirtualVolume: volume level

    public VolumeSpace GetSpace() => Volatile.Read(ref _space);

    public ReportedVolumeSpace GetReportedSpace(long? capacityOverrideBytes, int allocationUnitSize)
    {
        ReportedVolumeSpace? cache = _disk.CachedUsableSpace is { } usable
            ? new ReportedVolumeSpace(usable.Total, usable.Free)
            : null;
        return GetSpace().ToReported(capacityOverrideBytes, allocationUnitSize, cache);
    }

    public async ValueTask<VfsResult<VolumeSpace>> RefreshSpaceAsync(CancellationToken cancellationToken)
    {
        if (IsDisposed)
            return VfsStatus.VolumeDismounted;
        VolumeSpace before = GetSpace();
        bool entered = false;
        try
        {
            await _spaceReadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            entered = true;
            if (IsDisposed || cancellationToken.IsCancellationRequested)
                return IsDisposed ? VfsStatus.VolumeDismounted : VfsStatus.Cancelled;
            VolumeSpace current = GetSpace();
            if (!ReferenceEquals(before, current))
                return current.State == CapacityState.Unavailable ? VfsStatus.NotSupported : current;

            Volatile.Write(ref _lastSpaceRefresh, _time.GetTimestamp());
            if (!ProviderInfo.Can(ProviderCapabilities.SpaceInfo))
                return MarkSpaceUnavailable();

            SpaceInfo? info = await CallAsync((p, ct) => p.GetSpaceAsync(ct), StorageContext.Lookup, cancellationToken).ConfigureAwait(false);
            var space = new VolumeSpace
            {
                TotalBytes = KnownCapacityFigure(info?.TotalBytes),
                UsedBytes = KnownCapacityFigure(info?.UsedBytes),
                FreeBytes = KnownCapacityFigure(info?.FreeBytes),
                AsOf = _time.GetUtcNow(),
            };
            if (space.State == CapacityState.Unavailable)
                return MarkSpaceUnavailable();
            UpdateSpace(space);
            return space;
        }
        catch (Exception ex)
        {
            VfsStatus failure = Fail(ex, StorageContext.Lookup);
            return failure == VfsStatus.NotSupported ? MarkSpaceUnavailable() : failure;
        }
        finally
        {
            if (entered)
            {
                Volatile.Write(ref _lastSpaceRefresh, _time.GetTimestamp());
                _spaceReadGate.Release();
            }
        }
    }

    private static long? KnownCapacityFigure(long? value) => value is >= 0 and < long.MaxValue ? value : null;

    private VfsStatus MarkSpaceUnavailable()
    {
        UpdateSpace(new VolumeSpace { AsOf = _time.GetUtcNow() });
        return VfsStatus.NotSupported;
    }

    private void UpdateSpace(VolumeSpace space)
    {
        VolumeSpace previous = Interlocked.Exchange(ref _space, space);
        if (previous.State != space.State || previous.TotalBytes != space.TotalBytes
            || previous.UsedBytes != space.UsedBytes || previous.FreeBytes != space.FreeBytes)
        {
            _hub.SpaceChanged(space);
        }
    }

    public VolumeUsage GetUsage()
    {
        int handles = 0;
        int files = 0;
        int writers = 0;
        foreach ((FileState state, _) in ActiveFiles())
        {
            lock (state.Gate)
            {
                if (state.Handles.Count == 0)
                    continue;
                files++;
                handles += state.Handles.Count;
                if (state.Writers > 0)
                    writers++;
            }
        }

        handles += Volatile.Read(ref _openDirectoryHandles);
        int pending = 0;
        long pendingBytes = 0;
        int activeUploads = 0;
        int failedUploads = 0;
        foreach (UploadRecord record in UploadsSnapshot())
        {
            lock (record.Gate)
            {
                if (record.Finished)
                    continue;
                pending++;
                pendingBytes += Math.Max(0, (record.Staged?.Size ?? record.Data.LocalSize) - record.UploadedBytes);
                if (record.Data.State == PendingUploadState.Uploading)
                    activeUploads++;
                if (record.NeedsAttention)
                    failedUploads++;
            }
        }

        (long down, long up, int downloads, _) = _transfers.Speeds();
        return new VolumeUsage
        {
            OpenHandles = handles,
            OpenFiles = files,
            FilesOpenForWrite = writers,
            PendingUploads = pending,
            PendingUploadBytes = pendingBytes,
            FailedUploads = failedUploads,
            UploadBytesPerSecond = up,
            DownloadBytesPerSecond = down,
            ActiveUploads = activeUploads,
            ActiveDownloads = downloads,
            QueuedListingRefreshes = RefreshQueueLength,
        };
    }

    public ValueTask<VfsResult<VolumeFacts>> SetLabelAsync(string label, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(label);
        if (IsDisposed)
            return ValueTask.FromResult<VfsResult<VolumeFacts>>(VfsStatus.VolumeDismounted);
        if (IsReadOnly)
            return ValueTask.FromResult<VfsResult<VolumeFacts>>(VfsStatus.MediaWriteProtected);
        if (label.Length > EngineLimits.MaxVolumeLabelLength)
            return ValueTask.FromResult<VfsResult<VolumeFacts>>(VfsStatus.InvalidParameter);

        VolumeFacts facts;
        lock (_stateGate)
        {
            facts = _facts with { Label = label };
            Volatile.Write(ref _facts, facts);
        }

        _hub.Notification(EngineNotification.Create(EngineNotificationKind.VolumeLabelChanged, _driveId, _time) with
        {
            Arguments = new Dictionary<string, string>(StringComparer.Ordinal) { [FileSystemStringKeys.Arguments.Label] = label },
        });
        return ValueTask.FromResult<VfsResult<VolumeFacts>>(facts);
    }

    public IDisposable SubscribeChanges(IVolumeChangeSink sink) => _hub.SubscribeChanges(sink);

    public async ValueTask<VfsResult> OnMountedAsync(VolumeMountInfo info, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (IsDisposed)
            return VfsStatus.VolumeDismounted;
        lock (_stateGate)
            _mount = info;
        _logger.LogInformation("Drive {DriveId} mounted (network drive: {Network}, read-only: {ReadOnly}).", _driveId, info.IsNetworkDrive, info.IsReadOnly);

        try
        {
            await ReplayJournalAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return VfsStatus.Cancelled;
        }

        RequestSpaceRefresh();
        return VfsStatus.Success;
    }

    public ValueTask OnUnmountedAsync(UnmountReason reason)
    {
        lock (_stateGate)
            _mount = null;
        _logger.LogInformation("Drive {DriveId} unmounted ({Reason}).", _driveId, reason);
        return ValueTask.CompletedTask;
    }

    // ------------------------------------------------------------------ session controls

    public void Pause(VolumePauseReason reason)
    {
        lock (_stateGate)
        {
            if (_pause is null)
                _resumed = NewSignal(completed: false);
            _pause = reason;
        }

        _logger.LogInformation("Drive {DriveId} paused ({Reason}).", _driveId, reason);
    }

    public async ValueTask<VfsResult> ResumeAsync(IStorageProvider? provider, CancellationToken cancellationToken)
    {
        if (IsDisposed)
            return VfsStatus.VolumeDismounted;

        if (provider is not null)
        {
            try
            {
                await _provider.ReplaceAsync(provider, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return VfsStatus.Cancelled;
            }

            Volatile.Write(ref _facts, Facts with { IsReadOnly = Options.ReadOnly || provider.Info.IsReadOnly });
        }

        bool wasPaused;
        TaskCompletionSource signal;
        lock (_stateGate)
        {
            wasPaused = _pause is not null;
            _pause = null;
            _problemReported = false;
            signal = _resumed;
        }

        signal.TrySetResult();
        MarkAllListingsStale();
        if (wasPaused)
        {
            _logger.LogInformation("Drive {DriveId} resumed.", _driveId);
            _hub.Notification(EngineNotification.Create(EngineNotificationKind.ConnectionRestored, _driveId, _time));
        }

        RetryAfterReconnect();
        RetryIdleCheckOuts();
        RequestSpaceRefresh();
        if (_lockStore is not null && Volatile.Read(ref _replay) is not null)
            RunBackground(async ct => await ReleaseLeftoverLocksAsync(ct).ConfigureAwait(false));
        return VfsStatus.Success;
    }

    public void UpdateAccessPolicy(ProcessAccessPolicy policy) => _policy.UpdateAccessPolicy(policy);

    public bool TryUpdateOptions(VolumeOptionsUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (IsDisposed)
            return false;

        lock (_stateGate)
        {
            VolumeOptions current = _options;
            if (update.Cache is { } cache)
            {
                if (!string.Equals(Path.TrimEndingDirectorySeparator(cache.Directory), Path.TrimEndingDirectorySeparator(current.Cache.Directory), StringComparison.OrdinalIgnoreCase)
                    || cache.EncryptContent != current.Cache.EncryptContent)
                {
                    return false;
                }
            }

            if (update.MaxCachedItems is <= 0)
                return false;

            VolumeOptions next = current with
            {
                Cache = update.Cache ?? current.Cache,
                Metadata = update.MaxCachedItems is { } max ? current.Metadata with { MaxCachedItems = max } : current.Metadata,
            };
            if (next.Validate().Count > 0)
                return false;
            Volatile.Write(ref _options, next);
            _disk.MinFreeBytes = next.Cache.MinFreeDiskSpaceBytes;
            _disk.WarningBytes = next.Cache.LowDiskSpaceWarningBytes;
        }

        return true;
    }

    // ------------------------------------------------------------------ disposal

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _logger.LogInformation("Drive {DriveId} volume is stopping.", _driveId);
        _lifetime.Cancel();
        lock (_stateGate)
            _resumed.TrySetResult();

        await StopBackgroundAsync().ConfigureAwait(false);
        await FlushMetadataAsync(force: true).ConfigureAwait(false);

        // Running uploads stop; their data stays in staging and their records in the journal.
        foreach (UploadRecord record in UploadsSnapshot())
        {
            CancellationTokenSource? run;
            lock (record.Gate)
                run = record.RunCancellation;
            try
            {
                run?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The run ended meanwhile.
            }

            record.Transfer?.Cancelled(TransferStopReason.DriveStopping);
            SaveRecord(record);
        }

        foreach (UploadRecord record in UploadsSnapshot())
        {
            // Wait until the run released the record, so that no upload writes after disposal.
            try
            {
                await record.RunGate.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }
        }

        foreach (FileState state in OpenStates())
        {
            StagedContent? staged;
            StagedContent[] retired;
            CacheEntry? entry;
            NativeExportFile[] nativeExports;
            lock (state.Gate)
            {
                staged = state.Staged;
                retired = [.. state.RetiredCleanStaged];
                state.RetiredCleanStaged.Clear();
                entry = state.Cache;
                state.Cache = null;
                nativeExports = [.. state.Handles.Select(handle => handle.NativeExport).OfType<NativeExportFile>()];
            }

            foreach (NativeExportFile export in nativeExports)
                export.Dispose();
            staged?.Dispose();
            foreach (StagedContent old in retired)
                old.Delete();
            if (entry is not null)
            {
                lock (entry.Gate)
                    entry.Users = 0;
                try
                {
                    entry.Downloads.Cancel();
                }
                catch (AggregateException ex)
                {
                    _logger.LogDebug(ex, "Cancelling downloads raised callbacks that failed.");
                }
            }
        }

        _content.PersistAll(closeFiles: true);
        ContentRetention retention = ContentRetention.From(Options.Cache);
        CacheDeleteResult dropped = _content.Trim(retention, _ => false, sessionEnd: true);
        if (dropped.DeletedFiles > 0)
            _logger.LogInformation("Dropped {Count} cached files at disconnect.", dropped.DeletedFiles);

        ClearLocalArea();
        _initialSinkRegistration?.Dispose();
        _onDisposed?.Invoke(this);
        _logger.LogInformation("Drive {DriveId} volume stopped.", _driveId);
    }

    // ------------------------------------------------------------------ storage calls

    /// <summary>
    /// Runs one storage call: checks the pause, applies the request time-out, refreshes an expired session once,
    /// repeats retryable metadata failures a few times, and reports connectivity problems.
    /// </summary>
    internal Task<T> CallAsync<T>(
        Func<IStorageProvider, CancellationToken, Task<T>> operation,
        StorageContext context,
        CancellationToken cancellationToken,
        int retries = 2) =>
        CallWithDeadlineAsync((provider, deadline, _) => operation(provider, deadline.Token), context, cancellationToken, retries);

    private async Task<T> CallWithDeadlineAsync<T>(
        Func<IStorageProvider, CancellationTokenSource, TimeSpan, Task<T>> operation,
        StorageContext context,
        CancellationToken cancellationToken,
        int retries)
    {
        bool sessionRefreshed = false;
        for (int attempt = 0; ; attempt++)
        {
            ThrowIfUnavailable();
            TimeSpan timeout = Options.RemoteRequestTimeout;
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Lifetime);
            deadline.CancelAfter(timeout);
            ProviderHolder.Lease lease = _provider.Acquire();
            try
            {
                // A reconnect may have swapped in a read-only provider while the upload
                // was waiting for a slot, a retry or a session refresh.
                if (context == StorageContext.Upload && (IsReadOnly || lease.Provider.Info.IsReadOnly))
                    throw new VfsException(VfsStatus.MediaWriteProtected);
                T result = await operation(lease.Provider, deadline, timeout).ConfigureAwait(false);
                OnStorageSuccess();
                return result;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (Lifetime.IsCancellationRequested)
                    throw new VfsException(VfsStatus.VolumeDismounted);
                throw new StorageException(StorageErrorKind.Timeout, "The storage did not answer in time.");
            }
            catch (StorageException ex) when (ex.Kind == StorageErrorKind.AuthenticationRequired && !sessionRefreshed)
            {
                sessionRefreshed = true;
                if (!await TryRefreshSessionAsync(lease.Provider, cancellationToken).ConfigureAwait(false))
                {
                    ReportProblem(ex);
                    throw;
                }
            }
            catch (StorageException ex) when (attempt < retries && ex.RetryHint is StorageRetryHint.Backoff or StorageRetryHint.AfterDelay or StorageRetryHint.Once
                                              && ex.Kind != StorageErrorKind.Offline)
            {
                OnThrottled(ex);
                await Task.Delay(GetRetryDelay(ex, attempt), _time, cancellationToken).ConfigureAwait(false);
            }
            catch (StorageException ex)
            {
                OnThrottled(ex);
                ReportProblem(ex);
                throw;
            }
            finally
            {
                lease.Dispose();
            }
        }
    }

    internal Task CallAsync(Func<IStorageProvider, CancellationToken, Task> operation, StorageContext context, CancellationToken cancellationToken, int retries = 2) =>
        CallAsync<bool>(async (p, ct) =>
        {
            await operation(p, ct).ConfigureAwait(false);
            return true;
        }, context, cancellationToken, retries);

    internal static TimeSpan GetRetryDelay(StorageException exception, int attempt)
    {
        if (exception.RetryAfter is { } after && after > TimeSpan.Zero)
            return after < TimeSpan.FromMinutes(5) ? after : TimeSpan.FromMinutes(5);
        if (exception.RetryHint == StorageRetryHint.Once)
            return TimeSpan.Zero;
        return TimeSpan.FromMilliseconds(Math.Min(10_000, 250 * Math.Pow(2, attempt)));
    }

    private async Task<bool> TryRefreshSessionAsync(IStorageProvider provider, CancellationToken cancellationToken)
    {
        try
        {
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Lifetime);
            timeout.CancelAfter(Options.RemoteRequestTimeout);
            await provider.RefreshSessionAsync(force: true, timeout.Token).ConfigureAwait(false);
            _logger.LogInformation("The storage session of drive {DriveId} was refreshed after it was refused.", _driveId);
            return true;
        }
        catch (StorageException ex)
        {
            _logger.LogWarning("Refreshing the storage session of drive {DriveId} failed ({Kind}).", _driveId, ex.Kind);
            return false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>Throws the status of a paused or disposed volume.</summary>
    internal void ThrowIfUnavailable()
    {
        if (IsDisposed)
            throw new VfsException(VfsStatus.VolumeDismounted);
        VolumePauseReason? pause;
        lock (_stateGate)
            pause = _pause;
        if (pause is { } reason)
        {
            throw new VfsException(reason == VolumePauseReason.SignInRequired ? VfsStatus.AccessDenied : VfsStatus.NetworkNameDeleted,
                "The drive is paused.");
        }
    }

    /// <summary>Waits while the volume is paused (uploads do this instead of failing).</summary>
    internal async Task WaitWhilePausedAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task signal;
            lock (_stateGate)
            {
                if (_pause is null)
                    return;
                signal = _resumed.Task;
            }

            await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (IsDisposed)
                throw new VfsException(VfsStatus.VolumeDismounted);
        }
    }

    private void OnStorageSuccess()
    {
        if (!Volatile.Read(ref _problemReported))
            return;
        lock (_stateGate)
            _problemReported = false;
    }

    private void OnThrottled(StorageException exception)
    {
        if (exception.Kind != StorageErrorKind.Throttled)
            return;
        DateTimeOffset now = _time.GetUtcNow();
        lock (_stateGate)
        {
            if (now - _lastRateLimitNotice < TimeSpan.FromMinutes(1))
                return;
            _lastRateLimitNotice = now;
        }

        var arguments = new Dictionary<string, string>(StringComparer.Ordinal);
        if (exception.RetryAfter is { } after)
            arguments[FileSystemStringKeys.Arguments.RetryAfterSeconds] = ((long)Math.Ceiling(after.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        _hub.Notification(EngineNotification.Create(EngineNotificationKind.StorageRateLimited, _driveId, _time) with
        {
            Status = VfsStatus.NetworkBusy,
            Arguments = arguments,
        });
    }

    /// <summary>Tells the engine once that the connection is lost or that the user has to sign in again.</summary>
    private void ReportProblem(StorageException exception)
    {
        VolumeConnectionProblem problem;
        VfsStatus status;
        if (exception.Kind == StorageErrorKind.Offline)
        {
            problem = VolumeConnectionProblem.ConnectionLost;
            status = VfsStatus.BadNetworkPath;
        }
        else if (StatusMapper.IsSignInFailure(exception.Kind))
        {
            problem = VolumeConnectionProblem.SignInRequired;
            status = VfsStatus.NetworkSessionExpired;
        }
        else
        {
            return;
        }

        lock (_stateGate)
        {
            if (_problemReported)
                return;
            _problemReported = true;
        }

        _logger.LogWarning("Drive {DriveId} detected a connection problem: {Problem} ({Kind}).", _driveId, problem, exception.Kind);
        if (problem == VolumeConnectionProblem.SignInRequired)
        {
            _hub.Notification(EngineNotification.Create(EngineNotificationKind.SignInRequired, _driveId, _time) with
            {
                Status = status,
                Actions = NotificationActions.SignIn,
            });
        }

        try
        {
            _connectionListener?.OnConnectionProblem(_driveId, problem, status);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The connection listener failed.");
        }
    }

    // ------------------------------------------------------------------ helpers

    private long NextIndex() => Interlocked.Increment(ref _nextIndex);

    internal long NextHandleId() => Interlocked.Increment(ref _nextHandle);

    private static TaskCompletionSource NewSignal(bool completed)
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (completed)
            signal.SetResult();
        return signal;
    }

    /// <summary>Turns an exception from a storage or cache path into a failed result, logging defects.</summary>
    internal VfsStatus Fail(Exception exception, StorageContext context, ItemFlags flags = ItemFlags.None)
    {
        VfsStatus status = StatusMapper.Map(exception, context, flags);
        if (status == VfsStatus.InternalError)
            _logger.LogError(exception, "An operation of drive {DriveId} failed unexpectedly.", _driveId);
        else
            _logger.LogDebug("An operation of drive {DriveId} failed with {Status} ({Type}: {Message}).", _driveId, status, exception.GetType().Name, exception.Message);
        return status;
    }

    private void OnCacheDiskNearlyFull(long freeBytes)
    {
        _hub.Notification(EngineNotification.Create(EngineNotificationKind.CacheDiskNearlyFull, null, _time) with
        {
            Actions = NotificationActions.OpenCacheSettings,
            Arguments = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [FileSystemStringKeys.Arguments.FreeBytes] = freeBytes.ToString(CultureInfo.InvariantCulture),
                [FileSystemStringKeys.Arguments.Directory] = _locations.DriveDirectory,
            },
        });
    }

    /// <summary>Books cache space for <paramref name="bytes"/> or fails with <see cref="VfsStatus.DiskFull"/> and a notice.</summary>
    internal void ReserveCacheSpace(long bytes)
    {
        if (bytes <= 0 || _disk.TryReserve(bytes))
            return;

        _hub.Notification(EngineNotification.Create(EngineNotificationKind.CacheDiskFull, null, _time) with
        {
            Status = VfsStatus.DiskFull,
            Actions = NotificationActions.OpenCacheSettings,
            Arguments = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [FileSystemStringKeys.Arguments.FreeBytes] = (_disk.FreeBytes ?? 0).ToString(CultureInfo.InvariantCulture),
                [FileSystemStringKeys.Arguments.Directory] = _locations.DriveDirectory,
            },
        });
        throw new VfsException(VfsStatus.DiskFull, "The cache disk has no usable space left.");
    }

    private void RequestSpaceRefresh()
    {
        if (IsDisposed || !ProviderInfo.Can(ProviderCapabilities.SpaceInfo))
            return;
        long last = Volatile.Read(ref _lastSpaceRefresh);
        if (last != long.MinValue && _time.GetElapsedTime(last) < TimeSpan.FromSeconds(10))
            return;
        Volatile.Write(ref _lastSpaceRefresh, _time.GetTimestamp());
        RunBackground(async ct =>
        {
            VfsResult<VolumeSpace> result = await RefreshSpaceAsync(ct).ConfigureAwait(false);
            if (!result.IsSuccess && result.Status != VfsStatus.NotSupported)
                _logger.LogDebug("Capacity refresh of drive {DriveId} failed with {Status}.", _driveId, result.Status);
        });
    }

    private IEnumerable<UploadRecord> UploadsSnapshot()
    {
        lock (_uploadsGate)
            return _uploads.Values.ToArray();
    }
}
