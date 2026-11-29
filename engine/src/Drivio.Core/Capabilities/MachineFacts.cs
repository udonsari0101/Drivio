using System.Text.Json.Serialization;
using Drivio.Core.FileSystem;
using Drivio.Core.Policy;
using Drivio.Core.Providers;

namespace Drivio.Core.Capabilities;

/// <summary>
/// The optional parts of the engine that a build contains. Lets the capability profile answer honestly
/// while features arrive release by release: what is not in the build is reported as
/// <see cref="CapabilityReason.NotImplemented"/> instead of being offered and failing.
/// </summary>
[Flags]
[JsonConverter(typeof(JsonStringEnumConverter<EngineFeatures>))]
public enum EngineFeatures
{
    /// <summary>None of the optional parts.</summary>
    None = 0,

    /// <summary>Per-drive download and upload speed caps.</summary>
    BandwidthLimits = 1 << 0,

    /// <summary>Recording which program reads and writes which file, and the process monitor feed.</summary>
    ProcessMonitoring = 1 << 1,

    /// <summary>Taking storage-side locks for files that are open for editing.</summary>
    FileLock = 1 << 2,

    /// <summary>Server-side copy, move and delete on behalf of the Explorer integration.</summary>
    QuickOperations = 1 << 3,

    /// <summary>Per-drive allow and deny lists of programs with the ask-and-grant flow.</summary>
    ProcessAccessRestriction = 1 << 4,

    /// <summary>A metadata database that survives restarts.</summary>
    PersistentMetadata = 1 << 5,

    /// <summary>Deferred upload mode (the program's close returns before the upload).</summary>
    DeferredUpload = 1 << 6,

    /// <summary>Export and import of the configuration.</summary>
    ConfigurationExchange = 1 << 7,

    /// <summary>Encrypting the cache folder with the file-encryption facility of Windows.</summary>
    CacheEncryption = 1 << 8,

    /// <summary>The application lock.</summary>
    AppLock = 1 << 9,

    /// <summary>Every optional part.</summary>
    All = BandwidthLimits | ProcessMonitoring | FileLock | QuickOperations | ProcessAccessRestriction
        | PersistentMetadata | DeferredUpload | ConfigurationExchange | CacheEncryption | AppLock,
}

/// <summary>
/// The technical facts about this machine, this process and this build from which every capability answer
/// is derived. Gathered by the engine (driver probe, service probe, registered provider factories) and
/// handed to the user interface, which builds the same <see cref="CapabilityProfile"/> from it.
/// </summary>
/// <remarks>
/// Immutable data without behaviour that touches the system. The default value describes a machine about
/// which nothing is known: no driver, no service, no providers - every mount and every storage is then
/// unavailable, which is the safe answer while the engine has not reported yet. Every member is a
/// technical fact; nothing here describes the user. One member, <see cref="Policy"/>, is a machine-level fact
/// set by an administrator of this computer rather than probed from the system.
/// </remarks>
public sealed record MachineFacts
{
    /// <summary>The state of the file-system driver. Default <see cref="DriverState.NotInstalled"/>.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<DriverState>))]
    public DriverState Driver { get; init; } = DriverState.NotInstalled;

    /// <summary>The installed driver's version; <see langword="null"/> when none was found.</summary>
    public Version? DriverVersion { get; init; }

    /// <summary>
    /// True when the optional background service component is installed and answering. It hosts public
    /// drives, connects drives before anybody signs in, shares local disks on the network and defines
    /// drive letters for elevated programs.
    /// </summary>
    public bool ServiceAvailable { get; init; }

    /// <summary>True when the engine process itself runs with administrator rights.</summary>
    public bool IsElevated { get; init; }

    /// <summary>True when the Explorer integration is registered for the current user.</summary>
    public bool ShellExtensionRegistered { get; init; }

    /// <summary>True when this edition of Windows can encrypt files of the cache disk.</summary>
    public bool FileEncryptionAvailable { get; init; }

    /// <summary>
    /// The provider families (<see cref="ProviderFamilies"/>) for which this build has a registered
    /// factory (<see cref="IProviderRegistry.Families"/>). Never <see langword="null"/>; compared
    /// ordinally; order and duplicates are irrelevant. Informational: whether a storage kind can be used is
    /// decided by <see cref="ImplementedStorageKeys"/>, because a factory may serve only some kinds of its
    /// family.
    /// </summary>
    public IReadOnlyList<string> ImplementedFamilies { get; init; } = [];

    /// <summary>
    /// The storage kinds (<see cref="ProviderDescriptor.Key"/>) that can be connected in this build: the
    /// kinds the registered factories serve (<see cref="IProviderRegistry.StorageKeys"/>). Never
    /// <see langword="null"/>; compared ordinally; order and duplicates are irrelevant. This is what the
    /// gallery, the drive list and the capability profile use to tell "exists in the catalogue" from
    /// "works here".
    /// </summary>
    public IReadOnlyList<string> ImplementedStorageKeys { get; init; } = [];

    /// <summary>The optional engine parts this build contains. Default <see cref="EngineFeatures.None"/>.</summary>
    public EngineFeatures Features { get; init; }

    /// <summary>
    /// The mounter's own statement of what it can mount in this process, when the engine obtained one
    /// (<see cref="IVolumeMounter.GetCapabilitiesAsync"/>); <see langword="null"/> when not. When present
    /// it decides the mount questions; when absent they are answered from <see cref="Driver"/>,
    /// <see cref="ServiceAvailable"/> and <see cref="IsElevated"/> by the rules documented on
    /// <see cref="CapabilityProfile.QueryMount"/>.
    /// </summary>
    public MounterCapabilities? Mounter { get; init; }

    /// <summary>
    /// The machine policy an administrator set on this computer (<see cref="MachinePolicy"/>);
    /// <see langword="null"/> (the default) when there is none, which reproduces the product's behaviour
    /// without any policy. A policy can only subtract: it hides surfaces and turns a technically-available
    /// capability into <see cref="CapabilityReason.DisabledByPolicy"/>, never the reverse (see
    /// <see cref="CapabilityProfile"/>). <see cref="Unknown"/> keeps this <see langword="null"/>, the safe
    /// pre-report state.
    /// </summary>
    public MachinePolicy? Policy { get; init; }

    /// <summary>When the facts were gathered (UTC); <see langword="null"/> for facts that were never gathered.</summary>
    public DateTimeOffset? GatheredUtc { get; init; }

    /// <summary>The facts of a machine about which nothing is known.</summary>
    public static MachineFacts Unknown { get; } = new();

    /// <summary>Tells whether a provider family has a factory in this build.</summary>
    /// <param name="family">A key of <see cref="ProviderFamilies"/>; <see langword="null"/> gives <see langword="false"/>.</param>
    /// <returns><see langword="true"/> when <see cref="ImplementedFamilies"/> contains the key (ordinal).</returns>
    public bool IsFamilyImplemented(string? family)
    {
        if (family is null)
        {
            return false;
        }

        foreach (string implemented in ImplementedFamilies)
        {
            if (string.Equals(implemented, family, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Tells whether a storage kind can be connected in this build.</summary>
    /// <param name="storageKey">A storage key; <see langword="null"/> gives <see langword="false"/>.</param>
    /// <returns><see langword="true"/> when <see cref="ImplementedStorageKeys"/> contains the key (ordinal).</returns>
    public bool IsStorageImplemented(string? storageKey)
    {
        if (storageKey is null)
        {
            return false;
        }

        foreach (string implemented in ImplementedStorageKeys)
        {
            if (string.Equals(implemented, storageKey, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Returns facts whose provider members are taken from a registry.</summary>
    /// <param name="registry">The registry of the process that hosts the engine; must not be <see langword="null"/>.</param>
    /// <returns>A copy of these facts with <see cref="ImplementedFamilies"/> and <see cref="ImplementedStorageKeys"/> replaced.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="registry"/> is <see langword="null"/>.</exception>
    public MachineFacts WithProviders(IProviderRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        return this with
        {
            ImplementedFamilies = registry.Families,
            ImplementedStorageKeys = registry.StorageKeys,
        };
    }

    /// <summary>Tells whether the build contains all of the given engine parts.</summary>
    /// <param name="features">The parts asked for.</param>
    /// <returns><see langword="true"/> when every flag of <paramref name="features"/> is set in <see cref="Features"/>.</returns>
    public bool Has(EngineFeatures features) => (Features & features) == features;

    /// <summary>Returns facts whose <see cref="Policy"/> is replaced.</summary>
    /// <param name="policy">The machine policy an administrator set, or <see langword="null"/> for none.</param>
    /// <returns>A copy of these facts with <see cref="Policy"/> replaced.</returns>
    public MachineFacts WithPolicy(MachinePolicy? policy) => this with { Policy = policy };

    /// <summary>
    /// Returns facts in which <see cref="Mounter"/>, <see cref="Driver"/> and <see cref="DriverVersion"/>
    /// are taken from a mounter's statement.
    /// </summary>
    /// <param name="mounter">The statement; must not be <see langword="null"/>.</param>
    /// <returns>A copy of these facts with the three members replaced.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="mounter"/> is <see langword="null"/>.</exception>
    public MachineFacts WithMounter(MounterCapabilities mounter)
    {
        ArgumentNullException.ThrowIfNull(mounter);
        return this with
        {
            Mounter = mounter,
            Driver = mounter.Driver.State,
            DriverVersion = mounter.Driver.InstalledVersion,
        };
    }
}
