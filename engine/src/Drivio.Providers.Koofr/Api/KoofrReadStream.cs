namespace Drivio.Providers.Koofr.Api;

/// <summary>
/// The forward-only stream of a download: delivers at most the requested number of bytes of a response body
/// and releases the response (and with it the pooled connection) when disposed.
/// </summary>
/// <remarks>
/// Failures while reading come from the HTTP pipeline already classified (time without progress, dropped
/// connection). A body that ends before the requested length simply ends the stream: the file was shorter.
/// </remarks>
internal sealed class KoofrReadStream : Stream
{
    private readonly HttpResponseMessage _response;
    private readonly Stream _inner;
    private long? _remaining;
    private int _disposed;

    /// <summary>Wraps a response body.</summary>
    /// <param name="response">The response; owned by the stream from now on.</param>
    /// <param name="inner">The response's body stream.</param>
    /// <param name="length">How many bytes to deliver at most; <c>null</c> for all.</param>
    public KoofrReadStream(HttpResponseMessage response, Stream inner, long? length)
    {
        _response = response;
        _inner = inner;
        _remaining = length;
    }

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

    /// <summary>Reads and discards <paramref name="count"/> bytes, for a server that ignored the requested range.</summary>
    /// <param name="stream">The body to skip in.</param>
    /// <param name="count">Bytes to skip.</param>
    /// <param name="cancellationToken">Cancels skipping.</param>
    /// <returns>Whether the body had that many bytes.</returns>
    public static async Task<bool> SkipAsync(Stream stream, long count, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[81920];
        while (count > 0)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, count)), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }

            count -= read;
        }

        return true;
    }

    /// <inheritdoc />
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.IsEmpty)
        {
            return 0;
        }

        if (_remaining is { } remaining)
        {
            if (remaining <= 0)
            {
                return 0;
            }

            if (buffer.Length > remaining)
            {
                buffer = buffer[..(int)remaining];
            }
        }

        int read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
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
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_remaining is { } remaining)
        {
            if (remaining <= 0)
            {
                return 0;
            }

            if (buffer.Length > remaining)
            {
                buffer = buffer[..(int)remaining];
            }
        }

        int read = _inner.Read(buffer);
        if (_remaining is not null)
        {
            _remaining -= read;
        }

        return read;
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
            _response.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
            _response.Dispose();
        }

        await base.DisposeAsync().ConfigureAwait(false);
    }
}
