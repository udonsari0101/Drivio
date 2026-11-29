using System.Globalization;
using Drivio.Core.Engine;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Storage;

namespace Drivio.Providers.OAuth;

/// <summary>The string keys this package refers to.</summary>
/// <remarks>
/// Every key is a key of the contract catalogue: <see cref="RegistrationRequired"/> of the provider contracts,
/// the keys of the sign-in landing page those of <see cref="EngineStringKeys.SignInPage"/>. The engine serves
/// the landing page and passes a look-up of these keys (<see cref="Loopback.LoopbackAuthorizerOptions.Text"/>);
/// without one, <see cref="Loopback.SignInLandingPage"/> falls back to built-in English.
/// </remarks>
public static class OAuthStringKeys
{
    /// <summary>The message of a sign-in that cannot start because the application registration is missing (<see cref="ProviderStringKeys.Notes.ApplicationRequired"/>).</summary>
    public const string RegistrationRequired = ProviderStringKeys.Notes.ApplicationRequired;

    /// <summary>Landing page: the window title (<see cref="EngineStringKeys.SignInPage.Title"/>).</summary>
    public const string SignInPageTitle = EngineStringKeys.SignInPage.Title;

    /// <summary>Landing page: the sign-in finished and the application continues (<see cref="EngineStringKeys.SignInPage.Success"/>).</summary>
    public const string SignInPageSuccess = EngineStringKeys.SignInPage.Success;

    /// <summary>Landing page: the sign-in did not finish (declined, refused or not valid); the application shows why (<see cref="EngineStringKeys.SignInPage.Failure"/>).</summary>
    public const string SignInPageFailure = EngineStringKeys.SignInPage.Failure;

    /// <summary>Landing page: the window can be closed now (<see cref="EngineStringKeys.SignInPage.Close"/>).</summary>
    public const string SignInPageClose = EngineStringKeys.SignInPage.Close;

    /// <summary>The keys of the landing page, in ordinal order.</summary>
    public static IReadOnlyList<string> LandingPageKeys { get; } =
        Array.AsReadOnly([SignInPageClose, SignInPageFailure, SignInPageSuccess, SignInPageTitle]);
}

/// <summary>Which request to the authorisation server failed.</summary>
public enum OAuthTokenRequestKind
{
    /// <summary>The exchange of an authorisation code.</summary>
    CodeExchange = 0,

    /// <summary>The refresh of an access token.</summary>
    Refresh = 1,

    /// <summary>The revocation of a token.</summary>
    Revocation = 2,
}

/// <summary>
/// Maps the errors of authorisation servers onto the storage error taxonomy, and builds the
/// "registration required" failure.
/// </summary>
/// <remarks>
/// The distinction that matters to the engine: <see cref="StorageErrorKind.AuthenticationRequired"/> means the
/// user has to sign in again; <see cref="StorageErrorKind.InvalidConfiguration"/> means the application
/// registration is missing or wrong; <see cref="StorageErrorKind.Transient"/>,
/// <see cref="StorageErrorKind.Throttled"/>, <see cref="StorageErrorKind.Timeout"/> and
/// <see cref="StorageErrorKind.Offline"/> may pass by themselves.
/// </remarks>
public static class OAuthErrors
{
    /// <summary>The <see cref="StorageException.ProviderCode"/> of a missing application registration (<see cref="StorageException.RegistrationRequiredCode"/>).</summary>
    public const string RegistrationRequiredCode = StorageException.RegistrationRequiredCode;

    /// <summary>The <see cref="StorageException.ProviderCode"/> of a fixed loopback port that another program holds.</summary>
    public const string PortInUseCode = "loopback.port.in.use";

    /// <summary>The <see cref="StorageException.ProviderCode"/> of a callback whose <c>state</c> did not match.</summary>
    public const string StateMismatchCode = "state.mismatch";

    private const int MaxProviderTextLength = 300;

    /// <summary>
    /// The failure of a sign-in or refresh that cannot run because the user has not entered the application
    /// registration (or one of its required values): <see cref="StorageException.RegistrationRequired"/> of the
    /// contracts, kept here for the packages that build it through this class. Kind
    /// <see cref="StorageErrorKind.InvalidConfiguration"/>; <see cref="StorageException.SettingKey"/> names the
    /// field as <c>application.&lt;registration&gt;.&lt;field&gt;</c> (<see cref="AppSecretKeys.ForApplication"/>);
    /// <see cref="StorageException.ProviderCode"/> is <see cref="RegistrationRequiredCode"/>;
    /// <see cref="StorageException.DetailKey"/> is <see cref="OAuthStringKeys.RegistrationRequired"/>.
    /// </summary>
    /// <param name="applicationKey">The registration (<see cref="ApplicationKeys"/>).</param>
    /// <param name="fieldKey">The missing field (<see cref="ApplicationFieldKeys"/>).</param>
    /// <exception cref="ArgumentException">An argument is <c>null</c> or empty.</exception>
    public static StorageException RegistrationRequired(string applicationKey, string fieldKey) =>
        StorageException.RegistrationRequired(applicationKey, fieldKey);

    /// <summary>Whether a failure is the "registration required" failure (<see cref="StorageError.IsRegistrationRequired"/>).</summary>
    /// <param name="error">The failure.</param>
    public static bool IsRegistrationRequired(StorageError? error) => error is { IsRegistrationRequired: true };

    /// <summary>Whether a failure is the "registration required" failure (the rule of <see cref="StorageError.IsRegistrationRequired"/>).</summary>
    /// <param name="exception">The failure.</param>
    public static bool IsRegistrationRequired(StorageException? exception) =>
        exception is not null && exception.ToError().IsRegistrationRequired;

    /// <summary>
    /// Maps the <c>error</c> parameter of an authorisation callback (RFC 6749 section 4.1.2.1). The user
    /// declining is <see cref="StorageErrorKind.AuthenticationCanceled"/>; a registration the service does not
    /// accept is <see cref="StorageErrorKind.InvalidConfiguration"/>.
    /// </summary>
    /// <param name="error">The <c>error</c> parameter.</param>
    /// <param name="description">The <c>error_description</c> parameter, or <c>null</c>.</param>
    /// <param name="service">The service signed in to.</param>
    public static StorageException FromAuthorizationError(string error, string? description, OAuthServiceDescription service)
    {
        ArgumentNullException.ThrowIfNull(error);
        ArgumentNullException.ThrowIfNull(service);
        string? message = Trim(description);
        string code = AsCode(error) ?? "authorization.error";
        switch (error)
        {
            case "access_denied":
                return new StorageException(StorageErrorKind.AuthenticationCanceled, $"The sign-in to {service.ServiceName} was declined.")
                {
                    ProviderCode = code,
                    ProviderMessage = message,
                };

            case "invalid_client" or "unauthorized_client" or "invalid_request" or "unsupported_response_type"
                or "invalid_scope" or "redirect_uri_mismatch":
                return new StorageException(
                    StorageErrorKind.InvalidConfiguration,
                    $"{service.ServiceName} refused the sign-in request of the application registration ({code}).")
                {
                    SettingKey = AppSecretKeys.ForApplication(service.ApplicationKey, ApplicationFieldKeys.ClientId),
                    ProviderCode = code,
                    ProviderMessage = message,
                };

            case "server_error" or "temporarily_unavailable":
                return new StorageException(StorageErrorKind.Transient, $"{service.ServiceName} could not complete the sign-in ({code}).")
                {
                    ProviderCode = code,
                    ProviderMessage = message,
                };

            default:
                return new StorageException(StorageErrorKind.AuthenticationRequired, $"{service.ServiceName} did not complete the sign-in ({code}).")
                {
                    ProviderCode = code,
                    ProviderMessage = message,
                };
        }
    }

    /// <summary>
    /// Maps a failed answer of the token or revocation endpoint (RFC 6749 section 5.2). A refresh token that is
    /// no longer accepted (<c>invalid_grant</c>) is <see cref="StorageErrorKind.AuthenticationRequired"/>; a
    /// client the service does not accept is <see cref="StorageErrorKind.InvalidConfiguration"/>; overload and
    /// server failures may pass.
    /// </summary>
    /// <param name="request">Which request failed.</param>
    /// <param name="statusCode">The HTTP status.</param>
    /// <param name="error">The <c>error</c> member of the answer, or <c>null</c>.</param>
    /// <param name="description">The <c>error_description</c> member (or the service's own message), or <c>null</c>.</param>
    /// <param name="retryAfter">The parsed <c>Retry-After</c> header, or <c>null</c>.</param>
    /// <param name="service">The service.</param>
    public static StorageException FromTokenEndpoint(
        OAuthTokenRequestKind request,
        int statusCode,
        string? error,
        string? description,
        TimeSpan? retryAfter,
        OAuthServiceDescription service)
    {
        ArgumentNullException.ThrowIfNull(service);
        string what = request switch
        {
            OAuthTokenRequestKind.CodeExchange => "The exchange of the authorisation code",
            OAuthTokenRequestKind.Refresh => "The token refresh",
            _ => "The token revocation",
        };

        string status = statusCode.ToString(CultureInfo.InvariantCulture);
        string? code = error is null ? null : AsCode(error);
        string? message = Trim(description) ?? (error is not null && code is null ? Trim(error) : null);
        string providerCode = code ?? "http." + status;

        StorageErrorKind kind = code switch
        {
            "invalid_grant" or "access_denied" or "expired_token" => StorageErrorKind.AuthenticationRequired,
            "invalid_client" or "unauthorized_client" or "unsupported_grant_type" or "invalid_scope" or "invalid_request" =>
                StorageErrorKind.InvalidConfiguration,
            "temporarily_unavailable" or "server_error" => StorageErrorKind.Transient,
            "slow_down" => StorageErrorKind.Throttled,
            _ => ByStatus(statusCode, retryAfter is not null),
        };

        string? settingKey = kind == StorageErrorKind.InvalidConfiguration && code is "invalid_client" or "unauthorized_client" or null
            ? AppSecretKeys.ForApplication(service.ApplicationKey, ApplicationFieldKeys.ClientId)
            : null;

        return new StorageException(kind, $"{what} at {service.ServiceName} failed with HTTP {status} ({providerCode}).")
        {
            ProviderCode = providerCode,
            ProviderMessage = message,
            RetryAfter = retryAfter is { } delay && delay < TimeSpan.Zero ? TimeSpan.Zero : retryAfter,
            SettingKey = settingKey,
        };
    }

    /// <summary>Removes every occurrence of the given confidential values from a text the service returned.</summary>
    /// <param name="text">The text, or <c>null</c>.</param>
    /// <param name="secrets">The values that must not appear (tokens, codes, the client secret); <c>null</c> entries are ignored.</param>
    internal static string? Redact(string? text, params ReadOnlySpan<string?> secrets)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        foreach (string? secret in secrets)
        {
            if (!string.IsNullOrEmpty(secret) && secret.Length >= 4)
            {
                text = text.Replace(secret, "***", StringComparison.Ordinal);
            }
        }

        return text;
    }

    private static StorageErrorKind ByStatus(int statusCode, bool hasRetryAfter)
    {
        switch (statusCode)
        {
            case 408 or 429 or 509 or >= 500:
                // Server-side trouble or overload: time-out and rate limit as in the shared table, anything else may pass.
                StorageErrorKind kind = StorageErrorKindExtensions.FromHttpStatus(statusCode, hasRetryAfter);
                return kind is StorageErrorKind.Timeout or StorageErrorKind.Throttled ? kind : StorageErrorKind.Transient;
            case 407:
                return StorageErrorKind.ProxyAuthenticationRequired;
            case 401:
                // RFC 6749 section 5.2: the client could not be authenticated.
                return StorageErrorKind.InvalidConfiguration;
            default:
                return StorageErrorKind.AuthenticationRequired;
        }
    }

    /// <summary>The error value when it has the shape of an RFC 6749 error code; <c>null</c> for free text.</summary>
    private static string? AsCode(string error)
    {
        string trimmed = error.Trim();
        if (trimmed.Length is 0 or > 64)
        {
            return null;
        }

        foreach (char c in trimmed)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not '_' and not '-' and not '.')
            {
                return null;
            }
        }

        return trimmed;
    }

    private static string? Trim(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        string value = text.Trim();
        return value.Length <= MaxProviderTextLength ? value : value[..MaxProviderTextLength];
    }
}
