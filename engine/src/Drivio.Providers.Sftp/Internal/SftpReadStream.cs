using Drivio.Core.Storage;
using Renci.SshNet.Sftp;

namespace Drivio.Providers.Sftp.Internal;

/// <summary>
/// A forward-only view of the bytes <c>[offset, offset + length)</c> of a remote file. Holds its pooled
/// connection until disposed; failures of the transfer surface as <see cref="StorageException"/>.
/// </summary>
internal sealed class SftpReadStream : Stream
{
    private readonly SftpFileStream _inner;
    private readonly SftpLease _lease;
    private readonly ItemId _item;
    private long _remaining;
    private long _position;
    private int _disposed;

    public SftpReadStream(SftpFileStream inner, SftpLease lease, ItemId item, long? length)
    {
        _inner = inner;
        _lease = lease;
        _item = item;
        _remaining = length ?? long.MaxValue;
    }

    public override bool CanRead => Volatile.Read(ref _disposed) == 0;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_remaining <= 0 || buffer.IsEmpty)
        {
            return 0;
        }

        Span<byte> target = buffer.Length > _remaining ? buffer[..(int)_remaining] : buffer;
        try
        {
            int read = _inner.Read(target);
            Advance(read);
            return read;
        }
        catch (Exception exception) when (exception is not StorageException and not OperationCanceledException)
        {
            throw Fail(exception);
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (_remaining <= 0 || buffer.IsEmpty)
        {
            return 0;
        }

        Memory<byte> target = buffer.Length > _remaining ? buffer[..(int)_remaining] : buffer;
        try
        {
            int read = await _inner.ReadAsync(target, cancellationToken).ConfigureAwait(false);
            Advance(read);
            return read;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not StorageException)
        {
            throw Fail(exception);
        }
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (SftpErrors.IsConnectionLoss(exception) || exception is Renci.SshNet.Common.SshException)
        {
            // Closing the handle failed because the connection is gone: nothing is left open on our side.
            _lease.MarkBroken();
        }
        finally
        {
            _lease.Dispose();
            GC.SuppressFinalize(this);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try
            {
                _inner.Dispose();
            }
            catch (Exception exception) when (SftpErrors.IsConnectionLoss(exception) || exception is Renci.SshNet.Common.SshException)
            {
                _lease.MarkBroken();
            }
            finally
            {
                _lease.Dispose();
            }
        }

        base.Dispose(disposing);
    }

    private void Advance(int read)
    {
        _position += read;
        _remaining -= read;
    }

    private StorageException Fail(Exception exception)
    {
        if (SftpErrors.IsConnectionLoss(exception))
        {
            _lease.MarkBroken();
        }

        return SftpErrors.Map(exception, "Reading a file", _item);
    }
}
