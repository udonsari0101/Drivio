using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Capabilities;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Settings;
using Drivio.Engine.Settings;
using Drivio.Ipc;
using Drivio.Ipc.Messages;

namespace Drivio.Engine.ServiceBridge;

/// <summary>How a per-user engine reaches the machine-wide service.</summary>
public sealed record ServiceBridgeOptions
{
    /// <summary>The service pipe. Default <see cref="IpcProtocol.GetServicePipeName"/>; tests pass their own.</summary>
    public string PipeName { get; init; } = IpcProtocol.GetServicePipeName();

    /// <summary>
    /// The security identifiers one of which must own the service pipe. Default: Local System and the
    /// administrators group (<see cref="ServicePipeConnector.DefaultTrustedOwners"/>). A pipe owned by anybody
    /// else is not the service and never receives a request.
    /// </summary>
    public IReadOnlyList<SecurityIdentifier> TrustedServerOwners { get; init; } = ServicePipeConnector.DefaultTrustedOwners();

    /// <summary>How long a busy service pipe may keep a connect waiting. Default 2 seconds.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How long the handshake may take. Default <see cref="IpcProtocol.HandshakeTimeout"/>.</summary>
    public TimeSpan HandshakeTimeout { get; init; } = IpcProtocol.HandshakeTimeout;

    /// <summary>The time limit of requests whose method has none of its own. Default <see cref="IpcProtocol.DefaultRequestTimeout"/>.</summary>
    public TimeSpan RequestTimeout { get; init; } = IpcProtocol.DefaultRequestTimeout;

    /// <summary>How often the bridge looks for the service while none answers. Default 30 seconds.</summary>
    public TimeSpan ProbeInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How often an idle connection asks for the service's status, so that a vanished service is noticed. Default <see cref="IpcProtocol.PingInterval"/>.</summary>
    public TimeSpan KeepAliveInterval { get; init; } = IpcProtocol.PingInterval;

    /// <summary>The instance id of the calling engine, stated in the hello.</summary>
    public Guid EngineInstanceId { get; init; } = Guid.NewGuid();

    /// <summary>The clock.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}

/// <summary>Data of <see cref="MachineServiceBridge.AvailabilityChanged"/>.</summary>
/// <param name="Available">True when a service now answers and serves this user.</param>
/// <param name="Status">The service's status when available; otherwise <see langword="null"/>.</param>
/// <param name="Reason">Why the service is not available, for the log; <see langword="null"/> when it is.</param>
public sealed record ServiceAvailability(bool Available, ServiceStatus? Status, string? Reason);

/// <summary>An event of a forwarded control method (activity batch, saving state, item progress) as the service sent it.</summary>
/// <param name="Name">The event's name on the control channel.</param>
/// <param name="Payload">Its payload.</param>
public sealed record ForwardedServiceEvent(string Name, JsonElement Payload);

/// <summary>
/// The per-user engine's side of the machine-wide service: finds out whether the service is there, states
/// that honestly in the machine facts, forwards the operations of public drives and their secrets to it,
/// asks it for drive letters in the linked logon session of private drives, and passes its events and its
/// interaction requests back to the engine.
/// </summary>
/// <remarks>
/// <para><b>Presence.</b> <see cref="StartAsync"/> looks for the service once and then keeps looking every
/// <see cref="ServiceBridgeOptions.ProbeInterval"/> while none answers; a connection that ends (the service
/// stopped or restarted) is noticed at once and the bridge looks again. Every change is announced by
/// <see cref="AvailabilityChanged"/>. While no service answers, operations of public drives fail with
/// <see cref="ServiceRouting.ServiceUnavailable"/>.</para>
/// <para><b>Identity.</b> The service takes the caller's Windows user and session from the connection; the
/// bridge never states them. A pipe that is not owned by the operating system or the administrators is
/// refused before anything is sent (<see cref="ServiceBridgeOptions.TrustedServerOwners"/>).</para>
/// <para><b>Secrets.</b> Drive and application secrets travel to the service only, in the requests of the
/// methods that carry secrets; nothing the service sends contains one.</para>
/// <para><b>Threading.</b> Thread-safe. Events are raised on the bridge's event loop, one at a time, in the
/// order the service sent them; handlers must not block.</para>
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed class MachineServiceBridge : IAsyncDisposable
{
    private readonly ServiceBridgeOptions _options;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _gate = new();
    private ServiceChannelClient? _client;
    private ServiceHandshake? _handshake;
    private ServiceStatus? _status;
    private IInteractionHandler? _interactionHandler;
    private Task _probeLoop = Task.CompletedTask;
    private int _disposed;

    /// <summary>Creates the bridge; nothing is contacted until <see cref="StartAsync"/> or <see cref="ProbeAsync"/>.</summary>
    /// <param name="options">The options; <see langword="null"/> for the defaults.</param>
    /// <param name="loggerFactory">The logger factory; must not be <see langword="null"/>.</param>
    public MachineServiceBridge(ServiceBridgeOptions? options, ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
        _options = options ?? new ServiceBridgeOptions();
        _time = _options.TimeProvider ?? TimeProvider.System;
        _logger = loggerFactory.CreateLogger<MachineServiceBridge>();
    }

    /// <summary>Raised when the service appears, disappears, or refuses this user.</summary>
    public event EventHandler<ServiceAvailability>? AvailabilityChanged;

    /// <summary>Raised when the service's status changed (<see cref="ServiceEvents.StatusChanged"/>).</summary>
    public event EventHandler<ServiceStatus>? StatusChanged;

    /// <summary>Raised for every change of a drive of the service's list that concerns this user (<see cref="ServiceEvents.DriveChanged"/>).</summary>
    public event EventHandler<DriveChange>? DriveChanged;

    /// <summary>Raised for a notice about a hosted drive (<see cref="ServiceEvents.NoticeRaised"/>); the engine merges it into its own notices.</summary>
    public event EventHandler<EngineNotice>? NoticeRaised;

    /// <summary>Raised when the state of an interaction of a hosted drive changed (<see cref="ServiceEvents.InteractionChanged"/>).</summary>
    public event EventHandler<InteractionStatus>? InteractionChanged;

    /// <summary>Raised for the events of forwarded control methods (activity batches, saving state).</summary>
    public event EventHandler<ForwardedServiceEvent>? ForwardedEventReceived;

    /// <summary>The source of accepted service events; exposed internally for channel-level tests.</summary>
    internal ServiceChannelClient? CurrentEventSource
    {
        get
        {
            lock (_gate)
                return _client;
        }
    }

    /// <summary>True while a service answers and serves this user.</summary>
    public bool IsAvailable
    {
        get
        {
            lock (_gate)
            {
                return _client is { IsOpen: true } && _handshake is { Accepted: true }
                    && _status is not { State: EngineReadyState.ShuttingDown or EngineReadyState.Stopped };
            }
        }
    }

    /// <summary>The service's last known status; <see langword="null"/> while none answers.</summary>
    public ServiceStatus? Status
    {
        get
        {
            lock (_gate)
            {
                return _client is { IsOpen: true } ? _status : null;
            }
        }
    }

    internal TimeSpan RequestTimeout => _options.RequestTimeout;

    /// <summary>The answer to the last handshake; <see langword="null"/> before the first one.</summary>
    public ServiceHandshake? Handshake
    {
        get
        {
            lock (_gate)
            {
                return _handshake;
            }
        }
    }

    /// <summary>Looks for the service now and starts looking for it in the background whenever none answers.</summary>
    /// <param name="cancellationToken">Cancels the first look.</param>
    /// <returns>True when a service answered.</returns>
    public async ValueTask<bool> StartAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        bool available = await ProbeAsync(cancellationToken).ConfigureAwait(false);
        _probeLoop = Task.Run(() => ProbeLoopAsync(_lifetime.Token));
        return available;
    }

    /// <summary>Connects to the service unless a connection exists.</summary>
    /// <param name="cancellationToken">Cancels the attempt.</param>
    /// <returns>True when a service answers and serves this user.</returns>
    public async ValueTask<bool> ProbeAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (IsAvailable)
        {
            return true;
        }

        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsAvailable)
            {
                return true;
            }

            return await ConnectAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _connectGate.Release();
        }
    }

    /// <summary>States the service's presence in the engine's machine facts (see <see cref="ServiceRouting.Apply"/>).</summary>
    /// <param name="facts">The engine's own facts; must not be <see langword="null"/>.</param>
    /// <returns>The facts to publish.</returns>
    public MachineFacts ApplyTo(MachineFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        bool available = IsAvailable;
        return ServiceRouting.Apply(facts, available, available ? Status?.Capabilities : null);
    }

    /// <summary>
    /// Lets a handler carry out the interactions the service raises for this user's hosted drives (sign-in
    /// browser, prompts, host keys, certificates); its answers go back to the service. Without a handler
    /// every such interaction is answered "unavailable" and the drive waits for a sign-in.
    /// </summary>
    /// <param name="handler">The handler; <see langword="null"/> to stop handling.</param>
    public void SetInteractionHandler(IInteractionHandler? handler) => Volatile.Write(ref _interactionHandler, handler);

    /// <summary>Hands this user's application settings and application secrets to the service, for the drives this user owns there.</summary>
    /// <param name="settings">The settings document; must not be <see langword="null"/>.</param>
    /// <param name="applicationSecrets">The application secrets those settings refer to; <see langword="null"/> leaves the service's copies.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The service's answer; a failure when no service answers.</returns>
    public async ValueTask<EngineResult> PutSettingsAsync(AppSettings settings, DriveSecrets? applicationSecrets, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (await TryGetClientAsync(cancellationToken).ConfigureAwait(false) is not { } client)
        {
            return EngineResult.Failure(ServiceRouting.ServiceUnavailable(Guid.Empty) with { DriveId = null });
        }

        try
        {
            return await CallAsync(client, ServiceMethods.PutSettings, new ServiceSettingsRequest(settings, applicationSecrets), cancellationToken).ConfigureAwait(false);
        }
        catch (EngineException exception)
        {
            return EngineResult.Failure(exception.Error);
        }
    }

    /// <summary>Reads the service's drive list.</summary>
    /// <param name="ownOnly">Only the drives this user registered.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The drives; empty when no service answers.</returns>
    /// <exception cref="EngineException">The connection was lost during the call or the service refused it.</exception>
    public async ValueTask<IReadOnlyList<ServiceDrive>> GetDrivesAsync(bool ownOnly, CancellationToken cancellationToken)
    {
        if (await TryGetClientAsync(cancellationToken).ConfigureAwait(false) is not { } client)
        {
            return [];
        }

        ServiceDrivesResponse response = await CallAsync(client, ServiceMethods.GetDrives, new ServiceDrivesRequest(ownOnly), cancellationToken).ConfigureAwait(false);
        return response.Drives;
    }

    /// <summary>Registers a public drive with the service, or replaces its registration, with its secrets.</summary>
    /// <param name="definition">The drive; its scope must be public.</param>
    /// <param name="secrets">The drive's secrets by the rules of <see cref="DriveSecrets"/>; <see langword="null"/> for none.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The service's answer.</returns>
    public ValueTask<DriveOperationResult> PutDriveAsync(DriveDefinition definition, DriveSecrets? secrets, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return DriveCallAsync(definition.Id, ServiceMethods.PutDrive, new PutServiceDriveRequest(definition, secrets), cancellationToken);
    }

    /// <summary>Removes a drive from the service's list, with its secrets and cache.</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="discardPendingUploads">Remove it even when changes were never uploaded.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The service's answer.</returns>
    public ValueTask<DriveOperationResult> RemoveDriveAsync(Guid driveId, bool discardPendingUploads, CancellationToken cancellationToken) =>
        DriveCallAsync(driveId, ServiceMethods.RemoveDrive, new ServiceDriveRequest(driveId, discardPendingUploads), cancellationToken);

    /// <summary>Asks the service to connect a drive of its list on behalf of this user's session.</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="options">How; <see langword="null"/> for the defaults. Session secrets travel with it.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The service's answer.</returns>
    public ValueTask<DriveOperationResult> ConnectAsync(Guid driveId, DriveConnectOptions? options, CancellationToken cancellationToken) =>
        DriveCallAsync(driveId, ServiceMethods.ConnectDrive, new ServiceConnectRequest(driveId, options), cancellationToken);

    /// <summary>Asks the service to disconnect a drive of its list.</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="options">How; <see langword="null"/> for the defaults.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The service's answer.</returns>
    public ValueTask<DriveOperationResult> DisconnectAsync(Guid driveId, DriveDisconnectOptions? options, CancellationToken cancellationToken) =>
        DriveCallAsync(driveId, ServiceMethods.DisconnectDrive, new ServiceDisconnectRequest(driveId, options), cancellationToken);

    /// <summary>Asks the service which programs have files open on drives of its list.</summary>
    /// <param name="driveIds">The drives; <see langword="null"/> for every drive this user may manage.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The answer; an empty answer when no service answers.</returns>
    /// <exception cref="EngineException">The connection was lost during the call or the service refused it.</exception>
    public async ValueTask<DisconnectCheck> CanDisconnectAsync(IReadOnlyList<Guid>? driveIds, CancellationToken cancellationToken)
    {
        if (await TryGetClientAsync(cancellationToken).ConfigureAwait(false) is not { } client)
        {
            return new DisconnectCheck();
        }

        return await CallAsync(client, ServiceMethods.CanDisconnect, new CanDisconnectRequest(driveIds), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Cancels what is running on a drive of the service's list.</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The service's answer.</returns>
    public async ValueTask<EngineResult> CancelAsync(Guid driveId, CancellationToken cancellationToken)
    {
        if (await TryGetClientAsync(cancellationToken).ConfigureAwait(false) is not { } client)
        {
            return EngineResult.Failure(ServiceRouting.ServiceUnavailable(driveId));
        }

        try
        {
            return await CallAsync(client, ServiceMethods.CancelDrive, new DriveRequest(driveId), cancellationToken).ConfigureAwait(false);
        }
        catch (EngineException exception)
        {
            return EngineResult.Failure(exception.Error);
        }
    }

    /// <summary>
    /// Asks the service to define the letter of a private drive, mounted by this engine, in the logon sessions
    /// this engine cannot reach (the linked, elevated or standard, logon session of the same user).
    /// </summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="letter">The letter.</param>
    /// <param name="devicePath">The device the letter leads to, as the mounter reported it.</param>
    /// <param name="options">Which sessions; <see langword="null"/> for the defaults.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The service's answer; a failure with <see cref="MountErrorKind.NotSupported"/> when no service answers.</returns>
    public async ValueTask<SessionMapResult> MapSessionAsync(
        Guid driveId, char letter, string devicePath, SessionMappingOptions? options, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(devicePath);
        if (await TryGetClientAsync(cancellationToken).ConfigureAwait(false) is not { } client)
        {
            return new SessionMapResult { Error = ServiceRouting.ServiceUnavailable(driveId).Mount };
        }

        var request = new SessionMapRequest
        {
            DriveId = driveId,
            Letter = char.ToUpperInvariant(letter),
            DevicePath = devicePath,
            Options = options ?? new SessionMappingOptions(),
        };
        try
        {
            return await CallAsync(client, ServiceMethods.MapSession, request, cancellationToken).ConfigureAwait(false);
        }
        catch (EngineException exception)
        {
            return new SessionMapResult { Error = new MountError { Kind = MountErrorKind.SessionMappingFailed, Message = exception.Error.Message } };
        }
    }

    /// <summary>Asks the service to remove the definitions <see cref="MapSessionAsync"/> made.</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="letter">The letter.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The service's answer; an empty answer when no service answers (it removes the definitions itself when the connection ends).</returns>
    public async ValueTask<SessionMapResult> UnmapSessionAsync(Guid driveId, char letter, CancellationToken cancellationToken)
    {
        if (await TryGetClientAsync(cancellationToken).ConfigureAwait(false) is not { } client)
        {
            return new SessionMapResult();
        }

        try
        {
            return await CallAsync(client, ServiceMethods.UnmapSession, new SessionUnmapRequest(driveId, char.ToUpperInvariant(letter)), cancellationToken).ConfigureAwait(false);
        }
        catch (EngineException exception)
        {
            return new SessionMapResult { Error = new MountError { Kind = MountErrorKind.SessionMappingFailed, Message = exception.Error.Message } };
        }
    }

    /// <summary>Asks the service to share a connected public local-disk drive on the local network.</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="options">The share's name, remark and connection limit.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The service's answer.</returns>
    public async ValueTask<LanShareResult> CreateLanShareAsync(Guid driveId, LanShareOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (await TryGetClientAsync(cancellationToken).ConfigureAwait(false) is not { } client)
        {
            return new LanShareResult(ServiceRouting.ServiceUnavailable(driveId).Mount);
        }

        try
        {
            return await CallAsync(client, ServiceMethods.CreateLanShare, new LanShareRequest(driveId, options), cancellationToken).ConfigureAwait(false);
        }
        catch (EngineException exception)
        {
            return new LanShareResult(new MountError { Kind = MountErrorKind.LanShareFailed, Message = exception.Error.Message });
        }
    }

    /// <summary>Asks the service to remove the network share of a drive.</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The service's answer.</returns>
    public async ValueTask<LanShareResult> RemoveLanShareAsync(Guid driveId, CancellationToken cancellationToken)
    {
        if (await TryGetClientAsync(cancellationToken).ConfigureAwait(false) is not { } client)
        {
            return new LanShareResult(ServiceRouting.ServiceUnavailable(driveId).Mount);
        }

        try
        {
            return await CallAsync(client, ServiceMethods.RemoveLanShare, new ServiceDriveRequest(driveId), cancellationToken).ConfigureAwait(false);
        }
        catch (EngineException exception)
        {
            return new LanShareResult(new MountError { Kind = MountErrorKind.LanShareFailed, Message = exception.Error.Message });
        }
    }

    /// <summary>
    /// Passes a control-channel request about a hosted drive straight to the service (one of
    /// <see cref="ServiceMethods.Forwarded"/>).
    /// </summary>
    /// <typeparam name="TRequest">The method's request type.</typeparam>
    /// <typeparam name="TResponse">The method's response type.</typeparam>
    /// <param name="method">The control method; must be one of <see cref="ServiceMethods.Forwarded"/>.</param>
    /// <param name="request">The request.</param>
    /// <param name="progress">Receives the method's progress payloads; may be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The service's answer.</returns>
    /// <exception cref="ArgumentException">The method is not forwarded by the service.</exception>
    /// <exception cref="EngineException">No service answers (<see cref="EngineErrorKind.EngineUnavailable"/>) or it refused the request.</exception>
    public async ValueTask<TResponse> ForwardAsync<TRequest, TResponse>(
        IpcMethod<TRequest, TResponse> method, TRequest request, Action<JsonElement>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(method);
        if (!ServiceMethods.Forwarded.Contains(method))
        {
            throw new ArgumentException($"{method.Name} is not forwarded by the service.", nameof(method));
        }

        ServiceChannelClient client = await TryGetClientAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new EngineException(EngineError.Create(EngineErrorKind.EngineUnavailable, "The background service is not available."));
        return await client.CallAsync(method, request, progress, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Stops looking for the service and closes the connection. The service removes the letters it defined for this engine.</summary>
    /// <returns>A task that completes when everything has stopped.</returns>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _lifetime.CancelAsync().ConfigureAwait(false);
        try
        {
            await _probeLoop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        ServiceChannelClient? client;
        lock (_gate)
        {
            client = _client;
            _client = null;
        }

        if (client is not null)
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ connection

    private async ValueTask<bool> ConnectAsync(CancellationToken cancellationToken)
    {
        System.IO.Pipes.PipeStream? stream;
        try
        {
            stream = await ServicePipeConnector.OpenAsync(
                _options.PipeName, _options.TrustedServerOwners, _options.ConnectTimeout, _time, cancellationToken).ConfigureAwait(false);
        }
        catch (ServiceNotTrustedException exception)
        {
            _logger.LogWarning("A pipe under the service's name was not accepted: {Reason}", exception.Message);
            Publish(new ServiceAvailability(false, null, exception.Message));
            return false;
        }
        catch (IOException exception)
        {
            _logger.LogInformation(exception, "The background service could not be reached.");
            Publish(new ServiceAvailability(false, null, "unreachable"));
            return false;
        }

        if (stream is null)
        {
            return false;
        }

        ServiceChannelClient client = ServiceChannelClient.Start(stream, _time, _options.RequestTimeout, _logger);
        client.EventReceived += envelope => OnEvent(client, envelope);
        ServiceHandshake handshake;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(_options.HandshakeTimeout);
            handshake = await client.CallAsync(ServiceMethods.Hello, CreateHello(), null, limit.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is EngineException or OperationCanceledException)
        {
            await client.DisposeAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            _logger.LogWarning(exception, "The background service did not complete the handshake.");
            Publish(new ServiceAvailability(false, null, "handshake failed"));
            return false;
        }

        if (!handshake.Accepted)
        {
            _logger.LogWarning("The background service refused this engine: {Code}.", handshake.Error!.Code);
            await client.DisposeAsync().ConfigureAwait(false);
            lock (_gate)
            {
                _handshake = handshake;
            }

            Publish(new ServiceAvailability(false, null, handshake.Error!.Code.ToString()));
            return false;
        }

        lock (_gate)
        {
            _client = client;
            _handshake = handshake;
            _status = handshake.Status;
        }

        client.Closed += reason => OnClosed(client, reason);
        if (!client.IsOpen)
        {
            OnClosed(client, "closed during the handshake");
            return false;
        }

        _logger.LogInformation(
            "Connected to the background service {Version} (session {Session}).", handshake.Service.ProductVersion, handshake.CallerSessionId);
        Publish(new ServiceAvailability(true, handshake.Status, null));
        return true;
    }

    private ServiceHelloRequest CreateHello()
    {
        using Process process = Process.GetCurrentProcess();
        return new ServiceHelloRequest(
            IpcProtocol.ServiceProtocol,
            IpcProtocol.Version,
            new EngineClientInfo
            {
                Kind = EngineClientKind.Other,
                ProductVersion = ProductVersion.Current,
                ProcessId = Environment.ProcessId,
                SessionId = process.SessionId,
                Name = "engine",
                HandlesInteractions = Volatile.Read(ref _interactionHandler) is not null,
            },
            _options.EngineInstanceId);
    }

    private void OnClosed(ServiceChannelClient client, string reason)
    {
        bool wasCurrent;
        lock (_gate)
        {
            wasCurrent = ReferenceEquals(_client, client);
            if (wasCurrent)
            {
                _client = null;
                _status = null;
            }
        }

        if (wasCurrent)
        {
            _logger.LogInformation("The connection to the background service ended ({Reason}).", reason);
            Publish(new ServiceAvailability(false, null, reason));
            _ = client.DisposeAsync().AsTask();
        }
    }

    private async Task ProbeLoopAsync(CancellationToken cancellationToken)
    {
        TimeSpan probe = _options.ProbeInterval > TimeSpan.Zero ? _options.ProbeInterval : TimeSpan.FromSeconds(30);
        TimeSpan keepAlive = _options.KeepAliveInterval > TimeSpan.Zero ? _options.KeepAliveInterval : IpcProtocol.PingInterval;
        while (!cancellationToken.IsCancellationRequested)
        {
            ServiceChannelClient? client;
            lock (_gate)
            {
                client = _client;
            }

            try
            {
                if (client is { IsOpen: true })
                {
                    await Task.Delay(keepAlive, _time, cancellationToken).ConfigureAwait(false);
                    ServiceStatus status = await client.CallAsync(ServiceMethods.GetStatus, EmptyRequest.Instance, null, cancellationToken).ConfigureAwait(false);
                    UpdateStatus(status);
                }
                else
                {
                    await Task.Delay(probe, _time, cancellationToken).ConfigureAwait(false);
                    await ProbeAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (EngineException exception)
            {
                _logger.LogDebug(exception, "The background service did not answer the keep-alive.");
            }
        }
    }

    private async ValueTask<ServiceChannelClient?> TryGetClientAsync(CancellationToken cancellationToken)
    {
        if (!IsAvailable)
        {
            await ProbeAsync(cancellationToken).ConfigureAwait(false);
        }

        lock (_gate)
        {
            return _client is { IsOpen: true } && _handshake is { Accepted: true } ? _client : null;
        }
    }

    private async ValueTask<DriveOperationResult> DriveCallAsync<TRequest>(
        Guid driveId, IpcMethod<TRequest, DriveOperationResult> method, TRequest request, CancellationToken cancellationToken)
    {
        if (await TryGetClientAsync(cancellationToken).ConfigureAwait(false) is not { } client)
        {
            return new DriveOperationResult { DriveId = driveId, Error = ServiceRouting.ServiceUnavailable(driveId) };
        }

        try
        {
            return await client.CallAsync(method, request, null, cancellationToken).ConfigureAwait(false);
        }
        catch (EngineException exception)
        {
            return new DriveOperationResult { DriveId = driveId, Error = exception.Error with { DriveId = driveId } };
        }
    }

    private static ValueTask<TResponse> CallAsync<TRequest, TResponse>(
        ServiceChannelClient client, IpcMethod<TRequest, TResponse> method, TRequest request, CancellationToken cancellationToken) =>
        client.CallAsync(method, request, null, cancellationToken);

    private void UpdateStatus(ServiceStatus status)
    {
        bool stopping;
        lock (_gate)
        {
            _status = status;
            stopping = status.State is EngineReadyState.ShuttingDown or EngineReadyState.Stopped;
        }

        StatusChanged?.Invoke(this, status);
        if (stopping)
        {
            Publish(new ServiceAvailability(false, status, "the service is stopping"));
        }
    }

    private void Publish(ServiceAvailability availability)
    {
        try
        {
            AvailabilityChanged?.Invoke(this, availability);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "A handler of the service's availability failed.");
        }
    }

    // ------------------------------------------------------------------ events

    internal void OnEvent(ServiceChannelClient source, IpcEnvelope envelope)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_client, source))
            {
                return;
            }
        }

        string? name = envelope.Method;
        JsonElement payload = envelope.Payload!.Value;
        try
        {
            if (name == ServiceEvents.StatusChanged.Name)
            {
                UpdateStatus(IpcSerializer.FromPayload<ServiceStatus>(IpcChannel.Service, payload));
            }
            else if (name == ServiceEvents.DriveChanged.Name)
            {
                DriveChanged?.Invoke(this, IpcSerializer.FromPayload<DriveChange>(IpcChannel.Service, payload));
            }
            else if (name == ServiceEvents.NoticeRaised.Name)
            {
                NoticeRaised?.Invoke(this, IpcSerializer.FromPayload<EngineNotice>(IpcChannel.Service, payload));
            }
            else if (name == ServiceEvents.InteractionChanged.Name)
            {
                InteractionChanged?.Invoke(this, IpcSerializer.FromPayload<InteractionStatus>(IpcChannel.Service, payload));
            }
            else if (name == ServiceEvents.InteractionRequested.Name)
            {
                InteractionRequest request = IpcSerializer.FromPayload<InteractionRequest>(IpcChannel.Service, payload);
                _ = Task.Run(() => HandleInteractionAsync(request));
            }
            else if (name == ServiceEvents.Closing.Name)
            {
                ChannelClosing closing = IpcSerializer.FromPayload<ChannelClosing>(IpcChannel.Service, payload);
                _logger.LogInformation("The background service closes the connection: {Reason}.", closing.Reason);
            }
            else if (name is not null)
            {
                ForwardedEventReceived?.Invoke(this, new ForwardedServiceEvent(name, payload.Clone()));
            }
        }
        catch (JsonException exception)
        {
            _logger.LogWarning(exception, "The service event {Event} cannot be read.", name);
        }
    }

    private async Task HandleInteractionAsync(InteractionRequest request)
    {
        IInteractionHandler? handler = Volatile.Read(ref _interactionHandler);
        InteractionResponse response = handler is null
            ? InteractionResponse.Unavailable(request.Id, EngineStringKeys.Interactions.Unsupported)
            : await InteractionDispatcher.DispatchAsync(handler, request, _lifetime.Token).ConfigureAwait(false);
        try
        {
            if (await TryGetClientAsync(CancellationToken.None).ConfigureAwait(false) is { } client)
            {
                await client.CallAsync(ServiceMethods.RespondToInteraction, response, null, _lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is EngineException or OperationCanceledException)
        {
            _logger.LogWarning("The answer to interaction {Interaction} could not be delivered to the service.", request.Id);
        }
    }
}
