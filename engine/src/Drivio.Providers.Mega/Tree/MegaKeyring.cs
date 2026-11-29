using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Drivio.Providers.Mega.Api;
using Drivio.Providers.Mega.Crypto;
using Drivio.Providers.Mega.Session;

namespace Drivio.Providers.Mega.Tree;

/// <summary>
/// The keys that open nodes: the master key (nodes of the account), the share keys of outgoing shares
/// (listed in <c>ok</c>, authenticated against the master key) and of incoming shares (in <c>sk</c>,
/// RSA-encrypted to the account or AES-encrypted with the master key), and the RSA private key. Not
/// thread-safe on its own: the tree's lock guards it.
/// </summary>
internal sealed class MegaKeyring
{
    private readonly Dictionary<string, byte[]> _shareKeys = new(StringComparer.Ordinal);

    public MegaKeyring(MegaSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        MasterKey = session.MasterKey;
        UserHandle = session.UserHandle;
        Rsa = session.Rsa;
    }

    /// <summary>The master key.</summary>
    public byte[] MasterKey { get; }

    /// <summary>The account's user handle.</summary>
    public string UserHandle { get; }

    /// <summary>The RSA private key, when the account has one.</summary>
    public MegaRsaKey? Rsa { get; }

    /// <summary>Forgets every share key (before a full reload).</summary>
    public void ClearShareKeys() => _shareKeys.Clear();

    /// <summary>The share key of a share's top node, when known.</summary>
    public byte[]? GetShareKey(string handle) => _shareKeys.TryGetValue(handle, out byte[]? key) ? key : null;

    /// <summary>
    /// Registers the key of an outgoing share from an <c>ok</c> entry: the key encrypted with the master key
    /// and the handle authentication. Returns <c>false</c> when the entry does not authenticate.
    /// </summary>
    public bool AddOwnShareKey(string handle, string? encryptedKey, string? handleAuth)
    {
        if (handle.Length != 8 || MegaCrypto.UnwrapKey(encryptedKey, MasterKey) is not { Length: MegaCrypto.KeyLength } key)
        {
            return false;
        }

        if (handleAuth is not null && !string.Equals(handleAuth, MegaCrypto.HandleAuth(handle, MasterKey), StringComparison.Ordinal))
        {
            return false;
        }

        _shareKeys[handle] = key;
        return true;
    }

    /// <summary>
    /// Registers the key of an incoming share from the <c>sk</c> member of its top node (or the <c>k</c> of a
    /// share packet): AES-encrypted with the master key when it is one block, RSA-encrypted to the account otherwise.
    /// </summary>
    public bool AddIncomingShareKey(string handle, string? encryptedKey)
    {
        if (!MegaBase64.TryDecode(encryptedKey, out byte[]? data))
        {
            return false;
        }

        byte[]? key = null;
        if (data.Length == MegaCrypto.KeyLength)
        {
            key = MegaCrypto.DecryptEcb(MasterKey, data);
        }
        else if (data.Length > MegaCrypto.FileKeyLength && Rsa is not null)
        {
            try
            {
                byte[] plain = Rsa.Decrypt(data);
                key = plain.Length >= MegaCrypto.KeyLength ? plain[..MegaCrypto.KeyLength] : null;
            }
            catch (CryptographicException)
            {
                key = null;
            }
        }

        if (key is null)
        {
            return false;
        }

        _shareKeys[handle] = key;
        return true;
    }

    /// <summary>
    /// Opens the key field of a node (<c>id:key</c> entries separated by '/'): the entry of the account
    /// (master key or RSA) or of a share whose key is known. <c>null</c> when none opens.
    /// </summary>
    public byte[]? OpenNodeKey(string? field, bool isFile)
    {
        if (string.IsNullOrEmpty(field))
        {
            return null;
        }

        int wanted = isFile ? MegaCrypto.FileKeyLength : MegaCrypto.KeyLength;
        foreach (string part in field.Split('/'))
        {
            int colon = part.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                continue;
            }

            string id = part[..colon];
            byte[]? keyEncryptingKey = string.Equals(id, UserHandle, StringComparison.Ordinal) ? MasterKey : GetShareKey(id);
            if (keyEncryptingKey is null || !MegaBase64.TryDecode(part[(colon + 1)..], out byte[]? data))
            {
                continue;
            }

            if (data.Length == wanted)
            {
                return MegaCrypto.DecryptEcb(keyEncryptingKey, data);
            }

            if (data.Length > MegaCrypto.FileKeyLength && Rsa is not null && ReferenceEquals(keyEncryptingKey, MasterKey))
            {
                try
                {
                    byte[] plain = Rsa.Decrypt(data);
                    if (plain.Length >= wanted)
                    {
                        return plain[..wanted];
                    }
                }
                catch (CryptographicException)
                {
                    // Not a key for this account; try the next entry.
                }
            }
        }

        return null;
    }

    /// <summary>Decodes a node object of the service; <c>null</c> when it lacks a handle or a type.</summary>
    public MegaNode? Decode(JsonElement json, Func<string, MegaNode?> existing)
    {
        if (MegaJson.GetString(json, "h") is not { Length: 8 } handle || MegaJson.GetInt32(json, "t") is not { } type)
        {
            return null;
        }

        if (MegaJson.GetString(json, "su") is { Length: > 0 } && MegaJson.GetString(json, "sk") is { Length: > 0 } shareKey)
        {
            AddIncomingShareKey(handle, shareKey);
        }

        MegaNode? previous = existing(handle);
        var node = new MegaNode
        {
            Handle = handle,
            Parent = MegaJson.GetString(json, "p") is { Length: > 0 } parent ? parent : null,
            Type = type,
            Owner = MegaJson.GetString(json, "u"),
            Size = MegaJson.GetInt64(json, "s") ?? 0,
            Timestamp = MegaJson.GetInt64(json, "ts") ?? 0,
            EncryptedAttributes = MegaJson.GetString(json, "a") ?? string.Empty,
            EncryptedKey = MegaJson.GetString(json, "k") ?? string.Empty,
            ShareUser = MegaJson.GetString(json, "su"),
            ShareAccess = MegaJson.GetString(json, "su") is not null ? MegaJson.GetInt32(json, "r") ?? 0 : null,
            IsOutShare = previous?.IsOutShare ?? false,
            PublicHandle = previous?.PublicHandle,
        };

        if (node.IsAccountRoot)
        {
            return node;
        }

        byte[]? key = OpenNodeKey(node.EncryptedKey, node.IsFile);
        return key is null ? node : WithAttributes(node with { Key = key }, node.EncryptedAttributes);
    }

    /// <summary>The node with new encrypted attributes, decrypted with its key.</summary>
    public static MegaNode WithAttributes(MegaNode node, string encryptedAttributes)
    {
        if (node.Key is null)
        {
            return node with { EncryptedAttributes = encryptedAttributes };
        }

        JsonObject? attributes = MegaCrypto.DecryptAttributes(encryptedAttributes, node.Key);
        string? name = attributes?["n"] is JsonValue value && value.TryGetValue(out string? text) ? text : null;
        string? fingerprint = attributes?["c"] is JsonValue c && c.TryGetValue(out string? cText) ? cText : null;
        long? modified = node.IsFile && MegaFingerprint.TryDecode(fingerprint, out _, out long seconds) ? seconds : null;
        string? restore = attributes?["rr"] is JsonValue rr && rr.TryGetValue(out string? rrText) && rrText.Length == 8 ? rrText : null;
        return node with
        {
            EncryptedAttributes = encryptedAttributes,
            Attributes = attributes,
            Name = string.IsNullOrEmpty(name) ? null : name,
            Fingerprint = fingerprint,
            ModifiedUnix = modified,
            RestoreParent = restore,
        };
    }
}
