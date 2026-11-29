namespace Drivio.Providers.Dropbox.Api;

/// <summary>
/// The body of a download as a forward-only stream that owns the response. When the service sent the whole
/// content although a range was asked for, the bytes before the range are skipped and the stream ends after
/// the range; otherwise the stream ends after the requested length at the latest.
/// </summary>
internal sealed class DownloadStream : Stream
{
    private readonly DropboxDownload _download;
    private readonly Stream _inner;
    private long _skip;
    private long? _remaining;
    private int _disposed;

    /// <summary>Wraps a body.</summary>
    /// <param name="download">The download that owns the response; disposed with the stream.</param>
    /// <param name="inner">The body stream.</param>
    /// <param name="skip">Bytes to drop first.</param>
    /// <param name="length">Bytes to deliver at most; <c>null</c> for all.</param>
    public DownloadStream(DropboxDownload download, Stream inner, long skip, long? length)
    {
        _download = download;
        _inner = inner;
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
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.IsEmpty || _remaining == 0)
        {
            return 0;
        }

        if (_skip > 0)
        {
            byte[] discard = new byte[(int)Math.Min(81920, _skip)];
            while (_skip > 0)
            {
                int dropped = await _inner.ReadAsync(discard.AsMemory(0, (int)Math.Min(discard.Length, _skip)), cancellationToken).ConfigureAwait(false);
                if (dropped == 0)
                {
                    _remaining = 0;
                    return 0;
                }

                _skip -= dropped;
            }
        }

        Memory<byte> target = _remaining is { } left && left < buffer.Length ? buffer[..(int)left] : buffer;
        int read = await _inner.ReadAsync(target, cancellationToken).ConfigureAwait(false);
        if (_remaining is not null)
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
            _inner.Dispose();
            _download.Dispose();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
            _download.Dispose();
        }

        await base.DisposeAsync().ConfigureAwait(false);
    }
}
