using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Ipc;
using Drivio.Ipc.Messages;
using Drivio.Ipc.Transport;

namespace Drivio.Engine.ServiceBridge;

/// <summary>
/// One connection of a per-user engine to the machine-wide service: the frame reader, a serialised writer,
/// request / response correlation, cancellation and time-outs, and an ordered event loop.
/// </summary>
/// <remarks>
/// <para>Requests may run concurrently; their responses arrive in any order. Events (other than progress)
/// are delivered one at a time, in the order the service sent them, on a dedicated loop. Progress events of
/// a running request reach that request's progress sink on the read loop, before its response.</para>
/// <para>A request of a method that carries secrets is written in one frame whose bytes are cleared after the
/// write; nothing of it is logged.</para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed class ServiceChannelClient : IAsyncDisposable
{
    private readonly PipeStream _stream;
    private readonly IpcFrameReader _reader;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ConcurrentDictionary<long, Pending> _pending = new();
    private readonly Channel<IpcEnvelope> _events = Channel.CreateUnbounded<IpcEnvelope>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly TimeSpan _defaultTimeout;
    private Task _readLoop = Task.CompletedTask;
    private Task _eventLoop = Task.CompletedTask;
    private long _nextId;
    private int _closed;

    private ServiceChannelClient(PipeStream stream, TimeProvider time, TimeSpan defaultTimeout, ILogger logger)
    {
        _stream = stream;
        _reader = new IpcFrameReader(stream, IpcProtocol.MaxFrameBytes);
        _time = time;
        _defaultTimeout = defaultTimeout;
        _logger = logger;
    }

    /// <summary>Raised for every event that is not a progress event, one at a time, in arrival order, on the event loop.</summary>
    public event Action<IpcEnvelope>? EventReceived;

    /// <summary>Raised once when the connection ended; the argument is the reason, for the log.</summary>
    public event Action<string>? Closed;

    /// <summary>True until the connection ended.</summary>
    public bool IsOpen => Volatile.Read(ref _closed) == 0;

    /// <summary>Wraps an opened pipe and starts the loops.</summary>
    /// <param name="stream">The connected pipe; the client owns it from now on.</param>
    /// <param name="time">The clock.</param>
    /// <param name="defaultTimeout">The time limit of requests whose method has none of its own.</param>
    /// <param name="logger">The logger.</param>
    /// <returns>The client.</returns>
    public static ServiceChannelClient Start(PipeStream stream, TimeProvider time, TimeSpan defaultTimeout, ILogger logger)
    {
        var client = new ServiceChannelClient(stream, time, defaultTimeout, logger);
        client._readLoop = Task.Run(client.ReadLoopAsync);
        client._eventLoop = Task.Run(client.EventLoopAsync);
        return client;
    }

    /// <summary>Sends a request and waits for its response.</summary>
    /// <typeparam name="TRequest">The request type.</typeparam>
    /// <typeparam name="TResponse">The response type.</typeparam>
    /// <param name="method">The method; one of <see cref="ServiceMethods.All"/> or <see cref="ServiceMethods.Forwarded"/>.</param>
    /// <param name="request">The payload.</param>
    /// <param name="progress">Receives the payloads of the method's progress events; may be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the wait; the service is told to stop working on the request.</param>
    /// <returns>The response payload.</returns>
    /// <exception cref="EngineException">The service answered with an error, the connection is lost, or the time limit passed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    public async ValueTask<TResponse> CallAsync<TRequest, TResponse>(
        IpcMethod<TRequest, TResponse> method, TRequest request, Action<JsonElement>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsOpen)
        {
            throw Unavailable("The connection to the service is closed.");
        }

        long id = Interlocked.Increment(ref _nextId);
        var pending = new Pending(progress);
        _pending[id] = pending;
        try
        {
            IpcEnvelope envelope = IpcEnvelope.Request(id, method.Name, IpcSerializer.ToPayload(IpcChannel.Service, request));
            await WriteAsync(envelope, cancellationToken).ConfigureAwait(false);

            TimeSpan? limit = method.IsLongRunning ? null : method.Timeout ?? _defaultTimeout;
            IpcEnvelope response;
            try
            {
                response = limit is { } timeout
                    ? await pending.Completion.Task.WaitAsync(timeout, _time, cancellationToken).ConfigureAwait(false)
                    : await pending.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                await TrySendCancelAsync(id).ConfigureAwait(false);
                throw new EngineException(EngineError.Create(EngineErrorKind.Timeout, $"The service did not answer {method.Name} in time."));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await TrySendCancelAsync(id).ConfigureAwait(false);
                throw;
            }

            if (response.Error is { } error)
            {
                throw new EngineException(error.ToEngineError());
            }

            try
            {
                return IpcSerializer.FromPayload<TResponse>(IpcChannel.Service, response.Payload!.Value);
            }
            catch (JsonException exception)
            {
                throw new EngineException(EngineError.Create(EngineErrorKind.Internal, $"The service's answer to {method.Name} cannot be read."), exception);
            }
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>Closes the connection.</summary>
    /// <returns>A task that completes when the loops have ended.</returns>
    public async ValueTask DisposeAsync()
    {
        Close("closed by the client");
        try
        {
            await _readLoop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await _eventLoop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("The service connection's loops did not end within 5 seconds.");
        }
    }

    private static EngineException Unavailable(string message) =>
        new(EngineError.Create(EngineErrorKind.EngineUnavailable, message));

    private async Task WriteAsync(IpcEnvelope envelope, CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await IpcFrameWriter.WriteAsync(_stream, envelope, IpcProtocol.MaxFrameBytes, _lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException)
        {
            Close("write failed");
            throw Unavailable("The connection to the service was lost.");
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task TrySendCancelAsync(long id)
    {
        if (!IsOpen)
        {
            return;
        }

        try
        {
            await WriteAsync(IpcEnvelope.Cancel(id), CancellationToken.None).ConfigureAwait(false);
        }
        catch (EngineException)
        {
            // The connection is going away; the request dies with it.
        }
    }

    private async Task ReadLoopAsync()
    {
        string reason = "closed by the service";
        try
        {
            CancellationToken token = _lifetime.Token;
            while (!token.IsCancellationRequested)
            {
                IpcFrameReadResult result = await _reader.ReadAsync(token).ConfigureAwait(false);
                if (result.Status != IpcFrameReadStatus.Frame)
                {
                    reason = result.Status == IpcFrameReadStatus.EndOfStream ? "closed by the service" : "invalid frame: " + result.Status;
                    return;
                }

                IpcEnvelope envelope = result.Envelope!;
                if (envelope.Validate() != IpcEnvelopeProblem.None)
                {
                    reason = "invalid envelope";
                    return;
                }

                switch (envelope.Kind)
                {
                    case IpcMessageKind.Response:
                        if (_pending.TryGetValue(envelope.Id, out Pending? call))
                        {
                            call.Completion.TrySetResult(envelope);
                        }

                        break;
                    case IpcMessageKind.Event when envelope.Id != 0:
                        if (_pending.TryGetValue(envelope.Id, out Pending? running) && running.Progress is { } sink)
                        {
                            try
                            {
                                sink(envelope.Payload!.Value);
                            }
                            catch (Exception exception) when (exception is not OutOfMemoryException)
                            {
                                _logger.LogWarning(exception, "A progress sink of a service request failed.");
                            }
                        }

                        break;
                    case IpcMessageKind.Event:
                        _events.Writer.TryWrite(envelope);
                        break;
                    default:
                        reason = "the service sent a " + envelope.Kind;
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
            Close(reason);
        }
    }

    private async Task EventLoopAsync()
    {
        try
        {
            await foreach (IpcEnvelope envelope in _events.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    EventReceived?.Invoke(envelope);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    _logger.LogError(exception, "A handler of service event {Event} failed.", envelope.Method);
                }
            }
        }
        catch (ChannelClosedException)
        {
            // Closed.
        }
    }

    private void Close(string reason)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        _logger.LogDebug("The service connection ended: {Reason}.", reason);
        try
        {
            _lifetime.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Disposed meanwhile.
        }

        try
        {
            _stream.Dispose();
        }
        catch (IOException)
        {
            // The pipe is broken already.
        }

        EngineException lost = Unavailable("The connection to the service was lost.");
        foreach (KeyValuePair<long, Pending> entry in _pending)
        {
            entry.Value.Completion.TrySetException(lost);
        }

        _events.Writer.TryComplete();
        try
        {
            Closed?.Invoke(reason);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "A handler of the end of the service connection failed.");
        }
    }

    private sealed class Pending(Action<JsonElement>? progress)
    {
        public Action<JsonElement>? Progress { get; } = progress;

        public TaskCompletionSource<IpcEnvelope> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
