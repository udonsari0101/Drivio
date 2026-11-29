using Drivio.Core.Providers;
using Drivio.Localization;

namespace Drivio.App.Drives;

/// <summary>
/// The groups of the storage list on the wizard's Storage step (docs/UI.md, "Add and edit drive"): storage kinds are
/// grouped by what the user needs to have ready, not by audience. The groups appear in this order.
/// </summary>
internal enum StorageGroup
{
    /// <summary>Cloud services the user signs in to with a browser.</summary>
    Browser = 0,

    /// <summary>Services that take their own account fields (an e-mail address or account name and a password, service keys).</summary>
    Account = 1,

    /// <summary>Storage reached by a server address: WebDAV, SFTP, FTP, the NAS presets and other servers with a host field.</summary>
    Server = 2,

    /// <summary>Object storage: S3-compatible services, Azure, Backblaze B2, Google Cloud Storage, Swift and similar.</summary>
    Keys = 3,
}

/// <summary>One group of the storage list: its caption and its accessible identity. Equal by <see cref="Group"/>.</summary>
/// <param name="Group">The group.</param>
/// <param name="TextKey">The string key of the group heading.</param>
internal sealed record StorageGroupInfo(StorageGroup Group, string TextKey)
{
    /// <summary>The automation id of the group in the list: <c>DriveForm_Group_&lt;Group&gt;</c>.</summary>
    public string AutomationId => "DriveForm_Group_" + Group;

    /// <summary>The heading in the language in force: what a screen reader announces for the group.</summary>
    /// <returns>The heading.</returns>
    public override string ToString() => Drivio.App.Localization.LocalizationSource.Current.Localizer[TextKey];
}

/// <summary>
/// Decides the group of a storage kind from its catalogue metadata. The rule is the one of docs/UI.md and the same as
/// the cross-platform shell's (<c>ui/DriveFacts.cs</c>, <c>DriveFacts.Need</c>), so that both clients put every kind
/// into the same group. Checked in this order:
/// <list type="number">
/// <item><description><see cref="StorageGroup.Keys"/>: an object-storage family (<see cref="ProviderFamilies.S3"/>,
/// <see cref="ProviderFamilies.AzureStorage"/>, <see cref="ProviderFamilies.BackblazeB2"/>,
/// <see cref="ProviderFamilies.GoogleCloudStorage"/>, <see cref="ProviderFamilies.Swift"/>), or any kind whose sign-in
/// includes a key pair (<see cref="ProviderAuthStyles.AccessKey"/>). Google Cloud Storage signs in with a browser but is
/// listed with the other object stores, as docs/UI.md names it there.</description></item>
/// <item><description><see cref="StorageGroup.Server"/>: a NAS-category kind (<see cref="ProviderCategory.Nas"/>), a
/// server-brand preset (<see cref="ProviderPreset.ServerBrand"/>), or a kind with a persisted
/// <see cref="FieldKeys.Host"/> field the user fills in (WebDAV, the NAS presets, SFTP, FTP, SAS LSAF).</description></item>
/// <item><description><see cref="StorageGroup.Browser"/>: <see cref="ProviderDescriptor.UsesBrowserSignIn"/> (browser or
/// embedded-browser sign-in).</description></item>
/// <item><description><see cref="StorageGroup.Account"/>: every other kind (its own e-mail or account name and
/// password, maybe a one-time code or a service key).</description></item>
/// </list>
/// The audience category (Personal, Business, Enterprise) plays no part except for the NAS kinds. Every kind therefore
/// lands in exactly one group.
/// </summary>
internal static class StorageGroups
{
    private static readonly HashSet<string> ObjectStorageFamilies = new(StringComparer.Ordinal)
    {
        ProviderFamilies.S3,
        ProviderFamilies.AzureStorage,
        ProviderFamilies.BackblazeB2,
        ProviderFamilies.GoogleCloudStorage,
        ProviderFamilies.Swift,
    };

    /// <summary>The groups in list order, each with its heading key.</summary>
    public static IReadOnlyList<StorageGroupInfo> All { get; } =
    [
        new(StorageGroup.Browser, UiStringKeys.DriveForm.GroupBrowser),
        new(StorageGroup.Account, UiStringKeys.DriveForm.GroupAccount),
        new(StorageGroup.Server, UiStringKeys.DriveForm.GroupServer),
        new(StorageGroup.Keys, UiStringKeys.DriveForm.GroupKeys),
    ];

    /// <summary>The group of a storage kind (see the class summary for the rule).</summary>
    /// <param name="descriptor">The storage kind.</param>
    /// <returns>The group.</returns>
    public static StorageGroup Of(ProviderDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (ObjectStorageFamilies.Contains(descriptor.Family) || descriptor.Auth.HasFlag(ProviderAuthStyles.AccessKey))
        {
            return StorageGroup.Keys;
        }

        if (descriptor.Category == ProviderCategory.Nas
            || descriptor.Preset.ServerBrand is not null
            || descriptor.GetField(FieldKeys.Host) is { IsPersisted: true })
        {
            return StorageGroup.Server;
        }

        return descriptor.UsesBrowserSignIn ? StorageGroup.Browser : StorageGroup.Account;
    }

    /// <summary>The group description of a group.</summary>
    /// <param name="group">The group.</param>
    /// <returns>The shared description.</returns>
    public static StorageGroupInfo Info(StorageGroup group) => All[(int)group];
}
