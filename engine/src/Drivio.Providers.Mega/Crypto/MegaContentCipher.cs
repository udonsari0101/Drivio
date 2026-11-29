using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace Drivio.Providers.Mega.Crypto;

/// <summary>
/// AES-128-CTR over file content: the counter block is the file's 8-byte nonce followed by the big-endian
/// index of the 16-byte block, so any byte position can be encrypted or decrypted on its own. Encryption
/// and decryption are the same operation. One instance serves one transfer; it is not thread-safe.
/// </summary>
internal sealed class MegaContentCipher : IDisposable
{
    private const int BatchBlocks = 4096;

    private readonly Aes _aes;
    private readonly byte[] _nonce;
    private readonly byte[] _counters = new byte[BatchBlocks * 16];
    private readonly byte[] _stream = new byte[BatchBlocks * 16];

    public MegaContentCipher(ReadOnlySpan<byte> aesKey, ReadOnlySpan<byte> nonce)
    {
        if (nonce.Length != 8)
        {
            throw new CryptographicException("The nonce of a file is eight bytes long.");
        }

        _aes = MegaCrypto.CreateAes(aesKey);
        _nonce = nonce.ToArray();
    }

    /// <summary>XORs the key stream for the absolute byte position <paramref name="position"/> into <paramref name="data"/>.</summary>
    public void Transform(long position, Span<byte> data)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(position);
        while (!data.IsEmpty)
        {
            long block = position / 16;
            int skip = (int)(position % 16);
            int blocks = Math.Min(BatchBlocks, (skip + data.Length + 15) / 16);
            Span<byte> counters = _counters.AsSpan(0, blocks * 16);
            for (int index = 0; index < blocks; index++)
            {
                Span<byte> counter = counters.Slice(index * 16, 16);
                _nonce.CopyTo(counter);
                BinaryPrimitives.WriteUInt64BigEndian(counter[8..], (ulong)(block + index));
            }

            Span<byte> stream = _stream.AsSpan(0, blocks * 16);
            _aes.EncryptEcb(counters, stream, PaddingMode.None);
            int count = Math.Min(data.Length, (blocks * 16) - skip);
            Xor(data[..count], stream.Slice(skip, count));
            data = data[count..];
            position += count;
        }
    }

    public void Dispose() => _aes.Dispose();

    /// <summary>XORs <paramref name="key"/> into <paramref name="data"/>.</summary>
    internal static void Xor(Span<byte> data, ReadOnlySpan<byte> key)
    {
        int index = 0;
        int width = Vector<byte>.Count;
        if (Vector.IsHardwareAccelerated)
        {
            for (; index + width <= data.Length; index += width)
            {
                var value = new Vector<byte>(data[index..]);
                var mask = new Vector<byte>(key[index..]);
                (value ^ mask).CopyTo(data[index..]);
            }
        }

        for (; index < data.Length; index++)
        {
            data[index] ^= key[index];
        }
    }
}
