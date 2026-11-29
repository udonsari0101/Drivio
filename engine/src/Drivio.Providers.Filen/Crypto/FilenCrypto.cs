using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;

namespace Drivio.Providers.Filen.Crypto;

/// <summary>The login secrets derived from the account password: the key that opens the account's keys, and the password the service sees.</summary>
/// <param name="MasterKey">The derived master key (authentication versions 1 and 2) or key-encryption key (version 3), as text.</param>
/// <param name="LoginPassword">The value sent as the password at login; never the typed password.</param>
internal readonly record struct FilenDerivedCredentials(string MasterKey, string LoginPassword)
{
    /// <summary>Hides both values.</summary>
    public override string ToString() => "FilenDerivedCredentials { (hidden) }";
}

/// <summary>
/// A text key of the metadata formats, with the binary keys derived from it once: the PBKDF2-SHA512 transform of
/// format <c>002</c> and, when the text is 64 hexadecimal digits, the raw key of format <c>003</c>.
/// </summary>
internal sealed class FilenMetadataKey
{
    /// <summary>Derives the binary forms of a text key.</summary>
    /// <param name="text">The key as the service's clients keep it (master key, data encryption key, file key).</param>
    public FilenMetadataKey(string text)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        Text = text;
        Key002 = FilenCrypto.DeriveMetadataKey002(text);
        Key003 = FilenCrypto.IsHexKey(text) ? Convert.FromHexString(text) : null;
    }

    /// <summary>The key as text.</summary>
    public string Text { get; }

    /// <summary>The AES-256 key of format <c>002</c>.</summary>
    public byte[] Key002 { get; }

    /// <summary>The AES-256 key of format <c>003</c>; <c>null</c> when the text is not 64 hexadecimal digits.</summary>
    public byte[]? Key003 { get; }

    /// <summary>Hides the key.</summary>
    public override string ToString() => "FilenMetadataKey { (hidden) }";
}

/// <summary>
/// The cryptographic formats of the Filen service, as its public SDK and API documentation describe them.
/// Pure functions; thread-safe.
/// </summary>
/// <remarks>
/// <para>
/// <b>Login.</b> Authentication version 1: the login password is a fixed chain of digests over the password
/// text and the master key is <see cref="HashFn"/> of it. Version 2: PBKDF2-SHA512 over the password with the
/// account's salt (as UTF-8 text), 200,000 iterations, 64 bytes as hexadecimal text; the first half is the master
/// key, the SHA-512 (hexadecimal) of the second half the login password. Version 3: Argon2id (version 0x13, three
/// passes, 64 MiB, four lanes) over the password with the hexadecimal salt decoded, 64 bytes as hexadecimal text;
/// the first half is the key that opens the account's data encryption key, the second half the login password.
/// </para>
/// <para>
/// <b>Metadata.</b> Format <c>002</c>: AES-256-GCM with the key PBKDF2-SHA512(key, key, 1 iteration, 32 bytes) and
/// a nonce of 12 random characters; the text is "002", the nonce, then Base64 of ciphertext and tag. Format
/// <c>003</c>: AES-256-GCM with the 32-byte key given as 64 hexadecimal digits and a random 12-byte nonce; the
/// text is "003", the nonce in hexadecimal, then Base64 of ciphertext and tag. Text starting with
/// <c>U2FsdGVk</c> is the deprecated passphrase format (OpenSSL "Salted__", MD5 key derivation, AES-256-CBC),
/// read only.
/// </para>
/// <para>
/// <b>Content.</b> Files are split into 1 MiB chunks, each encrypted on its own with AES-256-GCM: a 12-byte nonce,
/// the ciphertext and the 16-byte tag. Encryption version 2 keys are 32 random characters used as their UTF-8
/// bytes, version 3 keys 32 random bytes written as hexadecimal. Version 1 content (AES-256-CBC) is read only.
/// </para>
/// <para>
/// <b>Names.</b> The service finds items by a hash of the lower-cased name: <see cref="HashFn"/> for
/// authentication versions 1 and 2, HMAC-SHA256 with a key derived from the account's private key (HKDF-SHA256,
/// empty salt, info <c>hmac-sha256-key</c>, 32 bytes) for version 3.
/// </para>
/// </remarks>
internal static class FilenCrypto
{
    /// <summary>Plaintext bytes per content chunk.</summary>
    public const int ChunkSize = 1 << 20;

    /// <summary>Nonce bytes in front of every AES-GCM chunk.</summary>
    public const int NonceSize = 12;

    /// <summary>Tag bytes behind every AES-GCM chunk.</summary>
    public const int TagSize = 16;

    /// <summary>Bytes an AES-GCM chunk is longer than its plaintext.</summary>
    public const int ChunkOverhead = NonceSize + TagSize;

    /// <summary>The largest encrypted chunk of any content version (CBC padding of version 1 included).</summary>
    public const int MaxEncryptedChunkSize = ChunkSize + 64;

    /// <summary>Argon2id passes of authentication version 3.</summary>
    public const int Argon2Iterations = 3;

    /// <summary>Argon2id memory of authentication version 3, in KiB.</summary>
    public const int Argon2MemoryKiB = 65536;

    /// <summary>Argon2id lanes of authentication version 3.</summary>
    public const int Argon2Parallelism = 4;

    /// <summary>PBKDF2 iterations of authentication version 2.</summary>
    public const int Pbkdf2Iterations = 200_000;

    /// <summary>The characters of random strings (nonces, keys, upload keys).</summary>
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";

    private const string LegacyPrefix = "U2FsdGVk";

    private static readonly byte[] HmacInfo = "hmac-sha256-key"u8.ToArray();

    private static readonly byte[] SaltedHeader = "Salted__"u8.ToArray();

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    // ------------------------------------------------------------------------------------------ random values

    /// <summary>A string of cryptographically random characters from the service's alphabet (letters, digits, '-' and '_').</summary>
    /// <param name="length">The number of characters.</param>
    public static string RandomString(int length) => RandomNumberGenerator.GetString(Alphabet, length);

    /// <summary><paramref name="byteCount"/> random bytes as lower-case hexadecimal text.</summary>
    /// <param name="byteCount">The number of random bytes.</param>
    public static string RandomHex(int byteCount) => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(byteCount));

    /// <summary>A new key for the content of one file in the given encryption version.</summary>
    /// <param name="version">2 or 3.</param>
    public static string NewFileKey(int version) => version >= 3 ? RandomHex(32) : RandomString(32);

    // ------------------------------------------------------------------------------------------ digests

    /// <summary>SHA-512 of bytes as lower-case hexadecimal text.</summary>
    /// <param name="data">The bytes.</param>
    public static string Sha512Hex(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA512.HashData(data));

    /// <summary>SHA-512 of the UTF-8 bytes of a text, as lower-case hexadecimal text.</summary>
    /// <param name="text">The text.</param>
    public static string Sha512Hex(string text) => Sha512Hex(Encoding.UTF8.GetBytes(text));

    /// <summary>The service's general digest: SHA-1 over the hexadecimal text of SHA-512 of the UTF-8 input, as hexadecimal text.</summary>
    /// <param name="input">The text.</param>
    public static string HashFn(string input) =>
        Convert.ToHexStringLower(SHA1.HashData(Encoding.ASCII.GetBytes(Sha512Hex(input))));

    /// <summary>Whether a text is a 32-byte key in hexadecimal (64 digits).</summary>
    /// <param name="text">The text.</param>
    public static bool IsHexKey(string? text)
    {
        if (text is not { Length: 64 })
        {
            return false;
        }

        foreach (char c in text)
        {
            if (!char.IsAsciiHexDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    // ------------------------------------------------------------------------------------------ login

    /// <summary>Derives the master key (or key-encryption key) and the login password of an account.</summary>
    /// <param name="authVersion">The account's authentication version: 1, 2 or 3.</param>
    /// <param name="password">The typed password.</param>
    /// <param name="salt">The account's salt (unused by version 1).</param>
    /// <exception cref="NotSupportedException">Another authentication version.</exception>
    /// <exception cref="FormatException">A version 3 salt that is not hexadecimal.</exception>
    public static FilenDerivedCredentials Derive(int authVersion, string password, string? salt)
    {
        ArgumentNullException.ThrowIfNull(password);
        return authVersion switch
        {
            1 => DeriveV1(password),
            2 => DeriveV2(password, salt ?? string.Empty),
            3 => DeriveV3(password, salt ?? string.Empty),
            _ => throw new NotSupportedException($"Authentication version {authVersion} is not known."),
        };
    }

    /// <summary>Authentication version 1 (deprecated by the service, kept for old accounts).</summary>
    internal static FilenDerivedCredentials DeriveV1(string password) => new(HashFn(password), HashPasswordV1(password));

    /// <summary>Authentication version 2: PBKDF2-SHA512.</summary>
    internal static FilenDerivedCredentials DeriveV2(string password, string salt)
    {
        byte[] derived = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            Encoding.UTF8.GetBytes(salt),
            Pbkdf2Iterations,
            HashAlgorithmName.SHA512,
            64);
        string hex = Convert.ToHexStringLower(derived);
        return new FilenDerivedCredentials(hex[..64], Sha512Hex(hex[64..]));
    }

    /// <summary>Authentication version 3: Argon2id.</summary>
    internal static FilenDerivedCredentials DeriveV3(string password, string salt)
    {
        byte[] derived = Argon2id(
            Encoding.UTF8.GetBytes(password),
            Convert.FromHexString(salt),
            Argon2Iterations,
            Argon2MemoryKiB,
            Argon2Parallelism,
            64);
        string hex = Convert.ToHexStringLower(derived);
        return new FilenDerivedCredentials(hex[..64], hex[64..]);
    }

    /// <summary>Argon2id, version 0x13, without secret or associated data.</summary>
    internal static byte[] Argon2id(byte[] password, byte[] salt, int iterations, int memoryKiB, int parallelism, int length)
    {
        Argon2Parameters parameters = new Argon2Parameters.Builder(Argon2Parameters.Argon2id)
            .WithVersion(Argon2Parameters.Version13)
            .WithIterations(iterations)
            .WithMemoryAsKB(memoryKiB)
            .WithParallelism(parallelism)
            .WithSalt(salt)
            .Build();
        var generator = new Argon2BytesGenerator();
        generator.Init(parameters);
        byte[] output = new byte[length];
        generator.GenerateBytes(password, output);
        return output;
    }

    /// <summary>
    /// The login password of authentication version 1: SHA-512(SHA-384(SHA-256(SHA-1(p)))) followed by
    /// SHA-512(MD5(MD4(MD2(p)))), every step over the hexadecimal text of the step before.
    /// </summary>
    internal static string HashPasswordV1(string password)
    {
        string first = Sha512Hex(Hex(SHA384.HashData(Ascii(Hex(SHA256.HashData(Ascii(Hex(SHA1.HashData(Encoding.UTF8.GetBytes(password))))))))));
        string second = Sha512Hex(Hex(MD5.HashData(Ascii(Hex(Digest(new MD4Digest(), Ascii(Hex(Digest(new MD2Digest(), Encoding.UTF8.GetBytes(password))))))))));
        return first + second;

        static string Hex(byte[] value) => Convert.ToHexStringLower(value);
        static byte[] Ascii(string value) => Encoding.ASCII.GetBytes(value);
    }

    /// <summary>A BouncyCastle digest over bytes.</summary>
    internal static byte[] Digest(Org.BouncyCastle.Crypto.IDigest digest, byte[] data)
    {
        digest.BlockUpdate(data, 0, data.Length);
        byte[] output = new byte[digest.GetDigestSize()];
        digest.DoFinal(output, 0);
        return output;
    }

    // ------------------------------------------------------------------------------------------ names

    /// <summary>The name hash of authentication versions 1 and 2.</summary>
    /// <param name="name">The item name.</param>
    public static string HashNameLegacy(string name) => HashFn(name.ToLowerInvariant());

    /// <summary>The name hash of authentication version 3: HMAC-SHA256 of the lower-cased name.</summary>
    /// <param name="name">The item name.</param>
    /// <param name="hmacKey">The key from <see cref="DeriveHmacKey"/>.</param>
    public static string HashNameHmac(string name, byte[] hmacKey) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(hmacKey, Encoding.UTF8.GetBytes(name.ToLowerInvariant())));

    /// <summary>The HMAC key of the name hash: HKDF-SHA256 over the private key (DER), empty salt, info <c>hmac-sha256-key</c>.</summary>
    /// <param name="privateKeyBase64">The account's private key as Base64 DER.</param>
    /// <exception cref="FormatException">The key is not Base64.</exception>
    public static byte[] DeriveHmacKey(string privateKeyBase64) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, Convert.FromBase64String(privateKeyBase64), 32, salt: [], info: HmacInfo);

    /// <summary>Creates the RSA-4096 key pair a new account gets: public key SPKI DER and private key PKCS#8 DER, both Base64.</summary>
    public static (string PublicKey, string PrivateKey) GenerateKeyPair()
    {
        using RSA rsa = RSA.Create(4096);
        return (Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo()), Convert.ToBase64String(rsa.ExportPkcs8PrivateKey()));
    }

    // ------------------------------------------------------------------------------------------ metadata

    /// <summary>The AES key of format <c>002</c>: PBKDF2-SHA512 with the key text as password and salt, one iteration, 32 bytes.</summary>
    /// <param name="key">The key text.</param>
    public static byte[] DeriveMetadataKey002(string key)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(key);
        return Rfc2898DeriveBytes.Pbkdf2(bytes, bytes, 1, HashAlgorithmName.SHA512, 32);
    }

    /// <summary>Encrypts a text in the given format with a key; format 3 falls back to 2 when the key is not 64 hexadecimal digits, as the service's clients do.</summary>
    /// <param name="plaintext">The text.</param>
    /// <param name="key">The key.</param>
    /// <param name="version">2 or 3.</param>
    public static string EncryptMetadata(string plaintext, FilenMetadataKey key, int version)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        ArgumentNullException.ThrowIfNull(key);
        return version >= 3 && key.Key003 is { } raw
            ? EncryptMetadata003(plaintext, raw, RandomNumberGenerator.GetBytes(NonceSize))
            : EncryptMetadata002(plaintext, key.Key002, RandomString(NonceSize));
    }

    /// <summary>Format <c>002</c> with a given nonce (tests use fixed ones).</summary>
    internal static string EncryptMetadata002(string plaintext, byte[] aesKey, string nonce)
    {
        byte[] nonceBytes = Encoding.ASCII.GetBytes(nonce);
        if (nonceBytes.Length != NonceSize)
        {
            throw new ArgumentException("The nonce must be twelve characters.", nameof(nonce));
        }

        return "002" + nonce + Convert.ToBase64String(SealGcm(aesKey, nonceBytes, Encoding.UTF8.GetBytes(plaintext)));
    }

    /// <summary>Format <c>003</c> with a given nonce (tests use fixed ones).</summary>
    internal static string EncryptMetadata003(string plaintext, byte[] aesKey, byte[] nonce) =>
        "003" + Convert.ToHexStringLower(nonce) + Convert.ToBase64String(SealGcm(aesKey, nonce, Encoding.UTF8.GetBytes(plaintext)));

    /// <summary>
    /// Decrypts a metadata text with one key. <c>false</c> when the format is unknown or malformed, or the key does
    /// not open it (callers try the next key).
    /// </summary>
    /// <param name="encrypted">The text as stored.</param>
    /// <param name="key">The key to try.</param>
    /// <param name="plaintext">The decrypted text.</param>
    public static bool TryDecryptMetadata(string? encrypted, FilenMetadataKey key, [NotNullWhen(true)] out string? plaintext)
    {
        ArgumentNullException.ThrowIfNull(key);
        plaintext = null;
        if (string.IsNullOrEmpty(encrypted))
        {
            return false;
        }

        if (encrypted.StartsWith(LegacyPrefix, StringComparison.Ordinal))
        {
            return TryDecryptLegacyMetadata(encrypted, key.Text, out plaintext);
        }

        if (encrypted.StartsWith("002", StringComparison.Ordinal))
        {
            if (encrypted.Length < 3 + NonceSize + TagSize)
            {
                return false;
            }

            byte[] nonce = Encoding.UTF8.GetBytes(encrypted.Substring(3, NonceSize));
            return nonce.Length == NonceSize && TryOpenBase64(encrypted.AsSpan(3 + NonceSize), key.Key002, nonce, out plaintext);
        }

        if (encrypted.StartsWith("003", StringComparison.Ordinal))
        {
            if (key.Key003 is null || encrypted.Length < 3 + (2 * NonceSize) + TagSize)
            {
                return false;
            }

            byte[] nonce = new byte[NonceSize];
            if (Convert.FromHexString(encrypted.AsSpan(3, 2 * NonceSize), nonce, out _, out _) != System.Buffers.OperationStatus.Done)
            {
                return false;
            }

            return TryOpenBase64(encrypted.AsSpan(3 + (2 * NonceSize)), key.Key003, nonce, out plaintext);
        }

        return false;
    }

    private static bool TryOpenBase64(ReadOnlySpan<char> base64, byte[] aesKey, byte[] nonce, [NotNullWhen(true)] out string? plaintext)
    {
        plaintext = null;
        byte[] sealedBytes = new byte[(base64.Length * 3 / 4) + 3];
        if (!Convert.TryFromBase64Chars(base64, sealedBytes, out int length) || length < TagSize)
        {
            return false;
        }

        byte[] plain = new byte[length - TagSize];
        try
        {
            using var gcm = new AesGcm(aesKey, TagSize);
            gcm.Decrypt(nonce, sealedBytes.AsSpan(0, length - TagSize), sealedBytes.AsSpan(length - TagSize, TagSize), plain);
        }
        catch (CryptographicException)
        {
            return false;
        }

        return TryUtf8(plain, out plaintext);
    }

    private static bool TryDecryptLegacyMetadata(string encrypted, string passphrase, [NotNullWhen(true)] out string? plaintext)
    {
        plaintext = null;
        byte[] raw = new byte[(encrypted.Length * 3 / 4) + 3];
        if (!Convert.TryFromBase64String(encrypted, raw, out int length))
        {
            return false;
        }

        byte[]? plain = DecryptSaltedCbc(raw.AsSpan(0, length), Encoding.UTF8.GetBytes(passphrase));
        return plain is not null && TryUtf8(plain, out plaintext);
    }

    private static bool TryUtf8(byte[] bytes, [NotNullWhen(true)] out string? text)
    {
        try
        {
            text = StrictUtf8.GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            text = null;
            return false;
        }
    }

    // ------------------------------------------------------------------------------------------ content

    /// <summary>The raw AES key of a file key text in its encryption version.</summary>
    /// <param name="fileKey">The key as stored in the file's metadata.</param>
    /// <param name="version">The file's encryption version.</param>
    /// <exception cref="FormatException">The key does not fit the version.</exception>
    public static byte[] FileKeyBytes(string fileKey, int version)
    {
        ArgumentNullException.ThrowIfNull(fileKey);
        if (version >= 3)
        {
            return IsHexKey(fileKey) ? Convert.FromHexString(fileKey) : throw new FormatException("A version 3 file key is 64 hexadecimal digits.");
        }

        byte[] bytes = Encoding.UTF8.GetBytes(fileKey);
        return bytes.Length == 32 ? bytes : throw new FormatException("A version 1 or 2 file key is 32 characters.");
    }

    /// <summary>
    /// Encrypts one chunk (at most <see cref="ChunkSize"/> bytes) into <paramref name="destination"/>: nonce,
    /// ciphertext, tag. Version 2 nonces are random characters of the service's alphabet, version 3 nonces random bytes.
    /// </summary>
    /// <param name="plaintext">The chunk.</param>
    /// <param name="key">The raw file key (<see cref="FileKeyBytes"/>).</param>
    /// <param name="version">2 or 3.</param>
    /// <param name="destination">Room for <c>plaintext.Length + ChunkOverhead</c> bytes.</param>
    /// <returns>The number of bytes written.</returns>
    public static int EncryptChunk(ReadOnlySpan<byte> plaintext, byte[] key, int version, Span<byte> destination)
    {
        int total = plaintext.Length + ChunkOverhead;
        if (destination.Length < total)
        {
            throw new ArgumentException("The destination is too small.", nameof(destination));
        }

        Span<byte> nonce = destination[..NonceSize];
        if (version >= 3)
        {
            RandomNumberGenerator.Fill(nonce);
        }
        else
        {
            Encoding.ASCII.GetBytes(RandomString(NonceSize), nonce);
        }

        using var gcm = new AesGcm(key, TagSize);
        gcm.Encrypt(nonce, plaintext, destination.Slice(NonceSize, plaintext.Length), destination.Slice(NonceSize + plaintext.Length, TagSize));
        return total;
    }

    /// <summary>
    /// Decrypts one chunk of a file in its encryption version.
    /// </summary>
    /// <param name="encrypted">The chunk as stored.</param>
    /// <param name="fileKey">The file key text.</param>
    /// <param name="version">The file's encryption version (1, 2 or 3).</param>
    /// <returns>The plaintext.</returns>
    /// <exception cref="CryptographicException">The chunk is damaged or the key does not open it.</exception>
    /// <exception cref="FormatException">The key does not fit the version.</exception>
    public static byte[] DecryptChunk(ReadOnlySpan<byte> encrypted, string fileKey, int version)
    {
        if (version <= 1)
        {
            return DecryptLegacyChunk(encrypted, fileKey);
        }

        if (encrypted.Length < ChunkOverhead)
        {
            throw new CryptographicException("The chunk is shorter than its nonce and tag.");
        }

        byte[] key = FileKeyBytes(fileKey, version);
        byte[] plain = new byte[encrypted.Length - ChunkOverhead];
        using var gcm = new AesGcm(key, TagSize);
        gcm.Decrypt(encrypted[..NonceSize], encrypted[NonceSize..^TagSize], encrypted[^TagSize..], plain);
        return plain;
    }

    /// <summary>Content of encryption version 1: OpenSSL "Salted__" form (also Base64-armoured) or plain AES-256-CBC with the key's first 16 bytes as IV.</summary>
    private static byte[] DecryptLegacyChunk(ReadOnlySpan<byte> encrypted, string fileKey)
    {
        byte[] key = Encoding.UTF8.GetBytes(fileKey);
        if (encrypted.StartsWith(SaltedHeader))
        {
            return DecryptSaltedCbc(encrypted, key) ?? throw new CryptographicException("The chunk does not decrypt.");
        }

        if (encrypted.StartsWith("U2FsdGVk"u8))
        {
            byte[] raw = new byte[(encrypted.Length * 3 / 4) + 3];
            if (Convert.TryFromBase64String(Encoding.ASCII.GetString(encrypted), raw, out int length))
            {
                return DecryptSaltedCbc(raw.AsSpan(0, length), key) ?? throw new CryptographicException("The chunk does not decrypt.");
            }

            throw new CryptographicException("The chunk is not valid Base64.");
        }

        if (key.Length != 32 || encrypted.Length % 16 != 0)
        {
            throw new CryptographicException("The chunk is not an AES-256-CBC block sequence of a 32-byte key.");
        }

        using Aes aes = Aes.Create();
        aes.Key = key;
        return aes.DecryptCbc(encrypted, key.AsSpan(0, 16), PaddingMode.PKCS7);
    }

    /// <summary>OpenSSL's passphrase format: "Salted__", 8 salt bytes, AES-256-CBC with key and IV from EVP_BytesToKey (MD5, one round). <c>null</c> when it does not decrypt.</summary>
    private static byte[]? DecryptSaltedCbc(ReadOnlySpan<byte> raw, byte[] passphrase)
    {
        if (raw.Length < 32 || !raw.StartsWith(SaltedHeader) || (raw.Length - 16) % 16 != 0)
        {
            return null;
        }

        (byte[] key, byte[] iv) = EvpBytesToKey(passphrase, raw.Slice(8, 8));
        try
        {
            using Aes aes = Aes.Create();
            aes.Key = key;
            return aes.DecryptCbc(raw[16..], iv, PaddingMode.PKCS7);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    /// <summary>OpenSSL's EVP_BytesToKey with MD5 and one round: a 32-byte key and a 16-byte IV.</summary>
    internal static (byte[] Key, byte[] Iv) EvpBytesToKey(byte[] password, ReadOnlySpan<byte> salt)
    {
        byte[] material = new byte[48];
        byte[] previous = [];
        int filled = 0;
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        while (filled < material.Length)
        {
            md5.AppendData(previous);
            md5.AppendData(password);
            md5.AppendData(salt);
            previous = md5.GetHashAndReset();
            int take = Math.Min(previous.Length, material.Length - filled);
            previous.AsSpan(0, take).CopyTo(material.AsSpan(filled));
            filled += take;
        }

        return (material[..32], material[32..]);
    }

    private static byte[] SealGcm(byte[] key, byte[] nonce, byte[] plaintext)
    {
        byte[] output = new byte[plaintext.Length + TagSize];
        using var gcm = new AesGcm(key, TagSize);
        gcm.Encrypt(nonce, plaintext, output.AsSpan(0, plaintext.Length), output.AsSpan(plaintext.Length, TagSize));
        return output;
    }
}
