using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Storage;

namespace Drivio.Engine.Runtime;

/// <summary>
/// One drive at run time: its definition, its live state and everything that moves the state - connect,
/// sign-in, automatic reconnect, disconnect with saving, health check, unexpected dismount. All state
/// changes follow <see cref="DriveStateMachine"/>; operations on the drive run one after the other.
/// </summary>
internal sealed partial class DriveRuntime
{
    private readonly object _sync = new();
    private ITimer? _spaceRefresh;
    private readonly DriveManager _manager;
    private readonly EngineContext _engine;
    private readonly ILogger _logger;
    private DriveDefinition _definition;
    private DriveStatus _status;
    private DriveActivity? _activityOverride;
    private ConnectWatchdog? _activityWatchdog;
    private CancellationTokenSource? _activityCancellation;
    private readonly HashSet<Guid> _activityInteractions = [];
    private bool _activityTimedOut;
    private ConnectAttempt? _attempt;
    private DriveConnection? _connection;
    private ReconnectLoop? _reconnect;
    private SaveCoordinator.SaveEntry? _save;
    private bool _disconnecting;
    private int _activeInteractions;
    private int _reconnectCount;
    private EngineError? _lastError;
    private int _countersDirty;
    private bool _isReading;
    private bool _isWriting;

    public DriveRuntime(DriveManager manager, EngineContext engine, DriveDefinition definition, bool isNewerSchema)
    {
        _manager = manager;
        _engine = engine;
        _logger = engine.LoggerFactory.CreateLogger<DriveRuntime>();
        _definition = definition;
        Id = definition.Id;
        IsNewerSchema = isNewerSchema;
        _status = DriveStatus.Disconnected(Id, engine.Time.GetUtcNow()) with { UnhonouredOptions = ComputeIdleUnhonoured(definition) };
    }

    public Guid Id { get; }

    /// <summary>True when the stored definition was written by a newer build: listed, never connected or edited.</summary>
    public bool IsNewerSchema { get; }

    public DriveDefinition Definition
    {
        get
        {
            lock (_sync)
            {
                return _definition;
            }
        }
    }

    public DriveStatus Status
    {
        get
        {
            lock (_sync)
            {
                return _status;
            }
        }
    }

    public DriveSnapshot Snapshot()
    {
        lock (_sync)
        {
            return new DriveSnapshot(_definition, _status);
        }
    }

    /// <summary>The connection while the drive has a volume, mounted or being reconnected.</summary>
    public DriveConnection? Connection
    {
        get
        {
            lock (_sync)
            {
                return _connection;
            }
        }
    }

    /// <summary>The monitor of the drive's volume while it is mounted.</summary>
    public IVolumeMonitor? Monitor => Connection is { IsLive: true } connection ? connection.Session.Monitor : null;

    public int ReconnectCount
    {
        get
        {
            lock (_sync)
            {
                return _reconnectCount;
            }
        }
    }

    public EngineError? LastError
    {
        get
        {
            lock (_sync)
            {
                return _lastError;
            }
        }
    }

    /// <summary>True when the drive waits for the application to be unlocked before it connects.</summary>
    public bool WaitsForUnlock
    {
        get
        {
            lock (_sync)
            {
                return _status.WaitReason == DriveWaitReason.AppUnlock && _status.State == DriveState.Disconnected;
            }
        }
    }

    /// <summary>
    /// Replaces the definition (the engine already stored it) without raising anything; the caller raises
    /// the list change. A drive in error or waiting for a sign-in returns to "disconnected" when asked to.
    /// </summary>
    public void ReplaceDefinitionSilently(DriveDefinition definition, bool resetFailure)
    {
        lock (_sync)
        {
            _definition = definition;
            DriveState state = _status.State;
            if (resetFailure && state is DriveState.Error or DriveState.SignInRequired && _connection is null)
            {
                TransitionLocked(DriveTrigger.Reset, null, out _);
            }
            else if (state == DriveState.Disconnected)
            {
                _status = _status with { UnhonouredOptions = ComputeIdleUnhonoured(definition) };
            }
        }
    }

    /// <summary>Recomputes the options that cannot be honoured while the drive is not connected (machine facts or settings changed).</summary>
    public bool RefreshIdleUnhonoured()
    {
        lock (_sync)
        {
            if (_connection is not null)
            {
                return false;
            }

            IReadOnlyList<UnhonouredOption> current = ComputeIdleUnhonoured(_definition);
            if (current.SequenceEqual(_status.UnhonouredOptions))
            {
                return false;
            }

            _status = _status with { UnhonouredOptions = current };
            return true;
        }
    }

    /// <summary>Marks the drive as waiting for the application to be unlocked (or not).</summary>
    public void SetWaitingForUnlock(bool waiting)
    {
        bool changed = false;
        lock (_sync)
        {
            if (_status.State == DriveState.Disconnected)
            {
                DriveWaitReason reason = waiting ? DriveWaitReason.AppUnlock : DriveWaitReason.None;
                if (_status.WaitReason != reason)
                {
                    _status = _status with { WaitReason = reason };
                    changed = true;
                }
            }
        }

        if (changed)
        {
            _manager.RaiseStatusChanged(this, DriveState.Disconnected);
        }
    }

    /// <summary>Starts a row activity on a resting drive (adding, editing, deleting, authorizing).</summary>
    /// <returns>False when another operation is running on the drive.</returns>
    public bool TryBeginActivity(DriveActivity activity, CancellationTokenSource? cancellation = null, bool allowConnected = false)
    {
        DriveState previous;
        ConnectWatchdog activityWatchdog;
        lock (_sync)
        {
            if (_activityOverride is not null || _disconnecting || _attempt is not null)
            {
                return false;
            }

            previous = _status.State;
            bool resting = previous is DriveState.Disconnected or DriveState.Error or DriveState.SignInRequired
                || (allowConnected && previous == DriveState.Connected);
            if (!resting)
            {
                return false;
            }

            _activityOverride = activity;
            _activityTimedOut = false;
            _activityCancellation = cancellation;
            _activityInteractions.Clear();
            activityWatchdog = new ConnectWatchdog(_engine.Time, _engine.Tuning.ActivityWatchdog, OnActivityTimedOut);
            _activityWatchdog = activityWatchdog;
            _status = _status with { Activity = activity };
        }

        activityWatchdog.Start();
        Publish(previous);
        return true;
    }

    /// <summary>True after the activity exceeded its limit. The internal busy guard stays held until its work actually stops.</summary>
    public bool ActivityTimedOut
    {
        get { lock (_sync) return _activityTimedOut; }
    }

    private void OnActivityTimedOut()
    {
        CancellationTokenSource? cancellation;
        DriveState previous;
        lock (_sync)
        {
            if (_activityOverride is null || _activityTimedOut)
                return;

            _activityTimedOut = true;
            cancellation = _activityCancellation;
            previous = _status.State;
            _status = _status with
            {
                State = DriveState.Error,
                Activity = DriveActivity.Idle,
                Error = EngineError.Create(EngineErrorKind.Timeout, "The drive operation did not finish within 60 seconds; its result may still be pending.", Id),
                SinceUtc = _engine.Time.GetUtcNow(),
            };
        }

        // A cancellation request is safe only for the stage that accepts this token. The row stops spinning,
        // while _activityOverride still prevents another operation until the original task completes.
        try { cancellation?.Cancel(); }
        catch (ObjectDisposedException) { }
        Publish(previous);
    }

    /// <summary>Ends a row activity.</summary>
    public void EndActivity(bool publish = true)
    {
        DriveState previous;
        ConnectWatchdog? watchdog;
        lock (_sync)
        {
            if (_activityOverride is null)
            {
                return;
            }

            _activityOverride = null;
            _activityCancellation = null;
            _activityInteractions.Clear();
            watchdog = _activityWatchdog;
            _activityWatchdog = null;
            previous = _status.State;
            _status = _status with { Activity = DriveStateMachine.GetDefaultActivity(_status.State) };
        }

        watchdog?.Dispose();
        if (publish)
        {
            Publish(previous);
        }
    }

    /// <summary>True while a connect, sign-in, disconnect or other operation runs on the drive.</summary>
    public bool IsBusy
    {
        get
        {
            lock (_sync)
            {
                return _activityOverride is not null || _disconnecting || _attempt is not null || DriveStateMachine.IsBusy(_status.State);
            }
        }
    }

    /// <summary>A provider learned a fact worth keeping with the drive.</summary>
    public void Learn(string key, string? value) => _manager.ApplyLearnedSetting(Id, key, value);

    /// <summary>The volume reported that its label was changed in the file manager.</summary>
    public void OnLabelChanged(string label) => _manager.ApplyLabelAlias(Id, label);

    /// <summary>An interaction for this drive was raised or ended.</summary>
    public void OnInteractionChanged(InteractionStatus status)
    {
        DriveState previous;
        bool publish = false;
        ConnectWatchdog? watchdog;
        lock (_sync)
        {
            if (_activityWatchdog is { } activityWatchdog)
            {
                if (!status.IsFinished && _activityInteractions.Add(status.Request.Id))
                    activityWatchdog.Pause();
                else if (status.IsFinished && _activityInteractions.Remove(status.Request.Id))
                    activityWatchdog.Resume();
            }

            watchdog = _attempt?.Watchdog;
            if (_attempt is null)
            {
                return;
            }

            if (!status.IsFinished && !_attempt.SeenInteractions.Contains(status.Request.Id))
            {
                _attempt.SeenInteractions.Add(status.Request.Id);
                _activeInteractions++;
                watchdog?.Pause();
                previous = _status.State;
                if (previous is DriveState.Connecting or DriveState.Reconnecting)
                {
                    DriveWaitReason reason = status.Request.Kind == InteractionKind.BrowserSignIn ? DriveWaitReason.BrowserSignIn : DriveWaitReason.UserPrompt;
                    publish = TransitionLocked(DriveTrigger.SignInStarted, s => s with { Stage = DriveConnectStage.SigningIn, WaitReason = reason }, out previous);
                }
            }
            else if (status.IsFinished && _attempt.SeenInteractions.Remove(status.Request.Id))
            {
                _activeInteractions = Math.Max(0, _activeInteractions - 1);
                watchdog?.Resume();
                previous = _status.State;
                if (_activeInteractions == 0 && previous == DriveState.WaitingForSignIn)
                {
                    publish = TransitionLocked(DriveTrigger.SignInCompleted, s => s with { Stage = DriveConnectStage.Authenticating }, out previous);
                }
            }
            else
            {
                return;
            }
        }

        if (publish)
        {
            Publish(previous);
        }
    }

    /// <summary>The volume's figures changed; the row is refreshed at the next counter tick.</summary>
    public void MarkCountersDirty() => Interlocked.Exchange(ref _countersDirty, 1);

    /// <summary>The volume's read and write indicators changed.</summary>
    public void SetIndicators(bool isReading, bool isWriting)
    {
        lock (_sync)
        {
            _isReading = isReading;
            _isWriting = isWriting;
        }

        MarkCountersDirty();
    }

    /// <summary>Recomputes counters, speeds and indicators when they changed since the last tick.</summary>
    /// <returns>True when the status changed and has to be published.</returns>
    public bool RefreshCounters()
    {
        if (Interlocked.Exchange(ref _countersDirty, 0) == 0)
        {
            return false;
        }

        DriveConnection? connection = Connection;
        if (connection is not { IsLive: true })
        {
            return false;
        }

        DriveTransferCounters counters;
        try
        {
            IVolumeMonitor monitor = connection.Session.Monitor;
            VolumeUsage usage = connection.Session.Volume.GetUsage();
            int failed = usage.FailedUploads ?? monitor.GetPendingUploads().Count(upload => upload.NeedsAttention);
            DriveActivitySnapshot? details = usage.UploadBytesPerSecond.HasValue && usage.DownloadBytesPerSecond.HasValue
                ? null : monitor.GetActivitySnapshot();
            counters = DriveTransferCounters.From(usage, details, failed);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogDebug(exception, "The counters of drive {DriveId} could not be read.", Id);
            return false;
        }

        lock (_sync)
        {
            if (_connection != connection)
            {
                return false;
            }

            bool monitoring = _definition.Advanced.MonitorProcessAccess && connection.Effective.MonitorProcessAccess;
            DriveStatus updated = _status with
            {
                Transfers = counters,
                IsReading = monitoring && _isReading,
                IsWriting = monitoring && _isWriting,
            };
            if (updated == _status)
            {
                return false;
            }

            _status = updated;
            return true;
        }
    }

    private static DriveOperationResult Failure(Guid driveId, EngineErrorKind kind, string message, DriveSnapshot? drive) => new()
    {
        DriveId = driveId,
        Drive = drive,
        Error = EngineError.Create(kind, message, driveId),
    };

    private DriveOperationResult Fail(EngineErrorKind kind, string message) => Failure(Id, kind, message, Snapshot());

    private DriveOperationResult Fail(EngineError error) => new() { DriveId = Id, Drive = Snapshot(), Error = error };

    private DriveOperationResult Succeeded() => new() { DriveId = Id, Drive = Snapshot() };

    /// <summary>Applies a trigger of the state machine. The caller holds <see cref="_sync"/> and publishes afterwards.</summary>
    private bool TransitionLocked(DriveTrigger trigger, Func<DriveStatus, DriveStatus>? adjust, out DriveState previous)
    {
        previous = _status.State;
        if (!DriveStateMachine.TryTransition(previous, trigger, out DriveState next))
        {
            _logger.LogWarning("Drive {DriveId}: {Trigger} is not a transition of {State}; ignored.", Id, trigger, previous);
            return false;
        }

        DateTimeOffset now = _engine.Time.GetUtcNow();
        DriveStatus status;
        if (next == DriveState.Disconnected)
        {
            status = DriveStatus.Disconnected(Id, now) with
            {
                UnhonouredOptions = ComputeIdleUnhonoured(_definition),
                Space = _status.Space,
                SpaceAsOfUtc = _status.SpaceAsOfUtc,
                Activity = _activityOverride ?? DriveActivity.Idle,
            };
        }
        else
        {
            status = _status with
            {
                State = next,
                SinceUtc = next == previous ? _status.SinceUtc : now,
                Activity = _activityOverride ?? DriveStateMachine.GetDefaultActivity(next),
                Stage = next is DriveState.Connecting or DriveState.Reconnecting or DriveState.WaitingForSignIn ? _status.Stage : null,
                WaitReason = DriveWaitReason.None,
                NextRetryAtUtc = null,
            };

            if (next == DriveState.Connected)
            {
                status = status with { Error = null, RetryAttempt = 0, Stage = null };
            }
        }

        if (adjust is not null)
        {
            status = adjust(status);
        }

        _status = status;
        _logger.LogInformation("Drive {DriveId}: {Previous} -> {Next} ({Trigger}).", Id, previous, next, trigger);
        return true;
    }

    private void Publish(DriveState previous) => _manager.RaiseStatusChanged(this, previous);

    /// <summary>
    /// Takes the live state of a drive the machine-wide service runs (CR-131): its state, mount, capacity and
    /// error as the service reports them. Ignored while the engine holds the drive itself.
    /// </summary>
    /// <param name="hosted">The service's status of the drive.</param>
    public void ApplyHostedStatus(DriveStatus hosted)
    {
        ArgumentNullException.ThrowIfNull(hosted);
        DriveState previous;
        lock (_sync)
        {
            if (_connection is not null || _attempt is not null)
            {
                return;
            }

            previous = _status.State;
            _status = hosted with { DriveId = Id, Activity = _status.Activity };
        }

        Publish(previous);
    }

    private void UpdateStatus(Func<DriveStatus, DriveStatus> mutate)
    {
        DriveState previous;
        lock (_sync)
        {
            previous = _status.State;
            _status = mutate(_status);
        }

        Publish(previous);
    }

    private void SetStage(ConnectAttempt attempt, DriveConnectStage stage)
    {
        attempt.Cancellation.Token.ThrowIfCancellationRequested();
        DriveState previous;
        lock (_sync)
        {
            if (!ReferenceEquals(_attempt, attempt) || _status.Stage == stage)
            {
                return;
            }

            previous = _status.State;
            _status = _status with { Stage = stage };
        }

        Publish(previous);
    }

    private IReadOnlyList<UnhonouredOption> ComputeIdleUnhonoured(DriveDefinition definition)
    {
        try
        {
            return DriveOptionResolver.Resolve(definition, _engine.Profile, _engine.CurrentSettings).Unhonoured;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogDebug(exception, "The options of drive {DriveId} could not be resolved.", definition.Id);
            return [];
        }
    }

    private void ClearSessionSecrets()
    {
        if (!Definition.Behavior.SignInOnEachConnection)
        {
            return;
        }

        try
        {
            _engine.Secrets.ClearMemory(SecretScope.ForDrive(Id));
        }
        catch (SecretStoreException exception)
        {
            _logger.LogWarning(exception, "The session secrets of drive {DriveId} could not be dropped.", Id);
        }
    }

    private static async ValueTask DisposeQuietlyAsync(IAsyncDisposable? disposable, ILogger logger, string what)
    {
        if (disposable is null)
        {
            return;
        }

        try
        {
            await disposable.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "The {What} could not be released cleanly.", what);
        }
    }
}
