namespace Drivio.Providers.YandexDisk.Http;

/// <summary>
/// The forward-only stream of a ranged read: skips the bytes before the requested offset when the server sent
/// more than was asked for, ends after the requested length, and releases the response when disposed.
/// </summary>
/// <remarks>
/// The body below comes from the provider's HTTP pipeline, which already limits the time of each read and
/// turns transport failures into <see cref="Drivio.Core.Storage.StorageException"/>s.
/// </remarks>
internal sealed class RangeReadStream : Stream
{
    private readonly HttpResponseMessage _response;
    private readonly Stream _body;
    private long _skip;
    private long? _remaining;
    private int _disposed;

    /// <summary>Creates the stream.</summary>
    /// <param name="response">The response; disposed with the stream.</param>
    /// <param name="body">The response's body.</param>
    /// <param name="skip">Bytes to drop at the start.</param>
    /// <param name="length">Bytes to deliver after them; <c>null</c> for all.</param>
    public RangeReadStream(HttpResponseMessage response, Stream body, long skip, long? length)
    {
        _response = response;
        _body = body;
        _skip = skip;
        _remaining = length;
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (buffer.IsEmpty || _remaining == 0)
        {
            return 0;
        }

        if (_skip > 0)
        {
            byte[] scratch = new byte[(int)Math.Min(81920, _skip)];
            while (_skip > 0)
            {
                int dropped = await _body.ReadAsync(scratch.AsMemory(0, (int)Math.Min(scratch.Length, _skip)), cancellationToken).ConfigureAwait(false);
                if (dropped == 0)
                {
                    // The file is shorter than the offset: an empty read, as the contract says.
                    _remaining = 0;
                    return 0;
                }

                _skip -= dropped;
            }
        }

        Memory<byte> target = _remaining is { } left && left < buffer.Length ? buffer[..(int)left] : buffer;
        int read = await _body.ReadAsync(target, cancellationToken).ConfigureAwait(false);
        if (read == 0)
        {
            _remaining = 0;
        }
        else if (_remaining is not null)
        {
            _remaining -= read;
        }

        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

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
