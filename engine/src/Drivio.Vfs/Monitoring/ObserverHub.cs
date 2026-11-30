using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;

namespace Drivio.Vfs.Monitoring;

/// <summary>
/// Fans the volume's events out to its observers and its change receivers. Observers are called inline
/// (they promise to return at once); change batches are delivered per receiver in order, never
/// concurrently for one receiver and never while the caller holds a lock of the volume.
/// </summary>
/// <remarks>Thread-safe. Exceptions of receivers are logged and otherwise ignored.</remarks>
internal sealed class ObserverHub
{
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private IVolumeObserver[] _observers = [];
    private ChangeSubscription[] _sinks = [];

    public ObserverHub(ILogger logger)
    {
        _logger = logger;
    }

    public bool HasObservers => Volatile.Read(ref _observers).Length > 0;

    public IDisposable Subscribe(IVolumeObserver observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        lock (_gate)
            _observers = [.. _observers, observer];
        return new Registration(() =>
        {
            lock (_gate)
                _observers = _observers.Where(o => !ReferenceEquals(o, observer)).ToArray();
        });
    }

    public IDisposable SubscribeChanges(IVolumeChangeSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        var subscription = new ChangeSubscription(sink, _logger);
        lock (_gate)
            _sinks = [.. _sinks, subscription];
        return new Registration(() =>
        {
            lock (_gate)
                _sinks = _sinks.Where(s => !ReferenceEquals(s, subscription)).ToArray();
            subscription.Close();
        });
    }

    public void FileActivity(FileActivity activity) => Raise(o => o.OnFileActivity(activity));

    public void TransferChanged(TransferInfo transfer) => Raise(o => o.OnTransferChanged(transfer));

    public void PendingUploadChanged(PendingUpload upload) => Raise(o => o.OnPendingUploadChanged(upload));
    public void SpaceChanged(VolumeSpace space) => Raise(o => o.OnSpaceChanged(space));

    public void IoIndicators(Guid driveId, bool reading, bool writing) => Raise(o => o.OnIoIndicatorsChanged(driveId, reading, writing));

    public void Notification(EngineNotification notification)
    {
        _logger.LogInformation("Notification {Kind} for drive {DriveId} with status {Status}.", notification.Kind, notification.DriveId, notification.Status);
        Raise(o => o.OnNotification(notification));
    }

    /// <summary>Queues a batch of changes for every receiver.</summary>
    public void Changes(IReadOnlyList<VolumeChange> changes)
    {
        if (changes.Count == 0)
            return;
        ChangeSubscription[] sinks = Volatile.Read(ref _sinks);
        foreach (ChangeSubscription sink in sinks)
            sink.Enqueue(changes);
    }

    private void Raise(Action<IVolumeObserver> action)
    {
        IVolumeObserver[] observers = Volatile.Read(ref _observers);
        foreach (IVolumeObserver observer in observers)
        {
            try
            {
                action(observer);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "A volume observer failed; the event was dropped for it.");
            }
        }
    }

    private sealed class Registration(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;

        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }

    /// <summary>One receiver with its own ordered delivery queue.</summary>
    private sealed class ChangeSubscription(IVolumeChangeSink sink, ILogger logger)
    {
        private readonly Lock _gate = new();
        private readonly Queue<IReadOnlyList<VolumeChange>> _queue = new();
        private bool _draining;
        private bool _closed;

        public void Enqueue(IReadOnlyList<VolumeChange> changes)
        {
            lock (_gate)
            {
                if (_closed)
                    return;
                _queue.Enqueue(changes);
                if (_draining)
                    return;
                _draining = true;
            }

            ThreadPool.UnsafeQueueUserWorkItem(static state => state.Drain(), this, preferLocal: false);
        }

        public void Close()
        {
            lock (_gate)
            {
                _closed = true;
                _queue.Clear();
            }
        }

        private void Drain()
        {
            while (true)
            {
                IReadOnlyList<VolumeChange> batch;
                lock (_gate)
                {
                    if (_closed || _queue.Count == 0)
                    {
                        _draining = false;
                        return;
                    }

                    batch = _queue.Dequeue();
                }

                try
                {
                    sink.OnVolumeChanged(batch);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "A change receiver failed; the batch was dropped for it.");
                }
            }
        }
    }
}
