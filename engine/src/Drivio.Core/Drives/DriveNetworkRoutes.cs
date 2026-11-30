using Drivio.Core.Providers;

namespace Drivio.Core.Drives;

/// <summary>Support for storage transports that can use an isolated route through a SOCKS5 endpoint.</summary>
public static class DriveNetworkRoutes
{
    /// <summary>Whether the route uses browser authentication for its own network session.</summary>
    public static bool IsAuthenticatedTunnel(DriveProxyMode mode) =>
        mode is DriveProxyMode.CloudflareAccess or DriveProxyMode.Tailscale;

    /// <summary>Whether the authenticated transport can carry this storage protocol.</summary>
    public static bool SupportsAuthenticatedTunnel(DriveProxyMode mode, ProviderDescriptor descriptor) => mode switch
    {
        DriveProxyMode.CloudflareAccess => descriptor.Family is ProviderFamilies.Sftp or ProviderFamilies.WebDav,
        DriveProxyMode.Tailscale => SupportsIsolatedSocks(descriptor.Family)
            && descriptor.Fields.Any(field => !field.IsReadOnly && field.Key is FieldKeys.Host or FieldKeys.Endpoint),
        _ => false,
    };

    /// <summary>Checks a published host name accepted by the Cloudflare Access client.</summary>
    public static bool IsCloudflareHost(string? host) => host is { Length: > 0 and <= 253 }
        && host.Contains('.') && Uri.CheckHostName(host) == UriHostNameType.Dns
        && host.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-');

    /// <summary>Whether the WebDAV port still matches the storage preset.</summary>
    public static bool IsPresetWebDavPort(ProviderDescriptor descriptor, string? port) =>
        string.IsNullOrWhiteSpace(port) || int.TryParse(port, out int number)
            && (number == descriptor.Preset.GetPort(secure: true) || number == descriptor.Preset.GetPort(secure: false));

    /// <summary>Recognizes a fully qualified Tailscale MagicDNS name as a route suggestion.</summary>
    public static bool LooksLikeTailscaleHost(string? host)
    {
        string? name = host?.Trim().TrimEnd('.');
        const string suffix = ".ts.net";
        return IsCloudflareHost(name) && name!.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            && name.AsSpan(0, name.Length - suffix.Length).IndexOf('.') > 0;
    }

    /// <summary>Whether the provider family's storage transport honors a SOCKS5 route.</summary>
    public static bool SupportsIsolatedSocks(string family) => family is
        ProviderFamilies.WebDav or ProviderFamilies.Sftp or ProviderFamilies.S3
        or ProviderFamilies.AzureStorage or ProviderFamilies.BackblazeB2 or ProviderFamilies.Swift
        or ProviderFamilies.GoogleCloudStorage or ProviderFamilies.SasLsaf or ProviderFamilies.OpenDrive
        or ProviderFamilies.GoogleDrive or ProviderFamilies.MicrosoftGraph or ProviderFamilies.Dropbox
        or ProviderFamilies.Box or ProviderFamilies.PCloud or ProviderFamilies.YandexDisk or ProviderFamilies.Mega
        or ProviderFamilies.MailRuCloud or ProviderFamilies.UlozTo or ProviderFamilies.Koofr
        or ProviderFamilies.Filen or ProviderFamilies.Premiumize or ProviderFamilies.DirectCloud
        or ProviderFamilies.SugarSync;
}
