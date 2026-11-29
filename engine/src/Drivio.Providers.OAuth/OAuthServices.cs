using System.Collections.ObjectModel;
using Drivio.Core.Providers;

namespace Drivio.Providers.OAuth;

/// <summary>
/// The authorisation servers of the services that sign in through the browser, as data taken from each
/// service's public developer documentation. No application registration is part of this data: client ids
/// and secrets come only from the user's settings (<see cref="ProviderContext.Application"/>).
/// </summary>
/// <remarks>
/// Re-check every entry against the service's documentation when its provider package is written or
/// updated. A package that needs other permissions derives a variant with <c>with</c>.
/// </remarks>
public static class OAuthServices
{
    /// <summary>
    /// The loopback port used for services that compare the redirect address including its port, when the
    /// user's registration names no port of its own: the user registers <c>http://127.0.0.1:53682/</c>.
    /// </summary>
    public const int DefaultFixedRedirectPort = 53682;

    private const string GoogleAuthorize = "https://accounts.google.com/o/oauth2/v2/auth";
    private const string GoogleToken = "https://oauth2.googleapis.com/token";
    private const string GoogleRevoke = "https://oauth2.googleapis.com/revoke";
    private const string MicrosoftGlobalLogin = "https://login.microsoftonline.com/{tenant}/oauth2/v2.0/";
    private const string MicrosoftChinaLogin = "https://login.chinacloudapi.cn/{tenant}/oauth2/v2.0/";
    private const string MicrosoftChinaGraph = "https://microsoftgraph.chinacloudapi.cn/";

    /// <summary>Google Drive and Google Workspace drives (application registration <see cref="ApplicationKeys.Google"/>).</summary>
    public static OAuthServiceDescription GoogleDrive { get; } = Google(
        "google-drive",
        "Google Drive",
        ["https://www.googleapis.com/auth/drive"],
        ["https://www.googleapis.com/auth/drive.readonly"]);

    /// <summary>
    /// Google Cloud Storage: read and write objects (read only for read-only drives), list the account's projects
    /// for the bucket picker, read the bucket size from monitoring for the used space, and the account's e-mail
    /// address for display (<c>openid email</c>).
    /// </summary>
    public static OAuthServiceDescription GoogleCloudStorage { get; } = Google(
        "google-cloud-storage",
        "Google Cloud Storage",
        [GoogleScope("devstorage.read_write"), GoogleScope("cloudplatformprojects.readonly"), GoogleScope("monitoring.read"), "openid", "email"],
        [GoogleScope("devstorage.read_only"), GoogleScope("cloudplatformprojects.readonly"), GoogleScope("monitoring.read"), "openid", "email"]);

    /// <summary>OneDrive and OneDrive for work or school through Microsoft Graph, global cloud.</summary>
    public static OAuthServiceDescription MicrosoftOneDrive { get; } = Microsoft(
        "microsoft-onedrive",
        ApplicationKeys.Microsoft,
        "OneDrive",
        MicrosoftGlobalLogin,
        string.Empty,
        ["Files.ReadWrite.All", "User.Read"],
        ["Files.Read.All", "User.Read"]);

    /// <summary>SharePoint document libraries through Microsoft Graph, global cloud.</summary>
    public static OAuthServiceDescription MicrosoftSharePoint { get; } = Microsoft(
        "microsoft-sharepoint",
        ApplicationKeys.Microsoft,
        "SharePoint",
        MicrosoftGlobalLogin,
        string.Empty,
        ["Sites.ReadWrite.All", "Files.ReadWrite.All", "User.Read"],
        ["Sites.Read.All", "Files.Read.All", "User.Read"]);

    /// <summary>OneDrive in the China national cloud (operated by 21Vianet).</summary>
    public static OAuthServiceDescription MicrosoftOneDriveChina { get; } = Microsoft(
        "microsoft-onedrive-china",
        ApplicationKeys.MicrosoftChina,
        "OneDrive (21Vianet)",
        MicrosoftChinaLogin,
        MicrosoftChinaGraph,
        ["Files.ReadWrite.All", "User.Read"],
        ["Files.Read.All", "User.Read"]);

    /// <summary>SharePoint in the China national cloud (operated by 21Vianet).</summary>
    public static OAuthServiceDescription MicrosoftSharePointChina { get; } = Microsoft(
        "microsoft-sharepoint-china",
        ApplicationKeys.MicrosoftChina,
        "SharePoint (21Vianet)",
        MicrosoftChinaLogin,
        MicrosoftChinaGraph,
        ["Sites.ReadWrite.All", "Files.ReadWrite.All", "User.Read"],
        ["Sites.Read.All", "Files.Read.All", "User.Read"]);

    /// <summary>
    /// Dropbox. Scoped registrations grant what the registration is configured for, so no scope is sent;
    /// <c>token_access_type=offline</c> asks for a refresh token. The redirect address must match exactly.
    /// </summary>
    public static OAuthServiceDescription Dropbox { get; } = new()
    {
        Key = "dropbox",
        ApplicationKey = ApplicationKeys.Dropbox,
        ServiceName = "Dropbox",
        AuthorizationEndpoint = new Uri("https://www.dropbox.com/oauth2/authorize"),
        TokenEndpoint = new Uri("https://api.dropboxapi.com/oauth2/token"),
        Revocation = new OAuthRevocation
        {
            Endpoint = new Uri("https://api.dropboxapi.com/2/auth/token/revoke"),
            Style = OAuthRevocationStyle.BearerHeader,
        },
        ExtraAuthorizationParameters = Parameters(("token_access_type", "offline")),
        UsesPkce = true,
        RedirectPolicy = OAuthRedirectPolicy.ExactRedirect,
        DefaultRedirectPort = DefaultFixedRedirectPort,
    };

    /// <summary>Box. Refresh tokens are single-use: every refresh returns a new one. The redirect address must match exactly.</summary>
    public static OAuthServiceDescription Box { get; } = new()
    {
        Key = "box",
        ApplicationKey = ApplicationKeys.Box,
        ServiceName = "Box",
        AuthorizationEndpoint = new Uri("https://account.box.com/api/oauth2/authorize"),
        TokenEndpoint = new Uri("https://api.box.com/oauth2/token"),
        Revocation = new OAuthRevocation
        {
            Endpoint = new Uri("https://api.box.com/oauth2/revoke"),
            SendsTypeHint = false,
        },
        UsesPkce = false,
        RequiresClientSecret = true,
        RedirectPolicy = OAuthRedirectPolicy.ExactRedirect,
        DefaultRedirectPort = DefaultFixedRedirectPort,
    };

    /// <summary>
    /// pCloud. Access tokens do not expire and no refresh token is issued. The callback names the API host of
    /// the account's data centre, where the code is exchanged and every later call goes.
    /// </summary>
    public static OAuthServiceDescription PCloud { get; } = new()
    {
        Key = "pcloud",
        ApplicationKey = ApplicationKeys.PCloud,
        ServiceName = "pCloud",
        AuthorizationEndpoint = new Uri("https://my.pcloud.com/oauth2/authorize"),
        TokenEndpoint = new Uri("https://api.pcloud.com/oauth2_token"),
        UsesPkce = false,
        RequiresClientSecret = true,
        IssuesRefreshTokens = false,
        TokenHostCallbackParameter = "hostname",
        AllowedTokenHosts = ["api.pcloud.com", "eapi.pcloud.com"],
        RedirectPolicy = OAuthRedirectPolicy.ExactRedirect,
        DefaultRedirectPort = DefaultFixedRedirectPort,
    };

    /// <summary>
    /// Yandex Disk. Permissions are those of the registration; the account chooser is always shown. The API takes
    /// the token in the documented <c>OAuth</c> scheme (<c>Authorization: OAuth &lt;token&gt;</c>).
    /// </summary>
    public static OAuthServiceDescription YandexDisk { get; } = new()
    {
        Key = "yandex-disk",
        ApplicationKey = ApplicationKeys.Yandex,
        ServiceName = "Yandex Disk",
        AuthorizationEndpoint = new Uri("https://oauth.yandex.com/authorize"),
        TokenEndpoint = new Uri("https://oauth.yandex.com/token"),
        Revocation = new OAuthRevocation
        {
            Endpoint = new Uri("https://oauth.yandex.com/revoke_token"),
            TokenParameter = "access_token",
            PrefersRefreshToken = false,
            SendsTypeHint = false,
        },
        ExtraAuthorizationParameters = Parameters(("force_confirm", "yes")),
        UsesPkce = true,
        RequiresClientSecret = true,
        AuthorizationScheme = "OAuth",
        RedirectPolicy = OAuthRedirectPolicy.ExactRedirect,
        DefaultRedirectPort = DefaultFixedRedirectPort,
    };

    /// <summary>
    /// Koofr. No scope and no PKCE: the service publishes no description of its authorisation server (its
    /// developer pages are a script application and it serves no discovery document), so nothing beyond the plain
    /// authorisation-code flow with the registration's secret is sent. Re-check when the service documents it.
    /// </summary>
    public static OAuthServiceDescription Koofr { get; } = new()
    {
        Key = "koofr",
        ApplicationKey = ApplicationKeys.Koofr,
        ServiceName = "Koofr",
        AuthorizationEndpoint = new Uri("https://app.koofr.net/oauth2/auth"),
        TokenEndpoint = new Uri("https://app.koofr.net/oauth2/token"),
        UsesPkce = false,
        RequiresClientSecret = true,
        RedirectPolicy = OAuthRedirectPolicy.ExactRedirect,
        DefaultRedirectPort = DefaultFixedRedirectPort,
    };

    /// <summary>
    /// Premiumize.me: the authorisation code with PKCE of a public client, as the service documents it - the
    /// token request carries no client secret (one entered by the user is still sent, for registrations of the
    /// server-side kind) and the answer no refresh token, so an expired access token asks for a new sign-in.
    /// </summary>
    public static OAuthServiceDescription Premiumize { get; } = new()
    {
        Key = "premiumize",
        ApplicationKey = ApplicationKeys.Premiumize,
        ServiceName = "Premiumize.me",
        AuthorizationEndpoint = new Uri("https://www.premiumize.me/authorize"),
        TokenEndpoint = new Uri("https://www.premiumize.me/token"),
        UsesPkce = true,
        RequiresClientSecret = false,
        IssuesRefreshTokens = false,
        RedirectPolicy = OAuthRedirectPolicy.ExactRedirect,
        DefaultRedirectPort = DefaultFixedRedirectPort,
    };

    /// <summary>Every description, in a stable order.</summary>
    public static IReadOnlyList<OAuthServiceDescription> All { get; } = Array.AsReadOnly(
    [
        GoogleDrive, GoogleCloudStorage, MicrosoftOneDrive, MicrosoftSharePoint, MicrosoftOneDriveChina,
        MicrosoftSharePointChina, Dropbox, Box, PCloud, YandexDisk, Koofr, Premiumize,
    ]);

    /// <summary>The description with the given <see cref="OAuthServiceDescription.Key"/>, or <c>null</c>.</summary>
    /// <param name="key">The key; compared ordinally.</param>
    public static OAuthServiceDescription? Find(string? key)
    {
        foreach (OAuthServiceDescription service in All)
        {
            if (string.Equals(service.Key, key, StringComparison.Ordinal))
            {
                return service;
            }
        }

        return null;
    }

    /// <summary>
    /// The description a storage kind signs in with: by family, and for Microsoft Graph by national cloud and
    /// mounted resource of the entry's preset. <c>null</c> for kinds without browser sign-in.
    /// </summary>
    /// <param name="descriptor">The catalogue entry.</param>
    public static OAuthServiceDescription? ForDescriptor(ProviderDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if ((descriptor.Auth & ProviderAuthStyles.Browser) == 0)
        {
            return null;
        }

        return descriptor.Family switch
        {
            ProviderFamilies.GoogleDrive => GoogleDrive,
            ProviderFamilies.GoogleCloudStorage => GoogleCloudStorage,
            ProviderFamilies.MicrosoftGraph => ForGraph(descriptor.Preset),
            ProviderFamilies.Dropbox => Dropbox,
            ProviderFamilies.Box => Box,
            ProviderFamilies.PCloud => PCloud,
            ProviderFamilies.YandexDisk => YandexDisk,
            ProviderFamilies.Koofr => Koofr,
            ProviderFamilies.Premiumize => Premiumize,
            _ => null,
        };
    }

    private static OAuthServiceDescription ForGraph(ProviderPreset preset)
    {
        bool china = string.Equals(preset.GetValue(PresetKeys.Cloud), "china", StringComparison.Ordinal);
        bool site = string.Equals(preset.GetValue(PresetKeys.Resource), "site", StringComparison.Ordinal);
        return (china, site) switch
        {
            (true, true) => MicrosoftSharePointChina,
            (true, false) => MicrosoftOneDriveChina,
            (false, true) => MicrosoftSharePoint,
            _ => MicrosoftOneDrive,
        };
    }

    private static string GoogleScope(string name) => "https://www.googleapis.com/auth/" + name;

    private static OAuthServiceDescription Google(string key, string name, IReadOnlyList<string> scopes, IReadOnlyList<string> readOnlyScopes) => new()
    {
        Key = key,
        ApplicationKey = ApplicationKeys.Google,
        ServiceName = name,
        AuthorizationEndpoint = new Uri(GoogleAuthorize),
        TokenEndpoint = new Uri(GoogleToken),
        Revocation = new OAuthRevocation
        {
            Endpoint = new Uri(GoogleRevoke),
            SendsTypeHint = false,
            SendsClientCredentials = false,
        },
        DefaultScopes = scopes,
        ReadOnlyScopes = readOnlyScopes,
        // Offline access for a refresh token; the consent prompt makes the service issue one on every sign-in.
        ExtraAuthorizationParameters = Parameters(("access_type", "offline"), ("prompt", "consent")),
        UsesPkce = true,
        RedirectPolicy = OAuthRedirectPolicy.AnyLoopbackPort,
        RedirectHost = "127.0.0.1",
    };

    private static OAuthServiceDescription Microsoft(
        string key,
        string applicationKey,
        string name,
        string login,
        string resourcePrefix,
        IReadOnlyList<string> scopes,
        IReadOnlyList<string> readOnlyScopes) => new()
    {
        Key = key,
        ApplicationKey = applicationKey,
        ServiceName = name,
        AuthorizationEndpoint = new Uri(login + "authorize"),
        TokenEndpoint = new Uri(login + "token"),
        DefaultScopes = ["offline_access", .. scopes.Select(scope => resourcePrefix + scope)],
        ReadOnlyScopes = ["offline_access", .. readOnlyScopes.Select(scope => resourcePrefix + scope)],
        ExtraAuthorizationParameters = Parameters(("prompt", "select_account")),
        UsesPkce = true,
        // Public-client registrations name "http://localhost"; the service accepts any port on it.
        RedirectPolicy = OAuthRedirectPolicy.AnyLoopbackPort,
        RedirectHost = "localhost",
        DefaultTenant = "common",
    };

    private static ReadOnlyDictionary<string, string> Parameters(params (string Key, string Value)[] values) =>
        values.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal).AsReadOnly();
}
