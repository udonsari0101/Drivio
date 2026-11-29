using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;
using Drivio.Providers.Mega.Crypto;
using Drivio.Providers.Mega.Tree;

namespace Drivio.Providers.Mega;

/// <summary>
/// The decrypted bytes of a range of a file: reads the encrypted bytes from the storage server's answer
/// (which starts at a 16-byte block boundary), drops the bytes before the requested offset and decrypts in
/// place. When the range is the whole file, the content is also run through the MAC calculator and the
/// last read fails with <see cref="StorageErrorKind.Integrity"/> when the MAC does not match the file key.
/// </summary>
internal sealed class MegaReadStream : Stream
{
    private readonly HttpResponseMessage _response;
    private readonly Stream _body;
    private readonly MegaContentCipher _cipher;
    private readonly MegaMacCalculator? _mac;
    private readonly byte[]? _expectedMac;
    private readonly string _handle;
    private readonly ILogger _logger;
    private long _position;
    private int _skip;
    private long _remaining;
    private int _disposed;

    public MegaReadStream(
        HttpResponseMessage response,
        Stream body,
        MegaNode node,
        long alignedStart,
        int skip,
        long count,
        bool wholeFile,
        ILogger logger)
    {
        _response = response;
        _body = body;
        _handle = node.Handle;
        _logger = logger;
        byte[] key = node.Key ?? throw new StorageException(StorageErrorKind.AccessDenied, "The file's key is unknown.") { ItemId = new ItemId(node.Handle) };
        byte[] aesKey = MegaCrypto.NodeAesKey(key);
        byte[] nonce = MegaCrypto.FileNonce(key);
        _cipher = new MegaContentCipher(aesKey, nonce);
        if (wholeFile)
        {
            _mac = new MegaMacCalculator(aesKey, nonce);
            _expectedMac = MegaCrypto.FileMetaMac(key);
        }

        _position = alignedStart;
        _skip = skip;
        _remaining = count;
    }

    public override bool CanRead => true;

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
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.IsEmpty || _remaining == 0)
        {
            return 0;
        }

        while (_skip > 0)
        {
            byte[] scratch = new byte[_skip];
            int skipped = await _body.ReadAsync(scratch, cancellationToken).ConfigureAwait(false);
            if (skipped == 0)
            {
                throw EndedEarly();
            }

            _skip -= skipped;
            _position += skipped;
        }

        int wanted = (int)Math.Min(buffer.Length, _remaining);
        int read = await _body.ReadAsync(buffer[..wanted], cancellationToken).ConfigureAwait(false);
        if (read == 0)
        {
            throw EndedEarly();
        }

        Span<byte> data = buffer.Span[..read];
        _cipher.Transform(_position, data);
        _position += read;
        _remaining -= read;
        if (_mac is not null)
        {
            _mac.Append(data);
            if (_remaining == 0 && !CryptographicOperations.FixedTimeEquals(_mac.Finish(), _expectedMac))
            {
                MegaLog.MacMismatch(_logger, _handle);
                throw StorageException.Integrity("the content does not match the MAC of the file key", new ItemId(_handle));
            }
        }

        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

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
            _body.Dispose();
            _response.Dispose();
            _cipher.Dispose();
            _mac?.Dispose();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            await _body.DisposeAsync().ConfigureAwait(false);
            _response.Dispose();
            _cipher.Dispose();
            _mac?.Dispose();
        }

        await base.DisposeAsync().ConfigureAwait(false);
    }

    private StorageException EndedEarly() =>
        new(StorageErrorKind.Transient, "MEGA download: the storage server ended the transfer early.") { ItemId = new ItemId(_handle) };
}
