using System.Text.Json.Serialization;

namespace Drivio.Core.FileSystem;

/// <summary>
/// The application-wide cache settings, as the settings page edits them. Immutable. A new
/// <see cref="RootDirectory"/> or a change of <see cref="EncryptContent"/> means reconnecting the drives;
/// the other values are applied to running volumes (<see cref="IVolumeMonitor.TryUpdateOptions"/>).
/// </summary>
/// <remarks>
/// The cache is where every read and every write passes through: downloaded content is kept here for
/// <see cref="ReadLifetime"/>, changed files are staged here until they are uploaded, and uploaded files
/// stay for <see cref="WriteLifetime"/>. A transfer needs free space of up to the size of the file. Each
/// drive owns one sub-folder (<see cref="GetDriveDirectory"/>); the layout below that is private to the
/// cache implementation.
/// </remarks>
public sealed record CacheSettings
{
    /// <summary>
    /// Absolute path of the cache root on a local disk. The default location is the <c>Cache</c> folder
    /// under the application's per-user data root; the engine fills it in.
    /// </summary>
    public required string RootDirectory { get; init; }

    /// <summary>
    /// "Read cache lifetime": how long downloaded content is kept after the file was last closed.
    /// <see cref="TimeSpan.Zero"/> keeps it only while the file is open. Default
    /// <see cref="EngineLimits.DefaultReadCacheLifetimeSeconds"/> (30 minutes). Not negative. The settings
    /// page offers <see cref="EngineLimits.CacheLifetimeChoicesSeconds"/>.
    /// </summary>
    public TimeSpan ReadLifetime { get; init; } = TimeSpan.FromSeconds(EngineLimits.DefaultReadCacheLifetimeSeconds);

    /// <summary>
    /// "Write cache lifetime": how long the local copy of an uploaded file is kept after its upload.
    /// Default <see cref="EngineLimits.DefaultWriteCacheLifetimeSeconds"/> (30 seconds). Not negative.
    /// </summary>
    public TimeSpan WriteLifetime { get; init; } = TimeSpan.FromSeconds(EngineLimits.DefaultWriteCacheLifetimeSeconds);

    /// <summary>
    /// When true, the cache folders and retained files are encrypted at rest with Windows EFS
    /// (see <see cref="VolumeCacheOptions.EncryptContent"/>). The volume fails to connect if encryption
    /// cannot be applied. The cache root is always restricted to the owning Windows user. Default false.
    /// </summary>
    public bool EncryptContent { get; init; }

    /// <summary>
    /// Optional upper bound per drive for cached content in bytes; <see langword="null"/> (the default)
    /// means only the lifetimes limit the cache. Positive when given.
    /// </summary>
    public long? MaxBytesPerDrive { get; init; }

    /// <summary>
    /// When true, cached content survives disconnects and restarts (see
    /// <see cref="VolumeCacheOptions.RetainAcrossSessions"/>). Default false.
    /// </summary>
    public bool RetainAcrossSessions { get; init; }

    /// <summary>Lifetime of retained content. Default 7 days. Not negative.</summary>
    public TimeSpan RetainedLifetime { get; init; } = TimeSpan.FromDays(7);

    /// <summary>
    /// Free space on the cache disk that the cache never uses. Default
    /// <see cref="EngineLimits.DefaultMinFreeCacheDiskSpaceBytes"/>. Not negative.
    /// </summary>
    public long MinFreeDiskSpaceBytes { get; init; } = EngineLimits.DefaultMinFreeCacheDiskSpaceBytes;

    /// <summary>
    /// Free space below which <see cref="EngineNotificationKind.CacheDiskNearlyFull"/> is raised. Default
    /// <see cref="EngineLimits.DefaultLowCacheDiskSpaceWarningBytes"/>. Not negative; 0 disables the warning.
    /// </summary>
    public long LowDiskSpaceWarningBytes { get; init; } = EngineLimits.DefaultLowCacheDiskSpaceWarningBytes;

    /// <summary>
    /// Returns the folder that belongs to one drive: the root joined with the drive id in its 36-character
    /// lower-case hyphenated form. Pure; nothing is created.
    /// </summary>
    /// <param name="driveId">The drive.</param>
    /// <returns>An absolute path without trailing separator.</returns>
    public string GetDriveDirectory(Guid driveId) => Path.Combine(RootDirectory, driveId.ToString("D"));

    /// <summary>Builds the per-drive cache options from these settings.</summary>
    /// <param name="driveId">The drive.</param>
    /// <returns>Options whose <see cref="VolumeCacheOptions.Directory"/> is <see cref="GetDriveDirectory"/> and whose other members copy these settings.</returns>
    public VolumeCacheOptions ForDrive(Guid driveId) => new()
    {
        Directory = GetDriveDirectory(driveId),
        ReadLifetime = ReadLifetime,
        WriteLifetime = WriteLifetime,
        RetainAcrossSessions = RetainAcrossSessions,
        RetainedLifetime = RetainedLifetime,
        MaxBytes = MaxBytesPerDrive,
        EncryptContent = EncryptContent,
        MinFreeDiskSpaceBytes = MinFreeDiskSpaceBytes,
        LowDiskSpaceWarningBytes = LowDiskSpaceWarningBytes,
    };
}

/// <summary>
/// The names of the four areas inside a drive's cache folder (<see cref="CacheSettings.GetDriveDirectory"/>).
/// Fixed, so that every component and every diagnostic tool finds the same thing in the same place; what
/// is stored inside each area is private to the cache implementation. The drive folder itself is marked
/// "not content indexed".
/// </summary>
public static class CacheLayout
{
    /// <summary>Downloaded content, and uploaded content during its write lifetime: droppable at any time.</summary>
    public const string ContentFolderName = "blocks";

    /// <summary>Changes that are not uploaded yet, with the upload journal: never dropped by maintenance.</summary>
    public const string StagingFolderName = "staging";

    /// <summary>Files kept only locally (see <see cref="NodeFlags.LocalOnly"/>).</summary>
    public const string LocalFolderName = "local";

    /// <summary>The cache index and the replaceable metadata checkpoint.</summary>
    public const string IndexFolderName = "index";

    /// <summary>The single replaceable metadata checkpoint within the index area.</summary>
    public const string MetadataSnapshotFileName = "metadata.snapshot.json";
}

/// <summary>The cache usage of one drive.</summary>
public sealed record DriveCacheUsage
{
    /// <summary>The drive.</summary>
    public required Guid DriveId { get; init; }

    /// <summary>The drive's cache folder.</summary>
    public required string Directory { get; init; }

    /// <summary>True while the drive is connected (its cache is in use and only unused entries can be deleted).</summary>
    public bool IsConnected { get; init; }

    /// <summary>Bytes of downloaded and already-uploaded content that could be dropped at any time.</summary>
    public long CachedBytes { get; init; }

    /// <summary>Number of cached files behind <see cref="CachedBytes"/>.</summary>
    public int CachedFiles { get; init; }

    /// <summary>Bytes of staged changes that are not uploaded yet; never dropped by cache maintenance.</summary>
    public long PendingBytes { get; init; }

    /// <summary>Number of files behind <see cref="PendingBytes"/>.</summary>
    public int PendingFiles { get; init; }

    /// <summary>Bytes of files kept only locally (see <see cref="NodeFlags.LocalOnly"/>) and of metadata checkpoints.</summary>
    public long OtherBytes { get; init; }

    /// <summary>Everything the drive's folder holds: the sum of the three byte counts.</summary>
    [JsonIgnore]
    public long TotalBytes => CachedBytes + PendingBytes + OtherBytes;
}

/// <summary>What the cache holds and how much room is left; the data of the cache section of the settings page.</summary>
public sealed record CacheStatistics
{
    /// <summary>The cache root.</summary>
    public required string RootDirectory { get; init; }

    /// <summary>When the figures were gathered.</summary>
    public required DateTimeOffset Timestamp { get; init; }

    /// <summary>One entry per drive folder found under the root, including folders of drives that are not connected. Never <see langword="null"/>.</summary>
    public IReadOnlyList<DriveCacheUsage> Drives { get; init; } = [];

    /// <summary>Free bytes on the disk that holds the cache root; <see langword="null"/> when it could not be determined.</summary>
    public long? DiskFreeBytes { get; init; }

    /// <summary>Total size of that disk in bytes; <see langword="null"/> when it could not be determined.</summary>
    public long? DiskTotalBytes { get; init; }

    /// <summary>The sum of <see cref="DriveCacheUsage.TotalBytes"/> over all drives.</summary>
    [JsonIgnore]
    public long TotalBytes
    {
        get
        {
            long total = 0;
            foreach (DriveCacheUsage drive in Drives)
                total += drive.TotalBytes;
            return total;
        }
    }
}

/// <summary>One cached file, for the list from which the user can delete entries.</summary>
public sealed record CachedFileInfo
{
    /// <summary>Identifies the entry within its drive's cache; opaque text, stable while the entry exists.</summary>
    public required string CacheKey { get; init; }

    /// <summary>The drive.</summary>
    public required Guid DriveId { get; init; }

    /// <summary>The seam path the file had when it was last used.</summary>
    public required string Path { get; init; }

    /// <summary>The size of the remote file the entry belongs to, in bytes.</summary>
    public long FileSize { get; init; }

    /// <summary>Bytes of it that are actually present locally.</summary>
    public long CachedBytes { get; init; }

    /// <summary>The remote file's last-write time as recorded with the entry.</summary>
    public DateTimeOffset RemoteWriteTime { get; init; }

    /// <summary>When the file was last closed; the moment its lifetime counts from.</summary>
    public DateTimeOffset LastClosedAt { get; init; }

    /// <summary>True while a handle is open on the file; such an entry cannot be deleted.</summary>
    public bool IsInUse { get; init; }

    /// <summary>True when the entry holds changes that are not uploaded; such an entry is never deleted by cache maintenance.</summary>
    public bool HasPendingChanges { get; init; }
}

/// <summary>Which cache entries a delete request covers.</summary>
public enum CacheDeleteScope
{
    /// <summary>Every entry that is neither in use nor pending.</summary>
    All = 0,

    /// <summary>The entries named in <see cref="CacheDeleteRequest.CacheKeys"/>.</summary>
    Selected = 1,

    /// <summary>The entries last closed before <see cref="CacheDeleteRequest.OlderThan"/>.</summary>
    OlderThan = 2,
}

/// <summary>A request to delete cached content.</summary>
public sealed record CacheDeleteRequest
{
    /// <summary>Which entries.</summary>
    public required CacheDeleteScope Scope { get; init; }

    /// <summary>Limit the request to one drive; <see langword="null"/> means all drives. Required for <see cref="CacheDeleteScope.Selected"/>.</summary>
    public Guid? DriveId { get; init; }

    /// <summary>The entries for <see cref="CacheDeleteScope.Selected"/>; ignored otherwise. Never <see langword="null"/>.</summary>
    public IReadOnlyList<string> CacheKeys { get; init; } = [];

    /// <summary>The cut-off for <see cref="CacheDeleteScope.OlderThan"/>; ignored otherwise.</summary>
    public DateTimeOffset? OlderThan { get; init; }
}

/// <summary>What a cache delete did.</summary>
public sealed record CacheDeleteResult
{
    /// <summary>Entries removed.</summary>
    public int DeletedFiles { get; init; }

    /// <summary>Bytes freed.</summary>
    public long FreedBytes { get; init; }

    /// <summary>Entries covered by the request but left alone because they are open or hold unsent changes.</summary>
    public int SkippedFiles { get; init; }

    /// <summary>Entries that could not be removed because of an error.</summary>
    public int FailedFiles { get; init; }
}

/// <summary>
/// The operations other layers perform on the cache: showing usage, listing entries and deleting them.
/// Implemented by the engine's cache component; called on behalf of the settings page and the tools flyout.
/// </summary>
/// <remarks>
/// All members are thread-safe and may be called while drives are connected. They never touch entries that
/// are in use or that hold unsent changes. Failures of single entries are counted, not thrown; the members
/// throw only for <see langword="null"/> arguments and for cancellation
/// (<see cref="OperationCanceledException"/>).
/// </remarks>
public interface ICacheMaintenance
{
    /// <summary>The settings currently in force.</summary>
    CacheSettings Settings { get; }

    /// <summary>Gathers usage figures for every drive folder under the cache root.</summary>
    /// <param name="cancellationToken">Cancels the scan.</param>
    /// <returns>The figures.</returns>
    ValueTask<CacheStatistics> GetStatisticsAsync(CancellationToken cancellationToken);

    /// <summary>Lists the cached files of one drive, most recently closed first.</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="cancellationToken">Cancels the listing.</param>
    /// <returns>The entries; empty when the drive has none or is unknown. Never <see langword="null"/>.</returns>
    ValueTask<IReadOnlyList<CachedFileInfo>> ListFilesAsync(Guid driveId, CancellationToken cancellationToken);

    /// <summary>Deletes cached content.</summary>
    /// <param name="request">What to delete; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the operation; entries already deleted stay deleted.</param>
    /// <returns>What was done.</returns>
    ValueTask<CacheDeleteResult> DeleteAsync(CacheDeleteRequest request, CancellationToken cancellationToken);
}
