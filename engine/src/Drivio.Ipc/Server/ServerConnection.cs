using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Settings;
using Drivio.Ipc.Messages;
using Drivio.Ipc.Transport;

namespace Drivio.Ipc.Server;

/// <summary>
/// One client connection of the control pipe: reads its frames, enforces the hello and the envelope rules,
/// runs its requests concurrently, keeps its subscriptions, and owns its send queue.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class ServerConnection
{
    private readonly EngineServer _server;
    private readonly FrameConnection _frames;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ConcurrentDictionary<long, CancellationTokenSource> _inflight = new();
    private readonly ConcurrentDictionary<long, ActivityRegistration> _activity = new();
    private readonly ConcurrentDictionary<Guid, byte> _handling = new();
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _gate = new();
    private int _stateValue;
    private IpcError? _refusal;
    private bool _holdsClientSlot;
    private bool _oneShotUsed;
    private long _lastRequestId;
    private int _topics = (int)IpcEventTopics.All;
    private long _nextActivityId;
    private AppSettings? _lastSettings;
    private int _closing;

    public ServerConnection(EngineServer server, long id, NamedPipeServerStream stream, ILogger logger)
    {
        _server = server;
        Id = id;
        _logger = logger;
        EngineServerOptions options = server.Options;
        var queue = new OutboundQueue(options.MaxQueuedFrames, options.MaxQueuedBytes, Math.Max(1, options.MaxQueuedFrames / 4));
        _frames = new FrameConnection(stream, IpcProtocol.MaxFrameBytes, queue, logger);
        _frames.WriteFailed += _ => _lifetime.Cancel();
    }

    private enum HelloState
    {
        Awaiting,
        Attached,
        RefusedVersion,
        Refused,
    }

    private HelloState State => (HelloState)Volatile.Read(ref _stateValue);

    /// <summary>The server's number for the connection, for logs.</summary>
    public long Id { get; }

    /// <summary>The id the engine gave the attached client; <see cref="Guid.Empty"/> before.</summary>
    public Guid ClientId { get; private set; }

    /// <summary>What the client said about itself; <see langword="null"/> before the hello.</summary>
    public EngineClientInfo? ClientInfo { get; private set; }

    /// <summary>True once the hello was accepted.</summary>
    public bool IsAttached => State == HelloState.Attached && Volatile.Read(ref _closing) == 0;

    /// <summary>True once the hello was accepted, also after the connection began to close.</summary>
    public bool WasAttached => State == HelloState.Attached;

    /// <summary>True when the hello was refused for its protocol version (the connection may send one shutdown request).</summary>
    public bool IsRefusedForVersion => State == HelloState.RefusedVersion;

    /// <summary>Completes when the connection has been closed and released.</summary>
    public Task Closed => _closed.Task;

    /// <summary>The settings answer of this client while the application is locked: the last document it obtained while the application was open to it, or the defaults.</summary>
    public AppSettings NeutralSettings
    {
        get
        {
            lock (_gate)
            {
                return _lastSettings ?? AppSettings.Default;
            }
        }
    }

    /// <summary>Runs the connection until it ends.</summary>
    /// <returns>A task that completes when the connection is closed.</returns>
    public async Task RunAsync()
    {
        ServerLog.ConnectionOpened(_logger, Id);
        _frames.Start();
        _ = WatchHandshakeAsync();
        string reason = "closed by the client";
        try
        {
            CancellationToken token = _lifetime.Token;
            while (!token.IsCancellationRequested)
            {
                IpcFrameReadResult result = await _frames.Reader.ReadAsync(token).ConfigureAwait(false);
                switch (result.Status)
                {
                    case IpcFrameReadStatus.Frame:
                        if (!await HandleEnvelopeAsync(result.Envelope!).ConfigureAwait(false))
                        {
                            reason = "protocol";
                            return;
                        }

                        break;
                    case IpcFrameReadStatus.EndOfStream:
                        return;
                    case IpcFrameReadStatus.Truncated:
                        reason = "connection broken";
                        return;
                    case IpcFrameReadStatus.TooSmall:
                    case IpcFrameReadStatus.TooLarge:
                        reason = "frame size";
                        ServerLog.ProtocolViolation(_logger, Id, result.Status == IpcFrameReadStatus.TooLarge ? "frame too large" : "frame too small");
                        await RefuseUnreadableFrameAsync("The frame length is outside the limits of the channel.").ConfigureAwait(false);
                        return;
                    default:
                        reason = "malformed envelope";
                        ServerLog.ProtocolViolation(_logger, Id, "the frame body is not an envelope");
                        await RefuseUnreadableFrameAsync("The frame body is not an envelope.").ConfigureAwait(false);
                        return;
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            reason = "closed by the server";
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            reason = "connection broken";
        }
        finally
        {
            await CloseAsync(null, null, discardPending: false, reason).ConfigureAwait(false);
        }
    }

    /// <summary>Tells whether the client wants an unsolicited event.</summary>
    /// <param name="definition">The event.</param>
    /// <returns>True when the client is attached and subscribed to the event's topic (or the event has none).</returns>
    public bool Wants(IpcEvent definition) =>
        IsAttached && (definition.Topic == IpcEventTopics.None || ((IpcEventTopics)Volatile.Read(ref _topics) & definition.Topic) != 0);

    /// <summary>Replaces the event topics of the connection.</summary>
    /// <param name="topics">The topics wanted.</param>
    /// <returns>The topics now in force.</returns>
    public IpcEventTopics SetTopics(IpcEventTopics topics)
    {
        IpcEventTopics effective = topics & IpcEventTopics.All;
        Volatile.Write(ref _topics, (int)effective);
        return effective;
    }

    /// <summary>Remembers the settings document this client obtained (for its neutral answer while locked).</summary>
    /// <param name="settings">The document.</param>
    /// <returns><paramref name="settings"/>.</returns>
    public AppSettings RememberSettings(AppSettings settings)
    {
        if (settings is not null && !_server.IsApplicationLocked())
        {
            lock (_gate)
            {
                _lastSettings = settings;
            }
        }

        return settings!;
    }

    /// <summary>Remembers the settings in force after an update this client asked for.</summary>
    /// <param name="result">The update's result.</param>
    /// <returns><paramref name="result"/>.</returns>
    public SettingsUpdateResult RememberSettings(SettingsUpdateResult result)
    {
        if (result is { Settings: not null } && result.Outcome != SettingsUpdateOutcome.Locked)
        {
            RememberSettings(result.Settings);
        }

        return result!;
    }

    /// <summary>Marks that this connection handles an interaction until its final state has been sent.</summary>
    /// <param name="interactionId">The interaction.</param>
    public void BeginHandling(Guid interactionId) => _handling.TryAdd(interactionId, 0);

    /// <summary>Tells whether the connection handles an interaction (and therefore receives its state changes whatever its topics).</summary>
    /// <param name="interactionId">The interaction.</param>
    /// <returns>True when it does.</returns>
    public bool IsHandling(Guid interactionId) => _handling.ContainsKey(interactionId);

    /// <summary>Forgets an interaction this connection handled.</summary>
    /// <param name="interactionId">The interaction.</param>
    public void EndHandling(Guid interactionId) => _handling.TryRemove(interactionId, out _);

    /// <summary>Queues an event envelope.</summary>
    /// <param name="envelope">The event.</param>
    /// <param name="kind">How it is treated under pressure.</param>
    /// <param name="coalesceKey">The subject, for coalescable events.</param>
    public void SendEvent(IpcEnvelope envelope, OutboundKind kind, string? coalesceKey)
    {
        byte[] frame;
        try
        {
            frame = IpcFrameWriter.Encode(envelope, IpcProtocol.MaxFrameBytes);
        }
        catch (IpcFrameTooLargeException exception)
        {
            ServerLog.EventNotEncoded(_logger, envelope.Method ?? string.Empty, exception);
            return;
        }

        SendFrame(new OutboundFrame(frame, kind, coalesceKey));
    }

    /// <summary>Queues an encoded frame; disconnects the client when its queue overflows.</summary>
    /// <param name="frame">The frame.</param>
    public void SendFrame(OutboundFrame frame)
    {
        if (_frames.Send(frame) == EnqueueOutcome.Overflow)
        {
            ServerLog.ClientTooSlow(_logger, Id, _frames.Queue.DroppedFrames, _frames.Queue.CoalescedFrames);
            _ = Task.Run(() => CloseAsync(ChannelCloseReason.ClientTooSlow, null, discardPending: true));
        }
    }

    /// <summary>The hello: checks protocol, version and client limit, then attaches the client to the engine.</summary>
    /// <param name="hello">The hello.</param>
    /// <param name="cancellationToken">Cancels the attach.</param>
    /// <returns>The handshake, accepted or refused.</returns>
    public async ValueTask<EngineHandshake> AttachAsync(HelloRequest hello, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(hello);
        ArgumentNullException.ThrowIfNull(hello.Client);
        EngineClientInfo client = hello.Client with { ProtocolVersion = hello.ProtocolVersion };

        if (State == HelloState.Attached)
        {
            Guid previous;
            EngineHandshake again;
            await _server.ClientTracking.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                again = await _server.Engine.Lifetime.AttachAsync(client, cancellationToken).ConfigureAwait(false);
                previous = ClientId;
                if (again.Accepted)
                {
                    ClientInfo = client;
                    ClientId = again.ClientId;
                }
            }
            finally
            {
                _server.ClientTracking.Release();
            }

            if (again.Accepted && previous != again.ClientId)
            {
                // The client changed its identity: the engine forgets the old one unless another connection carries it.
                await _server.DetachClientAsync(this, previous).ConfigureAwait(false);
            }

            return again;
        }

        if (!EngineContract.IsCompatible(hello.ProtocolVersion))
        {
            EngineError error = new()
            {
                Kind = EngineErrorKind.ProtocolVersionMismatch,
                Message = "The client speaks a protocol version this engine does not serve.",
                Arguments =
                [
                    hello.ProtocolVersion.ToString(CultureInfo.InvariantCulture),
                    IpcProtocol.Version.ToString(CultureInfo.InvariantCulture),
                    IpcProtocol.OldestCompatibleVersion.ToString(CultureInfo.InvariantCulture),
                ],
            };
            Refuse(HelloState.RefusedVersion, error, "protocol version " + hello.ProtocolVersion.ToString(CultureInfo.InvariantCulture));
            return new EngineHandshake { Error = error, Engine = _server.DescribeEngine() };
        }

        if (!_server.TryReserveClientSlot())
        {
            EngineError error = new()
            {
                Kind = EngineErrorKind.TooManyClients,
                Message = "The engine serves its maximum number of clients.",
                Arguments = [_server.Options.MaxClients.ToString(CultureInfo.InvariantCulture)],
            };
            Refuse(HelloState.Refused, error, "too many clients");
            return new EngineHandshake { Error = error, Engine = _server.DescribeEngine() };
        }

        // Attaching and detaching are serialized, so that a connection that is being released never makes the
        // engine forget a client that has just attached again on a new connection with the same identity.
        EngineHandshake handshake;
        try
        {
            await _server.ClientTracking.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _server.ReleaseClientSlot();
            throw;
        }

        try
        {
            try
            {
                handshake = await _server.Engine.Lifetime.AttachAsync(client, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                _server.ReleaseClientSlot();
                throw;
            }

            if (handshake.Accepted)
            {
                lock (_gate)
                {
                    _holdsClientSlot = true;
                    ClientInfo = client;
                    ClientId = handshake.ClientId;
                    Volatile.Write(ref _stateValue, (int)HelloState.Attached);
                }
            }
        }
        finally
        {
            _server.ClientTracking.Release();
        }

        if (!handshake.Accepted)
        {
            _server.ReleaseClientSlot();
            HelloState state = handshake.Error!.Kind == EngineErrorKind.ProtocolVersionMismatch ? HelloState.RefusedVersion : HelloState.Refused;
            Refuse(state, handshake.Error, handshake.Error.Kind.ToString());
            return handshake;
        }

        if (Volatile.Read(ref _closing) != 0)
        {
            // The connection began to close while the engine attached it; its release may have looked at the
            // client id before it was known, so the engine is told here (detaching twice does nothing).
            await _server.DetachClientAsync(this, handshake.ClientId).ConfigureAwait(false);
        }

        ServerLog.ClientAttached(_logger, Id, client.Kind, client.ProcessId, hello.ProtocolVersion, _server.ClientCount);
        return handshake;
    }

    /// <summary>Starts an activity stream of this connection.</summary>
    /// <param name="context">The request context.</param>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The stream's id on this connection.</returns>
    public async ValueTask<SubscribeActivityResponse> SubscribeActivityAsync(
        RequestContext context, SubscribeActivityRequest request, CancellationToken cancellationToken)
    {
        long id = Interlocked.Increment(ref _nextActivityId);
        var observer = new ConnectionActivityObserver(this, id);
        IAsyncDisposable subscription = await _server.Engine.Activity.SubscribeAsync(request.Subscription, observer, cancellationToken)
            .ConfigureAwait(false);
        if (Volatile.Read(ref _closing) != 0)
        {
            observer.Close();
            await subscription.DisposeAsync().ConfigureAwait(false);
            throw new OperationCanceledException("The connection is closing.");
        }

        _activity[id] = new ActivityRegistration(subscription, observer);
        context.AfterResponse(observer.Open);
        return new SubscribeActivityResponse(id);
    }

    /// <summary>Ends an activity stream of this connection.</summary>
    /// <param name="subscriptionId">The stream.</param>
    /// <returns>Success, also for a stream that does not exist (any more).</returns>
    public async ValueTask<EngineResult> UnsubscribeActivityAsync(long subscriptionId)
    {
        if (_activity.TryRemove(subscriptionId, out ActivityRegistration? registration))
        {
            registration.Observer.Close();
            await registration.Subscription.DisposeAsync().ConfigureAwait(false);
        }

        return EngineResult.Success;
    }

    /// <summary>Closes the connection: optionally announces why, then releases everything it holds. Idempotent.</summary>
    /// <param name="reason">The reason sent in <see cref="ControlEvents.ChannelClosing"/>; <see langword="null"/> to close without announcement.</param>
    /// <param name="error">The error sent with the reason.</param>
    /// <param name="discardPending">True to drop the frames still queued (a client that does not read).</param>
    /// <param name="logReason">The reason for the log.</param>
    /// <returns>A task that completes when the connection is released.</returns>
    public async Task CloseAsync(ChannelCloseReason? reason, IpcError? error, bool discardPending, string? logReason = null)
    {
        if (Interlocked.Exchange(ref _closing, 1) != 0)
        {
            await _closed.Task.ConfigureAwait(false);
            return;
        }

        try
        {
            OutboundFrame? final = null;
            if (reason is { } closeReason)
            {
                ServerLog.Closing(_logger, Id, closeReason);
                final = new OutboundFrame(IpcFrameWriter.Encode(
                    IpcSerializer.CreateEvent(ControlEvents.ChannelClosing, new ChannelClosing(closeReason, error)), IpcProtocol.MaxFrameBytes));
            }

            await _frames.DrainAsync(final, discardPending, _server.Options.CloseGrace).ConfigureAwait(false);
            await _lifetime.CancelAsync().ConfigureAwait(false);
            foreach (CancellationTokenSource request in _inflight.Values)
            {
                CancelQuietly(request);
            }

            await _frames.DisposeAsync().ConfigureAwait(false);

            foreach (long id in _activity.Keys)
            {
                if (_activity.TryRemove(id, out ActivityRegistration? registration))
                {
                    registration.Observer.Close();
                    try
                    {
                        await registration.Subscription.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        ServerLog.CleanupFailed(_logger, Id, exception);
                    }
                }
            }

            bool releaseSlot;
            lock (_gate)
            {
                releaseSlot = _holdsClientSlot;
                _holdsClientSlot = false;
            }

            if (releaseSlot)
            {
                _server.ReleaseClientSlot();
            }

            await _server.OnConnectionClosedAsync(this).ConfigureAwait(false);
            ServerLog.ConnectionClosed(_logger, Id, logReason ?? reason?.ToString() ?? "closed", _server.ClientCount);
        }
        finally
        {
            _closed.TrySetResult();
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
            // The request finished meanwhile.
        }
    }

    private void Refuse(HelloState state, EngineError error, string logReason)
    {
        lock (_gate)
        {
            _refusal = IpcError.FromEngineError(error);
            Volatile.Write(ref _stateValue, (int)state);
        }

        ServerLog.HelloRefused(_logger, Id, logReason);
    }

    private async Task WatchHandshakeAsync()
    {
        try
        {
            await Task.Delay(_server.Options.HandshakeTimeout, _server.TimeProvider, _lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        if (State == HelloState.Awaiting && Volatile.Read(ref _closing) == 0)
        {
            ServerLog.ProtocolViolation(_logger, Id, "no hello in time");
            await CloseAsync(
                ChannelCloseReason.ProtocolViolation,
                IpcError.Create(IpcErrorCode.HandshakeRequired, "No hello arrived in time."),
                discardPending: false).ConfigureAwait(false);
        }
    }

    private async ValueTask<bool> HandleEnvelopeAsync(IpcEnvelope envelope)
    {
        IpcEnvelopeProblem problem = envelope.Validate();
        if (problem != IpcEnvelopeProblem.None || envelope.Kind is IpcMessageKind.Response or IpcMessageKind.Event)
        {
            string detail = problem != IpcEnvelopeProblem.None ? problem.ToString() : "a client sent a " + envelope.Kind.ToString();
            ServerLog.ProtocolViolation(_logger, Id, detail);
            if (envelope.Kind != IpcMessageKind.Request || envelope.Id <= 0)
            {
                // The id cannot be read as the id of a request: the failure carries id 0 (IpcEnvelope remarks).
                await RefuseUnreadableFrameAsync("The envelope is not valid: " + detail + ".", envelope.Method).ConfigureAwait(false);
                return false;
            }

            IpcError error = IpcError.Create(IpcErrorCode.MalformedEnvelope, "The envelope is not valid: " + detail + ".");
            SendResponse(IpcEnvelope.Failure(envelope.Id, envelope.Method, error), envelope.Method ?? string.Empty);
            await CloseAsync(ChannelCloseReason.ProtocolViolation, error, discardPending: false).ConfigureAwait(false);
            return false;
        }

        if (envelope.Kind == IpcMessageKind.Cancel)
        {
            if (_inflight.TryGetValue(envelope.Id, out CancellationTokenSource? request))
            {
                CancelQuietly(request);
            }

            return true;
        }

        if (envelope.Id <= _lastRequestId)
        {
            ServerLog.ProtocolViolation(_logger, Id, "request id not increasing");
            IpcError error = IpcError.Create(IpcErrorCode.MalformedEnvelope, "Request ids must increase.");
            SendResponse(IpcEnvelope.Failure(envelope.Id, envelope.Method, error), envelope.Method ?? string.Empty);
            await CloseAsync(ChannelCloseReason.ProtocolViolation, error, discardPending: false).ConfigureAwait(false);
            return false;
        }

        _lastRequestId = envelope.Id;
        bool isHello = string.Equals(envelope.Method, ControlMethods.Hello.Name, StringComparison.Ordinal);

        switch (State)
        {
            case HelloState.Awaiting:
                return await HandleFirstHelloAsync(envelope, isHello).ConfigureAwait(false);

            case HelloState.Attached:
                if (isHello)
                {
                    await ExecuteAsync(envelope).ConfigureAwait(false);
                    return true;
                }

                if (_inflight.Count >= _server.Options.MaxRequestsInFlight)
                {
                    SendResponse(
                        IpcEnvelope.Failure(envelope.Id, envelope.Method, IpcError.Create(IpcErrorCode.Unknown, "Too many requests are running on this connection.")),
                        envelope.Method ?? string.Empty);
                    return true;
                }

                _ = ExecuteAsync(envelope);
                return true;

            case HelloState.RefusedVersion:
                IpcMethod? method = ControlMethods.Find(envelope.Method);
                bool allowed;
                lock (_gate)
                {
                    allowed = !_oneShotUsed && method is not null && (method.Traits & IpcMethodTraits.AllowedAfterRefusedHello) != 0;
                    _oneShotUsed = true;
                }

                if (allowed)
                {
                    await ExecuteAsync(envelope).ConfigureAwait(false);
                }

                await CloseAsync(null, null, discardPending: false, "hello refused").ConfigureAwait(false);
                return false;

            default:
                await CloseAsync(null, null, discardPending: false, "hello refused").ConfigureAwait(false);
                return false;
        }
    }

    /// <summary>
    /// Answers a frame whose request id cannot be read and closes the connection: a failure response with id 0 -
    /// <see cref="IpcErrorCode.HandshakeRequired"/> while the hello is still awaited, otherwise
    /// <see cref="IpcErrorCode.MalformedEnvelope"/> - then the closing event with the same error.
    /// </summary>
    /// <param name="message">The error message (no payload content).</param>
    /// <param name="method">The method name when it could be read.</param>
    /// <returns>A task that completes when the connection is closed.</returns>
    private async Task RefuseUnreadableFrameAsync(string message, string? method = null)
    {
        IpcError error = State == HelloState.Awaiting
            ? IpcError.Create(IpcErrorCode.HandshakeRequired, "The first frame of a connection must be a readable hello. " + message)
            : IpcError.Create(IpcErrorCode.MalformedEnvelope, message);
        SendResponse(IpcEnvelope.Failure(0, method, error), method ?? string.Empty);
        await CloseAsync(ChannelCloseReason.ProtocolViolation, error, discardPending: false).ConfigureAwait(false);
    }

    private async ValueTask<bool> HandleFirstHelloAsync(IpcEnvelope envelope, bool isHello)
    {
        if (!isHello)
        {
            ServerLog.ProtocolViolation(_logger, Id, "the first request was not the hello");
            IpcError error = IpcError.Create(IpcErrorCode.HandshakeRequired, "The first request of a connection must be the hello.");
            SendResponse(IpcEnvelope.Failure(envelope.Id, envelope.Method, error), envelope.Method ?? string.Empty);
            await CloseAsync(ChannelCloseReason.ProtocolViolation, error, discardPending: false).ConfigureAwait(false);
            return false;
        }

        HelloRequest? hello = null;
        try
        {
            hello = IpcSerializer.FromPayload<HelloRequest>(IpcChannel.Control, envelope.Payload!.Value);
        }
        catch (JsonException)
        {
            hello = null;
        }

        if (hello is null || hello.Client is null || !string.Equals(hello.Protocol, IpcProtocol.ControlProtocol, StringComparison.Ordinal))
        {
            string clientVersion = hello is null ? string.Empty : hello.ProtocolVersion.ToString(CultureInfo.InvariantCulture);
            IpcError error = IpcError.Create(
                IpcErrorCode.VersionMismatch,
                "The hello cannot be read or names another protocol.",
                clientVersion,
                IpcProtocol.Version.ToString(CultureInfo.InvariantCulture),
                IpcProtocol.OldestCompatibleVersion.ToString(CultureInfo.InvariantCulture));
            ServerLog.HelloRefused(_logger, Id, "unreadable hello or other protocol");
            SendResponse(IpcEnvelope.Failure(envelope.Id, envelope.Method, error), envelope.Method ?? string.Empty);
            await CloseAsync(ChannelCloseReason.HelloRefused, error, discardPending: false).ConfigureAwait(false);
            return false;
        }

        await ExecuteAsync(envelope).ConfigureAwait(false);

        IpcError? refusal;
        HelloState state;
        lock (_gate)
        {
            refusal = _refusal;
            state = State;
        }

        switch (state)
        {
            case HelloState.Attached:
                return true;
            case HelloState.RefusedVersion:
                SendEvent(
                    IpcSerializer.CreateEvent(ControlEvents.ChannelClosing, new ChannelClosing(ChannelCloseReason.HelloRefused, refusal)),
                    OutboundKind.Essential,
                    null);
                _ = CloseAfterRefusalGraceAsync();
                return true;
            case HelloState.Awaiting:
                // The attach failed without a handshake (an error response was sent).
                await CloseAsync(ChannelCloseReason.HelloRefused, null, discardPending: false).ConfigureAwait(false);
                return false;
            default:
                await CloseAsync(ChannelCloseReason.HelloRefused, refusal, discardPending: false).ConfigureAwait(false);
                return false;
        }
    }

    private async Task CloseAfterRefusalGraceAsync()
    {
        try
        {
            await Task.Delay(_server.Options.RefusedHelloGrace, _server.TimeProvider, _lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException)
        {
            return;
        }

        bool oneShotRunning;
        lock (_gate)
        {
            oneShotRunning = _oneShotUsed;
        }

        if (!oneShotRunning)
        {
            await CloseAsync(null, null, discardPending: false, "hello refused").ConfigureAwait(false);
        }
    }

    private async Task ExecuteAsync(IpcEnvelope envelope)
    {
        long requestId = envelope.Id;
        string methodName = envelope.Method ?? string.Empty;
        MethodHandler? handler = EngineServer.Table.Find(envelope.Method);
        if (handler is null)
        {
            SendResponse(
                IpcEnvelope.Failure(requestId, envelope.Method, IpcError.Create(IpcErrorCode.UnknownMethod, "The control channel has no such method.", methodName)),
                methodName);
            return;
        }

        IpcMethod method = handler.Method;
        if (_server.IsShuttingDown && (method.Traits & IpcMethodTraits.AllowedWhileShuttingDown) == 0)
        {
            SendResponse(
                IpcEnvelope.Failure(requestId, method.Name, IpcError.Create(IpcErrorCode.ShuttingDown, "The engine is shutting down.")),
                methodName);
            return;
        }

        CancellationTokenSource requestCancellation;
        try
        {
            requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        _inflight[requestId] = requestCancellation;
        var context = new RequestContext(_server, this, requestId, method);
        long started = Stopwatch.GetTimestamp();
        IpcEnvelope response;
        string outcome = "ok";
        Guid clientId = ClientId;
        IDisposable? callContext = clientId != Guid.Empty && State == HelloState.Attached ? EngineCallContext.Enter(clientId) : null;
        try
        {
            response = await handler.ExecuteAsync(context, envelope.Payload!.Value, requestCancellation.Token).ConfigureAwait(false);
            if (response.Error is { } returned)
            {
                outcome = returned.Code.ToString();
            }
        }
        catch (OperationCanceledException)
        {
            outcome = "cancelled";
            response = IpcEnvelope.Failure(requestId, method.Name, IpcError.Create(IpcErrorCode.Cancelled, "The request was cancelled."));
        }
        catch (IpcFailureException failure)
        {
            outcome = failure.Error.Code.ToString();
            response = IpcEnvelope.Failure(requestId, method.Name, failure.Error);
        }
        catch (EngineException exception)
        {
            IpcError error = IpcError.FromEngineError(exception.Error);
            outcome = error.Code.ToString();
            response = IpcEnvelope.Failure(requestId, method.Name, error);
        }
        catch (ArgumentException exception)
        {
            outcome = "invalid payload";
            string message = method.CarriesSecrets ? "The request violates a precondition of the method." : exception.Message;
            response = IpcEnvelope.Failure(requestId, method.Name, IpcError.Create(IpcErrorCode.InvalidPayload, message));
        }
        catch (Exception exception) when (exception is NotSupportedException or NotImplementedException)
        {
            outcome = "not supported";
            response = IpcEnvelope.Failure(requestId, method.Name, IpcError.Create(IpcErrorCode.NotSupported, "The engine does not offer " + method.Name + "."));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            outcome = "internal";
            ServerLog.RequestFailed(_logger, requestId, method.Name, Id, exception);
            response = IpcEnvelope.Failure(requestId, method.Name, IpcError.Create(IpcErrorCode.Internal, "The engine failed while serving " + method.Name + "."));
        }
        finally
        {
            callContext?.Dispose();
            _inflight.TryRemove(requestId, out _);
            requestCancellation.Dispose();
            context.CloseProgress();
        }

        SendResponse(response, method.Name);
        ServerLog.RequestServed(_logger, requestId, method.Name, Id, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, outcome);
        try
        {
            context.RunAfterResponse();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ServerLog.CleanupFailed(_logger, Id, exception);
        }
    }

    private void SendResponse(IpcEnvelope response, string methodName)
    {
        byte[] frame;
        try
        {
            frame = IpcFrameWriter.Encode(response, IpcProtocol.MaxFrameBytes);
        }
        catch (IpcFrameTooLargeException)
        {
            ServerLog.ResponseTooLarge(_logger, methodName, response.Id);
            frame = IpcFrameWriter.Encode(
                IpcEnvelope.Failure(response.Id, response.Method, IpcError.Create(IpcErrorCode.Internal, "The response is larger than the frame limit.")),
                IpcProtocol.MaxFrameBytes);
        }

        SendFrame(new OutboundFrame(frame));
    }

    private sealed record ActivityRegistration(IAsyncDisposable Subscription, ConnectionActivityObserver Observer);

    /// <summary>
    /// Receives the batches of one engine subscription and sends them as activity events of this connection,
    /// with the connection's subscription id. Batches that arrive before the subscribe response was queued are
    /// held back, so that the client knows the id before the first batch.
    /// </summary>
    private sealed class ConnectionActivityObserver(ServerConnection connection, long subscriptionId) : IActivityObserver
    {
        private const int MaxHeldBatches = 64;
        private readonly object _gate = new();
        private readonly Queue<ActivityBatch> _held = new();
        private bool _open;
        private bool _closed;

        public void OnActivity(ActivityBatch batch)
        {
            if (batch is null)
            {
                return;
            }

            lock (_gate)
            {
                if (_closed)
                {
                    return;
                }

                if (!_open)
                {
                    if (_held.Count >= MaxHeldBatches)
                    {
                        _held.Dequeue();
                    }

                    _held.Enqueue(batch);
                    return;
                }

                Send(batch);
            }
        }

        public void Open()
        {
            lock (_gate)
            {
                if (_closed || _open)
                {
                    return;
                }

                _open = true;
                while (_held.TryDequeue(out ActivityBatch? batch))
                {
                    Send(batch);
                }
            }
        }

        public void Close()
        {
            lock (_gate)
            {
                _closed = true;
                _held.Clear();
            }
        }

        private void Send(ActivityBatch batch) =>
            connection.SendEvent(
                IpcSerializer.CreateEvent(ControlEvents.ActivityBatch, batch with { SubscriptionId = subscriptionId }),
                OutboundKind.Droppable,
                null);
    }
}
