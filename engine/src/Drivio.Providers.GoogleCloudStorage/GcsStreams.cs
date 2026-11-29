using System.Net;
using Drivio.Core.Storage;

namespace Drivio.Providers.GoogleCloudStorage;

/// <summary>
/// Forwards cumulative byte counts to a caller's progress sink at most every
/// <see cref="GcsConstants.ProgressInterval"/>, always including the final count. The reported value never
/// goes back: bytes sent again after an interruption are not counted twice.
/// </summary>
internal sealed class ProgressThrottle
{
    private readonly IProgress<long>? _sink;
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();
    private long _reported = -1;
    private long _current;
    private long _lastTimestamp;

    public ProgressThrottle(IProgress<long>? sink, TimeProvider clock)
    {
        _sink = sink;
        _clock = clock;
    }

    /// <summary>Raises the running total to <paramref name="total"/> (a lower value is ignored) and reports when due.</summary>
    public void Reach(long total)
    {
        if (_sink is null)
        {
            return;
        }

        long report;
        lock (_gate)
        {
            if (total <= _current)
            {
                return;
            }

            _current = total;
            long now = _clock.GetTimestamp();
            if (_reported >= 0 && _clock.GetElapsedTime(_lastTimestamp, now) < GcsConstants.ProgressInterval)
            {
                return;
            }

            _lastTimestamp = now;
            _reported = _current;
            report = _current;
        }

        _sink.Report(report);
    }

    /// <summary>Reports the final total when it was not reported yet.</summary>
    public void Flush()
    {
        if (_sink is null)
        {
            return;
        }

        long report;
        lock (_gate)
        {
            if (_reported == _current)
            {
                return;
            }

            _reported = _current;
            report = _current;
        }

        _sink.Report(report);
    }
}

/// <summary>
/// A request body over a slice of a buffer that reports progress while it is written. It can be sent any
/// number of times (the request is marked resendable).
/// </summary>
internal sealed class BufferContent : HttpContent
{
    private const int WriteSlice = 64 * 1024;
    private readonly ReadOnlyMemory<byte> _data;
    private readonly Action<long>? _progress;

    /// <summary>Creates the body.</summary>
    /// <param name="data">The bytes.</param>
    /// <param name="progress">Receives the number of bytes of this body written so far; may be <c>null</c>.</param>
    public BufferContent(ReadOnlyMemory<byte> data, Action<long>? progress)
    {
        _data = data;
        _progress = progress;
        Headers.ContentLength = data.Length;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        int written = 0;
        while (written < _data.Length)
        {
            int count = Math.Min(WriteSlice, _data.Length - written);
            await stream.WriteAsync(_data.Slice(written, count), cancellationToken).ConfigureAwait(false);
            written += count;
            _progress?.Invoke(written);
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _data.Length;
        return true;
    }
}

/// <summary>
/// A request body of exactly <c>length</c> bytes read from a caller's stream, fed through a checksum and a
/// progress callback. A source that ends early fails the request instead of sending a short body.
/// </summary>
internal sealed class StreamSliceContent : HttpContent
{
    private const int BufferSize = 128 * 1024;
    private readonly Stream _source;
    private readonly long _length;
    private readonly Action<ReadOnlySpan<byte>, long>? _observer;

    /// <summary>Creates the body.</summary>
    /// <param name="source">The stream, positioned at the first byte to send.</param>
    /// <param name="length">The number of bytes to send.</param>
    /// <param name="observer">Receives every slice and its offset within the body; may be <c>null</c>.</param>
    public StreamSliceContent(Stream source, long length, Action<ReadOnlySpan<byte>, long>? observer)
    {
        _source = source;
        _length = length;
        _observer = observer;
        Headers.ContentLength = length;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[(int)Math.Min(BufferSize, Math.Max(1, _length))];
        long sent = 0;
        while (sent < _length)
        {
            int wanted = (int)Math.Min(buffer.Length, _length - sent);
            int read = await _source.ReadAsync(buffer.AsMemory(0, wanted), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new IOException($"The content ended after {sent} of {_length} bytes.");
            }

            _observer?.Invoke(buffer.AsSpan(0, read), sent);
            await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            sent += read;
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _length;
        return true;
    }
}

/// <summary>
/// The stream <see cref="IStorageProvider.OpenReadAsync"/> returns: the body of a media download, cut to the
/// requested range (also when the service ignored the range and sent the whole object), with failures
/// reported as <see cref="StorageException"/> or <see cref="IOException"/>. Disposing it releases the connection.
/// </summary>
internal sealed class GcsDownloadStream : Stream
{
    private readonly HttpResponseMessage _response;
    private readonly Stream _body;
    private long _skip;
    private long? _remaining;
    private long _position;
    private int _disposed;

    /// <summary>Creates the stream.</summary>
    /// <param name="response">The answer; owned by the stream.</param>
    /// <param name="body">The answer's body stream.</param>
    /// <param name="skip">Bytes at the start of the body that are not part of the requested range.</param>
    /// <param name="length">Bytes to deliver at most; <c>null</c> to the end of the body.</param>
    public GcsDownloadStream(HttpResponseMessage response, Stream body, long skip, long? length)
    {
        _response = response;
        _body = body;
        _skip = skip;
        _remaining = length;
    }

    public override bool CanRead => _disposed == 0;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.Length == 0 || _remaining == 0)
        {
            return 0;
        }

        try
        {
            while (_skip > 0)
            {
                byte[] scratch = new byte[(int)Math.Min(64 * 1024, _skip)];
                int skipped = await _body.ReadAsync(scratch, cancellationToken).ConfigureAwait(false);
                if (skipped == 0)
                {
                    _remaining = 0;
                    return 0;
                }

                _skip -= skipped;
            }

            Memory<byte> target = _remaining is { } left && left < buffer.Length ? buffer[..(int)left] : buffer;
            int read = await _body.ReadAsync(target, cancellationToken).ConfigureAwait(false);
            _position += read;
            if (_remaining is not null)
            {
                _remaining -= read;
            }

            return read;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException exception)
        {
            throw StorageException.From(exception, "Reading an object");
        }
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _body.Dispose();
            _response.Dispose();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            await _body.DisposeAsync().ConfigureAwait(false);
            _response.Dispose();
        }

        await base.DisposeAsync().ConfigureAwait(false);
    }
}
