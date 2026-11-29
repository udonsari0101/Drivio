using System.Text.Json.Serialization;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Core.Capabilities;

/// <summary>
/// The questions a capability profile answers. Each is a question about what is technically possible; the
/// summary of every member states which parts of a <see cref="CapabilityQuery"/> it looks at and which
/// reasons an unavailable answer can carry.
/// </summary>
/// <remarks>The numeric values are stable.</remarks>
[JsonConverter(typeof(JsonStringEnumConverter<AppFeature>))]
public enum AppFeature
{
    /// <summary>
    /// May a drive of this storage kind be used at all? Needs <see cref="CapabilityQuery.StorageKey"/>.
    /// Reasons: <see cref="CapabilityReason.StorageUnknown"/>, <see cref="CapabilityReason.StorageRetired"/>,
    /// <see cref="CapabilityReason.StorageNotImplemented"/>.
    /// </summary>
    UseStorage = 0,

    /// <summary>
    /// May a drive of this storage kind be written to? Needs the storage key; uses
    /// <see cref="CapabilityQuery.Provider"/> when given. Reasons: those of <see cref="UseStorage"/>, and
    /// <see cref="CapabilityReason.StorageReadOnly"/>. A drive without this capability is mounted
    /// write-protected.
    /// </summary>
    WriteStorage = 1,

    /// <summary>
    /// Can a drive appear as a local disk instead of a network drive? Available when at least one
    /// local-disk mount kind is. Reasons: the driver reasons, <see cref="CapabilityReason.RequiresService"/>,
    /// <see cref="CapabilityReason.RequiresElevation"/>, <see cref="CapabilityReason.NotSupportedByWindows"/>,
    /// <see cref="CapabilityReason.NotImplemented"/>.
    /// </summary>
    LocalDisk = 10,

    /// <summary>Can a drive be public (visible to all Windows accounts and services)? Available when at least one public mount kind is. Reasons as for <see cref="LocalDisk"/>.</summary>
    PublicScope = 11,

    /// <summary>Can a drive be mounted into a folder instead of on a letter? Available when at least one folder mount kind is. Reasons as for <see cref="LocalDisk"/>.</summary>
    FolderMount = 12,

    /// <summary>
    /// Can a drive be connected when Windows starts, before anybody signs in? Reasons: the driver reasons,
    /// <see cref="CapabilityReason.RequiresService"/>, and whatever makes <see cref="PublicScope"/>
    /// unavailable.
    /// </summary>
    ConnectAtBoot = 13,

    /// <summary>Can a public local disk be shared on the local network by the product? Reasons: the driver reasons, <see cref="CapabilityReason.RequiresService"/>, <see cref="CapabilityReason.NotImplemented"/>.</summary>
    LanShare = 14,

    /// <summary>Can the letter of a private drive also be made visible to programs running elevated? Reasons: <see cref="CapabilityReason.RequiresService"/>.</summary>
    ElevatedVisibility = 15,

    /// <summary>Can a per-drive icon and display label be registered with the file manager? Reasons: <see cref="CapabilityReason.NotImplemented"/>.</summary>
    DriveIcon = 16,

    /// <summary>
    /// Can files that are open for editing be locked in the storage? Uses the storage key and the provider
    /// information when given. Reasons: <see cref="CapabilityReason.NotImplemented"/>, those of
    /// <see cref="UseStorage"/>, <see cref="CapabilityReason.StorageLacksFeature"/>.
    /// </summary>
    FileLock = 20,

    /// <summary>Can download and upload speed be capped per drive? Reasons: <see cref="CapabilityReason.NotImplemented"/>.</summary>
    BandwidthLimit = 21,

    /// <summary>
    /// Can copy, move and delete inside a drive be handed to the storage through the Explorer integration?
    /// Uses the storage key when given. Reasons: <see cref="CapabilityReason.NotImplemented"/>,
    /// <see cref="CapabilityReason.RequiresShellExtension"/>, those of <see cref="WriteStorage"/>.
    /// </summary>
    QuickOperations = 22,

    /// <summary>Can the product record which program reads and writes which file (process monitor, R and W indicators)? Reasons: <see cref="CapabilityReason.NotImplemented"/>.</summary>
    ProcessMonitoring = 23,

    /// <summary>Can a drive be restricted to listed programs? Reasons: <see cref="CapabilityReason.NotImplemented"/>.</summary>
    ProcessAccessRestriction = 24,

    /// <summary>
    /// Can the modification time a program sets be stored in the storage? Uses the storage key and the
    /// provider information when given. Reasons: those of <see cref="WriteStorage"/>,
    /// <see cref="CapabilityReason.StorageLacksFeature"/>.
    /// </summary>
    KeepModifiedTime = 25,

    /// <summary>
    /// Does declaring a total capacity make sense for this storage? Reasons:
    /// <see cref="CapabilityReason.StorageReportsCapacity"/>. Forms hide the field for that reason rather
    /// than disable it.
    /// </summary>
    CapacityOverride = 26,

    /// <summary>Does this storage kind offer the refresh-interval list? Needs the storage key. Reasons: <see cref="CapabilityReason.StorageUnknown"/>, <see cref="CapabilityReason.NotApplicableToStorage"/>.</summary>
    RefreshInterval = 27,

    /// <summary>Does the storage have a trash that deletes can go to? Reasons: those of <see cref="UseStorage"/>, <see cref="CapabilityReason.StorageLacksFeature"/>.</summary>
    ProviderTrash = 28,

    /// <summary>Is the deferred upload mode available? Reasons: <see cref="CapabilityReason.NotImplemented"/>.</summary>
    DeferredUpload = 29,

    /// <summary>Is the persistent metadata database available? Reasons: <see cref="CapabilityReason.NotImplemented"/>.</summary>
    PersistentMetadata = 30,

    /// <summary>Can the cache folder be encrypted? Reasons: <see cref="CapabilityReason.NotImplemented"/>, <see cref="CapabilityReason.FileEncryptionUnavailable"/>.</summary>
    CacheEncryption = 31,

    /// <summary>Can the configuration be exported? Reasons: <see cref="CapabilityReason.NotImplemented"/>.</summary>
    Export = 40,

    /// <summary>Can a configuration be imported? Reasons: <see cref="CapabilityReason.NotImplemented"/>.</summary>
    Import = 41,

    /// <summary>Can the application be locked with a PIN? Reasons: <see cref="CapabilityReason.NotImplemented"/>.</summary>
    AppLock = 42,
}

/// <summary>What a capability question is asked about.</summary>
/// <param name="StorageKey">The catalogue key of the storage kind (<see cref="ProviderDescriptor.Key"/>); <see langword="null"/> for questions that are not about a storage, or to ask "for any storage".</param>
/// <param name="SubKind">The key of the account part (<see cref="ProviderSubKind.Key"/>); <see langword="null"/> when the kind has none or it does not matter. Present for completeness: no answer of the default profile depends on it.</param>
/// <param name="Provider">
/// What the connected provider reported (<see cref="IStorageProvider.Info"/>); <see langword="null"/> while
/// the drive is not connected, in which case the catalogue's typical capabilities of the storage kind are
/// used. The connected provider has the final word: a server may lack what its kind typically has.
/// </param>
public readonly record struct CapabilityQuery(string? StorageKey = null, string? SubKind = null, ProviderInfo? Provider = null);

/// <summary>The answer for one mount kind.</summary>
/// <param name="Kind">The combination of target, appearance and scope.</param>
/// <param name="Answer">Whether it can be mounted now.</param>
public sealed record MountKindAnswer(MountKind Kind, CapabilityAnswer Answer);

/// <summary>
/// The single source of "can this be done here?". It answers, from technical facts only, every question
/// about storages, mount kinds and optional features - so that no view model, validator or engine component
/// carries such logic of its own.
/// </summary>
/// <remarks>
/// <para>There is one local, constant profile: every feature is available to everyone unless it is
/// technically impossible on this machine, in this process or in this build. Nothing but those technical
/// facts ever decides an answer.</para>
/// <para>Implementations are immutable and thread-safe, perform no I/O and never throw for unknown keys or
/// undefined enumeration values (those are answered as unavailable). A profile reflects the
/// <see cref="Facts"/> it was built from; when the facts change (driver installed, service started) the
/// engine publishes new facts and consumers build a new profile.</para>
/// </remarks>
public interface ICapabilityProfile
{
    /// <summary>The facts every answer is derived from. Never <see langword="null"/>.</summary>
    MachineFacts Facts { get; }

    /// <summary>Answers one question.</summary>
    /// <param name="feature">The question.</param>
    /// <param name="query">What it is asked about; members a question does not need are ignored.</param>
    /// <returns>
    /// The answer. A question that needs a storage key and gets none is answered
    /// <see cref="CapabilityReason.StorageUnknown"/> for <see cref="AppFeature.UseStorage"/>,
    /// <see cref="AppFeature.WriteStorage"/> and <see cref="AppFeature.RefreshInterval"/>; the other
    /// storage-related questions then answer for "a storage that can do everything". An undefined
    /// <paramref name="feature"/> is answered <see cref="CapabilityReason.Unknown"/>.
    /// </returns>
    CapabilityAnswer Query(AppFeature feature, CapabilityQuery query = default);

    /// <summary>Tells whether one combination of mount target, appearance and scope can be mounted now.</summary>
    /// <remarks>
    /// Per-storage-kind administrator policy is applied by <see cref="Query"/> and by
    /// <see cref="Drives.DriveDefinitionNormalizer"/>, not here, because this question carries no storage
    /// context (<see cref="MountKind"/> has no storage key).
    /// </remarks>
    /// <param name="kind">The combination.</param>
    /// <returns>
    /// The answer. Reasons: the driver reasons, <see cref="CapabilityReason.RequiresService"/>,
    /// <see cref="CapabilityReason.RequiresElevation"/>, <see cref="CapabilityReason.NotSupportedByWindows"/>,
    /// <see cref="CapabilityReason.NotImplemented"/>.
    /// </returns>
    CapabilityAnswer QueryMount(MountKind kind);
}

/// <summary>
/// Every answer that concerns one drive, gathered in one immutable value: what the drive form needs to
/// enable its controls and what the engine needs to decide how to honour a drive's options.
/// </summary>
public sealed record DriveCapabilities
{
    /// <summary>The storage kind the answers are for; <see langword="null"/> when they are for "any storage".</summary>
    public string? StorageKey { get; init; }

    /// <summary>The account part the answers are for; <see langword="null"/> when none.</summary>
    public string? SubKind { get; init; }

    /// <summary>
    /// The answer of every defined <see cref="AppFeature"/> for this drive. Never <see langword="null"/>;
    /// a feature missing from the dictionary counts as unavailable for an unknown reason.
    /// </summary>
    public required IReadOnlyDictionary<AppFeature, CapabilityAnswer> Features { get; init; }

    /// <summary>The answers for the eight mount kinds, in the order of <see cref="MountKind.All"/>. Never <see langword="null"/>.</summary>
    public required IReadOnlyList<MountKindAnswer> MountKinds { get; init; }

    /// <summary>The answer of one feature.</summary>
    /// <param name="feature">The feature.</param>
    /// <returns>The stored answer, or an unavailable answer with <see cref="CapabilityReason.Unknown"/> when none is stored.</returns>
    public CapabilityAnswer Get(AppFeature feature) =>
        Features.TryGetValue(feature, out CapabilityAnswer answer) ? answer : CapabilityAnswer.Unavailable(CapabilityReason.Unknown);

    /// <summary>The answer of one mount kind.</summary>
    /// <param name="kind">The kind.</param>
    /// <returns>The stored answer, or an unavailable answer with <see cref="CapabilityReason.Unknown"/> when none is stored.</returns>
    public CapabilityAnswer GetMount(MountKind kind)
    {
        foreach (MountKindAnswer entry in MountKinds)
        {
            if (entry.Kind == kind)
            {
                return entry.Answer;
            }
        }

        return CapabilityAnswer.Unavailable(CapabilityReason.Unknown);
    }

    /// <summary>May the drive be used at all (<see cref="AppFeature.UseStorage"/>).</summary>
    [JsonIgnore]
    public CapabilityAnswer Use => Get(AppFeature.UseStorage);

    /// <summary>May the drive be written to (<see cref="AppFeature.WriteStorage"/>).</summary>
    [JsonIgnore]
    public CapabilityAnswer Write => Get(AppFeature.WriteStorage);

    /// <summary>Local-disk appearance (<see cref="AppFeature.LocalDisk"/>).</summary>
    [JsonIgnore]
    public CapabilityAnswer LocalDisk => Get(AppFeature.LocalDisk);

    /// <summary>Public scope (<see cref="AppFeature.PublicScope"/>).</summary>
    [JsonIgnore]
    public CapabilityAnswer PublicScope => Get(AppFeature.PublicScope);

    /// <summary>Mounting into a folder (<see cref="AppFeature.FolderMount"/>).</summary>
    [JsonIgnore]
    public CapabilityAnswer FolderMount => Get(AppFeature.FolderMount);

    /// <summary>Connecting before sign-in (<see cref="AppFeature.ConnectAtBoot"/>).</summary>
    [JsonIgnore]
    public CapabilityAnswer ConnectAtBoot => Get(AppFeature.ConnectAtBoot);

    /// <summary>File lock (<see cref="AppFeature.FileLock"/>).</summary>
    [JsonIgnore]
    public CapabilityAnswer FileLock => Get(AppFeature.FileLock);

    /// <summary>Speed caps (<see cref="AppFeature.BandwidthLimit"/>).</summary>
    [JsonIgnore]
    public CapabilityAnswer BandwidthLimit => Get(AppFeature.BandwidthLimit);

    /// <summary>Quick copy, move and delete (<see cref="AppFeature.QuickOperations"/>).</summary>
    [JsonIgnore]
    public CapabilityAnswer QuickOperations => Get(AppFeature.QuickOperations);

    /// <summary>Process monitoring (<see cref="AppFeature.ProcessMonitoring"/>).</summary>
    [JsonIgnore]
    public CapabilityAnswer ProcessMonitoring => Get(AppFeature.ProcessMonitoring);

    /// <summary>Keeping modification times (<see cref="AppFeature.KeepModifiedTime"/>).</summary>
    [JsonIgnore]
    public CapabilityAnswer KeepModifiedTime => Get(AppFeature.KeepModifiedTime);

    /// <summary>Declaring a capacity (<see cref="AppFeature.CapacityOverride"/>).</summary>
    [JsonIgnore]
    public CapabilityAnswer CapacityOverride => Get(AppFeature.CapacityOverride);

    /// <summary>The refresh-interval list (<see cref="AppFeature.RefreshInterval"/>).</summary>
    [JsonIgnore]
    public CapabilityAnswer RefreshInterval => Get(AppFeature.RefreshInterval);
}

/// <summary>Typed convenience members over <see cref="ICapabilityProfile"/>.</summary>
public static class CapabilityProfileExtensions
{
    /// <summary>May a drive of this storage kind be used at all?</summary>
    /// <param name="profile">The profile; must not be <see langword="null"/>.</param>
    /// <param name="storageKey">The catalogue key.</param>
    /// <param name="subKind">The account part, when relevant.</param>
    /// <returns>The answer of <see cref="AppFeature.UseStorage"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="profile"/> is <see langword="null"/>.</exception>
    public static CapabilityAnswer CanUseStorage(this ICapabilityProfile profile, string? storageKey, string? subKind = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return profile.Query(AppFeature.UseStorage, new CapabilityQuery(storageKey, subKind));
    }

    /// <summary>May a drive of this storage kind be written to?</summary>
    /// <param name="profile">The profile; must not be <see langword="null"/>.</param>
    /// <param name="storageKey">The catalogue key.</param>
    /// <param name="subKind">The account part, when relevant.</param>
    /// <param name="provider">The connected provider's information, when connected.</param>
    /// <returns>The answer of <see cref="AppFeature.WriteStorage"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="profile"/> is <see langword="null"/>.</exception>
    public static CapabilityAnswer CanWriteStorage(
        this ICapabilityProfile profile, string? storageKey, string? subKind = null, ProviderInfo? provider = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return profile.Query(AppFeature.WriteStorage, new CapabilityQuery(storageKey, subKind, provider));
    }

    /// <summary>Answers a feature question for one storage kind.</summary>
    /// <param name="profile">The profile; must not be <see langword="null"/>.</param>
    /// <param name="feature">The question.</param>
    /// <param name="storageKey">The catalogue key; <see langword="null"/> for "any storage".</param>
    /// <param name="provider">The connected provider's information, when connected.</param>
    /// <returns>The answer.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="profile"/> is <see langword="null"/>.</exception>
    public static CapabilityAnswer Can(
        this ICapabilityProfile profile, AppFeature feature, string? storageKey = null, ProviderInfo? provider = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return profile.Query(feature, new CapabilityQuery(storageKey, null, provider));
    }

    /// <summary>The answers for all eight mount kinds, in the order of <see cref="MountKind.All"/>.</summary>
    /// <param name="profile">The profile; must not be <see langword="null"/>.</param>
    /// <returns>Eight entries.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="profile"/> is <see langword="null"/>.</exception>
    public static IReadOnlyList<MountKindAnswer> GetMountKinds(this ICapabilityProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var result = new MountKindAnswer[MountKind.All.Count];
        for (int i = 0; i < result.Length; i++)
        {
            result[i] = new MountKindAnswer(MountKind.All[i], profile.QueryMount(MountKind.All[i]));
        }

        return result;
    }

    /// <summary>Gathers every answer that concerns one drive.</summary>
    /// <param name="profile">The profile; must not be <see langword="null"/>.</param>
    /// <param name="storageKey">The drive's storage kind; <see langword="null"/> for "any storage".</param>
    /// <param name="subKind">The drive's account part, when it has one.</param>
    /// <param name="provider">The connected provider's information, when connected.</param>
    /// <returns>The answers of every defined <see cref="AppFeature"/> and of the eight mount kinds.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="profile"/> is <see langword="null"/>.</exception>
    public static DriveCapabilities GetDriveCapabilities(
        this ICapabilityProfile profile, string? storageKey, string? subKind = null, ProviderInfo? provider = null)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var query = new CapabilityQuery(storageKey, subKind, provider);
        var features = new Dictionary<AppFeature, CapabilityAnswer>();
        foreach (AppFeature feature in Enum.GetValues<AppFeature>())
        {
            features[feature] = profile.Query(feature, query);
        }

        return new DriveCapabilities
        {
            StorageKey = storageKey,
            SubKind = subKind,
            Features = features,
            MountKinds = profile.GetMountKinds(),
        };
    }
}
