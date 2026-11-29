using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth;

namespace Drivio.Providers.Premiumize;

/// <summary>
/// The addresses a drive talks to: the REST API (<c>{site}api/</c>) and the authorisation server
/// (<c>{site}authorize</c>, <c>{site}token</c>), both on the service's site.
/// </summary>
/// <remarks>
/// The site is <c>https://www.premiumize.me/</c>. A catalogue entry may name another one in its preset
/// (<see cref="PresetKeys.ApiEndpoint"/> for the API, <see cref="PresetKeys.LoginEndpoint"/> for the
/// authorisation server, which defaults to the API's site) - for a deployment of the same interface elsewhere
/// and for the in-process test server. Download links and upload addresses are not built from these: the
/// service hands them out.
/// </remarks>
internal sealed record PremiumizeEndpoints
{
    /// <summary>The public service.</summary>
    public const string DefaultSite = "https://www.premiumize.me/";

    /// <summary>The site of the API, with a trailing '/'.</summary>
    public required Uri Site { get; init; }

    /// <summary>The REST API, <c>{site}api/</c>.</summary>
    public required Uri Api { get; init; }

    /// <summary>The authorisation server of the sign-in.</summary>
    public required OAuthServiceDescription OAuth { get; init; }

    /// <summary>The endpoints of a drive.</summary>
    /// <param name="context">The drive's context.</param>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidConfiguration"/> for a preset address that is not an absolute http(s) address.</exception>
    public static PremiumizeEndpoints For(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return For(context.Preset);
    }

    /// <summary>The endpoints a preset names.</summary>
    /// <param name="preset">The catalogue entry's preset.</param>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidConfiguration"/> for a preset address that is not an absolute http(s) address.</exception>
    public static PremiumizeEndpoints For(ProviderPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        Uri site = ParseBase(preset.GetValue(PresetKeys.ApiEndpoint), PresetKeys.ApiEndpoint) ?? new Uri(DefaultSite);
        Uri login = ParseBase(preset.GetValue(PresetKeys.LoginEndpoint), PresetKeys.LoginEndpoint) ?? site;

        OAuthServiceDescription oauth = OAuthServices.Premiumize;
        if (!string.Equals(login.AbsoluteUri, DefaultSite, StringComparison.OrdinalIgnoreCase))
        {
            oauth = oauth with
            {
                AuthorizationEndpoint = new Uri(login, "authorize"),
                TokenEndpoint = new Uri(login, "token"),
            };
        }

        return new PremiumizeEndpoints
        {
            Site = site,
            Api = new Uri(site, "api/"),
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
            throw StorageException.InvalidConfiguration(key, "the Premiumize.me address is not an absolute http or https address");
        }

        string normalized = uri.AbsoluteUri.EndsWith('/') ? uri.AbsoluteUri : uri.AbsoluteUri + "/";
        return new Uri(normalized);
    }
}
