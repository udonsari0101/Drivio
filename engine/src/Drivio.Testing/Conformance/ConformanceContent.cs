using System.Security.Cryptography;

namespace Drivio.Testing.Conformance;

/// <summary>
/// Deterministic file content of any length for transfer tests: byte <c>i</c> of the content with seed
/// <c>s</c> is always the same, so a large file can be sent and checked without ever holding it in memory.
/// </summary>
public static class ConformanceContent
{
    /// <summary>The byte at one position of the content of one seed.</summary>
    /// <param name="position">Zero-based position in the content.</param>
    /// <param name="seed">Distinguishes contents from one another.</param>
    /// <returns>The byte.</returns>
    public static byte ByteAt(long position, int seed)
    {
        ulong x = ((ulong)position * 0x9E3779B97F4A7C15UL) ^ ((ulong)(uint)seed * 0xC2B2AE3D27D4EB4FUL);
        x ^= x >> 29;
        x *= 0xBF58476D1CE4E5B9UL;
        x ^= x >> 32;
        return (byte)x;
    }

    /// <summary>The content as an array; for small contents.</summary>
    /// <param name="length">Length in bytes; not negative.</param>
    /// <param name="seed">The content's seed.</param>
    /// <returns>A new array.</returns>
    public static byte[] Create(int length, int seed)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        byte[] bytes = new byte[length];
        Fill(bytes, 0, seed);
        return bytes;
    }

    /// <summary>A forward-only stream over a part of the content, generated while it is read.</summary>
    /// <param name="length">Number of bytes the stream delivers; not negative.</param>
    /// <param name="seed">The content's seed.</param>
    /// <param name="start">Position in the content of the stream's first byte.</param>
    /// <returns>The stream; the caller disposes it.</returns>
    public static Stream OpenRead(long length, int seed, long start = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        return new PatternStream(start, start + length, seed);
    }

    /// <summary>The SHA-256 digest of the first <paramref name="length"/> bytes of a content.</summary>
    /// <param name="length">Number of bytes; not negative.</param>
    /// <param name="seed">The content's seed.</param>
    /// <returns>The digest.</returns>
    public static byte[] Hash(long length, int seed)
    {
        using Stream stream = OpenRead(length, seed);
        return SHA256.HashData(stream);
    }

    internal static void Fill(Span<byte> buffer, long start, int seed)
    {
        for (int i = 0; i < buffer.Length; i++)
        {
            buffer[i] = ByteAt(start + i, seed);
        }
    }

    private sealed class PatternStream(long start, long end, int seed) : Stream
    {
        private long _position = start;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int count = (int)Math.Min(buffer.Length, end - _position);
            Fill(buffer[..count], _position, seed);
            _position += count;
            return count;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
