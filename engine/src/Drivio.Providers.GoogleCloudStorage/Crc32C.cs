using System.Buffers.Binary;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Drivio.Providers.GoogleCloudStorage;

/// <summary>
/// CRC-32C (Castagnoli, reflected polynomial 0x82F63B78, initial value and final XOR 0xFFFFFFFF), the
/// checksum Cloud Storage keeps for every object. Incremental: feed the content in any number of slices.
/// Uses the processor's CRC32C instruction where there is one and a slicing-by-8 table otherwise.
/// </summary>
/// <remarks>Not thread-safe; one instance per content. The check value of "123456789" is 0xE3069283.</remarks>
internal sealed class Crc32C
{
    private const uint Polynomial = 0x82F63B78u;
    private static readonly uint[] Table = BuildTable();
    private uint _state = 0xFFFFFFFFu;

    /// <summary>Creates a checksum over no bytes yet.</summary>
    public Crc32C()
    {
    }

    private Crc32C(uint value, long length)
    {
        _state = ~value;
        Length = length;
    }

    /// <summary>Number of bytes fed so far.</summary>
    public long Length { get; private set; }

    /// <summary>Continues a checksum from its value over the first <paramref name="length"/> bytes (CRC-32C is incremental).</summary>
    public static Crc32C Resume(uint value, long length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        return new Crc32C(value, length);
    }

    /// <summary>The checksum of everything fed so far.</summary>
    public uint Value => ~_state;

    /// <summary>Feeds the next slice of the content.</summary>
    public void Append(ReadOnlySpan<byte> data)
    {
        _state = Update(_state, data);
        Length += data.Length;
    }

    /// <summary>The checksum of the content so far as the service writes it: Base64 of the four bytes in big-endian order.</summary>
    public string ToBase64() => ToBase64(Value);

    /// <summary>Computes the checksum of a whole buffer.</summary>
    public static uint Compute(ReadOnlySpan<byte> data) => ~Update(0xFFFFFFFFu, data);

    /// <summary>Base64 of the four checksum bytes in big-endian order (the service's notation).</summary>
    public static string ToBase64(uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return Convert.ToBase64String(bytes);
    }

    /// <summary>Lower-case hexadecimal of the four checksum bytes in big-endian order (the notation of <see cref="Drivio.Core.Storage.ContentHash"/>).</summary>
    public static string ToHex(uint value) => value.ToString("x8", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Reads the service's Base64 notation; <c>null</c> when the text is not four Base64-encoded bytes.</summary>
    public static uint? FromBase64(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        Span<byte> bytes = stackalloc byte[8];
        return Convert.TryFromBase64String(text, bytes, out int written) && written == 4
            ? BinaryPrimitives.ReadUInt32BigEndian(bytes)
            : null;
    }

    private static uint Update(uint crc, ReadOnlySpan<byte> data)
    {
        if (Sse42.X64.IsSupported)
        {
            while (data.Length >= 8)
            {
                crc = (uint)Sse42.X64.Crc32(crc, BinaryPrimitives.ReadUInt64LittleEndian(data));
                data = data[8..];
            }

            foreach (byte value in data)
            {
                crc = Sse42.Crc32(crc, value);
            }

            return crc;
        }

        if (Crc32.Arm64.IsSupported)
        {
            while (data.Length >= 8)
            {
                crc = Crc32.Arm64.ComputeCrc32C(crc, BinaryPrimitives.ReadUInt64LittleEndian(data));
                data = data[8..];
            }

            foreach (byte value in data)
            {
                crc = Crc32.ComputeCrc32C(crc, value);
            }

            return crc;
        }

        return UpdateWithTable(crc, data);
    }

    /// <summary>The portable path: slicing by eight.</summary>
    internal static uint UpdateWithTable(uint crc, ReadOnlySpan<byte> data)
    {
        uint[] table = Table;
        while (data.Length >= 8)
        {
            uint low = BinaryPrimitives.ReadUInt32LittleEndian(data) ^ crc;
            uint high = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
            crc = table[(7 * 256) + (low & 0xFF)]
                ^ table[(6 * 256) + ((low >> 8) & 0xFF)]
                ^ table[(5 * 256) + ((low >> 16) & 0xFF)]
                ^ table[(4 * 256) + (low >> 24)]
                ^ table[(3 * 256) + (high & 0xFF)]
                ^ table[(2 * 256) + ((high >> 8) & 0xFF)]
                ^ table[256 + ((high >> 16) & 0xFF)]
                ^ table[high >> 24];
            data = data[8..];
        }

        foreach (byte value in data)
        {
            crc = table[(crc ^ value) & 0xFF] ^ (crc >> 8);
        }

        return crc;
    }

    private static uint[] BuildTable()
    {
        var table = new uint[8 * 256];
        for (uint index = 0; index < 256; index++)
        {
            uint crc = index;
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ Polynomial : crc >> 1;
            }

            table[index] = crc;
        }

        for (int slice = 1; slice < 8; slice++)
        {
            for (int index = 0; index < 256; index++)
            {
                uint previous = table[((slice - 1) * 256) + index];
                table[(slice * 256) + index] = (previous >> 8) ^ table[previous & 0xFF];
            }
        }

        return table;
    }
}
