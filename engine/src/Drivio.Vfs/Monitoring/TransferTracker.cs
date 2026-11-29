using Drivio.Core.FileSystem;

namespace Drivio.Vfs.Monitoring;

/// <summary>
/// Creates and follows the transfers of one volume: ids, states, progress (throttled to the progress
/// interval), speeds, and the list of unfinished transfers.
/// </summary>
/// <remarks>Thread-safe.</remarks>
internal sealed class TransferTracker
{
    private readonly Guid _driveId;
    private readonly ObserverHub _hub;
    private readonly TimeProvider _time;
    private readonly Func<TimeSpan> _progressInterval;
    private readonly Lock _gate = new();
    private readonly Dictionary<long, Transfer> _active = [];
    private long _nextId;

    public TransferTracker(Guid driveId, ObserverHub hub, TimeProvider time, Func<TimeSpan> progressInterval)
    {
        _driveId = driveId;
        _hub = hub;
        _time = time;
        _progressInterval = progressInterval;
    }

    public Transfer Start(TransferDirection direction, string path, string? remoteName, long? totalBytes, int processId, string? processName, TransferState initial = TransferState.Queued)
    {
        long id = Interlocked.Increment(ref _nextId);
        DateTimeOffset now = _time.GetUtcNow();
        var info = new TransferInfo
        {
            TransferId = id,
            DriveId = _driveId,
            Direction = direction,
            Path = path,
            RemoteName = remoteName,
            TotalBytes = totalBytes,
            State = initial,
            ProcessId = processId,
            ProcessName = processName,
            QueuedAt = now,
        };
        var transfer = new Transfer(this, info);
        lock (_gate)
            _active.Add(id, transfer);
        _hub.TransferChanged(info);
        return transfer;
    }

    public IReadOnlyList<TransferInfo> Snapshot()
    {
        lock (_gate)
            return _active.Values.Select(t => t.Current).OrderBy(t => t.QueuedAt).ThenBy(t => t.TransferId).ToArray();
    }

    public Transfer? Find(long id)
    {
        lock (_gate)
            return _active.GetValueOrDefault(id);
    }

    public (long Download, long Upload, int ActiveDownloads, int ActiveUploads) Speeds()
    {
        long down = 0;
        long up = 0;
        int downs = 0;
        int ups = 0;
        lock (_gate)
        {
            foreach (Transfer transfer in _active.Values)
            {
                TransferInfo info = transfer.Current;
                if (info.State != TransferState.Running)
                    continue;
                if (info.Direction == TransferDirection.Download)
                {
                    down += transfer.Speed;
                    downs++;
                }
                else
                {
                    up += transfer.Speed;
                    ups++;
                }
            }
        }

        return (down, up, downs, ups);
    }

    private void Finish(long id)
    {
        lock (_gate)
            _active.Remove(id);
    }

    /// <summary>One transfer. Its methods are thread-safe and ignore calls after the final state.</summary>
    internal sealed class Transfer
    {
        private readonly TransferTracker _owner;
        private readonly Lock _gate = new();
        private readonly Queue<(long Timestamp, long Bytes)> _samples = new();
        private TransferInfo _info;
        private long _lastProgressReport;
        private CancellationTokenSource? _cancellation;

        public Transfer(TransferTracker owner, TransferInfo info)
        {
            _owner = owner;
            _info = info;
        }

        public long Id => _info.TransferId;

        public TransferInfo Current
        {
            get
            {
                lock (_gate)
                    return _info;
            }
        }

        public long Speed
        {
            get
            {
                lock (_gate)
                    return ComputeSpeed(_owner._time.GetTimestamp());
            }
        }

        /// <summary>Lets <see cref="Cancel"/> stop the work behind the transfer.</summary>
        public void Attach(CancellationTokenSource cancellation)
        {
            lock (_gate)
                _cancellation = cancellation;
        }

        /// <summary>Cancels the work behind the transfer (user action).</summary>
        public bool Cancel()
        {
            CancellationTokenSource? cancellation;
            lock (_gate)
            {
                if (_info.IsFinished)
                    return false;
                cancellation = _cancellation;
                UserCancelled = true;
            }

            try
            {
                cancellation?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The work already ended.
            }

            return true;
        }

        public bool UserCancelled { get; private set; }

        public void SetPath(string path) => Update(info => info with { Path = path }, report: false);

        public void Running(int round = 1)
        {
            DateTimeOffset now = _owner._time.GetUtcNow();
            Update(info => info with
            {
                State = TransferState.Running,
                Round = round,
                StartedAt = info.StartedAt ?? now,
                TransferredBytes = 0,
            }, report: true);
        }

        public void Delayed() => Update(info => info with { State = TransferState.Delayed }, report: true);

        /// <summary>Changes the number of bytes the transfer moves (an upload that sends only the changed ranges of a file).</summary>
        public void SetTotal(long? totalBytes) => Update(info => info with { TotalBytes = totalBytes }, report: true);

        public void Queued() => Update(info => info with { State = TransferState.Queued }, report: true);

        public void Retrying(VfsStatus status, string? message) =>
            Update(info => info with
            {
                State = TransferState.Retrying,
                RetryCount = info.RetryCount + 1,
                ErrorStatus = status,
                ErrorMessage = message,
                BytesPerSecond = 0,
            }, report: true);

        public void Progress(long transferredBytes)
        {
            long now = _owner._time.GetTimestamp();
            bool report;
            TransferInfo snapshot;
            lock (_gate)
            {
                if (_info.IsFinished)
                    return;
                _samples.Enqueue((now, transferredBytes));
                while (_samples.Count > 2 && _owner._time.GetElapsedTime(_samples.Peek().Timestamp, now) > TimeSpan.FromSeconds(3))
                    _samples.Dequeue();
                long total = _info.TotalBytes is { } t ? Math.Min(t, transferredBytes) : transferredBytes;
                _info = _info with { TransferredBytes = total, BytesPerSecond = ComputeSpeed(now) };
                report = _lastProgressReport == 0 || _owner._time.GetElapsedTime(_lastProgressReport, now) >= _owner._progressInterval();
                if (report)
                    _lastProgressReport = now;
                snapshot = _info;
            }

            if (report)
                _owner._hub.TransferChanged(snapshot);
        }

        public void Completed() => End(TransferState.Completed, TransferStopReason.Completed, null, null);

        public void Failed(VfsStatus status, string? message) => End(TransferState.Failed, TransferStopReason.None, status, message);

        public void Cancelled(TransferStopReason reason) => End(TransferState.Cancelled, reason, null, null);

        private void End(TransferState state, TransferStopReason reason, VfsStatus? status, string? message)
        {
            DateTimeOffset now = _owner._time.GetUtcNow();
            TransferInfo snapshot;
            lock (_gate)
            {
                if (_info.IsFinished)
                    return;
                _info = _info with
                {
                    State = state,
                    StopReason = reason,
                    ErrorStatus = status ?? _info.ErrorStatus,
                    ErrorMessage = message ?? _info.ErrorMessage,
                    CompletedAt = now,
                    BytesPerSecond = 0,
                    TransferredBytes = state == TransferState.Completed && _info.TotalBytes is { } total ? total : _info.TransferredBytes,
                };
                snapshot = _info;
                _cancellation = null;
            }

            _owner.Finish(snapshot.TransferId);
            _owner._hub.TransferChanged(snapshot);
        }

        private void Update(Func<TransferInfo, TransferInfo> change, bool report)
        {
            TransferInfo snapshot;
            lock (_gate)
            {
                if (_info.IsFinished)
                    return;
                _info = change(_info);
                snapshot = _info;
                if (_info.State != TransferState.Running)
                    _samples.Clear();
            }

            if (report)
                _owner._hub.TransferChanged(snapshot);
        }

        private long ComputeSpeed(long now)
        {
            if (_samples.Count < 2)
                return 0;
            (long firstTime, long firstBytes) = _samples.Peek();
            double seconds = _owner._time.GetElapsedTime(firstTime, now).TotalSeconds;
            long bytes = _info.TransferredBytes - firstBytes;
            return seconds <= 0.05 || bytes <= 0 ? 0 : (long)(bytes / seconds);
        }
    }
}
