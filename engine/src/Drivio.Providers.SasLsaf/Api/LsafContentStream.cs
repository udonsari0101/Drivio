using Drivio.Core.Storage;

namespace Drivio.Providers.SasLsaf.Api;

/// <summary>
/// The body of a content download: forward-only, read-only, owning its response. Every read is limited by the
/// drive's inactivity time; a server that ignored the requested range is read by skipping the bytes before
/// the offset, and at most the requested length is returned.
/// </summary>
internal sealed class LsafContentStream : Stream
{
    private readonly HttpResponseMessage _response;
    private readonly Stream _body;
    private readonly TimeSpan _timeout;
    private long _skip;
    private long? _remaining;
    private int _disposed;

    public LsafContentStream(HttpResponseMessage response, Stream body, TimeSpan timeout, long skip, long? limit)
    {
        _response = response;
        _body = body;
        _timeout = timeout;
        _skip = skip;
        _remaining = limit;
    }

    public override bool CanRead => Volatile.Read(ref _disposed) == 0;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <summary>Synchronous reads go straight to the body (no time limit): callers that want one read asynchronously.</summary>
    public override int Read(byte[] buffer, int offset, int count)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
        Span<byte> span = buffer.AsSpan(offset, count);
        if (span.Length == 0 || _remaining == 0)
        {
            return 0;
        }

        try
        {
            while (_skip > 0)
            {
                int skipped = _body.Read(span[..(int)Math.Min(span.Length, _skip)]);
                if (skipped == 0)
                {
                    _remaining = 0;
                    return 0;
                }

                _skip -= skipped;
            }

            Span<byte> target = _remaining is { } left && left < span.Length ? span[..(int)left] : span;
            int read = _body.Read(target);
            if (_remaining is not null)
            {
                _remaining -= read;
            }

            return read;
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException)
        {
            throw StorageException.Offline("the download of a version broke off", exception);
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.Length == 0 || _remaining == 0)
        {
            return 0;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        try
        {
            while (_skip > 0)
            {
                Memory<byte> scratch = buffer[..(int)Math.Min(buffer.Length, _skip)];
                int skipped = await _body.ReadAsync(scratch, timeout.Token).ConfigureAwait(false);
                if (skipped == 0)
                {
                    _remaining = 0;
                    return 0;
                }

                _skip -= skipped;
                timeout.CancelAfter(_timeout);
            }

            Memory<byte> target = _remaining is { } left && left < buffer.Length ? buffer[..(int)left] : buffer;
            int read = await _body.ReadAsync(target, timeout.Token).ConfigureAwait(false);
            if (_remaining is not null)
            {
                _remaining -= read;
            }

            return read;
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw StorageException.Timeout("reading a version", exception);
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException && !cancellationToken.IsCancellationRequested)
        {
            throw StorageException.Offline("the download of a version broke off", exception);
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
}
