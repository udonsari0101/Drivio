using System.Buffers.Text;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.OAuth;

/// <summary>A successful answer of a token endpoint. Confidential: <see cref="Token"/> holds the tokens.</summary>
public sealed record OAuthTokenResponse
{
    /// <summary>The tokens. For a refresh that returned no refresh token, <see cref="OAuthToken.RefreshToken"/> is the one that was used.</summary>
    public required OAuthToken Token { get; init; }

    /// <summary>How long the access token is valid from the moment it was requested; <c>null</c> when the service did not say.</summary>
    public TimeSpan? Lifetime { get; init; }

    /// <summary>Whether the service returned a new refresh token in a refresh (rotation).</summary>
    public bool RefreshTokenRotated { get; init; }

    /// <summary>
    /// The other members of the answer as text (account id, user id, API host, data-centre id, ...), keyed by
    /// member name. Members whose name mentions a token, a secret, a password or a code are left out. Not for
    /// logging: a service may put anything here.
    /// </summary>
    public IReadOnlyDictionary<string, string> Properties { get; init; } = ReadOnlyDictionary<string, string>.Empty;

    /// <summary>Hides the tokens.</summary>
    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"OAuthTokenResponse {{ Lifetime = {Lifetime}, Rotated = {RefreshTokenRotated}, Properties = {Properties.Count} }}");
}

/// <summary>Turns the JSON answer of a token endpoint into an <see cref="OAuthTokenResponse"/>.</summary>
internal static class OAuthTokenParser
{
    /// <summary>The longest lifetime taken at face value (ten years); longer values are treated as "does not expire".</summary>
    private static readonly TimeSpan MaxLifetime = TimeSpan.FromDays(3650);

    private static readonly HashSet<string> Excluded = new(StringComparer.OrdinalIgnoreCase)
    {
        "access_token", "refresh_token", "id_token", "token_type", "expires_in", "expires_at", "expires_on", "scope",
        "error", "error_description", "error_uri",
    };

    /// <summary>Reads the error members of an answer: <c>error</c> and a description from the members services use for it.</summary>
    public static (string? Error, string? Description) ReadError(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return (null, null);
        }

        string? error = GetText(root, "error");
        string? description = GetText(root, "error_description") ?? GetText(root, "error_message") ?? GetText(root, "message");
        return (error, description);
    }

    /// <summary>Parses a successful answer.</summary>
    /// <param name="root">The JSON object.</param>
    /// <param name="requestedAt">When the request was sent, by the local clock; lifetimes count from here.</param>
    /// <param name="serverDate">The <c>Date</c> header of the answer, for absolute expiry times; <c>null</c> when absent.</param>
    /// <param name="previousRefreshToken">The refresh token that was used, kept when the answer has none.</param>
    /// <returns>The response, or <c>null</c> when the answer has no access token.</returns>
    public static OAuthTokenResponse? Parse(JsonElement root, DateTimeOffset requestedAt, DateTimeOffset? serverDate, string? previousRefreshToken)
    {
        if (root.ValueKind != JsonValueKind.Object || GetText(root, "access_token") is not { Length: > 0 } access)
        {
            return null;
        }

        TimeSpan? lifetime = null;
        if (GetSeconds(root, "expires_in") is { } seconds)
        {
            lifetime = ToLifetime(seconds);
        }
        else if ((GetSeconds(root, "expires_at") ?? GetSeconds(root, "expires_on")) is { } epoch)
        {
            // An absolute expiry is measured against the server's clock, so that a skewed local clock does not shorten or stretch it.
            lifetime = ToLifetime(epoch - (serverDate ?? requestedAt).ToUnixTimeSeconds());
        }

        string? refresh = GetText(root, "refresh_token");
        string? idToken = GetText(root, "id_token");
        string type = GetText(root, "token_type") is { Length: > 0 } given
            ? string.Equals(given, "bearer", StringComparison.OrdinalIgnoreCase) ? "Bearer" : given
            : "Bearer";

        var token = new OAuthToken
        {
            AccessToken = access,
            RefreshToken = string.IsNullOrEmpty(refresh) ? previousRefreshToken : refresh,
            ExpiresUtc = lifetime is { } valid ? requestedAt + valid : null,
            TokenType = type,
            Scope = GetText(root, "scope"),
            IdToken = idToken,
            Subject = idToken is null ? null : ReadSubject(idToken),
        };

        return new OAuthTokenResponse
        {
            Token = token,
            Lifetime = lifetime,
            RefreshTokenRotated = previousRefreshToken is not null && !string.IsNullOrEmpty(refresh) && !string.Equals(refresh, previousRefreshToken, StringComparison.Ordinal),
            Properties = ReadProperties(root),
        };
    }

    /// <summary>The <c>sub</c> claim of an identity token, read without validation (for display and matching only).</summary>
    internal static string? ReadSubject(string idToken)
    {
        string[] parts = idToken.Split('.');
        if (parts.Length < 2 || !Base64Url.IsValid(parts[1]))
        {
            return null;
        }

        byte[] payload = Base64Url.DecodeFromChars(parts[1]);
        try
        {
            using JsonDocument document = JsonDocument.Parse(payload);
            return document.RootElement.ValueKind == JsonValueKind.Object ? GetText(document.RootElement, "sub") : null;
        }
        catch (JsonException)
        {
            // Not a JSON payload: the token carries no readable subject. The identity token itself is still stored.
            return null;
        }
    }

    /// <summary>A lifetime in seconds: zero or less is "expired now", more than ten years is "does not expire".</summary>
    private static TimeSpan? ToLifetime(long seconds) =>
        seconds <= 0 ? TimeSpan.Zero : seconds > (long)MaxLifetime.TotalSeconds ? null : TimeSpan.FromSeconds(seconds);

    private static ReadOnlyDictionary<string, string> ReadProperties(JsonElement root)
    {
        var properties = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (JsonProperty property in root.EnumerateObject())
        {
            if (Excluded.Contains(property.Name) || IsConfidentialName(property.Name))
            {
                continue;
            }

            string? text = property.Value.ValueKind switch
            {
                JsonValueKind.String => property.Value.GetString(),
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => property.Value.GetRawText(),
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                _ => property.Value.GetRawText(),
            };

            if (text is not null)
            {
                properties[property.Name] = text;
            }
        }

        return properties.AsReadOnly();
    }

    private static bool IsConfidentialName(string name) =>
        name.Contains("token", StringComparison.OrdinalIgnoreCase)
        || name.Contains("secret", StringComparison.OrdinalIgnoreCase)
        || name.Contains("password", StringComparison.OrdinalIgnoreCase)
        || name.Contains("code", StringComparison.OrdinalIgnoreCase)
        || name.Contains("cookie", StringComparison.OrdinalIgnoreCase)
        || name.Contains("key", StringComparison.OrdinalIgnoreCase);

    private static string? GetText(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>A number of seconds given as a JSON number or as numeric text; <c>null</c> otherwise.</summary>
    private static long? GetSeconds(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number)
        {
            if (value.TryGetInt64(out long whole))
            {
                return whole;
            }

            return value.TryGetDouble(out double fraction) && double.IsFinite(fraction)
                ? (long)Math.Clamp(fraction, long.MinValue / 2.0, long.MaxValue / 2.0)
                : null;
        }

        return value.ValueKind == JsonValueKind.String
            && long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed)
            ? parsed
            : null;
    }

    /// <summary>The failure for a success status whose body is not a token answer.</summary>
    public static StorageException MalformedAnswer(OAuthTokenRequestKind request, OAuthServiceDescription service) =>
        new(StorageErrorKind.Transient, $"{request} at {service.ServiceName}: the answer is not a token response.")
        {
            ProviderCode = "invalid.response",
        };
}
