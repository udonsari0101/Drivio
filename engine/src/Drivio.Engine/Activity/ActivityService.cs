using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Security;

namespace Drivio.Engine.Runtime;

/// <summary>A mounted drive as the activity service sees it.</summary>
/// <param name="DriveId">The drive.</param>
/// <param name="Name">The drive's name.</param>
/// <param name="Monitor">The monitor of its volume.</param>
internal readonly record struct ActiveDrive(Guid DriveId, string Name, IVolumeMonitor Monitor);

/// <summary>Gives the activity service access to the mounted drives.</summary>
internal interface IActiveDriveSource
{
    /// <summary>The mounted drives in list order; only <paramref name="driveId"/> when given.</summary>
    IReadOnlyList<ActiveDrive> GetActiveDrives(Guid? driveId);

    /// <summary>Finds a drive: <see langword="null"/> error with a monitor when mounted, otherwise the error.</summary>
    (IVolumeMonitor? Monitor, EngineError? Error) FindMonitor(Guid driveId);
}

/// <summary>
/// The activity service: forwards what the mounted volumes report to the subscriptions of the clients,
/// batched by interval, answers snapshot queries, routes the actions on transfers and pending uploads to the
/// drive's volume, and publishes the saving state.
/// </summary>
internal sealed class ActivityService : IActivityService, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly List<Subscription> _subscriptions = [];
    private readonly LockGate _lockGate;
    private readonly SaveCoordinator _saves;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private IActiveDriveSource? _drives;
    private long _subscriptionCounter;

    public ActivityService(LockGate lockGate, SaveCoordinator saves, TimeProvider time, ILogger<ActivityService> logger)
    {
        _lockGate = lockGate;
        _saves = saves;
        _time = time;
        _logger = logger;
        _saves.SaveStatusChanged += OnSaveStatusChanged;
    }

    public event EventHandler<EngineEventArgs<SaveStatus>>? SaveStatusChanged;

    public SaveStatus SaveStatus => _saves.Current;

    private IActiveDriveSource Drives => _drives ?? throw new InvalidOperationException("The drive source is not attached.");

    /// <summary>Connects the service to the drive manager.</summary>
    public void Attach(IActiveDriveSource drives) => _drives = drives;

    public ValueTask<IAsyncDisposable> SubscribeAsync(ActivitySubscription? subscription, IActivityObserver observer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(observer);
        cancellationToken.ThrowIfCancellationRequested();

        ActivitySubscription options = subscription ?? new ActivitySubscription();
        var created = new Subscription(this, Interlocked.Increment(ref _subscriptionCounter), options, observer)
        {
            ClientId = EngineCallContext.ClientId,
        };
        lock (_gate)
        {
            _subscriptions.Add(created);
        }

        created.Start();
        return ValueTask.FromResult<IAsyncDisposable>(created);
    }

    public ValueTask<IReadOnlyList<DriveActivitySnapshot>> GetSnapshotsAsync(Guid? driveId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_lockGate.IsAllowed(GuardedOperation.ViewProcessMonitor))
        {
            return ValueTask.FromResult<IReadOnlyList<DriveActivitySnapshot>>([]);
        }

        return ValueTask.FromResult<IReadOnlyList<DriveActivitySnapshot>>(TakeSnapshots(driveId));
    }

    public ValueTask<IReadOnlyList<TransferInfo>> GetTransfersAsync(Guid? driveId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = new List<TransferInfo>();
        foreach (ActiveDrive drive in Drives.GetActiveDrives(driveId))
        {
            result.AddRange(drive.Monitor.GetTransfers());
        }

        return ValueTask.FromResult<IReadOnlyList<TransferInfo>>(result);
    }

    public ValueTask<IReadOnlyList<PendingUpload>> GetPendingUploadsAsync(Guid? driveId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = new List<PendingUpload>();
        foreach (ActiveDrive drive in Drives.GetActiveDrives(driveId))
        {
            result.AddRange(drive.Monitor.GetPendingUploads());
        }

        return ValueTask.FromResult<IReadOnlyList<PendingUpload>>(result);
    }

    public ValueTask<ActivityActionResult> CancelTransferAsync(Guid driveId, long transferId, CancellationToken cancellationToken) =>
        RunActionAsync(driveId, cancellationToken, monitor => monitor.CancelTransferAsync(transferId, cancellationToken));

    public ValueTask<ActivityActionResult> RetryUploadAsync(Guid driveId, long uploadId, UploadConflictPolicy? conflictPolicy, CancellationToken cancellationToken) =>
        RunActionAsync(driveId, cancellationToken, monitor => monitor.RetryUploadAsync(uploadId, conflictPolicy, cancellationToken));

    public async ValueTask<ActivityBatchResult> RetryAllUploadsAsync(Guid? driveId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_lockGate.Check(GuardedOperation.ManageCacheAndUploads) is { } refused)
        {
            return new ActivityBatchResult(0, 0, refused);
        }

        int started = 0;
        int skipped = 0;
        foreach (ActiveDrive drive in Drives.GetActiveDrives(driveId))
        {
            foreach (PendingUpload upload in drive.Monitor.GetPendingUploads().Where(upload => upload.NeedsAttention))
            {
                VfsResult result = await drive.Monitor.RetryUploadAsync(upload.UploadId, null, cancellationToken).ConfigureAwait(false);
                if (result.IsSuccess)
                {
                    started++;
                }
                else
                {
                    skipped++;
                }
            }
        }

        return new ActivityBatchResult(started, skipped);
    }

    public ValueTask<ActivityActionResult> DiscardUploadAsync(Guid driveId, long uploadId, CancellationToken cancellationToken) =>
        RunActionAsync(driveId, cancellationToken, monitor => monitor.DiscardUploadAsync(uploadId, cancellationToken));

    public ValueTask<ActivityActionResult> SaveUploadCopyAsync(Guid driveId, long uploadId, string destinationPath, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destinationPath);
        return RunActionAsync(driveId, cancellationToken, monitor => monitor.SaveUploadCopyAsync(uploadId, destinationPath, cancellationToken));
    }

    public ValueTask<SaveStatus> GetSaveStatusAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_saves.Current);
    }

    public ValueTask<EngineResult> ResolveSavingAsync(SaveDecision decision, IReadOnlyList<Guid>? driveIds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_saves.Resolve(decision, driveIds));
    }

    /// <summary>A program's operation finished on a drive.</summary>
    public void OnFileActivity(FileActivity activity)
    {
        foreach (Subscription subscription in Snapshot())
        {
            subscription.Accept(activity);
        }
    }

    /// <summary>A transfer of a drive changed.</summary>
    public void OnTransferChanged(TransferInfo transfer)
    {
        foreach (Subscription subscription in Snapshot())
        {
            subscription.Accept(transfer);
        }
    }

    /// <summary>A pending upload of a drive changed.</summary>
    public void OnPendingUploadChanged(PendingUpload upload)
    {
        foreach (Subscription subscription in Snapshot())
        {
            subscription.Accept(upload);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _saves.SaveStatusChanged -= OnSaveStatusChanged;
        foreach (Subscription subscription in Snapshot())
        {
            await subscription.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The number of open subscriptions (diagnostics and tests).</summary>
    internal int SubscriptionCount
    {
        get
        {
            lock (_gate)
            {
                return _subscriptions.Count;
            }
        }
    }

    /// <summary>Ends the subscriptions a client made (the client has gone).</summary>
    /// <param name="clientId">The client.</param>
    /// <returns>A task that completes when they are ended.</returns>
    public async ValueTask DetachClientAsync(Guid clientId)
    {
        foreach (Subscription subscription in Snapshot().Where(subscription => subscription.ClientId == clientId))
        {
            await subscription.DisposeAsync().ConfigureAwait(false);
        }
    }

    private List<Subscription> Snapshot()
    {
        lock (_gate)
        {
            return [.. _subscriptions];
        }
    }

    private void Remove(Subscription subscription)
    {
        lock (_gate)
        {
            _subscriptions.Remove(subscription);
        }
    }

    private List<DriveActivitySnapshot> TakeSnapshots(Guid? driveId)
    {
        var result = new List<DriveActivitySnapshot>();
        foreach (ActiveDrive drive in Drives.GetActiveDrives(driveId))
        {
            try
            {
                result.Add(drive.Monitor.GetActivitySnapshot());
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogWarning(exception, "The activity snapshot of drive {DriveId} could not be taken.", drive.DriveId);
            }
        }

        return result;
    }

    private async ValueTask<ActivityActionResult> RunActionAsync(Guid driveId, CancellationToken cancellationToken, Func<IVolumeMonitor, ValueTask<VfsResult>> action)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_lockGate.Check(GuardedOperation.ManageCacheAndUploads, driveId) is { } refused)
        {
            return new ActivityActionResult { Error = refused };
        }

        (IVolumeMonitor? monitor, EngineError? error) = Drives.FindMonitor(driveId);
        if (monitor is null)
        {
            return new ActivityActionResult { Error = error };
        }

        VfsResult result = await action(monitor).ConfigureAwait(false);
        return new ActivityActionResult { Status = result.Status };
    }

    private void OnSaveStatusChanged(object? sender, EngineEventArgs<SaveStatus> e)
    {
        EventHandler<EngineEventArgs<SaveStatus>>? handler = SaveStatusChanged;
        if (handler is null)
        {
            return;
        }

        foreach (EventHandler<EngineEventArgs<SaveStatus>> single in handler.GetInvocationList().Cast<EventHandler<EngineEventArgs<SaveStatus>>>())
        {
            try
            {
                single(this, e);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogError(exception, "A save-status handler failed.");
            }
        }
    }

    /// <summary>One subscription: collects what happens and delivers it in batches.</summary>
    private sealed class Subscription : IAsyncDisposable
    {
        private readonly object _gate = new();
        private readonly ActivityService _owner;
        private readonly ActivitySubscription _options;
        private readonly IActivityObserver _observer;
        private readonly Dictionary<(Guid, long), TransferInfo> _transfers = [];
        private readonly Dictionary<(Guid, long), PendingUpload> _uploads = [];
        private readonly List<FileActivity> _operations = [];
        private readonly CancellationTokenSource _stop = new();
        private readonly SemaphoreSlim _delivery = new(1, 1);
        private int _dropped;
        private long _sequence;
        private Task _loop = Task.CompletedTask;
        private int _disposed;

        public Subscription(ActivityService owner, long id, ActivitySubscription options, IActivityObserver observer)
        {
            _owner = owner;
            Id = id;
            _options = options;
            _observer = observer;
        }

        public long Id { get; }

        /// <summary>The client whose call made the subscription; <see langword="null"/> for one made outside a client's call.</summary>
        public Guid? ClientId { get; init; }

        public void Start() => _loop = Task.Run(RunAsync);

        public void Accept(TransferInfo transfer)
        {
            if ((_options.Streams & ActivityStreams.Transfers) == 0 || !Matches(transfer.DriveId))
            {
                return;
            }

            lock (_gate)
            {
                _transfers[(transfer.DriveId, transfer.TransferId)] = transfer;
            }
        }

        public void Accept(PendingUpload upload)
        {
            if ((_options.Streams & ActivityStreams.PendingUploads) == 0 || !Matches(upload.DriveId))
            {
                return;
            }

            lock (_gate)
            {
                _uploads[(upload.DriveId, upload.UploadId)] = upload;
            }
        }

        public void Accept(FileActivity activity)
        {
            if ((_options.Streams & ActivityStreams.FileOperations) == 0 || !Matches(activity.DriveId)
                || !_owner._lockGate.IsAllowed(GuardedOperation.ViewProcessMonitor))
            {
                return;
            }

            lock (_gate)
            {
                if (_operations.Count >= Math.Max(1, _options.MaxFileOperationsPerBatch))
                {
                    _dropped++;
                }
                else
                {
                    _operations.Add(activity);
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _owner.Remove(this);
            await _stop.CancelAsync().ConfigureAwait(false);
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            // After disposal has completed no further batch reaches the observer.
            await _delivery.WaitAsync().ConfigureAwait(false);
            _delivery.Release();
            _stop.Dispose();
        }

        private bool Matches(Guid driveId) => _options.DriveId is null || _options.DriveId == driveId;

        private async Task RunAsync()
        {
            CancellationToken token = _stop.Token;
            try
            {
                if (_options.IncludeCurrentState)
                {
                    Deliver(initial: true);
                }

                int interval = Math.Max(ActivitySubscription.MinIntervalMilliseconds, _options.IntervalMilliseconds);
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(interval), _owner._time);
                while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                {
                    Deliver(initial: false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _owner._logger.LogError(exception, "Activity subscription {Id} stopped.", Id);
            }
        }

        private void Deliver(bool initial)
        {
            if (!_delivery.Wait(0))
            {
                return;
            }

            try
            {
                if (_stop.IsCancellationRequested)
                {
                    return;
                }

                ActivityBatch? batch = Build(initial);
                if (batch is not null)
                {
                    _observer.OnActivity(batch);
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _owner._logger.LogError(exception, "The observer of activity subscription {Id} failed.", Id);
            }
            finally
            {
                _delivery.Release();
            }
        }

        private ActivityBatch? Build(bool initial)
        {
            bool monitorAllowed = _owner._lockGate.IsAllowed(GuardedOperation.ViewProcessMonitor);
            IReadOnlyList<DriveActivitySnapshot> snapshots = (_options.Streams & ActivityStreams.Snapshots) != 0 && monitorAllowed
                ? _owner.TakeSnapshots(_options.DriveId)
                : [];

            List<TransferInfo> transfers;
            List<PendingUpload> uploads;
            List<FileActivity> operations;
            int dropped;
            lock (_gate)
            {
                if (initial)
                {
                    foreach (ActiveDrive drive in _owner.Drives.GetActiveDrives(_options.DriveId))
                    {
                        if ((_options.Streams & ActivityStreams.Transfers) != 0)
                        {
                            foreach (TransferInfo transfer in drive.Monitor.GetTransfers())
                            {
                                _transfers.TryAdd((transfer.DriveId, transfer.TransferId), transfer);
                            }
                        }

                        if ((_options.Streams & ActivityStreams.PendingUploads) != 0)
                        {
                            foreach (PendingUpload upload in drive.Monitor.GetPendingUploads())
                            {
                                _uploads.TryAdd((upload.DriveId, upload.UploadId), upload);
                            }
                        }
                    }
                }

                transfers = [.. _transfers.Values];
                uploads = [.. _uploads.Values];
                operations = monitorAllowed ? [.. _operations] : [];
                dropped = monitorAllowed ? _dropped : 0;
                _transfers.Clear();
                _uploads.Clear();
                _operations.Clear();
                _dropped = 0;
            }

            if (!initial && snapshots.Count == 0 && transfers.Count == 0 && uploads.Count == 0 && operations.Count == 0 && dropped == 0)
            {
                return null;
            }

            return new ActivityBatch
            {
                SubscriptionId = Id,
                Sequence = Interlocked.Increment(ref _sequence),
                TimestampUtc = _owner._time.GetUtcNow(),
                IsInitial = initial,
                Snapshots = snapshots,
                FileOperations = operations,
                DroppedFileOperations = dropped,
                Transfers = transfers,
                PendingUploads = uploads,
            };
        }
    }
}
