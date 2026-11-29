using Drivio.Core.FileSystem;
using Drivio.Core.Policy;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Core.Capabilities;

/// <summary>
/// The capability profile of this product: a pure function of <see cref="MachineFacts"/> and the storage
/// catalogue. Immutable and thread-safe; performs no I/O; never throws for unknown input.
/// </summary>
/// <remarks>
/// Answers are derived from the facts <b>including the optional administrator policy</b>
/// (<see cref="MachineFacts.Policy"/>). The policy can only subtract: it can turn a technically-available
/// answer into <see cref="CapabilityReason.DisabledByPolicy"/>, but never turn a technically-unavailable
/// answer into available. Forcing an axis to its permissive value (force read-write, force local disk, force
/// public) locks the control in the form but makes no capability change here; a <see langword="null"/> policy
/// reproduces the answers the profile gives without any policy.
/// The rules, in full:
/// <list type="bullet">
/// <item><description><b>Storage usable</b>: the key is in <see cref="StorageCatalog"/>, the entry is implementable, and
/// the key is among <see cref="MachineFacts.ImplementedStorageKeys"/> - a registered provider factory
/// serves this very kind, not merely another kind of the same family.</description></item>
/// <item><description><b>Storage writable</b>: usable, and the capabilities - the connected provider's when given, otherwise
/// the catalogue's typical ones - include <see cref="ProviderCapabilities.Write"/>.</description></item>
/// <item><description><b>Storage features</b> (file lock, keep modified time, trash, capacity override): decided from the
/// same capabilities. Without a storage key they answer for a storage that can do everything.</description></item>
/// <item><description><b>Engine features</b> (bandwidth limits, process monitoring, quick operations, ...): available when
/// <see cref="MachineFacts.Features"/> has the part; quick operations additionally need the Explorer
/// integration; cache encryption additionally needs the facility in Windows.</description></item>
/// <item><description><b>Mount kinds</b>: see <see cref="QueryMount"/>.</description></item>
/// </list>
/// </remarks>
public sealed class CapabilityProfile : ICapabilityProfile
{
    /// <summary>Creates the profile for a set of facts.</summary>
    /// <param name="facts">The facts; must not be <see langword="null"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="facts"/> is <see langword="null"/>.</exception>
    public CapabilityProfile(MachineFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        Facts = facts;
    }

    /// <inheritdoc />
    public MachineFacts Facts { get; }

    /// <inheritdoc />
    public CapabilityAnswer Query(AppFeature feature, CapabilityQuery query = default) => feature switch
    {
        AppFeature.UseStorage => UseStorage(query, required: true),
        AppFeature.WriteStorage => WriteStorage(query, required: true),

        AppFeature.LocalDisk => PolicySubtract(
            AnyMount(
                kind => kind.Appearance == MountAppearance.LocalDisk,
                new MountKind(MountTargetKind.DriveLetter, MountAppearance.LocalDisk, MountScope.Private)),
            KindPolicy(query.StorageKey)?.ForceAppearance == MountAppearance.NetworkDrive),
        AppFeature.PublicScope => PolicySubtract(
            AnyMount(
                kind => kind.Scope == MountScope.Public,
                new MountKind(MountTargetKind.DriveLetter, MountAppearance.LocalDisk, MountScope.Public)),
            KindPolicy(query.StorageKey)?.ForceScope == MountScope.Private),
        AppFeature.FolderMount => AnyMount(
            kind => kind.Target == MountTargetKind.Folder,
            new MountKind(MountTargetKind.Folder, MountAppearance.LocalDisk, MountScope.Private)),
        AppFeature.ConnectAtBoot => ConnectAtBoot(),
        AppFeature.LanShare => LanShare(),
        AppFeature.ElevatedVisibility => ElevatedVisibility(),
        AppFeature.DriveIcon => Facts.Mounter is { CanRegisterShellPresentation: false }
            ? CapabilityAnswer.Unavailable(CapabilityReason.NotImplemented)
            : CapabilityAnswer.Available,

        AppFeature.FileLock => Engine(EngineFeatures.FileLock)
            .And(UseStorage(query, required: false))
            .And(StorageHasAny(query, ProviderCapabilities.Locking | ProviderCapabilities.CheckOut))
            .And(KindPolicy(query.StorageKey)?.ForceFileLock == false
                ? CapabilityAnswer.Unavailable(CapabilityReason.DisabledByPolicy)
                : CapabilityAnswer.Available),
        AppFeature.BandwidthLimit => Engine(EngineFeatures.BandwidthLimits),
        AppFeature.QuickOperations => Engine(EngineFeatures.QuickOperations)
            .And(Facts.ShellExtensionRegistered
                ? CapabilityAnswer.Available
                : CapabilityAnswer.Unavailable(CapabilityReason.RequiresShellExtension))
            .And(WriteStorage(query, required: false)),
        AppFeature.ProcessMonitoring => Engine(EngineFeatures.ProcessMonitoring),
        AppFeature.ProcessAccessRestriction => Engine(EngineFeatures.ProcessAccessRestriction),
        AppFeature.KeepModifiedTime => WriteStorage(query, required: false)
            .And(StorageHasAny(query, ProviderCapabilities.SetModifiedTime | ProviderCapabilities.ModifiedTimeOnUpload)),
        AppFeature.CapacityOverride => GetCapabilities(query) is { } capabilities && (capabilities & ProviderCapabilities.SpaceInfo) != 0
            ? CapabilityAnswer.Unavailable(CapabilityReason.StorageReportsCapacity)
            : CapabilityAnswer.Available,
        AppFeature.RefreshInterval => RefreshInterval(query),
        AppFeature.ProviderTrash => UseStorage(query, required: false)
            .And(StorageHasAny(query, ProviderCapabilities.Trash)),
        AppFeature.DeferredUpload => Engine(EngineFeatures.DeferredUpload),
        AppFeature.PersistentMetadata => Engine(EngineFeatures.PersistentMetadata),
        AppFeature.CacheEncryption => Engine(EngineFeatures.CacheEncryption)
            .And(Facts.FileEncryptionAvailable
                ? CapabilityAnswer.Available
                : CapabilityAnswer.Unavailable(CapabilityReason.FileEncryptionUnavailable)),

        AppFeature.Export => Engine(EngineFeatures.ConfigurationExchange)
            .And(Facts.Policy is { ForbidExport: true }
                ? CapabilityAnswer.Unavailable(CapabilityReason.DisabledByPolicy)
                : CapabilityAnswer.Available),
        AppFeature.Import => Engine(EngineFeatures.ConfigurationExchange)
            .And(Facts.Policy is { ForbidImport: true }
                ? CapabilityAnswer.Unavailable(CapabilityReason.DisabledByPolicy)
                : CapabilityAnswer.Available),
        AppFeature.AppLock => Engine(EngineFeatures.AppLock),

        _ => CapabilityAnswer.Unavailable(CapabilityReason.Unknown),
    };

    /// <summary>Tells whether one combination of mount target, appearance and scope can be mounted now.</summary>
    /// <remarks>
    /// <list type="number">
    /// <item><description>A driver that is not <see cref="DriverState.Ready"/> makes every kind unavailable with the matching
    /// driver reason.</description></item>
    /// <item><description>When <see cref="MachineFacts.Mounter"/> is present, its
    /// <see cref="MounterCapabilities.GetAvailability"/> decides: available, requires elevation, requires
    /// service, driver unavailable, unsupported (<see cref="CapabilityReason.NotSupportedByWindows"/>) or
    /// not implemented.</description></item>
    /// <item><description>Otherwise the built-in expectation is used: private mounts on a letter (network drive or local
    /// disk) and private local-disk mounts into a folder are available; every public mount needs the
    /// service component or an elevated engine (<see cref="CapabilityReason.RequiresService"/>); a folder
    /// mount with network-drive appearance is reported as <see cref="CapabilityReason.NotImplemented"/>
    /// until a mounter states otherwise.</description></item>
    /// </list>
    /// </remarks>
    /// <param name="kind">The combination.</param>
    /// <returns>The answer.</returns>
    public CapabilityAnswer QueryMount(MountKind kind)
    {
        if (DriverReason(Facts.Driver) is { } driverReason)
        {
            return CapabilityAnswer.Unavailable(driverReason);
        }

        if (Facts.Mounter is { } mounter)
        {
            return mounter.GetAvailability(kind) switch
            {
                MountAvailability.Available => CapabilityAnswer.Available,
                MountAvailability.RequiresElevation => CapabilityAnswer.Unavailable(CapabilityReason.RequiresElevation),
                MountAvailability.RequiresService => CapabilityAnswer.Unavailable(CapabilityReason.RequiresService),
                MountAvailability.DriverUnavailable => CapabilityAnswer.Unavailable(
                    DriverReason(mounter.Driver.State) ?? CapabilityReason.DriverUnusable),
                MountAvailability.NotImplemented => CapabilityAnswer.Unavailable(CapabilityReason.NotImplemented),
                _ => CapabilityAnswer.Unavailable(CapabilityReason.NotSupportedByWindows),
            };
        }

        if (kind.Target == MountTargetKind.Folder && kind.Appearance == MountAppearance.NetworkDrive)
        {
            return CapabilityAnswer.Unavailable(CapabilityReason.NotImplemented);
        }

        if (kind.Scope == MountScope.Public && !Facts.ServiceAvailable && !Facts.IsElevated)
        {
            return CapabilityAnswer.Unavailable(CapabilityReason.RequiresService);
        }

        return CapabilityAnswer.Available;
    }

    private static CapabilityReason? DriverReason(DriverState state) => state switch
    {
        DriverState.Ready => null,
        DriverState.NotInstalled => CapabilityReason.DriverNotInstalled,
        DriverState.VersionUnsupported => CapabilityReason.DriverVersionUnsupported,
        DriverState.RebootRequired => CapabilityReason.DriverRebootRequired,
        _ => CapabilityReason.DriverUnusable,
    };

    private CapabilityAnswer Engine(EngineFeatures feature) =>
        Facts.Has(feature) ? CapabilityAnswer.Available : CapabilityAnswer.Unavailable(CapabilityReason.NotImplemented);

    private CapabilityAnswer UseStorage(CapabilityQuery query, bool required)
    {
        if (query.StorageKey is null && !required)
        {
            return CapabilityAnswer.Available;
        }

        ProviderDescriptor? descriptor = StorageCatalog.Find(query.StorageKey);
        if (descriptor is null)
        {
            return CapabilityAnswer.Unavailable(CapabilityReason.StorageUnknown, query.StorageKey);
        }

        if (!descriptor.IsImplementable)
        {
            return CapabilityAnswer.Unavailable(CapabilityReason.StorageRetired, descriptor.DisplayName);
        }

        if (KindPolicy(descriptor.Key)?.Disabled == true)
        {
            return CapabilityAnswer.Unavailable(CapabilityReason.DisabledByPolicy);
        }

        return Facts.IsStorageImplemented(descriptor.Key)
            ? CapabilityAnswer.Available
            : CapabilityAnswer.Unavailable(CapabilityReason.StorageNotImplemented, descriptor.DisplayName);
    }

    private CapabilityAnswer WriteStorage(CapabilityQuery query, bool required)
    {
        CapabilityAnswer usable = UseStorage(query, required);
        if (!usable.IsAvailable)
        {
            return usable;
        }

        CapabilityAnswer technical = GetCapabilities(query) is { } capabilities && (capabilities & ProviderCapabilities.Write) == 0
            ? CapabilityAnswer.Unavailable(CapabilityReason.StorageReadOnly)
            : CapabilityAnswer.Available;

        // Administrator policy may force read-only; it can only subtract. This cascades to QuickOperations and
        // KeepModifiedTime, which both .And(WriteStorage(...)).
        return PolicySubtract(technical, KindPolicy(query.StorageKey)?.ForceReadOnly == true);
    }

    /// <summary>The per-storage-kind administrator policy, or <see langword="null"/> when there is none.</summary>
    private StorageKindPolicy? KindPolicy(string? key) => Facts.Policy?.ForStorage(key);

    /// <summary>
    /// Subtracts an administrator-policy restriction: an available answer becomes
    /// <see cref="CapabilityReason.DisabledByPolicy"/> when <paramref name="forbidden"/>, and an already
    /// unavailable answer is kept unchanged (policy may only subtract, never grant).
    /// </summary>
    private static CapabilityAnswer PolicySubtract(CapabilityAnswer technical, bool forbidden) =>
        technical.IsAvailable && forbidden ? CapabilityAnswer.Unavailable(CapabilityReason.DisabledByPolicy) : technical;

    private static CapabilityAnswer StorageHasAny(CapabilityQuery query, ProviderCapabilities anyOf) =>
        GetCapabilities(query) is { } capabilities && (capabilities & anyOf) == 0
            ? CapabilityAnswer.Unavailable(CapabilityReason.StorageLacksFeature)
            : CapabilityAnswer.Available;

    /// <summary>The capabilities to judge by: the connected provider's, else the catalogue's typical ones, else unknown.</summary>
    private static ProviderCapabilities? GetCapabilities(CapabilityQuery query)
    {
        if (query.Provider is { } provider)
        {
            return provider.Capabilities;
        }

        return StorageCatalog.Find(query.StorageKey)?.TypicalCapabilities;
    }

    private static CapabilityAnswer RefreshInterval(CapabilityQuery query)
    {
        ProviderDescriptor? descriptor = StorageCatalog.Find(query.StorageKey);
        if (descriptor is null)
        {
            return CapabilityAnswer.Unavailable(CapabilityReason.StorageUnknown, query.StorageKey);
        }

        return descriptor.OffersRefreshInterval
            ? CapabilityAnswer.Available
            : CapabilityAnswer.Unavailable(CapabilityReason.NotApplicableToStorage);
    }

    private CapabilityAnswer AnyMount(Func<MountKind, bool> filter, MountKind representative)
    {
        foreach (MountKind kind in MountKind.All)
        {
            if (filter(kind) && QueryMount(kind).IsAvailable)
            {
                return CapabilityAnswer.Available;
            }
        }

        return QueryMount(representative);
    }

    private CapabilityAnswer ConnectAtBoot()
    {
        if (DriverReason(Facts.Driver) is { } driverReason)
        {
            return CapabilityAnswer.Unavailable(driverReason);
        }

        bool canMountBeforeSignIn = Facts.Mounter?.CanMountBeforeSignIn ?? Facts.ServiceAvailable;
        if (!canMountBeforeSignIn)
        {
            return CapabilityAnswer.Unavailable(CapabilityReason.RequiresService);
        }

        return Query(AppFeature.PublicScope);
    }

    private CapabilityAnswer LanShare()
    {
        if (DriverReason(Facts.Driver) is { } driverReason)
        {
            return CapabilityAnswer.Unavailable(driverReason);
        }

        if (Facts.Mounter is { } mounter)
        {
            return mounter.CanShareOnLan
                ? CapabilityAnswer.Available
                : CapabilityAnswer.Unavailable(Facts.ServiceAvailable ? CapabilityReason.NotImplemented : CapabilityReason.RequiresService);
        }

        return Facts.ServiceAvailable
            ? CapabilityAnswer.Available
            : CapabilityAnswer.Unavailable(CapabilityReason.RequiresService);
    }

    private CapabilityAnswer ElevatedVisibility()
    {
        bool canMap = Facts.Mounter?.CanMapLinkedLogonSession ?? Facts.ServiceAvailable;
        return canMap ? CapabilityAnswer.Available : CapabilityAnswer.Unavailable(CapabilityReason.RequiresService);
    }
}
