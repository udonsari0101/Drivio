using Microsoft.Extensions.Logging;

namespace Drivio.Ipc.Transport;

/// <summary>
/// One duplex frame connection over a stream: a reader for the owner's read loop and a writer loop that
/// drains an <see cref="OutboundQueue"/>, so that frames of many producers go out one at a time, whole and
/// in the order they were queued. Owns the stream.
/// </summary>
internal sealed class FrameConnection : IAsyncDisposable
{
    private readonly Stream _stream;
    private readonly OutboundQueue _queue;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _writerStop = new();
    private readonly TaskCompletionSource _writerDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _started;
    private int _disposed;

    public FrameConnection(Stream stream, int maxFrameBytes, OutboundQueue queue, ILogger logger)
    {
        _stream = stream;
        MaxFrameBytes = maxFrameBytes;
        _queue = queue;
        _logger = logger;
        Reader = new IpcFrameReader(stream, maxFrameBytes);
    }

    /// <summary>The channel's frame limit.</summary>
    public int MaxFrameBytes { get; }

    /// <summary>The reader; used by the owner's single read loop.</summary>
    public IpcFrameReader Reader { get; }

    /// <summary>The queue of frames to write.</summary>
    public OutboundQueue Queue => _queue;

    /// <summary>Completes when the writer loop has ended (queue completed and drained, stream broken, or disposal).</summary>
    public Task WriterCompletion => _writerDone.Task;

    /// <summary>Raised once when a write fails (the peer went away); on the writer loop's thread.</summary>
    public event Action<Exception>? WriteFailed;

    /// <summary>Starts the writer loop. Once.</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        _ = Task.Run(WriteLoopAsync);
    }

    /// <summary>Queues a frame.</summary>
    /// <param name="frame">The frame.</param>
    /// <returns>What became of it.</returns>
    public EnqueueOutcome Send(OutboundFrame frame) => _queue.Enqueue(frame);

    /// <summary>
    /// Completes the queue (optionally after a final frame) and waits until the writer has written what is
    /// left, at most for <paramref name="grace"/>.
    /// </summary>
    /// <param name="finalFrame">The frame to write last; may be <see langword="null"/>.</param>
    /// <param name="discardPending">True to drop queued frames first.</param>
    /// <param name="grace">How long to wait for the writer.</param>
    /// <returns>A task that completes when the writer finished or the grace period passed.</returns>
    public async Task DrainAsync(OutboundFrame? finalFrame, bool discardPending, TimeSpan grace)
    {
        _queue.Complete(finalFrame, discardPending);
        if (Volatile.Read(ref _started) == 0)
        {
            return;
        }

        try
        {
            await _writerDone.Task.WaitAsync(grace).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The receiver does not read; the connection is closed regardless.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _queue.Clear();
        await _writerStop.CancelAsync().ConfigureAwait(false);
        try
        {
            await _stream.DisposeAsync().ConfigureAwait(false);
        }
        catch (IOException exception)
        {
            TransportLog.StreamCloseFailed(_logger, exception);
        }

        if (Volatile.Read(ref _started) != 0)
        {
            try
            {
                await _writerDone.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                TransportLog.WriterDidNotStop(_logger);
            }
        }

        _writerStop.Dispose();
    }

    private async Task WriteLoopAsync()
    {
        try
        {
            CancellationToken token = _writerStop.Token;
            while (await _queue.DequeueAsync(token).ConfigureAwait(false) is { } frame)
            {
                try
                {
                    await _stream.WriteAsync(frame.Bytes, token).ConfigureAwait(false);
                    await _stream.FlushAsync(token).ConfigureAwait(false);
                }
                finally
                {
                    frame.Scrub();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Disposal.
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            _queue.Clear();
            TransportLog.WriteFailed(_logger, exception);
            WriteFailed?.Invoke(exception);
        }
        finally
        {
            _writerDone.TrySetResult();
        }
    }
}

/// <summary>Log messages of the transport.</summary>
internal static partial class TransportLog
{
    [LoggerMessage(EventId = 100, Level = LogLevel.Debug, Message = "Writing to the pipe failed; the connection is closed.")]
    public static partial void WriteFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 101, Level = LogLevel.Debug, Message = "Closing the pipe stream failed.")]
    public static partial void StreamCloseFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 102, Level = LogLevel.Warning, Message = "The pipe writer did not stop within 5 seconds.")]
    public static partial void WriterDidNotStop(ILogger logger);
}
