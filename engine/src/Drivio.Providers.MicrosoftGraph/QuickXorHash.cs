using System.Buffers.Binary;

namespace Drivio.Providers.MicrosoftGraph;

/// <summary>
/// The QuickXorHash digest Microsoft Graph reports for drive items (<c>file.hashes.quickXorHash</c>), as the
/// service's public documentation describes it: a 160-bit block into which byte <c>i</c> of the content is
/// XORed at bit position <c>(i * 11) mod 160</c> (wrapping around the block), after which the content length is
/// XORed, as a little-endian 64-bit number, into the last eight bytes of the block.
/// </summary>
/// <remarks>
/// Bytes whose positions are equal modulo 160 land at the same shift, so the bytes are first folded into 160
/// accumulators and placed into the block once at the end. Not thread-safe; one instance per content.
/// </remarks>
internal sealed class QuickXorHash
{
    /// <summary>The width of the digest in bytes.</summary>
    public const int HashSize = 20;

    private const int WidthInBits = 160;
    private const int Shift = 11;

    private readonly byte[] _accumulators = new byte[WidthInBits];
    private int _position;
    private long _length;

    /// <summary>Adds content.</summary>
    public void Append(ReadOnlySpan<byte> data)
    {
        int position = _position;
        foreach (byte value in data)
        {
            _accumulators[position] ^= value;
            position = position == WidthInBits - 1 ? 0 : position + 1;
        }

        _position = position;
        _length += data.Length;
    }

    /// <summary>The digest of everything added so far.</summary>
    public byte[] GetHash()
    {
        // The block as three 64-bit cells, bit k of the block being bit (k mod 64) of cell k / 64.
        Span<ulong> cells = stackalloc ulong[3];
        for (int index = 0; index < WidthInBits; index++)
        {
            byte value = _accumulators[index];
            if (value == 0)
            {
                continue;
            }

            int bit = index * Shift % WidthInBits;
            for (int k = 0; k < 8; k++)
            {
                if ((value & (1 << k)) != 0)
                {
                    int position = (bit + k) % WidthInBits;
                    cells[position / 64] ^= 1UL << (position % 64);
                }
            }
        }

        byte[] result = new byte[HashSize];
        BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan(0, 8), cells[0]);
        BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan(8, 8), cells[1]);
        Span<byte> last = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(last, cells[2]);
        last[..4].CopyTo(result.AsSpan(16, 4));

        Span<byte> length = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(length, _length);
        for (int i = 0; i < 8; i++)
        {
            result[HashSize - 8 + i] ^= length[i];
        }

        return result;
    }

    /// <summary>The digest of a whole buffer.</summary>
    public static byte[] Compute(ReadOnlySpan<byte> data)
    {
        var hash = new QuickXorHash();
        hash.Append(data);
        return hash.GetHash();
    }

    /// <summary>The digest of a whole buffer as the service reports it (Base64).</summary>
    public static string ComputeBase64(ReadOnlySpan<byte> data) => Convert.ToBase64String(Compute(data));
}
