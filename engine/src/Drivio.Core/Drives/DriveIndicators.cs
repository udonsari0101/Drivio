using System.Globalization;
using System.Text.Json.Serialization;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Core.Drives;

/// <summary>
/// The small indicators (badges) of a drive's list row. Each appears only when it is relevant; the order of
/// the members is the order in which they are shown, left to right.
/// </summary>
/// <remarks>The numeric values are stable and double as bit positions of <see cref="DriveIndicatorSet"/>.</remarks>
[JsonConverter(typeof(JsonStringEnumConverter<DriveIndicatorKind>))]
public enum DriveIndicatorKind
{
    /// <summary>"R": content is being read. Present while process monitoring is on; lit during activity, dim otherwise.</summary>
    ReadActivity = 0,

    /// <summary>"W": content is being written. Present while process monitoring is on; lit during activity, dim otherwise.</summary>
    WriteActivity = 1,

    /// <summary>The drive appears as a network drive.</summary>
    NetworkDrive = 2,

    /// <summary>The drive appears as a local disk.</summary>
    LocalDisk = 3,

    /// <summary>The drive is public: visible to all Windows accounts and services.</summary>
    PublicScope = 4,

    /// <summary>The drive is mounted into a folder instead of on a letter.</summary>
    FolderMount = 5,

    /// <summary>The connection to the storage is encrypted.</summary>
    SecureConnection = 6,

    /// <summary>The drive connects automatically at program start.</summary>
    AutoConnect = 7,

    /// <summary>The drive connects when Windows starts, before sign-in.</summary>
    ConnectAtBoot = 8,

    /// <summary>The drive asks for the credentials on every connection.</summary>
    SignInEachTime = 9,

    /// <summary>The drive is read-only, by its option or because the storage cannot be written to.</summary>
    ReadOnly = 10,

    /// <summary>File lock is on.</summary>
    FileLock = 11,

    /// <summary>The drive connects through a proxy.</summary>
    Proxy = 12,

    /// <summary>The download speed is capped. Argument: the cap in MB/s.</summary>
    DownloadLimit = 13,

    /// <summary>The upload speed is capped. Argument: the cap in MB/s.</summary>
    UploadLimit = 14,

    /// <summary>The connection uses an alternate address. Argument: the address.</summary>
    AlternateAddress = 15,

    /// <summary>Changes are waiting to be uploaded. Argument: the number of files.</summary>
    PendingUploads = 16,

    /// <summary>
    /// At least one stored option cannot be honoured on this system; <see cref="DriveIndicator.Details"/>
    /// lists each with its technical reason (a missing component, a storage that lacks the ability, a
    /// setting that is switched off).
    /// </summary>
    OptionUnavailable = 17,
}

/// <summary>A set of <see cref="DriveIndicatorKind"/> values, one bit each (bit number = the kind's numeric value).</summary>
[Flags]
[JsonConverter(typeof(JsonStringEnumConverter<DriveIndicatorSet>))]
public enum DriveIndicatorSet
{
    /// <summary>No indicator.</summary>
    None = 0,

    /// <summary><see cref="DriveIndicatorKind.ReadActivity"/>.</summary>
    ReadActivity = 1 << (int)DriveIndicatorKind.ReadActivity,

    /// <summary><see cref="DriveIndicatorKind.WriteActivity"/>.</summary>
    WriteActivity = 1 << (int)DriveIndicatorKind.WriteActivity,

    /// <summary><see cref="DriveIndicatorKind.NetworkDrive"/>.</summary>
    NetworkDrive = 1 << (int)DriveIndicatorKind.NetworkDrive,

    /// <summary><see cref="DriveIndicatorKind.LocalDisk"/>.</summary>
    LocalDisk = 1 << (int)DriveIndicatorKind.LocalDisk,

    /// <summary><see cref="DriveIndicatorKind.PublicScope"/>.</summary>
    PublicScope = 1 << (int)DriveIndicatorKind.PublicScope,

    /// <summary><see cref="DriveIndicatorKind.FolderMount"/>.</summary>
    FolderMount = 1 << (int)DriveIndicatorKind.FolderMount,

    /// <summary><see cref="DriveIndicatorKind.SecureConnection"/>.</summary>
    SecureConnection = 1 << (int)DriveIndicatorKind.SecureConnection,

    /// <summary><see cref="DriveIndicatorKind.AutoConnect"/>.</summary>
    AutoConnect = 1 << (int)DriveIndicatorKind.AutoConnect,

    /// <summary><see cref="DriveIndicatorKind.ConnectAtBoot"/>.</summary>
    ConnectAtBoot = 1 << (int)DriveIndicatorKind.ConnectAtBoot,

    /// <summary><see cref="DriveIndicatorKind.SignInEachTime"/>.</summary>
    SignInEachTime = 1 << (int)DriveIndicatorKind.SignInEachTime,

    /// <summary><see cref="DriveIndicatorKind.ReadOnly"/>.</summary>
    ReadOnly = 1 << (int)DriveIndicatorKind.ReadOnly,

    /// <summary><see cref="DriveIndicatorKind.FileLock"/>.</summary>
    FileLock = 1 << (int)DriveIndicatorKind.FileLock,

    /// <summary><see cref="DriveIndicatorKind.Proxy"/>.</summary>
    Proxy = 1 << (int)DriveIndicatorKind.Proxy,

    /// <summary><see cref="DriveIndicatorKind.DownloadLimit"/>.</summary>
    DownloadLimit = 1 << (int)DriveIndicatorKind.DownloadLimit,

    /// <summary><see cref="DriveIndicatorKind.UploadLimit"/>.</summary>
    UploadLimit = 1 << (int)DriveIndicatorKind.UploadLimit,

    /// <summary><see cref="DriveIndicatorKind.AlternateAddress"/>.</summary>
    AlternateAddress = 1 << (int)DriveIndicatorKind.AlternateAddress,

    /// <summary><see cref="DriveIndicatorKind.PendingUploads"/>.</summary>
    PendingUploads = 1 << (int)DriveIndicatorKind.PendingUploads,

    /// <summary><see cref="DriveIndicatorKind.OptionUnavailable"/>.</summary>
    OptionUnavailable = 1 << (int)DriveIndicatorKind.OptionUnavailable,
}

/// <summary>One indicator of a drive row.</summary>
public sealed record DriveIndicator
{
    /// <summary>Which indicator.</summary>
    public required DriveIndicatorKind Kind { get; init; }

    /// <summary>
    /// False for an indicator that is shown dim: the R and W indicators while nothing is read or written.
    /// True for every other indicator.
    /// </summary>
    public bool IsActive { get; init; } = true;

    /// <summary>True when the indicator calls for attention (an option that cannot be honoured, failed uploads) and is drawn in the warning colour.</summary>
    public bool IsWarning { get; init; }

    /// <summary>String key of the tool-tip (<see cref="DriveStringKeys.Indicators"/>).</summary>
    public required string LabelKey { get; init; }

    /// <summary>Values to insert into the tool-tip, in the order it expects them. Invariant text; never <see langword="null"/>.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>The drive option the indicator reflects (<see cref="DriveOptionKeys"/>); <see langword="null"/> for indicators of live state.</summary>
    public string? OptionKey { get; init; }

    /// <summary>For <see cref="DriveIndicatorKind.OptionUnavailable"/>: the options concerned with their reasons; empty for every other indicator. Never <see langword="null"/>.</summary>
    public IReadOnlyList<UnhonouredOption> Details { get; init; } = [];
}

/// <summary>
/// Computes the indicators of a drive row from the drive's definition and live state. Pure and thread-safe;
/// the same function serves the list, the tray menu and tests.
/// </summary>
public static class DriveIndicators
{
    /// <summary>Computes the indicators to show, in display order.</summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description><b>R, W</b>: both present when "monitor processes" is on (and honoured); lit from <see cref="DriveStatus.IsReading"/> / <see cref="DriveStatus.IsWriting"/>.</description></item>
    /// <item><description><b>Network drive / local disk, public, folder mount</b>: from the mount that exists, else from the
    /// effective options when given, else from the stored options.</description></item>
    /// <item><description><b>Secure connection</b>: <see cref="IsSecureConnection"/>.</description></item>
    /// <item><description><b>Auto-connect / connect at boot</b>: "connect at boot" when that option is on and honoured;
    /// otherwise "auto-connect" when "connect at program start" is on.</description></item>
    /// <item><description><b>Sign in each time, file lock, proxy, download limit, upload limit</b>: when the option is on and
    /// honoured. The limit indicators carry the value in MB/s.</description></item>
    /// <item><description><b>Read-only</b>: when the drive is read-only by option or by storage; the tool-tip tells which.</description></item>
    /// <item><description><b>Alternate address</b>: while connected through an alternate address.</description></item>
    /// <item><description><b>Pending uploads</b>: while files wait to be uploaded; a warning when some failed.</description></item>
    /// <item><description><b>Option unavailable</b>: when at least one stored option is not honoured - from the status when it
    /// lists any, else from the effective options.</description></item>
    /// </list>
    /// <para>"Honoured" is decided the same way for every option-bound indicator: an option whose key is in
    /// the list of options that are not honoured (<see cref="DriveStatus.UnhonouredOptions"/> when it has
    /// entries, otherwise <see cref="EffectiveDriveOptions.Unhonoured"/>) never shows its own indicator -
    /// only the "option unavailable" indicator tells about it. So the list works from a
    /// <see cref="DriveSnapshot"/> alone, without the effective options.</para>
    /// </remarks>
    /// <param name="definition">The drive; must not be <see langword="null"/>.</param>
    /// <param name="status">The live state; <see langword="null"/> for a drive that has none yet (treated as disconnected).</param>
    /// <param name="effective">The effective options (<see cref="DriveOptionResolver.Resolve"/>); <see langword="null"/> when not computed - every stored option then counts as honoured unless the status says otherwise.</param>
    /// <param name="descriptor">The storage kind's descriptor; <see langword="null"/> looks it up.</param>
    /// <returns>The indicators; never <see langword="null"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> is <see langword="null"/>.</exception>
    public static IReadOnlyList<DriveIndicator> Compute(
        DriveDefinition definition,
        DriveStatus? status = null,
        EffectiveDriveOptions? effective = null,
        ProviderDescriptor? descriptor = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        descriptor ??= definition.FindDescriptor();

        var result = new List<DriveIndicator>();
        DriveBehaviorOptions behavior = definition.Behavior;
        DriveAdvancedOptions advanced = definition.Advanced;

        IReadOnlyList<UnhonouredOption> unhonoured = status is { UnhonouredOptions.Count: > 0 }
            ? status.UnhonouredOptions
            : effective?.Unhonoured ?? [];

        if (advanced.MonitorProcessAccess && (effective?.MonitorProcessAccess ?? true)
            && IsHonoured(unhonoured, DriveOptionKeys.ProcessMonitor))
        {
            result.Add(new DriveIndicator
            {
                Kind = DriveIndicatorKind.ReadActivity,
                IsActive = status?.IsReading ?? false,
                LabelKey = DriveStringKeys.Indicators.ReadActivity,
                OptionKey = DriveOptionKeys.ProcessMonitor,
            });
            result.Add(new DriveIndicator
            {
                Kind = DriveIndicatorKind.WriteActivity,
                IsActive = status?.IsWriting ?? false,
                LabelKey = DriveStringKeys.Indicators.WriteActivity,
                OptionKey = DriveOptionKeys.ProcessMonitor,
            });
        }

        MountKind mount = status?.Mount?.Kind ?? effective?.Mount ?? definition.Mount.Kind;
        result.Add(mount.Appearance == MountAppearance.LocalDisk
            ? Option(DriveIndicatorKind.LocalDisk, DriveStringKeys.Indicators.LocalDisk, DriveOptionKeys.LocalDisk)
            : Option(DriveIndicatorKind.NetworkDrive, DriveStringKeys.Indicators.NetworkDrive, DriveOptionKeys.LocalDisk));

        if (mount.Scope == MountScope.Public)
        {
            result.Add(Option(DriveIndicatorKind.PublicScope, DriveStringKeys.Indicators.PublicScope, DriveOptionKeys.Scope));
        }

        if (mount.Target == MountTargetKind.Folder)
        {
            result.Add(Option(DriveIndicatorKind.FolderMount, DriveStringKeys.Indicators.FolderMount, DriveOptionKeys.MountUseLetter));
        }

        if (IsSecureConnection(definition, descriptor))
        {
            result.Add(new DriveIndicator
            {
                Kind = DriveIndicatorKind.SecureConnection,
                LabelKey = DriveStringKeys.Indicators.SecureConnection,
            });
        }

        if (behavior.ConnectAtBoot && (effective?.ConnectAtBoot ?? true) && IsHonoured(unhonoured, DriveOptionKeys.ConnectAtBoot))
        {
            result.Add(Option(DriveIndicatorKind.ConnectAtBoot, DriveStringKeys.Indicators.ConnectAtBoot, DriveOptionKeys.ConnectAtBoot));
        }
        else if (behavior.ConnectAtStart)
        {
            result.Add(Option(DriveIndicatorKind.AutoConnect, DriveStringKeys.Indicators.AutoConnect, DriveOptionKeys.ConnectAtStart));
        }

        if (behavior.SignInOnEachConnection)
        {
            result.Add(Option(DriveIndicatorKind.SignInEachTime, DriveStringKeys.Indicators.SignInEachTime, DriveOptionKeys.SignInEachTime));
        }

        DriveAccessMode access = GetAccess(definition, status, effective, descriptor);
        if (access != DriveAccessMode.ReadWrite)
        {
            result.Add(Option(
                DriveIndicatorKind.ReadOnly,
                access == DriveAccessMode.ReadOnlyByOption
                    ? DriveStringKeys.Indicators.ReadOnly
                    : DriveStringKeys.Indicators.ReadOnlyByStorage,
                DriveOptionKeys.ReadOnly));
        }

        if (behavior.FileLock && (effective?.FileLock ?? true) && IsHonoured(unhonoured, DriveOptionKeys.FileLock))
        {
            result.Add(Option(DriveIndicatorKind.FileLock, DriveStringKeys.Indicators.FileLock, DriveOptionKeys.FileLock));
        }

        if ((effective?.ProxyMode ?? definition.Network.ProxyMode) != DriveProxyMode.None
            && IsHonoured(unhonoured, DriveOptionKeys.UseProxy))
        {
            result.Add(Option(DriveIndicatorKind.Proxy, DriveStringKeys.Indicators.Proxy, DriveOptionKeys.UseProxy));
        }

        if ((effective?.LimitBandwidth ?? true) && IsHonoured(unhonoured, DriveOptionKeys.DownloadLimitOn))
        {
            DriveBandwidthOptions bandwidth = advanced.Bandwidth;
            if (bandwidth.LimitDownload && bandwidth.DownloadMegabytesPerSecond >= EngineLimits.MinBandwidthLimitMegabytesPerSecond)
            {
                result.Add(Option(DriveIndicatorKind.DownloadLimit, DriveStringKeys.Indicators.DownloadLimit,
                    DriveOptionKeys.DownloadLimitOn, Text(bandwidth.DownloadMegabytesPerSecond)));
            }

            if (bandwidth.LimitUpload && bandwidth.UploadMegabytesPerSecond >= EngineLimits.MinBandwidthLimitMegabytesPerSecond)
            {
                result.Add(Option(DriveIndicatorKind.UploadLimit, DriveStringKeys.Indicators.UploadLimit,
                    DriveOptionKeys.UploadLimitOn, Text(bandwidth.UploadMegabytesPerSecond)));
            }
        }

        if (status is { AddressIndex: > 0 })
        {
            result.Add(new DriveIndicator
            {
                Kind = DriveIndicatorKind.AlternateAddress,
                LabelKey = DriveStringKeys.Indicators.AlternateAddress,
                Arguments = [status.Address ?? string.Empty],
                OptionKey = DriveOptionKeys.AddressFailover,
            });
        }

        if (status is { Transfers.PendingUploads: > 0 })
        {
            bool failed = status.Transfers.FailedUploads > 0;
            result.Add(new DriveIndicator
            {
                Kind = DriveIndicatorKind.PendingUploads,
                IsWarning = failed,
                LabelKey = failed ? DriveStringKeys.Indicators.FailedUploads : DriveStringKeys.Indicators.PendingUploads,
                Arguments = [Text(failed ? status.Transfers.FailedUploads : status.Transfers.PendingUploads)],
            });
        }

        if (unhonoured.Count > 0)
        {
            result.Add(new DriveIndicator
            {
                Kind = DriveIndicatorKind.OptionUnavailable,
                IsWarning = true,
                LabelKey = DriveStringKeys.Indicators.OptionUnavailable,
                Arguments = [Text(unhonoured.Count)],
                OptionKey = unhonoured[0].OptionKey,
                Details = unhonoured,
            });
        }

        return result;
    }

    /// <summary>Folds a list of indicators into a set of flags.</summary>
    /// <param name="indicators">The indicators; must not be <see langword="null"/>.</param>
    /// <returns>One bit per kind present, whether lit or dim.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="indicators"/> is <see langword="null"/>.</exception>
    public static DriveIndicatorSet ToSet(IReadOnlyList<DriveIndicator> indicators)
    {
        ArgumentNullException.ThrowIfNull(indicators);

        DriveIndicatorSet set = DriveIndicatorSet.None;
        foreach (DriveIndicator indicator in indicators)
        {
            set |= (DriveIndicatorSet)(1 << (int)indicator.Kind);
        }

        return set;
    }

    /// <summary>
    /// Tells whether the drive's connection to its storage is encrypted, as far as the definition says.
    /// </summary>
    /// <param name="definition">The drive; must not be <see langword="null"/>.</param>
    /// <param name="descriptor">The storage kind's descriptor; <see langword="null"/> looks it up.</param>
    /// <returns>
    /// <see langword="false"/> for an unknown storage kind. For kinds with a "secure connection" field: its
    /// effective value. For kinds with an endpoint address typed by the user: whether that address does not
    /// start with <c>http://</c>. For every other kind (services reached only over TLS): <see langword="true"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> is <see langword="null"/>.</exception>
    public static bool IsSecureConnection(DriveDefinition definition, ProviderDescriptor? descriptor = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        descriptor ??= definition.FindDescriptor();
        if (descriptor is null)
        {
            return false;
        }

        IReadOnlyDictionary<string, string> settings = definition.GetEffectiveSettings(descriptor);
        if (descriptor.GetField(FieldKeys.Secure) is not null)
        {
            return settings.TryGetValue(FieldKeys.Secure, out string? secure) && bool.TryParse(secure, out bool on) && on;
        }

        if (settings.TryGetValue(FieldKeys.Endpoint, out string? endpoint)
            && endpoint.TrimStart().StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return descriptor.Preset.Secure ?? true;
    }

    /// <summary>
    /// Tells whether the drive is writable and, if not, why: from the live status while mounted, else from
    /// the effective options when given, else from the option and the catalogue's typical capabilities.
    /// </summary>
    /// <param name="definition">The drive; must not be <see langword="null"/>.</param>
    /// <param name="status">The live state, when there is one.</param>
    /// <param name="effective">The effective options, when computed.</param>
    /// <param name="descriptor">The storage kind's descriptor; <see langword="null"/> looks it up.</param>
    /// <returns>The access mode.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> is <see langword="null"/>.</exception>
    public static DriveAccessMode GetAccess(
        DriveDefinition definition,
        DriveStatus? status = null,
        EffectiveDriveOptions? effective = null,
        ProviderDescriptor? descriptor = null)
    {
        ArgumentNullException.ThrowIfNull(definition);

        if (definition.Behavior.ReadOnly)
        {
            return DriveAccessMode.ReadOnlyByOption;
        }

        if (status is { IsMounted: true })
        {
            return status.Access;
        }

        if (effective is not null)
        {
            return effective.Access;
        }

        descriptor ??= definition.FindDescriptor();
        return descriptor is not null && (descriptor.TypicalCapabilities & ProviderCapabilities.Write) == 0
            ? DriveAccessMode.ReadOnlyByStorage
            : DriveAccessMode.ReadWrite;
    }

    private static bool IsHonoured(IReadOnlyList<UnhonouredOption> unhonoured, string optionKey)
    {
        foreach (UnhonouredOption option in unhonoured)
        {
            if (string.Equals(option.OptionKey, optionKey, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static DriveIndicator Option(DriveIndicatorKind kind, string labelKey, string optionKey, params string[] arguments) =>
        new() { Kind = kind, LabelKey = labelKey, OptionKey = optionKey, Arguments = arguments };

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);
}
