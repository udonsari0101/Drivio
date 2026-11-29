using System.Diagnostics.CodeAnalysis;

namespace Drivio.Providers.Filen.Crypto;

/// <summary>
/// The keys of one signed-in account: the keys that open metadata, the key new metadata is written with, the
/// key of the name hashes, and the formats this account writes. Immutable and thread-safe.
/// </summary>
/// <remarks>
/// Accounts of authentication versions 1 and 2 have a list of master keys - one per password the account ever
/// had - and write metadata in format <c>002</c> with the master key of the current password. Accounts of
/// version 3 have one data encryption key and write format <c>003</c>. Content is written in encryption version
/// 2 or 3 respectively. Decryption tries the current key first and then every other key, newest first.
/// </remarks>
internal sealed class FilenKeyring
{
    private readonly FilenMetadataKey[] _keys;

    /// <summary>Builds the keyring.</summary>
    /// <param name="authVersion">The account's authentication version.</param>
    /// <param name="currentKey">The key new metadata is encrypted with.</param>
    /// <param name="otherKeys">Further keys that may open older metadata, newest first; duplicates are ignored.</param>
    /// <param name="privateKey">The account's private key (Base64 DER); needed for the name hashes of version 3.</param>
    public FilenKeyring(int authVersion, string currentKey, IEnumerable<string> otherKeys, string? privateKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(currentKey);
        ArgumentNullException.ThrowIfNull(otherKeys);
        AuthVersion = authVersion;
        var keys = new List<FilenMetadataKey> { new(currentKey) };
        var seen = new HashSet<string>(StringComparer.Ordinal) { currentKey };
        foreach (string key in otherKeys)
        {
            if (!string.IsNullOrEmpty(key) && seen.Add(key))
            {
                keys.Add(new FilenMetadataKey(key));
            }
        }

        _keys = [.. keys];
        PrivateKey = privateKey;
        HmacKey = authVersion >= 3 && !string.IsNullOrEmpty(privateKey) ? FilenCrypto.DeriveHmacKey(privateKey) : null;
    }

    /// <summary>The account's authentication version.</summary>
    public int AuthVersion { get; }

    /// <summary>The metadata format this account writes: 2 or 3.</summary>
    public int MetadataVersion => AuthVersion >= 3 ? 3 : 2;

    /// <summary>The content encryption version this account writes: 2 or 3.</summary>
    public int FileVersion => AuthVersion >= 3 ? 3 : 2;

    /// <summary>The key new metadata is encrypted with.</summary>
    public FilenMetadataKey Current => _keys[0];

    /// <summary>Every key, the current one first.</summary>
    public IReadOnlyList<FilenMetadataKey> Keys => _keys;

    /// <summary>The account's private key (Base64 DER), when known.</summary>
    public string? PrivateKey { get; }

    /// <summary>The key of the version 3 name hashes; <c>null</c> for older accounts.</summary>
    public byte[]? HmacKey { get; }

    /// <summary>Encrypts metadata with the account's current key in the account's format.</summary>
    /// <param name="plaintext">The text.</param>
    public string Encrypt(string plaintext) => FilenCrypto.EncryptMetadata(plaintext, Current, MetadataVersion);

    /// <summary>Encrypts a text with a file key in the account's format (name, size and type of a file).</summary>
    /// <param name="plaintext">The text.</param>
    /// <param name="fileKey">The file key.</param>
    public string EncryptWithFileKey(string plaintext, string fileKey) =>
        FilenCrypto.EncryptMetadata(plaintext, new FilenMetadataKey(fileKey), MetadataVersion);

    /// <summary>Decrypts metadata with the first key that opens it.</summary>
    /// <param name="encrypted">The text as stored.</param>
    /// <param name="plaintext">The decrypted text.</param>
    public bool TryDecrypt(string? encrypted, [NotNullWhen(true)] out string? plaintext)
    {
        foreach (FilenMetadataKey key in _keys)
        {
            if (FilenCrypto.TryDecryptMetadata(encrypted, key, out plaintext))
            {
                return true;
            }
        }

        plaintext = null;
        return false;
    }

    /// <summary>The hash the service finds an item by, for a name.</summary>
    /// <param name="name">The item name.</param>
    /// <exception cref="InvalidOperationException">A version 3 account without a private key.</exception>
    public string HashName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (AuthVersion >= 3)
        {
            return FilenCrypto.HashNameHmac(name, HmacKey ?? throw new InvalidOperationException("The account's private key is not known."));
        }

        return FilenCrypto.HashNameLegacy(name);
    }

    /// <summary>A new key for the content of one file.</summary>
    public string NewFileKey() => FilenCrypto.NewFileKey(FileVersion);

    /// <summary>Hides the keys.</summary>
    public override string ToString() => $"FilenKeyring {{ AuthVersion = {AuthVersion}, Keys = {_keys.Length} }}";
}
