using System.Buffers;
using System.Net;
using Drivio.Core.Storage;

namespace Drivio.Providers.SugarSync.Http;

/// <summary>
/// The drive's request time limit for uploads: the limit counts from the last progress (a written block of
/// the body) instead of from the start of the request, so that a slow but moving upload is never cut off
/// while a stalled one is.
/// </summary>
internal sealed class TransferWatchdog : IDisposable
{
    private readonly CancellationTokenSource _source;
    private readonly TimeSpan _timeout;
    private int _disposed;

    /// <summary>Creates the watchdog and arms it.</summary>
    /// <param name="timeout">The longest time without progress; <see cref="Timeout.InfiniteTimeSpan"/> or zero for none.</param>
    /// <param name="clock">The clock the limit runs on.</param>
    public TransferWatchdog(TimeSpan timeout, TimeProvider clock)
    {
        _timeout = timeout > TimeSpan.Zero ? timeout : Timeout.InfiniteTimeSpan;
        _source = new CancellationTokenSource(Timeout.InfiniteTimeSpan, clock);
        Touch();
    }

    /// <summary>Cancelled when the limit passed without progress.</summary>
    public CancellationToken Token => _source.Token;

    /// <summary>Whether the limit passed.</summary>
    public bool Fired => _source.IsCancellationRequested;

    /// <summary>Records progress: the limit starts again.</summary>
    public void Touch()
    {
        if (_timeout == Timeout.InfiniteTimeSpan || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            _source.CancelAfter(_timeout);
        }
        catch (ObjectDisposedException)
        {
            // The transfer ended while a progress callback was still running.
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _source.Dispose();
        }
    }
}

/// <summary>
/// The body of one attempt of a data upload: exactly <c>length</c> bytes from the caller's stream (or everything
/// to its end when the length is unknown, sent chunked), with cumulative progress and a time-limit heartbeat per
/// block. Each attempt gets a body of its own; the stream is put back to the start between attempts by the caller.
/// </summary>
internal sealed class UploadContent : HttpContent
{
    private readonly Stream _source;
    private readonly long? _length;
    private readonly ProgressThrottle? _progress;
    private TransferWatchdog? _watchdog;
    private long _sent;

    /// <summary>Creates the body.</summary>
    /// <param name="source">The bytes; read from its current position.</param>
    /// <param name="length">Exactly this many bytes are sent; <c>null</c> sends everything to the end of the stream.</param>
    /// <param name="progress">Receives the cumulative number of bytes sent; may be <c>null</c>.</param>
    public UploadContent(Stream source, long? length, ProgressThrottle? progress)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), "The length is negative.");
        }

        _source = source;
        _length = length;
        _progress = progress;
        Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
    }

    /// <summary>The number of bytes sent so far.</summary>
    public long Sent => Volatile.Read(ref _sent);

    /// <summary>The watchdog told about every block written.</summary>
    public void Attach(TransferWatchdog? watchdog) => Volatile.Write(ref _watchdog, watchdog);

    /// <inheritdoc />
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    /// <inheritdoc />
    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(SugarSyncConstants.CopyBufferSize);
        try
        {
            long sent = 0;
            _progress?.Report(0, force: true);
            while (_length is not { } total || sent < total)
            {
                int wanted = _length is { } limit ? (int)Math.Min(buffer.Length, limit - sent) : buffer.Length;
                int read = await _source.ReadAsync(buffer.AsMemory(0, wanted), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    if (_length is null)
                    {
                        break;
                    }

                    throw new StorageException(
                        StorageErrorKind.Conflict,
                        $"The content ended after {sent} of {_length} bytes; it changed while it was being uploaded.");
                }

                await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                sent += read;
                Volatile.Write(ref _sent, sent);
                Volatile.Read(ref _watchdog)?.Touch();
                _progress?.Report(sent, force: _length == sent);
            }

            if (_length is null)
            {
                _progress?.Report(sent, force: true);
            }

            Volatile.Read(ref _watchdog)?.Touch();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <inheritdoc />
    protected override bool TryComputeLength(out long length)
    {
        length = _length ?? 0;
        return _length is not null;
    }
}

/// <summary>Passes cumulative progress on at most a few times per second, always the first and the last value.</summary>
internal sealed class ProgressThrottle
{
    private readonly IProgress<long> _target;
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();
    private long _lastTicks = long.MinValue;
    private long _lastValue = -1;

    public ProgressThrottle(IProgress<long> target, TimeProvider clock)
    {
        _target = target;
        _clock = clock;
    }

    /// <summary>
    /// Reports <paramref name="value"/> when enough time passed since the last report, or when forced. Values
    /// below the last report (a body sent a second time) are not reported, so that progress never goes back.
    /// </summary>
    public void Report(long value, bool force = false)
    {
        lock (_gate)
        {
            long now = _clock.GetTimestamp();
            if (value < _lastValue || (value == _lastValue && _lastValue >= 0)
                || (!force && _lastTicks != long.MinValue && _clock.GetElapsedTime(_lastTicks, now) < SugarSyncConstants.ProgressInterval))
            {
                return;
            }

            _lastTicks = now;
            _lastValue = value;
        }

        _target.Report(value);
    }
}

/// <summary>
/// The forward-only stream of a download: the response body, limited to the requested length, with bytes
/// before the requested offset skipped when the server ignored the range. Disposing it releases the response
/// and with it the connection.
/// </summary>
internal sealed class DownloadStream : Stream
{
    private readonly HttpResponseMessage? _response;
    private readonly Stream _inner;
    private long _skip;
    private long? _remaining;
    private int _disposed;

    /// <summary>Wraps a response body.</summary>
    /// <param name="response">The response; disposed with the stream. <c>null</c> for an empty stream.</param>
    /// <param name="inner">The body stream.</param>
    /// <param name="skip">Bytes to drop first (a server that sent the whole file instead of the range).</param>
    /// <param name="length">Bytes to deliver after the skipped ones; <c>null</c> for everything.</param>
    public DownloadStream(HttpResponseMessage? response, Stream inner, long skip, long? length)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _response = response;
        _inner = inner;
        _skip = skip;
        _remaining = length;
    }

    /// <summary>A stream without bytes.</summary>
    public static DownloadStream Empty() => new(null, Stream.Null, 0, 0);

    /// <inheritdoc />
    public override bool CanRead => Volatile.Read(ref _disposed) == 0;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override bool CanWrite => false;

    /// <inheritdoc />
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc />
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <inheritdoc />
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.IsEmpty || _remaining == 0)
        {
            return 0;
        }

        while (_skip > 0)
        {
            int toSkip = (int)Math.Min(buffer.Length, _skip);
            int skipped = await _inner.ReadAsync(buffer[..toSkip], cancellationToken).ConfigureAwait(false);
            if (skipped == 0)
            {
                _remaining = 0;
                return 0;
            }

            _skip -= skipped;
        }

        int wanted = _remaining is { } remaining ? (int)Math.Min(buffer.Length, remaining) : buffer.Length;
        int read = await _inner.ReadAsync(buffer[..wanted], cancellationToken).ConfigureAwait(false);
        if (_remaining is not null)
        {
            _remaining -= read;
        }

        return read;
    }

    /// <inheritdoc />
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    /// <inheritdoc />
    public override int Read(Span<byte> buffer)
    {
        byte[] rented = ArrayPool<byte>.Shared.Rent(buffer.Length);
        try
        {
            int read = ReadAsync(rented.AsMemory(0, buffer.Length), CancellationToken.None).AsTask().GetAwaiter().GetResult();
            rented.AsSpan(0, read).CopyTo(buffer);
            return read;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <inheritdoc />
    public override void Flush()
    {
    }

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _inner.Dispose();
            _response?.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
            _response?.Dispose();
        }

        await base.DisposeAsync().ConfigureAwait(false);
    }
}
