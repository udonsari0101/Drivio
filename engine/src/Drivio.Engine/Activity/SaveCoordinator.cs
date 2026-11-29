using Microsoft.Extensions.Logging;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;

namespace Drivio.Engine.Runtime;

/// <summary>
/// The "saving" state of the engine: which drives wait for their pending uploads before they are taken away,
/// how far they are, and the user's decisions about the wait. Raises the save status when saving starts, at
/// most twice per second while it progresses, and when it ends.
/// </summary>
internal sealed class SaveCoordinator : IDisposable
{
    private static readonly TimeSpan RaiseInterval = TimeSpan.FromMilliseconds(500);
    private readonly object _gate = new();
    private readonly Dictionary<Guid, SaveEntry> _entries = [];
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private SaveStatus _status = SaveStatus.Idle;
    private DateTimeOffset _lastRaised = DateTimeOffset.MinValue;
    private ITimer? _pendingRaise;

    public SaveCoordinator(TimeProvider time, ILogger<SaveCoordinator> logger)
    {
        _time = time;
        _logger = logger;
    }

    public event EventHandler<EngineEventArgs<SaveStatus>>? SaveStatusChanged;

    /// <summary>The saving state right now. Never blocks.</summary>
    public SaveStatus Current => Volatile.Read(ref _status);

    /// <summary>Starts saving one drive.</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="name">The drive's name.</param>
    /// <param name="reason">Why.</param>
    /// <param name="deadline">When the engine stops waiting by itself; <see langword="null"/> for no limit.</param>
    /// <param name="canCancel">Whether the user may call the disconnect or exit off.</param>
    /// <param name="initial">The pending figures at the start.</param>
    /// <returns>The entry the save reports to and reads the decision from.</returns>
    public SaveEntry Begin(Guid driveId, string name, SaveReason reason, DateTimeOffset? deadline, bool canCancel, VolumeFlushProgress initial)
    {
        var entry = new SaveEntry(this, driveId, name, reason, deadline, canCancel, _time.GetUtcNow(), initial);
        lock (_gate)
        {
            if (_entries.Remove(driveId, out SaveEntry? previous))
            {
                previous.Decision.TrySetResult(SaveDecision.LeaveForLater);
            }

            _entries[driveId] = entry;
        }

        _logger.LogInformation("Saving pending uploads of drive {DriveId} before it is taken away ({Reason}).", driveId, reason);
        Publish(force: true);
        return entry;
    }

    /// <summary>Applies the user's decision to the drives being saved.</summary>
    public EngineResult Resolve(SaveDecision decision, IReadOnlyList<Guid>? driveIds)
    {
        List<SaveEntry> affected;
        lock (_gate)
        {
            affected = [.. _entries.Values.Where(entry => driveIds is null || driveIds.Contains(entry.DriveId))];
        }

        if (decision == SaveDecision.Cancel && affected.Any(entry => !entry.CanCancel))
        {
            return EngineResult.Failure(Drivio.Core.Drives.EngineErrorKind.NotSupported, "The wait cannot be cancelled while Windows ends the session.");
        }

        foreach (SaveEntry entry in affected)
        {
            entry.Decision.TrySetResult(decision);
        }

        return EngineResult.Success;
    }

    /// <summary>Tells whether a drive is being saved right now.</summary>
    public bool IsSaving(Guid driveId)
    {
        lock (_gate)
        {
            return _entries.ContainsKey(driveId);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _pendingRaise?.Dispose();
            _pendingRaise = null;
            foreach (SaveEntry entry in _entries.Values)
            {
                entry.Decision.TrySetResult(SaveDecision.LeaveForLater);
            }
        }
    }

    internal void Update(SaveEntry entry, VolumeFlushProgress progress)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(entry.DriveId, out SaveEntry? current) || !ReferenceEquals(current, entry))
            {
                return;
            }

            entry.Progress = progress;
        }

        Publish(force: false);
    }

    internal void End(SaveEntry entry)
    {
        bool removed;
        lock (_gate)
        {
            removed = _entries.TryGetValue(entry.DriveId, out SaveEntry? current) && ReferenceEquals(current, entry)
                && _entries.Remove(entry.DriveId);
        }

        entry.Decision.TrySetResult(SaveDecision.LeaveForLater);
        if (removed)
        {
            Publish(force: true);
        }
    }

    private void Publish(bool force)
    {
        SaveStatus status;
        lock (_gate)
        {
            DateTimeOffset now = _time.GetUtcNow();
            if (!force && now - _lastRaised < RaiseInterval)
            {
                if (_pendingRaise is null)
                {
                    TimeSpan wait = RaiseInterval - (now - _lastRaised);
                    _pendingRaise = _time.CreateTimer(_ => OnDelayedRaise(), null, wait, Timeout.InfiniteTimeSpan);
                }

                return;
            }

            _pendingRaise?.Dispose();
            _pendingRaise = null;
            _lastRaised = now;
            status = Build();
            Volatile.Write(ref _status, status);
            Raise(status);
        }
    }

    private void OnDelayedRaise()
    {
        lock (_gate)
        {
            _pendingRaise?.Dispose();
            _pendingRaise = null;
        }

        Publish(force: true);
    }

    private SaveStatus Build()
    {
        if (_entries.Count == 0)
        {
            return SaveStatus.Idle;
        }

        List<SaveEntry> entries = [.. _entries.Values.OrderBy(entry => entry.Order)];
        SaveReason reason = entries.Select(entry => entry.Reason).OrderByDescending(Priority).First();
        DateTimeOffset? deadline = entries.All(entry => entry.Deadline is not null) ? entries.Min(entry => entry.Deadline) : null;
        return new SaveStatus
        {
            Reason = reason,
            Drives = [.. entries.Select(entry => new DriveSaveStatus
            {
                DriveId = entry.DriveId,
                Name = entry.Name,
                PendingUploads = entry.Progress.PendingUploads,
                FailedUploads = entry.Progress.FailedUploads,
                PendingBytes = entry.Progress.PendingBytes,
                CurrentPath = entry.Progress.CurrentPath,
            })],
            PendingUploads = entries.Sum(entry => entry.Progress.PendingUploads),
            PendingBytes = entries.Sum(entry => entry.Progress.PendingBytes),
            SentBytes = entries.Sum(entry => entry.Progress.SentBytes),
            BytesPerSecond = entries.Sum(entry => entry.Progress.BytesPerSecond),
            StartedUtc = entries.Min(entry => entry.Started),
            DeadlineUtc = deadline,
            CanCancel = entries.All(entry => entry.CanCancel),
        };

        static int Priority(SaveReason reason) => reason switch
        {
            SaveReason.SessionEnding => 5,
            SaveReason.Exit => 4,
            SaveReason.Lock => 3,
            SaveReason.Reconfiguration => 2,
            SaveReason.Disconnect => 1,
            _ => 0,
        };
    }

    private void Raise(SaveStatus status)
    {
        EventHandler<EngineEventArgs<SaveStatus>>? handler = SaveStatusChanged;
        if (handler is null)
        {
            return;
        }

        var args = new EngineEventArgs<SaveStatus>(status);
        foreach (EventHandler<EngineEventArgs<SaveStatus>> single in handler.GetInvocationList().Cast<EventHandler<EngineEventArgs<SaveStatus>>>())
        {
            try
            {
                single(this, args);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogError(exception, "A save-status handler failed.");
            }
        }
    }

    /// <summary>One drive being saved.</summary>
    internal sealed class SaveEntry : IProgress<VolumeFlushProgress>
    {
        private static long s_order;
        private readonly SaveCoordinator _owner;

        public SaveEntry(SaveCoordinator owner, Guid driveId, string name, SaveReason reason, DateTimeOffset? deadline, bool canCancel, DateTimeOffset started, VolumeFlushProgress initial)
        {
            _owner = owner;
            DriveId = driveId;
            Name = name;
            Reason = reason;
            Deadline = deadline;
            CanCancel = canCancel;
            Started = started;
            Progress = initial;
            Order = Interlocked.Increment(ref s_order);
        }

        public Guid DriveId { get; }

        public string Name { get; }

        public SaveReason Reason { get; }

        public DateTimeOffset? Deadline { get; }

        public bool CanCancel { get; }

        public DateTimeOffset Started { get; }

        public long Order { get; }

        public VolumeFlushProgress Progress { get; set; }

        /// <summary>Completes with the user's decision (or <see cref="SaveDecision.LeaveForLater"/> when the save ends without one).</summary>
        public TaskCompletionSource<SaveDecision> Decision { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Report(VolumeFlushProgress value) => _owner.Update(this, value);

        /// <summary>Ends the save of this drive.</summary>
        public void End() => _owner.End(this);
    }
}
