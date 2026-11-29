using System.Security.Cryptography;

namespace Drivio.Providers.Dropbox;

/// <summary>
/// The content hash of the Dropbox service: the content is split into blocks of 4 MiB, each block is hashed
/// with SHA-256, and the SHA-256 of the concatenated block digests is the hash (lower-case hexadecimal).
/// Incremental: bytes may be appended in pieces of any size. Not thread-safe.
/// </summary>
internal sealed class DropboxContentHasher : IDisposable
{
    private readonly IncrementalHash _block = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly IncrementalHash _overall = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly int _blockSize;
    private int _inBlock;
    private long _length;

    /// <summary>Creates a hasher with the service's block size.</summary>
    public DropboxContentHasher()
        : this(DropboxConstants.ContentHashBlockSize)
    {
    }

    /// <summary>Creates a hasher with another block size (tests only).</summary>
    internal DropboxContentHasher(int blockSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(blockSize);
        _blockSize = blockSize;
    }

    /// <summary>Number of bytes hashed so far.</summary>
    public long Length => _length;

    /// <summary>Adds bytes.</summary>
    public void Append(ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            int take = Math.Min(_blockSize - _inBlock, data.Length);
            _block.AppendData(data[..take]);
            _inBlock += take;
            _length += take;
            data = data[take..];
            if (_inBlock == _blockSize)
            {
                FlushBlock();
            }
        }
    }

    /// <summary>Finishes the hash and returns it as lower-case hexadecimal; the hasher starts over afterwards.</summary>
    public string Finish()
    {
        if (_inBlock > 0)
        {
            FlushBlock();
        }

        string result = Convert.ToHexStringLower(_overall.GetHashAndReset());
        _length = 0;
        return result;
    }

    /// <summary>The hash of a complete byte sequence.</summary>
    public static string Compute(ReadOnlySpan<byte> content)
    {
        using var hasher = new DropboxContentHasher();
        hasher.Append(content);
        return hasher.Finish();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _block.Dispose();
        _overall.Dispose();
    }

    private void FlushBlock()
    {
        Span<byte> digest = stackalloc byte[32];
        _block.GetHashAndReset(digest);
        _overall.AppendData(digest);
        _inBlock = 0;
    }
}
