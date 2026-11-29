using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using Drivio.Providers.Mega.Crypto;

namespace Drivio.Providers.Mega.Session;

/// <summary>
/// A signed-in session: the session id, the account's master key, its user handle and e-mail address, and
/// the RSA private key (for accounts that have one). Confidential; never logged.
/// </summary>
internal sealed class MegaSession
{
    private const int StoredVersion = 1;

    public required string SessionId { get; init; }

    public required byte[] MasterKey { get; init; }

    public required string UserHandle { get; init; }

    /// <summary>The account's e-mail address, lower case.</summary>
    public required string Email { get; init; }

    /// <summary>The RSA private key; <c>null</c> for accounts without one.</summary>
    public MegaRsaKey? Rsa { get; init; }

    /// <summary>
    /// The form in which the session is kept in the drive's secrets (<c>ProviderSecretKeys.Session</c>): the
    /// session id, the master key and the account it belongs to. Never the password; the RSA key is read
    /// again from the service when the session is resumed.
    /// </summary>
    public string ToStored() => new JsonObject
    {
        ["v"] = StoredVersion,
        ["e"] = Email,
        ["u"] = UserHandle,
        ["sid"] = SessionId,
        ["mk"] = MegaBase64.Encode(MasterKey),
    }.ToJsonString();

    /// <summary>Reads a stored session; <c>false</c> for anything that is not one.</summary>
    public static bool TryParseStored(string? text, [NotNullWhen(true)] out StoredSession? stored)
    {
        stored = null;
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        try
        {
            if (JsonNode.Parse(text) is not JsonObject json
                || json["v"]?.GetValue<int>() != StoredVersion
                || json["e"]?.GetValue<string>() is not { Length: > 0 } email
                || json["u"]?.GetValue<string>() is not { Length: > 0 } user
                || json["sid"]?.GetValue<string>() is not { Length: > 0 } sid
                || !MegaBase64.TryDecode(json["mk"]?.GetValue<string>(), out byte[]? masterKey)
                || masterKey.Length != MegaCrypto.KeyLength)
            {
                return false;
            }

            stored = new StoredSession(email, user, sid, masterKey);
            return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
        {
            return false;
        }
    }

    /// <summary>A session as read from the secrets, before the service confirmed it.</summary>
    internal sealed record StoredSession(string Email, string UserHandle, string SessionId, byte[] MasterKey)
    {
        /// <summary>Hides the session and the key.</summary>
        public override string ToString() => "StoredSession";
    }

    /// <summary>Hides the session and the keys.</summary>
    public override string ToString() => "MegaSession";
}
