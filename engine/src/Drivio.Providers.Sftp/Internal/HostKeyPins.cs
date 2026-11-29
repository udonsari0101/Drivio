using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Drivio.Providers.Sftp.Internal;

/// <summary>The fingerprints of an SSH host key as the server presented it.</summary>
/// <param name="KeyType">The key type named inside the key (for example <c>ssh-ed25519</c>, <c>ssh-rsa</c>).</param>
/// <param name="Sha256">The unpadded Base64 SHA-256 digest of the key, without the <c>SHA256:</c> prefix.</param>
/// <param name="Md5">The MD5 digest as colon-separated lower-case hex.</param>
/// <param name="Bits">The key size in bits; <c>null</c> when unknown.</param>
internal sealed record HostKeyFingerprint(string KeyType, string Sha256, string Md5, int? Bits)
{
    /// <summary>The usual display form of the SHA-256 fingerprint.</summary>
    public string Sha256Display => "SHA256:" + Sha256;

    /// <summary>Computes the fingerprints of a public-key blob in SSH wire format.</summary>
    public static HostKeyFingerprint FromKeyBlob(ReadOnlySpan<byte> blob, string fallbackType, int? bits)
    {
        string sha256 = Convert.ToBase64String(SHA256.HashData(blob)).TrimEnd('=');
#pragma warning disable CA5351 // MD5 is only the legacy display form of an SSH fingerprint, never used for trust decisions.
        byte[] md5 = MD5.HashData(blob);
#pragma warning restore CA5351
        string md5Text = string.Join(':', md5.Select(static b => b.ToString("x2", CultureInfo.InvariantCulture)));
        return new HostKeyFingerprint(ReadKeyType(blob) ?? fallbackType, sha256, md5Text, bits is > 0 ? bits : null);
    }

    private static string? ReadKeyType(ReadOnlySpan<byte> blob)
    {
        if (blob.Length < 4)
        {
            return null;
        }

        uint length = BinaryPrimitives.ReadUInt32BigEndian(blob);
        if (length == 0 || length > 64 || length > blob.Length - 4)
        {
            return null;
        }

        string type = Encoding.ASCII.GetString(blob.Slice(4, (int)length));
        foreach (char c in type)
        {
            if (c is < '!' or > '~')
            {
                return null;
            }
        }

        return type;
    }
}

/// <summary>
/// The host-key fingerprints accepted for a drive, as stored in its learned setting
/// <see cref="Drivio.Core.Providers.FieldKeys.HostKey"/>: one line per address,
/// <c>host:port key-type SHA256:digest</c>. A line without an address applies to every address of the drive
/// (the form of values written by hand or by older versions). Immutable.
/// </summary>
internal sealed class HostKeyPins
{
    private readonly IReadOnlyList<Entry> _entries;

    private HostKeyPins(IReadOnlyList<Entry> entries) => _entries = entries;

    /// <summary>No fingerprint accepted yet.</summary>
    public static HostKeyPins Empty { get; } = new([]);

    /// <summary>Whether no fingerprint is stored.</summary>
    public bool IsEmpty => _entries.Count == 0;

    /// <summary>Parses the stored value; unreadable lines are ignored.</summary>
    public static HostKeyPins Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return Empty;
        }

        var entries = new List<Entry>();
        foreach (string rawLine in value.Split(['\n', '\r', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string? address = null;
            string? keyType = null;
            string? sha256 = null;
            foreach (string token in rawLine.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (token.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase))
                {
                    sha256 = token["SHA256:".Length..].TrimEnd('=');
                }
                else if (sha256 is null && address is null && keyType is null && LooksLikeAddress(token))
                {
                    address = token.ToLowerInvariant();
                }
                else if (sha256 is null && keyType is null)
                {
                    keyType = token;
                }
            }

            if (!string.IsNullOrEmpty(sha256))
            {
                entries.Add(new Entry(address, keyType, sha256));
            }
        }

        return new HostKeyPins(entries);
    }

    /// <summary>The address key of an endpoint as used in the stored lines.</summary>
    public static string AddressKey(string host, int port)
    {
        string h = host.Contains(':', StringComparison.Ordinal) ? "[" + host + "]" : host;
        return string.Create(CultureInfo.InvariantCulture, $"{h}:{port}").ToLowerInvariant();
    }

    /// <summary>The entry that applies to the address (its own line, else a line without address); <c>null</c> when none.</summary>
    public Entry? ForAddress(string addressKey)
    {
        Entry? wildcard = null;
        foreach (Entry entry in _entries)
        {
            if (entry.Address is null)
            {
                wildcard ??= entry;
            }
            else if (string.Equals(entry.Address, addressKey, StringComparison.Ordinal))
            {
                return entry;
            }
        }

        return wildcard;
    }

    /// <summary>Whether any stored line, for any address, carries this fingerprint.</summary>
    public bool ContainsAnywhere(HostKeyFingerprint fingerprint) =>
        _entries.Any(entry => entry.Matches(fingerprint));

    /// <summary>A copy in which the line of the address carries the fingerprint (an address-less line is kept for other addresses).</summary>
    public HostKeyPins With(string addressKey, HostKeyFingerprint fingerprint)
    {
        var entries = new List<Entry>(_entries.Count + 1);
        foreach (Entry entry in _entries)
        {
            if (!string.Equals(entry.Address, addressKey, StringComparison.Ordinal))
            {
                entries.Add(entry);
            }
        }

        entries.Add(new Entry(addressKey, fingerprint.KeyType, fingerprint.Sha256));
        return new HostKeyPins(entries);
    }

    /// <summary>The stored form.</summary>
    public string Format() => string.Join('\n', _entries.Select(static entry => entry.Format()));

    /// <inheritdoc />
    public override string ToString() => Format();

    private static bool LooksLikeAddress(string token)
    {
        int colon = token.LastIndexOf(':');
        return colon > 0
            && colon < token.Length - 1
            && token.AsSpan(colon + 1).IndexOfAnyExceptInRange('0', '9') < 0;
    }

    /// <summary>One stored fingerprint.</summary>
    /// <param name="Address">The address key it belongs to; <c>null</c> for every address.</param>
    /// <param name="KeyType">The key type, when stored.</param>
    /// <param name="Sha256">The unpadded Base64 SHA-256 digest.</param>
    public sealed record Entry(string? Address, string? KeyType, string Sha256)
    {
        /// <summary>The display form of the stored digest.</summary>
        public string Display => KeyType is null ? "SHA256:" + Sha256 : KeyType + " SHA256:" + Sha256;

        /// <summary>Whether the fingerprint is this one (the key type is informative only: RSA keys sign with several algorithms).</summary>
        public bool Matches(HostKeyFingerprint fingerprint) => string.Equals(Sha256, fingerprint.Sha256, StringComparison.Ordinal);

        internal string Format() => Address is null ? Display : Address + " " + Display;
    }
}
