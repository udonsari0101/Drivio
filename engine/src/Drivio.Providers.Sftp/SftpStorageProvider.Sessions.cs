using Drivio.Core.Storage;
using Drivio.Providers.Sftp.Internal;
using Renci.SshNet.Sftp;
using OpenFlags = Drivio.Providers.Sftp.Internal.SftpRawSession.OpenFlags;

namespace Drivio.Providers.Sftp;

public sealed partial class SftpStorageProvider
{
    /// <inheritdoc />
    /// <remarks>
    /// The session writes into a temporary file in the target folder; parts may arrive in any order and
    /// concurrently, because every SFTP write names its offset. A dropped connection does not end the session:
    /// the next part reopens the temporary file on a new connection (<see cref="ProviderCapabilities.ResumableUpload"/>).
    /// The session cannot outlive the provider (no resume token): disposing it without completing removes the
    /// temporary file. Completing renames it into place under the conflict rule, like <see cref="UploadAsync"/>.
    /// </remarks>
    public async Task<IUploadSession> BeginUploadAsync(UploadTarget target, long? totalLength, UploadOptions? options, CancellationToken cancellationToken)
    {
        ConnectedState state = RequireState();
        ArgumentNullException.ThrowIfNull(target);
        target.Validate();
        if (totalLength is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalLength), totalLength, "The length must not be negative.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        options ??= UploadOptions.Default;
        return await RunAsync(
            "Starting an upload",
            target.Existing ?? target.Parent,
            idempotent: false,
            async (lease, ct) =>
            {
                UploadDestination destination = await ResolveDestinationAsync(lease.Connection, state, target, options.Conflict, ct).ConfigureAwait(false);
                string temporary = RemotePath.Child(destination.ParentPath, RemotePath.TemporaryName("part"));
                byte[] handle = await OpenNewFileAsync(lease.Connection, destination, temporary, ct).ConfigureAwait(false);
                await CloseQuietlyAsync(lease.Connection, handle).ConfigureAwait(false);
                return (IUploadSession)new UploadSession(this, state, destination, temporary, totalLength, options);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One upload in parts into a temporary file.</summary>
    private sealed class UploadSession : IUploadSession
    {
        private readonly SftpStorageProvider _provider;
        private readonly ConnectedState _state;
        private readonly UploadDestination _destination;
        private readonly string _temporary;
        private readonly long? _totalLength;
        private readonly UploadOptions _options;
        private readonly SemaphoreSlim _handleGate = new(1, 1);
        private readonly object _gate = new();
        private readonly SortedDictionary<long, long> _parts = [];
        private SftpLease? _lease;
        private byte[]? _handle;
        private long _committed;
        private long _end;
        private bool _finished;
        private int _disposed;

        public UploadSession(SftpStorageProvider provider, ConnectedState state, UploadDestination destination, string temporary, long? totalLength, UploadOptions options)
        {
            _provider = provider;
            _state = state;
            _destination = destination;
            _temporary = temporary;
            _totalLength = totalLength;
            _options = options;
        }

        public string? ResumeToken => null;

        public long? PartSize => null;

        public long CommittedBytes
        {
            get
            {
                lock (_gate)
                {
                    return _committed;
                }
            }
        }

        public DateTimeOffset? ExpiresUtc => null;

        public async Task WritePartAsync(long offset, Stream content, long length, bool isLast, IProgress<long>? progress, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(content);
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            ArgumentOutOfRangeException.ThrowIfNegative(length);
            ThrowIfFinished();
            cancellationToken.ThrowIfCancellationRequested();
            if (_totalLength is { } total && offset + length > total)
            {
                throw StorageException.TooLarge(offset + length, total);
            }

            if (length == 0 && !(isLast && offset == 0))
            {
                throw new ArgumentOutOfRangeException(nameof(length), "Only the single part of an empty file may be empty.");
            }

            (SftpLease lease, byte[] handle) = await GetHandleAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await SftpWriter.WriteAsync(lease.Connection.Raw, handle, offset, content, length, progress, _provider._clock, cancellationToken).ConfigureAwait(false);
            }
            catch (SourceStreamException source)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(source.InnerException!);
                throw;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (!IsCallerError(exception))
            {
                if (SftpErrors.IsConnectionLoss(exception) || !lease.Connection.IsUsable)
                {
                    await DropHandleAsync(lease).ConfigureAwait(false);
                }

                throw SftpErrors.Map(exception, "Sending a part of an upload", _destination.Id);
            }

            lock (_gate)
            {
                _parts[offset] = Math.Max(_parts.GetValueOrDefault(offset), length);
                _end = Math.Max(_end, offset + length);
                long contiguous = _committed;
                foreach ((long start, long size) in _parts)
                {
                    if (start > contiguous)
                    {
                        break;
                    }

                    contiguous = Math.Max(contiguous, start + size);
                }

                _committed = contiguous;
            }
        }

        public Task<long> QueryCommittedAsync(CancellationToken cancellationToken)
        {
            ThrowIfFinished();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(CommittedBytes);
        }

        public async Task<StorageItem> CompleteAsync(CancellationToken cancellationToken)
        {
            ThrowIfFinished();
            cancellationToken.ThrowIfCancellationRequested();
            long expected;
            lock (_gate)
            {
                expected = _totalLength ?? _end;
                if (_committed != expected)
                {
                    throw new InvalidOperationException($"The upload is complete only when all parts were sent ({_committed} of {expected} bytes).");
                }
            }

            (SftpLease lease, byte[] handle) = await GetHandleAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                SftpConnection connection = lease.Connection;
                SftpFileAttributes attributes = await connection.Raw.FStatAsync(handle, cancellationToken).ConfigureAwait(false);
                await CloseHandleAsync().ConfigureAwait(false);
                if (attributes.Size >= 0 && attributes.Size != expected)
                {
                    throw StorageException.Integrity($"the server holds {attributes.Size} bytes instead of {expected}", _destination.Id);
                }

                attributes = await _provider.FinishAttributesAsync(connection, _temporary, attributes, _options.ModifiedUtc, _destination.Existing, cancellationToken).ConfigureAwait(false);
                if (_destination.InPlace)
                {
                    // The target is a symbolic link: its target gets the content, the link stays.
                    await CopyIntoLinkTargetAsync(connection, cancellationToken).ConfigureAwait(false);
                    _finished = true;
                    await _provider.RemoveQuietlyAsync(connection, _temporary).ConfigureAwait(false);
                    return await _provider.StatAsync(connection, _state, _destination.Id, cancellationToken).ConfigureAwait(false)
                        ?? throw StorageException.NotFound(_destination.Id);
                }

                await _provider.RenameIntoPlaceAsync(connection, _state, _temporary, _destination.Path, _destination.Overwrite, _destination.Id, cancellationToken).ConfigureAwait(false);
                _finished = true;
                return ToItem(_destination.Id, _destination.Name, _destination.ParentId, attributes, null);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (!IsCallerError(exception))
            {
                if (SftpErrors.IsConnectionLoss(exception))
                {
                    await DropHandleAsync(lease).ConfigureAwait(false);
                }

                throw SftpErrors.Map(exception, "Completing an upload", _destination.Id);
            }
        }

        public async Task AbortAsync(CancellationToken cancellationToken)
        {
            if (_finished)
            {
                return;
            }

            _finished = true;
            await CloseHandleAsync().ConfigureAwait(false);
            SftpLease? lease = null;
            try
            {
                lease = await _state.Pool.AcquireAsync(cancellationToken).ConfigureAwait(false);
                await _provider.RemoveQuietlyAsync(lease.Connection, _temporary).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is StorageException or ObjectDisposedException)
            {
                // A session whose connection is gone has nothing left to discard that can be reached now.
                SftpLog.CleanupFailed(_provider._logger, exception is StorageException storage ? storage.Kind : StorageErrorKind.Offline);
            }
            finally
            {
                lease?.Dispose();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            if (!_finished)
            {
                // Without a resume token nobody can come back for the temporary file: it is removed.
                using var limit = new CancellationTokenSource(SftpDefaults.CleanupTimeout);
                try
                {
                    await AbortAsync(limit.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException exception)
                {
                    SftpLog.CleanupFailedPath(_provider._logger, _temporary, exception);
                }
            }

            await CloseHandleAsync().ConfigureAwait(false);
            _handleGate.Dispose();
        }

        private async Task CopyIntoLinkTargetAsync(SftpConnection connection, CancellationToken cancellationToken)
        {
            SftpFileStream input = await connection.Client.OpenAsync(_temporary, FileMode.Open, FileAccess.Read, cancellationToken).ConfigureAwait(false);
            await using (input.ConfigureAwait(false))
            {
                byte[] handle = await connection.Raw.OpenAsync(_destination.Path, OpenFlags.Write | OpenFlags.Truncate, cancellationToken).ConfigureAwait(false);
                try
                {
                    await SftpWriter.WriteAsync(connection.Raw, handle, 0, input, null, null, _provider._clock, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    await _provider.CloseQuietlyAsync(connection, handle).ConfigureAwait(false);
                }
            }
        }

        private async Task<(SftpLease Lease, byte[] Handle)> GetHandleAsync(CancellationToken cancellationToken)
        {
            await _handleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_lease is { } lease && _handle is { } handle && lease.Connection.IsUsable)
                {
                    return (lease, handle);
                }

                if (_lease is not null)
                {
                    _lease.MarkBroken();
                    _lease.Dispose();
                    _lease = null;
                    _handle = null;
                }

                SftpLease fresh = await _state.Pool.AcquireAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    byte[] opened = await fresh.Connection.Raw.OpenAsync(_temporary, OpenFlags.Write, cancellationToken).ConfigureAwait(false);
                    _lease = fresh;
                    _handle = opened;
                    return (fresh, opened);
                }
                catch (Exception exception) when (SftpErrors.IsNotFound(exception))
                {
                    fresh.Dispose();
                    throw StorageException.SessionExpired(exception);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    fresh.Dispose();
                    throw;
                }
                catch (Exception exception)
                {
                    if (SftpErrors.IsConnectionLoss(exception))
                    {
                        fresh.MarkBroken();
                    }

                    fresh.Dispose();
                    throw SftpErrors.Map(exception, "Continuing an upload", _destination.Id);
                }
            }
            catch (ObjectDisposedException exception) when (Volatile.Read(ref _provider._disposed) == 0)
            {
                throw new StorageException(StorageErrorKind.Offline, "The connection of the upload was replaced.", exception);
            }
            finally
            {
                _handleGate.Release();
            }
        }

        private async Task DropHandleAsync(SftpLease failed)
        {
            await _handleGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (ReferenceEquals(_lease, failed))
                {
                    failed.MarkBroken();
                    failed.Dispose();
                    _lease = null;
                    _handle = null;
                }
            }
            finally
            {
                _handleGate.Release();
            }
        }

        private async Task CloseHandleAsync()
        {
            SftpLease? lease;
            byte[]? handle;
            await _handleGate.WaitAsync().ConfigureAwait(false);
            try
            {
                lease = _lease;
                handle = _handle;
                _lease = null;
                _handle = null;
            }
            finally
            {
                _handleGate.Release();
            }

            if (lease is not null)
            {
                if (handle is not null && lease.Connection.IsUsable)
                {
                    await _provider.CloseQuietlyAsync(lease.Connection, handle).ConfigureAwait(false);
                }

                lease.Dispose();
            }
        }

        private void ThrowIfFinished()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_finished)
            {
                throw new InvalidOperationException("The upload session was already completed or aborted.");
            }
        }
    }
}
