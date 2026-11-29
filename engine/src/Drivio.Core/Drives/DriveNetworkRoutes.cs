using Drivio.Core.Providers;

namespace Drivio.Core.Drives;

/// <summary>Support for storage transports that can use an isolated route through a SOCKS5 endpoint.</summary>
public static class DriveNetworkRoutes
{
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
