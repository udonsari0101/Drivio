using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth;

namespace Drivio.Providers.MicrosoftGraph;

/// <summary>
/// One national cloud of Microsoft Graph: where its API and its sign-in service live, and which application
/// registration and sign-in description its drives use. Data only.
/// </summary>
public sealed record GraphNationalCloud
{
    /// <summary>The value of <see cref="PresetKeys.Cloud"/> that selects this cloud: <c>global</c> or <c>china</c>.</summary>
    public required string Key { get; init; }

    /// <summary>Name of the cloud for diagnostics. Not translated.</summary>
    public required string DisplayName { get; init; }

    /// <summary>Base address of Microsoft Graph v1.0 in this cloud, ending with '/'.</summary>
    public required Uri ApiBase { get; init; }

    /// <summary>Base address of the identity platform (authority host) of this cloud, ending with '/'.</summary>
    public required Uri LoginBase { get; init; }

    /// <summary>The application registration the cloud's drives sign in with (<see cref="ApplicationKeys"/>).</summary>
    public required string ApplicationKey { get; init; }

    /// <summary>The sign-in of OneDrive drives in this cloud.</summary>
    public required OAuthServiceDescription DriveSignIn { get; init; }

    /// <summary>The sign-in of SharePoint drives in this cloud.</summary>
    public required OAuthServiceDescription SiteSignIn { get; init; }

    /// <summary>The sign-in description for a drive that mounts a whole site (<c>true</c>) or a drive (<c>false</c>).</summary>
    /// <param name="site">Whether the drive mounts a SharePoint site.</param>
    public OAuthServiceDescription GetSignIn(bool site) => site ? SiteSignIn : DriveSignIn;
}

/// <summary>
/// The national clouds the Microsoft Graph family serves, as data from the service's public documentation of
/// its national cloud deployments: the global service and the China cloud operated by 21Vianet. The former
/// Germany cloud was shut down by its operator; its catalogue entries are retired and not served.
/// </summary>
public static class GraphNationalClouds
{
    /// <summary>The global service.</summary>
    public static GraphNationalCloud Global { get; } = new()
    {
        Key = "global",
        DisplayName = "Microsoft Graph (global service)",
        ApiBase = new Uri("https://graph.microsoft.com/v1.0/"),
        LoginBase = new Uri("https://login.microsoftonline.com/"),
        ApplicationKey = ApplicationKeys.Microsoft,
        DriveSignIn = OAuthServices.MicrosoftOneDrive,
        SiteSignIn = OAuthServices.MicrosoftSharePoint,
    };

    /// <summary>The China cloud operated by 21Vianet.</summary>
    public static GraphNationalCloud China { get; } = new()
    {
        Key = "china",
        DisplayName = "Microsoft Graph (China, operated by 21Vianet)",
        ApiBase = new Uri("https://microsoftgraph.chinacloudapi.cn/v1.0/"),
        LoginBase = new Uri("https://login.chinacloudapi.cn/"),
        ApplicationKey = ApplicationKeys.MicrosoftChina,
        DriveSignIn = OAuthServices.MicrosoftOneDriveChina,
        SiteSignIn = OAuthServices.MicrosoftSharePointChina,
    };

    /// <summary>Every served cloud, in a stable order.</summary>
    public static IReadOnlyList<GraphNationalCloud> All { get; } = Array.AsReadOnly([Global, China]);

    /// <summary>The cloud with the given <see cref="GraphNationalCloud.Key"/>, or <c>null</c>.</summary>
    /// <param name="key">The key; compared ordinally.</param>
    public static GraphNationalCloud? Find(string? key)
    {
        foreach (GraphNationalCloud cloud in All)
        {
            if (string.Equals(cloud.Key, key, StringComparison.Ordinal))
            {
                return cloud;
            }
        }

        return null;
    }

    /// <summary>
    /// The cloud a catalogue entry of the family belongs to, by its preset's <see cref="PresetKeys.Cloud"/>
    /// (an entry without the key is a global one).
    /// </summary>
    /// <param name="descriptor">The catalogue entry.</param>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.NotSupported"/> for a cloud that is not served (the retired Germany cloud).</exception>
    public static GraphNationalCloud ForDescriptor(ProviderDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        string key = descriptor.Preset.GetValue(PresetKeys.Cloud) ?? Global.Key;
        return Find(key) ?? throw new StorageException(
            StorageErrorKind.NotSupported,
            $"The national cloud '{key}' of the storage kind '{descriptor.Key}' is not served; its operator shut it down.");
    }
}
