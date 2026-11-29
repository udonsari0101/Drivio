using System.Globalization;
using Drivio.Core.Storage;
using Drivio.Providers.OpenDrive.Api;
using Drivio.Providers.OpenDrive.Http;

namespace Drivio.Providers.OpenDrive;

/// <summary>
/// A chunked upload of the service (create file, open upload, upload chunks, close) as an
/// <see cref="IUploadSession"/>. Parts arrive in order; each part is sent in chunks the service accepts.
/// </summary>
/// <remarks>
/// <para>
/// The session lives in this process only (<see cref="ResumeToken"/> is <c>null</c>): the digest the service
/// checks at the close covers the bytes sent, and that running digest cannot be carried over to another
/// process. Within the process a failed part leaves the session usable: <see cref="CommittedBytes"/> counts
/// what the service confirmed, and a part sent again skips what the service already has.
/// </para>
/// <para>
/// The conflict rule is applied when the session starts: the file entry is created (or an existing file of
/// the name opened, under the replace rule) before any data goes. An aborted session removes an entry it
/// created; the content of a file it was replacing stays as it was.
/// </para>
/// </remarks>
internal sealed class OpenDriveUploadSession : IUploadSession
{
    private readonly OpenDriveStorageProvider _provider;
    private readonly OpenDriveUpload _upload;
    private readonly UploadOptions _options;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _finished;
    private int _disposed;

    public OpenDriveUploadSession(OpenDriveStorageProvider provider, OpenDriveUpload upload, UploadOptions options)
    {
        _provider = provider;
        _upload = upload;
        _options = options;
        ExpiresUtc = provider.Clock.GetUtcNow() + OpenDriveConstants.UploadIdleLifetime;
    }

    /// <inheritdoc />
    public string? ResumeToken => null;

    /// <inheritdoc />
    public long? PartSize => null;

    /// <inheritdoc />
    public long CommittedBytes => _upload.Committed;

    /// <inheritdoc />
    public DateTimeOffset? ExpiresUtc { get; private set; }

    /// <inheritdoc />
    public async Task WritePartAsync(long offset, Stream content, long length, bool isLast, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfFinished();
            long committed = _upload.Committed;
            if (offset != committed)
            {
                throw StorageException.Conflict(
                    _upload.Item,
                    string.Create(CultureInfo.InvariantCulture, $"the part starts at {offset}, the service has {committed} bytes"));
            }

            if (offset + length > _upload.Length || (isLast && offset + length != _upload.Length))
            {
                throw new ArgumentOutOfRangeException(nameof(length), "The part does not fit the announced length of the file.");
            }

            if (length == 0)
            {
                return;
            }

            var tracker = new TransferProgress(progress, _provider.Clock);
            await _upload.WriteAsync(content, length, tracker, offset, cancellationToken).ConfigureAwait(false);
            tracker.Flush();
            ExpiresUtc = _provider.Clock.GetUtcNow() + OpenDriveConstants.UploadIdleLifetime;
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
        ThrowIfFinished();
        return Task.FromResult(_upload.Committed);
    }

    /// <inheritdoc />
    public async Task<StorageItem> CompleteAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfFinished();
            if (_upload.Committed != _upload.Length)
            {
                throw new InvalidOperationException(string.Create(
                    CultureInfo.InvariantCulture,
                    $"The session has {_upload.Committed} of {_upload.Length} bytes; send the remaining parts first."));
            }

            try
            {
                OdFile file = await _upload.CloseAsync(ExpectedMd5(), cancellationToken).ConfigureAwait(false);
                StorageItem item = await _provider.FinishUploadAsync(file, _upload.Parent, _options, cancellationToken).ConfigureAwait(false);
                Volatile.Write(ref _finished, 1);
                return item;
            }
            catch (StorageException exception) when (!exception.IsTransient)
            {
                Volatile.Write(ref _finished, 1);
                await _upload.DiscardAsync().ConfigureAwait(false);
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
        if (Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _finished, 1) != 0)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The service has no call to drop an upload location (it expires after 12 hours without data);
            // a file entry created for the session is removed.
            await _upload.DiscardAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _upload.Dispose();
            _gate.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    private string? ExpectedMd5() =>
        _options.ExpectedHash is { Algorithm: HashAlgorithms.Md5 } hash ? hash.Value.ToLowerInvariant() : null;

    private void ThrowIfFinished()
    {
        if (Volatile.Read(ref _finished) != 0)
        {
            throw new InvalidOperationException("The upload session is finished.");
        }
    }
}
