using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Engine.Runtime;
using Drivio.Ipc;
using Drivio.Ipc.Messages;

namespace Drivio.Engine.ServiceBridge;

/// <summary>Merges activity from this user's volumes with activity from the machine service's public volumes.</summary>
internal sealed class HostedActivityService : IActivityService, IAsyncDisposable
{
    private readonly IActivityService _local;
    private readonly DriveManager _drives;
    private readonly IForwardedService _service;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<long, Subscription> _remoteSubscriptions = new();
    private readonly ConcurrentDictionary<Subscription, byte> _subscriptions = new();
    private readonly object _remoteEventGate = new();
    private readonly Dictionary<long, Queue<ActivityBatch>> _heldRemoteBatches = [];
    private int _pendingRemoteRegistrations;
    private readonly object _saveGate = new();
    private SaveStatus _remoteSave = SaveStatus.Idle;
    private long _remoteSaveEventVersion;
    private long _remoteSaveQueryVersion;
    private long _availabilityGeneration;
    private int _disposed;

    public HostedActivityService(IActivityService local, DriveManager drives, IForwardedService service, ILogger logger)
    {
        _local = local;
        _drives = drives;
        _service = service;
        _logger = logger;
        _local.SaveStatusChanged += OnLocalSaveChanged;
        _drives.DriveChanged += OnDriveChanged;
        _service.ForwardedEventReceived += OnForwardedEvent;
        _service.AvailabilityChanged += OnAvailabilityChanged;
    }

    public SaveStatus SaveStatus
    {
        get
        {
            lock (_saveGate)
            {
                return Merge(_local.SaveStatus, _remoteSave);
            }
        }
    }

    public event EventHandler<EngineEventArgs<SaveStatus>>? SaveStatusChanged;

    public async ValueTask<IAsyncDisposable> SubscribeAsync(ActivitySubscription? subscription, IActivityObserver observer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(observer);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        IAsyncDisposable own = await _local.SubscribeAsync(subscription, observer, cancellationToken).ConfigureAwait(false);
        var created = new Subscription(this, subscription, observer, own);
        _subscriptions[created] = 0;
        try
        {
            await created.RefreshRemoteAsync(cancellationToken).ConfigureAwait(false);
            return created;
        }
        catch
        {
            await created.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private bool HasRemote(Guid? driveId) =>
        driveId is { } id ? _drives.IsServiceHosted(id) : _drives.ServiceHostedIds().Count != 0;

    public async ValueTask<IReadOnlyList<DriveActivitySnapshot>> GetSnapshotsAsync(Guid? driveId, CancellationToken cancellationToken)
    {
        if (driveId is { } id && HasRemote(id))
        {
            return (await _service.ForwardAsync(ControlMethods.GetActivitySnapshots, new ActivityQuery(id), null, cancellationToken).ConfigureAwait(false)).Snapshots;
        }

        IReadOnlyList<DriveActivitySnapshot> own = await _local.GetSnapshotsAsync(driveId, cancellationToken).ConfigureAwait(false);
        if (!HasRemote(driveId))
        {
            return own;
        }

        ActivitySnapshotsResponse remote = await _service.ForwardAsync(ControlMethods.GetActivitySnapshots, new ActivityQuery(), null, cancellationToken).ConfigureAwait(false);
        return [.. own, .. remote.Snapshots];
    }

    public async ValueTask<IReadOnlyList<TransferInfo>> GetTransfersAsync(Guid? driveId, CancellationToken cancellationToken)
    {
        if (driveId is { } id && HasRemote(id))
        {
            return (await _service.ForwardAsync(ControlMethods.GetTransfers, new ActivityQuery(id), null, cancellationToken).ConfigureAwait(false)).Transfers;
        }

        IReadOnlyList<TransferInfo> own = await _local.GetTransfersAsync(driveId, cancellationToken).ConfigureAwait(false);
        if (!HasRemote(driveId))
        {
            return own;
        }

        TransfersResponse remote = await _service.ForwardAsync(ControlMethods.GetTransfers, new ActivityQuery(), null, cancellationToken).ConfigureAwait(false);
        return [.. own, .. remote.Transfers];
    }

    public async ValueTask<IReadOnlyList<PendingUpload>> GetPendingUploadsAsync(Guid? driveId, CancellationToken cancellationToken)
    {
        if (driveId is { } id && HasRemote(id))
        {
            return (await _service.ForwardAsync(ControlMethods.GetPendingUploads, new ActivityQuery(id), null, cancellationToken).ConfigureAwait(false)).Uploads;
        }

        IReadOnlyList<PendingUpload> own = await _local.GetPendingUploadsAsync(driveId, cancellationToken).ConfigureAwait(false);
        if (!HasRemote(driveId))
        {
            return own;
        }

        PendingUploadsResponse remote = await _service.ForwardAsync(ControlMethods.GetPendingUploads, new ActivityQuery(), null, cancellationToken).ConfigureAwait(false);
        return [.. own, .. remote.Uploads];
    }

    public ValueTask<ActivityActionResult> CancelTransferAsync(Guid driveId, long transferId, CancellationToken cancellationToken) =>
        HasRemote(driveId)
            ? _service.ForwardAsync(ControlMethods.CancelTransfer, new CancelTransferRequest(driveId, transferId), null, cancellationToken)
            : _local.CancelTransferAsync(driveId, transferId, cancellationToken);

    public ValueTask<ActivityActionResult> RetryUploadAsync(Guid driveId, long uploadId, UploadConflictPolicy? conflictPolicy, CancellationToken cancellationToken) =>
        HasRemote(driveId)
            ? _service.ForwardAsync(ControlMethods.RetryUpload, new RetryUploadRequest(driveId, uploadId, conflictPolicy), null, cancellationToken)
            : _local.RetryUploadAsync(driveId, uploadId, conflictPolicy, cancellationToken);

    public async ValueTask<ActivityBatchResult> RetryAllUploadsAsync(Guid? driveId, CancellationToken cancellationToken)
    {
        if (driveId is { } id && HasRemote(id))
        {
            return await _service.ForwardAsync(ControlMethods.RetryAllUploads, new ActivityQuery(id), null, cancellationToken).ConfigureAwait(false);
        }

        ActivityBatchResult own = await _local.RetryAllUploadsAsync(driveId, cancellationToken).ConfigureAwait(false);
        if (!HasRemote(driveId) || own.Error is not null)
        {
            return own;
        }

        ActivityBatchResult remote = await _service.ForwardAsync(ControlMethods.RetryAllUploads, new ActivityQuery(), null, cancellationToken).ConfigureAwait(false);
        return new ActivityBatchResult(own.Started + remote.Started, own.Skipped + remote.Skipped, remote.Error);
    }

    public ValueTask<ActivityActionResult> DiscardUploadAsync(Guid driveId, long uploadId, CancellationToken cancellationToken) =>
        HasRemote(driveId)
            ? _service.ForwardAsync(ControlMethods.DiscardUpload, new UploadRequest(driveId, uploadId), null, cancellationToken)
            : _local.DiscardUploadAsync(driveId, uploadId, cancellationToken);

    public ValueTask<ActivityActionResult> SaveUploadCopyAsync(Guid driveId, long uploadId, string destinationPath, CancellationToken cancellationToken) =>
        HasRemote(driveId)
            ? _service.ForwardAsync(ControlMethods.SaveUploadCopy, new SaveUploadCopyRequest(driveId, uploadId, destinationPath), null, cancellationToken)
            : _local.SaveUploadCopyAsync(driveId, uploadId, destinationPath, cancellationToken);

    public async ValueTask<SaveStatus> GetSaveStatusAsync(CancellationToken cancellationToken)
    {
        SaveStatus own = await _local.GetSaveStatusAsync(cancellationToken).ConfigureAwait(false);
        if (!HasRemote(null))
        {
            return own;
        }

        SaveStatus remote = await QueryRemoteSaveStatusAsync(publish: false, cancellationToken).ConfigureAwait(false);
        return Merge(own, remote);
    }

    private async ValueTask<SaveStatus> QueryRemoteSaveStatusAsync(bool publish, CancellationToken cancellationToken)
    {
        long generation = Volatile.Read(ref _availabilityGeneration);
        long eventVersion;
        long queryVersion;
        lock (_saveGate)
        {
            eventVersion = _remoteSaveEventVersion;
            queryVersion = ++_remoteSaveQueryVersion;
        }

        SaveStatus answer = await _service.ForwardAsync(
            ControlMethods.GetSaveStatus, EmptyRequest.Instance, null, cancellationToken).ConfigureAwait(false);
        bool accepted;
        SaveStatus current;
        lock (_saveGate)
        {
            accepted = generation == Volatile.Read(ref _availabilityGeneration)
                && eventVersion == _remoteSaveEventVersion
                && queryVersion == _remoteSaveQueryVersion
                && _service.IsAvailable
                && Volatile.Read(ref _disposed) == 0;
            if (accepted)
            {
                _remoteSave = answer;
            }

            current = _remoteSave;
        }

        if (accepted && publish)
        {
            SaveStatusChanged?.Invoke(this, new EngineEventArgs<SaveStatus>(SaveStatus));
        }

        return current;
    }

    private async Task RefreshRemoteSaveStatusAsync()
    {
        try
        {
            await QueryRemoteSaveStatusAsync(publish: true, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogDebug(exception, "The public-drive saving state could not be refreshed after service availability changed.");
        }
    }

    public async ValueTask<EngineResult> ResolveSavingAsync(SaveDecision decision, IReadOnlyList<Guid>? driveIds, CancellationToken cancellationToken)
    {
        if (driveIds is not null)
        {
            Guid[] remoteIds = [.. driveIds.Where(id => HasRemote(id))];
            Guid[] ownIds = [.. driveIds.Where(id => !HasRemote(id))];
            EngineResult own = await _local.ResolveSavingAsync(decision, ownIds, cancellationToken).ConfigureAwait(false);
            if (!own.Succeeded || remoteIds.Length == 0)
            {
                return own;
            }

            return await _service.ForwardAsync(ControlMethods.ResolveSaving, new ResolveSavingRequest(decision, remoteIds), null, cancellationToken).ConfigureAwait(false);
        }

        EngineResult local = await _local.ResolveSavingAsync(decision, null, cancellationToken).ConfigureAwait(false);
        return !local.Succeeded || !HasRemote(null)
            ? local
            : await _service.ForwardAsync(ControlMethods.ResolveSaving, new ResolveSavingRequest(decision), null, cancellationToken).ConfigureAwait(false);
    }

    private static SaveStatus Merge(SaveStatus own, SaveStatus remote)
    {
        if (!remote.IsSaving)
        {
            return own;
        }

        if (!own.IsSaving)
        {
            return remote;
        }

        return own with
        {
            Drives = [.. own.Drives, .. remote.Drives],
            PendingUploads = own.PendingUploads + remote.PendingUploads,
            PendingBytes = own.PendingBytes + remote.PendingBytes,
            SentBytes = own.SentBytes + remote.SentBytes,
            BytesPerSecond = own.BytesPerSecond + remote.BytesPerSecond,
            StartedUtc = own.StartedUtc < remote.StartedUtc ? own.StartedUtc : remote.StartedUtc,
            DeadlineUtc = own.DeadlineUtc is null ? remote.DeadlineUtc
                : remote.DeadlineUtc is null || own.DeadlineUtc < remote.DeadlineUtc ? own.DeadlineUtc : remote.DeadlineUtc,
            CanCancel = own.CanCancel && remote.CanCancel,
        };
    }

    private void OnLocalSaveChanged(object? sender, EngineEventArgs<SaveStatus> e) =>
        SaveStatusChanged?.Invoke(this, new EngineEventArgs<SaveStatus>(SaveStatus));

    private void OnForwardedEvent(object? sender, ForwardedServiceEvent e)
    {
        try
        {
            if (e.Name == ControlEvents.SaveStatusChanged.Name)
            {
                SaveStatus status = IpcSerializer.FromPayload<SaveStatus>(IpcChannel.Control, e.Payload);
                lock (_saveGate)
                {
                    _remoteSaveEventVersion++;
                    _remoteSave = status;
                }

                SaveStatusChanged?.Invoke(this, new EngineEventArgs<SaveStatus>(SaveStatus));
            }
            else if (e.Name == ControlEvents.ActivityBatch.Name)
            {
                ActivityBatch batch = IpcSerializer.FromPayload<ActivityBatch>(IpcChannel.Control, e.Payload);
                lock (_remoteEventGate)
                {
                    // Deliver under the gate so a live batch cannot overtake held batches that
                    // EndRemoteRegistration drains: the observer contract requires sequence order.
                    if (_remoteSubscriptions.TryGetValue(batch.SubscriptionId, out Subscription? subscription))
                    {
                        subscription.OnRemoteActivity(batch);
                    }
                    else if (_pendingRemoteRegistrations > 0)
                    {
                        // A batch may overtake the subscribe response on the reader's continuation.
                        if (!_heldRemoteBatches.TryGetValue(batch.SubscriptionId, out Queue<ActivityBatch>? held))
                        {
                            _heldRemoteBatches[batch.SubscriptionId] = held = new Queue<ActivityBatch>();
                        }

                        if (held.Count == 64)
                        {
                            held.Dequeue();
                        }

                        held.Enqueue(batch);
                    }
                }
            }
        }
        catch (System.Text.Json.JsonException exception)
        {
            _logger.LogWarning(exception, "A forwarded activity event could not be read.");
        }
    }

    private void OnAvailabilityChanged(object? sender, ServiceAvailability availability)
    {
        Interlocked.Increment(ref _availabilityGeneration);
        if (!availability.Available)
        {
            lock (_remoteEventGate)
            {
                _remoteSubscriptions.Clear();
                _heldRemoteBatches.Clear();
            }
            foreach (Subscription subscription in _subscriptions.Keys)
            {
                subscription.ResetRemote();
            }
            lock (_saveGate)
            {
                _remoteSaveEventVersion++;
                _remoteSave = SaveStatus.Idle;
            }

            SaveStatusChanged?.Invoke(this, new EngineEventArgs<SaveStatus>(SaveStatus));
        }
        else
        {
            _ = RefreshRemoteSaveStatusAsync();
        }

        _ = RefreshSubscriptionsAsync();
    }

    private void BeginRemoteRegistration()
    {
        lock (_remoteEventGate)
        {
            _pendingRemoteRegistrations++;
        }
    }

    private void EndRemoteRegistration(long id, Subscription? subscription)
    {
        lock (_remoteEventGate)
        {
            if (subscription is not null)
            {
                // Publish and drain under the gate so a concurrent live batch (delivered under the same gate
                // in OnForwardedEvent) cannot be handed to the observer before these held, earlier batches.
                if (_heldRemoteBatches.Remove(id, out Queue<ActivityBatch>? queue))
                {
                    foreach (ActivityBatch batch in queue)
                    {
                        subscription.OnRemoteActivity(batch);
                    }
                }

                _remoteSubscriptions[id] = subscription;
            }

            _pendingRemoteRegistrations--;
            if (_pendingRemoteRegistrations == 0)
            {
                _heldRemoteBatches.Clear();
            }
        }
    }

    private void OnDriveChanged(object? sender, EngineEventArgs<DriveChange> e) => _ = RefreshSubscriptionsAsync();

    private async Task RefreshSubscriptionsAsync()
    {
        foreach (Subscription subscription in _subscriptions.Keys)
        {
            try
            {
                await subscription.RefreshRemoteAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogWarning(exception, "A public-drive activity subscription could not be refreshed.");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Interlocked.Increment(ref _availabilityGeneration);

        _local.SaveStatusChanged -= OnLocalSaveChanged;
        _drives.DriveChanged -= OnDriveChanged;
        _service.ForwardedEventReceived -= OnForwardedEvent;
        _service.AvailabilityChanged -= OnAvailabilityChanged;
        foreach (Subscription subscription in _subscriptions.Keys)
        {
            await subscription.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class Subscription(
        HostedActivityService owner, ActivitySubscription? options, IActivityObserver observer, IAsyncDisposable local) : IAsyncDisposable
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly object _deliveryGate = new();
        private long _remoteId;
        private int _disposed;

        public void OnRemoteActivity(ActivityBatch batch)
        {
            lock (_deliveryGate)
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    observer.OnActivity(batch);
                }
            }
        }

        public void ResetRemote() => Interlocked.Exchange(ref _remoteId, 0);

        public async Task RefreshRemoteAsync(CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                bool wanted = owner._service.IsAvailable && owner.HasRemote(options?.DriveId);
                if (!wanted)
                {
                    long previous = Interlocked.Exchange(ref _remoteId, 0);
                    if (previous != 0)
                    {
                        owner._remoteSubscriptions.TryRemove(previous, out _);
                        if (owner._service.IsAvailable)
                        {
                            await owner._service.ForwardAsync(ControlMethods.UnsubscribeActivity,
                                new UnsubscribeActivityRequest(previous), null, cancellationToken).ConfigureAwait(false);
                        }
                    }

                    return;
                }

                if (_remoteId != 0)
                {
                    return;
                }

                owner.BeginRemoteRegistration();
                long generation = Volatile.Read(ref owner._availabilityGeneration);
                long registeredId = 0;
                Subscription? registered = null;
                try
                {
                    SubscribeActivityResponse result = await owner._service.ForwardAsync(
                        ControlMethods.SubscribeActivity, new SubscribeActivityRequest(options), null, cancellationToken).ConfigureAwait(false);
                    if (!owner._service.IsAvailable || generation != Volatile.Read(ref owner._availabilityGeneration))
                    {
                        return;
                    }

                    registeredId = result.SubscriptionId;
                    _remoteId = registeredId;
                    registered = this;
                }
                finally
                {
                    owner.EndRemoteRegistration(registeredId, registered);
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            lock (_deliveryGate)
            {
                // Wait for a callback already delivering a batch.
            }

            owner._subscriptions.TryRemove(this, out _);
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                long id = _remoteId;
                _remoteId = 0;
                if (id != 0)
                {
                    owner._remoteSubscriptions.TryRemove(id, out _);
                    if (owner._service.IsAvailable)
                    {
                        try
                        {
                            await owner._service.ForwardAsync(ControlMethods.UnsubscribeActivity, new UnsubscribeActivityRequest(id), null, CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (EngineException exception) when (exception.Error.Kind == EngineErrorKind.EngineUnavailable)
                        {
                            // The connection already removed its subscriptions.
                        }
                    }
                }
            }
            finally
            {
                _gate.Release();
                _gate.Dispose();
                await local.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
