using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Drivio.App.Hosting;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using ClientState = Drivio.Ipc.Client.EngineConnectionState;
using EngineClient = Drivio.Ipc.Client.EngineClient;

namespace Drivio.App.Engine;

/// <summary>Where the user interface stands with its engine.</summary>
public enum EngineConnectionState
{
    /// <summary>Not started yet.</summary>
    NotStarted = 0,

    /// <summary>The engine is being started or reached, or the handshake runs.</summary>
    Connecting = 1,

    /// <summary>Attached; the snapshots are current.</summary>
    Connected = 2,

    /// <summary>The engine was lost (the background process ended) and is being started again.</summary>
    Reconnecting = 3,

    /// <summary>The engine could not be started or reached after every attempt; the user can retry.</summary>
    Unavailable = 4,

    /// <summary>The engine refused this client: another protocol version, or its client limit is reached.</summary>
    Refused = 5,
}

/// <summary>
/// The engine as the screens of the user interface see it: the engine surface for calls, and the state and
/// events of the engine on the user-interface thread.
/// </summary>
/// <remarks>
/// <para><b>The one place of marshalling.</b> The engine raises its events on arbitrary threads. The session
/// subscribes to every one of them once, posts each to the user-interface thread in the order received,
/// updates its snapshots there, and then raises its own events - always on the user-interface thread. Screens
/// subscribe to the session, never to the engine's events directly.</para>
/// <para><b>Calls</b> go to <see cref="Engine"/> directly; they are thread-safe. A remote engine may throw
/// <see cref="EngineException"/> when it is unreachable; screens let the session know through
/// <see cref="ReportUnreachable"/>.</para>
/// </remarks>
internal interface IEngineSession
{
    /// <summary>Where the session stands.</summary>
    EngineConnectionState ConnectionState { get; }

    /// <summary>Why the session is <see cref="EngineConnectionState.Unavailable"/> or <see cref="EngineConnectionState.Refused"/>; otherwise <see langword="null"/>.</summary>
    EngineError? ConnectionError { get; }

    /// <summary>The engine; <see langword="null"/> before the first successful connection.</summary>
    IDrivioEngine? Engine { get; }

    /// <summary>The engine's description from the handshake; <see langword="null"/> before it.</summary>
    EngineInfo? Info { get; }

    /// <summary>The engine's status as last announced.</summary>
    EngineStatus Status { get; }

    /// <summary>The drives in list order, as last announced. Replaced as a whole on every change.</summary>
    IReadOnlyList<DriveSnapshot> Drives { get; }

    /// <summary>The application lock as last announced.</summary>
    AppLockStatus LockStatus { get; }

    /// <summary>The saving state as last announced.</summary>
    SaveStatus SaveStatus { get; }

    /// <summary>The presentation (language, font) as last announced.</summary>
    PresentationSettings Presentation { get; }

    /// <summary>Raised on the user-interface thread when the connection state changed (also after a reconnect with a fresh snapshot).</summary>
    event EventHandler? ConnectionChanged;

    /// <summary>Raised on the user-interface thread after <see cref="Status"/> changed.</summary>
    event EventHandler<EngineStatus>? StatusChanged;

    /// <summary>Raised on the user-interface thread after <see cref="Drives"/> was updated for a change.</summary>
    event EventHandler<DriveChange>? DriveChanged;

    /// <summary>Raised on the user-interface thread after <see cref="Drives"/> was read anew as a whole.</summary>
    event EventHandler? DrivesReloaded;

    /// <summary>Raised on the user-interface thread after <see cref="LockStatus"/> changed.</summary>
    event EventHandler<AppLockChangedEventArgs>? LockChanged;

    /// <summary>Raised on the user-interface thread after <see cref="SaveStatus"/> changed.</summary>
    event EventHandler<SaveStatus>? SaveStatusChanged;

    /// <summary>Raised on the user-interface thread after <see cref="Presentation"/> changed.</summary>
    event EventHandler<PresentationSettings>? PresentationChanged;

    /// <summary>Raised on the user-interface thread when the settings document changed.</summary>
    event EventHandler<AppSettingsChangedEventArgs>? SettingsChanged;

    /// <summary>Raised on the user-interface thread for every notice of the engine.</summary>
    event EventHandler<EngineNotice>? NoticeRaised;

    /// <summary>Raised on the user-interface thread for every change of an interaction.</summary>
    event EventHandler<InteractionStatus>? InteractionChanged;

    /// <summary>Tells the session that a call found the engine unreachable; it shows the busy state and reconnects.</summary>
    /// <param name="exception">The exception the call threw.</param>
    void ReportUnreachable(EngineException exception);

    /// <summary>Connects again after <see cref="EngineConnectionState.Unavailable"/> (the "retry" of the unavailable state).</summary>
    /// <returns>A task that completes when the attempt ended.</returns>
    Task RetryAsync();
}

/// <summary>The engine session of the user interface.</summary>
internal sealed partial class EngineSession : ObservableObject, IEngineSession, IAsyncDisposable
{
    private readonly IEngineConnector _connector;
    private readonly IUiDispatcher _ui;
    private readonly EngineClientInfo _clientInfo;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly IReadOnlyList<TimeSpan> _retryDelays;
    private readonly CancellationTokenSource _stopping = new();
    private IInteractionHandler? _interactionHandler;
    private IAsyncDisposable? _handlerRegistration;
    private long _lastDriveSequence;
    private bool _subscribed;
    private int _connectRunning;
    private ITimer? _recoveryTimer;
    private int _recoveryGeneration;
    private int _recoverySeconds = 15;
    private bool _disposed;

    /// <summary>Creates the session; nothing happens until <see cref="StartAsync"/>.</summary>
    /// <param name="connector">Obtains the engine.</param>
    /// <param name="ui">The user-interface thread.</param>
    /// <param name="clientInfo">What the session tells the engine about this client.</param>
    /// <param name="logger">Logging.</param>
    /// <param name="timeProvider">The clock of the retry pauses.</param>
    /// <param name="retryDelays">The pauses before the attempts after a failed first one; <see langword="null"/> for <see cref="Drivio.Ipc.IpcProtocol.EngineRestartDelays"/>.</param>
    public EngineSession(
        IEngineConnector connector,
        IUiDispatcher ui,
        EngineClientInfo clientInfo,
        ILogger logger,
        TimeProvider timeProvider,
        IReadOnlyList<TimeSpan>? retryDelays = null)
    {
        ArgumentNullException.ThrowIfNull(connector);
        ArgumentNullException.ThrowIfNull(ui);
        ArgumentNullException.ThrowIfNull(clientInfo);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _connector = connector;
        _ui = ui;
        _clientInfo = clientInfo;
        _logger = logger;
        _time = timeProvider;
        _retryDelays = retryDelays ?? Drivio.Ipc.IpcProtocol.EngineRestartDelays;
    }

    /// <inheritdoc />
    [ObservableProperty]
    public partial EngineConnectionState ConnectionState { get; private set; }

    /// <inheritdoc />
    [ObservableProperty]
    public partial EngineError? ConnectionError { get; private set; }

    /// <inheritdoc />
    [ObservableProperty]
    public partial IDrivioEngine? Engine { get; private set; }

    /// <inheritdoc />
    [ObservableProperty]
    public partial EngineInfo? Info { get; private set; }

    /// <inheritdoc />
    [ObservableProperty]
    public partial EngineStatus Status { get; private set; } = EngineStatus.Stopped;

    /// <inheritdoc />
    [ObservableProperty]
    public partial IReadOnlyList<DriveSnapshot> Drives { get; private set; } = [];

    /// <inheritdoc />
    [ObservableProperty]
    public partial AppLockStatus LockStatus { get; private set; } = AppLockStatus.Disabled;

    /// <inheritdoc />
    [ObservableProperty]
    public partial SaveStatus SaveStatus { get; private set; } = SaveStatus.Idle;

    /// <inheritdoc />
    [ObservableProperty]
    public partial PresentationSettings Presentation { get; private set; } = PresentationSettings.Default;

    /// <summary>The kind of engine this session uses.</summary>
    public EngineSourceKind SourceKind => _connector.Kind;

    /// <inheritdoc />
    public event EventHandler? ConnectionChanged;

    /// <inheritdoc />
    public event EventHandler<EngineStatus>? StatusChanged;

    /// <inheritdoc />
    public event EventHandler<DriveChange>? DriveChanged;

    /// <inheritdoc />
    public event EventHandler? DrivesReloaded;

    /// <inheritdoc />
    public event EventHandler<AppLockChangedEventArgs>? LockChanged;

    /// <inheritdoc />
    public event EventHandler<SaveStatus>? SaveStatusChanged;

    /// <inheritdoc />
    public event EventHandler<PresentationSettings>? PresentationChanged;

    /// <inheritdoc />
    public event EventHandler<AppSettingsChangedEventArgs>? SettingsChanged;

    /// <inheritdoc />
    public event EventHandler<EngineNotice>? NoticeRaised;

    /// <inheritdoc />
    public event EventHandler<InteractionStatus>? InteractionChanged;

    /// <summary>The handler that carries the engine's interactions out; registered with the engine after every attach. Set before <see cref="StartAsync"/>.</summary>
    /// <param name="handler">The handler; <see langword="null"/> for none.</param>
    public void SetInteractionHandler(IInteractionHandler? handler) => _interactionHandler = handler;

    /// <summary>Connects to the engine, retrying with the documented pauses. Call on the user-interface thread.</summary>
    /// <param name="cancellationToken">Cancels the attempts.</param>
    /// <returns>A task that completes when the session is connected, refused or unavailable.</returns>
    public Task StartAsync(CancellationToken cancellationToken) => ConnectAsync(cancellationToken, initial: true);

    private async Task ConnectAsync(CancellationToken cancellationToken, bool initial = false, bool manual = false)
    {
        if (_disposed || Interlocked.Exchange(ref _connectRunning, 1) != 0)
        {
            return;
        }

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
            CancelRecovery();
            SetConnection(initial || manual ? EngineConnectionState.Connecting : EngineConnectionState.Reconnecting, null);
            for (int attempt = 0; ; attempt++)
            {
                linked.Token.ThrowIfCancellationRequested();
                EngineError? failure = await TryConnectOnceAsync(linked.Token, manual).ConfigureAwait(true);
                if (failure is null || ConnectionState == EngineConnectionState.Refused)
                {
                    return;
                }

                if (Engine is EngineClient { ConnectionState: ClientState.EngineStopped or ClientState.Disposed })
                {
                    SetConnection(EngineConnectionState.Unavailable, failure);
                    return;
                }

                if (!initial || attempt >= _retryDelays.Count)
                {
                    _logger.LogWarning("The engine could not be reached after {Attempts} attempts.", attempt + 1);
                    SetConnection(EngineConnectionState.Unavailable, failure);
                    ScheduleRecovery(failure);
                    return;
                }

                TimeSpan delay = _retryDelays[attempt];
                _logger.LogWarning("The engine could not be reached; next attempt in {Delay}.", delay);
                await Task.Delay(delay, _time, linked.Token).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _stopping.IsCancellationRequested)
        {
            _logger.LogInformation("Connecting to the engine was cancelled.");
        }
        finally
        {
            Volatile.Write(ref _connectRunning, 0);
        }
    }

    /// <inheritdoc />
    public Task RetryAsync() => ConnectAsync(CancellationToken.None, manual: true);

    // An activation or resume can arrive well before the next timer. Never undo an explicit engine stop.
    internal void RetryIfPending()
    {
        if (!_disposed && _recoveryTimer is not null && Volatile.Read(ref _connectRunning) == 0)
            _ = ConnectAsync(CancellationToken.None);
    }

    private void ScheduleRecovery(EngineError error)
    {
        if (_disposed || _connector.Kind != EngineSourceKind.Host || _recoveryTimer is not null
            || error.Kind is not (EngineErrorKind.EngineUnavailable or EngineErrorKind.ConnectionClosed or EngineErrorKind.Timeout)
            || Engine is EngineClient { ConnectionState: ClientState.EngineStopped or ClientState.Disposed })
            return;

        int generation = ++_recoveryGeneration;
        _logger.LogInformation("Checking for the background engine again in {Seconds} seconds.", _recoverySeconds);
        _recoveryTimer = _time.CreateTimer(_ => _ui.Post(() =>
        {
            if (generation == _recoveryGeneration)
                RetryIfPending();
        }), null, TimeSpan.FromSeconds(_recoverySeconds), Timeout.InfiniteTimeSpan);
        _recoverySeconds = Math.Min(120, _recoverySeconds * 2);
    }

    private void CancelRecovery()
    {
        ++_recoveryGeneration;
        _recoveryTimer?.Dispose();
        _recoveryTimer = null;
    }

    /// <summary>
    /// Replaces an engine that refused this window for its protocol version: asks it to stop for a restart
    /// (the one request such an engine still accepts), drops it, and connects anew - which starts an engine of
    /// this version. Call on the user-interface thread.
    /// </summary>
    /// <returns>A task that completes when the new attempt ended.</returns>
    public async Task RestartEngineAsync()
    {
        if (Engine is null)
        {
            // A remote engine of another version refused the connection itself: stop it through the pipe.
            try
            {
                bool stopped = await _connector.ReplaceIncompatibleEngineAsync(_stopping.Token).ConfigureAwait(true);
                _logger.LogInformation("Engine of another version stopped: {Stopped}.", stopped);
            }
            catch (EngineException exception)
            {
                _logger.LogWarning(exception, "The engine of the other version could not be stopped.");
            }
        }
        else if (Engine is { } engine)
        {
            try
            {
                ShutdownResult result = await engine.Lifetime.ShutdownAsync(
                    new ShutdownRequest { Reason = ShutdownReason.Restart, PendingUploads = PendingUploadHandling.Wait },
                    null,
                    _stopping.Token).ConfigureAwait(true);
                _logger.LogInformation("The engine of the other version was asked to stop: {Outcome}.", result.Outcome);
            }
            catch (EngineException exception)
            {
                _logger.LogWarning(exception, "The engine of the other version did not accept the stop request.");
            }

            Unsubscribe(engine);
            Engine = null;
            try
            {
                await engine.DisposeAsync().ConfigureAwait(true);
            }
            catch (Exception exception) when (exception is EngineException or ObjectDisposedException)
            {
                _logger.LogDebug(exception, "The old engine object did not close cleanly.");
            }
        }

        await StartAsync(CancellationToken.None).ConfigureAwait(true);
    }

    /// <inheritdoc />
    public void ReportUnreachable(EngineException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        _logger.LogWarning(exception, "A call found the engine unreachable ({Kind}).", exception.Kind);
        _ui.Post(() =>
        {
            if (!_disposed && ConnectionState == EngineConnectionState.Connected
                && exception.Kind is EngineErrorKind.EngineUnavailable or EngineErrorKind.ConnectionClosed or EngineErrorKind.Timeout)
            {
                SetConnection(EngineConnectionState.Reconnecting, exception.Error);
                ScheduleRecovery(exception.Error);
            }
        });
    }

    /// <summary>Reads the drive list anew (after a gap in the change sequence or a reset). Call on the user-interface thread.</summary>
    /// <returns>A task that completes when the list was read.</returns>
    public async Task ReloadDrivesAsync()
    {
        IDrivioEngine? engine = Engine;
        if (engine is null)
        {
            return;
        }

        try
        {
            IReadOnlyList<DriveSnapshot> drives = await engine.Drives.GetDrivesAsync(_stopping.Token).ConfigureAwait(true);
            Drives = drives;
            DrivesReloaded?.Invoke(this, EventArgs.Empty);
        }
        catch (EngineException exception)
        {
            ReportUnreachable(exception);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            // Shutting down.
        }
    }

    /// <summary>Detaches: unsubscribes, withdraws the interaction handler and disposes the engine object (an in-process engine stops; a remote engine keeps running).</summary>
    /// <returns>A task that completes when the session is closed.</returns>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelRecovery();
        await _stopping.CancelAsync().ConfigureAwait(false);
        IDrivioEngine? engine = Engine;
        if (engine is not null)
        {
            Unsubscribe(engine);
        }

        if (_handlerRegistration is { } registration)
        {
            _handlerRegistration = null;
            try
            {
                await registration.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is EngineException or ObjectDisposedException or OperationCanceledException)
            {
                _logger.LogDebug(exception, "The interaction handler could not be withdrawn.");
            }
        }

        if (engine is not null)
        {
            try
            {
                await engine.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is EngineException or ObjectDisposedException or OperationCanceledException)
            {
                _logger.LogDebug(exception, "The engine object did not close cleanly.");
            }
        }

        _stopping.Dispose();
    }

    private async Task<EngineError?> TryConnectOnceAsync(CancellationToken cancellationToken, bool manual)
    {
        IDrivioEngine? engine = Engine;
        try
        {
            if (engine is null)
            {
                engine = await _connector.ConnectAsync(cancellationToken).ConfigureAwait(true);
                if (_disposed)
                {
                    await engine.DisposeAsync().ConfigureAwait(true);
                    cancellationToken.ThrowIfCancellationRequested();
                }
                Subscribe(engine);
                Engine = engine;
            }
            else if (engine is EngineClient client && (client.ConnectionState == ClientState.Unavailable
                || (manual && client.ConnectionState == ClientState.EngineStopped)))
            {
                await client.ReconnectAsync(cancellationToken).ConfigureAwait(true);
            }

            EngineHandshake handshake = await engine.Lifetime.AttachAsync(_clientInfo, cancellationToken).ConfigureAwait(true);
            Info = handshake.Engine;
            if (!handshake.Accepted)
            {
                _logger.LogError(
                    "The engine refused this window: {Kind} (engine {EngineVersion}, protocol {Protocol}).",
                    handshake.Error!.Kind, handshake.Engine.ProductVersion, handshake.Engine.ProtocolVersion);
                SetConnection(EngineConnectionState.Refused, handshake.Error);
                return handshake.Error;
            }

            await LoadSnapshotAsync(engine, handshake.Status, cancellationToken).ConfigureAwait(true);
            await RegisterInteractionHandlerAsync(engine, cancellationToken).ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();
            if (engine is EngineClient remote && remote.ConnectionState != ClientState.Connected)
                return EngineError.Create(EngineErrorKind.EngineUnavailable, "The connection changed during startup.");
            _logger.LogInformation(
                "Attached to the {Source} engine {Version} (instance {Instance}).",
                _connector.Kind, handshake.Engine.ProductVersion, handshake.Engine.InstanceId);
            SetConnection(EngineConnectionState.Connected, null);
            return null;
        }
        catch (EngineException exception)
        {
            _logger.LogWarning(exception, "The engine is not reachable ({Kind}).", exception.Kind);
            if (exception.Kind is EngineErrorKind.ProtocolVersionMismatch or EngineErrorKind.TooManyClients)
            {
                SetConnection(EngineConnectionState.Refused, exception.Error);
            }

            return exception.Error;
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            _logger.LogError(exception, "The {Source} engine could not be created.", _connector.Kind);
            return EngineError.Create(EngineErrorKind.EngineUnavailable, exception.GetType().Name);
        }
    }

    private async Task LoadSnapshotAsync(IDrivioEngine engine, EngineStatus? status, CancellationToken cancellationToken)
    {
        Status = status ?? engine.Lifetime.Status;
        StatusChanged?.Invoke(this, Status);
        LockStatus = await engine.Lock.GetStatusAsync(cancellationToken).ConfigureAwait(true);
        SaveStatus = await engine.Activity.GetSaveStatusAsync(cancellationToken).ConfigureAwait(true);
        Presentation = engine.Settings.Presentation;
        PresentationChanged?.Invoke(this, Presentation);
        _lastDriveSequence = 0;
        Drives = await engine.Drives.GetDrivesAsync(cancellationToken).ConfigureAwait(true);
        DrivesReloaded?.Invoke(this, EventArgs.Empty);
    }

    private async Task RegisterInteractionHandlerAsync(IDrivioEngine engine, CancellationToken cancellationToken)
    {
        if (_interactionHandler is null)
        {
            return;
        }

        if (_handlerRegistration is { } previous)
        {
            _handlerRegistration = null;
            try
            {
                await previous.DisposeAsync().ConfigureAwait(true);
            }
            catch (Exception exception) when (exception is EngineException or ObjectDisposedException)
            {
                _logger.LogDebug(exception, "The previous interaction handler could not be withdrawn.");
            }
        }

        _handlerRegistration = await engine.Interactions.RegisterHandlerAsync(_interactionHandler, cancellationToken).ConfigureAwait(true);
    }

    private void SetConnection(EngineConnectionState state, EngineError? error)
    {
        if (state is EngineConnectionState.Connected or EngineConnectionState.Refused)
        {
            CancelRecovery();
            _recoverySeconds = 15;
        }
        bool changed = ConnectionState != state || !Equals(ConnectionError, error);
        ConnectionState = state;
        ConnectionError = error;
        if (changed)
        {
            ConnectionChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void Subscribe(IDrivioEngine engine)
    {
        if (_subscribed)
        {
            return;
        }

        engine.Lifetime.StatusChanged += OnStatusChanged;
        engine.Drives.DriveChanged += OnDriveChanged;
        engine.Lock.Changed += OnLockChanged;
        engine.Activity.SaveStatusChanged += OnSaveStatusChanged;
        engine.Settings.PresentationChanged += OnPresentationChanged;
        engine.Settings.Changed += OnSettingsChanged;
        engine.Notifications.NoticeRaised += OnNoticeRaised;
        engine.Interactions.InteractionChanged += OnInteractionChanged;
        if (engine is Drivio.Ipc.Client.EngineClient client)
        {
            client.ConnectionStateChanged += OnClientConnectionChanged;
        }

        _subscribed = true;
    }

    private void Unsubscribe(IDrivioEngine engine)
    {
        if (!_subscribed)
        {
            return;
        }

        engine.Lifetime.StatusChanged -= OnStatusChanged;
        engine.Drives.DriveChanged -= OnDriveChanged;
        engine.Lock.Changed -= OnLockChanged;
        engine.Activity.SaveStatusChanged -= OnSaveStatusChanged;
        engine.Settings.PresentationChanged -= OnPresentationChanged;
        engine.Settings.Changed -= OnSettingsChanged;
        engine.Notifications.NoticeRaised -= OnNoticeRaised;
        engine.Interactions.InteractionChanged -= OnInteractionChanged;
        if (engine is Drivio.Ipc.Client.EngineClient client)
        {
            client.ConnectionStateChanged -= OnClientConnectionChanged;
        }

        _subscribed = false;
    }

    // ---- engine events: arbitrary threads -> user-interface thread, in arrival order

    private void OnStatusChanged(object? sender, EngineEventArgs<EngineStatus> e) => _ui.Post(() => ApplyStatus(e.Data));

    private void OnDriveChanged(object? sender, EngineEventArgs<DriveChange> e) => _ui.Post(() => ApplyDriveChange(e.Data));

    private void OnLockChanged(object? sender, AppLockChangedEventArgs e) => _ui.Post(() =>
    {
        LockStatus = e.Current;
        LockChanged?.Invoke(this, e);
    });

    private void OnSaveStatusChanged(object? sender, EngineEventArgs<SaveStatus> e) => _ui.Post(() =>
    {
        SaveStatus = e.Data;
        SaveStatusChanged?.Invoke(this, e.Data);
    });

    private void OnPresentationChanged(object? sender, EngineEventArgs<PresentationSettings> e) => _ui.Post(() =>
    {
        Presentation = e.Data;
        PresentationChanged?.Invoke(this, e.Data);
    });

    private void OnSettingsChanged(object? sender, AppSettingsChangedEventArgs e) => _ui.Post(() => SettingsChanged?.Invoke(this, e));

    private void OnNoticeRaised(object? sender, EngineEventArgs<EngineNotice> e) => _ui.Post(() => NoticeRaised?.Invoke(this, e.Data));

    private void OnInteractionChanged(object? sender, EngineEventArgs<InteractionStatus> e) => _ui.Post(() => InteractionChanged?.Invoke(this, e.Data));

    private void OnClientConnectionChanged(object? sender, Drivio.Ipc.Client.EngineConnectionStateChangedEventArgs e) => _ui.Post(() =>
    {
        if (_disposed || !ReferenceEquals(sender, Engine) || sender is not EngineClient client || client.ConnectionState != e.Current)
        {
            return;
        }

        switch (e.Current)
        {
            case Drivio.Ipc.Client.EngineConnectionState.Connected:
                _logger.LogInformation("The control connection is back (engine restarted: {Restarted}).", e.EngineRestarted);
                if (ConnectionState != EngineConnectionState.Connected)
                    _ = ConnectAsync(CancellationToken.None);
                break;
            case Drivio.Ipc.Client.EngineConnectionState.Reconnecting:
                CancelRecovery();
                SetConnection(EngineConnectionState.Reconnecting, e.Error);
                break;
            case Drivio.Ipc.Client.EngineConnectionState.Unavailable:
                if (e.Error?.Kind is EngineErrorKind.ProtocolVersionMismatch or EngineErrorKind.TooManyClients)
                {
                    SetConnection(EngineConnectionState.Refused, e.Error);
                    break;
                }

                EngineError failure = e.Error ?? EngineError.Create(EngineErrorKind.EngineUnavailable, "The engine cannot be reached.");
                SetConnection(EngineConnectionState.Unavailable, failure);
                ScheduleRecovery(failure);
                break;
            case Drivio.Ipc.Client.EngineConnectionState.EngineStopped:
                CancelRecovery();
                SetConnection(EngineConnectionState.Unavailable, e.Error ?? EngineError.Create(EngineErrorKind.EngineUnavailable, "The engine stopped."));
                break;
        }
    });

    // ---- state updates on the user-interface thread

    private void ApplyStatus(EngineStatus status)
    {
        if (_disposed)
        {
            return;
        }

        EngineStatus previous = Status;
        Status = status;
        StatusChanged?.Invoke(this, status);

        if (status.State == EngineReadyState.Stopped && ConnectionState == EngineConnectionState.Connected)
        {
            _logger.LogWarning("The engine stopped; waiting for it to come back.");
            SetConnection(EngineConnectionState.Reconnecting, null);
        }
        else if (status.State != EngineReadyState.Stopped && ConnectionState == EngineConnectionState.Reconnecting
                 && Engine is not EngineClient)
        {
            _ = ConnectAsync(CancellationToken.None);
        }
        else if (previous.LockState != status.LockState && Engine is { } engine)
        {
            LockStatus = engine.Lock.Status;
        }
    }

    private void ApplyDriveChange(DriveChange change)
    {
        if (_disposed)
        {
            return;
        }

        if (_lastDriveSequence != 0 && change.Sequence > _lastDriveSequence + 1)
        {
            _logger.LogInformation("Drive changes {From} to {To} were missed; reading the list again.", _lastDriveSequence + 1, change.Sequence - 1);
            _lastDriveSequence = change.Sequence;
            _ = ReloadDrivesAsync();
            return;
        }

        _lastDriveSequence = Math.Max(_lastDriveSequence, change.Sequence);
        IReadOnlyList<DriveSnapshot>? updated = DriveListUpdate.Apply(Drives, change);
        if (updated is null)
        {
            _ = ReloadDrivesAsync();
            return;
        }

        Drives = updated;
        DriveChanged?.Invoke(this, change);
    }
}

/// <summary>Applies one drive change to a drive list. Pure.</summary>
internal static class DriveListUpdate
{
    /// <summary>Applies a change.</summary>
    /// <param name="drives">The list in display order.</param>
    /// <param name="change">The change.</param>
    /// <returns>The new list; <see langword="null"/> when the list has to be read anew (a reset).</returns>
    public static IReadOnlyList<DriveSnapshot>? Apply(IReadOnlyList<DriveSnapshot> drives, DriveChange change)
    {
        ArgumentNullException.ThrowIfNull(drives);
        ArgumentNullException.ThrowIfNull(change);
        switch (change.Kind)
        {
            case DriveChangeKind.Added:
            case DriveChangeKind.Updated:
            case DriveChangeKind.StatusChanged:
            {
                if (change.Drive is null)
                {
                    return drives;
                }

                var list = drives.ToList();
                int index = list.FindIndex(drive => drive.Definition.Id == change.Drive.Definition.Id);
                if (index >= 0)
                {
                    list[index] = change.Drive;
                }
                else
                {
                    list.Add(change.Drive);
                }

                return list.AsReadOnly();
            }

            case DriveChangeKind.Removed:
            {
                Guid id = change.Drive?.Definition.Id ?? change.DriveId;
                return drives.Where(drive => drive.Definition.Id != id).ToList().AsReadOnly();
            }

            case DriveChangeKind.Reordered:
            {
                var position = new Dictionary<Guid, int>();
                for (int index = 0; index < change.Order.Count; index++)
                {
                    position.TryAdd(change.Order[index], index);
                }

                return drives
                    .Select((drive, index) => (drive, index))
                    .OrderBy(entry => position.TryGetValue(entry.drive.Definition.Id, out int at) ? at : change.Order.Count + entry.index)
                    .Select(entry => entry.drive)
                    .ToList()
                    .AsReadOnly();
            }

            default:
                return null;
        }
    }
}
