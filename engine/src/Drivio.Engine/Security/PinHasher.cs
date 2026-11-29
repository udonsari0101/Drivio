using System.Security.Cryptography;
using System.Text;
using Drivio.Core.Security;

namespace Drivio.Engine.Security;

/// <summary>
/// The PIN verifier of the application lock (<see cref="PinVerifier"/>): PBKDF2 with HMAC-SHA-256 over the
/// UTF-8 bytes of the PIN, a random salt of <see cref="PinVerifier.SaltLengthBytes"/> bytes, producing
/// <see cref="PinVerifier.HashLengthBytes"/> bytes; verification derives again and compares in constant
/// time. The verifier itself is kept in the DPAPI-protected application scope of the secret store. Pure and
/// thread-safe.
/// </summary>
internal static class PinHasher
{
    /// <summary>Derives the hash of a PIN.</summary>
    public static byte[] Derive(string pin, ReadOnlySpan<byte> salt, int iterations)
    {
        byte[] pinBytes = Encoding.UTF8.GetBytes(pin);
        try
        {
            return Rfc2898DeriveBytes.Pbkdf2(pinBytes, salt, iterations, HashAlgorithmName.SHA256, PinVerifier.HashLengthBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pinBytes);
        }
    }

    /// <summary>Creates the verifier of a new PIN with a fresh random salt.</summary>
    public static PinVerifier Create(string pin, int iterations, DateTimeOffset createdUtc)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(PinVerifier.SaltLengthBytes);
        return Create(pin, iterations, createdUtc, salt);
    }

    /// <summary>Creates the verifier of a PIN with a given salt (known-answer tests).</summary>
    public static PinVerifier Create(string pin, int iterations, DateTimeOffset createdUtc, ReadOnlySpan<byte> salt)
    {
        byte[] hash = Derive(pin, salt, iterations);
        try
        {
            return new PinVerifier
            {
                Algorithm = PinVerifier.Pbkdf2Sha256,
                Iterations = iterations,
                Salt = Convert.ToBase64String(salt),
                Hash = Convert.ToBase64String(hash),
                CreatedUtc = createdUtc,
            };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(hash);
        }
    }

    /// <summary>Tells whether a stored verifier can be used: the known algorithm, enough iterations, salt and hash of the right lengths.</summary>
    public static bool IsUsable(PinVerifier? verifier)
    {
        if (verifier is null
            || !string.Equals(verifier.Algorithm, PinVerifier.Pbkdf2Sha256, StringComparison.Ordinal)
            || verifier.Iterations < PinVerifier.MinIterations)
        {
            return false;
        }

        Span<byte> buffer = stackalloc byte[64];
        return Convert.TryFromBase64String(verifier.Salt ?? string.Empty, buffer, out int saltLength) && saltLength == PinVerifier.SaltLengthBytes
            && Convert.TryFromBase64String(verifier.Hash ?? string.Empty, buffer, out int hashLength) && hashLength == PinVerifier.HashLengthBytes;
    }

    /// <summary>Checks a PIN against a usable verifier.</summary>
    public static bool Verify(string pin, PinVerifier verifier)
    {
        byte[] salt = Convert.FromBase64String(verifier.Salt);
        byte[] expected = Convert.FromBase64String(verifier.Hash);
        byte[] actual = Derive(pin, salt, verifier.Iterations);
        try
        {
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(actual);
        }
    }
}
