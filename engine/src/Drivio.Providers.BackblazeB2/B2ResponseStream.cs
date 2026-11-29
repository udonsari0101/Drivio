using System.Buffers;

namespace Drivio.Providers.BackblazeB2;

/// <summary>Owns one download response, including the body and any prefix a server returned before the range.</summary>
internal sealed class B2ResponseStream : Stream
{
    private readonly HttpResponseMessage _response;
    private readonly Stream _body;
    private long _skip;
    private long? _remaining;

    public B2ResponseStream(HttpResponseMessage response, Stream body, long skip, long? length)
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
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_skip > 0)
        {
            byte[] discard = ArrayPool<byte>.Shared.Rent(8192);
            try
            {
                while (_skip > 0)
                {
                    int count = await _body.ReadAsync(discard.AsMemory(0, (int)Math.Min(discard.Length, _skip)), cancellationToken)
                        .ConfigureAwait(false);
                    if (count == 0)
                    {
                        return 0;
                    }

                    _skip -= count;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(discard);
            }
        }

        int wanted = _remaining is { } left ? (int)Math.Min(buffer.Length, left) : buffer.Length;
        if (wanted == 0)
        {
            return 0;
        }

        int read = await _body.ReadAsync(buffer[..wanted], cancellationToken).ConfigureAwait(false);
        if (_remaining is not null)
        {
            _remaining -= read;
        }

        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Use asynchronous reads.");

    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _body.Dispose();
            _response.Dispose();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await _body.DisposeAsync().ConfigureAwait(false);
        _response.Dispose();
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
