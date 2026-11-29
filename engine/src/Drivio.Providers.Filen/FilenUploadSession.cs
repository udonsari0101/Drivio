using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using Drivio.Core.Storage;
using Drivio.Providers.Filen.Crypto;

namespace Drivio.Providers.Filen;

/// <summary>
/// A chunked upload to Filen through <see cref="IUploadSession"/>. Parts are whole multiples of the service's
/// 1 MiB chunk (the last part takes the remainder); each part is sent as its chunks, and parts may be sent
/// concurrently and in any order. A part that failed is sent again by the caller (the chunks of a part are
/// simply uploaded anew under the same index). The file appears with <see cref="CompleteAsync"/>.
/// </summary>
/// <remarks>
/// The service keeps chunks that were never completed only for a while and offers no way to list them, so a
/// session does not outlive the process (<see cref="ResumeToken"/> is <c>null</c>) and <see cref="QueryCommittedAsync"/>
/// answers from local knowledge. The SHA-512 of the content stored in the metadata is computed while parts arrive
/// in order; when they do not, the metadata carries no digest (the field is optional).
/// </remarks>
internal sealed class FilenUploadSession : IUploadSession
{
    private readonly FilenUpload _upload;
    private readonly long _total;
    private readonly int _chunkCount;
    private readonly bool[] _received;
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
    private readonly Lock _gate = new();
    private long _hashedUpTo;
    private bool _hashBroken;
    private int _receivedCount;
    private long _committed;
    private int _state;

    /// <summary>Starts the session; no I/O.</summary>
    public FilenUploadSession(FilenUpload upload, long totalLength)
    {
        _upload = upload;
        _total = totalLength;
        _chunkCount = FilenEntries.ChunkCount(totalLength);
        _received = new bool[_chunkCount];
    }

    private enum State
    {
        Open = 0,
        Finished = 1,
        Disposed = 2,
    }

    /// <inheritdoc />
    public string? ResumeToken => null;

    /// <inheritdoc />
    public long? PartSize => null;

    /// <inheritdoc />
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

    /// <inheritdoc />
    public DateTimeOffset? ExpiresUtc => null;

    /// <inheritdoc />
    public async Task WritePartAsync(long offset, Stream content, long length, bool isLast, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ThrowIfNotOpen();
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (offset % FilenCrypto.ChunkSize != 0 || offset + length > _total || (!isLast && length % FilenCrypto.ChunkSize != 0)
            || (isLast && offset + length != _total) || (length == 0 && _total != 0))
        {
            throw new StorageException(
                StorageErrorKind.Conflict,
                string.Create(CultureInfo.InvariantCulture, $"A part of {length} bytes at {offset} does not fit the 1 MiB chunks of a {_total}-byte Filen upload."));
        }

        long sent = 0;
        byte[] buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(FilenCrypto.ChunkSize, Math.Max(1, length)));
        try
        {
            while (sent < length)
            {
                int size = (int)Math.Min(FilenCrypto.ChunkSize, length - sent);
                int read;
                try
                {
                    read = await content.ReadAtLeastAsync(buffer.AsMemory(0, size), size, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
                }
                catch (IOException exception)
                {
                    // The local source failed, not the service: not a connection problem.
                    throw new StorageException(StorageErrorKind.Unknown, "Reading a part of a Filen upload failed: " + exception.Message, exception);
                }

                if (read < size)
                {
                    throw StorageException.Integrity(string.Create(CultureInfo.InvariantCulture, $"the part ended after {sent + read} of {length} bytes"));
                }

                long chunkOffset = offset + sent;
                int index = (int)(chunkOffset / FilenCrypto.ChunkSize);
                Hash(chunkOffset, buffer.AsSpan(0, size));
                await _upload.SendChunkAsync(index, buffer.AsMemory(0, size), cancellationToken).ConfigureAwait(false);
                MarkReceived(index);
                sent += size;
                progress?.Report(sent);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <inheritdoc />
    public Task<long> QueryCommittedAsync(CancellationToken cancellationToken)
    {
        ThrowIfNotOpen();
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(CommittedBytes);
    }

    /// <inheritdoc />
    public async Task<StorageItem> CompleteAsync(CancellationToken cancellationToken)
    {
        ThrowIfNotOpen();
        cancellationToken.ThrowIfCancellationRequested();
        string? hash;
        lock (_gate)
        {
            if (_receivedCount != _chunkCount)
            {
                throw new StorageException(
                    StorageErrorKind.Conflict,
                    string.Create(CultureInfo.InvariantCulture, $"{_chunkCount - _receivedCount} chunk(s) of the Filen upload were not sent."));
            }

            hash = !_hashBroken && _hashedUpTo == _total ? Convert.ToHexStringLower(_hash.GetHashAndReset()) : null;
            _hashBroken = true;
        }

        StorageItem item = await _upload.CompleteAsync(_total, _chunkCount, hash, cancellationToken).ConfigureAwait(false);
        Interlocked.CompareExchange(ref _state, (int)State.Finished, (int)State.Open);
        return item;
    }

    /// <inheritdoc />
    /// <remarks>The service has nothing to discard: chunks of an upload that is never completed are not shown and expire there.</remarks>
    public Task AbortAsync(CancellationToken cancellationToken)
    {
        Interlocked.CompareExchange(ref _state, (int)State.Finished, (int)State.Open);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _state, (int)State.Disposed) != (int)State.Disposed)
        {
            lock (_gate)
            {
                _hash.Dispose();
            }
        }

        return ValueTask.CompletedTask;
    }

    private void ThrowIfNotOpen()
    {
        int state = Volatile.Read(ref _state);
        ObjectDisposedException.ThrowIf(state == (int)State.Disposed, this);
        if (state != (int)State.Open)
        {
            throw new InvalidOperationException("The Filen upload session is finished.");
        }
    }

    private void Hash(long chunkOffset, ReadOnlySpan<byte> data)
    {
        lock (_gate)
        {
            if (_hashBroken || chunkOffset < _hashedUpTo)
            {
                return;
            }

            if (chunkOffset > _hashedUpTo)
            {
                _hashBroken = true;
                return;
            }

            _hash.AppendData(data);
            _hashedUpTo += data.Length;
        }
    }

    private void MarkReceived(int index)
    {
        lock (_gate)
        {
            if (_received[index])
            {
                return;
            }

            _received[index] = true;
            _receivedCount++;
            int contiguous = (int)(_committed / FilenCrypto.ChunkSize);
            while (contiguous < _chunkCount && _received[contiguous])
            {
                contiguous++;
            }

            _committed = Math.Min(_total, (long)contiguous * FilenCrypto.ChunkSize);
        }
    }
}
