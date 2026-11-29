using System.Globalization;
using Drivio.Core.Storage;

namespace Drivio.Providers.Filen.Api;

/// <summary>
/// Maps failures of the Filen API onto <see cref="StorageErrorKind"/>.
/// </summary>
/// <remarks>
/// <para>
/// The service answers with an envelope <c>{ status, message, code, data }</c>; a logical failure has
/// <c>status: false</c> and a snake-case <c>code</c>, usually with HTTP 200. The public SDK names
/// <c>file_not_found</c> and <c>folder_not_found</c>; <c>email_or_password_wrong</c> and <c>enter_2fa</c> are
/// known from the sign-in, <c>invalid_endpoint</c> from the gateway itself. Every other code is classified by its
/// wording (inferred: "...not_found", "...exists", storage limits, permissions, rate limits), and anything that
/// cannot be classified is <see cref="StorageErrorKind.Unknown"/> with the code and message kept for diagnostics.
/// Without an envelope the HTTP status decides (<see cref="StorageErrorKindExtensions.FromHttpStatus"/>).
/// </para>
/// </remarks>
internal static class FilenErrors
{
    /// <summary>The code the service answers a sign-in with when a second factor is needed.</summary>
    public const string EnterTwoFactor = "enter_2fa";

    /// <summary>The code of a wrong second factor (inferred; a repeated <see cref="EnterTwoFactor"/> is read the same way).</summary>
    public const string WrongTwoFactor = "wrong_2fa";

    /// <summary>The code of a wrong e-mail address or password.</summary>
    public const string WrongCredentials = "email_or_password_wrong";

    private const int MaxMessageLength = 300;

    /// <summary>Builds the failure of one API exchange.</summary>
    /// <param name="httpStatus">The HTTP status of the answer.</param>
    /// <param name="code">The envelope's code; <c>null</c> without one.</param>
    /// <param name="message">The envelope's message; <c>null</c> without one.</param>
    /// <param name="operation">What was asked, for example "POST /v3/dir/content" (no query, no secrets).</param>
    /// <param name="item">The item concerned, when known.</param>
    /// <param name="retryAfter">The parsed <c>Retry-After</c>, when present.</param>
    public static StorageException FromApi(int httpStatus, string? code, string? message, string operation, ItemId? item, TimeSpan? retryAfter)
    {
        StorageErrorKind kind = Classify(httpStatus, code, retryAfter is not null);
        string detail = code is null
            ? string.Create(CultureInfo.InvariantCulture, $"{operation} failed with HTTP {httpStatus}.")
            : string.Create(CultureInfo.InvariantCulture, $"{operation} failed with HTTP {httpStatus} and code '{code}'.");
        return new StorageException(kind, detail)
        {
            ProviderCode = code ?? httpStatus.ToString(CultureInfo.InvariantCulture),
            ProviderMessage = Trim(message),
            ItemId = item,
            RetryAfter = retryAfter is { } delay && delay < TimeSpan.Zero ? TimeSpan.Zero : retryAfter,
        };
    }

    /// <summary>The kind of a failure from its code, else from its HTTP status.</summary>
    /// <param name="httpStatus">The HTTP status.</param>
    /// <param name="code">The envelope's code.</param>
    /// <param name="hasRetryAfter">Whether a <c>Retry-After</c> came with it.</param>
    public static StorageErrorKind Classify(int httpStatus, string? code, bool hasRetryAfter = false)
    {
        if (!string.IsNullOrWhiteSpace(code) && ByCode(code.Trim().ToLowerInvariant()) is { } byCode)
        {
            return byCode;
        }

        return httpStatus switch
        {
            >= 200 and < 300 => StorageErrorKind.Unknown,

            // A gateway in front of the service that cannot reach it: passes.
            502 => StorageErrorKind.Transient,
            _ => StorageErrorKindExtensions.FromHttpStatus(httpStatus, hasRetryAfter),
        };
    }

    /// <summary>Whether a failure is the service asking for a (new) two-factor code.</summary>
    /// <param name="exception">The failure of a sign-in.</param>
    public static bool IsTwoFactorPrompt(StorageException exception) =>
        exception.ProviderCode is EnterTwoFactor or WrongTwoFactor;

    private static StorageErrorKind? ByCode(string code)
    {
        switch (code)
        {
            case "file_not_found" or "folder_not_found" or "parent_not_found" or "not_found" or "upload_not_found" or "chunk_not_found":
                return StorageErrorKind.NotFound;
            case "api_key_not_found" or "invalid_api_key" or "api_key_invalid" or "unauthorized" or "not_authorized"
                or "session_expired" or WrongCredentials or EnterTwoFactor or WrongTwoFactor or "account_not_found"
                or "user_not_found" or "invalid_credentials":
                return StorageErrorKind.AuthenticationRequired;
            case "internal_error" or "service_unavailable" or "maintenance" or "try_again":
                return StorageErrorKind.Transient;
            case "invalid_endpoint" or "not_implemented":
                return StorageErrorKind.NotSupported;
            case "rate_limit" or "rate_limited" or "too_many_requests" or "slow_down":
                return StorageErrorKind.Throttled;
        }

        if (code.Contains("not_found", StringComparison.Ordinal))
        {
            return StorageErrorKind.NotFound;
        }

        if (code.EndsWith("_exists", StringComparison.Ordinal) || code.Contains("already_exist", StringComparison.Ordinal))
        {
            return StorageErrorKind.AlreadyExists;
        }

        if (code.Contains("storage", StringComparison.Ordinal) || code.Contains("quota", StringComparison.Ordinal))
        {
            return StorageErrorKind.QuotaExceeded;
        }

        if (code.Contains("rate_limit", StringComparison.Ordinal) || code.Contains("too_many", StringComparison.Ordinal))
        {
            return StorageErrorKind.Throttled;
        }

        if (code.Contains("invalid_name", StringComparison.Ordinal) || code.Contains("name_invalid", StringComparison.Ordinal)
            || code.Contains("name_too_long", StringComparison.Ordinal))
        {
            return StorageErrorKind.InvalidName;
        }

        if (code.Contains("too_large", StringComparison.Ordinal) || code.Contains("too_big", StringComparison.Ordinal))
        {
            return StorageErrorKind.TooLarge;
        }

        if (code.Contains("permission", StringComparison.Ordinal) || code.Contains("forbidden", StringComparison.Ordinal)
            || code.Contains("access_denied", StringComparison.Ordinal) || code.Contains("no_access", StringComparison.Ordinal)
            || code.Contains("locked", StringComparison.Ordinal) || code.Contains("banned", StringComparison.Ordinal))
        {
            return StorageErrorKind.AccessDenied;
        }

        if (code.Contains("timeout", StringComparison.Ordinal) || code.Contains("timed_out", StringComparison.Ordinal))
        {
            return StorageErrorKind.Timeout;
        }

        return null;
    }

    private static string? Trim(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        string trimmed = message.Trim();
        return trimmed.Length <= MaxMessageLength ? trimmed : trimmed[..MaxMessageLength];
    }
}
