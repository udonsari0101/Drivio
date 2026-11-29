using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Pipes;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Engine;
using Drivio.Ipc;
using Drivio.Ipc.Messages;
using Drivio.Ipc.Transport;
using Drivio.Service.Security;

namespace Drivio.Service.Channel;

/// <summary>The limits and the name of the service pipe.</summary>
public sealed record ServiceChannelOptions
{
    /// <summary>The pipe name without the <c>\\.\pipe\</c> prefix. Default <see cref="IpcProtocol.GetServicePipeName"/>; tests use their own.</summary>
    public string PipeName { get; init; } = IpcProtocol.GetServicePipeName();

    /// <summary>The largest number of engines served at the same time. Default 64 (several Windows sessions, each with its engines).</summary>
    public int MaxClients { get; init; } = 64;

    /// <summary>The largest number of events waiting for one connection before it is closed as too slow. Default 1024.</summary>
    public int MaxQueuedEvents { get; init; } = 1024;

    /// <summary>How long a new connection may take to send its hello. Default <see cref="IpcProtocol.HandshakeTimeout"/>.</summary>
    public TimeSpan HandshakeTimeout { get; init; } = IpcProtocol.HandshakeTimeout;
}

/// <summary>What the server needs from the rest of the service.</summary>
public interface IServiceChannelHost
{
    /// <summary>What stays the same for this run of the service.</summary>
    ServiceInfo Info { get; }

    /// <summary>True once the service stops: only methods allowed while shutting down are served.</summary>
    bool IsShuttingDown { get; }

    /// <summary>The handlers.</summary>
    ServiceDispatchTable Table { get; }

    /// <summary>Takes a status snapshot.</summary>
    /// <param name="cancellationToken">Cancels it.</param>
    /// <returns>The status.</returns>
    Task<ServiceStatus> GetStatusAsync(CancellationToken cancellationToken);

    /// <summary>Called when a connection's handshake was accepted, before its first request is read.</summary>
    /// <param name="connection">The connection.</param>
    void OnAccepted(ServiceConnection connection);

    /// <summary>Called once when an accepted connection has closed.</summary>
    /// <param name="connection">The connection.</param>
    void OnClosed(ServiceConnection connection);
}

/// <summary>
/// The server of the service channel: creates the pipe with its descriptor (<see cref="ServiceAccessControl"/>),
/// accepts connections, answers the hello after identifying the caller from the connection's token, and
/// dispatches requests to the <see cref="ServiceDispatchTable"/> - concurrently per connection, cancellable by
/// the caller, refused while the service stops unless the method is allowed then.
/// </summary>
/// <remarks>
/// <para><b>Hello.</b> The first frame must be <see cref="ServiceMethods.Hello"/> and must arrive within
/// <see cref="ServiceChannelOptions.HandshakeTimeout"/>. A caller that is not admitted
/// (<see cref="ServiceAuthorization.IsAdmitted"/>), speaks another version, or is one too many is answered with
/// the handshake record carrying the refusal and the service's description, then
/// <see cref="ServiceEvents.Closing"/>, then the connection closes.</para>
/// <para>Thread-safe. Nothing a request carried is logged; only method names and outcomes are.</para>
/// </remarks>
public sealed class ServiceChannelServer : IAsyncDisposable
{
    private readonly ServiceChannelOptions _options;
    private readonly IServiceChannelHost _host;
    private readonly ICallerIdentityResolver _identities;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<Guid, ServiceConnection> _connections = new();
    private readonly ConcurrentDictionary<Guid, Task> _serving = new();
    private readonly ConcurrentDictionary<Guid, long> _acceptOrder = new();
    private readonly CancellationTokenSource _stopping = new();
    private Task _acceptLoop = Task.CompletedTask;
    private NamedPipeServerStream? _listening;
    private long _acceptedOrder;
    private int _started;
    private int _stopped;

    /// <summary>Creates the server; nothing is created until <see cref="Start"/>.</summary>
    /// <param name="options">The pipe name and limits.</param>
    /// <param name="host">The rest of the service.</param>
    /// <param name="identities">Identifies callers from their connection.</param>
    /// <param name="logger">The logger.</param>
    public ServiceChannelServer(ServiceChannelOptions options, IServiceChannelHost host, ICallerIdentityResolver identities, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(identities);
        ArgumentNullException.ThrowIfNull(logger);
        _options = options;
        _host = host;
        _identities = identities;
        _logger = logger;
    }

    /// <summary>The accepted connections that are open, most recently accepted first.</summary>
    public IReadOnlyList<ServiceConnection> Connections =>
        [.. _connections.Values.Where(connection => connection.IsOpen && connection.IsAccepted)
            .OrderByDescending(connection => _acceptOrder.TryGetValue(connection.Id, out long order) ? order : 0)];

    /// <summary>
    /// Creates the first pipe instance - failing loudly when the name is taken by a pipe the service did not
    /// create - and starts accepting connections.
    /// </summary>
    /// <exception cref="UnauthorizedAccessException">The pipe name is taken by somebody else.</exception>
    /// <exception cref="IOException">The pipe could not be created.</exception>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            throw new InvalidOperationException("The server was started already.");
        }

        _listening = ServiceAccessControl.CreatePipeInstance(_options.PipeName, first: true, MaxInstances);
        _acceptLoop = Task.Run(AcceptLoopAsync);
        _logger.LogInformation("The service channel is open.");
    }

    /// <summary>Sends an event to the accepted connections a filter selects.</summary>
    /// <typeparam name="T">The payload type.</typeparam>
    /// <param name="definition">The event.</param>
    /// <param name="payload">Produces the payload for one connection; <see langword="null"/> skips the connection.</param>
    /// <param name="filter">Selects the connections; <see langword="null"/> for all.</param>
    /// <returns>The number of connections the event was queued for.</returns>
    public int Broadcast<T>(IpcEvent<T> definition, Func<ServiceConnection, T?> payload, Func<ServiceConnection, bool>? filter = null)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(payload);
        int count = 0;
        foreach (ServiceConnection connection in Connections)
        {
            if (filter is not null && !filter(connection))
            {
                continue;
            }

            if (payload(connection) is { } value)
            {
                connection.SendEvent(definition, value);
                count++;
            }
        }

        return count;
    }

    /// <summary>Stops accepting, tells every connection why, and closes them.</summary>
    /// <param name="closing">What the connections are told; <see langword="null"/> to close without a word.</param>
    /// <returns>A task that completes when every connection has been released.</returns>
    public async Task StopAsync(ChannelClosing? closing)
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            return;
        }

        await _stopping.CancelAsync().ConfigureAwait(false);
        try
        {
            _listening?.Dispose();
        }
        catch (IOException)
        {
            // Never connected.
        }

        try
        {
            await _acceptLoop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        await Task.WhenAll(_connections.Values.Select(connection => connection.CloseAsync(closing, discardQueued: false, "the service stops"))).ConfigureAwait(false);
        try
        {
            await Task.WhenAll(_serving.Values).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("Some service connections did not end within 10 seconds.");
        }

        _logger.LogInformation("The service channel is closed.");
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await StopAsync(null).ConfigureAwait(false);
        _stopping.Dispose();
    }

    private int MaxInstances => Math.Clamp(_options.MaxClients + 4, 2, 254);

    private async Task AcceptLoopAsync()
    {
        CancellationToken stopping = _stopping.Token;
        while (!stopping.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = _listening;
            _listening = null;
            try
            {
                pipe ??= ServiceAccessControl.CreatePipeInstance(_options.PipeName, first: false, MaxInstances);
                await pipe.WaitForConnectionAsync(stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                pipe?.Dispose();
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                pipe?.Dispose();
                if (stopping.IsCancellationRequested)
                {
                    return;
                }

                // Every instance is in use (or a transient failure): try again shortly.
                _logger.LogDebug(exception, "A service pipe instance could not be created or connected.");
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(200), stopping).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                continue;
            }

            var connection = new ServiceConnection(pipe, _options.MaxQueuedEvents, _logger);
            _connections[connection.Id] = connection;
            Task serving = Task.Run(() => ServeAsync(connection, pipe));
            _serving[connection.Id] = serving;
            _ = serving.ContinueWith(_ => _serving.TryRemove(connection.Id, out Task? _), TaskScheduler.Default);
        }
    }

    private async Task ServeAsync(ServiceConnection connection, NamedPipeServerStream pipe)
    {
        bool accepted = false;
        try
        {
            connection.Start();
            accepted = await HandshakeAsync(connection, pipe).ConfigureAwait(false);
            if (!accepted)
            {
                return;
            }

            _acceptOrder[connection.Id] = Interlocked.Increment(ref _acceptedOrder);
            try
            {
                _host.OnAccepted(connection);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogError(exception, "The service could not attach connection {Connection}.", connection.Id);
            }

            await ReadLoopAsync(connection).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "Service connection {Connection} failed.", connection.Id);
        }
        finally
        {
            await connection.CloseAsync(null, discardQueued: false, "ended").ConfigureAwait(false);
            _connections.TryRemove(connection.Id, out _);
            _acceptOrder.TryRemove(connection.Id, out _);
            if (accepted)
            {
                try
                {
                    _host.OnClosed(connection);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    _logger.LogError(exception, "The service could not release connection {Connection}.", connection.Id);
                }
            }

            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<bool> HandshakeAsync(ServiceConnection connection, NamedPipeServerStream pipe)
    {
        IpcFrameReadResult first;
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(connection.Closing))
        {
            limit.CancelAfter(_options.HandshakeTimeout);
            try
            {
                first = await connection.Reader.ReadAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _logger.LogDebug("Service connection {Connection} sent no hello in time.", connection.Id);
                return false;
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                return false;
            }
        }

        if (first.Status != IpcFrameReadStatus.Frame)
        {
            await RefuseAsync(connection, null, ProtocolError(first.Status)).ConfigureAwait(false);
            return false;
        }

        IpcEnvelope envelope = first.Envelope!;
        if (envelope.Validate() != IpcEnvelopeProblem.None || envelope.Kind != IpcMessageKind.Request
            || !string.Equals(envelope.Method, ServiceMethods.Hello.Name, StringComparison.Ordinal))
        {
            IpcError error = IpcError.Create(IpcErrorCode.HandshakeRequired, "The first message must be the hello.");
            if (envelope.Kind == IpcMessageKind.Request && envelope.Id > 0)
            {
                connection.SendResponse(IpcEnvelope.Failure(envelope.Id, envelope.Method, error));
            }

            await RefuseAsync(connection, null, error).ConfigureAwait(false);
            return false;
        }

        ServiceHelloRequest hello;
        try
        {
            hello = IpcSerializer.FromPayload<ServiceHelloRequest>(IpcChannel.Service, envelope.Payload!.Value);
        }
        catch (JsonException)
        {
            IpcError error = IpcError.Create(
                IpcErrorCode.VersionMismatch, "The hello cannot be read.", string.Empty,
                IpcProtocol.Version.ToString(CultureInfo.InvariantCulture), IpcProtocol.OldestCompatibleVersion.ToString(CultureInfo.InvariantCulture));
            connection.SendResponse(IpcEnvelope.Failure(envelope.Id, envelope.Method, error));
            await RefuseAsync(connection, null, error).ConfigureAwait(false);
            return false;
        }

        ServiceCaller? caller = _identities.Resolve(pipe);
        IpcError? refusal = null;
        if (caller is null || !ServiceAuthorization.IsAdmitted(caller))
        {
            refusal = IpcError.Create(IpcErrorCode.AccessDenied, "The caller is not admitted to the service.");
        }
        else if (!IpcProtocol.IsCompatible(IpcChannel.Service, hello.Protocol, hello.ProtocolVersion))
        {
            refusal = IpcError.Create(
                IpcErrorCode.VersionMismatch,
                "The service does not speak the caller's protocol version.",
                hello.ProtocolVersion.ToString(CultureInfo.InvariantCulture),
                IpcProtocol.Version.ToString(CultureInfo.InvariantCulture),
                IpcProtocol.OldestCompatibleVersion.ToString(CultureInfo.InvariantCulture));
        }
        else if (Connections.Count >= _options.MaxClients)
        {
            refusal = IpcError.Create(
                IpcErrorCode.TooManyClients, "The service serves its largest number of engines.", _options.MaxClients.ToString(CultureInfo.InvariantCulture));
        }

        if (refusal is not null)
        {
            _logger.LogInformation("The service refused a connection: {Code}.", refusal.Code);
            var refused = new ServiceHandshake
            {
                Error = refusal,
                Service = _host.Info,
                CallerSid = caller?.UserSid,
                CallerSessionId = caller?.SessionId ?? -1,
            };
            connection.SendResponse(IpcSerializer.CreateResponse(ServiceMethods.Hello, envelope.Id, refused));
            await RefuseAsync(connection, refusal, null).ConfigureAwait(false);
            return false;
        }

        connection.Accept(caller!, hello.Client);
        ServiceStatus status = await _host.GetStatusAsync(connection.Closing).ConfigureAwait(false);
        connection.SendResponse(IpcSerializer.CreateResponse(ServiceMethods.Hello, envelope.Id, new ServiceHandshake
        {
            Service = _host.Info,
            Status = status,
            CallerSid = caller!.UserSid,
            CallerSessionId = caller.SessionId,
        }));
        _logger.LogInformation("The service accepted an engine: {Caller}.", caller);
        return true;
    }

    private async Task RefuseAsync(ServiceConnection connection, IpcError? refusal, IpcError? violation)
    {
        ChannelClosing closing = violation is not null
            ? new ChannelClosing(ChannelCloseReason.ProtocolViolation, violation)
            : new ChannelClosing(ChannelCloseReason.HelloRefused, refusal);
        await connection.CloseAsync(closing, discardQueued: false, "hello refused").ConfigureAwait(false);
    }

    private async Task ReadLoopAsync(ServiceConnection connection)
    {
        while (connection.IsOpen)
        {
            IpcFrameReadResult result;
            try
            {
                result = await connection.Reader.ReadAsync(connection.Closing).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                return;
            }

            if (result.Status == IpcFrameReadStatus.EndOfStream)
            {
                return;
            }

            if (result.Status != IpcFrameReadStatus.Frame)
            {
                await connection.CloseAsync(new ChannelClosing(ChannelCloseReason.ProtocolViolation, ProtocolError(result.Status)), discardQueued: false, "bad frame")
                    .ConfigureAwait(false);
                return;
            }

            IpcEnvelope envelope = result.Envelope!;
            if (envelope.Validate() is not IpcEnvelopeProblem.None)
            {
                await connection.CloseAsync(
                    new ChannelClosing(ChannelCloseReason.ProtocolViolation, IpcError.Create(IpcErrorCode.MalformedEnvelope, "The envelope breaks the rules of its kind.")),
                    discardQueued: false,
                    "bad envelope").ConfigureAwait(false);
                return;
            }

            switch (envelope.Kind)
            {
                case IpcMessageKind.Cancel:
                    connection.CancelRequest(envelope.Id);
                    break;
                case IpcMessageKind.Request:
                    Dispatch(connection, envelope);
                    break;
                default:
                    await connection.CloseAsync(
                        new ChannelClosing(ChannelCloseReason.ProtocolViolation, IpcError.Create(IpcErrorCode.MalformedEnvelope, "A client sends requests and cancellations only.")),
                        discardQueued: false,
                        "unexpected kind").ConfigureAwait(false);
                    return;
            }
        }
    }

    private void Dispatch(ServiceConnection connection, IpcEnvelope envelope)
    {
        string? name = envelope.Method;
        if (string.Equals(name, ServiceMethods.Hello.Name, StringComparison.Ordinal))
        {
            connection.SendResponse(IpcEnvelope.Failure(envelope.Id, name, IpcError.Create(IpcErrorCode.InvalidPayload, "The hello was sent already.")));
            return;
        }

        ServiceMethodHandler? handler = _host.Table.Find(name);
        if (handler is null)
        {
            connection.SendResponse(IpcEnvelope.Failure(envelope.Id, name, IpcError.Create(IpcErrorCode.UnknownMethod, "The service has no such method.", name ?? string.Empty)));
            return;
        }

        if (_host.IsShuttingDown && (handler.Method.Traits & IpcMethodTraits.AllowedWhileShuttingDown) == 0)
        {
            connection.SendResponse(IpcEnvelope.Failure(envelope.Id, name, IpcError.Create(IpcErrorCode.ShuttingDown, "The service is stopping.")));
            return;
        }

        CancellationTokenSource running;
        try
        {
            running = connection.BeginRequest(envelope.Id);
        }
        catch (InvalidOperationException)
        {
            connection.SendResponse(IpcEnvelope.Failure(envelope.Id, name, IpcError.Create(IpcErrorCode.InvalidPayload, "A request with this id is running already.")));
            return;
        }

        _ = Task.Run(() => RunAsync(connection, handler, envelope, running.Token));
    }

    private async Task RunAsync(ServiceConnection connection, ServiceMethodHandler handler, IpcEnvelope envelope, CancellationToken cancellationToken)
    {
        var context = new ServiceRequestContext(connection, connection.Caller!, envelope.Id, handler.Method);
        IpcEnvelope response;
        try
        {
            response = await handler.ExecuteAsync(context, envelope.Payload!.Value, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "The service method {Method} failed.", handler.Method.Name);
            response = IpcEnvelope.Failure(envelope.Id, handler.Method.Name, IpcError.Create(IpcErrorCode.Internal, "The service failed to carry out the request."));
        }
        finally
        {
            connection.EndRequest(envelope.Id);
        }

        connection.SendResponse(response);
        if (response.Error is null)
        {
            try
            {
                context.RunAfterResponse();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogError(exception, "The follow-up of the service method {Method} failed.", handler.Method.Name);
            }
        }
    }

    private static IpcError ProtocolError(IpcFrameReadStatus status) => status switch
    {
        IpcFrameReadStatus.TooLarge => IpcError.Create(IpcErrorCode.MalformedEnvelope, "The frame exceeds the frame limit."),
        IpcFrameReadStatus.TooSmall => IpcError.Create(IpcErrorCode.MalformedEnvelope, "The frame is too small."),
        IpcFrameReadStatus.Truncated => IpcError.Create(IpcErrorCode.MalformedEnvelope, "The frame is incomplete."),
        _ => IpcError.Create(IpcErrorCode.MalformedEnvelope, "The frame is not an envelope."),
    };
}
