using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Drivio.Core.Transfer;
using Drivio.Engine.Stores;

namespace Drivio.Engine.Transfer;

/// <summary>
/// Encoding, encryption and decoding of configuration bundles by the rules of <see cref="BundleFormat"/>:
/// UTF-8 JSON without byte-order mark, C# member names, enumerations as names; a protected bundle carries
/// <c>Base64(ciphertext || tag)</c> of the payload's JSON, encrypted with AES-256-GCM under a key derived by
/// PBKDF2-HMAC-SHA256 from the password (Unicode form C), with the header bound as associated data
/// (<see cref="BundleFormat.GetAssociatedData"/>). Pure and thread-safe.
/// </summary>
internal static class BundleCodec
{
    /// <summary>Encodes a bundle as the bytes of its file.</summary>
    public static byte[] Serialize(ConfigurationBundle bundle) => JsonSerializer.SerializeToUtf8Bytes(bundle, StoreJson.Options);

    /// <summary>Encodes a payload as the plaintext of a protected bundle.</summary>
    public static byte[] SerializePayload(BundlePayload payload) => JsonSerializer.SerializeToUtf8Bytes(payload, StoreJson.Options);

    /// <summary>Derives the key of a protected bundle.</summary>
    public static byte[] DeriveKey(string password, ReadOnlySpan<byte> salt, int iterations)
    {
        byte[] passwordBytes = Encoding.UTF8.GetBytes(password.Normalize(NormalizationForm.FormC));
        try
        {
            return Rfc2898DeriveBytes.Pbkdf2(passwordBytes, salt, iterations, HashAlgorithmName.SHA256, BundleFormat.KeyLengthBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
        }
    }

    /// <summary>
    /// Builds a protected bundle: derives the key, encrypts the payload with the header (including salt and
    /// nonce as written) as associated data.
    /// </summary>
    /// <param name="header">The bundle's header members; its payload members are ignored.</param>
    /// <param name="payload">The content to protect.</param>
    /// <param name="password">The password.</param>
    /// <param name="iterations">The iteration count of the key derivation.</param>
    /// <param name="salt">The salt, <see cref="BundleFormat.SaltLengthBytes"/> bytes.</param>
    /// <param name="nonce">The nonce, <see cref="BundleFormat.NonceLengthBytes"/> bytes.</param>
    /// <returns>The complete bundle.</returns>
    public static ConfigurationBundle Protect(
        ConfigurationBundle header, BundlePayload payload, string password, int iterations, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> nonce)
    {
        ConfigurationBundle bundle = header with
        {
            Payload = null,
            ProtectedPayload = null,
            Protection = new BundleProtection
            {
                Kdf = BundleFormat.KdfPbkdf2Sha256,
                Iterations = iterations,
                Salt = Convert.ToBase64String(salt),
                Cipher = BundleFormat.CipherAes256Gcm,
                Nonce = Convert.ToBase64String(nonce),
            },
        };

        byte[] associatedData = Encoding.UTF8.GetBytes(BundleFormat.GetAssociatedData(bundle));
        byte[] plaintext = SerializePayload(payload);
        byte[] key = DeriveKey(password, salt, iterations);
        byte[] output = new byte[plaintext.Length + BundleFormat.TagLengthBytes];
        try
        {
            using var aes = new AesGcm(key, BundleFormat.TagLengthBytes);
            aes.Encrypt(nonce, plaintext, output.AsSpan(0, plaintext.Length), output.AsSpan(plaintext.Length), associatedData);
            return bundle with { ProtectedPayload = Convert.ToBase64String(output) };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <summary>Decrypts the payload of a protected bundle whose header passed <see cref="BundleRules.ValidateHeader"/>.</summary>
    /// <exception cref="CryptographicException">The password is wrong or the bundle was changed (the tag does not match).</exception>
    /// <exception cref="JsonException">The decrypted content is not a payload.</exception>
    public static BundlePayload Unprotect(ConfigurationBundle bundle, string password)
    {
        BundleProtection protection = bundle.Protection ?? throw new ArgumentException("The bundle is not protected.", nameof(bundle));
        byte[] salt = Convert.FromBase64String(protection.Salt);
        byte[] nonce = Convert.FromBase64String(protection.Nonce);
        byte[] data = Convert.FromBase64String(bundle.ProtectedPayload ?? string.Empty);
        if (data.Length <= BundleFormat.TagLengthBytes)
        {
            throw new CryptographicException("The encrypted content is too short.");
        }

        byte[] associatedData = Encoding.UTF8.GetBytes(BundleFormat.GetAssociatedData(bundle));
        byte[] key = DeriveKey(password, salt, protection.Iterations);
        int length = data.Length - BundleFormat.TagLengthBytes;
        byte[] plaintext = new byte[length];
        try
        {
            using var aes = new AesGcm(key, BundleFormat.TagLengthBytes);
            aes.Decrypt(nonce, data.AsSpan(0, length), data.AsSpan(length), plaintext, associatedData);
            return JsonSerializer.Deserialize<BundlePayload>(plaintext, StoreJson.Options)
                ?? throw new JsonException("The decrypted content is empty.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <summary>
    /// Reads a bundle file's bytes into the bundle (the clear payload of a plain bundle included) and checks
    /// its header (<see cref="BundleRules.ValidateHeader"/>).
    /// </summary>
    /// <returns>The bundle, or the first problem with the bytes; when the header is readable but invalid, both.</returns>
    public static (ConfigurationBundle? Bundle, TransferError? Error) Read(ReadOnlySpan<byte> content)
    {
        if (content.Length > BundleFormat.MaxFileSizeBytes)
        {
            return (null, TransferError.Create(TransferErrorKind.TooLarge, "The file is larger than a configuration bundle can be."));
        }

        if (content.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            content = content[3..];
        }

        JsonDocument document;
        try
        {
            var reader = new Utf8JsonReader(content, new JsonReaderOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            document = JsonDocument.ParseValue(ref reader);
        }
        catch (JsonException)
        {
            return (null, TransferError.Create(TransferErrorKind.NotABundle, "The file is not JSON."));
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !TryGetString(root, nameof(ConfigurationBundle.Format), out string? format)
                || !string.Equals(format, BundleFormat.FormatId, StringComparison.Ordinal))
            {
                return (null, BundleRules.ValidateHeader(null));
            }

            BundleHeader? header;
            try
            {
                header = root.Deserialize<BundleHeader>(StoreJson.Options);
            }
            catch (JsonException exception)
            {
                return (null, TransferError.Create(TransferErrorKind.Corrupted, "The bundle's header cannot be read: " + exception.Message));
            }

            if (header is null)
            {
                return (null, BundleRules.ValidateHeader(null));
            }

            var bundle = new ConfigurationBundle
            {
                Format = header.Format ?? string.Empty,
                FormatVersion = header.FormatVersion,
                CreatedUtc = header.CreatedUtc,
                ProductVersion = header.ProductVersion,
                Contents = header.Contents,
                DriveCount = header.DriveCount,
                Protection = header.Protection,
                ProtectedPayload = header.ProtectedPayload,
            };

            // The version decides how the rest is read: check it before the payload.
            if (BundleRules.ValidateHeader(bundle with { Payload = new BundlePayload(), Protection = null, ProtectedPayload = null, Contents = BundleContents.None })
                is { Kind: TransferErrorKind.UnsupportedVersion } versionError)
            {
                return (bundle, versionError);
            }

            if (header.Payload is { ValueKind: not JsonValueKind.Null } payloadElement)
            {
                try
                {
                    bundle = bundle with { Payload = payloadElement.Deserialize<BundlePayload>(StoreJson.Options) };
                }
                catch (JsonException exception)
                {
                    return (bundle, TransferError.Create(TransferErrorKind.Corrupted, "The bundle's content cannot be read: " + exception.Message));
                }
            }

            return (bundle, BundleRules.ValidateHeader(bundle));
        }
    }

    private static bool TryGetString(JsonElement element, string name, out string? value)
    {
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.String)
            {
                value = property.Value.GetString();
                return true;
            }
        }

        value = null;
        return false;
    }

    /// <summary>The bundle with its payload left as JSON, so that a damaged payload does not hide the header.</summary>
    private sealed record BundleHeader
    {
        public string? Format { get; init; }

        public int FormatVersion { get; init; }

        public DateTimeOffset CreatedUtc { get; init; }

        public string? ProductVersion { get; init; }

        public BundleContents Contents { get; init; }

        public int DriveCount { get; init; }

        public BundleProtection? Protection { get; init; }

        public JsonElement? Payload { get; init; }

        public string? ProtectedPayload { get; init; }
    }
}
