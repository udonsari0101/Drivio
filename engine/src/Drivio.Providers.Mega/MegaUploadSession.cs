using Drivio.Core.Storage;

namespace Drivio.Providers.Mega;

/// <summary>
/// An upload session: parts in ascending order to one upload address, the node created at completion.
/// A part that failed is sent again from <see cref="CommittedBytes"/> (the session goes back to the state
/// before that part). Lives in this process only (no resume token): the MACs of the parts sent so far
/// exist nowhere else. Aborting sends nothing - the service forgets unfinished uploads on its own.
/// </summary>
internal sealed class MegaUploadSession : IUploadSession
{
    private readonly MegaStorageProvider _provider;
    private readonly MegaConnection _connection;
    private readonly MegaUpload _upload;
    private readonly MegaStorageProvider.UploadPlan _plan;
    private readonly UploadOptions _options;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _finished;
    private int _disposed;

    public MegaUploadSession(MegaStorageProvider provider, MegaConnection connection, MegaUpload upload, MegaStorageProvider.UploadPlan plan, UploadOptions options)
    {
        _provider = provider;
        _connection = connection;
        _upload = upload;
        _plan = plan;
        _options = options;
    }

    /// <inheritdoc />
    public string? ResumeToken => null;

    /// <inheritdoc />
    public long? PartSize => null;

    /// <inheritdoc />
    public long CommittedBytes => _upload.Committed;

    /// <inheritdoc />
    public DateTimeOffset? ExpiresUtc => null;

    /// <inheritdoc />
    public async Task WritePartAsync(long offset, Stream content, long length, bool isLast, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        await EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (offset != _upload.Committed)
            {
                throw new StorageException(StorageErrorKind.Conflict, $"The part at {offset} does not follow the {_upload.Committed} bytes already sent; parts go in order.");
            }

            long end = offset + length;
            if (end > _upload.Length || (isLast && end != _upload.Length))
            {
                throw new StorageException(StorageErrorKind.Conflict, "The part does not fit the length the session was started with.");
            }

            if (length == 0 && _upload.Length > 0)
            {
                return;
            }

            await _upload.SendAsync(content, length, progress, 0, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public Task<long> QueryCommittedAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_upload.Committed);
    }

    /// <inheritdoc />
    public async Task<StorageItem> CompleteAsync(CancellationToken cancellationToken)
    {
        await EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_upload.Committed != _upload.Length || _upload.CompletionHandle is null)
            {
                throw new StorageException(StorageErrorKind.Conflict, "The session cannot complete: not every part was sent.");
            }

            try
            {
                StorageItem item = await _provider.CompleteUploadAsync(_connection, _upload, _plan, _options, cancellationToken).ConfigureAwait(false);
                _finished = true;
                return item;
            }
            catch (StorageException exception) when (!exception.IsTransient)
            {
                _finished = true;
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task AbortAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _finished = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _upload.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    private async Task EnterAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (_finished)
        {
            _gate.Release();
            throw new InvalidOperationException("The upload session is finished.");
        }
    }
}
