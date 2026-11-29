using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Drivio.Core.Engine;
using Drivio.Ipc;
using Drivio.Ipc.Messages;
using Drivio.Ipc.Transport;
using Drivio.Service.Security;

namespace Drivio.Service.Channel;

/// <summary>
/// One connection of a per-user engine to the service: a serialised writer with a bounded queue of events,
/// the requests that are running (so that a cancellation reaches them), the activity streams the caller
/// subscribed to, and what the handshake established about the caller.
/// </summary>
/// <remarks>
/// <para>Responses are never dropped. Events wait in a queue of at most
/// <see cref="ServiceChannelOptions.MaxQueuedEvents"/> frames; a caller that does not read them is told
/// <see cref="ChannelCloseReason.ClientTooSlow"/> and disconnected, so that one stalled engine cannot hold
/// the memory of the service.</para>
/// <para>Thread-safe. Nothing a request carried is logged.</para>
/// </remarks>
public sealed class ServiceConnection : IAsyncDisposable
{
    private readonly Stream _stream;
    private readonly ILogger _logger;
    private readonly int _maxQueuedEvents;
    private readonly Channel<Outbound> _outbound = System.Threading.Channels.Channel.CreateUnbounded<Outbound>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<long, CancellationTokenSource> _running = new();
    private readonly ConcurrentDictionary<long, IAsyncDisposable> _activity = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task _writer = Task.CompletedTask;
    private int _queuedEvents;
    private int _closing;
    private long _driveSequence;
    private long _noticeSequence;
    private long _nextActivityId;
    private ServiceCaller? _caller;
    private EngineClientInfo? _client;

    /// <summary>Creates the connection around a connected pipe; nothing is read or written yet.</summary>
    /// <param name="stream">The server end of the pipe; the connection owns it.</param>
    /// <param name="maxQueuedEvents">The largest number of events waiting to be written.</param>
    /// <param name="logger">The logger.</param>
    public ServiceConnection(Stream stream, int maxQueuedEvents, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(logger);
        _stream = stream;
        _maxQueuedEvents = Math.Max(16, maxQueuedEvents);
        _logger = logger;
        Reader = new IpcFrameReader(stream, IpcProtocol.MaxFrameBytes);
    }

    /// <summary>Identifies the connection in the log and in the session-letter bookkeeping.</summary>
    public Guid Id { get; } = Guid.NewGuid();

    /// <summary>The reader of the incoming frames; used by the server's read loop only.</summary>
    internal IpcFrameReader Reader { get; }

    /// <summary>The pipe; used by the server to identify the caller.</summary>
    internal Stream Stream => _stream;

    /// <summary>Signalled when the connection closes; requests that run on it observe it.</summary>
    public CancellationToken Closing => _lifetime.Token;

    /// <summary>Completes when the connection has been released.</summary>
    public Task Closed => _closed.Task;

    /// <summary>True until the connection starts closing.</summary>
    public bool IsOpen => Volatile.Read(ref _closing) == 0;

    /// <summary>The caller as the connection identified it; <see langword="null"/> before the handshake.</summary>
    public ServiceCaller? Caller => Volatile.Read(ref _caller);

    /// <summary>What the caller said about itself in the hello; never trusted for identity.</summary>
    public EngineClientInfo? Client => Volatile.Read(ref _client);

    /// <summary>True once the handshake accepted the caller.</summary>
    public bool IsAccepted => Caller is not null;

    /// <summary>True when the caller said it carries out interactions (sign-in, prompts, host keys).</summary>
    public bool HandlesInteractions => Client?.HandlesInteractions ?? false;

    /// <summary>The number of events waiting to be written.</summary>
    public int QueuedEvents => Volatile.Read(ref _queuedEvents);

    /// <summary>Starts the writer.</summary>
    internal void Start() => _writer = Task.Run(WriteLoopAsync);

    /// <summary>Records the outcome of an accepted handshake.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="client">The caller's description of itself.</param>
    internal void Accept(ServiceCaller caller, EngineClientInfo client)
    {
        Volatile.Write(ref _client, client);
        Volatile.Write(ref _caller, caller);
    }

    /// <summary>Queues a response. Responses are never dropped.</summary>
    /// <param name="envelope">The response.</param>
    internal void SendResponse(IpcEnvelope envelope) => Enqueue(envelope, isEvent: false);

    /// <summary>Queues an event.</summary>
    /// <typeparam name="T">The payload type.</typeparam>
    /// <param name="definition">The event.</param>
    /// <param name="payload">The payload.</param>
    /// <param name="requestId">The running request it reports progress of; 0 for none.</param>
    public void SendEvent<T>(IpcEvent<T> definition, T payload, long requestId = 0)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(payload);
        if (!IsOpen)
        {
            return;
        }

        IpcEnvelope envelope;
        try
        {
            envelope = IpcSerializer.CreateEvent(definition, payload, requestId);
        }
        catch (NotSupportedException exception)
        {
            _logger.LogError(exception, "The event {Event} cannot be written.", definition.Name);
            return;
        }

        Enqueue(envelope, isEvent: true);
    }

    /// <summary>Gives a drive change the next number of this connection's own stream of drive changes.</summary>
    /// <param name="change">The change.</param>
    /// <returns>The change with its number on this connection.</returns>
    internal DriveChange Number(DriveChange change) => change with { Sequence = Interlocked.Increment(ref _driveSequence) };

    /// <summary>Gives a notice the next number of this connection's own stream of notices.</summary>
    /// <param name="notice">The notice.</param>
    /// <returns>The notice with its number on this connection.</returns>
    internal EngineNotice Number(EngineNotice notice) => notice with { Sequence = Interlocked.Increment(ref _noticeSequence) };

    /// <summary>Registers a running request so that a cancellation and the end of the connection reach it.</summary>
    /// <param name="requestId">The request.</param>
    /// <returns>Its cancellation source; the caller disposes it with <see cref="EndRequest"/>.</returns>
    /// <exception cref="InvalidOperationException">A request with that id is running already.</exception>
    internal CancellationTokenSource BeginRequest(long requestId)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        if (!_running.TryAdd(requestId, source))
        {
            source.Dispose();
            throw new InvalidOperationException("A request with this id is running already.");
        }

        return source;
    }

    /// <summary>Forgets a request that has been answered.</summary>
    /// <param name="requestId">The request.</param>
    internal void EndRequest(long requestId)
    {
        if (_running.TryRemove(requestId, out CancellationTokenSource? source))
        {
            source.Dispose();
        }
    }

    /// <summary>Cancels a running request; an unknown id is ignored.</summary>
    /// <param name="requestId">The request.</param>
    internal void CancelRequest(long requestId)
    {
        if (_running.TryGetValue(requestId, out CancellationTokenSource? source))
        {
            try
            {
                source.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Answered meanwhile.
            }
        }
    }

    /// <summary>Reserves the id of the next activity stream (the observer needs it before the engine's subscription exists).</summary>
    /// <returns>The id.</returns>
    internal long ReserveActivityId() => Interlocked.Increment(ref _nextActivityId);

    /// <summary>Keeps an activity stream under an id reserved earlier.</summary>
    /// <param name="id">The id.</param>
    /// <param name="subscription">The engine's subscription.</param>
    /// <returns>False when the connection closed meanwhile; the subscription has then been released.</returns>
    internal async ValueTask<bool> AddActivityAsync(long id, IAsyncDisposable subscription)
    {
        _activity[id] = subscription;
        if (IsOpen)
        {
            return true;
        }

        if (_activity.TryRemove(id, out IAsyncDisposable? late))
        {
            await late.DisposeAsync().ConfigureAwait(false);
        }

        return false;
    }

    /// <summary>Ends an activity stream of this connection.</summary>
    /// <param name="id">The stream.</param>
    /// <returns>A task that completes when the engine's subscription was released.</returns>
    internal async ValueTask RemoveActivityAsync(long id)
    {
        if (_activity.TryRemove(id, out IAsyncDisposable? subscription))
        {
            await subscription.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Closes the connection: optionally announces why, writes what is queued (briefly), releases everything.</summary>
    /// <param name="closing">The last event, <see cref="ServiceEvents.Closing"/>; <see langword="null"/> to close without one.</param>
    /// <param name="discardQueued">True to drop what is queued (a caller that does not read).</param>
    /// <param name="reason">The reason for the log.</param>
    /// <returns>A task that completes when the connection is released.</returns>
    public async Task CloseAsync(ChannelClosing? closing, bool discardQueued, string reason)
    {
        if (Interlocked.Exchange(ref _closing, 1) != 0)
        {
            await _closed.Task.ConfigureAwait(false);
            return;
        }

        _logger.LogDebug("Service connection {Connection} closes: {Reason}.", Id, reason);
        try
        {
            if (closing is not null && !discardQueued)
            {
                _outbound.Writer.TryWrite(new Outbound(IpcSerializer.CreateEvent(ServiceEvents.Closing, closing), IsEvent: false));
            }

            _outbound.Writer.TryComplete();
            if (discardQueued)
            {
                await _lifetime.CancelAsync().ConfigureAwait(false);
            }

            try
            {
                await _writer.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _logger.LogDebug("Service connection {Connection}: the last frames were not taken within 2 seconds.", Id);
            }

            await _lifetime.CancelAsync().ConfigureAwait(false);
            foreach (KeyValuePair<long, IAsyncDisposable> entry in _activity.ToArray())
            {
                if (_activity.TryRemove(entry.Key, out IAsyncDisposable? subscription))
                {
                    try
                    {
                        await subscription.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        _logger.LogWarning(exception, "An activity stream of a service connection could not be released.");
                    }
                }
            }

            try
            {
                await _stream.DisposeAsync().ConfigureAwait(false);
            }
            catch (IOException)
            {
                // The pipe is broken already.
            }
        }
        finally
        {
            _closed.TrySetResult();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await CloseAsync(null, discardQueued: true, "disposed").ConfigureAwait(false);
        _lifetime.Dispose();
    }

    private void Enqueue(IpcEnvelope envelope, bool isEvent)
    {
        if (!IsOpen)
        {
            return;
        }

        if (isEvent && Interlocked.Increment(ref _queuedEvents) > _maxQueuedEvents)
        {
            Interlocked.Decrement(ref _queuedEvents);
            _logger.LogWarning("Service connection {Connection} does not read its events; it is closed.", Id);
            _ = CloseAsync(new ChannelClosing(ChannelCloseReason.ClientTooSlow), discardQueued: true, "too slow");
            return;
        }

        if (!_outbound.Writer.TryWrite(new Outbound(envelope, isEvent)) && isEvent)
        {
            Interlocked.Decrement(ref _queuedEvents);
        }
    }

    private async Task WriteLoopAsync()
    {
        try
        {
            await foreach (Outbound item in _outbound.Reader.ReadAllAsync(_lifetime.Token).ConfigureAwait(false))
            {
                if (item.IsEvent)
                {
                    Interlocked.Decrement(ref _queuedEvents);
                }

                byte[] frame;
                try
                {
                    frame = IpcFrameWriter.Encode(item.Envelope, IpcProtocol.MaxFrameBytes);
                }
                catch (IpcFrameTooLargeException exception)
                {
                    _logger.LogError(exception, "A frame for service connection {Connection} exceeds the frame limit and was not sent.", Id);
                    if (item.Envelope.Kind == IpcMessageKind.Response)
                    {
                        frame = IpcFrameWriter.Encode(
                            IpcEnvelope.Failure(item.Envelope.Id, item.Envelope.Method, IpcError.Create(IpcErrorCode.Internal, "The answer is too large.")),
                            IpcProtocol.MaxFrameBytes);
                    }
                    else
                    {
                        continue;
                    }
                }

                try
                {
                    await _stream.WriteAsync(frame, _lifetime.Token).ConfigureAwait(false);
                    await _stream.FlushAsync(_lifetime.Token).ConfigureAwait(false);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(frame);
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            // Closing.
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            _logger.LogDebug("Service connection {Connection}: the pipe broke while writing.", Id);
            _ = CloseAsync(null, discardQueued: true, "write failed");
        }
    }

    private readonly record struct Outbound(IpcEnvelope Envelope, bool IsEvent);
}
