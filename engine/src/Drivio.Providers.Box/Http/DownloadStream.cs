namespace Drivio.Providers.Box.Http;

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
        byte[] rented = System.Buffers.ArrayPool<byte>.Shared.Rent(buffer.Length);
        try
        {
            int read = ReadAsync(rented.AsMemory(0, buffer.Length), CancellationToken.None).AsTask().GetAwaiter().GetResult();
            rented.AsSpan(0, read).CopyTo(buffer);
            return read;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(rented);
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
