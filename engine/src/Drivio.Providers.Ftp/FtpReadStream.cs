using FluentFTP;
using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;

namespace Drivio.Providers.Ftp;

/// <summary>
/// The forward-only stream of one download (<c>RETR</c>, possibly after <c>REST</c>), limited to the requested
/// number of bytes. It holds its pooled connection until it is disposed.
/// </summary>
/// <remarks>
/// <para>
/// A transfer that reached the end of the file is finished properly: the server's closing reply is read and
/// the connection goes back to the pool. A transfer that was abandoned before the end - the caller wanted
/// fewer bytes than the file still had, stopped reading, cancelled or failed - leaves a reply in flight
/// that some servers deliver only after a long delay (over TLS in particular). Such a connection is closed
/// at once, control connection first so that nothing waits for that reply, and is never reused; a spare
/// connection is opened in the background instead.
/// </para>
/// <para>
/// Reads fail with <see cref="StorageException"/> when the transfer breaks or stalls longer than the request
/// time limit, and with <see cref="OperationCanceledException"/> when the caller cancels.
/// </para>
/// </remarks>
internal sealed class FtpReadStream : Stream
{
    private static readonly TimeSpan EndProbeTimeout = TimeSpan.FromSeconds(5);

    private readonly FtpLease _lease;
    private readonly Stream _data;
    private readonly Stream _source;
    private readonly long? _limit;
    private readonly TimeSpan _timeout;
    private readonly FtpConnectionPool _pool;
    private readonly FtpClientBuilder _builder;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private long _delivered;
    private bool _endOfData;
    private bool _failed;
    private Task? _closing;

    /// <summary>Wraps an open data connection.</summary>
    /// <param name="lease">The connection the transfer runs on; released by this stream.</param>
    /// <param name="data">The data stream of the transfer.</param>
    /// <param name="compressed">Whether the transfer is in <c>MODE Z</c> and has to be inflated.</param>
    /// <param name="limit">Number of bytes to deliver at most; <c>null</c> for everything.</param>
    /// <param name="timeout">Longest wait for the next bytes.</param>
    /// <param name="pool">The pool, for a spare connection after an abandoned transfer.</param>
    /// <param name="builder">Closes abandoned connections.</param>
    /// <param name="logger">The provider's logger.</param>
    public FtpReadStream(
        FtpLease lease,
        Stream data,
        bool compressed,
        long? limit,
        TimeSpan timeout,
        FtpConnectionPool pool,
        FtpClientBuilder builder,
        ILogger logger)
    {
        _lease = lease;
        _data = data;
        _source = compressed ? new System.IO.Compression.ZLibStream(data, System.IO.Compression.CompressionMode.Decompress, leaveOpen: true) : data;
        _limit = limit;
        _timeout = timeout;
        _pool = pool;
        _builder = builder;
        _logger = logger;
    }

    /// <inheritdoc />
    public override bool CanRead => _closing is null;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override bool CanWrite => false;

    /// <inheritdoc />
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc />
    public override long Position
    {
        get => _delivered;
        set => throw new NotSupportedException();
    }

    /// <inheritdoc />
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_closing is not null, this);
        cancellationToken.ThrowIfCancellationRequested();
        int wanted = Wanted(buffer.Length);
        if (wanted == 0)
        {
            return 0;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        int read;
        try
        {
            read = await _source.ReadAsync(buffer[..wanted], timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _failed = true;
            throw;
        }
        catch (OperationCanceledException exception)
        {
            _failed = true;
            throw StorageException.Timeout("Reading a file", exception);
        }
        catch (Exception exception) when (exception is not StorageException and not OutOfMemoryException)
        {
            _failed = true;
            throw FtpErrors.Map(exception, "Reading a file");
        }

        Account(read);
        return read;
    }

    /// <inheritdoc />
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <inheritdoc />
    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_closing is not null, this);
        int wanted = Wanted(buffer.Length);
        if (wanted == 0)
        {
            return 0;
        }

        int read;
        try
        {
            read = _source.Read(buffer[..wanted]);
        }
        catch (Exception exception) when (exception is not StorageException and not OutOfMemoryException)
        {
            _failed = true;
            throw FtpErrors.Map(exception, "Reading a file");
        }

        Account(read);
        return read;
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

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
    public override async ValueTask DisposeAsync()
    {
        await CloseOnceAsync().ConfigureAwait(false);
        base.Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// A synchronous dispose never waits for the network: the transfer is finished (or abandoned) in the
    /// background and the connection is handed back when that is done.
    /// </summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _ = CloseOnceAsync();
        }

        base.Dispose(disposing);
    }

    private int Wanted(int bufferLength)
    {
        if (_endOfData || bufferLength == 0)
        {
            return 0;
        }

        if (_limit is { } limit)
        {
            long remaining = limit - _delivered;
            return remaining <= 0 ? 0 : (int)Math.Min(bufferLength, remaining);
        }

        return bufferLength;
    }

    private void Account(int read)
    {
        if (read == 0)
        {
            _endOfData = true;
        }
        else
        {
            _delivered += read;
        }
    }

    private Task CloseOnceAsync()
    {
        lock (_gate)
        {
            return _closing ??= CloseAsync();
        }
    }

    private async Task CloseAsync()
    {
        bool abandoned = false;
        try
        {
            bool complete = !_failed && (_endOfData || (_limit is { } limit && _delivered >= limit && await ReachedEndAsync().ConfigureAwait(false)));
            if (complete && await FinishAsync().ConfigureAwait(false))
            {
                _lease.MarkReusable();
                return;
            }

            abandoned = true;
            await AbandonAsync().ConfigureAwait(false);
        }
        finally
        {
            await _lease.DisposeAsync().ConfigureAwait(false);
        }

        if (abandoned)
        {
            _pool.WarmUp();
        }
    }

    /// <summary>Whether the data connection ends right after the delivered bytes.</summary>
    private async Task<bool> ReachedEndAsync()
    {
        byte[] probe = new byte[1];
        using var timeout = new CancellationTokenSource(EndProbeTimeout);
        try
        {
            return await _source.ReadAsync(probe, timeout.Token).ConfigureAwait(false) == 0;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            FtpLog.CloseFailed(_logger, exception);
            return false;
        }
    }

    /// <summary>Closes a complete transfer and reads the server's closing reply.</summary>
    private async Task<bool> FinishAsync()
    {
        using var timeout = new CancellationTokenSource(_timeout);
        try
        {
            if (!ReferenceEquals(_source, _data))
            {
                await _source.DisposeAsync().ConfigureAwait(false);
            }

            await _data.DisposeAsync().ConfigureAwait(false);
            FtpReply reply = await _lease.Client.GetReply(timeout.Token).ConfigureAwait(false);
            if (!reply.Success)
            {
                return false;
            }

            await FtpStorageProvider.SettleAsync(_lease.Client, timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            FtpLog.CloseFailed(_logger, exception);
            return false;
        }
    }

    /// <summary>Drops an unfinished transfer: control connection first, then the data connection.</summary>
    private async Task AbandonAsync()
    {
        _lease.MarkBroken();
        await _builder.CloseQuietlyAsync(_lease.Client).ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(_source, _data))
            {
                await _source.DisposeAsync().ConfigureAwait(false);
            }

            await _data.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            FtpLog.CloseFailed(_logger, exception);
        }
    }
}
