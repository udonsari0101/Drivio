using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Ipc.Messages;
using Drivio.Ipc.Transport;

namespace Drivio.Ipc.Client;

/// <summary>A request of the client waiting for its response.</summary>
internal sealed class PendingCall
{
    public PendingCall(ClientChannel channel, long id, IpcMethod method, Action<JsonElement>? progress, Action<IpcEnvelope>? onResponse)
    {
        Channel = channel;
        Id = id;
        Method = method;
        Progress = progress;
        OnResponse = onResponse;
    }

    public ClientChannel Channel { get; }

    public long Id { get; }

    public IpcMethod Method { get; }

    /// <summary>Receives the payloads of the method's progress events, on the dispatch loop.</summary>
    public Action<JsonElement>? Progress { get; }

    /// <summary>Runs on the dispatch loop when the response arrives, before the caller resumes.</summary>
    public Action<IpcEnvelope>? OnResponse { get; }

    public TaskCompletionSource<IpcEnvelope> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>What the read loop hands to the dispatch loop, in the order the frames arrived.</summary>
internal abstract record DispatchItem;

/// <summary>A response for a pending call.</summary>
internal sealed record ResponseItem(PendingCall Call, IpcEnvelope Envelope) : DispatchItem;

/// <summary>A progress event of a pending call.</summary>
internal sealed record ProgressItem(PendingCall Call, JsonElement Payload) : DispatchItem;

/// <summary>An unsolicited event.</summary>
internal sealed record EventItem(ClientChannel Channel, IpcEnvelope Envelope) : DispatchItem;

/// <summary>The end of a channel; the calls still pending fail.</summary>
internal sealed record ChannelLostItem(ClientChannel Channel, ChannelClosing? Closing, string Reason) : DispatchItem;

/// <summary>Any other work that must run in order with the events.</summary>
internal sealed record ActionItem(Action Action) : DispatchItem;

/// <summary>
/// One connection of the client to the control pipe: the read loop, the send queue, the pending requests and
/// the idle ping. Everything it receives goes to the owner's dispatch loop in arrival order.
/// </summary>
internal sealed class ClientChannel : IAsyncDisposable
{
    private readonly FrameConnection _frames;
    private readonly EngineClientOptions _options;
    private readonly Action<DispatchItem> _dispatch;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<long, PendingCall> _pending = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _sendGate = new();
    private long _nextId;
    private long _lastReceivedTicks;
    private int _lost;
    private ChannelClosing? _closing;

    private ClientChannel(NamedPipeClientStream stream, EngineClientOptions options, Action<DispatchItem> dispatch, ILogger logger)
    {
        _options = options;
        _dispatch = dispatch;
        _logger = logger;
        var queue = new OutboundQueue(capacity: 4096, maxBytes: 256L * 1024 * 1024, pressureThreshold: 4096);
        _frames = new FrameConnection(stream, IpcProtocol.MaxFrameBytes, queue, logger);
        _frames.Reader.Tap = options.ReceivedFrameTap;
        _frames.WriteFailed += _ => Lose(null, "write failed");
        _lastReceivedTicks = options.TimeProvider.GetTimestamp();
    }

    /// <summary>True until the connection was lost or closed.</summary>
    public bool IsOpen => Volatile.Read(ref _lost) == 0;

    /// <summary>The closing event the engine sent, when it sent one.</summary>
    public ChannelClosing? Closing => Volatile.Read(ref _closing);

    /// <summary>Connects to the pipe, checks that it belongs to the current user, and starts the loops.</summary>
    /// <param name="pipeName">The pipe.</param>
    /// <param name="timeout">How long the pipe may stay absent or busy.</param>
    /// <param name="options">The client's options.</param>
    /// <param name="dispatch">Where received items go.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="cancellationToken">Cancels the attempt.</param>
    /// <returns>The channel, or <see langword="null"/> when the pipe did not accept a connection in time.</returns>
    /// <exception cref="EngineException">The pipe belongs to another Windows user (<see cref="EngineErrorKind.EngineUnavailable"/>).</exception>
    public static async ValueTask<ClientChannel?> TryOpenAsync(
        string pipeName, TimeSpan timeout, EngineClientOptions options, Action<DispatchItem> dispatch, ILogger logger, CancellationToken cancellationToken)
    {
        long deadline = options.TimeProvider.GetTimestamp();
        TimeSpan poll = TimeSpan.FromMilliseconds(50);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var stream = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, OperatingSystem.IsWindows() ? PipeOptions.Asynchronous : PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                stream.Connect(0);
            }
            catch (TimeoutException)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                if (options.TimeProvider.GetElapsedTime(deadline) >= timeout)
                {
                    return null;
                }

                await Task.Delay(poll, options.TimeProvider, cancellationToken).ConfigureAwait(false);
                continue;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                if (exception is UnauthorizedAccessException)
                {
                    throw new EngineException(
                        EngineError.Create(EngineErrorKind.EngineUnavailable, "The control pipe refuses this user."), exception);
                }

                if (options.TimeProvider.GetElapsedTime(deadline) >= timeout)
                {
                    return null;
                }

                await Task.Delay(poll, options.TimeProvider, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (OperatingSystem.IsWindows() && !IpcPipeSecurity.IsOwnedByCurrentUser(stream))
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                throw new EngineException(EngineError.Create(
                    EngineErrorKind.EngineUnavailable, "The control pipe does not belong to the current Windows user."));
            }

            var channel = new ClientChannel(stream, options, dispatch, logger);
            channel.Start();
            return channel;
        }
    }

    /// <summary>Sends a request.</summary>
    /// <param name="method">The method.</param>
    /// <param name="payload">The request payload.</param>
    /// <param name="progress">The progress sink; may be <see langword="null"/>.</param>
    /// <param name="onResponse">Runs on the dispatch loop when the response arrives; may be <see langword="null"/>.</param>
    /// <returns>The pending call.</returns>
    /// <exception cref="EngineException">The connection is lost (<see cref="EngineErrorKind.EngineUnavailable"/>).</exception>
    /// <exception cref="ArgumentException">The request is larger than the frame limit.</exception>
    public PendingCall Send(IpcMethod method, JsonElement payload, Action<JsonElement>? progress, Action<IpcEnvelope>? onResponse)
    {
        PendingCall call;
        EnqueueOutcome outcome;

        // Ids must reach the engine in increasing order: choosing the id and queuing the frame happen together.
        lock (_sendGate)
        {
            long id = ++_nextId;
            call = new PendingCall(this, id, method, progress, onResponse);
            byte[] frame;
            try
            {
                frame = IpcFrameWriter.Encode(IpcEnvelope.Request(id, method.Name, payload), IpcProtocol.MaxFrameBytes);
            }
            catch (IpcFrameTooLargeException exception)
            {
                throw new ArgumentException("The request is larger than the frame limit of the control channel.", exception);
            }

            _pending[id] = call;
            outcome = _frames.Send(new OutboundFrame(frame, OutboundKind.Essential, null, method.CarriesSecrets));
        }

        if (outcome != EnqueueOutcome.Queued || !IsOpen)
        {
            _pending.TryRemove(call.Id, out _);
            throw Unavailable("The connection to the engine is closed.");
        }

        return call;
    }

    /// <summary>Asks the engine to stop working on a request; best effort.</summary>
    /// <param name="id">The request.</param>
    public void SendCancel(long id)
    {
        if (!IsOpen)
        {
            return;
        }

        _frames.Send(new OutboundFrame(IpcFrameWriter.Encode(IpcEnvelope.Cancel(id), IpcProtocol.MaxFrameBytes)));
    }

    /// <summary>Forgets a pending call (time-out, cancellation).</summary>
    /// <param name="call">The call.</param>
    public void Forget(PendingCall call) => _pending.TryRemove(new KeyValuePair<long, PendingCall>(call.Id, call));

    /// <summary>Fails every call still pending; runs on the dispatch loop after the channel was lost.</summary>
    /// <param name="error">The error.</param>
    public void FailPending(EngineError error)
    {
        foreach (long id in _pending.Keys)
        {
            if (_pending.TryRemove(id, out PendingCall? call))
            {
                call.Completion.TrySetException(new EngineException(error));
            }
        }
    }

    /// <summary>Closes the connection on the client's initiative.</summary>
    /// <param name="reason">The reason, for the log.</param>
    public void Close(string reason) => Lose(null, reason);

    public async ValueTask DisposeAsync()
    {
        Lose(null, "disposed");
        await _frames.DisposeAsync().ConfigureAwait(false);
    }

    private static EngineException Unavailable(string message) =>
        new(EngineError.Create(EngineErrorKind.EngineUnavailable, message));

    private void Start()
    {
        _frames.Start();
        _ = Task.Run(ReadLoopAsync);
        _ = Task.Run(WatchAsync);
    }

    private async Task ReadLoopAsync()
    {
        string reason = "closed by the engine";
        try
        {
            CancellationToken token = _lifetime.Token;
            while (!token.IsCancellationRequested)
            {
                IpcFrameReadResult result = await _frames.Reader.ReadAsync(token).ConfigureAwait(false);
                if (result.Status != IpcFrameReadStatus.Frame)
                {
                    reason = result.Status == IpcFrameReadStatus.EndOfStream ? "closed by the engine" : "invalid frame: " + result.Status;
                    return;
                }

                Volatile.Write(ref _lastReceivedTicks, _options.TimeProvider.GetTimestamp());
                IpcEnvelope envelope = result.Envelope!;
                if (envelope.Validate() != IpcEnvelopeProblem.None)
                {
                    reason = "invalid envelope";
                    return;
                }

                switch (envelope.Kind)
                {
                    case IpcMessageKind.Response when envelope.Id == 0:
                        // A failure to a frame whose id the engine could not read (malformed envelope, missing
                        // hello): the engine's last word about this connection (IpcEnvelope remarks), not a
                        // malformed frame. The connection ends with that error.
                        IpcError last = envelope.Error!;
                        if (Closing is null)
                        {
                            Volatile.Write(ref _closing, new ChannelClosing(ChannelCloseReason.ProtocolViolation, last));
                        }

                        ClientLog.RefusedByEngine(_logger, last.Code.ToString());
                        reason = "ended by the engine: " + last.Code.ToString();
                        return;
                    case IpcMessageKind.Response:
                        if (_pending.TryRemove(envelope.Id, out PendingCall? call))
                        {
                            _dispatch(new ResponseItem(call, envelope));
                        }

                        break;
                    case IpcMessageKind.Event when envelope.Id != 0:
                        if (_pending.TryGetValue(envelope.Id, out PendingCall? running) && running.Progress is not null)
                        {
                            _dispatch(new ProgressItem(running, envelope.Payload!.Value));
                        }

                        break;
                    case IpcMessageKind.Event:
                        if (string.Equals(envelope.Method, ControlEvents.ChannelClosing.Name, StringComparison.Ordinal))
                        {
                            TryRememberClosing(envelope.Payload!.Value);
                        }
                        else
                        {
                            _dispatch(new EventItem(this, envelope));
                        }

                        break;
                    default:
                        reason = "the engine sent a " + envelope.Kind.ToString();
                        return;
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            reason = "closed by the client";
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            reason = "connection broken";
        }
        finally
        {
            Lose(Closing, reason);
        }
    }

    private void TryRememberClosing(JsonElement payload)
    {
        try
        {
            Volatile.Write(ref _closing, IpcSerializer.FromPayload<ChannelClosing>(IpcChannel.Control, payload));
        }
        catch (JsonException)
        {
            Volatile.Write(ref _closing, new ChannelClosing(ChannelCloseReason.ProtocolViolation));
        }
    }

    private async Task WatchAsync()
    {
        TimeProvider clock = _options.TimeProvider;
        TimeSpan step = TimeSpan.FromTicks(Math.Max(
            TimeSpan.FromMilliseconds(20).Ticks,
            Math.Min(_options.PingInterval.Ticks, _options.ConnectionLostAfter.Ticks) / 3));
        long lastPing = 0;
        long lastCheck = clock.GetTimestamp();
        long? resumedAt = null;
        try
        {
            while (IsOpen)
            {
                await Task.Delay(step, clock, _lifetime.Token).ConfigureAwait(false);
                long now = clock.GetTimestamp();
                if (clock.GetElapsedTime(lastCheck, now) >= _options.ConnectionLostAfter)
                {
                    // The watchdog itself stopped running (for example, during Windows sleep).
                    // Probe the pipe before treating the time spent suspended as missed replies.
                    resumedAt = now;
                }

                lastCheck = now;
                long received = Volatile.Read(ref _lastReceivedTicks);
                TimeSpan silent = clock.GetElapsedTime(received, now);
                long deadlineStart = resumedAt is { } resume ? Math.Max(received, resume) : received;
                if (clock.GetElapsedTime(deadlineStart, now) >= _options.ConnectionLostAfter)
                {
                    ClientLog.ConnectionSilent(_logger, (long)silent.TotalSeconds);
                    Lose(null, "no frame from the engine");
                    return;
                }

                if (silent >= _options.PingInterval && clock.GetElapsedTime(lastPing, now) >= _options.PingInterval)
                {
                    lastPing = now;
                    SendPing();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Closed.
        }
        catch (ObjectDisposedException)
        {
            // Closed.
        }
    }

    private void SendPing()
    {
        try
        {
            PendingCall call = Send(
                ControlMethods.Ping, IpcSerializer.ToPayload(IpcChannel.Control, EmptyRequest.Instance), progress: null, onResponse: null);
            _ = call.Completion.Task.ContinueWith(
                static task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        catch (EngineException)
        {
            // The connection is closing; the watch ends with it.
        }
    }

    private void Lose(ChannelClosing? closing, string reason)
    {
        if (Interlocked.Exchange(ref _lost, 1) != 0)
        {
            return;
        }

        ClientLog.ChannelLost(_logger, reason, closing?.Reason.ToString() ?? "none");
        try
        {
            _lifetime.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Disposed meanwhile.
        }

        _frames.Queue.Complete(null, discardPending: true);
        _dispatch(new ChannelLostItem(this, closing ?? Closing, reason));
    }
}
