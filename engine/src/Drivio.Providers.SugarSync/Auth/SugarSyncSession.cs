using System.Globalization;
using System.Text;
using System.Text.Json;
using Drivio.Core.Providers;

namespace Drivio.Providers.SugarSync.Auth;

/// <summary>
/// What a sign-in yields and is kept in the drive's secret store under <see cref="ProviderSecretKeys.Session"/>
/// in this package's own format: the refresh token (the address the refresh-token resource answered with), the
/// current access token with its expiry, and the address of the signed-in user. Confidential.
/// </summary>
/// <remarks>
/// A saved session belongs to one account and one application registration (<see cref="Fingerprint"/>); it is
/// ignored as soon as either changes. With a usable session the password is not needed to connect.
/// </remarks>
internal sealed record SugarSyncSession
{
    private const int FormatVersion = 1;

    /// <summary>The digest of account and registration (<see cref="SugarSyncRegistration.Fingerprint"/>).</summary>
    public required string Fingerprint { get; init; }

    /// <summary>The refresh token.</summary>
    public required string RefreshToken { get; init; }

    /// <summary>The access token; <c>null</c> when none is saved.</summary>
    public string? AccessToken { get; init; }

    /// <summary>When the access token expires (local clock, UTC).</summary>
    public DateTimeOffset? AccessExpiresUtc { get; init; }

    /// <summary>The path of the user resource (<c>/user/566494</c>).</summary>
    public string? UserPath { get; init; }

    /// <summary>Reads the saved session of a drive; <c>null</c> when there is none, it is unreadable or it belongs to another account or registration.</summary>
    public static SugarSyncSession? Load(ISecretAccessor secrets, string fingerprint)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        string? text = secrets.Get(SugarSyncConstants.SessionSecretKey);
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(text);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("v", out JsonElement version) || version.ValueKind != JsonValueKind.Number || version.GetInt32() != FormatVersion
                || String(root, "fingerprint") is not { } saved || !string.Equals(saved, fingerprint, StringComparison.Ordinal)
                || String(root, "refresh") is not { } refresh)
            {
                return null;
            }

            DateTimeOffset? expires = DateTimeOffset.TryParse(
                String(root, "expires"),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out DateTimeOffset parsed)
                ? parsed
                : null;
            return new SugarSyncSession
            {
                Fingerprint = saved,
                RefreshToken = refresh,
                AccessToken = String(root, "access"),
                AccessExpiresUtc = expires,
                UserPath = String(root, "user"),
            };
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>Writes the session to the drive's secret store, replacing an earlier one.</summary>
    public void Save(ISecretAccessor secrets)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", FormatVersion);
            writer.WriteString("fingerprint", Fingerprint);
            writer.WriteString("refresh", RefreshToken);
            if (AccessToken is not null)
            {
                writer.WriteString("access", AccessToken);
            }

            if (AccessExpiresUtc is { } expires)
            {
                writer.WriteString("expires", expires.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
            }

            if (UserPath is not null)
            {
                writer.WriteString("user", UserPath);
            }

            writer.WriteEndObject();
        }

        secrets.Set(SugarSyncConstants.SessionSecretKey, Encoding.UTF8.GetString(buffer.ToArray()));
    }

    /// <summary>Removes the saved session of a drive.</summary>
    public static void Clear(ISecretAccessor secrets)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        secrets.Set(SugarSyncConstants.SessionSecretKey, null);
    }

    /// <summary>Hides the tokens.</summary>
    public override string ToString() =>
        $"SugarSyncSession {{ AccessExpiresUtc = {AccessExpiresUtc:O}, HasAccessToken = {AccessToken is not null} }}";

    private static string? String(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? text
            : null;
}
