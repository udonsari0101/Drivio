using System.Buffers;
using System.Globalization;
using Drivio.Core.Storage;

namespace Drivio.Providers.Box.Upload;

/// <summary>
/// An upload session for a file below the service's chunked minimum (<see cref="BoxConstants.MinChunkedUploadSize"/>):
/// the parts are collected in a temporary file on this computer (deleted on close), in any order and
/// concurrently, and sent as one direct upload by <see cref="CompleteAsync"/>, where the conflict rule of the
/// upload is applied again.
/// </summary>
/// <remarks>
/// <see cref="CommittedBytes"/> counts the contiguous prefix collected locally; it survives a dropped
/// connection (nothing was sent yet) but not the process, so <see cref="ResumeToken"/> is <c>null</c>.
/// </remarks>
internal sealed class BoxBufferedUploadSession : IUploadSession
{
    private readonly BoxStorageProvider _provider;
    private readonly BoxStorageProvider.Connection _connection;
    private readonly UploadTarget _target;
    private readonly ResolvedTarget _resolved;
    private readonly UploadOptions _options;
    private readonly long _total;
    private readonly Lock _gate = new();
    private readonly List<(long Start, long End)> _ranges = [];
    private FileStream? _spool;
    private long _committed;
    private int _finished;
    private int _disposed;

    public BoxBufferedUploadSession(
        BoxStorageProvider provider,
        BoxStorageProvider.Connection connection,
        UploadTarget target,
        ResolvedTarget resolved,
        long total,
        UploadOptions options)
    {
        _provider = provider;
        _connection = connection;
        _target = target;
        _resolved = resolved;
        _total = total;
        _options = options;
    }

    /// <inheritdoc />
    public string? ResumeToken => null;

    /// <inheritdoc />
    public long? PartSize => null;

    /// <inheritdoc />
    public long CommittedBytes => Interlocked.Read(ref _committed);

    /// <inheritdoc />
    public DateTimeOffset? ExpiresUtc => null;

    /// <inheritdoc />
    public async Task WritePartAsync(long offset, Stream content, long length, bool isLast, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ThrowIfUnusable();
        cancellationToken.ThrowIfCancellationRequested();
        long end = offset + length;
        if (offset < 0 || length < 0 || (length == 0 && _total != 0) || end > _total || (isLast && end != _total))
        {
            throw new StorageException(
                StorageErrorKind.Conflict,
                string.Create(CultureInfo.InvariantCulture, $"A part of {length} bytes at {offset} does not fit a file of {_total} bytes."));
        }

        FileStream spool = OpenSpool();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BoxConstants.CopyBufferSize);
        try
        {
            long done = 0;
            while (done < length)
            {
                int wanted = (int)Math.Min(buffer.Length, length - done);
                int read = await content.ReadAsync(buffer.AsMemory(0, wanted), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new StorageException(StorageErrorKind.Conflict, "The content of the part ended early; it changed while it was being uploaded.");
                }

                await RandomAccess.WriteAsync(spool.SafeFileHandle, buffer.AsMemory(0, read), offset + done, cancellationToken).ConfigureAwait(false);
                done += read;
                progress?.Report(done);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        lock (_gate)
        {
            _ranges.Add((offset, end));
            _ranges.Sort((left, right) => left.Start.CompareTo(right.Start));
            long committed = 0;
            foreach ((long start, long stop) in _ranges)
            {
                if (start > committed)
                {
                    break;
                }

                committed = Math.Max(committed, stop);
            }

            Interlocked.Exchange(ref _committed, committed);
        }
    }

    /// <inheritdoc />
    public Task<long> QueryCommittedAsync(CancellationToken cancellationToken)
    {
        ThrowIfUnusable();
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(CommittedBytes);
    }

    /// <inheritdoc />
    public async Task<StorageItem> CompleteAsync(CancellationToken cancellationToken)
    {
        ThrowIfUnusable();
        cancellationToken.ThrowIfCancellationRequested();
        if (CommittedBytes < _total)
        {
            throw new StorageException(
                StorageErrorKind.Conflict,
                string.Create(CultureInfo.InvariantCulture, $"Only {CommittedBytes} of {_total} bytes were written; the missing parts have to be sent first."));
        }

        FileStream spool = OpenSpool();
        spool.Position = 0;
        StorageItem item;
        try
        {
            item = await _provider.UploadDirectAsync(_connection, _target, _resolved, spool, _total, _options, null, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (!exception.IsTransient)
        {
            Finish();
            throw;
        }

        Finish();
        return item;
    }

    /// <inheritdoc />
    public Task AbortAsync(CancellationToken cancellationToken)
    {
        Finish();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            Finish();
        }

        return ValueTask.CompletedTask;
    }

    private FileStream OpenSpool()
    {
        lock (_gate)
        {
            if (_spool is null)
            {
                string path = Path.Combine(Path.GetTempPath(), "drivio-box-" + Guid.NewGuid().ToString("N") + ".tmp");
                _spool = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, bufferSize: 0, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
            }

            return _spool;
        }
    }

    private void Finish()
    {
        if (Interlocked.Exchange(ref _finished, 1) != 0)
        {
            return;
        }

        FileStream? spool;
        lock (_gate)
        {
            spool = _spool;
            _spool = null;
        }

        try
        {
            spool?.Dispose();
        }
        catch (IOException exception)
        {
            BoxLog.SpoolCleanupFailed(_provider.Logger, exception);
        }
    }

    private void ThrowIfUnusable()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Volatile.Read(ref _finished) != 0)
        {
            throw new InvalidOperationException("The upload session was completed or aborted.");
        }
    }
}
