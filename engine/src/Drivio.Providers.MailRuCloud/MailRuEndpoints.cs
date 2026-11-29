using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.MailRuCloud;

/// <summary>
/// The addresses of the Mail.ru Cloud service a drive talks to.
/// </summary>
/// <remarks>
/// <para>
/// <b>Public hosts</b> (named in report 11 §4.8 and in the service's public pages): <c>https://cloud.mail.ru/</c>
/// for the web API and the web interface, <c>https://auth.mail.ru/</c> for the web sign-in, and
/// <c>https://o2.mail.ru/</c> for the token endpoint. The content servers ("shards") for downloads, uploads
/// and thumbnails are not fixed: the API's dispatcher names them at run time.
/// </para>
/// <para>
/// A catalogue entry may name other hosts in its preset - <see cref="PresetKeys.ApiEndpoint"/> for the API host,
/// <see cref="PresetKeys.LoginEndpoint"/> for the sign-in host and <see cref="PresetKeys.IdentityEndpoint"/> for
/// the token host - which is how the in-process test server is reached.
/// </para>
/// </remarks>
internal sealed record MailRuEndpoints
{
    /// <summary>The public web API and web interface host.</summary>
    public const string DefaultCloud = "https://cloud.mail.ru/";

    /// <summary>The public web sign-in host.</summary>
    public const string DefaultAuth = "https://auth.mail.ru/";

    /// <summary>The public token host.</summary>
    public const string DefaultToken = "https://o2.mail.ru/";

    /// <summary>The API and web host, with a trailing '/'.</summary>
    public required Uri Cloud { get; init; }

    /// <summary>The web sign-in host, with a trailing '/'.</summary>
    public required Uri Auth { get; init; }

    /// <summary>The token endpoint (<c>{host}token</c>).</summary>
    public required Uri Token { get; init; }

    /// <summary>The address public links start with: <c>{cloud}public/</c>.</summary>
    public Uri PublicLinks => new(Cloud, "public/");

    /// <summary>The address of an item in the web interface: <c>{cloud}home/{path}</c>.</summary>
    public Uri WebAddress(string path) => new(Cloud, "home/" + MailRuPath.ToUrlPath(path));

    /// <summary>The endpoints of a drive.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidConfiguration"/> for a preset address that is not an absolute http(s) address.</exception>
    public static MailRuEndpoints For(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return For(context.Preset);
    }

    /// <summary>The endpoints a preset names.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidConfiguration"/> for a preset address that is not an absolute http(s) address.</exception>
    public static MailRuEndpoints For(ProviderPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        Uri cloud = ParseBase(preset.GetValue(PresetKeys.ApiEndpoint), PresetKeys.ApiEndpoint) ?? new Uri(DefaultCloud);
        Uri auth = ParseBase(preset.GetValue(PresetKeys.LoginEndpoint), PresetKeys.LoginEndpoint) ?? new Uri(DefaultAuth);
        Uri token = ParseBase(preset.GetValue(PresetKeys.IdentityEndpoint), PresetKeys.IdentityEndpoint) ?? new Uri(DefaultToken);
        return new MailRuEndpoints { Cloud = cloud, Auth = auth, Token = new Uri(token, "token") };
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
            throw StorageException.InvalidConfiguration(key, "the Mail.ru Cloud service address is not an absolute http or https address");
        }

        string normalized = uri.AbsoluteUri.EndsWith('/') ? uri.AbsoluteUri : uri.AbsoluteUri + "/";
        return new Uri(normalized);
    }
}
