using System.Text.Json.Serialization;
using Drivio.Core.Capabilities;
using Drivio.Core.FileSystem;
using Drivio.Core.Settings;
using Drivio.Core.Storage;

namespace Drivio.Core.Drives;

/// <summary>Whether a drive can be written to, and if not, why.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DriveAccessMode>))]
public enum DriveAccessMode
{
    /// <summary>Reading and writing.</summary>
    ReadWrite = 0,

    /// <summary>Read-only because the drive's "read-only" option is on.</summary>
    ReadOnlyByOption = 1,

    /// <summary>Read-only because the storage, the share or the credentials cannot write.</summary>
    ReadOnlyByStorage = 2,
}

/// <summary>
/// A stored option of a drive that cannot be honoured on this machine right now, with the technical reason
/// and what is done instead. The stored option itself is never changed: it takes effect as soon as the
/// reason is gone.
/// </summary>
public sealed record UnhonouredOption
{
    /// <summary>The option (a constant of <see cref="DriveOptionKeys"/>).</summary>
    public required string OptionKey { get; init; }

    /// <summary>Why it cannot be honoured: always an unavailable answer.</summary>
    public required CapabilityAnswer Reason { get; init; }

    /// <summary>
    /// String key of the short text that says what is used instead (<see cref="DriveStringKeys.Fallbacks"/>),
    /// for example "mounted as a private drive"; <see langword="null"/> when the option is simply off.
    /// </summary>
    public string? FallbackKey { get; init; }

    /// <summary>String key of the option's caption (<see cref="DriveStringKeys.OptionLabel"/>).</summary>
    [JsonIgnore]
    public string LabelKey => DriveStringKeys.OptionLabel(OptionKey);

    /// <summary>String key of the reason's message.</summary>
    [JsonIgnore]
    public string ReasonKey => Reason.ReasonKey ?? CapabilityStringKeys.Reasons.Unknown;
}

/// <summary>
/// How a drive's options are actually applied on this machine: the stored options with every one that
/// cannot be honoured replaced by the nearest behaviour that can. Computed by <see cref="DriveOptionResolver"/>.
/// </summary>
public sealed record EffectiveDriveOptions
{
    /// <summary>Whether the storage kind can be used at all; when unavailable the drive cannot be connected and its row is disabled.</summary>
    public required CapabilityAnswer Storage { get; init; }

    /// <summary>The combination the definition asks for.</summary>
    public required MountKind RequestedMount { get; init; }

    /// <summary>The combination that will be mounted: the requested one, or the nearest available one.</summary>
    public required MountKind Mount { get; init; }

    /// <summary>
    /// Whether <see cref="Mount"/> can be mounted. Unavailable only when no combination at all is possible
    /// (for example without the file-system driver); <see cref="Mount"/> then equals
    /// <see cref="RequestedMount"/> and the connect fails with this reason.
    /// </summary>
    public required CapabilityAnswer MountAnswer { get; init; }

    /// <summary>Whether and why the drive is read-only.</summary>
    public DriveAccessMode Access { get; init; }

    /// <summary>The proxy mode in force.</summary>
    public DriveProxyMode ProxyMode { get; init; }

    /// <summary>Whether the drive is connected at boot by the service component.</summary>
    public bool ConnectAtBoot { get; init; }

    /// <summary>Whether storage-side file locks are taken.</summary>
    public bool FileLock { get; init; }

    /// <summary>Whether modification times set by programs are stored in the storage.</summary>
    public bool KeepModifiedTime { get; init; }

    /// <summary>Whether process access is recorded.</summary>
    public bool MonitorProcessAccess { get; init; }

    /// <summary>Whether quick copy, move and delete is offered for the drive.</summary>
    public bool QuickOperations { get; init; }

    /// <summary>Whether the speed caps are applied.</summary>
    public bool LimitBandwidth { get; init; }

    /// <summary>Whether the process access policy is enforced.</summary>
    public bool RestrictProcessAccess { get; init; }

    /// <summary>Whether the product creates the drive's network share.</summary>
    public bool LanShare { get; init; }

    /// <summary>Whether metadata is kept in the persistent database.</summary>
    public bool PersistMetadata { get; init; }

    /// <summary>The upload mode in force.</summary>
    public UploadMode UploadMode { get; init; }

    /// <summary>The local-disk technique in force.</summary>
    public LocalDiskVariant LocalDiskVariant { get; init; }

    /// <summary>The stored options that are not honoured, in the order of the drive form. Never <see langword="null"/>; empty when everything is honoured.</summary>
    public IReadOnlyList<UnhonouredOption> Unhonoured { get; init; } = [];

    /// <summary>True when the drive can be connected: the storage is usable and a mount is possible.</summary>
    [JsonIgnore]
    public bool CanConnect => Storage.IsAvailable && MountAnswer.IsAvailable;

    /// <summary>True when the drive is read-only for either reason.</summary>
    [JsonIgnore]
    public bool IsReadOnly => Access != DriveAccessMode.ReadWrite;
}

/// <summary>
/// Decides how a drive's stored options are applied on this machine. Pure and thread-safe.
/// </summary>
/// <remarks>
/// The rule behind every decision: a stored option is never changed and never silently ignored. When the
/// capability profile says an option is not possible, the nearest possible behaviour is used, and the
/// option is listed in <see cref="EffectiveDriveOptions.Unhonoured"/> so that the drive row can show the
/// "option unavailable on this system" indicator with the technical reason. This is also what happens to
/// drives imported from another machine.
/// </remarks>
public static class DriveOptionResolver
{
    /// <summary>
    /// The mount kinds to try for a requested kind, most similar first: the requested kind itself; then
    /// private instead of public; then network drive instead of local disk; then both; then the same four
    /// on a drive letter instead of a folder. Kinds that would repeat are left out.
    /// </summary>
    /// <param name="requested">The kind the definition asks for.</param>
    /// <returns>One to eight distinct kinds, starting with <paramref name="requested"/> and ending with a private network drive on a letter.</returns>
    public static IReadOnlyList<MountKind> GetFallbackOrder(MountKind requested)
    {
        var order = new List<MountKind>(8);
        foreach (MountTargetKind target in new[] { requested.Target, MountTargetKind.DriveLetter })
        {
            foreach (MountAppearance appearance in new[] { requested.Appearance, MountAppearance.NetworkDrive })
            {
                foreach (MountScope scope in new[] { requested.Scope, MountScope.Private })
                {
                    var kind = new MountKind(target, appearance, scope);
                    if (!order.Contains(kind))
                    {
                        order.Add(kind);
                    }
                }
            }
        }

        return order;
    }

    /// <summary>Resolves the options of one drive.</summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description><b>Mount.</b> The first available kind of <see cref="GetFallbackOrder"/> is used. Each of scope,
    /// appearance and target that differs from the request is reported, with the reason the requested
    /// kind is unavailable.</description></item>
    /// <item><description><b>Plug-and-play disk, network share, connect at boot.</b> Reported when the mounter or the service
    /// cannot do it, when the effective mount is not public (boot, share) or not a local disk (share), or
    /// when the application setting for boot connections is off. When the mount is not public or not a
    /// local disk only because it fell back, the reason of that fallback is reported.</description></item>
    /// <item><description><b>Access.</b> Read-only by option when the option is on; otherwise read-only by storage when the
    /// storage cannot write (never reported as unhonoured - it is a fact of the storage, shown by the
    /// read-only indicator).</description></item>
    /// <item><description><b>File lock, keep modified time, process monitoring, quick operations, speed caps, process access
    /// restriction, persistent metadata, deferred upload.</b> Each is off and reported when its capability
    /// is unavailable; quick operations also when the application-wide switch is off.</description></item>
    /// <item><description><b>Proxy.</b> "Use the application's proxy" without a configured application proxy, and "use the
    /// drive's own proxy" without a configured one, connect directly and are reported.</description></item>
    /// </list>
    /// </remarks>
    /// <param name="definition">The drive; must not be <see langword="null"/>.</param>
    /// <param name="profile">The capability profile; must not be <see langword="null"/>.</param>
    /// <param name="settings">The application settings, for the checks that depend on them (proxy, quick operations, boot connections); <see langword="null"/> skips those checks.</param>
    /// <param name="provider">The connected provider's information; <see langword="null"/> while the drive is not connected (the catalogue's typical capabilities are then used).</param>
    /// <returns>The effective options.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> or <paramref name="profile"/> is <see langword="null"/>.</exception>
    public static EffectiveDriveOptions Resolve(
        DriveDefinition definition, ICapabilityProfile profile, AppSettings? settings = null, ProviderInfo? provider = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(profile);

        DriveMountOptions mount = definition.Mount;
        DriveBehaviorOptions behavior = definition.Behavior;
        DriveAdvancedOptions advanced = definition.Advanced;
        var query = new CapabilityQuery(definition.StorageKey, definition.SubKind, provider);
        var unhonoured = new List<UnhonouredOption>();

        // ---- mount kind
        MountKind requested = mount.Kind;
        MountKind effective = requested;
        CapabilityAnswer requestedAnswer = profile.QueryMount(requested);
        CapabilityAnswer mountAnswer = requestedAnswer;
        if (!requestedAnswer.IsAvailable)
        {
            foreach (MountKind candidate in GetFallbackOrder(requested))
            {
                if (profile.QueryMount(candidate).IsAvailable)
                {
                    effective = candidate;
                    mountAnswer = CapabilityAnswer.Available;
                    break;
                }
            }
        }

        if (effective.Target != requested.Target)
        {
            Report(unhonoured, DriveOptionKeys.MountUseLetter, requestedAnswer, DriveStringKeys.Fallbacks.DriveLetter);
        }

        if (effective.Appearance != requested.Appearance)
        {
            Report(unhonoured, DriveOptionKeys.LocalDisk, requestedAnswer, DriveStringKeys.Fallbacks.NetworkDrive);
        }

        if (effective.Scope != requested.Scope)
        {
            Report(unhonoured, DriveOptionKeys.Scope, requestedAnswer, DriveStringKeys.Fallbacks.PrivateScope);
        }

        bool isLocalDisk = effective.Appearance == MountAppearance.LocalDisk;
        bool isPublic = effective.Scope == MountScope.Public;

        LocalDiskVariant variant = isLocalDisk ? mount.LocalDiskVariant : LocalDiskVariant.Standard;
        if (variant != LocalDiskVariant.Standard
            && !(profile.Facts.Mounter?.LocalDiskVariants.Contains(variant) ?? false))
        {
            Report(unhonoured, DriveOptionKeys.LocalDiskVariant,
                CapabilityAnswer.Unavailable(CapabilityReason.NotImplemented), DriveStringKeys.Fallbacks.StandardLocalDisk);
            variant = LocalDiskVariant.Standard;
        }

        // A requirement that fails only because the mount itself fell back is reported with the reason of
        // the fallback (for example "needs the service component"), not with "needs a public drive".
        CapabilityAnswer needsPublic = requested.Scope == MountScope.Public
            ? requestedAnswer
            : CapabilityAnswer.Unavailable(CapabilityReason.RequiresPublicScope);
        CapabilityAnswer needsLocalDisk = requested.Appearance == MountAppearance.LocalDisk
            ? requestedAnswer
            : CapabilityAnswer.Unavailable(CapabilityReason.RequiresLocalDisk);

        bool lanShare = false;
        if (mount.LanShare is not null)
        {
            CapabilityAnswer answer = !isPublic
                ? needsPublic
                : !isLocalDisk ? needsLocalDisk : profile.Query(AppFeature.LanShare, query);
            lanShare = Decide(unhonoured, DriveOptionKeys.LanShare, answer);
        }

        // ---- behaviour
        bool connectAtBoot = false;
        if (behavior.ConnectAtBoot)
        {
            CapabilityAnswer answer = !isPublic ? needsPublic : profile.Query(AppFeature.ConnectAtBoot, query);
            if (answer.IsAvailable && settings is { Service.ConnectPublicDrivesAtBoot: false })
            {
                answer = CapabilityAnswer.Unavailable(CapabilityReason.BootConnectionsDisabled);
            }

            connectAtBoot = Decide(unhonoured, DriveOptionKeys.ConnectAtBoot, answer,
                behavior.ConnectAtStart ? DriveStringKeys.Fallbacks.ConnectAtStart : null);
        }

        CapabilityAnswer storage = profile.Query(AppFeature.UseStorage, query);
        CapabilityAnswer write = profile.Query(AppFeature.WriteStorage, query);
        DriveAccessMode access = behavior.ReadOnly
            ? DriveAccessMode.ReadOnlyByOption
            : !write.IsAvailable && write.Reason == CapabilityReason.StorageReadOnly
                ? DriveAccessMode.ReadOnlyByStorage
                : DriveAccessMode.ReadWrite;

        bool fileLock = behavior.FileLock && Decide(unhonoured, DriveOptionKeys.FileLock, profile.Query(AppFeature.FileLock, query));

        // ---- network
        DriveProxyMode proxyMode = definition.Network.ProxyMode;
        if (proxyMode == DriveProxyMode.Application && settings is not null && !settings.Proxy.IsConfigured)
        {
            Report(unhonoured, DriveOptionKeys.UseProxy,
                CapabilityAnswer.Unavailable(CapabilityReason.ProxyNotConfigured), DriveStringKeys.Fallbacks.DirectConnection);
            proxyMode = DriveProxyMode.None;
        }
        else if (proxyMode == DriveProxyMode.Custom && !definition.Network.CustomProxy.IsConfigured)
        {
            Report(unhonoured, DriveOptionKeys.UseProxy,
                CapabilityAnswer.Unavailable(CapabilityReason.ProxyNotConfigured), DriveStringKeys.Fallbacks.DirectConnection);
            proxyMode = DriveProxyMode.None;
        }

        // ---- advanced
        bool limitBandwidth = advanced.Bandwidth.IsLimited
            && Decide(unhonoured, DriveOptionKeys.DownloadLimitOn, profile.Query(AppFeature.BandwidthLimit, query));
        bool keepModified = advanced.KeepModifiedTime
            && Decide(unhonoured, DriveOptionKeys.KeepModified, profile.Query(AppFeature.KeepModifiedTime, query));
        bool monitor = advanced.MonitorProcessAccess
            && Decide(unhonoured, DriveOptionKeys.ProcessMonitor, profile.Query(AppFeature.ProcessMonitoring, query));

        bool quickOperations = false;
        if (advanced.QuickOperations)
        {
            CapabilityAnswer answer = profile.Query(AppFeature.QuickOperations, query);
            if (answer.IsAvailable && settings is { QuickOperations.Enabled: false })
            {
                answer = CapabilityAnswer.Unavailable(CapabilityReason.QuickOperationsDisabled);
            }

            quickOperations = Decide(unhonoured, DriveOptionKeys.QuickOps, answer);
        }

        UploadMode uploadMode = advanced.UploadMode;
        if (uploadMode == UploadMode.Deferred && profile.Query(AppFeature.DeferredUpload, query) is { IsAvailable: false } deferred)
        {
            Report(unhonoured, DriveOptionKeys.UploadMode, deferred, DriveStringKeys.Fallbacks.SynchronousUpload);
            uploadMode = UploadMode.Synchronous;
        }

        bool restrict = advanced.ProcessAccess.Enabled
            && Decide(unhonoured, DriveOptionKeys.ProcessAccess, profile.Query(AppFeature.ProcessAccessRestriction, query));
        bool persistMetadata = advanced.Tuning.PersistMetadata
            && Decide(unhonoured, DriveOptionKeys.TuningPersistMetadata, profile.Query(AppFeature.PersistentMetadata, query));

        return new EffectiveDriveOptions
        {
            Storage = storage,
            RequestedMount = requested,
            Mount = effective,
            MountAnswer = mountAnswer,
            Access = access,
            ProxyMode = proxyMode,
            ConnectAtBoot = connectAtBoot,
            FileLock = fileLock,
            KeepModifiedTime = keepModified,
            MonitorProcessAccess = monitor,
            QuickOperations = quickOperations,
            LimitBandwidth = limitBandwidth,
            RestrictProcessAccess = restrict,
            LanShare = lanShare,
            PersistMetadata = persistMetadata,
            UploadMode = uploadMode,
            LocalDiskVariant = variant,
            Unhonoured = unhonoured,
        };
    }

    /// <summary>Returns whether the option is honoured, and records it as unhonoured when it is not.</summary>
    private static bool Decide(List<UnhonouredOption> unhonoured, string optionKey, CapabilityAnswer answer, string? fallbackKey = null)
    {
        if (answer.IsAvailable)
        {
            return true;
        }

        Report(unhonoured, optionKey, answer, fallbackKey);
        return false;
    }

    private static void Report(List<UnhonouredOption> unhonoured, string optionKey, CapabilityAnswer reason, string? fallbackKey)
    {
        unhonoured.Add(new UnhonouredOption
        {
            OptionKey = optionKey,
            Reason = reason.IsAvailable ? CapabilityAnswer.Unavailable(CapabilityReason.Unknown) : reason,
            FallbackKey = fallbackKey,
        });
    }
}
