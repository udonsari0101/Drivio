using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth;

namespace Drivio.Providers.Koofr;

/// <summary>
/// The addresses of the Koofr service a drive talks to: the REST API (<c>/api/v2</c>), the content API for
/// transfers (<c>/content/api/v2</c>) and the authorisation server (<c>/oauth2</c>), all below one host.
/// </summary>
/// <remarks>
/// The host comes from the catalogue entry's preset: <see cref="PresetKeys.ApiEndpoint"/> for the API and
/// content host (the Koofr entry names <c>https://app.koofr.net</c>, which is also the fallback when a preset
/// has none), <see cref="PresetKeys.LoginEndpoint"/> for the authorisation server, which defaults to the API
/// host - so a regional or self-hosted deployment of the same API, and the in-process test server, are
/// catalogue data.
/// </remarks>
internal sealed record KoofrEndpoints
{
    /// <summary>The public service.</summary>
    public const string DefaultBase = "https://app.koofr.net/";

    /// <summary>The host the drive talks to, with a trailing '/'.</summary>
    public required Uri Base { get; init; }

    /// <summary>The REST API, <c>{base}api/v2/</c>.</summary>
    public required Uri Api { get; init; }

    /// <summary>The content API for downloads and uploads, <c>{base}content/api/v2/</c>.</summary>
    public required Uri Content { get; init; }

    /// <summary>The authorisation server of the sign-in.</summary>
    public required OAuthServiceDescription OAuth { get; init; }

    /// <summary>The endpoints of a drive.</summary>
    /// <param name="context">The drive's context.</param>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidConfiguration"/> for a preset address that is not an absolute http(s) address.</exception>
    public static KoofrEndpoints For(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return For(context.Preset);
    }

    /// <summary>The endpoints a preset names.</summary>
    /// <param name="preset">The catalogue entry's preset.</param>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidConfiguration"/> for a preset address that is not an absolute http(s) address.</exception>
    public static KoofrEndpoints For(ProviderPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        Uri apiBase = ParseBase(preset.GetValue(PresetKeys.ApiEndpoint), PresetKeys.ApiEndpoint) ?? new Uri(DefaultBase);
        Uri loginBase = ParseBase(preset.GetValue(PresetKeys.LoginEndpoint), PresetKeys.LoginEndpoint) ?? apiBase;

        OAuthServiceDescription oauth = OAuthServices.Koofr;
        if (!string.Equals(loginBase.AbsoluteUri, DefaultBase, StringComparison.OrdinalIgnoreCase))
        {
            oauth = oauth with
            {
                AuthorizationEndpoint = new Uri(loginBase, "oauth2/auth"),
                TokenEndpoint = new Uri(loginBase, "oauth2/token"),
            };
        }

        return new KoofrEndpoints
        {
            Base = apiBase,
            Api = new Uri(apiBase, "api/v2/"),
            Content = new Uri(apiBase, "content/api/v2/"),
            OAuth = oauth,
        };
    }

    private static Uri? ParseBase(string? text, string key)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment)
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw StorageException.InvalidConfiguration(key, "the Koofr service address is not an absolute http or https address");
        }

        string normalized = uri.AbsoluteUri.EndsWith('/') ? uri.AbsoluteUri : uri.AbsoluteUri + "/";
        return new Uri(normalized);
    }
}
