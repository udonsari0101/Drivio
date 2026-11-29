using System.Globalization;
using Drivio.Core.Storage;

namespace Drivio.Providers.Premiumize.Api;

/// <summary>
/// Maps the service's failures onto the storage error taxonomy. The service answers business failures with
/// HTTP 200 and an envelope <c>{"status":"error","message":...,"code":...}</c>; the documented codes are
/// grouped as transient, semi-permanent, permanent and unknown (HTTP 500).
/// </summary>
/// <remarks>
/// The documentation lists codes, not situations: it does not say which code a taken name, a name the service
/// refuses or a full storage produce. For those the message is read as well (<see cref="KindOf"/>); that part
/// is inferred and could only be checked against the in-process fake. Answers without a <c>code</c> (older
/// deployments) are classified by their message alone.
/// </remarks>
internal static class PremiumizeErrors
{
    /// <summary>The error code of a missing, invalid or expired access token.</summary>
    public const string AuthenticationFailed = "authentication_failed";

    /// <summary>The kind of a failure envelope.</summary>
    /// <param name="code">The <c>code</c> member; <c>null</c> when the answer has none.</param>
    /// <param name="message">The <c>message</c> member.</param>
    public static StorageErrorKind KindOf(string? code, string? message)
    {
        string text = message ?? string.Empty;
        switch (code)
        {
            case "not_found":
                return StorageErrorKind.NotFound;
            case AuthenticationFailed:
                return StorageErrorKind.AuthenticationRequired;
            case "permission_denied":
                return StorageErrorKind.AccessDenied;
            case "rate_limit_reached":
                return StorageErrorKind.Throttled;
            case "account_limit_reached":
                // Fair-use or booster points or the active-job count; storage that is full reads as such.
                return MentionsStorage(text) ? StorageErrorKind.QuotaExceeded : StorageErrorKind.TransferLimitExceeded;
            case "service_limit_reached":
                return StorageErrorKind.TransferLimitExceeded;
            case "link_generation_failed" or "transient_error" or "service_down" or "semi_permanent_error" or "unknown_error":
                return StorageErrorKind.Transient;
            case "service_unsupported":
                return StorageErrorKind.NotSupported;
            case "invalid_request":
                return Contains(text, "exist") ? StorageErrorKind.AlreadyExists
                    : MentionsName(text) ? StorageErrorKind.InvalidName
                    : StorageErrorKind.Unknown;
            case "permanent_error":
                return StorageErrorKind.Unknown;
            case null or "":
                return KindOfMessage(text);
            default:
                // A code the documentation does not list yet: what the message says, otherwise not retried.
                return KindOfMessage(text);
        }
    }

    /// <summary>Builds the failure of an error envelope.</summary>
    /// <param name="code">The <c>code</c> member.</param>
    /// <param name="message">The <c>message</c> member.</param>
    /// <param name="method">The API method, for the diagnostic message.</param>
    /// <param name="item">The item the request was about.</param>
    /// <param name="httpStatus">The HTTP status of the answer.</param>
    public static StorageException FromEnvelope(string? code, string? message, string method, ItemId? item, int httpStatus = 200)
    {
        StorageErrorKind kind = KindOf(code, message);
        string text = Trim(message);
        string codeText = string.IsNullOrWhiteSpace(code) ? httpStatus.ToString(CultureInfo.InvariantCulture) : Trim(code);
        return new StorageException(
            kind,
            string.Create(CultureInfo.InvariantCulture, $"Premiumize.me {method} failed ({codeText}){(text.Length > 0 ? ": " + text : string.Empty)}."))
        {
            ProviderCode = codeText,
            ProviderMessage = text.Length > 0 ? text : null,
            ItemId = item,
        };
    }

    /// <summary>The service's message, trimmed to a reasonable length.</summary>
    public static string Trim(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return string.Empty;
        }

        string value = message.Trim();
        return value.Length <= PremiumizeConstants.MaxMessageLength ? value : value[..PremiumizeConstants.MaxMessageLength];
    }

    private static StorageErrorKind KindOfMessage(string text)
    {
        if (text.Length == 0)
        {
            return StorageErrorKind.Unknown;
        }

        if (Contains(text, "not logged in") || Contains(text, "api key") || Contains(text, "apikey") || Contains(text, "access token")
            || Contains(text, "unauthori") || Contains(text, "authentication"))
        {
            return StorageErrorKind.AuthenticationRequired;
        }

        if (Contains(text, "not found") || Contains(text, "does not exist") || Contains(text, "doesn't exist") || Contains(text, "no such"))
        {
            return StorageErrorKind.NotFound;
        }

        if (Contains(text, "already exist"))
        {
            return StorageErrorKind.AlreadyExists;
        }

        if (Contains(text, "too many") || Contains(text, "rate limit"))
        {
            return StorageErrorKind.Throttled;
        }

        if (MentionsStorage(text))
        {
            return StorageErrorKind.QuotaExceeded;
        }

        if (Contains(text, "permission") || Contains(text, "not allowed") || Contains(text, "forbidden"))
        {
            return StorageErrorKind.AccessDenied;
        }

        return StorageErrorKind.Unknown;
    }

    private static bool MentionsStorage(string text) =>
        (Contains(text, "space") || Contains(text, "storage") || Contains(text, "quota")) && !Contains(text, "fair");

    private static bool MentionsName(string text) =>
        Contains(text, "name") && (Contains(text, "invalid") || Contains(text, "character") || Contains(text, "long"));

    private static bool Contains(string text, string value) => text.Contains(value, StringComparison.OrdinalIgnoreCase);
}
