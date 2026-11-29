using System.Collections.ObjectModel;
using Drivio.Core.Providers;

namespace Drivio.Core.Policy;

/// <summary>
/// An account-free machine policy an administrator sets on this computer (there is no account, no seat and no
/// term): which storage tabs, presets and sections the add-drive gallery and the drive form show, whether
/// export and import are allowed, and - per storage kind - forced-and-locked drive axes and a server-address
/// allow-list (<see cref="StorageKindPolicy"/>).
/// </summary>
/// <remarks>
/// <para><b>Where it lives.</b> A policy is loaded by an <see cref="IMachinePolicySource"/> from a file an
/// administrator writes; the engine carries the loaded policy in <see cref="Capabilities.MachineFacts.Policy"/>
/// and the user interface reads it from there. No policy at all (a <see langword="null"/>
/// <see cref="Capabilities.MachineFacts.Policy"/>) and a default-constructed <see cref="MachinePolicy"/>
/// (<see cref="None"/>) both reproduce the product's behaviour without any policy.</para>
/// <para><b>Subtract only.</b> A policy can hide a surface and can turn a technically-available capability into
/// <see cref="Capabilities.CapabilityReason.DisabledByPolicy"/>, but never grants a capability the machine
/// cannot provide: see <see cref="Capabilities.CapabilityProfile"/> and <see cref="StorageKindPolicy"/>. The
/// single exception is <see cref="ShowRetiredKinds"/>, which only reveals more already-implementable gallery
/// tiles - gallery tile display is not a capability, so showing more of it breaks nothing.</para>
/// <para><b>Serialisation.</b> Plain <c>System.Text.Json</c> round-trips the record; enumerations are written
/// as their member names.</para>
/// </remarks>
public sealed record MachinePolicy
{
    /// <summary>Whether the Personal gallery tab is shown. Default <see langword="true"/>; <see langword="false"/> hides it.</summary>
    public bool ShowPersonalTab { get; init; } = true;

    /// <summary>Whether the Business gallery tab is shown. Default <see langword="true"/>; <see langword="false"/> hides it.</summary>
    public bool ShowBusinessTab { get; init; } = true;

    /// <summary>Whether the Enterprise gallery tab is shown. Default <see langword="true"/>; <see langword="false"/> hides it.</summary>
    public bool ShowEnterpriseTab { get; init; } = true;

    /// <summary>Whether the NAS gallery tab is shown. Default <see langword="true"/>; <see langword="false"/> hides it.</summary>
    public bool ShowNasTab { get; init; } = true;

    /// <summary>
    /// Whether the whole add-drive gallery is hidden. Default <see langword="false"/>; <see langword="true"/>
    /// hides every tab, so no new drive can be added (existing drives keep working).
    /// </summary>
    public bool HideAllStorageTabs { get; init; }

    /// <summary>
    /// Whether the gallery additionally shows the implementable <see cref="ProviderVisibility.Hidden"/> and
    /// <see cref="ProviderVisibility.Legacy"/> tiles of each tab. Default <see langword="false"/>;
    /// <see langword="true"/> reveals them as a managed convenience. This is display-only among already
    /// implementable kinds: it never reveals a non-implementable or retired kind and never unlocks a feature,
    /// so - unlike every other switch here - it may show more. It is the one "show-more" switch that does not
    /// breach the subtract-only rule, because a gallery tile is not a capability.
    /// </summary>
    public bool ShowRetiredKinds { get; init; }

    /// <summary>
    /// Whether the NAS brand-preset tiles (the <see cref="ProviderPreset.ServerBrand"/> presets under the
    /// NAS tab) are shown. Default <see langword="true"/>; <see langword="false"/> hides them.
    /// </summary>
    public bool ShowNasVendorPresets { get; init; } = true;

    /// <summary>Whether the drive form's advanced block is shown. Default <see langword="true"/>; <see langword="false"/> hides it.</summary>
    public bool ShowAdvancedOptions { get; init; } = true;

    /// <summary>
    /// Whether the proxy controls are shown: the application-wide proxy settings section and the per-drive
    /// proxy controls. Default <see langword="true"/>; <see langword="false"/> hides both.
    /// </summary>
    public bool ShowProxySettings { get; init; } = true;

    /// <summary>Whether exporting the configuration is forbidden. Default <see langword="false"/>.</summary>
    public bool ForbidExport { get; init; }

    /// <summary>Whether importing a configuration is forbidden. Default <see langword="false"/>.</summary>
    public bool ForbidImport { get; init; }

    /// <summary>Forces the application-wide read-cache lifetime in seconds; <see langword="null"/> leaves the user's choice in force.</summary>
    public int? ForceReadCacheLifetimeSeconds { get; init; }

    /// <summary>Forces the application-wide write-cache lifetime in seconds; <see langword="null"/> leaves the user's choice in force.</summary>
    public int? ForceWriteCacheLifetimeSeconds { get; init; }

    /// <summary>
    /// The per-storage-kind policy, keyed by <see cref="ProviderDescriptor.Key"/> (ordinal). Empty (the
    /// default) means no per-kind policy; a kind not present in the dictionary has none.
    /// </summary>
    public IReadOnlyDictionary<string, StorageKindPolicy> StorageKinds { get; init; } =
        ReadOnlyDictionary<string, StorageKindPolicy>.Empty;

    /// <summary>The permissive default policy (every switch at its default, no per-kind policy), for clarity at call sites.</summary>
    public static MachinePolicy None { get; } = new();

    /// <summary>The per-kind policy of a storage kind. A WebDAV NAS brand preset inherits the generic WebDAV entry unless it has an explicit entry.</summary>
    /// <param name="storageKey">The catalogue key of the storage kind; <see langword="null"/> gives <see langword="null"/>.</param>
    /// <returns>The entry of <see cref="StorageKinds"/> for the key, or <see langword="null"/> when there is none.</returns>
    public StorageKindPolicy? ForStorage(string? storageKey)
    {
        if (storageKey is null)
        {
            return null;
        }

        if (StorageKinds.TryGetValue(storageKey, out StorageKindPolicy? policy))
        {
            return policy;
        }

        ProviderDescriptor? descriptor = StorageCatalog.Find(storageKey);
        return descriptor is { Category: ProviderCategory.Nas, Family: ProviderFamilies.WebDav, Preset.ServerBrand: not null }
            && StorageKinds.TryGetValue(StorageKeys.WebDav, out policy)
                ? policy
                : null;
    }
}
