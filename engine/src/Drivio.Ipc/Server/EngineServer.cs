using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Engine;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Ipc.Messages;
using Drivio.Ipc.Transport;

namespace Drivio.Ipc.Server;

/// <summary>
/// Serves any <see cref="IDrivioEngine"/> on the control pipe: accepts connections of the current Windows
/// user, performs the hello with its version and client-limit rules, dispatches every method of
/// <see cref="ControlMethods"/> to the engine, forwards every engine event to the subscribed clients, routes
/// interaction requests to the client that handles them, and refuses guarded methods while the application
/// is locked as the method table documents.
/// </summary>
/// <remarks>
/// <para><b>Life cycle.</b> <see cref="Start"/> creates the pipe and begins to accept clients;
/// <see cref="StopAsync"/> (and <see cref="DisposeAsync"/>) announces
/// <see cref="ChannelCloseReason.EngineShuttingDown"/> to every client and closes the pipe. The server never
/// disposes the engine. When a client's <see cref="ControlMethods.Shutdown"/> stopped the engine, the server
/// answers it, closes every connection and completes <see cref="EngineStopped"/>, so that the hosting
/// process can end.</para>
/// <para><b>Clients.</b> Every call a connection's client makes runs inside <see cref="EngineCallContext.Enter"/>
/// with the client's <see cref="EngineHandshake.ClientId"/>, so that the engine can attribute it. When an
/// attached connection closes, the engine is told that its client has gone
/// (<see cref="IEngineClientTracking.DetachAsync"/>, when the engine's lifetime object offers it) - unless
/// another open connection carries the same client, which reconnected with the same
/// <see cref="EngineClientInfo.ClientInstanceId"/>. A frame whose request id cannot be read is answered with
/// id 0 (<see cref="IpcErrorCode.MalformedEnvelope"/>, or <see cref="IpcErrorCode.HandshakeRequired"/> before the
/// hello) and the connection is closed.</para>
/// <para><b>Threading.</b> Every member is thread-safe. Requests of one connection run concurrently; events
/// are queued per connection in the order the engine raised them, together with responses, so that the
/// events an operation caused reach its client before the operation's response.</para>
/// <para><b>Errors.</b> An exception of the engine becomes an envelope error: <see cref="EngineException"/>
/// its error (<see cref="IpcError.FromEngineError"/>), <see cref="OperationCanceledException"/>
/// <see cref="IpcErrorCode.Cancelled"/>, <see cref="ArgumentException"/> <see cref="IpcErrorCode.InvalidPayload"/>,
/// <see cref="NotSupportedException"/> <see cref="IpcErrorCode.NotSupported"/>, anything else
/// <see cref="IpcErrorCode.Internal"/> (logged).</para>
/// <para><b>Secrets.</b> No payload is ever logged; frames are cleared after use (<see cref="IpcSecretPolicy"/>).</para>
/// </remarks>
public sealed class EngineServer : IAsyncDisposable
{
    private static readonly Lazy<ControlDispatchTable> LazyTable = new(BuildTable, LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<long, ServerConnection> _connections = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource<ShutdownResult> _engineStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<Action> _unsubscribe = [];
    private readonly Guid _fallbackInstanceId = Guid.NewGuid();
    private readonly object _lifecycleGate = new();
    private readonly object _interactionEventGate = new();
    private readonly Dictionary<Guid, InteractionDelivery> _interactionDeliveries = [];
    private readonly SemaphoreSlim _clientTracking = new(1, 1);
    private Task? _acceptLoop;
    private Task? _stopTask;
    private long _nextConnectionId;
    private int _attachedClients;
    private int _shutdownsRunning;
    private long _lastDriveSequence;
    private bool _started;
    private volatile bool _stopping;

    /// <summary>Creates a server for an engine. Nothing is opened until <see cref="Start"/>.</summary>
    /// <param name="engine">The engine to serve; must not be <see langword="null"/>. The server does not own it.</param>
    /// <param name="options">The pipe name and the limits; must not be <see langword="null"/>.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The pipe name is not valid.</exception>
    public EngineServer(IDrivioEngine engine, EngineServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(options);
        if (!Drivio.Core.Hosting.InstanceNames.IsValidPipeName(options.PipeName))
        {
            throw new ArgumentException("The pipe name is not valid.", nameof(options));
        }

        Engine = engine;
        Options = options with
        {
            MaxClients = Math.Max(1, options.MaxClients),
            MaxQueuedFrames = Math.Max(EngineServerOptions.MinQueuedFrames, options.MaxQueuedFrames),
            MaxRequestsInFlight = Math.Max(1, options.MaxRequestsInFlight),
        };
        TimeProvider = options.TimeProvider;
        _logger = options.LoggerFactory.CreateLogger("Drivio.Ipc.Server");
        Interactions = new InteractionRouter(this, _logger);
    }

    /// <summary>The name of the pipe served, without <see cref="IpcProtocol.PipePathPrefix"/>.</summary>
    public string PipeName => Options.PipeName;

    /// <summary>The number of clients attached right now (hello accepted, connection open).</summary>
    public int ClientCount => Volatile.Read(ref _attachedClients);

    /// <summary>The number of open connections, attached or not.</summary>
    public int ConnectionCount => _connections.Count;

    /// <summary>
    /// Completes with the shutdown's result when a client's <see cref="ControlMethods.Shutdown"/> stopped the
    /// engine (<see cref="ShutdownResult.HasStopped"/>), its answer was sent and every connection was closed.
    /// Never faults and is never cancelled; it stays incomplete when the engine is stopped another way.
    /// </summary>
    public Task<ShutdownResult> EngineStopped => _engineStopped.Task;

    /// <summary>The engine served.</summary>
    internal IDrivioEngine Engine { get; }

    /// <summary>The effective options.</summary>
    internal EngineServerOptions Options { get; }

    /// <summary>The clock.</summary>
    internal TimeProvider TimeProvider { get; }

    /// <summary>The interaction router.</summary>
    internal InteractionRouter Interactions { get; }

    /// <summary>Serializes the engine's attach of a hello with the detach of a closed connection.</summary>
    internal SemaphoreSlim ClientTracking => _clientTracking;

    /// <summary>The dispatch table of the control channel; complete by construction.</summary>
    internal static ControlDispatchTable Table => LazyTable.Value;

    /// <summary>The sequence number of the latest drive change forwarded.</summary>
    internal long LastDriveSequence => Interlocked.Read(ref _lastDriveSequence);

    /// <summary>True while a shutdown runs or after the server began to stop.</summary>
    internal bool IsShuttingDown =>
        _stopping || Volatile.Read(ref _shutdownsRunning) > 0
        || Engine.Lifetime.Status.State is EngineReadyState.ShuttingDown or EngineReadyState.Stopped;

    /// <summary>The names of the methods of <see cref="ControlMethods"/> the server serves; for the contract test.</summary>
    /// <returns>The names, in table order of the dispatch table.</returns>
    public static IReadOnlyList<string> GetServedMethods() => Table.Handlers.Select(handler => handler.Method.Name).ToArray();

    /// <summary>The members of the engine surface whose events the server forwards (<c>Interface.Event</c>), each with its wire event; for the contract test.</summary>
    /// <returns>The pairs.</returns>
    public static IReadOnlyList<KeyValuePair<string, string>> GetForwardedEvents() =>
    [
        new("IEngineLifetime.StatusChanged", ControlEvents.EngineStatusChanged.Name),
        new("IDriveManager.DriveChanged", ControlEvents.DriveChanged.Name),
        new("ISettingsService.Changed", ControlEvents.SettingsChanged.Name),
        new("IEngineSettingsService.PresentationChanged", ControlEvents.PresentationChanged.Name),
        new("IAppLock.Changed", ControlEvents.LockChanged.Name),
        new("IActivityService.SaveStatusChanged", ControlEvents.SaveStatusChanged.Name),
        new("INotificationSource.NoticeRaised", ControlEvents.NoticeRaised.Name),
        new("IInteractionBroker.InteractionChanged", ControlEvents.InteractionChanged.Name),
        new("IActivityObserver.OnActivity", ControlEvents.ActivityBatch.Name),
        new("IInteractionHandler", ControlEvents.InteractionRequested.Name),
    ];

    /// <summary>Opens the pipe, subscribes to the engine's events and begins to accept clients.</summary>
    /// <exception cref="InvalidOperationException">The server was started or stopped already.</exception>
    /// <exception cref="UnauthorizedAccessException">A pipe of the same name exists and belongs to somebody else.</exception>
    /// <exception cref="IOException">The pipe could not be created.</exception>
    public void Start()
    {
        lock (_lifecycleGate)
        {
            if (_started || _stopping)
            {
                throw new InvalidOperationException("The server was started already.");
            }

            NamedPipeServerStream first = CreateListener();
            _started = true;
            SubscribeToEngine();
            ServerLog.Listening(_logger, PipeName);
            _acceptLoop = Task.Run(() => AcceptLoopAsync(first));
        }
    }

    /// <summary>
    /// Stops the server: no new connection is accepted, every client is told
    /// <see cref="ChannelCloseReason.EngineShuttingDown"/> after the frames it was already sent, and every
    /// connection is closed. Idempotent. The engine is not touched.
    /// </summary>
    /// <param name="cancellationToken">Stops waiting for the connections to close (they are closed regardless).</param>
    /// <returns>A task that completes when every connection is closed.</returns>
    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        Task stopTask;
        lock (_lifecycleGate)
        {
            _stopping = true;
            _stopTask ??= StopCoreAsync();
            stopTask = _stopTask;
        }

        return stopTask.WaitAsync(cancellationToken);
    }

    /// <summary>Stops the server (<see cref="StopAsync"/>) and releases what it holds. The engine is not disposed.</summary>
    /// <returns>A task that completes when everything is released.</returns>
    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Ends every connection at once, without the closing event - what clients see when the engine process
    /// dies. For tests of the clients' recovery.
    /// </summary>
    /// <returns>A task that completes when every connection is closed.</returns>
    internal async Task AbortAsync()
    {
        lock (_lifecycleGate)
        {
            _stopping = true;
            _stopTask ??= Task.CompletedTask;
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        if (_acceptLoop is not null)
        {
            await _acceptLoop.ConfigureAwait(false);
        }

        foreach (Action unsubscribe in _unsubscribe)
        {
            unsubscribe();
        }

        _unsubscribe.Clear();
        lock (_interactionEventGate)
        {
            _interactionDeliveries.Clear();
        }
        await Task.WhenAll(_connections.Values.ToArray().Select(connection =>
            connection.CloseAsync(null, null, discardPending: true, "aborted"))).ConfigureAwait(false);
        await Interactions.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Tells whether the application lock is engaged right now.</summary>
    /// <returns>True in the locked states.</returns>
    internal bool IsApplicationLocked() => Engine.Lock.Status.IsLocked;

    private NamedPipeServerStream CreateListener() => OperatingSystem.IsWindows()
        ? IpcPipeSecurity.CreateServerInstance(PipeName)
        : new NamedPipeServerStream(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    /// <summary>The engine's description for a refused hello; a minimal one when the engine has none.</summary>
    /// <returns>The description.</returns>
    internal EngineInfo DescribeEngine() =>
        Engine.Lifetime.Info ?? new EngineInfo
        {
            InstanceId = _fallbackInstanceId,
            ProductVersion = Options.ProductVersion ?? GetProductVersion(),
            HostingMode = EngineHostingMode.HostProcess,
            ProcessId = Environment.ProcessId,
            SessionId = OperatingSystem.IsWindows() ? ControlPipeName.GetCurrentSessionId() : 0,
            MaxClients = Options.MaxClients,
        };

    /// <summary>Reserves a client slot for a hello.</summary>
    /// <returns>True when a slot was free.</returns>
    internal bool TryReserveClientSlot()
    {
        while (true)
        {
            int current = Volatile.Read(ref _attachedClients);
            if (current >= Options.MaxClients)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _attachedClients, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    /// <summary>Releases a client slot.</summary>
    internal void ReleaseClientSlot() => Interlocked.Decrement(ref _attachedClients);

    /// <summary>Runs the engine's shutdown for a client and, when the engine stopped, ends the server after the answer.</summary>
    /// <param name="context">The request context.</param>
    /// <param name="request">The shutdown request.</param>
    /// <param name="cancellationToken">Cancels the wait for pending uploads.</param>
    /// <returns>The engine's answer.</returns>
    internal async ValueTask<ShutdownResult> ShutdownEngineAsync(RequestContext context, ShutdownRequest? request, CancellationToken cancellationToken)
    {
        if (context.Connection.IsRefusedForVersion && (request?.Reason ?? ShutdownReason.UserExit) != ShutdownReason.Restart)
        {
            throw new IpcFailureException(IpcError.Create(
                IpcErrorCode.AccessDenied, "A client of another protocol version may only ask for a restart of the engine."));
        }

        Interlocked.Increment(ref _shutdownsRunning);
        ShutdownResult result;
        try
        {
            result = await Engine.Lifetime.ShutdownAsync(request, context.Progress(ControlEvents.ShutdownProgress), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _shutdownsRunning);
        }

        if (result.HasStopped)
        {
            context.AfterResponse(() => OnEngineStopped(result));
        }

        return result;
    }

    /// <summary>Forgets a closed connection.</summary>
    /// <param name="connection">The connection.</param>
    /// <returns>A task that completes when its interaction registration is released.</returns>
    internal async Task OnConnectionClosedAsync(ServerConnection connection)
    {
        _connections.TryRemove(connection.Id, out _);
        await Interactions.OnConnectionClosedAsync(connection).ConfigureAwait(false);
        if (connection.WasAttached)
        {
            await DetachClientAsync(connection, connection.ClientId).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Tells the engine that a client has gone (<see cref="IEngineClientTracking.DetachAsync"/>) unless another
    /// open connection still carries the same client id - a client that reconnected with the same identity
    /// before its old connection was released. Never throws; a failure is logged.
    /// </summary>
    /// <param name="connection">The connection that no longer carries the client.</param>
    /// <param name="clientId">The client id the engine gave it.</param>
    /// <returns>A task that completes when the engine was told, or when there was nothing to tell.</returns>
    internal async Task DetachClientAsync(ServerConnection connection, Guid clientId)
    {
        if (clientId == Guid.Empty || Engine.Lifetime is not IEngineClientTracking tracking)
        {
            return;
        }

        await _clientTracking.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            foreach (ServerConnection other in _connections.Values)
            {
                if (!ReferenceEquals(other, connection) && other.IsAttached && other.ClientId == clientId)
                {
                    return;
                }
            }

            await tracking.DetachAsync(clientId, CancellationToken.None).ConfigureAwait(false);
            ServerLog.ClientDetached(_logger, connection.Id);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ServerLog.DetachFailed(_logger, connection.Id, exception);
        }
        finally
        {
            _clientTracking.Release();
        }
    }

    private static ControlDispatchTable BuildTable()
    {
        ControlDispatchTable table = ControlHandlers.Build();
        IReadOnlyList<string> missing = table.FindMissing();
        if (missing.Count > 0)
        {
            throw new InvalidOperationException("The dispatch table does not serve: " + string.Join(", ", missing) + ".");
        }

        return table;
    }

    private static string GetProductVersion() =>
        typeof(EngineServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(EngineServer).Assembly.GetName().Version?.ToString()
        ?? "0.0.0";

    private void OnEngineStopped(ShutdownResult result)
    {
        ServerLog.EngineStopped(_logger, result.Outcome);
        _stopping = true;
        _ = StopAsync(CancellationToken.None).ContinueWith(
            _ => _engineStopped.TrySetResult(result),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task StopCoreAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_acceptLoop is not null)
        {
            try
            {
                await _acceptLoop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Stopping.
            }
        }

        foreach (Action unsubscribe in _unsubscribe)
        {
            unsubscribe();
        }

        _unsubscribe.Clear();
        lock (_interactionEventGate)
        {
            _interactionDeliveries.Clear();
        }

        ServerConnection[] connections = _connections.Values.ToArray();
        await Task.WhenAll(connections.Select(connection =>
            connection.CloseAsync(ChannelCloseReason.EngineShuttingDown, null, discardPending: false, "engine shutting down"))).ConfigureAwait(false);
        await Interactions.DisposeAsync().ConfigureAwait(false);

        if (_started)
        {
            ServerLog.Stopped(_logger);
        }
    }

    private async Task AcceptLoopAsync(NamedPipeServerStream first)
    {
        NamedPipeServerStream? listener = first;
        CancellationToken token = _stop.Token;
        while (!token.IsCancellationRequested)
        {
            try
            {
                listener ??= CreateListener();
                await listener.WaitForConnectionAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                ServerLog.AcceptFailed(_logger, exception);
                if (listener is not null)
                {
                    await listener.DisposeAsync().ConfigureAwait(false);
                    listener = null;
                }

                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(200), TimeProvider, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                continue;
            }

            NamedPipeServerStream connected = listener;
            listener = null;
            Accept(connected);
        }

        if (listener is not null)
        {
            await listener.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void Accept(NamedPipeServerStream stream)
    {
        long id = Interlocked.Increment(ref _nextConnectionId);
        int open = _connections.Count;
        if (_stopping || open >= Options.MaxClients + 16)
        {
            ServerLog.ConnectionRefused(_logger, id, open);
            stream.Dispose();
            return;
        }

        var connection = new ServerConnection(this, id, stream, _logger);
        _connections[id] = connection;
        _ = Task.Run(connection.RunAsync);
    }

    private void SubscribeToEngine()
    {
        IDrivioEngine engine = Engine;

        EventHandler<EngineEventArgs<EngineStatus>> status = (_, e) =>
            Forward(ControlEvents.EngineStatusChanged, e.Data, OutboundKind.Coalescable, "engine.status");
        engine.Lifetime.StatusChanged += status;
        _unsubscribe.Add(() => engine.Lifetime.StatusChanged -= status);

        EventHandler<EngineEventArgs<Drivio.Core.Engine.DriveChange>> drives = (_, e) => OnDriveChanged(e.Data);
        engine.Drives.DriveChanged += drives;
        _unsubscribe.Add(() => engine.Drives.DriveChanged -= drives);

        EventHandler<AppSettingsChangedEventArgs> settings = (_, e) => Forward(
            ControlEvents.SettingsChanged,
            new SettingsChanged(e.Previous, e.Current, e.ChangedSections),
            OutboundKind.Essential,
            null,
            delivered: connection => connection.RememberSettings(e.Current));
        engine.Settings.Changed += settings;
        _unsubscribe.Add(() => engine.Settings.Changed -= settings);

        EventHandler<EngineEventArgs<PresentationSettings>> presentation = (_, e) =>
            Forward(ControlEvents.PresentationChanged, e.Data, OutboundKind.Coalescable, "presentation");
        engine.Settings.PresentationChanged += presentation;
        _unsubscribe.Add(() => engine.Settings.PresentationChanged -= presentation);

        EventHandler<AppLockChangedEventArgs> appLock = (_, e) =>
            Forward(ControlEvents.LockChanged, new LockChanged(e.Previous, e.Current), OutboundKind.Essential, null);
        engine.Lock.Changed += appLock;
        _unsubscribe.Add(() => engine.Lock.Changed -= appLock);

        EventHandler<EngineEventArgs<SaveStatus>> saving = (_, e) =>
            Forward(ControlEvents.SaveStatusChanged, e.Data, OutboundKind.Coalescable, "save");
        engine.Activity.SaveStatusChanged += saving;
        _unsubscribe.Add(() => engine.Activity.SaveStatusChanged -= saving);

        EventHandler<EngineEventArgs<EngineNotice>> notices = (_, e) =>
            Forward(ControlEvents.NoticeRaised, e.Data, OutboundKind.Essential, null);
        engine.Notifications.NoticeRaised += notices;
        _unsubscribe.Add(() => engine.Notifications.NoticeRaised -= notices);

        EventHandler<EngineEventArgs<InteractionStatus>> interactions = (_, e) => OnInteractionChanged(e.Data);
        engine.Interactions.InteractionChanged += interactions;
        _unsubscribe.Add(() => engine.Interactions.InteractionChanged -= interactions);
    }

    private void OnDriveChanged(Drivio.Core.Engine.DriveChange change)
    {
        long sequence = change.Sequence;
        long current = Interlocked.Read(ref _lastDriveSequence);
        while (sequence > current)
        {
            long seen = Interlocked.CompareExchange(ref _lastDriveSequence, sequence, current);
            if (seen == current)
            {
                break;
            }

            current = seen;
        }

        bool coalescable = change.Kind == DriveChangeKind.StatusChanged;
        Forward(
            ControlEvents.DriveChanged,
            change,
            coalescable ? OutboundKind.Coalescable : OutboundKind.Essential,
            coalescable ? "drive:" + change.DriveId.ToString("D") : null);
    }

    private void OnInteractionChanged(InteractionStatus status)
    {
        Guid id = status.Request.Id;
        lock (_interactionEventGate)
        {
            _interactionDeliveries.TryGetValue(id, out InteractionDelivery? delivery);
            if (status.IsFinished)
            {
                // A request can time out or lose every handler before the router chooses a connection.
                // Keep the pending-then-final ordering even in that case.
                if (delivery is { Announced: false })
                {
                    ForwardInteraction(delivery.Status);
                }

                _interactionDeliveries.Remove(id);
                ForwardInteraction(status);
                foreach (ServerConnection connection in _connections.Values)
                {
                    connection.EndHandling(id);
                }

                return;
            }

            delivery ??= new InteractionDelivery(status);
            delivery.Status = status;
            _interactionDeliveries[id] = delivery;

            // With several clients the engine sees the router as one handler. Delay its first Pending
            // announcement until the router has actually chosen a connection; a prediction could name a
            // client that disconnects before the request reaches it.
            Guid? handler = status.HandlerClientId ?? Interactions.HandlerOf(id);
            if (!delivery.Announced && handler is null && status.State == InteractionState.Pending && Interactions.HasHandlers)
            {
                return;
            }

            delivery.Announced = true;
            delivery.ClientId = handler;
            ForwardInteraction(handler is { } client ? status with { HandlerClientId = client } : status);
        }
    }

    /// <summary>Announces the first pending state, or a fallback, after the router picked a real connection.</summary>
    /// <param name="interactionId">The interaction whose target changed.</param>
    /// <param name="clientId">The chosen connection's client, or null when it has no identity.</param>
    internal void OnInteractionTargetChanged(Guid interactionId, Guid? clientId)
    {
        lock (_interactionEventGate)
        {
            if (!_interactionDeliveries.TryGetValue(interactionId, out InteractionDelivery? delivery)
                || delivery.Status.IsFinished || delivery.Status.HandlerClientId is not null
                || (delivery.Announced && delivery.ClientId == clientId))
            {
                return;
            }

            delivery.Announced = true;
            delivery.ClientId = clientId;
            ForwardInteraction(delivery.Status with { HandlerClientId = clientId });
        }
    }

    /// <summary>Names the router's actual client in pending-state snapshots returned over the pipe.</summary>
    /// <param name="statuses">The engine's pending interactions, in their existing order.</param>
    /// <returns>The same states with a selected handling client when one exists.</returns>
    internal IReadOnlyList<InteractionStatus> NameHandlingClients(IReadOnlyList<InteractionStatus> statuses) =>
        [.. statuses.Select(status =>
            status.HandlerClientId is null && Interactions.HandlerOf(status.Request.Id) is { } handler
                ? status with { HandlerClientId = handler }
                : status)];

    private void ForwardInteraction(InteractionStatus status) => Forward(
        ControlEvents.InteractionChanged,
        status,
        OutboundKind.Essential,
        null,
        alsoTo: connection => connection.IsHandling(status.Request.Id));

    private sealed class InteractionDelivery(InteractionStatus status)
    {
        public InteractionStatus Status { get; set; } = status;

        public bool Announced { get; set; }

        public Guid? ClientId { get; set; }
    }

    private void Forward<T>(
        IpcEvent<T> definition,
        T payload,
        OutboundKind kind,
        string? coalesceKey,
        Func<ServerConnection, bool>? alsoTo = null,
        Action<ServerConnection>? delivered = null)
    {
        if (payload is null)
        {
            return;
        }

        byte[] frame;
        try
        {
            frame = IpcFrameWriter.Encode(IpcSerializer.CreateEvent(definition, payload), IpcProtocol.MaxFrameBytes);
        }
        catch (Exception exception) when (exception is IpcFrameTooLargeException or JsonException or NotSupportedException)
        {
            ServerLog.EventNotEncoded(_logger, definition.Name, exception);
            return;
        }

        foreach (ServerConnection connection in _connections.Values)
        {
            if (connection.Wants(definition) || (alsoTo is not null && connection.IsAttached && alsoTo(connection)))
            {
                connection.SendFrame(new OutboundFrame(frame, kind, coalesceKey));
                delivered?.Invoke(connection);
            }
        }
    }
}
