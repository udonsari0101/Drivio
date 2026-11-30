using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json.Serialization;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Settings;

namespace Drivio.Core.Drives;

/// <summary>Version facts of the persisted drive definition.</summary>
public static class DriveSchema
{
    /// <summary>
    /// The schema version this build writes. A definition with a lower version is migrated forward when it
    /// is loaded and rewritten once; a definition with a higher version was written by a newer build: it is
    /// kept untouched, listed, and cannot be connected or edited. "Kept untouched" is the drive store's
    /// duty: it preserves the stored entry of such a definition verbatim across saves (<see cref="IDriveStore"/>).
    /// </summary>
    public const int CurrentVersion = 1;

    /// <summary>The oldest schema version this build can still migrate.</summary>
    public const int OldestSupportedVersion = 1;
}

/// <summary>Value limits of the drive options that are not already constants of <see cref="EngineLimits"/>.</summary>
public static class DriveLimits
{
    /// <summary>Longest drive name: <see cref="EngineLimits.MaxVolumeLabelLength"/> UTF-16 units, because the name is the volume label.</summary>
    public const int MaxNameLength = EngineLimits.MaxVolumeLabelLength;

    /// <summary>The characters a drive name must not contain: <c>\ / : * ? " &lt; &gt; |</c>.</summary>
    public const string ForbiddenNameCharacters = "\\/:*?\"<>|";

    /// <summary>The first letter the drive form offers; letters before it are valid but never proposed.</summary>
    public const char FirstOfferedLetter = 'D';

    /// <summary>The last letter the drive form offers, and the one the automatic choice starts from.</summary>
    public const char LastOfferedLetter = 'Z';

    /// <summary>Longest folder path of a folder mount, in UTF-16 units. Own choice (leaves room below the classic Windows path limit).</summary>
    public const int MaxFolderPathLength = 240;

    /// <summary>Smallest fixed refresh interval in seconds. Own choice.</summary>
    public const int MinRefreshIntervalSeconds = EngineLimits.DefaultChangeFeedPollMinIntervalSeconds;

    /// <summary>Largest fixed refresh interval in seconds (one day). Own choice.</summary>
    public const int MaxRefreshIntervalSeconds = 86_400;

    /// <summary>Largest number of entries in each list of a process access policy. Own choice.</summary>
    public const int MaxProcessEntries = 256;

    /// <summary>Largest number of provider settings of one drive. Own choice.</summary>
    public const int MaxSettings = 256;

    /// <summary>Longest provider setting value, in UTF-16 units. Own choice.</summary>
    public const int MaxSettingValueLength = 16_384;

    /// <summary>Largest deferred-upload delay in milliseconds (one hour). Own choice.</summary>
    public const int MaxDeferredUploadDelayMilliseconds = 3_600_000;
}

/// <summary>Which proxy a drive routes its connections through.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DriveProxyMode>))]
public enum DriveProxyMode
{
    /// <summary>None: the drive connects directly. The default ("use proxy" unticked).</summary>
    None = 0,

    /// <summary>
    /// The application's proxy ("use proxy" ticked). New drives start with this mode once an application
    /// proxy is configured. When no application proxy is configured the drive connects directly and the row
    /// shows the "option unavailable" indicator.
    /// </summary>
    Application = 1,

    /// <summary>The drive's own proxy, <see cref="DriveNetworkOptions.CustomProxy"/>.</summary>
    Custom = 2,

    /// <summary>An isolated WireGuard tunnel whose configuration is stored in the drive's secret scope.</summary>
    WireGuard = 3,

    /// <summary>A SOCKS5 gateway on an external VPN. The drive requires this route for storage requests.</summary>
    VpnGateway = 4,

    /// <summary>Cloudflare Access transport for a published SFTP endpoint.</summary>
    CloudflareAccess = 5,

    /// <summary>A Drivio-managed Tailscale connection for the drive.</summary>
    Tailscale = 6,
}

/// <summary>In which order a drive tries its primary and alternate addresses.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AddressFailoverMode>))]
public enum AddressFailoverMode
{
    /// <summary>
    /// Every connection attempt starts with the primary address and moves to the alternates, in their
    /// stored order, only when the address before failed to connect. The default.
    /// </summary>
    PrimaryFirst = 0,

    /// <summary>Every connection attempt starts with the address that worked last time, then continues as <see cref="PrimaryFirst"/>.</summary>
    LastWorkingFirst = 1,

    /// <summary>Alternate addresses are ignored.</summary>
    PrimaryOnly = 2,
}

/// <summary>Which icon the file manager shows for the mounted drive.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DriveIconMode>))]
public enum DriveIconMode
{
    /// <summary>Follow the application setting "use the storage's icon for connected drives". The default.</summary>
    FollowApplication = 0,

    /// <summary>Always the icon of the storage service, whatever the application setting says.</summary>
    StorageIcon = 1,

    /// <summary>The icon file named by <see cref="DriveIconOptions.IconPath"/>.</summary>
    Custom = 2,

    /// <summary>Never register an icon; the file manager shows its standard drive icon.</summary>
    None = 3,

    /// <summary>Always show Drivio's packaged drive icon.</summary>
    DrivioDefault = 4,
}

/// <summary>A network share of a public local-disk drive, created by the product itself at mount time.</summary>
/// <remarks>Optional and reserved: it needs the background service component. A public local disk can always be shared by hand with the ordinary Windows sharing.</remarks>
public sealed record DriveLanShare
{
    /// <summary>The share name other machines use; a single name component, not empty, at most 80 characters.</summary>
    public required string ShareName { get; init; }

    /// <summary>Optional remark shown next to the share.</summary>
    public string? Description { get; init; }

    /// <summary>Largest number of simultaneous connections; <see langword="null"/> (the default) for no limit. Positive when given.</summary>
    public int? MaxConnections { get; init; }
}

/// <summary>Where and how a drive appears in Windows: the "Drive" block at the top of the drive form.</summary>
/// <remarks>
/// Every combination of target, appearance and scope can be stored. Whether a combination can be mounted on
/// this machine is a question for the capability profile; a combination that cannot is mounted with the
/// nearest possible one (see <see cref="DriveOptionResolver"/>) and the stored values stay untouched.
/// </remarks>
public sealed record DriveMountOptions
{
    /// <summary>
    /// Letter or folder ("mount to a drive letter" ticked or not). Default
    /// <see cref="MountTargetKind.DriveLetter"/>.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter<MountTargetKind>))]
    public MountTargetKind Target { get; init; } = MountTargetKind.DriveLetter;

    /// <summary>
    /// The drive letter, <c>'A'</c> to <c>'Z'</c> upper case, or <see langword="null"/> (the default) to
    /// take the highest free letter at each connection. Used when <see cref="Target"/> is a letter; kept
    /// otherwise, so that switching back restores it. The form offers
    /// <see cref="DriveLimits.LastOfferedLetter"/> down to <see cref="DriveLimits.FirstOfferedLetter"/>
    /// and preselects the highest letter that is free.
    /// </summary>
    public char? Letter { get; init; }

    /// <summary>
    /// The absolute path of the folder to mount into (<c>C:\Mounts\Photos</c>), without trailing backslash;
    /// <see langword="null"/> (the default) when not set. Required when <see cref="Target"/> is a folder:
    /// an empty or not yet existing folder on a local NTFS volume. Kept when the target is a letter.
    /// </summary>
    public string? FolderPath { get; init; }

    /// <summary>
    /// Network drive or local disk ("local disk" unticked or ticked). Default
    /// <see cref="MountAppearance.NetworkDrive"/>.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter<MountAppearance>))]
    public MountAppearance Appearance { get; init; } = MountAppearance.NetworkDrive;

    /// <summary>
    /// Private (only the owning Windows user) or public (all accounts and services). Default
    /// <see cref="MountScope.Private"/>. Public network-drive letters are supported by the machine service;
    /// the form checks the selected mount combination against the capability profile. A combination the
    /// current machine cannot mount stays stored and is resolved by <see cref="DriveOptionResolver"/>.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter<MountScope>))]
    public MountScope Scope { get; init; } = MountScope.Private;

    /// <summary>The technique of a local-disk mount. Default <see cref="LocalDiskVariant.Standard"/>; ignored for network drives. No control in the form.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<LocalDiskVariant>))]
    public LocalDiskVariant LocalDiskVariant { get; init; } = LocalDiskVariant.Standard;

    /// <summary>
    /// The server part of the UNC name of a network-drive mount, or <see langword="null"/> (the default)
    /// for the standard name built from the product name and the Windows account
    /// (<see cref="UncPrefix.GetDefaultServerName"/>). A single name component. No control in the form.
    /// </summary>
    public string? UncServerName { get; init; }

    /// <summary>
    /// The share part of the UNC name, or <see langword="null"/> (the default) to use the drive name.
    /// A single name component. No control in the form.
    /// </summary>
    public string? UncShareName { get; init; }

    /// <summary>A network share the product creates for a public local disk; <see langword="null"/> (the default) for none.</summary>
    public DriveLanShare? LanShare { get; init; }

    /// <summary>True when the drive is mounted on a letter.</summary>
    [JsonIgnore]
    public bool IsLetterMount => Target == MountTargetKind.DriveLetter;

    /// <summary>The stored combination of target, appearance and scope.</summary>
    [JsonIgnore]
    public MountKind Kind => new(Target, Appearance, Scope);

    /// <summary>
    /// The mount point as short text for lists: <c>"R:"</c> for a letter, the folder path for a folder
    /// mount, and an empty text for a letter mount without a fixed letter. Not localised.
    /// </summary>
    /// <returns>The text; never <see langword="null"/>.</returns>
    public string GetMountPointText() => Target == MountTargetKind.Folder
        ? FolderPath ?? string.Empty
        : Letter is { } letter ? string.Create(CultureInfo.InvariantCulture, $"{letter}:") : string.Empty;
}

/// <summary>The basic options of a drive: the check boxes of the "Drive" block.</summary>
public sealed record DriveBehaviorOptions
{
    /// <summary>
    /// "Connect automatically at program start": the engine connects the drive when it starts for the
    /// owning user (and, with the application lock's "connect after unlock", once the application is
    /// unlocked). Default true.
    /// </summary>
    public bool ConnectAtStart { get; init; } = true;

    /// <summary>
    /// "Connect at boot": the drive is connected when Windows starts, before anybody signs in. Meaningful
    /// only for a public drive and only with the background service component; otherwise the drive behaves
    /// as <see cref="ConnectAtStart"/> says and the row shows the "option unavailable" indicator. The form
    /// shows one check box: for a public local disk it is labelled "connect at boot" and sets this member
    /// together with <see cref="ConnectAtStart"/>. Default false.
    /// </summary>
    public bool ConnectAtBoot { get; init; }

    /// <summary>
    /// "Sign in on each connection": no password, key or token of the drive is stored. Every connect asks
    /// for the credentials (or runs the browser sign-in) again; secrets are held in the engine's memory only
    /// while the drive is connected. The drive can be saved with empty credentials. Default false.
    /// </summary>
    public bool SignInOnEachConnection { get; init; }

    /// <summary>
    /// "Read-only": creating, changing, renaming and deleting on the drive fail with the Windows
    /// "media is write-protected" error; reading works. Default false. Independent of this option a drive
    /// is mounted read-only when its storage or its credentials cannot write.
    /// </summary>
    public bool ReadOnly { get; init; }

    /// <summary>
    /// "File lock": a file opened for editing is locked in the storage so that other users of the storage
    /// cannot overwrite it. Only where the storage can lock. Default false.
    /// </summary>
    public bool FileLock { get; init; }

    /// <summary>Items whose name starts with a full stop are shown with the hidden attribute. Default true. No control in the form.</summary>
    public bool HideDotFiles { get; init; } = true;
}

/// <summary>The two speed caps of a drive. Each has its own switch so that the number survives switching the cap off.</summary>
public sealed record DriveBandwidthOptions
{
    /// <summary>Cap the download speed. Default false.</summary>
    public bool LimitDownload { get; init; }

    /// <summary>
    /// The download cap in MB/s (1 MB = 1,048,576 bytes), shared by all downloads of the drive.
    /// <see cref="EngineLimits.MinBandwidthLimitMegabytesPerSecond"/> to
    /// <see cref="EngineLimits.MaxBandwidthLimitMegabytesPerSecond"/> while <see cref="LimitDownload"/> is
    /// on; 0 (the default) to the maximum while it is off.
    /// </summary>
    public int DownloadMegabytesPerSecond { get; init; }

    /// <summary>Cap the upload speed. Default false.</summary>
    public bool LimitUpload { get; init; }

    /// <summary>The upload cap in MB/s; same unit and range as <see cref="DownloadMegabytesPerSecond"/>.</summary>
    public int UploadMegabytesPerSecond { get; init; }

    /// <summary>True when at least one cap is switched on.</summary>
    [JsonIgnore]
    public bool IsLimited => LimitDownload || LimitUpload;

    /// <summary>Converts to the engine's form.</summary>
    /// <returns>Limits in bytes per second; a direction whose switch is off, or whose value is below the minimum, is unlimited.</returns>
    public BandwidthLimits ToLimits() => BandwidthLimits.FromMegabytesPerSecond(
        LimitDownload ? DownloadMegabytesPerSecond : null,
        LimitUpload ? UploadMegabytesPerSecond : null);
}

/// <summary>The icon of a mounted drive.</summary>
public sealed record DriveIconOptions
{
    /// <summary>Where the icon comes from. Default <see cref="DriveIconMode.FollowApplication"/>.</summary>
    public DriveIconMode Mode { get; init; } = DriveIconMode.FollowApplication;

    /// <summary>The selected built-in mark. An absent key uses the drive's storage mark.</summary>
    public string? StorageIconKey { get; init; }

    /// <summary>The selected built-in variant. An absent value follows the application theme.</summary>
    public bool? StorageIconDark { get; init; }

    /// <summary>The light or shared icon path. Existing Windows executable icon references are also preserved.</summary>
    public string? IconPath { get; init; }

    /// <summary>An optional local <c>.ico</c> file preferred in dark mode.</summary>
    public string? DarkIconPath { get; init; }

    /// <summary>For <see cref="DriveIconMode.Custom"/>: zero-based icon index inside the file, or a negative resource id. Default 0.</summary>
    public int IconIndex { get; init; }
}

/// <summary>
/// Engine behaviour of one drive. Persistent metadata is available in the advanced form; the other values
/// let support, tests and later versions tune a drive without a new file format.
/// </summary>
/// <remarks>A member typed as nullable follows the application-wide setting or the provider's own recommendation while it is <see langword="null"/>.</remarks>
public sealed record DriveEngineTuning
{
    /// <summary>The tuning of a new drive: every member at its documented default.</summary>
    public static DriveEngineTuning Default { get; } = new();

    /// <summary>Keep small content read by thumbnail and preview generation across connections, so that folder views do not download the same thumbnails again. Default true.</summary>
    public bool RetainPreviewContent { get; init; } = true;

    /// <summary>Answer queries for a file's security descriptor with the mount's fixed descriptor (true, the default) or refuse them.</summary>
    public bool AnswerSecurityQueries { get; init; } = true;

    /// <summary>Expose symbolic links of the storage as reparse points. Default false. Reserved; no effect yet.</summary>
    public bool ExposeSymbolicLinks { get; init; }

    /// <summary>Keep cached content across disconnects and restarts; <see langword="null"/> (the default) follows the application's cache settings.</summary>
    public bool? RetainCacheAcrossSessions { get; init; }

    /// <summary>Seconds retained content lives; <see langword="null"/> (the default) follows the application's cache settings. Not negative.</summary>
    public int? RetainedCacheLifetimeSeconds { get; init; }

    /// <summary>Upper bound of this drive's cached content in bytes; <see langword="null"/> (the default) follows the application's cache settings. Positive when given.</summary>
    public long? MaxCacheBytes { get; init; }

    /// <summary>
    /// In deferred upload mode, milliseconds a file must stay untouched before its upload starts. Default
    /// <see cref="EngineLimits.DefaultDeferredUploadDelayMilliseconds"/>. 0 to
    /// <see cref="DriveLimits.MaxDeferredUploadDelayMilliseconds"/>. Treated as 0 while the application
    /// setting "upload immediately" is on.
    /// </summary>
    public int DeferredUploadDelayMilliseconds { get; init; } = EngineLimits.DefaultDeferredUploadDelayMilliseconds;

    /// <summary>What happens when the remote file changed since the local copy was based on it. Default <see cref="UploadConflictPolicy.KeepBoth"/>.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<UploadConflictPolicy>))]
    public UploadConflictPolicy UploadConflicts { get; init; } = UploadConflictPolicy.KeepBoth;

    /// <summary>Keep data whose upload finally failed and offer retry, save a copy or discard (true, the default); or discard it after the failure notice.</summary>
    public bool KeepFailedUploads { get; init; } = true;

    /// <summary>Release folder listings from memory that were not used for <see cref="IdleListingThresholdSeconds"/>. Default true.</summary>
    public bool ReleaseIdleListings { get; init; } = true;

    /// <summary>Idle seconds before a folder listing is released. Default <see cref="EngineLimits.DefaultIdleListingThresholdSeconds"/>. Not negative.</summary>
    public int IdleListingThresholdSeconds { get; init; } = EngineLimits.DefaultIdleListingThresholdSeconds;

    /// <summary>
    /// With "get file properties instantly": shortest distance in milliseconds between two remote checks of
    /// the same item. Default <see cref="EngineLimits.DefaultInstantPropertiesMinIntervalMilliseconds"/>.
    /// Not negative.
    /// </summary>
    public int InstantPropertiesMinIntervalMilliseconds { get; init; } = EngineLimits.DefaultInstantPropertiesMinIntervalMilliseconds;

    /// <summary>
    /// Seconds a folder listing is served from the cache before it is refreshed; <see langword="null"/>
    /// (the default) uses <see cref="EngineLimits.DefaultListingLifetimeSeconds"/>. Not negative. Ignored
    /// while "update storage changes asynchronously" is off (every folder view then re-lists).
    /// </summary>
    public int? ListingLifetimeSeconds { get; init; }

    /// <summary>
    /// Shortest interval of automatic change polling in seconds; <see langword="null"/> (the default)
    /// follows the provider's recommendation. At least 1 when given.
    /// </summary>
    public int? MinChangePollIntervalSeconds { get; init; }

    /// <summary>
    /// Longest interval of automatic change polling in seconds; <see langword="null"/> (the default)
    /// follows the provider's recommendation. Not below the shortest interval when both are given.
    /// </summary>
    public int? MaxChangePollIntervalSeconds { get; init; }

    /// <summary>Also check a folder for remote changes when a program opens it; <see langword="null"/> (the default) follows the provider's recommendation.</summary>
    public bool? CheckOnFolderOpen { get; init; }

    /// <summary>Largest number of folders waiting for a background refresh; <see langword="null"/> (the default) follows the provider's recommendation; 0 means no limit. Not negative.</summary>
    public int? RefreshQueueLimit { get; init; }

    /// <summary>Keep folder listings and item metadata in a crash-safe cache snapshot across connections. Default false.</summary>
    public bool PersistMetadata { get; init; }
}

/// <summary>The advanced options of a drive: the collapsible block shown when an existing drive is edited.</summary>
public sealed record DriveAdvancedOptions
{
    /// <summary>
    /// "Total capacity (GB)": the total size Windows shows for the drive, in GiB (1 GiB = 1,073,741,824
    /// bytes), for storages that report none; <see langword="null"/> (the default) when not declared.
    /// <see cref="EngineLimits.MinCapacityOverrideGigabytes"/> to
    /// <see cref="EngineLimits.MaxCapacityOverrideGigabytes"/>. Without it a storage without quota reports
    /// a placeholder size.
    /// </summary>
    public int? CapacityGigabytes { get; init; }

    /// <summary>"Bandwidth limit": the download and upload speed caps.</summary>
    public DriveBandwidthOptions Bandwidth { get; init; } = new();

    /// <summary>
    /// "File preview": when true (the default) the file manager may read files to draw thumbnails and
    /// previews. When false every file carries the offline attribute, so the file manager shows its
    /// overlay mark and does not open files on its own. May slow the drive down when on.
    /// </summary>
    public bool AllowPreviews { get; init; } = true;

    /// <summary>
    /// "Get file properties instantly": a request for a file's properties first asks the storage for the
    /// current size and dates. Default false. Costs requests.
    /// </summary>
    public bool InstantFileProperties { get; init; }

    /// <summary>
    /// "Update storage changes asynchronously": when true (the default) folder listings are served from the
    /// cache and refreshed in the background, and changes made elsewhere are found by polling on the
    /// schedule of <see cref="RefreshIntervalSeconds"/>. When false every folder view waits for a fresh
    /// listing and nothing is polled.
    /// </summary>
    public bool AsynchronousRefresh { get; init; } = true;

    /// <summary>
    /// The polling interval in seconds, or <see langword="null"/> (the default, "automatic") to let the
    /// interval move between the storage's shortest and longest recommended interval.
    /// <see cref="DriveLimits.MinRefreshIntervalSeconds"/> to <see cref="DriveLimits.MaxRefreshIntervalSeconds"/>
    /// when given; the form offers <see cref="EngineLimits.ChangePollIntervalChoicesSeconds"/> and shows
    /// the list only for storage kinds that offer it. Used while <see cref="AsynchronousRefresh"/> is on.
    /// </summary>
    public int? RefreshIntervalSeconds { get; init; }

    /// <summary>
    /// "Keep 'date modified' of files and folders": the modification time a program sets (copy, move,
    /// rename) is stored in the storage where the storage can store one. Default false.
    /// </summary>
    public bool KeepModifiedTime { get; init; }

    /// <summary>
    /// "Monitor processes that access files": the engine records which program reads and writes which
    /// file; feeds the process monitor and the R and W indicators of the drive row. Default false.
    /// </summary>
    public bool MonitorProcessAccess { get; init; }

    /// <summary>
    /// "Quick copy, move and delete inside the storage": copy, move and delete that the user starts in the
    /// file manager inside this drive are carried out by the storage itself. Needs the Explorer
    /// integration and the application-wide switch. Default false.
    /// </summary>
    public bool QuickOperations { get; init; }

    /// <summary>
    /// "If the name already exists" for quick copy and move. Default
    /// <see cref="QuickOperationConflictPolicy.Overwrite"/>; a new drive starts with the application's
    /// preselected choice (<see cref="QuickOperationSettings.ConflictPolicy"/>, see
    /// <see cref="DriveDefinition.CreateNew"/>).
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter<QuickOperationConflictPolicy>))]
    public QuickOperationConflictPolicy QuickOperationConflict { get; init; } = QuickOperationConflictPolicy.Overwrite;

    /// <summary>
    /// What deleting on the drive does in the storage: move to the storage's trash where it has one (the
    /// default, <see cref="FileSystem.DeletePolicy.ProviderTrash"/>), or always delete permanently. No
    /// control in the form.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter<DeletePolicy>))]
    public DeletePolicy DeletePolicy { get; init; } = DeletePolicy.ProviderTrash;

    /// <summary>
    /// When a changed file is uploaded relative to the program's close: inside the close (the default,
    /// <see cref="FileSystem.UploadMode.Synchronous"/>) or afterwards in the background.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter<UploadMode>))]
    public UploadMode UploadMode { get; init; } = UploadMode.Synchronous;

    /// <summary>The icon of the mounted drive.</summary>
    public DriveIconOptions Icon { get; init; } = new();

    /// <summary>
    /// Which programs may read and write on the drive. Default <see cref="ProcessAccessPolicy.Unrestricted"/>.
    /// Entries bound to one running process (<see cref="ProcessAccessEntry.ProcessId"/>) are grants "for
    /// this run" and are never persisted.
    /// </summary>
    public ProcessAccessPolicy ProcessAccess { get; init; } = ProcessAccessPolicy.Unrestricted;

    /// <summary>Engine tuning; persistent metadata can be selected in the advanced drive form.</summary>
    public DriveEngineTuning Tuning { get; init; } = DriveEngineTuning.Default;
}

/// <summary>How a drive reaches its storage, apart from the address itself (which is a provider setting).</summary>
public sealed record DriveNetworkOptions
{
    /// <summary>
    /// Which proxy the drive uses ("use proxy"). Default <see cref="DriveProxyMode.None"/>. A new drive
    /// starts with <see cref="DriveProxyMode.Application"/> once an application proxy is configured
    /// (<see cref="DriveDefinition.CreateNew"/> applies that rule); existing drives are never changed by it.
    /// </summary>
    public DriveProxyMode ProxyMode { get; init; } = DriveProxyMode.None;

    /// <summary>
    /// The drive's own proxy, used with <see cref="DriveProxyMode.Custom"/> and kept otherwise. Its
    /// password and tunnel key are in the drive's secret scope under <c>DriveSecretKeys</c>
    /// (<c>Drivio.Core.Security</c>). Default: not configured.
    /// </summary>
    public ProxyEndpoint CustomProxy { get; init; } = new();

    /// <summary>
    /// How the alternate addresses of the drive are used. The addresses themselves are the provider setting
    /// <see cref="FieldKeys.AlternateAddress"/> (see <see cref="DriveDefinition.GetAlternateAddresses"/>);
    /// they share path, credentials and every other setting with the primary address. Default
    /// <see cref="AddressFailoverMode.PrimaryFirst"/>. The engine turns the choice into the order in which
    /// the provider tries the addresses (<see cref="DriveRuntimeMapper.GetAddressOrder"/>, handed over as
    /// <see cref="ProviderContext.AddressOrder"/>); which address answered is shown in the drive's status.
    /// </summary>
    public AddressFailoverMode AddressFailover { get; init; } = AddressFailoverMode.PrimaryFirst;
}

/// <summary>
/// Rules of the drive form that do not depend on the machine: which controls are enabled for which values
/// of the others. Pure and thread-safe. What this machine can do is a different question, answered by the
/// capability profile.
/// </summary>
public static class DriveFormRules
{
    /// <summary>
    /// Whether the private / public choice can be changed. Both appearances permit the choice; the capability
    /// profile separately checks the selected target, appearance and scope on this machine.
    /// </summary>
    /// <param name="mount">The mount options as they are in the form; must not be <see langword="null"/>.</param>
    /// <returns>Always <see langword="true"/> for a non-null mount.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="mount"/> is <see langword="null"/>.</exception>
    public static bool IsScopeChoiceEnabled(DriveMountOptions mount)
    {
        ArgumentNullException.ThrowIfNull(mount);
        return true;
    }

    /// <summary>
    /// Whether the "connect at boot" caption replaces "connect automatically at program start" on the
    /// form's single connect check box: for any public drive hosted by the machine service.
    /// </summary>
    /// <param name="mount">The mount options as they are in the form; must not be <see langword="null"/>.</param>
    /// <returns><see langword="true"/> for a public drive.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="mount"/> is <see langword="null"/>.</exception>
    public static bool IsConnectAtBootOffered(DriveMountOptions mount)
    {
        ArgumentNullException.ThrowIfNull(mount);
        return mount.Scope == MountScope.Public;
    }
}

/// <summary>
/// The persisted description of one drive: what is mounted, where, and with which options. One immutable
/// document per drive, stored per Windows user as JSON and exchanged between the user interface and the
/// engine as a whole.
/// </summary>
/// <remarks>
/// <para><b>Secrets are never part of a definition.</b> Passwords, keys, tokens and the password of the
/// drive's own proxy live in the secret store under the drive's <see cref="Id"/>. <see cref="Settings"/>
/// holds only the non-secret values of the connection form; the validator rejects a definition that
/// carries a value for a secret field.</para>
/// <para><b>Run-time results are not part of a definition</b> either: the letter actually obtained, the
/// state, capacity figures and errors are in <see cref="DriveStatus"/>.</para>
/// <para><b>Where an option lives.</b> Options that are the same for every storage kind are typed members
/// of <see cref="Mount"/>, <see cref="Behavior"/>, <see cref="Advanced"/> and <see cref="Network"/>.
/// Options that exist only for some storage kinds are provider settings in <see cref="Settings"/>, rendered
/// from the catalogue: address, port, secure connection, alternate addresses, remote path, account name,
/// TLS version, request time-out, character set, chunked upload with part size and parallelism, bucket,
/// region and so on. Typed read access to the ones the engine needs is offered by the methods below.</para>
/// <para><b>Equality.</b> The compiler-generated equality compares <see cref="Settings"/> and the lists of
/// the process access policy by reference. Use <see cref="DriveDefinitionComparer"/> to compare by content
/// (dirty check of the form, round-trip tests).</para>
/// <para><b>Serialisation.</b> Plain <c>System.Text.Json</c> with default options round-trips the document;
/// enumerations are written as their member names.</para>
/// </remarks>
public sealed record DriveDefinition
{
    /// <summary>The schema version of the document. Default <see cref="DriveSchema.CurrentVersion"/>.</summary>
    public int SchemaVersion { get; init; } = DriveSchema.CurrentVersion;

    /// <summary>
    /// The identity of the drive; never changes and is never <see cref="Guid.Empty"/>. The same id names the
    /// stored definition, the secret scope, the cache folder and every message about the drive. Created by
    /// whoever creates the drive (the form, an import), before the first secret is stored.
    /// </summary>
    public required Guid Id { get; init; }

    /// <summary>
    /// The drive name: shown in the list and reported to Windows as the volume label. 1 to
    /// <see cref="DriveLimits.MaxNameLength"/> characters, none of
    /// <see cref="DriveLimits.ForbiddenNameCharacters"/>, no control characters, not blank, unique among
    /// the drives ignoring case. A new drive starts with the storage kind's suggested name, made unique by
    /// <see cref="DriveNaming.GetUniqueName"/>.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>
    /// The name the user gave the mounted drive in the file manager, when it differs from
    /// <see cref="Name"/>; <see langword="null"/> (the default) otherwise. Maintained by the engine from
    /// the mounter's display-label notifications and re-applied at every mount.
    /// </summary>
    public string? LabelAlias { get; init; }

    /// <summary>
    /// The catalogue key of the storage kind (<see cref="ProviderDescriptor.Key"/>, for example
    /// <c>google-drive</c> or <c>synology-webdav</c>). Never changes after the drive was created. Family,
    /// preset and connection form follow from it.
    /// </summary>
    public required string StorageKey { get; init; }

    /// <summary>
    /// The key of the account part the drive mounts (<see cref="ProviderSubKind.Key"/>, for example
    /// <see cref="SubKindKeys.SharedDrives"/>), or <see langword="null"/> for storage kinds without parts.
    /// A copy of what <see cref="ResolveSubKind"/> derives from <see cref="Settings"/>, kept so that lists,
    /// capability questions and the import duplicate rule work without the catalogue;
    /// <see cref="DriveDefinitionNormalizer"/> keeps it in step.
    /// </summary>
    public string? SubKind { get; init; }

    /// <summary>
    /// The account text shown on the drive's row: the signed-in account of a cloud drive as last reported
    /// by the storage, or <c>user@host</c> for a server drive. <see langword="null"/> until known.
    /// Maintained by the engine; not a secret.
    /// </summary>
    public string? AccountDisplay { get; init; }

    /// <summary>
    /// Security identifier (SID text) of the Windows account that owns the drive, or <see langword="null"/>
    /// (the default) for "the account whose store this definition is in". Only definitions handed to the
    /// background service component carry a value.
    /// </summary>
    public string? OwnerSid { get; init; }

    /// <summary>Mount target, appearance and scope.</summary>
    public DriveMountOptions Mount { get; init; } = new();

    /// <summary>Basic options: connect at start, sign in each time, read-only, file lock.</summary>
    public DriveBehaviorOptions Behavior { get; init; } = new();

    /// <summary>Advanced options.</summary>
    public DriveAdvancedOptions Advanced { get; init; } = new();

    /// <summary>Proxy and address fail-over.</summary>
    public DriveNetworkOptions Network { get; init; } = new();

    /// <summary>
    /// The non-secret values of the storage kind's connection form keyed by <see cref="ProviderField.Key"/>,
    /// plus non-secret facts the provider learned while connecting (accepted host-key fingerprint, detected
    /// API host, home path). Never <see langword="null"/>; keys are compared ordinally; a missing or blank
    /// value means "not set" and the catalogue default applies. Never contains a secret.
    /// </summary>
    public IReadOnlyDictionary<string, string> Settings { get; init; } = ReadOnlyDictionary<string, string>.Empty;

    /// <summary>Position in the manually ordered drive list; lower comes first, ties are broken by <see cref="CreatedUtc"/>. A new drive is appended.</summary>
    public int Order { get; init; }

    /// <summary>When the drive was created (UTC).</summary>
    public DateTimeOffset CreatedUtc { get; init; }

    /// <summary>When the definition was last changed by the user (UTC). Values maintained by the engine (<see cref="LabelAlias"/>, <see cref="AccountDisplay"/>, learned settings) do not count.</summary>
    public DateTimeOffset ModifiedUtc { get; init; }

    /// <summary>The name the file manager shows for the mounted drive: <see cref="LabelAlias"/> when the user set one, otherwise <see cref="Name"/>.</summary>
    [JsonIgnore]
    public string DisplayLabel => string.IsNullOrEmpty(LabelAlias) ? Name : LabelAlias;

    /// <summary>The catalogue entry of the drive's storage kind.</summary>
    /// <returns>The descriptor, or <see langword="null"/> when this build's catalogue has no entry for <see cref="StorageKey"/>.</returns>
    public ProviderDescriptor? FindDescriptor() => StorageCatalog.Find(StorageKey);

    /// <summary>The trimmed value of one provider setting.</summary>
    /// <param name="fieldKey">The field key; must not be <see langword="null"/>.</param>
    /// <returns>The stored value, or <see langword="null"/> when missing or blank. Catalogue defaults are not applied; see <see cref="GetEffectiveSettings"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="fieldKey"/> is <see langword="null"/>.</exception>
    public string? GetSetting(string fieldKey)
    {
        ArgumentNullException.ThrowIfNull(fieldKey);
        return Settings.TryGetValue(fieldKey, out string? value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;
    }

    /// <summary>
    /// The settings a provider sees: <see cref="Settings"/> completed with the default of every catalogue
    /// field that has no stored value (<see cref="ProviderForm.ApplyDefaults"/>).
    /// </summary>
    /// <param name="descriptor">The storage kind's descriptor; <see langword="null"/> looks it up with <see cref="FindDescriptor"/>.</param>
    /// <returns>A new dictionary. When no descriptor is found it is a plain copy of <see cref="Settings"/>.</returns>
    public IReadOnlyDictionary<string, string> GetEffectiveSettings(ProviderDescriptor? descriptor = null)
    {
        descriptor ??= FindDescriptor();
        return descriptor is null
            ? new Dictionary<string, string>(Settings, StringComparer.Ordinal)
            : ProviderForm.ApplyDefaults(descriptor.Fields, Settings);
    }

    /// <summary>
    /// The alternate addresses of the drive, in the order they are tried after the primary address.
    /// </summary>
    /// <returns>The decoded value of the provider setting <see cref="FieldKeys.AlternateAddress"/>; empty when the drive has none, when the value is malformed, or when <see cref="DriveNetworkOptions.AddressFailover"/> is <see cref="AddressFailoverMode.PrimaryOnly"/>.</returns>
    public IReadOnlyList<AddressEntry> GetAlternateAddresses()
    {
        if (Network.AddressFailover == AddressFailoverMode.PrimaryOnly)
        {
            return [];
        }

        return AddressList.TryParse(GetSetting(FieldKeys.AlternateAddress), out IReadOnlyList<AddressEntry>? entries) ? entries : [];
    }

    /// <summary>
    /// The chunked-upload options of the drive, from the provider settings <see cref="FieldKeys.Chunked"/>,
    /// <see cref="FieldKeys.ChunkSizeMb"/> and <see cref="FieldKeys.ParallelTransfers"/> with the catalogue
    /// defaults of the storage kind applied.
    /// </summary>
    /// <param name="descriptor">The storage kind's descriptor; <see langword="null"/> looks it up.</param>
    /// <returns>
    /// The options; the engine defaults (chunking off) when the storage kind has no such fields. The part
    /// size is the field value in MB (1 MB = 1,048,576 bytes) clamped to
    /// <see cref="EngineLimits.MinChunkSizeBytes"/>..<see cref="EngineLimits.MaxChunkSizeBytes"/>; the
    /// parallelism is clamped to 1..<see cref="EngineLimits.MaxChunkParallelism"/>.
    /// </returns>
    public ChunkedUploadOptions GetChunkedUpload(ProviderDescriptor? descriptor = null)
    {
        descriptor ??= FindDescriptor();
        if (descriptor?.GetField(FieldKeys.Chunked) is null)
        {
            return new ChunkedUploadOptions();
        }

        IReadOnlyDictionary<string, string> settings = GetEffectiveSettings(descriptor);
        var options = new ChunkedUploadOptions
        {
            Enabled = settings.TryGetValue(FieldKeys.Chunked, out string? enabled) && bool.TryParse(enabled, out bool on) && on,
        };

        if (TryGetInt32(settings, FieldKeys.ChunkSizeMb, out int megabytes) && megabytes > 0)
        {
            long bytes = Math.Clamp((long)megabytes << 20, EngineLimits.MinChunkSizeBytes, EngineLimits.MaxChunkSizeBytes);
            options = options with { PartSizeBytes = bytes };
        }

        if (TryGetInt32(settings, FieldKeys.ParallelTransfers, out int parallel))
        {
            options = options with { Parallelism = Math.Clamp(parallel, 1, EngineLimits.MaxChunkParallelism) };
        }

        return options;
    }

    /// <summary>
    /// The time limit of one storage request, from the provider setting <see cref="FieldKeys.TimeoutSeconds"/>
    /// with the catalogue default applied.
    /// </summary>
    /// <param name="descriptor">The storage kind's descriptor; <see langword="null"/> looks it up.</param>
    /// <returns>The limit, or <see langword="null"/> when the storage kind has no such field or the value is not a positive number (the engine default then applies).</returns>
    public TimeSpan? GetRequestTimeout(ProviderDescriptor? descriptor = null)
    {
        descriptor ??= FindDescriptor();
        if (descriptor?.GetField(FieldKeys.TimeoutSeconds) is null)
        {
            return null;
        }

        return TryGetInt32(GetEffectiveSettings(descriptor), FieldKeys.TimeoutSeconds, out int seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : null;
    }

    /// <summary>
    /// Derives the account part the drive mounts from <see cref="Settings"/>, exactly as the provider will
    /// (<see cref="ProviderContext.GetSubKind"/>).
    /// </summary>
    /// <param name="descriptor">The storage kind's descriptor; <see langword="null"/> looks it up.</param>
    /// <returns>The sub-kind key; <see langword="null"/> for storage kinds without parts; <see cref="SubKind"/> unchanged when no descriptor is found.</returns>
    public string? ResolveSubKind(ProviderDescriptor? descriptor = null)
    {
        descriptor ??= FindDescriptor();
        if (descriptor is null)
        {
            return SubKind;
        }

        var context = new ProviderContext
        {
            DriveId = Id,
            Descriptor = descriptor,
            Settings = Settings,
            Secrets = NoSecrets.Instance,
        };
        return context.GetSubKind();
    }

    /// <summary>
    /// The text that identifies the account of the drive for comparisons (the import duplicate rule) and as
    /// a fallback for display.
    /// </summary>
    /// <returns>
    /// The first of the following that is not blank, trimmed: <see cref="AccountDisplay"/>; the provider
    /// setting <see cref="FieldKeys.AccountName"/>; <c>user@host</c>, or the user alone, or the host alone,
    /// from <see cref="FieldKeys.UserName"/> and <see cref="FieldKeys.Host"/>; the settings
    /// <see cref="FieldKeys.AccessKeyId"/>, <see cref="FieldKeys.AzureAccount"/>,
    /// <see cref="FieldKeys.Endpoint"/>. An empty text when none is set.
    /// </returns>
    public string GetAccountIdentity()
    {
        if (!string.IsNullOrWhiteSpace(AccountDisplay))
        {
            return AccountDisplay.Trim();
        }

        if (GetSetting(FieldKeys.AccountName) is { } accountName)
        {
            return accountName;
        }

        string? user = GetSetting(FieldKeys.UserName);
        string? host = GetSetting(FieldKeys.Host);
        if (user is not null || host is not null)
        {
            return user is not null && host is not null ? user + "@" + host : user ?? host!;
        }

        return GetSetting(FieldKeys.AccessKeyId)
            ?? GetSetting(FieldKeys.AzureAccount)
            ?? GetSetting(FieldKeys.Endpoint)
            ?? string.Empty;
    }

    /// <summary>Returns a copy with some provider settings changed.</summary>
    /// <param name="changes">Key and new value of each setting to change; a <see langword="null"/> or blank value removes the setting. Must not be <see langword="null"/>.</param>
    /// <returns>A definition whose <see cref="Settings"/> is a new dictionary; every other member is unchanged.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="changes"/> is <see langword="null"/>.</exception>
    public DriveDefinition WithSettings(IEnumerable<KeyValuePair<string, string?>> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);

        var settings = new Dictionary<string, string>(Settings, StringComparer.Ordinal);
        foreach (KeyValuePair<string, string?> change in changes)
        {
            if (string.IsNullOrWhiteSpace(change.Value))
            {
                settings.Remove(change.Key);
            }
            else
            {
                settings[change.Key] = change.Value;
            }
        }

        return this with { Settings = settings.AsReadOnly() };
    }

    /// <summary>
    /// Creates the definition of a new drive of a storage kind with every option at its default and the
    /// form's default values as settings.
    /// </summary>
    /// <remarks>
    /// Two defaults follow the application settings when <paramref name="settings"/> is given:
    /// "use proxy" starts ticked (<see cref="DriveProxyMode.Application"/>) when an application proxy is
    /// configured, and "if the name already exists" starts with the application's preselected choice
    /// (<see cref="QuickOperationSettings.ConflictPolicy"/>). Without settings both keep their own defaults
    /// (no proxy, overwrite).
    /// </remarks>
    /// <param name="descriptor">The storage kind; must not be <see langword="null"/>.</param>
    /// <param name="name">The drive name, normally from <see cref="DriveNaming.GetUniqueName"/>; must not be <see langword="null"/>.</param>
    /// <param name="now">The creation time (UTC).</param>
    /// <param name="id">The id to use; <see langword="null"/> creates a new random one.</param>
    /// <param name="settings">The application settings in force, for the defaults that depend on them; <see langword="null"/> (the default) for none.</param>
    /// <returns>The definition. Defaults of secret fields are never copied into the settings.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="descriptor"/> or <paramref name="name"/> is <see langword="null"/>.</exception>
    public static DriveDefinition CreateNew(
        ProviderDescriptor descriptor, string name, DateTimeOffset now, Guid? id = null, AppSettings? settings = null)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(name);

        Dictionary<string, string> values = ProviderForm.GetDefaults(descriptor.Fields);
        foreach (ProviderField field in descriptor.Fields)
        {
            if (field.IsSecret)
            {
                values.Remove(field.Key);
            }
        }

        var definition = new DriveDefinition
        {
            Id = id ?? Guid.NewGuid(),
            Name = name,
            StorageKey = descriptor.Key,
            Settings = values.AsReadOnly(),
            CreatedUtc = now,
            ModifiedUtc = now,
        };

        if (settings is not null)
        {
            definition = definition with
            {
                Network = definition.Network with
                {
                    ProxyMode = settings.Proxy.IsConfigured ? DriveProxyMode.Application : DriveProxyMode.None,
                },
                Advanced = definition.Advanced with { QuickOperationConflict = settings.QuickOperations.ConflictPolicy },
            };
        }

        return definition with { SubKind = definition.ResolveSubKind(descriptor) };
    }

    private static bool TryGetInt32(IReadOnlyDictionary<string, string> settings, string key, out int value)
    {
        value = 0;
        return settings.TryGetValue(key, out string? text)
            && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private sealed class NoSecrets : ISecretAccessor
    {
        public static NoSecrets Instance { get; } = new();

        public string? Get(string key) => null;

        public void Set(string key, string? value)
        {
        }
    }
}
