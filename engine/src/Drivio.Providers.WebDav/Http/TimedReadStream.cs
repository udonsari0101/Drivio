using System.Buffers;
using System.Net.Sockets;
using Drivio.Core.Storage;

namespace Drivio.Providers.WebDav.Http;

/// <summary>
/// A forward-only view of a response body. Every read has its own inactivity limit, so a caller that holds the
/// stream without reading is never cut off while one that waits for bytes is. Can skip a prefix (for servers
/// that ignore Range) and stop after a number of bytes. Owns the response and releases the connection lease
/// when disposed.
/// </summary>
internal sealed class TimedReadStream : Stream
{
    private readonly HttpResponseMessage _response;
    private readonly Stream _body;
    private readonly IDisposable? _lease;
    private readonly TimeSpan _timeout;
    private readonly CancellationToken _boundToken;
    private long _skip;
    private long _remaining;
    private int _disposed;

    /// <param name="response">The response; disposed with the stream.</param>
    /// <param name="body">The response's content stream.</param>
    /// <param name="lease">The connection lease to release on dispose; may be <c>null</c>.</param>
    /// <param name="timeout">Longest wait for one read.</param>
    /// <param name="skip">Bytes to discard before the first byte returned.</param>
    /// <param name="limit">Bytes to return at most; <c>null</c> for all.</param>
    /// <param name="boundToken">Observed by reads that pass no token of their own (XML readers do not).</param>
    public TimedReadStream(HttpResponseMessage response, Stream body, IDisposable? lease, TimeSpan timeout, long skip, long? limit, CancellationToken boundToken = default)
    {
        _response = response;
        _body = body;
        _lease = lease;
        _timeout = timeout;
        _skip = skip;
        _remaining = limit ?? long.MaxValue;
        _boundToken = boundToken;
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

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
        if (buffer.Length == 0 || _remaining <= 0)
        {
            return 0;
        }

        CancellationToken token = cancellationToken.CanBeCanceled ? cancellationToken : _boundToken;
        using var watchdog = new InactivityWatchdog(_timeout, token);
        try
        {
            if (_skip > 0 && !await SkipAsync(watchdog).ConfigureAwait(false))
            {
                _remaining = 0;
                return 0;
            }

            int wanted = (int)Math.Min(buffer.Length, _remaining);
            int read = await _body.ReadAsync(buffer[..wanted], watchdog.Token).ConfigureAwait(false);
            _remaining = read == 0 ? 0 : _remaining - read;
            return read;
        }
        catch (OperationCanceledException exception) when (watchdog.Expired)
        {
            throw StorageException.Timeout("Reading the response", exception);
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException or SocketException && !token.IsCancellationRequested)
        {
            throw StorageException.Offline("the transfer broke", exception);
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
        if (buffer.Length == 0 || _remaining <= 0)
        {
            return 0;
        }

        try
        {
            while (_skip > 0)
            {
                byte[] scratch = ArrayPool<byte>.Shared.Rent(64 * 1024);
                try
                {
                    int skipped = _body.Read(scratch, 0, (int)Math.Min(scratch.Length, _skip));
                    if (skipped == 0)
                    {
                        _remaining = 0;
                        return 0;
                    }

                    _skip -= skipped;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(scratch);
                }
            }

            int wanted = (int)Math.Min(buffer.Length, _remaining);
            int read = _body.Read(buffer[..wanted]);
            _remaining = read == 0 ? 0 : _remaining - read;
            return read;
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException or SocketException)
        {
            throw StorageException.Offline("the transfer broke", exception);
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
            try
            {
                _body.Dispose();
                _response.Dispose();
            }
            finally
            {
                _lease?.Dispose();
            }
        }

        base.Dispose(disposing);
    }

    private async Task<bool> SkipAsync(InactivityWatchdog watchdog)
    {
        byte[] scratch = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (_skip > 0)
            {
                int read = await _body.ReadAsync(scratch.AsMemory(0, (int)Math.Min(scratch.Length, _skip)), watchdog.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    return false;
                }

                _skip -= read;
                watchdog.Kick();
            }

            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }
}
