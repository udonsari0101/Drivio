using System.Globalization;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Core.Storage;

namespace Drivio.Core.Drives;

/// <summary>What the mapper needs besides the drive definition to build the runtime options of a connection.</summary>
public sealed record DriveRuntimeContext
{
    /// <summary>The application settings in force.</summary>
    public required AppSettings Settings { get; init; }

    /// <summary>The absolute path of the default cache root, used when the settings name no cache folder (<c>%LocalAppData%\Drivio\Cache</c> of the owning user).</summary>
    public required string CacheRootDirectory { get; init; }

    /// <summary>The account name of the owning Windows user without domain, for the default UNC server name of network-drive mounts.</summary>
    public required string WindowsUserName { get; init; }

    /// <summary>The descriptor of the drive's storage kind; <see langword="null"/> (the default) looks it up in the catalogue.</summary>
    public ProviderDescriptor? Descriptor { get; init; }

    /// <summary>
    /// What the connected provider reported (<see cref="IStorageProvider.Info"/>): read-only state and
    /// change-detection recommendations are taken from it. <see langword="null"/> (the default) before the
    /// provider is connected; engine defaults are then used.
    /// </summary>
    public ProviderInfo? Provider { get; init; }

    /// <summary>
    /// The effective options of the drive (<see cref="DriveOptionResolver.Resolve"/>). When given, every
    /// option that cannot be honoured is mapped to its fallback; when <see langword="null"/> (the default)
    /// the stored options are mapped as they are.
    /// </summary>
    public EffectiveDriveOptions? Effective { get; init; }

    /// <summary>
    /// The icon resource of the drive's storage kind, resolved by the application from
    /// <see cref="ProviderDescriptor.Icon"/>; <see langword="null"/> (the default) when it has none.
    /// </summary>
    public DriveIcon? StorageIcon { get; init; }

    /// <summary>The mount's resolved colour scheme, when available from the platform.</summary>
    public bool? UseDarkIconVariant { get; init; }
}

/// <summary>
/// Translates a persisted <see cref="DriveDefinition"/> into the runtime types of the mount engine:
/// <see cref="MountRequest"/> / <see cref="MountOptions"/> for the mounter and <see cref="VolumeOptions"/>
/// for the virtual file system - plus the proxy and time limits for the provider. Pure and thread-safe;
/// nothing is validated against the machine.
/// </summary>
/// <remarks>
/// For a definition that passes <see cref="DriveDefinitionValidator"/>, the results pass
/// <see cref="MountRequestValidator.Validate"/> and <see cref="VolumeOptions.Validate"/>. Values outside
/// their ranges are clamped rather than passed on.
/// </remarks>
public static class DriveRuntimeMapper
{
    /// <summary>Builds the complete mount request of a drive.</summary>
    /// <param name="definition">The drive; must not be <see langword="null"/>.</param>
    /// <param name="context">The context; must not be <see langword="null"/>.</param>
    /// <returns>A request with the drive's id, <see cref="ToMountTarget"/>, <see cref="ToMountOptions"/> and the definition's owner.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static MountRequest ToMountRequest(DriveDefinition definition, DriveRuntimeContext context)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(context);

        return new MountRequest
        {
            DriveId = definition.Id,
            Target = ToMountTarget(definition, context.Effective),
            Options = ToMountOptions(definition, context),
            OwnerSid = definition.OwnerSid,
        };
    }

    /// <summary>Builds the mount point request of a drive.</summary>
    /// <param name="definition">The drive; must not be <see langword="null"/>.</param>
    /// <param name="effective">The effective options; <see langword="null"/> maps the stored target.</param>
    /// <returns>
    /// A folder target with the stored path when the (effective) target is a folder. Otherwise a letter
    /// target: the stored letter, or "the highest free letter" when none is stored - also when a folder
    /// mount fell back to a letter.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> is <see langword="null"/>.</exception>
    public static MountTarget ToMountTarget(DriveDefinition definition, EffectiveDriveOptions? effective = null)
    {
        ArgumentNullException.ThrowIfNull(definition);

        DriveMountOptions mount = definition.Mount;
        MountTargetKind target = effective?.Mount.Target ?? mount.Target;
        if (target == MountTargetKind.Folder)
        {
            return string.IsNullOrWhiteSpace(mount.FolderPath)
                ? new MountTarget { Kind = MountTargetKind.Folder }
                : MountTarget.ForFolder(mount.FolderPath.Trim());
        }

        return mount.Letter is { } letter ? MountTarget.ForLetter(letter) : MountTarget.ForAnyLetter();
    }

    /// <summary>Builds how the drive's volume is presented to Windows.</summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description>Appearance, scope and local-disk technique: the effective ones when given, else the stored ones.</description></item>
    /// <item><description>UNC name of a network drive: <see cref="GetUncPrefix"/>; none for a local disk.</description></item>
    /// <item><description>Read-only: the effective access when given; otherwise the option, or a provider that cannot write.</description></item>
    /// <item><description>Volume label: the drive name. Display label: the drive's label alias.</description></item>
    /// <item><description>Declared capacity: <see cref="DriveAdvancedOptions.CapacityGigabytes"/> through <see cref="MountOptions.CapacityFromGigabytes"/>.</description></item>
    /// <item><description>Icon: <see cref="ResolveIcon"/>.</description></item>
    /// <item><description>Network share: only for a public local-disk mount (and, with effective options, only when honoured); kernel-mode opens are then accepted.</description></item>
    /// <item><description>Security-descriptor queries: answered or refused as the drive's tuning says.</description></item>
    /// </list>
    /// Everything else keeps the defaults of <see cref="MountOptions"/>.
    /// </remarks>
    /// <param name="definition">The drive; must not be <see langword="null"/>.</param>
    /// <param name="context">The context; must not be <see langword="null"/>.</param>
    /// <returns>The mount options.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static MountOptions ToMountOptions(DriveDefinition definition, DriveRuntimeContext context)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(context);

        DriveMountOptions mount = definition.Mount;
        EffectiveDriveOptions? effective = context.Effective;
        MountKind kind = effective?.Mount ?? mount.Kind;
        bool localDisk = kind.Appearance == MountAppearance.LocalDisk;
        bool publicLocalDisk = localDisk && kind.Scope == MountScope.Public;

        LanShareOptions? lanShare = null;
        if (mount.LanShare is { } share && publicLocalDisk && (effective?.LanShare ?? true)
            && !string.IsNullOrWhiteSpace(share.ShareName))
        {
            lanShare = new LanShareOptions
            {
                ShareName = share.ShareName.Trim(),
                Description = share.Description,
                MaxConnections = share.MaxConnections is > 0 ? share.MaxConnections : null,
            };
        }

        return new MountOptions
        {
            PosixFileMode = context.Settings.General.PosixFileMode,
            PosixDirectoryMode = context.Settings.General.PosixDirectoryMode,
            Appearance = kind.Appearance,
            UncPrefix = localDisk ? null : GetUncPrefix(definition, context.WindowsUserName),
            Scope = kind.Scope,
            LocalDiskVariant = localDisk ? effective?.LocalDiskVariant ?? mount.LocalDiskVariant : LocalDiskVariant.Standard,
            ReadOnly = IsReadOnly(definition, context),
            VolumeLabel = definition.Name,
            CapacityOverrideBytes = MountOptions.CapacityFromGigabytes(definition.Advanced.CapacityGigabytes),
            Adapter = new AdapterOptions
            {
                AnswerSecurityQueries = definition.Advanced.Tuning.AnswerSecurityQueries,
                AllowKernelModeOpens = lanShare is not null,
            },
            Shell = new ShellPresentation
            {
                Icon = ResolveIcon(definition, context.Settings, context.StorageIcon, context.UseDarkIconVariant),
                DisplayLabel = string.IsNullOrWhiteSpace(definition.LabelAlias) ? null : definition.LabelAlias,
            },
            LanShare = lanShare,
        };
    }

    /// <summary>Builds everything that changes how the virtual file system of the drive behaves.</summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description><b>Cache</b>: the application's cache settings for this drive's folder, with the drive's tuning
    /// overrides (retain across sessions, retained lifetime, size bound, keep preview content).</description></item>
    /// <item><description><b>Read-only</b>: as in <see cref="ToMountOptions"/>.</description></item>
    /// <item><description><b>Names</b>: hide dot files and expose symbolic links from the drive.</description></item>
    /// <item><description><b>Presentation</b>: previews, instant properties and their minimum interval from the drive.</description></item>
    /// <item><description><b>"Update storage changes asynchronously"</b> on: listings are refreshed in the background and
    /// change detection is enabled with the stored interval (or automatic between the bounds of the
    /// drive's tuning, else the provider's recommended bounds, else the engine defaults). Off: every
    /// folder view re-lists in the foreground (listing lifetime zero) and nothing is polled.</description></item>
    /// <item><description><b>Write</b>: upload mode, deferred delay (zero while the application setting "upload immediately"
    /// is on), chunked upload from the provider settings, keep modified time, delete policy, conflict
    /// policy and keep-failed-uploads from the drive.</description></item>
    /// <item><description><b>Bandwidth, monitoring, process access, file lock</b>: from the drive, each off when the effective
    /// options say it is not honoured.</description></item>
    /// <item><description><b>Quick operations</b>: on when the drive's option and the application-wide switch are both on (and
    /// honoured); conflict policy from the drive. Who handles a plain drop and how many items run at once
    /// are not part of the volume's options: the engine reads them from the application settings whenever
    /// it composes a menu or starts an operation, so that a change applies at once.</description></item>
    /// <item><description><b>Request time limit</b>: the drive's provider setting, else the engine default.</description></item>
    /// </list>
    /// </remarks>
    /// <param name="definition">The drive; must not be <see langword="null"/>.</param>
    /// <param name="context">The context; must not be <see langword="null"/>.</param>
    /// <returns>The volume options.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static VolumeOptions ToVolumeOptions(DriveDefinition definition, DriveRuntimeContext context)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(context);

        AppSettings settings = context.Settings;
        EffectiveDriveOptions? effective = context.Effective;
        DriveAdvancedOptions advanced = definition.Advanced;
        DriveEngineTuning tuning = advanced.Tuning;
        ProviderDescriptor? descriptor = context.Descriptor ?? definition.FindDescriptor();
        ChangeDetectionHints? hints = context.Provider?.ChangeDetection;

        CacheSettings cacheSettings = settings.Cache.ToCacheSettings(context.CacheRootDirectory);
        VolumeCacheOptions cache = cacheSettings.ForDrive(definition.Id) with
        {
            RetainAcrossSessions = tuning.RetainCacheAcrossSessions ?? cacheSettings.RetainAcrossSessions,
            RetainedLifetime = tuning.RetainedCacheLifetimeSeconds is { } retained
                ? TimeSpan.FromSeconds(Math.Max(0, retained))
                : cacheSettings.RetainedLifetime,
            MaxBytes = tuning.MaxCacheBytes is > 0 ? tuning.MaxCacheBytes : cacheSettings.MaxBytesPerDrive,
            RetainPreviewContent = tuning.RetainPreviewContent,
        };

        bool asynchronous = advanced.AsynchronousRefresh;
        var metadata = new MetadataOptions
        {
            ListingRefresh = asynchronous ? ListingRefreshMode.Background : ListingRefreshMode.Foreground,
            ReleaseIdleListings = tuning.ReleaseIdleListings,
            IdleListingThreshold = TimeSpan.FromSeconds(Math.Max(0, tuning.IdleListingThresholdSeconds)),
            RefreshQueueLimit = Math.Max(0, tuning.RefreshQueueLimit ?? hints?.BackgroundQueueLimit ?? EngineLimits.DefaultListingRefreshQueueLimit),
            Persist = effective?.PersistMetadata ?? tuning.PersistMetadata,
        };
        if (!asynchronous)
        {
            metadata = metadata with { ListingLifetime = TimeSpan.Zero, AdaptiveListingLifetime = false };
        }
        else if (tuning.ListingLifetimeSeconds is { } listingLifetime)
        {
            TimeSpan lifetime = TimeSpan.FromSeconds(Math.Max(0, listingLifetime));
            metadata = metadata with
            {
                ListingLifetime = lifetime,
                MaxListingLifetime = lifetime > metadata.MaxListingLifetime ? lifetime : metadata.MaxListingLifetime,
            };
        }

        TimeSpan minInterval = tuning.MinChangePollIntervalSeconds is >= 1
            ? TimeSpan.FromSeconds(tuning.MinChangePollIntervalSeconds.Value)
            : hints is { MinInterval: var min } && min > TimeSpan.Zero
                ? min
                : TimeSpan.FromSeconds(EngineLimits.DefaultChangePollMinIntervalSeconds);
        TimeSpan maxInterval = tuning.MaxChangePollIntervalSeconds is { } maxSeconds && TimeSpan.FromSeconds(maxSeconds) >= minInterval
            ? TimeSpan.FromSeconds(maxSeconds)
            : hints is { MaxInterval: var max } && max >= minInterval
                ? max
                : TimeSpan.FromSeconds(Math.Max(EngineLimits.DefaultChangePollMaxIntervalSeconds, minInterval.TotalSeconds));
        var changeDetection = new ChangeDetectionOptions
        {
            Enabled = asynchronous,
            Interval = advanced.RefreshIntervalSeconds is { } seconds
                ? TimeSpan.FromSeconds(Math.Clamp(seconds, DriveLimits.MinRefreshIntervalSeconds, DriveLimits.MaxRefreshIntervalSeconds))
                : null,
            MinInterval = minInterval,
            MaxInterval = maxInterval,
            CheckOnDirectoryOpen = tuning.CheckOnFolderOpen ?? hints?.CheckOnFolderOpen ?? true,
        };

        var write = new VolumeWriteOptions
        {
            Mode = effective?.UploadMode ?? advanced.UploadMode,
            DeferredDelay = settings.Upload.UploadImmediately
                ? TimeSpan.Zero
                : TimeSpan.FromMilliseconds(Math.Clamp(tuning.DeferredUploadDelayMilliseconds, 0, DriveLimits.MaxDeferredUploadDelayMilliseconds)),
            Chunked = definition.GetChunkedUpload(descriptor),
            PreserveModifiedTime = effective?.KeepModifiedTime ?? advanced.KeepModifiedTime,
            DeletePolicy = advanced.DeletePolicy,
            Conflicts = tuning.UploadConflicts,
            KeepFailedUploads = tuning.KeepFailedUploads,
        };

        bool quickOperations = effective?.QuickOperations ?? (advanced.QuickOperations && settings.QuickOperations.Enabled);
        bool restrictProcesses = effective?.RestrictProcessAccess ?? advanced.ProcessAccess.Enabled;

        return new VolumeOptions
        {
            DriveId = definition.Id,
            Cache = cache,
            ReadOnly = IsReadOnly(definition, context),
            Names = new NameOptions
            {
                HideDotFiles = definition.Behavior.HideDotFiles,
                ExposeSymbolicLinks = tuning.ExposeSymbolicLinks,
            },
            Presentation = new PresentationOptions
            {
                AllowPreviews = advanced.AllowPreviews,
                InstantFileProperties = advanced.InstantFileProperties,
                InstantFilePropertiesMinInterval = TimeSpan.FromMilliseconds(Math.Max(0, tuning.InstantPropertiesMinIntervalMilliseconds)),
            },
            Metadata = metadata,
            ChangeDetection = changeDetection,
            Write = write,
            Bandwidth = (effective?.LimitBandwidth ?? true) ? advanced.Bandwidth.ToLimits() : BandwidthLimits.Unlimited,
            Monitoring = new MonitoringOptions
            {
                MonitorProcessAccess = effective?.MonitorProcessAccess ?? advanced.MonitorProcessAccess,
            },
            ProcessAccess = restrictProcesses ? advanced.ProcessAccess : ProcessAccessPolicy.Unrestricted,
            ShellIntegration = new ShellIntegrationOptions
            {
                Enabled = quickOperations,
                ConflictPolicy = advanced.QuickOperationConflict,
            },
            FileLocks = new FileLockOptions { Enabled = effective?.FileLock ?? definition.Behavior.FileLock },
            RemoteRequestTimeout = definition.GetRequestTimeout(descriptor)
                ?? TimeSpan.FromMilliseconds(EngineLimits.DefaultRemoteRequestTimeoutMilliseconds),
        };
    }

    /// <summary>
    /// The order in which a drive's provider tries the drive's addresses, for
    /// <see cref="ProviderContext.AddressOrder"/>. Pure.
    /// </summary>
    /// <param name="definition">The drive; must not be <see langword="null"/>.</param>
    /// <returns>
    /// Indexes into "primary address, then the alternate addresses in stored order":
    /// <c>[0]</c> for <see cref="AddressFailoverMode.PrimaryOnly"/> and for a drive without alternate
    /// addresses; <c>[0, 1, ... n]</c> for <see cref="AddressFailoverMode.PrimaryFirst"/>; for
    /// <see cref="AddressFailoverMode.LastWorkingFirst"/> the index the last successful connect used
    /// (the learned setting <see cref="FieldKeys.LastAddressIndex"/>) followed by the others in ascending
    /// order - the same as primary-first while nothing was learned or the learned index no longer exists.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> is <see langword="null"/>.</exception>
    public static IReadOnlyList<int> GetAddressOrder(DriveDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        AddressFailoverMode mode = definition.Network.AddressFailover;
        int alternates = mode != AddressFailoverMode.PrimaryOnly
            && AddressList.TryParse(definition.GetSetting(FieldKeys.AlternateAddress), out IReadOnlyList<AddressEntry>? entries)
                ? entries.Count
                : 0;

        var order = new List<int>(alternates + 1);
        if (mode == AddressFailoverMode.LastWorkingFirst
            && int.TryParse(definition.GetSetting(FieldKeys.LastAddressIndex), NumberStyles.None, CultureInfo.InvariantCulture, out int last)
            && last > 0 && last <= alternates)
        {
            order.Add(last);
        }

        for (int index = 0; index <= alternates; index++)
        {
            if (!order.Contains(index))
            {
                order.Add(index);
            }
        }

        return order;
    }

    /// <summary>
    /// The share of the engine's metadata budget (<see cref="EngineLimits.DefaultMaxCachedItems"/>) one
    /// drive gets, for <see cref="MetadataOptions.MaxCachedItems"/>. Pure.
    /// </summary>
    /// <param name="connectedDrives">The number of drives that are connected or connecting, this one included; values below 1 count as 1.</param>
    /// <returns>The budget divided by the number of drives, never below <see cref="EngineLimits.MinCachedItemsPerDrive"/>.</returns>
    public static int GetCachedItemsShare(int connectedDrives) =>
        Math.Max(EngineLimits.MinCachedItemsPerDrive, EngineLimits.DefaultMaxCachedItems / Math.Max(1, connectedDrives));

    /// <summary>Builds the UNC name of a network-drive mount.</summary>
    /// <param name="definition">The drive; must not be <see langword="null"/>.</param>
    /// <param name="windowsUserName">The owning account's name without domain; must not be <see langword="null"/>.</param>
    /// <returns>
    /// A valid prefix: the server part is <see cref="DriveMountOptions.UncServerName"/> or the default name
    /// for the account; the share part is <see cref="DriveMountOptions.UncShareName"/> or the drive name.
    /// Both are sanitised and shortened as <see cref="UncPrefix.FromText"/> describes.
    /// </returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static UncPrefix GetUncPrefix(DriveDefinition definition, string windowsUserName)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(windowsUserName);

        DriveMountOptions mount = definition.Mount;
        string server = string.IsNullOrWhiteSpace(mount.UncServerName)
            ? UncPrefix.GetDefaultServerName(windowsUserName)
            : mount.UncServerName;
        string share = string.IsNullOrWhiteSpace(mount.UncShareName) ? definition.Name : mount.UncShareName;
        return UncPrefix.FromText(server, share);
    }

    /// <summary>Decides which icon is registered for the mounted drive.</summary>
    /// <param name="definition">The drive; must not be <see langword="null"/>.</param>
    /// <param name="settings">The application settings; must not be <see langword="null"/>.</param>
    /// <param name="storageIcon">The icon of the drive's storage kind, when the application has one.</param>
    /// <param name="useDarkIconVariant">The platform's resolved colour scheme, or <see langword="null"/> to use the application preference.</param>
    /// <returns>
    /// The custom icon for <see cref="DriveIconMode.Custom"/> with a path; the storage icon for
    /// <see cref="DriveIconMode.StorageIcon"/>, and for <see cref="DriveIconMode.FollowApplication"/> while
    /// the application setting is on; otherwise <see langword="null"/> (no icon is registered).
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> or <paramref name="settings"/> is <see langword="null"/>.</exception>
    public static DriveIcon? ResolveIcon(DriveDefinition definition, AppSettings settings, DriveIcon? storageIcon, bool? useDarkIconVariant = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(settings);

        DriveIconOptions icon = definition.Advanced.Icon;
        return icon.Mode switch
        {
            DriveIconMode.Custom => DriveIconFile.GetCustomMountIcon(icon, useDarkIconVariant ?? settings.Appearance.Theme == AppTheme.Dark),
            DriveIconMode.StorageIcon or DriveIconMode.DrivioDefault => storageIcon,
            DriveIconMode.FollowApplication => settings.General.UseStorageDriveIcons ? storageIcon : null,
            _ => null,
        };
    }

    /// <summary>
    /// Resolves the proxy a drive's provider connects through, with its secrets.
    /// </summary>
    /// <param name="definition">The drive; must not be <see langword="null"/>.</param>
    /// <param name="settings">The application settings; must not be <see langword="null"/>.</param>
    /// <param name="applicationSecrets">The application's secrets (<see cref="AppSecretKeys"/>); <see langword="null"/> resolves the application's proxy without credentials.</param>
    /// <param name="driveSecrets">The drive's secrets (<see cref="DriveSecretKeys"/>); <see langword="null"/> resolves the drive's own proxy without credentials.</param>
    /// <param name="effective">The effective options; <see langword="null"/> uses the stored proxy mode.</param>
    /// <param name="targetHost">The host the drive connects to, for the bypass rules of the application's proxy; <see langword="null"/> skips them.</param>
    /// <returns>
    /// <see langword="null"/> (direct connection) for mode none, for a proxy that is not configured, and
    /// for the application's proxy when <paramref name="targetHost"/> is exempt by its bypass rules.
    /// Otherwise the proxy with password and, for an SSH tunnel, key and passphrase.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> or <paramref name="settings"/> is <see langword="null"/>.</exception>
    public static ProviderProxy? ResolveProxy(
        DriveDefinition definition,
        AppSettings settings,
        ISecretAccessor? applicationSecrets,
        ISecretAccessor? driveSecrets,
        EffectiveDriveOptions? effective = null,
        string? targetHost = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(settings);

        switch (effective?.ProxyMode ?? definition.Network.ProxyMode)
        {
            case DriveProxyMode.Application:
                if (targetHost is not null && settings.Proxy.ShouldBypass(targetHost))
                {
                    return null;
                }

                return settings.Proxy.Server.ToProviderProxy(
                    applicationSecrets?.Get(AppSecretKeys.ProxyPassword),
                    applicationSecrets?.Get(AppSecretKeys.ProxyPrivateKey),
                    applicationSecrets?.Get(AppSecretKeys.ProxyKeyPassphrase));

            case DriveProxyMode.Custom:
            case DriveProxyMode.VpnGateway:
                return definition.Network.CustomProxy.ToProviderProxy(
                    driveSecrets?.Get(DriveSecretKeys.ProxyPassword),
                    driveSecrets?.Get(DriveSecretKeys.ProxyPrivateKey),
                    driveSecrets?.Get(DriveSecretKeys.ProxyKeyPassphrase));

            default:
                return null;
        }
    }

    /// <summary>
    /// Resolves the application registration (OAuth client or developer keys) the drive's storage kind
    /// needs, from the user's settings and the secret store.
    /// </summary>
    /// <param name="descriptor">The storage kind; must not be <see langword="null"/>.</param>
    /// <param name="settings">The application settings; must not be <see langword="null"/>.</param>
    /// <param name="secrets">The secret store, for the registration's secret fields; <see langword="null"/> resolves the identifiers only.</param>
    /// <returns>
    /// The value for <see cref="ProviderContext.Application"/>: <see langword="null"/> when the storage kind
    /// needs no registration or the user has entered nothing for it (the provider then fails with an
    /// invalid-configuration error that names the missing registration). Nothing is ever taken from
    /// anywhere but the user's own entries.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="descriptor"/> or <paramref name="settings"/> is <see langword="null"/>.</exception>
    public static ProviderApplicationSettings? ResolveApplication(ProviderDescriptor descriptor, AppSettings settings, ISecretStore? secrets)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(settings);

        if (descriptor.Application is not { } applicationKey)
        {
            return null;
        }

        ApplicationRegistration? registration = settings.GetApplication(applicationKey);
        IReadOnlyDictionary<string, string>? secretValues = secrets?.GetApplicationRegistrationSecrets(applicationKey);
        if (registration is null && secretValues is not { Count: > 0 })
        {
            return null;
        }

        ProviderApplicationSettings resolved = (registration ?? new ApplicationRegistration()).ToProviderSettings(applicationKey, secretValues);
        return resolved.Values.Count == 0 ? null : resolved;
    }

    /// <summary>The time limits for the provider's own network calls.</summary>
    /// <param name="definition">The drive; must not be <see langword="null"/>.</param>
    /// <param name="descriptor">The storage kind's descriptor; <see langword="null"/> looks it up.</param>
    /// <returns><see cref="ProviderTimeouts.Default"/> with the request limit replaced by the drive's time-out setting when it has one.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> is <see langword="null"/>.</exception>
    public static ProviderTimeouts ToProviderTimeouts(DriveDefinition definition, ProviderDescriptor? descriptor = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return definition.GetRequestTimeout(descriptor) is { } request
            ? ProviderTimeouts.Default with { Request = request }
            : ProviderTimeouts.Default;
    }

    private static bool IsReadOnly(DriveDefinition definition, DriveRuntimeContext context) =>
        definition.Behavior.ReadOnly
        || (context.Effective?.IsReadOnly ?? false)
        || context.Provider is { IsReadOnly: true };
}
