using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Drivio.Ipc;
using Drivio.Ipc.Transport;
using Drivio.Shell.Dispatch;

namespace Drivio.Shell.Pipes;

/// <summary>
/// One connection of a drive's shell pipe: reads requests and cancellations, serves the requests
/// concurrently, and writes progress events and responses one frame at a time in the order they were
/// produced. Closing the pipe from the other end cancels every running request of the connection.
/// </summary>
internal sealed class ShellConnection
{
    private readonly NamedPipeServerStream _pipe;
    private readonly IShellDrive _drive;
    private readonly ShellChannelOptions _options;
    private readonly ILogger _logger;
    private readonly CancellationToken _serverStopping;
    private readonly Channel<byte[]> _outbound = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<long, CancellationTokenSource> _running = new();
    private readonly CancellationTokenSource _closed = new();
    private int _active;

    /// <summary>How long a closing connection waits for the frames still queued to be written: 2 seconds.</summary>
    private static readonly TimeSpan WriterDrainLimit = TimeSpan.FromSeconds(2);

    public ShellConnection(NamedPipeServerStream pipe, IShellDrive drive, ShellChannelOptions options, ILogger logger, CancellationToken serverStopping)
    {
        _pipe = pipe;
        _drive = drive;
        _options = options;
        _logger = logger;
        _serverStopping = serverStopping;
    }

    /// <summary>The number of requests being served now.</summary>
    public int ActiveRequests => Volatile.Read(ref _active);

    /// <summary>Serves the connection until the client closes it, a frame breaks the rules, or the server stops.</summary>
    /// <returns>A task that completes when the connection is closed and every request of it has ended.</returns>
    public async Task RunAsync()
    {
        Task writer = Task.Run(WriteLoopAsync);
        var requests = new List<Task>();
        try
        {
            var reader = new IpcFrameReader(_pipe, IpcProtocol.MaxShellFrameBytes);
            while (true)
            {
                IpcFrameReadResult read;
                try
                {
                    read = await reader.ReadAsync(_closed.Token).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException)
                {
                    break;
                }

                if (read.Status != IpcFrameReadStatus.Frame || read.Envelope is not { } envelope)
                {
                    if (read.Status != IpcFrameReadStatus.EndOfStream)
                    {
                        ShellLog.FrameRejected(_logger, _drive.DriveId, read.Status.ToString(), read.BodyLength);
                    }

                    break;
                }

                if (envelope.Validate() != IpcEnvelopeProblem.None)
                {
                    if (envelope.Kind == IpcMessageKind.Request && envelope.Id > 0)
                    {
                        Send(IpcEnvelope.Failure(envelope.Id, envelope.Method, IpcError.Create(IpcErrorCode.MalformedEnvelope, "The envelope breaks the rules of its kind.")));
                    }

                    break;
                }

                if (envelope.Kind == IpcMessageKind.Cancel)
                {
                    if (_running.TryGetValue(envelope.Id, out CancellationTokenSource? cancel))
                    {
                        CancelQuietly(cancel);
                    }

                    continue;
                }

                if (envelope.Kind != IpcMessageKind.Request)
                {
                    break;
                }

                requests.RemoveAll(task => task.IsCompleted);
                requests.Add(ServeAsync(envelope));
            }
        }
        finally
        {
            // A closed pipe is a cancellation of everything still running on it.
            foreach (CancellationTokenSource running in _running.Values)
            {
                CancelQuietly(running);
            }

            await Task.WhenAll(requests).ConfigureAwait(false);
            _outbound.Writer.TryComplete();
            try
            {
                // The answers already queued go out, unless the client stopped reading.
                await writer.WaitAsync(WriterDrainLimit).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                ShellLog.WriterStalled(_logger, _drive.DriveId);
            }

            await _pipe.DisposeAsync().ConfigureAwait(false);
            await writer.ConfigureAwait(false);
            _closed.Dispose();
        }
    }

    /// <summary>Closes the connection: the read loop ends and running requests are cancelled.</summary>
    public void Abort() => CancelQuietly(_closed);

    private async Task ServeAsync(IpcEnvelope request)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_serverStopping);
        if (!_running.TryAdd(request.Id, cancel))
        {
            Send(IpcEnvelope.Failure(request.Id, request.Method, IpcError.Create(IpcErrorCode.InvalidPayload, "The request id is already in use on this connection.")));
            return;
        }

        Interlocked.Increment(ref _active);
        try
        {
            await Task.Yield();
            IpcMethod? method = ShellMethods.Find(request.Method);
            ShellProgressSink? progress = method?.Progress is not null
                ? new ShellProgressSink(request.Id, Send, _options.TimeProvider)
                : null;
            var call = new ShellCall(_drive, request.Id, progress);
            ShellAnswer answer = await ShellDispatcher.DispatchAsync(call, request, _logger, cancel.Token).ConfigureAwait(false);
            progress?.Close();
            Send(answer.Response);
            ShellLog.RequestServed(_logger, _drive.DriveId, request.Method ?? string.Empty, answer.ProcessId, answer.Response.Error?.Code.ToString() ?? "ok");
            Observe(new ShellRequestRecord(_drive.DriveId, request.Id, request.Method ?? string.Empty, answer.ProcessId, answer.SessionId, answer.Response.Error?.Code, progress?.Sent ?? 0));
        }
        finally
        {
            _running.TryRemove(request.Id, out _);
            Interlocked.Decrement(ref _active);
        }
    }

    private void Observe(ShellRequestRecord record)
    {
        try
        {
            _options.RequestObserved?.Invoke(record);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ShellLog.ObserverFailed(_logger, exception);
        }
    }

    private void Send(IpcEnvelope envelope)
    {
        byte[] frame;
        try
        {
            frame = IpcFrameWriter.Encode(envelope, IpcProtocol.MaxShellFrameBytes);
        }
        catch (IpcFrameTooLargeException)
        {
            if (envelope.Kind != IpcMessageKind.Response)
            {
                return;
            }

            frame = IpcFrameWriter.Encode(
                IpcEnvelope.Failure(envelope.Id, envelope.Method, IpcError.Create(IpcErrorCode.NotSupported, "The answer is larger than a frame of the shell channel.")),
                IpcProtocol.MaxShellFrameBytes);
        }

        _outbound.Writer.TryWrite(frame);
    }

    private async Task WriteLoopAsync()
    {
        try
        {
            await foreach (byte[] frame in _outbound.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
            {
                await _pipe.WriteAsync(frame, CancellationToken.None).ConfigureAwait(false);
                await _pipe.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The client went away; the read loop sees it too and ends the connection.
            CancelQuietly(_closed);
            while (_outbound.Reader.TryRead(out _))
            {
            }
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
            // Already finished.
        }
    }
}
