using System.Security.Cryptography;
using Drivio.Core.Storage;
using Drivio.Providers.Filen.Api;
using Drivio.Providers.Filen.Crypto;

namespace Drivio.Providers.Filen;

/// <summary>
/// A forward-only stream over a byte range of a Filen file: downloads the encrypted chunks that cover the range
/// from an egest host, a few ahead of the reader, decrypts them and hands out the requested bytes.
/// </summary>
/// <remarks>
/// Only chunks inside the range are fetched. Downloads run on the stream's own lifetime and end when the stream
/// is disposed; a read's token only stops the wait of that read. A chunk that does not decrypt, or whose length
/// does not match the file's size, fails the read with <see cref="StorageErrorKind.Integrity"/>.
/// </remarks>
internal sealed class FilenReadStream : Stream
{
    private readonly FilenApi _api;
    private readonly FilenFile _file;
    private readonly ItemId _item;
    private readonly long _end;
    private readonly int _lastChunk;
    private readonly int _readAhead;
    private readonly Queue<(int Index, Task<byte[]> Download)> _pending = new();
    private readonly CancellationTokenSource _lifetime = new();
    private long _position;
    private int _nextChunk;
    private byte[]? _current;
    private int _currentOffset;
    private int _currentEnd;
    private int _disposed;

    private FilenReadStream(FilenApi api, FilenFile file, ItemId item, long offset, long end, int readAhead)
    {
        _api = api;
        _file = file;
        _item = item;
        _position = offset;
        _end = end;
        _nextChunk = (int)(offset / FilenCrypto.ChunkSize);
        _lastChunk = (int)((end - 1) / FilenCrypto.ChunkSize);
        _readAhead = readAhead;
    }

    /// <summary>Opens the range <c>[offset, offset + length)</c> of a file; an empty stream when the range is empty or starts at or after the end.</summary>
    /// <param name="api">The wire protocol.</param>
    /// <param name="file">The decrypted file.</param>
    /// <param name="item">The handle to report failures with.</param>
    /// <param name="offset">First byte.</param>
    /// <param name="length">Number of bytes; <c>null</c> to the end.</param>
    /// <param name="readAhead">Chunks downloaded ahead of the reader (at least one).</param>
    public static Stream Open(FilenApi api, FilenFile file, ItemId item, long offset, long? length, int readAhead)
    {
        long size = Math.Max(0, file.Size);
        long end = length is { } count ? Math.Min(size, offset + count) : size;
        if (offset >= end)
        {
            return new MemoryStream([], writable: false);
        }

        return new FilenReadStream(api, file, item, offset, end, Math.Max(1, readAhead));
    }

    /// <inheritdoc />
    public override bool CanRead => true;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override bool CanWrite => false;

    /// <inheritdoc />
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc />
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <inheritdoc />
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.IsEmpty)
        {
            return 0;
        }

        while (_current is null || _currentOffset >= _currentEnd)
        {
            if (_position >= _end)
            {
                return 0;
            }

            await LoadNextChunkAsync(cancellationToken).ConfigureAwait(false);
        }

        int count = Math.Min(buffer.Length, _currentEnd - _currentOffset);
        _current.AsSpan(_currentOffset, count).CopyTo(buffer.Span);
        _currentOffset += count;
        _position += count;
        return count;
    }

    /// <inheritdoc />
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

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
    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _lifetime.Cancel();
            while (_pending.TryDequeue(out (int Index, Task<byte[]> Download) pending))
            {
                // Downloads still running end with the lifetime; their failures are of no interest any more.
                _ = pending.Download.ContinueWith(
                    static task => _ = task.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            _lifetime.Dispose();
            _current = null;
        }

        base.Dispose(disposing);
    }

    private async Task LoadNextChunkAsync(CancellationToken cancellationToken)
    {
        while (_pending.Count <= _readAhead && _nextChunk <= _lastChunk)
        {
            int index = _nextChunk++;
            _pending.Enqueue((index, DownloadAsync(index, _lifetime.Token)));
        }

        (int chunk, Task<byte[]> download) = _pending.Peek();
        byte[] plain = await download.WaitAsync(cancellationToken).ConfigureAwait(false);
        _pending.Dequeue();

        long chunkStart = (long)chunk * FilenCrypto.ChunkSize;
        long expected = Math.Min(FilenCrypto.ChunkSize, _file.Size - chunkStart);
        if (plain.Length != expected)
        {
            throw StorageException.Integrity($"chunk {chunk} of the file holds {plain.Length} bytes instead of {expected}", _item);
        }

        _current = plain;
        _currentOffset = (int)Math.Max(0, _position - chunkStart);
        _currentEnd = (int)Math.Min(plain.Length, _end - chunkStart);
    }

    private async Task<byte[]> DownloadAsync(int index, CancellationToken cancellationToken)
    {
        byte[] encrypted = await _api.DownloadChunkAsync(_file.Region, _file.Bucket, _file.Uuid, index, _item, cancellationToken).ConfigureAwait(false);
        try
        {
            return FilenCrypto.DecryptChunk(encrypted, _file.Key, _file.Version);
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException)
        {
            throw new StorageException(StorageErrorKind.Integrity, $"Chunk {index} of a Filen file does not decrypt with its key.", exception) { ItemId = _item };
        }
    }
}
