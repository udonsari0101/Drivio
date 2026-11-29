using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

namespace Drivio.Providers.Mega.Crypto;

/// <summary>
/// The file fingerprint the service's clients keep in the <c>c</c> attribute of a file: a 16-byte sampled
/// CRC of the content, followed by the modification time (a length byte, then that many little-endian
/// bytes of the Unix time in seconds), all URL-safe Base64. It is how the service's clients store a file's
/// modification time.
/// </summary>
internal static class MegaFingerprint
{
    /// <summary>The length of the CRC part.</summary>
    public const int CrcLength = 16;

    /// <summary>Content up to this size is fingerprinted by quarters; above it, by 32 samples of 64 bytes per quarter.</summary>
    public const long SmallLimit = 8192;

    /// <summary>The number of sampled blocks per quarter of a large file.</summary>
    public const int SampleBlocks = 32;

    /// <summary>The length of one sampled block.</summary>
    public const int SampleLength = 64;

    /// <summary>Encodes a fingerprint.</summary>
    public static string Encode(ReadOnlySpan<byte> crc, long modifiedUnixSeconds)
    {
        if (crc.Length != CrcLength)
        {
            throw new ArgumentException("The CRC part of a fingerprint is 16 bytes long.", nameof(crc));
        }

        Span<byte> buffer = stackalloc byte[CrcLength + 9];
        crc.CopyTo(buffer);
        ulong value = (ulong)Math.Max(0, modifiedUnixSeconds);
        int length = 0;
        while (value != 0)
        {
            buffer[CrcLength + 1 + length] = (byte)value;
            value >>= 8;
            length++;
        }

        buffer[CrcLength] = (byte)length;
        return MegaBase64.Encode(buffer[..(CrcLength + 1 + length)]);
    }

    /// <summary>Reads a fingerprint; <c>false</c> for text that is not one.</summary>
    public static bool TryDecode(string? text, [NotNullWhen(true)] out byte[]? crc, out long modifiedUnixSeconds)
    {
        crc = null;
        modifiedUnixSeconds = 0;
        if (!MegaBase64.TryDecode(text, out byte[]? data) || data.Length < CrcLength + 1)
        {
            return false;
        }

        int length = data[CrcLength];
        if (length > 8 || data.Length < CrcLength + 1 + length)
        {
            return false;
        }

        ulong value = 0;
        for (int index = length - 1; index >= 0; index--)
        {
            value = (value << 8) | data[CrcLength + 1 + index];
        }

        if (value > long.MaxValue)
        {
            return false;
        }

        crc = data[..CrcLength];
        modifiedUnixSeconds = (long)value;
        return true;
    }

    /// <summary>The byte ranges of the content the CRC part depends on, in ascending order, for content of <paramref name="length"/> bytes.</summary>
    public static IReadOnlyList<(long Offset, int Length)> SampleRanges(long length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (length <= SmallLimit)
        {
            return length == 0 ? [] : [(0, (int)length)];
        }

        var ranges = new List<(long, int)>(4 * SampleBlocks);
        for (int quarter = 0; quarter < 4; quarter++)
        {
            for (int block = 0; block < SampleBlocks; block++)
            {
                ranges.Add((SampleOffset(length, quarter, block), SampleLength));
            }
        }

        ranges.Sort((left, right) => left.Item1.CompareTo(right.Item1));
        return ranges;
    }

    /// <summary>The offset of one sampled block of a large file.</summary>
    public static long SampleOffset(long length, int quarter, int block) =>
        (long)((UInt128)(ulong)(length - SampleLength) * (ulong)((quarter * SampleBlocks) + block) / (4 * SampleBlocks - 1));

    /// <summary>Computes the CRC part from the content (small content) or a reader of sampled blocks.</summary>
    public static byte[] ComputeCrc(long length, Func<long, int, ReadOnlySpan<byte>> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        byte[] crc = new byte[CrcLength];
        if (length == 0)
        {
            return crc;
        }

        if (length <= CrcLength)
        {
            read(0, (int)length).CopyTo(crc);
            return crc;
        }

        if (length <= SmallLimit)
        {
            ReadOnlySpan<byte> content = read(0, (int)length);
            for (int quarter = 0; quarter < 4; quarter++)
            {
                int begin = (int)(quarter * length / 4);
                int end = (int)((quarter + 1) * length / 4);
                BinaryPrimitives.WriteUInt32BigEndian(crc.AsSpan(quarter * 4), Crc32.Compute(content[begin..end]));
            }

            return crc;
        }

        for (int quarter = 0; quarter < 4; quarter++)
        {
            uint state = Crc32.Start;
            for (int block = 0; block < SampleBlocks; block++)
            {
                state = Crc32.Update(state, read(SampleOffset(length, quarter, block), SampleLength));
            }

            BinaryPrimitives.WriteUInt32BigEndian(crc.AsSpan(quarter * 4), Crc32.Finish(state));
        }

        return crc;
    }
}

/// <summary>
/// Collects the bytes the fingerprint needs while content streams by, so that an upload computes the
/// fingerprint without reading the content twice. Pieces may be fed again (a part sent a second time).
/// </summary>
internal sealed class MegaFingerprintBuilder
{
    private readonly long _length;
    private readonly IReadOnlyList<(long Offset, int Length)> _ranges;
    private readonly Dictionary<long, byte[]> _samples = [];
    private long _covered;

    public MegaFingerprintBuilder(long length)
    {
        _length = length;
        _ranges = MegaFingerprint.SampleRanges(length);
        foreach ((long offset, int count) in _ranges)
        {
            _samples.TryAdd(offset, new byte[count]);
        }
    }

    /// <summary>Feeds the bytes of the content that start at <paramref name="position"/>.</summary>
    public void Append(long position, ReadOnlySpan<byte> data)
    {
        long start = position;
        long end = start + data.Length;
        foreach ((long offset, int count) in _ranges)
        {
            if (offset >= end)
            {
                break;
            }

            long from = Math.Max(offset, start);
            long to = Math.Min(offset + count, end);
            if (from < to)
            {
                data.Slice((int)(from - start), (int)(to - from)).CopyTo(_samples[offset].AsSpan((int)(from - offset)));
            }
        }

        if (start <= _covered && end > _covered)
        {
            _covered = end;
        }
    }

    /// <summary>The fingerprint of the content with the given modification time.</summary>
    public string Build(long modifiedUnixSeconds)
    {
        if (_covered != _length)
        {
            throw new InvalidOperationException("The fingerprint needs the whole content.");
        }

        byte[] crc = MegaFingerprint.ComputeCrc(_length, (offset, count) => _samples[offset].AsSpan(0, count));
        return MegaFingerprint.Encode(crc, modifiedUnixSeconds);
    }
}

/// <summary>CRC-32 (IEEE 802.3, reflected, initial and final value all ones), as the fingerprint uses it.</summary>
internal static class Crc32
{
    /// <summary>The state before any byte.</summary>
    public const uint Start = 0xFFFFFFFFu;

    private static readonly uint[] Table = BuildTable();

    /// <summary>The CRC of one span.</summary>
    public static uint Compute(ReadOnlySpan<byte> data) => Finish(Update(Start, data));

    /// <summary>Feeds bytes into a running state.</summary>
    public static uint Update(uint state, ReadOnlySpan<byte> data)
    {
        foreach (byte value in data)
        {
            state = Table[(state ^ value) & 0xFF] ^ (state >> 8);
        }

        return state;
    }

    /// <summary>The CRC of a running state.</summary>
    public static uint Finish(uint state) => state ^ 0xFFFFFFFFu;

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint index = 0; index < 256; index++)
        {
            uint value = index;
            for (int bit = 0; bit < 8; bit++)
            {
                value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
            }

            table[index] = value;
        }

        return table;
    }
}
