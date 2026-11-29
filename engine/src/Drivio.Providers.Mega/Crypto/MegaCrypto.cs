using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Drivio.Providers.Mega.Crypto;

/// <summary>
/// The client-side cryptography of the service, as its public client code documents it: AES-128 in ECB mode
/// for keys, AES-128-CBC with a zero vector for node attributes, the two password-key derivations (the legacy
/// iterated AES construction and PBKDF2-HMAC-SHA512 for version-2 accounts), and the derived values the
/// sign-in sends.
/// </summary>
/// <remarks>Pure functions over byte arrays; every <see cref="Aes"/> object is created and disposed inside a call.</remarks>
internal static class MegaCrypto
{
    /// <summary>The length of every AES key and block the service uses.</summary>
    public const int KeyLength = 16;

    /// <summary>The length of a file key: AES key mixed with the nonce, then nonce and condensed MAC.</summary>
    public const int FileKeyLength = 32;

    private static readonly byte[] LegacyKeySeed =
    [
        0x93, 0xC4, 0x67, 0xE3, 0x7D, 0xB0, 0xC7, 0xA4, 0xD1, 0xBE, 0x3F, 0x81, 0x01, 0x52, 0xCB, 0x56,
    ];

    private static readonly JsonSerializerOptions AttributeJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    /// <summary>Creates an AES object for one 16-byte key.</summary>
    public static Aes CreateAes(ReadOnlySpan<byte> key)
    {
        if (key.Length != KeyLength)
        {
            throw new CryptographicException("A key of the service is 16 bytes long.");
        }

        var aes = Aes.Create();
        aes.Key = key.ToArray();
        return aes;
    }

    /// <summary>Encrypts whole blocks with AES-ECB.</summary>
    public static byte[] EncryptEcb(ReadOnlySpan<byte> key, ReadOnlySpan<byte> data)
    {
        CheckBlocks(data);
        using Aes aes = CreateAes(key);
        return aes.EncryptEcb(data, PaddingMode.None);
    }

    /// <summary>Decrypts whole blocks with AES-ECB.</summary>
    public static byte[] DecryptEcb(ReadOnlySpan<byte> key, ReadOnlySpan<byte> data)
    {
        CheckBlocks(data);
        using Aes aes = CreateAes(key);
        return aes.DecryptEcb(data, PaddingMode.None);
    }

    // ------------------------------------------------------------------ password keys

    /// <summary>
    /// The password key of a legacy (version 1) account: the 16-byte seed encrypted 65,536 times with every
    /// 16-byte slice of the UTF-8 password (zero-padded) as AES key in turn.
    /// </summary>
    public static byte[] DeriveLegacyPasswordKey(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        byte[] bytes = Encoding.UTF8.GetBytes(password);
        int slices = (bytes.Length + KeyLength - 1) / KeyLength;
        var keys = new Aes[slices];
        try
        {
            for (int index = 0; index < slices; index++)
            {
                byte[] slice = new byte[KeyLength];
                bytes.AsSpan(index * KeyLength, Math.Min(KeyLength, bytes.Length - (index * KeyLength))).CopyTo(slice);
                keys[index] = CreateAes(slice);
            }

            byte[] key = (byte[])LegacyKeySeed.Clone();
            Span<byte> next = stackalloc byte[KeyLength];
            for (int round = 0; round < 0x10000; round++)
            {
                foreach (Aes aes in keys)
                {
                    aes.EncryptEcb(key, next, PaddingMode.None);
                    next.CopyTo(key);
                }
            }

            return key;
        }
        finally
        {
            foreach (Aes? aes in keys)
            {
                aes?.Dispose();
            }
        }
    }

    /// <summary>
    /// The user hash a legacy account signs in with: the lower-case e-mail address folded into 16 bytes
    /// (XOR of its big-endian words), encrypted 16,384 times with the password key; words 0 and 2 of the result.
    /// </summary>
    public static string LegacyUserHash(string email, ReadOnlySpan<byte> passwordKey)
    {
        ArgumentNullException.ThrowIfNull(email);
        byte[] text = Encoding.UTF8.GetBytes(email);
        Span<uint> words = stackalloc uint[4];
        Span<byte> word = stackalloc byte[4];
        for (int index = 0; index < text.Length; index += 4)
        {
            word.Clear();
            text.AsSpan(index, Math.Min(4, text.Length - index)).CopyTo(word);
            words[(index / 4) % 4] ^= BinaryPrimitives.ReadUInt32BigEndian(word);
        }

        byte[] hash = new byte[KeyLength];
        for (int index = 0; index < 4; index++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(hash.AsSpan(index * 4), words[index]);
        }

        using (Aes aes = CreateAes(passwordKey))
        {
            Span<byte> next = stackalloc byte[KeyLength];
            for (int round = 0; round < 0x4000; round++)
            {
                aes.EncryptEcb(hash, next, PaddingMode.None);
                next.CopyTo(hash);
            }
        }

        byte[] result = new byte[8];
        hash.AsSpan(0, 4).CopyTo(result);
        hash.AsSpan(8, 4).CopyTo(result.AsSpan(4));
        return MegaBase64.Encode(result);
    }

    /// <summary>
    /// The keys of a version-2 account: PBKDF2-HMAC-SHA512 over the UTF-8 password with the account's salt
    /// and 100,000 iterations, 32 bytes; the first half is the password key, the second half is sent as the
    /// user hash.
    /// </summary>
    public static (byte[] PasswordKey, string UserHash) DeriveV2(string password, ReadOnlySpan<byte> salt)
    {
        ArgumentNullException.ThrowIfNull(password);
        byte[] derived = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, MegaConstants.Pbkdf2Iterations, HashAlgorithmName.SHA512, 32);
        return (derived[..KeyLength], MegaBase64.Encode(derived.AsSpan(KeyLength)));
    }

    // ------------------------------------------------------------------ file keys

    /// <summary>A new random file key: AES key, nonce, and room for the condensed MAC.</summary>
    public static (byte[] AesKey, byte[] Nonce) NewFileKey() => (RandomNumberGenerator.GetBytes(KeyLength), RandomNumberGenerator.GetBytes(8));

    /// <summary>A new random folder key.</summary>
    public static byte[] NewFolderKey() => RandomNumberGenerator.GetBytes(KeyLength);

    /// <summary>Packs a file key the way nodes carry it: (key XOR (nonce, MAC)), nonce, MAC.</summary>
    public static byte[] PackFileKey(ReadOnlySpan<byte> aesKey, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> metaMac)
    {
        byte[] packed = new byte[FileKeyLength];
        nonce.CopyTo(packed.AsSpan(16, 8));
        metaMac.CopyTo(packed.AsSpan(24, 8));
        for (int index = 0; index < KeyLength; index++)
        {
            packed[index] = (byte)(aesKey[index] ^ packed[16 + index]);
        }

        return packed;
    }

    /// <summary>The AES key of a packed file key (first half XOR second half), or the folder key itself.</summary>
    public static byte[] NodeAesKey(ReadOnlySpan<byte> nodeKey)
    {
        if (nodeKey.Length == KeyLength)
        {
            return nodeKey.ToArray();
        }

        if (nodeKey.Length != FileKeyLength)
        {
            throw new CryptographicException("A node key is 16 or 32 bytes long.");
        }

        byte[] key = new byte[KeyLength];
        for (int index = 0; index < KeyLength; index++)
        {
            key[index] = (byte)(nodeKey[index] ^ nodeKey[16 + index]);
        }

        return key;
    }

    /// <summary>The nonce of a packed file key.</summary>
    public static byte[] FileNonce(ReadOnlySpan<byte> fileKey) => fileKey.Slice(16, 8).ToArray();

    /// <summary>The condensed MAC of a packed file key.</summary>
    public static byte[] FileMetaMac(ReadOnlySpan<byte> fileKey) => fileKey.Slice(24, 8).ToArray();

    // ------------------------------------------------------------------ attributes

    /// <summary>
    /// Encrypts node attributes: <c>MEGA</c> followed by compact JSON, padded with zero bytes to whole blocks,
    /// AES-CBC with a zero vector under the node's AES key.
    /// </summary>
    public static string EncryptAttributes(JsonObject attributes, ReadOnlySpan<byte> nodeKey)
    {
        ArgumentNullException.ThrowIfNull(attributes);
        string json = "MEGA" + attributes.ToJsonString(AttributeJson);
        byte[] plain = Encoding.UTF8.GetBytes(json);
        byte[] padded = new byte[(plain.Length + KeyLength - 1) / KeyLength * KeyLength];
        plain.CopyTo(padded, 0);
        using Aes aes = CreateAes(NodeAesKey(nodeKey));
        return MegaBase64.Encode(aes.EncryptCbc(padded, new byte[KeyLength], PaddingMode.None));
    }

    /// <summary>Decrypts node attributes; <c>null</c> when they do not decrypt to <c>MEGA{...}</c> under the key.</summary>
    public static JsonObject? DecryptAttributes(string? encoded, ReadOnlySpan<byte> nodeKey)
    {
        if (!MegaBase64.TryDecode(encoded, out byte[]? data) || data.Length == 0 || data.Length % KeyLength != 0)
        {
            return null;
        }

        byte[] plain;
        using (Aes aes = CreateAes(NodeAesKey(nodeKey)))
        {
            plain = aes.DecryptCbc(data, new byte[KeyLength], PaddingMode.None);
        }

        int end = plain.Length;
        while (end > 0 && plain[end - 1] == 0)
        {
            end--;
        }

        if (end < 6 || plain[0] != (byte)'M' || plain[1] != (byte)'E' || plain[2] != (byte)'G' || plain[3] != (byte)'A' || plain[4] != (byte)'{')
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(plain.AsSpan(4, end - 4)) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ key wrapping

    /// <summary>Encrypts a node key (16 or 32 bytes) with a key-encrypting key, block by block.</summary>
    public static string WrapKey(ReadOnlySpan<byte> nodeKey, ReadOnlySpan<byte> keyEncryptingKey) =>
        MegaBase64.Encode(EncryptEcb(keyEncryptingKey, nodeKey));

    /// <summary>Decrypts a node key wrapped with <see cref="WrapKey"/>; <c>null</c> when the text is not a wrapped key.</summary>
    public static byte[]? UnwrapKey(string? wrapped, ReadOnlySpan<byte> keyEncryptingKey)
    {
        if (!MegaBase64.TryDecode(wrapped, out byte[]? data) || data.Length is not (KeyLength or FileKeyLength))
        {
            return null;
        }

        return DecryptEcb(keyEncryptingKey, data);
    }

    /// <summary>
    /// The authentication value of a share key: the node handle's text written twice (16 characters),
    /// encrypted with the master key. It proves that the share key in the same entry was set by the account.
    /// </summary>
    public static string HandleAuth(string handle, ReadOnlySpan<byte> masterKey)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (handle.Length != 8)
        {
            throw new ArgumentException("A node handle is eight characters long.", nameof(handle));
        }

        byte[] text = Encoding.ASCII.GetBytes(handle + handle);
        return MegaBase64.Encode(EncryptEcb(masterKey, text));
    }

    /// <summary>Whether the session check of a temporary session id holds: the first block encrypted with the master key equals the second.</summary>
    public static bool CheckTemporarySession(ReadOnlySpan<byte> tsid, ReadOnlySpan<byte> masterKey)
    {
        if (tsid.Length != 2 * KeyLength)
        {
            return false;
        }

        byte[] check = EncryptEcb(masterKey, tsid[..KeyLength]);
        return CryptographicOperations.FixedTimeEquals(check, tsid[KeyLength..]);
    }

    private static void CheckBlocks(ReadOnlySpan<byte> data)
    {
        if (data.Length % KeyLength != 0)
        {
            throw new CryptographicException("The data is not a whole number of blocks.");
        }
    }
}
