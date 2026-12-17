using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Hosting;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Ipc.Messages;
using Drivio.Ipc.Transport;

namespace Drivio.Ipc.Client;

/// <summary>
/// The engine surface over the control pipe: an <see cref="IDrivioEngine"/> whose every member is forwarded
/// to the engine of the background process through the typed method table (<see cref="ControlMethods"/>),
/// whose events are the engine's events, and which carries out the engine's interaction requests with the
/// handler the user interface registers.
/// </summary>
/// <remarks>
/// <para><b>Connecting.</b> <see cref="ConnectAsync"/> connects to the control pipe of the current Windows
/// user (starting the engine with <see cref="EngineClientOptions.HostLauncher"/> when the pipe is absent),
/// checks that the pipe belongs to that user, performs the hello, and returns an attached client. A refused
/// hello is reported as <see cref="EngineException"/> of kind
/// <see cref="EngineErrorKind.ProtocolVersionMismatch"/> or <see cref="EngineErrorKind.TooManyClients"/>.</para>
/// <para><b>Calls.</b> Every member behaves as the engine's own: outcomes are values. A request whose method
/// is not long-running is given up after its time limit (<see cref="IpcMethod.Timeout"/>, otherwise
/// <see cref="EngineClientOptions.DefaultRequestTimeout"/>): the client sends a cancellation and throws
/// <see cref="EngineException"/> of kind <see cref="EngineErrorKind.EngineUnavailable"/>. A cancelled token
/// sends a cancellation; the engine's answer is still awaited for <see cref="EngineClientOptions.CancelGracePeriod"/>,
/// so that an operation that was under way reports its cancellation in its result. Envelope errors become
/// exceptions: <see cref="IpcErrorCode.Cancelled"/> an <see cref="OperationCanceledException"/>,
/// <see cref="IpcErrorCode.InvalidPayload"/> an <see cref="ArgumentException"/>, every other code an
/// <see cref="EngineException"/> with <see cref="IpcError.ToEngineError"/> (for example
/// <see cref="EngineErrorKind.AppLocked"/>). While the connection is down every call throws
/// <see cref="EngineException"/> of kind <see cref="EngineErrorKind.EngineUnavailable"/>.</para>
/// <para><b>Events.</b> Engine events, progress reports, activity batches and connection-state changes are
/// raised one at a time, in the order the engine sent them, on the client's event thread (a thread-pool
/// work item) - or posted in that order to <see cref="EngineClientOptions.EventContext"/> when one is given.
/// Responses are released in the same order, so that the events an operation caused have been raised when
/// its call returns. A handler must not block: a handler that waits synchronously for another call of this
/// client would wait for itself.</para>
/// <para><b>Connection loss.</b> When the connection drops without a shutdown of the engine, pending calls fail
/// with <see cref="EngineErrorKind.EngineUnavailable"/>, <see cref="IEngineLifetime.Status"/> becomes
/// <see cref="EngineStatus.Stopped"/>, and the client restores the connection after the pauses of
/// <see cref="EngineClientOptions.ReconnectDelays"/> - starting the engine again when its pipe is gone -
/// re-registers its interaction handler and activity subscriptions, and reports
/// <see cref="EngineConnectionStateChangedEventArgs.EngineRestarted"/> when it reached another engine instance.
/// After the last failed attempt it stays <see cref="EngineConnectionState.Unavailable"/> until
/// <see cref="ReconnectAsync"/>.</para>
/// <para><b>Secrets.</b> Secret values go to the engine in the requests of the methods marked
/// <see cref="IpcMethodTraits.CarriesSecrets"/> only, are never logged, and their frames are cleared after
/// they were written (<see cref="IpcSecretPolicy"/>).</para>
/// <para><b>Disposal.</b> Disposing only detaches this client; the engine and its drives keep running.</para>
/// </remarks>
public sealed partial class EngineClient : IDrivioEngine
{
    private static readonly Dictionary<string, Action<EngineClient, JsonElement>> EventTable = BuildEventTable();

    [ThreadStatic]
    private static EngineClient? onDispatchLoop;

    private readonly EngineClientOptions _options;
    private readonly ILogger _logger;
    private readonly string _pipeName;
    private readonly Channel<DispatchItem> _dispatch = Channel.CreateUnbounded<DispatchItem>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly Task _dispatchLoop;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _disposed = new();
    private readonly SemaphoreSlim _reconnectLock = new(1, 1);
    private readonly List<LocalActivitySubscription> _activitySubscriptions = [];
    private readonly ConcurrentDictionary<long, LocalActivitySubscription> _activityByWireId = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _activeInteractions = new();
    private readonly LifetimeService _lifetime;
    private readonly DriveService _drives;
    private readonly SettingsService _settings;
    private readonly LockService _lock;
    private readonly TransferService _transfer;
    private readonly ActivityService _activity;
    private readonly NotificationService _notifications;
    private readonly InteractionService _interactions;
    private readonly CacheService _cache;
    private readonly ItemService _items;
    private ClientChannel? _channel;
    private ClientChannel? _attaching;
    private EngineConnectionState _state = EngineConnectionState.Reconnecting;
    private EngineClientInfo _clientInfo;
    private IpcEventTopics _topics;
    private LocalHandlerRegistration? _handler;
    private bool _engineStopped;
    private int _disposeStarted;
    private volatile EngineInfo? _info;
    private volatile EngineStatus _status = EngineStatus.Stopped;
    private volatile AppSettings _currentSettings = AppSettings.Default;
    private volatile PresentationSettings _presentation = PresentationSettings.Default;
    private volatile AppLockStatus _lockStatus = AppLockStatus.Disabled;
    private volatile SaveStatus _saveStatus = SaveStatus.Idle;
    private long _driveSequence;

    private EngineClient(EngineClientOptions options)
    {
        _options = options;
        _logger = options.LoggerFactory.CreateLogger("Drivio.Ipc.Client");
        _pipeName = options.PipeName ?? (OperatingSystem.IsWindows() ? ControlPipeName.ForCurrentUser(options.Instance) : throw new ArgumentException("Specify a profile pipe on Unix."));
        // One identity per client object, kept across reconnects (EngineClientInfo.ClientInstanceId): a client
        // restored after a lost connection is the same client to the engine, not a second one.
        EngineClientInfo described = options.Client ?? DescribeThisProcess();
        _clientInfo = described with { ClientInstanceId = described.ClientInstanceId ?? Guid.NewGuid() };
        _topics = options.Topics & IpcEventTopics.All;
        _lifetime = new LifetimeService(this);
        _drives = new DriveService(this);
        _settings = new SettingsService(this);
        _lock = new LockService(this);
        _transfer = new TransferService(this);
        _activity = new ActivityService(this);
        _notifications = new NotificationService(this);
        _interactions = new InteractionService(this);
        _cache = new CacheService(this);
        _items = new ItemService(this);
        _dispatchLoop = Task.Run(DispatchLoopAsync);
    }

    /// <summary>
    /// Raised when the connection to the engine changes its state: lost, restored (possibly to another engine
    /// instance), given up, engine stopped. Raised in order with the engine events.
    /// </summary>
    public event EventHandler<EngineConnectionStateChangedEventArgs>? ConnectionStateChanged;

    /// <inheritdoc />
    public IEngineLifetime Lifetime => _lifetime;

    /// <inheritdoc />
    public IDriveManager Drives => _drives;

    /// <inheritdoc />
    public IEngineSettingsService Settings => _settings;

    /// <inheritdoc />
    public IAppLockService Lock => _lock;

    /// <inheritdoc />
    public IConfigTransferService Transfer => _transfer;

    /// <inheritdoc />
    public IActivityService Activity => _activity;

    /// <inheritdoc />
    public INotificationSource Notifications => _notifications;

    /// <inheritdoc />
    public IInteractionBroker Interactions => _interactions;

    /// <inheritdoc />
    public ICacheMaintenance Cache => _cache;

    /// <inheritdoc />
    public IDriveItemService Items => _items;

    /// <summary>The name of the control pipe the client uses, without <see cref="IpcProtocol.PipePathPrefix"/>.</summary>
    public string PipeName => _pipeName;

    /// <summary>Where the client stands with its engine.</summary>
    public EngineConnectionState ConnectionState
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    /// <summary>
    /// The <see cref="DriveChange.Sequence"/> of the latest drive change the client received, or the sequence
    /// of the latest drive list it read when that is larger. A drive event with a gap to it means missed changes.
    /// </summary>
    public long DriveSequence => Interlocked.Read(ref _driveSequence);

    /// <summary>The unsolicited event topics in force.</summary>
    public IpcEventTopics Topics
    {
        get
        {
            lock (_gate)
            {
                return _topics;
            }
        }
    }

    /// <summary>The names of the control-channel events the client handles; for the contract test.</summary>
    internal static IReadOnlyCollection<string> HandledEvents => EventTable.Keys;

    /// <summary>Connects to the engine and attaches.</summary>
    /// <param name="options">Pipe, client description, launcher and time limits; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the connection attempt.</param>
    /// <returns>The attached client. Dispose it to detach.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="EngineException">
    /// No engine could be reached or started (<see cref="EngineErrorKind.EngineUnavailable"/>), or the engine
    /// refused the hello (<see cref="EngineErrorKind.ProtocolVersionMismatch"/>, <see cref="EngineErrorKind.TooManyClients"/>).
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static async ValueTask<EngineClient> ConnectAsync(EngineClientOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        var client = new EngineClient(options);
        try
        {
            (ClientChannel channel, EngineHandshake handshake) = await client.OpenAttachedChannelAsync(launchHost: true, cancellationToken)
                .ConfigureAwait(false);
            await client.AdoptAsync(channel, handshake, cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Stops an engine of another protocol version so that one of this version can take its place: performs
    /// the hello, and when the engine refuses it for its version, sends the one request it still accepts - a
    /// shutdown with <see cref="ShutdownReason.Restart"/> - and returns its answer. Drives are unmounted by the
    /// engine itself; nothing is killed.
    /// </summary>
    /// <param name="options">How to reach the engine; must not be <see langword="null"/>. The host launcher is not used.</param>
    /// <param name="request">The shutdown request; its reason is set to <see cref="ShutdownReason.Restart"/>. <see langword="null"/> for the defaults.</param>
    /// <param name="cancellationToken">Cancels the attempt.</param>
    /// <returns>The shutdown's answer; <see langword="null"/> when no engine answered or the engine accepted the hello (it speaks this version and needs no replacement).</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    public static async ValueTask<ShutdownResult?> ShutdownEngineOfOtherVersionAsync(
        EngineClientOptions options, ShutdownRequest? request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        var client = new EngineClient(options with { HostLauncher = null, AutoReconnect = false });
        try
        {
            ClientChannel? channel = await ClientChannel.TryOpenAsync(
                client._pipeName, options.ConnectTimeout, options, client.Post, client._logger, cancellationToken).ConfigureAwait(false);
            if (channel is null)
            {
                return null;
            }

            client._attaching = channel;
            EngineHandshake handshake = await client.HelloAsync(channel, cancellationToken).ConfigureAwait(false);
            if (handshake.Accepted || handshake.Error?.Kind != EngineErrorKind.ProtocolVersionMismatch)
            {
                channel.Close("not replaced");
                return null;
            }

            ShutdownRequest restart = (request ?? new ShutdownRequest()) with { Reason = ShutdownReason.Restart };
            return await client.InvokeAsync(
                ControlMethods.Shutdown, new ShutdownEngineRequest(restart), cancellationToken, onChannel: channel).ConfigureAwait(false);
        }
        finally
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Tries once to restore the connection - starting the engine when its pipe is absent - after the client gave up or the engine stopped.</summary>
    /// <param name="cancellationToken">Cancels the attempt.</param>
    /// <returns>A task that completes when the client is attached again; at once when it is attached already.</returns>
    /// <exception cref="ObjectDisposedException">The client was disposed.</exception>
    /// <exception cref="EngineException">The engine could not be reached, or refused the hello.</exception>
    public async ValueTask ReconnectAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeStarted) != 0, this);
        await _reconnectLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (ConnectionState == EngineConnectionState.Connected)
            {
                return;
            }

            try
            {
                (ClientChannel channel, EngineHandshake handshake) = await OpenAttachedChannelAsync(launchHost: true, cancellationToken)
                    .ConfigureAwait(false);
                await AdoptAsync(channel, handshake, cancellationToken).ConfigureAwait(false);
            }
            catch (EngineException exception)
            {
                SetState(EngineConnectionState.Unavailable, engineRestarted: false, exception.Error);
                throw;
            }
        }
        finally
        {
            _reconnectLock.Release();
        }
    }

    /// <summary>Chooses the unsolicited events this client receives (<see cref="ControlMethods.SubscribeEvents"/>); kept across reconnects.</summary>
    /// <param name="topics">The topics wanted.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The topics now in force.</returns>
    /// <exception cref="EngineException">The engine cannot be reached.</exception>
    public async ValueTask<IpcEventTopics> SubscribeEventsAsync(IpcEventTopics topics, CancellationToken cancellationToken)
    {
        SubscribeEventsResponse response = await InvokeAsync(
            ControlMethods.SubscribeEvents, new SubscribeEventsRequest(topics & IpcEventTopics.All), cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            _topics = response.Topics;
        }

        return response.Topics;
    }

    /// <summary>Detaches from the engine: closes the connection, ends the event thread. The engine and its drives keep running.</summary>
    /// <returns>A task that completes when the client has let go of everything.</returns>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
        {
            return;
        }

        await _disposed.CancelAsync().ConfigureAwait(false);
        SetState(EngineConnectionState.Disposed, engineRestarted: false, error: null);
        ClientChannel? channel;
        lock (_gate)
        {
            channel = _channel ?? _attaching;
            _channel = null;
            _attaching = null;
        }

        foreach (CancellationTokenSource interaction in _activeInteractions.Values)
        {
            CancelQuietly(interaction);
        }

        if (channel is not null)
        {
            channel.FailPending(EngineError.Create(EngineErrorKind.EngineUnavailable, "The client was disposed."));
            await channel.DisposeAsync().ConfigureAwait(false);
        }

        _dispatch.Writer.TryComplete();
        if (!ReferenceEquals(onDispatchLoop, this))
        {
            try
            {
                await _dispatchLoop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // A handler blocks the event thread; it ends when the handler returns.
            }
        }
    }

    /// <summary>Sends a request on the current connection and waits for its typed response.</summary>
    internal async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
        IpcMethod<TRequest, TResponse> method,
        TRequest request,
        CancellationToken cancellationToken,
        Action<JsonElement>? progress = null,
        Action<IpcEnvelope>? onResponse = null,
        ClientChannel? onChannel = null,
        TimeSpan? timeout = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeStarted) != 0 && onChannel is null, this);
        ClientChannel channel = onChannel ?? CurrentChannel();
        JsonElement payload = IpcSerializer.ToPayload(IpcChannel.Control, request);
        PendingCall call = channel.Send(method, payload, progress, onResponse);
        IpcEnvelope response = await WaitAsync(call, timeout, cancellationToken).ConfigureAwait(false);
        return Unwrap<TResponse>(method, response, cancellationToken);
    }

    /// <summary>A progress sink for <see cref="InvokeAsync{TRequest, TResponse}"/> that reads the payload of a progress event and reports it.</summary>
    internal static Action<JsonElement>? ProgressOf<T>(IpcEvent<T> definition, IProgress<T>? progress)
    {
        if (progress is null)
        {
            return null;
        }

        return payload => progress.Report(IpcSerializer.FromPayload<T>(definition.Channel, payload));
    }

    /// <summary>Reads a payload of the control channel.</summary>
    internal static T Read<T>(JsonElement payload) => IpcSerializer.FromPayload<T>(IpcChannel.Control, payload);

    /// <summary>Raises an engine event: inline on the event thread, or posted to the event context.</summary>
    internal void Raise(string name, Action raise)
    {
        if (_options.EventContext is { } context)
        {
            context.Post(
                _ =>
                {
                    try
                    {
                        raise();
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        ClientLog.HandlerFailed(_logger, name, exception);
                    }
                },
                null);
            return;
        }

        try
        {
            raise();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ClientLog.HandlerFailed(_logger, name, exception);
        }
    }

    private static void CancelQuietly(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Finished meanwhile.
        }
    }

    private static EngineClientInfo DescribeThisProcess()
    {
        using var process = Process.GetCurrentProcess();
        return new EngineClientInfo
        {
            Kind = EngineClientKind.Application,
            ProductVersion = typeof(EngineClient).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? typeof(EngineClient).Assembly.GetName().Version?.ToString() ?? "0.0.0",
            ProtocolVersion = IpcProtocol.Version,
            ProcessId = process.Id,
            SessionId = OperatingSystem.IsWindows() ? process.SessionId : 0,
            Name = process.ProcessName,
            DisplayLanguage = CultureInfo.CurrentUICulture.Name,
        };
    }

    private static Exception ToException(IpcError error, CancellationToken cancellationToken) => error.Code switch
    {
        IpcErrorCode.Cancelled => new OperationCanceledException(error.Message, cancellationToken),
        IpcErrorCode.InvalidPayload => new ArgumentException(error.Message),
        _ => new EngineException(error.ToEngineError()),
    };

    private static TResponse Unwrap<TResponse>(IpcMethod method, IpcEnvelope response, CancellationToken cancellationToken)
    {
        if (response.Error is { } error)
        {
            throw ToException(error, cancellationToken);
        }

        if (response.Payload is not { } payload)
        {
            throw new EngineException(EngineError.Create(EngineErrorKind.Internal, "The engine answered " + method.Name + " without a payload."));
        }

        try
        {
            return Read<TResponse>(payload);
        }
        catch (JsonException exception)
        {
            throw new EngineException(
                EngineError.Create(EngineErrorKind.Internal, "The engine's answer to " + method.Name + " could not be read."), exception);
        }
    }

    private static Dictionary<string, Action<EngineClient, JsonElement>> BuildEventTable() => new(StringComparer.Ordinal)
    {
        [ControlEvents.EngineStatusChanged.Name] = static (c, p) => c.OnEngineStatus(Read<EngineStatus>(p)),
        [ControlEvents.DriveChanged.Name] = static (c, p) => c.OnDriveChanged(Read<DriveChange>(p)),
        [ControlEvents.SettingsChanged.Name] = static (c, p) => c.OnSettingsChanged(Read<SettingsChanged>(p)),
        [ControlEvents.PresentationChanged.Name] = static (c, p) => c.OnPresentationChanged(Read<PresentationSettings>(p)),
        [ControlEvents.LockChanged.Name] = static (c, p) => c.OnLockChanged(Read<LockChanged>(p)),
        [ControlEvents.ActivityBatch.Name] = static (c, p) => c.OnActivityBatch(Read<ActivityBatch>(p)),
        [ControlEvents.SaveStatusChanged.Name] = static (c, p) => c.OnSaveStatus(Read<SaveStatus>(p)),
        [ControlEvents.NoticeRaised.Name] = static (c, p) => c.OnNotice(Read<EngineNotice>(p)),
        [ControlEvents.InteractionRequested.Name] = static (c, p) => c.OnInteractionRequested(Read<InteractionRequest>(p)),
        [ControlEvents.InteractionChanged.Name] = static (c, p) => c.OnInteractionChanged(Read<InteractionStatus>(p)),
    };

    private ClientChannel CurrentChannel()
    {
        lock (_gate)
        {
            if (_channel is { IsOpen: true } channel)
            {
                return channel;
            }

            string message = _state switch
            {
                EngineConnectionState.Reconnecting => "The connection to the engine is being restored.",
                EngineConnectionState.EngineStopped => "The engine was shut down.",
                EngineConnectionState.Disposed => "The client was disposed.",
                _ => "The engine cannot be reached.",
            };
            throw new EngineException(EngineError.Create(EngineErrorKind.EngineUnavailable, message));
        }
    }

    private async ValueTask<IpcEnvelope> WaitAsync(PendingCall call, TimeSpan? timeoutOverride, CancellationToken cancellationToken)
    {
        TimeSpan timeout = call.Method.IsLongRunning
            ? Timeout.InfiniteTimeSpan
            : timeoutOverride ?? call.Method.Timeout ?? _options.DefaultRequestTimeout;
        try
        {
            return await call.Completion.Task.WaitAsync(timeout, _options.TimeProvider, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && !call.Completion.Task.IsCompleted)
        {
            call.Channel.SendCancel(call.Id);
            try
            {
                return await call.Completion.Task.WaitAsync(_options.CancelGracePeriod, _options.TimeProvider).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                call.Channel.Forget(call);
                throw new OperationCanceledException("The request was cancelled.", cancellationToken);
            }
        }
        catch (TimeoutException)
        {
            call.Channel.SendCancel(call.Id);
            call.Channel.Forget(call);
            ClientLog.RequestTimedOut(_logger, call.Method.Name, timeout.TotalSeconds);
            throw new EngineException(EngineError.Create(
                EngineErrorKind.EngineUnavailable,
                string.Create(CultureInfo.InvariantCulture, $"The engine did not answer {call.Method.Name} within {timeout.TotalSeconds:0.#} s.")));
        }
    }

    private void Post(DispatchItem item)
    {
        if (!_dispatch.Writer.TryWrite(item))
        {
            // The client is disposed; settle what still waits so that nobody hangs.
            switch (item)
            {
                case ResponseItem response:
                    response.Call.Completion.TrySetResult(response.Envelope);
                    break;
                case ChannelLostItem lost:
                    lost.Channel.FailPending(EngineError.Create(EngineErrorKind.EngineUnavailable, "The client was disposed."));
                    break;
            }
        }
    }

    private async Task DispatchLoopAsync()
    {
        await foreach (DispatchItem item in _dispatch.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            onDispatchLoop = this;
            try
            {
                Dispatch(item);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ClientLog.HandlerFailed(_logger, item.GetType().Name, exception);
            }
            finally
            {
                onDispatchLoop = null;
            }
        }
    }

    private void Dispatch(DispatchItem item)
    {
        switch (item)
        {
            case ResponseItem response:
                try
                {
                    response.Call.OnResponse?.Invoke(response.Envelope);
                }
                finally
                {
                    response.Call.Completion.TrySetResult(response.Envelope);
                }

                break;

            case ProgressItem progress:
                try
                {
                    progress.Call.Progress?.Invoke(progress.Payload);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    ClientLog.HandlerFailed(_logger, progress.Call.Method.Name + " progress", exception);
                }

                break;

            case EventItem received:
                bool current;
                lock (_gate)
                {
                    current = ReferenceEquals(received.Channel, _channel) || ReferenceEquals(received.Channel, _attaching);
                }

                if (current && received.Envelope.Method is { } name && EventTable.TryGetValue(name, out Action<EngineClient, JsonElement>? handle))
                {
                    try
                    {
                        handle(this, received.Envelope.Payload!.Value);
                    }
                    catch (JsonException exception)
                    {
                        ClientLog.EventUnreadable(_logger, name, exception);
                    }
                }

                break;

            case ChannelLostItem lost:
                OnChannelLost(lost);
                break;

            case ActionItem action:
                action.Action();
                break;
        }
    }

    private async ValueTask<(ClientChannel Channel, EngineHandshake Handshake)> OpenAttachedChannelAsync(bool launchHost, CancellationToken cancellationToken)
    {
        bool mayLaunch = launchHost && _options.HostLauncher is not null;
        TimeSpan first = mayLaunch ? Min(_options.AbsentPipeGrace, _options.ConnectTimeout) : _options.ConnectTimeout;
        ClientChannel? channel = await ClientChannel.TryOpenAsync(_pipeName, first, _options, Post, _logger, cancellationToken).ConfigureAwait(false);
        if (channel is null && mayLaunch)
        {
            ClientLog.StartingHost(_logger);
            try
            {
                await _options.HostLauncher!.LaunchAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException exception)
            {
                throw new EngineException(EngineError.Create(EngineErrorKind.EngineUnavailable, "The engine could not be started."), exception);
            }

            channel = await ClientChannel.TryOpenAsync(_pipeName, _options.HostStartTimeout, _options, Post, _logger, cancellationToken)
                .ConfigureAwait(false);
        }

        if (channel is null)
        {
            throw new EngineException(EngineError.Create(EngineErrorKind.EngineUnavailable, "No engine accepts connections on its control pipe."));
        }

        lock (_gate)
        {
            _attaching = channel;
        }

        try
        {
            EngineHandshake handshake = await HelloAsync(channel, cancellationToken).ConfigureAwait(false);
            if (!handshake.Accepted)
            {
                ClientLog.HelloRefused(_logger, handshake.Error!.Kind.ToString());
                throw new EngineException(handshake.Error);
            }

            return (channel, handshake);
        }
        catch
        {
            lock (_gate)
            {
                if (ReferenceEquals(_attaching, channel))
                {
                    _attaching = null;
                }
            }

            await channel.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private ValueTask<EngineHandshake> HelloAsync(ClientChannel channel, CancellationToken cancellationToken)
    {
        EngineClientInfo client;
        lock (_gate)
        {
            client = _clientInfo with { ProtocolVersion = _options.ProtocolVersion };
        }

        return InvokeAsync(
            ControlMethods.Hello,
            new HelloRequest(IpcProtocol.ControlProtocol, _options.ProtocolVersion, client),
            cancellationToken,
            onChannel: channel,
            timeout: _options.HandshakeTimeout);
    }

    private async ValueTask AdoptAsync(ClientChannel channel, EngineHandshake handshake, CancellationToken cancellationToken)
    {
        bool restarted;
        IpcEventTopics topics;
        LocalHandlerRegistration? handler;
        LocalActivitySubscription[] subscriptions;
        lock (_gate)
        {
            restarted = _info is { } previous && previous.InstanceId != handshake.Engine.InstanceId;
            _channel = channel;
            _attaching = null;
            _engineStopped = false;
            _info = handshake.Engine;
            if (handshake.Status is { } status)
            {
                _status = status;
            }

            topics = _topics;
            handler = _handler;
            subscriptions = _activitySubscriptions.ToArray();
        }

        ClientLog.Attached(_logger, handshake.Engine.InstanceId, handshake.Engine.ProductVersion, handshake.Engine.ProtocolVersion);

        if (topics != IpcEventTopics.All)
        {
            await RestoreAsync("event topics", () => SubscribeEventsAsync(topics, cancellationToken).AsTask()).ConfigureAwait(false);
        }

        if (handler is not null)
        {
            await RestoreAsync("the interaction handler", () => handler.RegisterOnAsync(channel, cancellationToken).AsTask()).ConfigureAwait(false);
        }

        foreach (LocalActivitySubscription subscription in subscriptions)
        {
            await RestoreAsync("an activity subscription", () => subscription.SubscribeOnAsync(channel, cancellationToken).AsTask()).ConfigureAwait(false);
        }

        await PrefetchAsync(channel, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        SetState(EngineConnectionState.Connected, restarted, error: null, attached: channel);
        EngineStatus attachedStatus = _status;
        Post(new ActionItem(() => _lifetime.RaiseStatusChanged(attachedStatus)));
    }

    private async Task RestoreAsync(string what, Func<Task> restore)
    {
        try
        {
            await restore().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is EngineException or ArgumentException or OperationCanceledException)
        {
            ClientLog.RestoreFailed(_logger, what, exception);
        }
    }

    private async Task PrefetchAsync(ClientChannel channel, CancellationToken cancellationToken)
    {
        await PrefetchOneAsync("the presentation", () => InvokeAsync(
            ControlMethods.GetPresentation, EmptyRequest.Instance, cancellationToken,
            onResponse: OnResponse<PresentationSettings>(value => _presentation = value), onChannel: channel).AsTask()).ConfigureAwait(false);
        await PrefetchOneAsync("the lock status", () => InvokeAsync(
            ControlMethods.GetLockStatus, EmptyRequest.Instance, cancellationToken,
            onResponse: OnResponse<AppLockStatus>(value => _lockStatus = value), onChannel: channel).AsTask()).ConfigureAwait(false);
        await PrefetchOneAsync("the saving state", () => InvokeAsync(
            ControlMethods.GetSaveStatus, EmptyRequest.Instance, cancellationToken,
            onResponse: OnResponse<SaveStatus>(value => _saveStatus = value), onChannel: channel).AsTask()).ConfigureAwait(false);
        await PrefetchOneAsync("the settings", () => InvokeAsync(
            ControlMethods.GetSettings, EmptyRequest.Instance, cancellationToken,
            onResponse: OnResponse<AppSettings>(value => _currentSettings = value), onChannel: channel).AsTask()).ConfigureAwait(false);
    }

    private async Task PrefetchOneAsync(string what, Func<Task> read)
    {
        try
        {
            await read().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is EngineException or ArgumentException)
        {
            ClientLog.PrefetchFailed(_logger, what, exception);
        }
    }

    /// <summary>A response callback that reads a successful payload and hands it to <paramref name="apply"/> on the event thread.</summary>
    private static Action<IpcEnvelope> OnResponse<T>(Action<T> apply) => envelope =>
    {
        if (envelope.Error is null && envelope.Payload is { } payload)
        {
            apply(Read<T>(payload));
        }
    };

    private void SetState(EngineConnectionState state, bool engineRestarted, EngineError? error, ClientChannel? attached = null)
    {
        EngineConnectionState previous;
        lock (_gate)
        {
            // Optional prefetch failures are ignored, but the channel itself may have gone away during
            // prefetch. Never overwrite the loss notification with a stale Connected transition.
            if (attached is not null && (!ReferenceEquals(_channel, attached) || !attached.IsOpen))
                throw new EngineException(EngineError.Create(EngineErrorKind.EngineUnavailable, "The engine disconnected during startup."));
            previous = _state;
            if (previous == EngineConnectionState.Disposed || (previous == state && !engineRestarted))
            {
                return;
            }

            _state = state;
        }

        var args = new EngineConnectionStateChangedEventArgs(previous, state, engineRestarted, error);
        Post(new ActionItem(() => Raise(nameof(ConnectionStateChanged), () => ConnectionStateChanged?.Invoke(this, args))));
    }

    private void OnChannelLost(ChannelLostItem lost)
    {
        lost.Channel.FailPending(EngineError.Create(EngineErrorKind.EngineUnavailable, "The connection to the engine was lost (" + lost.Reason + ")."));
        _ = DisposeChannelAsync(lost.Channel);

        bool wasCurrent;
        bool engineStopped;
        lock (_gate)
        {
            wasCurrent = ReferenceEquals(_channel, lost.Channel);
            if (!wasCurrent)
            {
                return;
            }

            _channel = null;
            engineStopped = _engineStopped || lost.Closing?.Reason == ChannelCloseReason.EngineShuttingDown;
        }

        foreach (CancellationTokenSource interaction in _activeInteractions.Values)
        {
            CancelQuietly(interaction);
        }

        _activityByWireId.Clear();
        _status = EngineStatus.Stopped;

        // The connection state is set first, so that a handler of the status change already sees it.
        EngineError error = EngineError.Create(EngineErrorKind.EngineUnavailable, "The connection to the engine was lost (" + lost.Reason + ").");
        bool reconnect = false;
        if (Volatile.Read(ref _disposeStarted) == 0)
        {
            if (engineStopped)
            {
                SetState(EngineConnectionState.EngineStopped, engineRestarted: false, error: null);
            }
            else if (!_options.AutoReconnect || _options.ReconnectDelays.Count == 0)
            {
                SetState(EngineConnectionState.Unavailable, engineRestarted: false, error);
            }
            else
            {
                SetState(EngineConnectionState.Reconnecting, engineRestarted: false, error);
                reconnect = true;
            }
        }

        _lifetime.RaiseStatusChanged(EngineStatus.Stopped);
        if (reconnect)
        {
            bool mayLaunch = lost.Closing?.Reason is not (ChannelCloseReason.ClientTooSlow or ChannelCloseReason.ProtocolViolation);
            _ = Task.Run(() => ReconnectLoopAsync(mayLaunch));
        }
    }

    private async Task DisposeChannelAsync(ClientChannel channel)
    {
        try
        {
            await channel.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            ClientLog.RestoreFailed(_logger, "closing the old connection", exception);
        }
    }

    private async Task ReconnectLoopAsync(bool mayLaunch)
    {
        CancellationToken token = _disposed.Token;
        EngineError? last = null;
        IReadOnlyList<TimeSpan> delays = _options.ReconnectDelays;
        try
        {
            await _reconnectLock.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            for (int attempt = 0; attempt < delays.Count; attempt++)
            {
                await Task.Delay(delays[attempt], _options.TimeProvider, token).ConfigureAwait(false);
                if (ConnectionState != EngineConnectionState.Reconnecting)
                {
                    return;
                }

                ClientLog.Reconnecting(_logger, attempt + 1, delays.Count);
                try
                {
                    (ClientChannel channel, EngineHandshake handshake) = await OpenAttachedChannelAsync(mayLaunch, token).ConfigureAwait(false);
                    await AdoptAsync(channel, handshake, token).ConfigureAwait(false);
                    return;
                }
                catch (EngineException exception)
                {
                    last = exception.Error;
                    if (exception.Kind is EngineErrorKind.ProtocolVersionMismatch)
                    {
                        break;
                    }
                }
                catch (IOException exception)
                {
                    last = EngineError.Create(EngineErrorKind.EngineUnavailable, exception.Message);
                }
            }

            ClientLog.ReconnectFailed(_logger);
            SetState(EngineConnectionState.Unavailable, engineRestarted: false,
                last ?? EngineError.Create(EngineErrorKind.EngineUnavailable, "The engine cannot be reached."));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Disposed.
        }
        finally
        {
            _reconnectLock.Release();
        }
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
