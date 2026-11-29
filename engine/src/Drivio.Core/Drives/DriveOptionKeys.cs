using Drivio.Core.Providers;
using Drivio.Core.Settings;

namespace Drivio.Core.Drives;

/// <summary>
/// Stable identifiers of the per-drive options: the names validation errors, "cannot be honoured" notices
/// and indicators use to point at one option. They are identifiers, not user-interface text (captions are
/// in <see cref="DriveStringKeys"/>) and not JSON member names.
/// </summary>
public static class DriveOptionKeys
{
    /// <summary><see cref="DriveDefinition.Id"/>.</summary>
    public const string Id = "id";

    /// <summary><see cref="DriveDefinition.SchemaVersion"/>.</summary>
    public const string SchemaVersion = "schemaVersion";

    /// <summary><see cref="DriveDefinition.Name"/>.</summary>
    public const string Name = "name";

    /// <summary><see cref="DriveDefinition.StorageKey"/>.</summary>
    public const string Storage = "storage";

    /// <summary><see cref="DriveDefinition.SubKind"/>.</summary>
    public const string SubKind = "subKind";

    /// <summary><see cref="DriveDefinition.OwnerSid"/>.</summary>
    public const string OwnerSid = "ownerSid";

    /// <summary><see cref="DriveMountOptions.Target"/> ("mount to a drive letter" on or off).</summary>
    public const string MountUseLetter = "mount.useLetter";

    /// <summary><see cref="DriveMountOptions.Letter"/>.</summary>
    public const string MountLetter = "mount.letter";

    /// <summary><see cref="DriveMountOptions.FolderPath"/>.</summary>
    public const string MountFolder = "mount.folder";

    /// <summary><see cref="DriveMountOptions.Appearance"/> ("local disk" on or off).</summary>
    public const string LocalDisk = "localDisk";

    /// <summary><see cref="DriveMountOptions.Scope"/>.</summary>
    public const string Scope = "scope";

    /// <summary><see cref="DriveMountOptions.LocalDiskVariant"/>.</summary>
    public const string LocalDiskVariant = "mount.localDiskVariant";

    /// <summary><see cref="DriveMountOptions.UncServerName"/>.</summary>
    public const string UncServer = "mount.uncServer";

    /// <summary><see cref="DriveMountOptions.UncShareName"/>.</summary>
    public const string UncShare = "mount.uncShare";

    /// <summary><see cref="DriveMountOptions.LanShare"/>.</summary>
    public const string LanShare = "mount.lanShare";

    /// <summary><see cref="DriveBehaviorOptions.ConnectAtStart"/>.</summary>
    public const string ConnectAtStart = "connectAtStart";

    /// <summary><see cref="DriveBehaviorOptions.ConnectAtBoot"/>.</summary>
    public const string ConnectAtBoot = "connectAtBoot";

    /// <summary><see cref="DriveBehaviorOptions.SignInOnEachConnection"/>.</summary>
    public const string SignInEachTime = "signInEachTime";

    /// <summary><see cref="DriveBehaviorOptions.ReadOnly"/>.</summary>
    public const string ReadOnly = "readOnly";

    /// <summary><see cref="DriveBehaviorOptions.FileLock"/>.</summary>
    public const string FileLock = "fileLock";

    /// <summary><see cref="DriveBehaviorOptions.HideDotFiles"/>.</summary>
    public const string HideDotFiles = "hideDotFiles";

    /// <summary><see cref="DriveNetworkOptions.ProxyMode"/> ("use proxy").</summary>
    public const string UseProxy = "useProxy";

    /// <summary><see cref="ProxyEndpoint.Kind"/> of the drive's own proxy.</summary>
    public const string ProxyType = "proxy.type";

    /// <summary><see cref="ProxyEndpoint.Host"/> of the drive's own proxy.</summary>
    public const string ProxyHost = "proxy.host";

    /// <summary><see cref="ProxyEndpoint.Port"/> of the drive's own proxy.</summary>
    public const string ProxyPort = "proxy.port";

    /// <summary><see cref="ProxyEndpoint.UserName"/> of the drive's own proxy.</summary>
    public const string ProxyUser = "proxy.user";

    /// <summary><see cref="ProxyEndpoint.KeyFilePath"/> of the drive's own proxy.</summary>
    public const string ProxyKeyFile = "proxy.keyFile";

    /// <summary><see cref="DriveNetworkOptions.AddressFailover"/>.</summary>
    public const string AddressFailover = "addressFailover";

    /// <summary><see cref="DriveAdvancedOptions.CapacityGigabytes"/>.</summary>
    public const string Capacity = "adv.capacityGb";

    /// <summary><see cref="DriveBandwidthOptions.LimitDownload"/>.</summary>
    public const string DownloadLimitOn = "adv.downLimitOn";

    /// <summary><see cref="DriveBandwidthOptions.DownloadMegabytesPerSecond"/>.</summary>
    public const string DownloadLimit = "adv.downLimitMBps";

    /// <summary><see cref="DriveBandwidthOptions.LimitUpload"/>.</summary>
    public const string UploadLimitOn = "adv.upLimitOn";

    /// <summary><see cref="DriveBandwidthOptions.UploadMegabytesPerSecond"/>.</summary>
    public const string UploadLimit = "adv.upLimitMBps";

    /// <summary><see cref="DriveAdvancedOptions.AllowPreviews"/>.</summary>
    public const string Preview = "adv.preview";

    /// <summary><see cref="DriveAdvancedOptions.InstantFileProperties"/>.</summary>
    public const string InstantProperties = "adv.instantProps";

    /// <summary><see cref="DriveAdvancedOptions.AsynchronousRefresh"/>.</summary>
    public const string AsyncRefresh = "adv.asyncRefresh";

    /// <summary><see cref="DriveAdvancedOptions.RefreshIntervalSeconds"/>.</summary>
    public const string RefreshInterval = "adv.refreshInterval";

    /// <summary><see cref="DriveAdvancedOptions.KeepModifiedTime"/>.</summary>
    public const string KeepModified = "adv.keepModified";

    /// <summary><see cref="DriveAdvancedOptions.MonitorProcessAccess"/>.</summary>
    public const string ProcessMonitor = "adv.processMonitor";

    /// <summary><see cref="DriveAdvancedOptions.QuickOperations"/>.</summary>
    public const string QuickOps = "adv.quickOps";

    /// <summary><see cref="DriveAdvancedOptions.QuickOperationConflict"/>.</summary>
    public const string QuickOpsConflict = "adv.quickOpsConflict";

    /// <summary><see cref="DriveAdvancedOptions.DeletePolicy"/>.</summary>
    public const string DeletePolicy = "adv.deletePolicy";

    /// <summary><see cref="DriveAdvancedOptions.UploadMode"/>.</summary>
    public const string UploadMode = "adv.uploadMode";

    /// <summary><see cref="DriveAdvancedOptions.Icon"/>.</summary>
    public const string Icon = "adv.icon";

    /// <summary><see cref="DriveAdvancedOptions.ProcessAccess"/>.</summary>
    public const string ProcessAccess = "adv.processAccess";

    /// <summary><see cref="DriveAdvancedOptions.Tuning"/> as a whole, and the prefix of its members' identifiers.</summary>
    public const string Tuning = "tuning";

    /// <summary><see cref="DriveEngineTuning.DeferredUploadDelayMilliseconds"/>.</summary>
    public const string TuningDeferredUploadDelay = "tuning.deferredUploadDelayMs";

    /// <summary><see cref="DriveEngineTuning.IdleListingThresholdSeconds"/>.</summary>
    public const string TuningIdleListingThreshold = "tuning.idleListingThresholdSec";

    /// <summary><see cref="DriveEngineTuning.InstantPropertiesMinIntervalMilliseconds"/>.</summary>
    public const string TuningInstantPropertiesInterval = "tuning.instantPropsMinIntervalMs";

    /// <summary><see cref="DriveEngineTuning.MaxCacheBytes"/>.</summary>
    public const string TuningMaxCacheBytes = "tuning.maxCacheBytes";

    /// <summary><see cref="DriveEngineTuning.RetainedCacheLifetimeSeconds"/>.</summary>
    public const string TuningRetainedCacheLifetime = "tuning.retainedCacheLifetimeSec";

    /// <summary><see cref="DriveEngineTuning.RefreshQueueLimit"/>.</summary>
    public const string TuningRefreshQueueLimit = "tuning.refreshQueueLimit";

    /// <summary><see cref="DriveEngineTuning.ListingLifetimeSeconds"/>.</summary>
    public const string TuningListingLifetime = "tuning.listingLifetimeSec";

    /// <summary><see cref="DriveEngineTuning.MinChangePollIntervalSeconds"/> and <see cref="DriveEngineTuning.MaxChangePollIntervalSeconds"/>.</summary>
    public const string TuningChangePollInterval = "tuning.changePollIntervalSec";

    /// <summary><see cref="DriveEngineTuning.PersistMetadata"/>.</summary>
    public const string TuningPersistMetadata = "tuning.persistMetadata";

    /// <summary><see cref="DriveDefinition.Settings"/> as a whole.</summary>
    public const string Settings = "settings";

    /// <summary>Prefix of the identifier of one provider setting; see <see cref="Setting"/>.</summary>
    public const string SettingPrefix = "settings.";

    /// <summary>The identifier of one provider setting: <see cref="SettingPrefix"/> + the field key.</summary>
    /// <param name="fieldKey">The provider field's key (<see cref="ProviderField.Key"/>).</param>
    /// <returns>For example <c>settings.host</c>.</returns>
    public static string Setting(string fieldKey) => SettingPrefix + fieldKey;
}
