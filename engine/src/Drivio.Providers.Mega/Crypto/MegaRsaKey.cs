using System.Numerics;
using System.Security.Cryptography;

namespace Drivio.Providers.Mega.Crypto;

/// <summary>
/// The account's RSA private key, as the sign-in hands it out: four multi-precision integers (two-byte bit
/// count, then the big-endian magnitude) - the primes <c>p</c> and <c>q</c>, the private exponent <c>d</c>
/// and the CRT coefficient <c>u</c> - encrypted with the master key. Used for the raw decryption of the
/// session id and of share keys sent to the account.
/// </summary>
internal sealed class MegaRsaKey
{
    private readonly BigInteger _modulus;
    private readonly BigInteger _exponent;

    private MegaRsaKey(BigInteger p, BigInteger q, BigInteger d)
    {
        _modulus = p * q;
        _exponent = d;
        ModulusBytes = (int)((_modulus.GetBitLength() + 7) / 8);
    }

    /// <summary>The length of the modulus in bytes.</summary>
    public int ModulusBytes { get; }

    /// <summary>Reads the decrypted private key; <c>null</c> when it is not four well-formed integers.</summary>
    public static MegaRsaKey? TryParse(ReadOnlySpan<byte> privateKey)
    {
        var values = new BigInteger[4];
        int position = 0;
        for (int index = 0; index < values.Length; index++)
        {
            if (!TryReadInteger(privateKey, ref position, out values[index]))
            {
                return null;
            }
        }

        BigInteger p = values[0];
        BigInteger q = values[1];
        BigInteger d = values[2];
        if (p <= BigInteger.One || q <= BigInteger.One || d <= BigInteger.One)
        {
            return null;
        }

        return new MegaRsaKey(p, q, d);
    }

    /// <summary>Decrypts the private key with the master key and reads it.</summary>
    public static MegaRsaKey? TryDecrypt(string? encryptedPrivateKey, ReadOnlySpan<byte> masterKey)
    {
        if (!MegaBase64.TryDecode(encryptedPrivateKey, out byte[]? data) || data.Length == 0 || data.Length % MegaCrypto.KeyLength != 0)
        {
            return null;
        }

        byte[] plain = MegaCrypto.DecryptEcb(masterKey, data);
        try
        {
            return TryParse(plain);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>
    /// Raw RSA decryption (no padding) of a value given as one multi-precision integer. Returns the
    /// plaintext as its minimal big-endian magnitude.
    /// </summary>
    /// <exception cref="CryptographicException">The value is not a well-formed integer below the modulus.</exception>
    public byte[] Decrypt(ReadOnlySpan<byte> encryptedInteger)
    {
        int position = 0;
        if (!TryReadInteger(encryptedInteger, ref position, out BigInteger cipher) || cipher >= _modulus)
        {
            throw new CryptographicException("The encrypted value is not an integer below the modulus.");
        }

        BigInteger plain = BigInteger.ModPow(cipher, _exponent, _modulus);
        return plain.IsZero ? [0] : plain.ToByteArray(isUnsigned: true, isBigEndian: true);
    }

    /// <summary>Reads one multi-precision integer at <paramref name="position"/>.</summary>
    internal static bool TryReadInteger(ReadOnlySpan<byte> data, ref int position, out BigInteger value)
    {
        value = BigInteger.Zero;
        if (data.Length - position < 2)
        {
            return false;
        }

        int bits = (data[position] << 8) | data[position + 1];
        int length = (bits + 7) / 8;
        if (bits == 0 || data.Length - position - 2 < length)
        {
            return false;
        }

        value = new BigInteger(data.Slice(position + 2, length), isUnsigned: true, isBigEndian: true);
        position += 2 + length;
        return true;
    }
}
