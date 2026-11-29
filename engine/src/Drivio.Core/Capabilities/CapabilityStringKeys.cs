using Drivio.Core.Providers;

namespace Drivio.Core.Capabilities;

/// <summary>
/// Every string key the capability contracts refer to: one message per <see cref="CapabilityReason"/>, shown
/// as the tool-tip of a disabled control and as the text of the "option unavailable on this system"
/// indicator of a drive row.
/// </summary>
/// <remarks>
/// Keys follow the convention of <see cref="ProviderStringKeys"/>: dot-separated lower-case words of
/// letters and digits. The messages state technical facts and, where there is one, what the user can do
/// about it (install the driver, restart Windows, install the service component).
/// </remarks>
public static class CapabilityStringKeys
{
    /// <summary>Every key introduced by the capability contracts, distinct, in ordinal order.</summary>
    public static IReadOnlyList<string> All { get; } = Array.AsReadOnly(Reasons.All.Order(StringComparer.Ordinal).ToArray());

    /// <summary>The message key of a reason.</summary>
    /// <param name="reason">The reason.</param>
    /// <returns>A key of <see cref="Reasons"/>; <see cref="Reasons.Unknown"/> for <see cref="CapabilityReason.None"/> and undefined values.</returns>
    public static string Reason(CapabilityReason reason) => reason switch
    {
        CapabilityReason.DriverNotInstalled => Reasons.DriverNotInstalled,
        CapabilityReason.DriverVersionUnsupported => Reasons.DriverVersionUnsupported,
        CapabilityReason.DriverRebootRequired => Reasons.DriverRebootRequired,
        CapabilityReason.DriverUnusable => Reasons.DriverUnusable,
        CapabilityReason.RequiresService => Reasons.RequiresService,
        CapabilityReason.RequiresElevation => Reasons.RequiresElevation,
        CapabilityReason.NotSupportedByWindows => Reasons.NotSupportedByWindows,
        CapabilityReason.NotImplemented => Reasons.NotImplemented,
        CapabilityReason.RequiresShellExtension => Reasons.RequiresShellExtension,
        CapabilityReason.FileEncryptionUnavailable => Reasons.FileEncryptionUnavailable,
        CapabilityReason.StorageUnknown => Reasons.StorageUnknown,
        CapabilityReason.StorageRetired => Reasons.StorageRetired,
        CapabilityReason.StorageNotImplemented => Reasons.StorageNotImplemented,
        CapabilityReason.StorageReadOnly => Reasons.StorageReadOnly,
        CapabilityReason.StorageLacksFeature => Reasons.StorageLacksFeature,
        CapabilityReason.NotApplicableToStorage => Reasons.NotApplicableToStorage,
        CapabilityReason.StorageReportsCapacity => Reasons.StorageReportsCapacity,
        CapabilityReason.RequiresPublicScope => Reasons.RequiresPublicScope,
        CapabilityReason.RequiresLocalDisk => Reasons.RequiresLocalDisk,
        CapabilityReason.ProxyNotConfigured => Reasons.ProxyNotConfigured,
        CapabilityReason.QuickOperationsDisabled => Reasons.QuickOperationsDisabled,
        CapabilityReason.BootConnectionsDisabled => Reasons.BootConnectionsDisabled,
        CapabilityReason.DisabledByPolicy => Reasons.DisabledByPolicy,
        _ => Reasons.Unknown,
    };

    /// <summary>The reason messages.</summary>
    public static class Reasons
    {
        /// <summary>Not available; the cause is not known.</summary>
        public const string Unknown = "capability.reason.unknown";

        /// <summary>The file-system driver is not installed.</summary>
        public const string DriverNotInstalled = "capability.reason.driver.not.installed";

        /// <summary>The installed file-system driver is too old.</summary>
        public const string DriverVersionUnsupported = "capability.reason.driver.version.unsupported";

        /// <summary>Windows must be restarted before the file-system driver works.</summary>
        public const string DriverRebootRequired = "capability.reason.driver.reboot.required";

        /// <summary>The file-system driver cannot be loaded.</summary>
        public const string DriverUnusable = "capability.reason.driver.unusable";

        /// <summary>Needs the background service component.</summary>
        public const string RequiresService = "capability.reason.requires.service";

        /// <summary>Needs administrator rights.</summary>
        public const string RequiresElevation = "capability.reason.requires.elevation";

        /// <summary>Windows cannot do this on this computer.</summary>
        public const string NotSupportedByWindows = "capability.reason.not.supported.by.windows";

        /// <summary>Not part of this version of the application yet.</summary>
        public const string NotImplemented = "capability.reason.not.implemented";

        /// <summary>Needs the Explorer integration, which is not registered.</summary>
        public const string RequiresShellExtension = "capability.reason.requires.shell.extension";

        /// <summary>This edition of Windows cannot encrypt files.</summary>
        public const string FileEncryptionUnavailable = "capability.reason.file.encryption.unavailable";

        /// <summary>This version of the application does not know the storage type. Argument: the storage key.</summary>
        public const string StorageUnknown = "capability.reason.storage.unknown";

        /// <summary>The storage service no longer exists. Argument: the service name.</summary>
        public const string StorageRetired = "capability.reason.storage.retired";

        /// <summary>This version of the application cannot connect to this storage type yet. Argument: the name of the storage type.</summary>
        public const string StorageNotImplemented = "capability.reason.storage.not.implemented";

        /// <summary>The storage cannot be written to.</summary>
        public const string StorageReadOnly = "capability.reason.storage.read.only";

        /// <summary>The storage does not offer this.</summary>
        public const string StorageLacksFeature = "capability.reason.storage.lacks.feature";

        /// <summary>Does not apply to this storage type.</summary>
        public const string NotApplicableToStorage = "capability.reason.not.applicable.to.storage";

        /// <summary>The storage reports its own capacity.</summary>
        public const string StorageReportsCapacity = "capability.reason.storage.reports.capacity";

        /// <summary>Only possible for a public drive.</summary>
        public const string RequiresPublicScope = "capability.reason.requires.public.scope";

        /// <summary>Only possible for a drive shown as a local disk.</summary>
        public const string RequiresLocalDisk = "capability.reason.requires.local.disk";

        /// <summary>No proxy is configured in the settings.</summary>
        public const string ProxyNotConfigured = "capability.reason.proxy.not.configured";

        /// <summary>Quick copy, move and delete is switched off in the settings.</summary>
        public const string QuickOperationsDisabled = "capability.reason.quick.operations.disabled";

        /// <summary>Connecting drives when Windows starts is switched off in the settings.</summary>
        public const string BootConnectionsDisabled = "capability.reason.boot.connections.disabled";

        /// <summary>Fixed by the administrator of this computer.</summary>
        public const string DisabledByPolicy = "capability.reason.disabled.by.policy";

        internal static IReadOnlyList<string> All { get; } =
        [
            Unknown, DriverNotInstalled, DriverVersionUnsupported, DriverRebootRequired, DriverUnusable,
            RequiresService, RequiresElevation, NotSupportedByWindows, NotImplemented, RequiresShellExtension,
            FileEncryptionUnavailable, StorageUnknown, StorageRetired, StorageNotImplemented, StorageReadOnly,
            StorageLacksFeature, NotApplicableToStorage, StorageReportsCapacity, RequiresPublicScope,
            RequiresLocalDisk, ProxyNotConfigured, QuickOperationsDisabled, BootConnectionsDisabled,
            DisabledByPolicy,
        ];
    }
}
