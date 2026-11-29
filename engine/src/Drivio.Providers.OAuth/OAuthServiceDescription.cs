using System.Collections.ObjectModel;
using System.Globalization;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Storage;

namespace Drivio.Providers.OAuth;

/// <summary>How exactly an authorisation server compares the redirect address with the registered one.</summary>
public enum OAuthRedirectPolicy
{
    /// <summary>
    /// Any port of the loopback address is accepted (the native-application rule of RFC 8252 section 7.3):
    /// the listener takes a free port unless the registration fixes one.
    /// </summary>
    AnyLoopbackPort = 0,

    /// <summary>
    /// The redirect address, port included, must equal a registered one. The listener uses the port of the
    /// user's registration, or <see cref="OAuthServiceDescription.DefaultRedirectPort"/> when the registration
    /// names none.
    /// </summary>
    ExactRedirect = 1,
}

/// <summary>How the client identifies itself to the token endpoint.</summary>
public enum OAuthClientAuthentication
{
    /// <summary><c>client_id</c> (and <c>client_secret</c> when there is one) in the form body (RFC 6749 section 2.3.1, second option).</summary>
    RequestBody = 0,

    /// <summary>HTTP Basic authentication with the URL-encoded client id and secret (RFC 6749 section 2.3.1, first option); public clients send <c>client_id</c> in the body.</summary>
    BasicHeader = 1,
}

/// <summary>The shape of a service's token-revocation request.</summary>
public enum OAuthRevocationStyle
{
    /// <summary>A form POST that names the token in a parameter (RFC 7009 and services modelled on it).</summary>
    Form = 0,

    /// <summary>A POST without body, authorised with the access token as bearer token; revokes that token.</summary>
    BearerHeader = 1,
}

/// <summary>How tokens of a service are revoked at sign-out.</summary>
public sealed record OAuthRevocation
{
    /// <summary>The revocation endpoint.</summary>
    public required Uri Endpoint { get; init; }

    /// <summary>The request shape.</summary>
    public OAuthRevocationStyle Style { get; init; } = OAuthRevocationStyle.Form;

    /// <summary>For <see cref="OAuthRevocationStyle.Form"/>: the name of the parameter that carries the token.</summary>
    public string TokenParameter { get; init; } = "token";

    /// <summary>
    /// For <see cref="OAuthRevocationStyle.Form"/>: send the refresh token when one is stored (revoking it ends
    /// the whole grant at services that follow RFC 7009); <c>false</c> always sends the access token.
    /// </summary>
    public bool PrefersRefreshToken { get; init; } = true;

    /// <summary>For <see cref="OAuthRevocationStyle.Form"/>: add <c>token_type_hint</c>.</summary>
    public bool SendsTypeHint { get; init; } = true;

    /// <summary>For <see cref="OAuthRevocationStyle.Form"/>: authenticate the client as at the token endpoint.</summary>
    public bool SendsClientCredentials { get; init; } = true;
}

/// <summary>
/// Everything the sign-in helpers need to know about one service's authorisation server, as data: endpoints,
/// default permissions, redirect rules and the extra parameters the service wants. Never contains an
/// application registration - client id and secret come from <see cref="ProviderContext.Application"/>.
/// </summary>
/// <remarks>
/// The descriptions of <see cref="OAuthServices"/> are taken from the services' public developer
/// documentation and must be re-checked against it when a provider package is written or updated. A
/// provider package may derive its own variant with a <c>with</c> expression (other scopes, another
/// prompt). Endpoint addresses may contain the placeholder <c>{tenant}</c>, replaced by
/// <see cref="OAuthClientRegistration.Tenant"/> or <see cref="DefaultTenant"/>.
/// </remarks>
public sealed record OAuthServiceDescription
{
    /// <summary>The placeholder for the directory (tenant) in endpoint addresses.</summary>
    public const string TenantPlaceholder = "{tenant}";

    /// <summary>The authorisation scheme of RFC 6750, the default of <see cref="AuthorizationScheme"/>.</summary>
    public const string BearerScheme = "Bearer";

    /// <summary>Stable key of the description, lower-case with hyphens (for example <c>google-drive</c>).</summary>
    public required string Key { get; init; }

    /// <summary>The key of the application registration whose client id and secret are used (<see cref="ApplicationKeys"/>).</summary>
    public required string ApplicationKey { get; init; }

    /// <summary>The service's name for the waiting dialog and for logs. Not translated.</summary>
    public required string ServiceName { get; init; }

    /// <summary>The authorisation endpoint (consent page). May contain <see cref="TenantPlaceholder"/>.</summary>
    public required Uri AuthorizationEndpoint { get; init; }

    /// <summary>The token endpoint. May contain <see cref="TenantPlaceholder"/>.</summary>
    public required Uri TokenEndpoint { get; init; }

    /// <summary>How tokens are revoked; <c>null</c> when the service has no revocation endpoint.</summary>
    public OAuthRevocation? Revocation { get; init; }

    /// <summary>The permissions asked for by default; empty to send no <c>scope</c> parameter (the service grants what the registration is configured for).</summary>
    public IReadOnlyList<string> DefaultScopes { get; init; } = [];

    /// <summary>Narrower permissions for read-only drives (<see cref="ProviderContext.ReadOnly"/>); <c>null</c> when the service has none.</summary>
    public IReadOnlyList<string>? ReadOnlyScopes { get; init; }

    /// <summary>The separator between scopes in the <c>scope</c> parameter.</summary>
    public string ScopeSeparator { get; init; } = " ";

    /// <summary>Further parameters of the authorisation request (offline access, consent or account-choice prompts).</summary>
    public IReadOnlyDictionary<string, string> ExtraAuthorizationParameters { get; init; } = ReadOnlyDictionary<string, string>.Empty;

    /// <summary>Whether the service supports PKCE (RFC 7636, S256); when <c>false</c> no challenge and no verifier is sent.</summary>
    public bool UsesPkce { get; init; } = true;

    /// <summary>Whether the token endpoint requires a client secret; a registration without one is then incomplete.</summary>
    public bool RequiresClientSecret { get; init; }

    /// <summary>How the client authenticates at the token endpoint.</summary>
    public OAuthClientAuthentication ClientAuthentication { get; init; } = OAuthClientAuthentication.RequestBody;

    /// <summary>How the redirect address is compared with the registered one.</summary>
    public OAuthRedirectPolicy RedirectPolicy { get; init; } = OAuthRedirectPolicy.AnyLoopbackPort;

    /// <summary>The host of the redirect address: <c>127.0.0.1</c> or <c>localhost</c>, as the service's registrations expect.</summary>
    public string RedirectHost { get; init; } = "127.0.0.1";

    /// <summary>The path of the redirect address, starting with '/'.</summary>
    public string RedirectPath { get; init; } = "/";

    /// <summary>
    /// The loopback port used for <see cref="OAuthRedirectPolicy.ExactRedirect"/> services when the user's
    /// registration names none; <c>null</c> to require a port in the registration.
    /// </summary>
    public int? DefaultRedirectPort { get; init; }

    /// <summary>The directory used for <see cref="TenantPlaceholder"/> when the registration names none.</summary>
    public string? DefaultTenant { get; init; }

    /// <summary>
    /// Whether the service issues refresh tokens. <c>false</c> for services whose access tokens do not expire
    /// or that document no refresh grant: a sign-in without a refresh token is then expected (no warning), and
    /// an expired access token asks for a new sign-in.
    /// </summary>
    public bool IssuesRefreshTokens { get; init; } = true;

    /// <summary>
    /// The scheme of the <c>Authorization</c> header that carries the access token to the service's API:
    /// <see cref="BearerScheme"/> (RFC 6750) unless the service documents another one. With <c>Bearer</c>, a token
    /// whose <c>token_type</c> names another valid scheme is sent with that scheme. Used by the session's
    /// authorised client (<see cref="OAuthSession.Http"/>); a single HTTP token.
    /// </summary>
    public string AuthorizationScheme { get; init; } = BearerScheme;

    /// <summary>
    /// The callback parameter that names the API host the token request has to go to (services with regional
    /// data centres); <c>null</c> when the token endpoint is fixed. Only hosts of <see cref="AllowedTokenHosts"/>
    /// are accepted, so that a forged callback cannot send the authorisation code elsewhere.
    /// </summary>
    public string? TokenHostCallbackParameter { get; init; }

    /// <summary>The host names <see cref="TokenHostCallbackParameter"/> may name (compared without regard to case).</summary>
    public IReadOnlyList<string> AllowedTokenHosts { get; init; } = [];

    /// <summary>The scopes to ask for: <see cref="ReadOnlyScopes"/> for read-only drives when the service has them, otherwise <see cref="DefaultScopes"/>.</summary>
    /// <param name="readOnly">Whether the drive is mounted read-only.</param>
    public IReadOnlyList<string> GetScopes(bool readOnly) => readOnly && ReadOnlyScopes is { } narrow ? narrow : DefaultScopes;

    /// <summary>The authorisation endpoint with the tenant filled in.</summary>
    /// <param name="registration">The registration whose tenant is used.</param>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidConfiguration"/> when the tenant is not a valid directory name.</exception>
    public Uri GetAuthorizationEndpoint(OAuthClientRegistration registration) => Expand(AuthorizationEndpoint, registration);

    /// <summary>The token endpoint with the tenant filled in.</summary>
    /// <param name="registration">The registration whose tenant is used.</param>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidConfiguration"/> when the tenant is not a valid directory name.</exception>
    public Uri GetTokenEndpoint(OAuthClientRegistration registration) => Expand(TokenEndpoint, registration);

    /// <summary>
    /// The token endpoint to exchange the code of a given callback at: the regional host the callback names
    /// through <see cref="TokenHostCallbackParameter"/> when that host is allowed, otherwise
    /// <see cref="GetTokenEndpoint"/>.
    /// </summary>
    /// <param name="registration">The registration whose tenant is used.</param>
    /// <param name="callback">The callback of the browser sign-in.</param>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.AuthenticationRequired"/> when the callback names a host that is not allowed.</exception>
    public Uri ResolveTokenEndpoint(OAuthClientRegistration registration, AuthorizationCallback callback)
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentNullException.ThrowIfNull(callback);
        Uri endpoint = GetTokenEndpoint(registration);
        if (TokenHostCallbackParameter is null || callback.Get(TokenHostCallbackParameter) is not { Length: > 0 } host)
        {
            return endpoint;
        }

        foreach (string allowed in AllowedTokenHosts)
        {
            if (string.Equals(allowed, host.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return new UriBuilder(endpoint) { Host = allowed }.Uri;
            }
        }

        throw new StorageException(
            StorageErrorKind.AuthenticationRequired,
            $"The sign-in of {ServiceName} named an API host that is not one of the service's hosts; the response was discarded.")
        {
            ProviderCode = "token.host.rejected",
        };
    }

    /// <summary>
    /// Where the loopback listener of a sign-in listens: the registration's fixed port when it names one, the
    /// service's default port for <see cref="OAuthRedirectPolicy.ExactRedirect"/>, a free port otherwise.
    /// </summary>
    /// <param name="registration">The user's registration.</param>
    /// <param name="timeout">How long to wait for the user.</param>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.InvalidConfiguration"/> (registration required, <see cref="ApplicationFieldKeys.RedirectPort"/>)
    /// when the service compares the port and neither the registration nor the description names one.
    /// </exception>
    public LoopbackOptions GetLoopbackOptions(OAuthClientRegistration registration, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(registration);
        int? port = registration.RedirectPort;
        if (port is null && RedirectPolicy == OAuthRedirectPolicy.ExactRedirect)
        {
            port = DefaultRedirectPort ?? throw StorageException.RegistrationRequired(ApplicationKey, ApplicationFieldKeys.RedirectPort);
        }

        return new LoopbackOptions
        {
            Host = RedirectHost,
            Path = RedirectPath,
            Port = port,
            Timeout = timeout,
        };
    }

    /// <summary>The redirect address the user has to register for a given port, for help texts and diagnostics.</summary>
    /// <param name="port">The port.</param>
    public Uri GetRedirectUri(int port) =>
        new(string.Create(CultureInfo.InvariantCulture, $"http://{RedirectHost}:{port}{RedirectPath}"));

    private Uri Expand(Uri endpoint, OAuthClientRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        string text = endpoint.OriginalString;
        if (!text.Contains(TenantPlaceholder, StringComparison.Ordinal))
        {
            return endpoint;
        }

        string tenant = registration.Tenant ?? DefaultTenant ?? "common";
        if (!IsValidTenant(tenant))
        {
            throw new StorageException(
                StorageErrorKind.InvalidConfiguration,
                $"The directory of the application registration '{ApplicationKey}' is not a valid directory name.")
            {
                SettingKey = AppSecretKeys.ForApplication(ApplicationKey, ApplicationFieldKeys.Tenant),
            };
        }

        return new Uri(text.Replace(TenantPlaceholder, tenant, StringComparison.Ordinal));
    }

    /// <summary>A directory is a name or a GUID: letters, digits, '-', '.', '_' only, so it cannot change the endpoint's path.</summary>
    private static bool IsValidTenant(string tenant)
    {
        if (tenant.Length is 0 or > 256 || tenant[0] == '.')
        {
            return false;
        }

        foreach (char c in tenant)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not '-' and not '.' and not '_')
            {
                return false;
            }
        }

        return true;
    }
}
