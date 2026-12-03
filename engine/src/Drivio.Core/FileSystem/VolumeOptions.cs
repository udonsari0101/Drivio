namespace Drivio.Core.FileSystem;

/// <summary>What to do with a remote name that Windows cannot represent (see <see cref="WindowsNames"/>).</summary>
public enum IllegalNameHandling
{
    /// <summary>Show the item under its percent-encoded name (<see cref="WindowsNames.Encode"/>). The default.</summary>
    PercentEncode = 0,

    /// <summary>Leave the item out of the volume altogether.</summary>
    Hide = 1,
}

/// <summary>
/// What to do when two items of one folder end up with the same Windows name: storages that allow
/// duplicate names, names that differ only in letter case on a volume that ignores case, or an encoded
/// name that equals an existing one.
/// </summary>
public enum NameCollisionHandling
{
    /// <summary>
    /// Every item stays visible. Within a group of items with the same Windows name the first one (by the
    /// storage's own stable order: oldest creation, then lowest id) keeps the name; every further one gets
    /// a counter inserted before its extension: <c>" (2)"</c>, <c>" (3)"</c> ... for items whose remote
    /// names are identical (<see cref="WindowsNames.GetDuplicateName"/>), and <c>"~2"</c>, <c>"~3"</c> ...
    /// for items whose names differ only in letter case or only became equal through encoding
    /// (<see cref="WindowsNames.GetCaseCollisionName"/>). A counter that would itself collide is skipped.
    /// The assignment is stable while the set of colliding items does not change, and every shown name
    /// maps back to its item. The default.
    /// </summary>
    AppendCounter = 0,

    /// <summary>Only the first item is shown; the others are left out of the volume.</summary>
    ShowFirstOnly = 1,
}

/// <summary>How names are presented on the volume.</summary>
public sealed record NameOptions
{
    /// <summary>Handling of names Windows cannot represent. Default <see cref="IllegalNameHandling.PercentEncode"/>.</summary>
    public IllegalNameHandling IllegalNames { get; init; } = IllegalNameHandling.PercentEncode;

    /// <summary>Handling of colliding Windows names. Default <see cref="NameCollisionHandling.AppendCounter"/>.</summary>
    public NameCollisionHandling Collisions { get; init; } = NameCollisionHandling.AppendCounter;

    /// <summary>
    /// When true (the default), items whose name starts with a full stop (<see cref="WindowsNames.IsDotFile"/>)
    /// are reported with <see cref="NodeAttributes.Hidden"/>.
    /// </summary>
    public bool HideDotFiles { get; init; } = true;

    /// <summary>
    /// When true, names that differ only in letter case are different items and lookups match exactly;
    /// reflected in <see cref="VolumeFacts.CaseSensitiveSearch"/>. Default false.
    /// </summary>
    public bool CaseSensitive { get; init; }

    /// <summary>
    /// When true, symbolic links of the storage are exposed as reparse points
    /// (<see cref="VolumeFacts.ReparsePoints"/>). Default false: links are presented as the files or folders
    /// they point to, or left out when they cannot be resolved. Reserved; has no effect until a later
    /// revision implements it.
    /// </summary>
    public bool ExposeSymbolicLinks { get; init; }
}

/// <summary>Options that trade completeness of what the file manager shows against storage requests.</summary>
public sealed record PresentationOptions
{
    /// <summary>
    /// "File preview". When true (the default) files are presented normally and shells may open them to
    /// build thumbnails and previews. When false every file carries <see cref="NodeAttributes.Offline"/>:
    /// the file manager shows an overlay mark and does not open files on its own, which avoids downloads
    /// triggered merely by viewing a folder.
    /// </summary>
    public bool AllowPreviews { get; init; } = true;

    /// <summary>
    /// "Get file properties instantly". When true, a request for a file's information makes the volume ask
    /// the storage for the item's current size and times first (see <see cref="IVirtualFile.GetInfoAsync"/>),
    /// so that properties are exact at the cost of extra requests. Default false: the cached listing answers.
    /// </summary>
    public bool InstantFileProperties { get; init; }

    /// <summary>
    /// Shortest distance between two such checks of the same item. Default
    /// <see cref="EngineLimits.DefaultInstantPropertiesMinIntervalMilliseconds"/>. Not negative.
    /// </summary>
    public TimeSpan InstantFilePropertiesMinInterval { get; init; } =
        TimeSpan.FromMilliseconds(EngineLimits.DefaultInstantPropertiesMinIntervalMilliseconds);
}

/// <summary>When a folder listing that is older than its lifetime is refreshed.</summary>
public enum ListingRefreshMode
{
    /// <summary>
    /// The cached listing is returned at once and a refresh is queued; differences are reported afterwards
    /// as <see cref="VolumeChange"/>. A folder that was never listed is listed in the foreground. When a
    /// refresh fails the old listing is kept and the refresh retried. The default.
    /// </summary>
    Background = 0,

    /// <summary>The caller waits for the refreshed listing. Always current, slower folder views.</summary>
    Foreground = 1,
}

/// <summary>How the volume keeps and refreshes metadata (names, sizes, times, folder listings).</summary>
public sealed record MetadataOptions
{
    /// <summary>
    /// How long a folder listing is served without a refresh. Default
    /// <see cref="EngineLimits.DefaultListingLifetimeSeconds"/>. <see cref="TimeSpan.Zero"/> refreshes on
    /// every folder view.
    /// </summary>
    public TimeSpan ListingLifetime { get; init; } = TimeSpan.FromSeconds(EngineLimits.DefaultListingLifetimeSeconds);

    /// <summary>
    /// When true (the default), the lifetime of a folder's listing grows, up to
    /// <see cref="MaxListingLifetime"/>, while refreshes keep finding it unchanged, and falls back to
    /// <see cref="ListingLifetime"/> when a change is found.
    /// </summary>
    public bool AdaptiveListingLifetime { get; init; } = true;

    /// <summary>Upper bound for the adaptive lifetime. Default 5 minutes. Not below <see cref="ListingLifetime"/>.</summary>
    public TimeSpan MaxListingLifetime { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>How expired listings are refreshed. Default <see cref="ListingRefreshMode.Background"/>.</summary>
    public ListingRefreshMode ListingRefresh { get; init; } = ListingRefreshMode.Background;

    /// <summary>
    /// How long "this name does not exist" is remembered, so that repeated probes for the same missing name
    /// cost nothing. Default <see cref="EngineLimits.DefaultNegativeLookupLifetimeMilliseconds"/>.
    /// A local create, rename or a reported remote change ends the memory at once.
    /// </summary>
    public TimeSpan NegativeLookupLifetime { get; init; } =
        TimeSpan.FromMilliseconds(EngineLimits.DefaultNegativeLookupLifetimeMilliseconds);

    /// <summary>
    /// Items this volume keeps in memory before the least recently used folders (without open handles or
    /// unsent changes) are released. Positive. The engine sets it to the drive's share of the engine-wide
    /// budget: <see cref="EngineLimits.DefaultMaxCachedItems"/> divided by the number of connected drives,
    /// never below <see cref="EngineLimits.MinCachedItemsPerDrive"/>, and replaces it on running volumes
    /// when that number changes (<see cref="IVolumeMonitor.TryUpdateOptions"/>). The default of this
    /// member is the whole budget, which is right only for a single volume.
    /// </summary>
    public int MaxCachedItems { get; init; } = EngineLimits.DefaultMaxCachedItems;

    /// <summary>
    /// When true (the default), listings of folders that were not used for
    /// <see cref="IdleListingThreshold"/> are released from memory.
    /// </summary>
    public bool ReleaseIdleListings { get; init; } = true;

    /// <summary>Idle time before release. Default <see cref="EngineLimits.DefaultIdleListingThresholdSeconds"/>.</summary>
    public TimeSpan IdleListingThreshold { get; init; } = TimeSpan.FromSeconds(EngineLimits.DefaultIdleListingThresholdSeconds);

    /// <summary>
    /// Largest number of folders waiting for a background refresh; requests beyond it replace the oldest
    /// waiting ones (those folders are simply refreshed the next time a program looks at them). 0 means
    /// no limit. Default <see cref="EngineLimits.DefaultListingRefreshQueueLimit"/>.
    /// </summary>
    public int RefreshQueueLimit { get; init; } = EngineLimits.DefaultListingRefreshQueueLimit;

    /// <summary>
    /// Queue length at which <see cref="EngineNotificationKind.ListingRefreshOverloaded"/> is first raised
    /// (naming the program that causes the load). Default
    /// <see cref="EngineLimits.ListingRefreshQueueWarningThreshold"/>.
    /// </summary>
    public int RefreshQueueWarningThreshold { get; init; } = EngineLimits.ListingRefreshQueueWarningThreshold;

    /// <summary>
    /// After the first warning a further one is raised at every multiple of this length. Default
    /// <see cref="EngineLimits.ListingRefreshQueueWarningStep"/>.
    /// </summary>
    public int RefreshQueueWarningStep { get; init; } = EngineLimits.ListingRefreshQueueWarningStep;

    /// <summary>
    /// When true, listings and item metadata are also written to a database in the drive's cache folder
    /// and read back at the next connection, so that folders appear at once and are refreshed behind.
    /// Default false.
    /// </summary>
    public bool Persist { get; init; }
}

/// <summary>How the volume learns of changes made to the storage by others.</summary>
public sealed record ChangeDetectionOptions
{
    /// <summary>
    /// "Update storage changes asynchronously". When true (the default) the volume polls the storage's
    /// change feed - or, where the storage has none, re-lists the folders that are in use - on the
    /// schedule below and reports differences as <see cref="VolumeChange"/>. When false, remote changes are
    /// noticed only when a listing is refreshed because a program looks at the folder.
    /// </summary>
    public bool Enabled { get; init; } = true;

    /// <summary>
    /// A fixed polling interval, or <see langword="null"/> (the default, "automatic") to let the interval
    /// move between <see cref="MinInterval"/> and <see cref="MaxInterval"/>: it starts at the minimum,
    /// grows step by step while polls find nothing, and falls back to the minimum when a change is found
    /// or a program starts using the drive. The drive form offers
    /// <see cref="EngineLimits.ChangePollIntervalChoicesSeconds"/> as fixed values.
    /// </summary>
    public TimeSpan? Interval { get; init; }

    /// <summary>
    /// Shortest automatic interval. Default <see cref="EngineLimits.DefaultChangePollMinIntervalSeconds"/>,
    /// the value for storages that must be re-listed; for storages with a change feed the engine sets
    /// <see cref="EngineLimits.DefaultChangeFeedPollMinIntervalSeconds"/>. Positive.
    /// </summary>
    public TimeSpan MinInterval { get; init; } = TimeSpan.FromSeconds(EngineLimits.DefaultChangePollMinIntervalSeconds);

    /// <summary>Longest automatic interval. Default <see cref="EngineLimits.DefaultChangePollMaxIntervalSeconds"/>. Not below <see cref="MinInterval"/>.</summary>
    public TimeSpan MaxInterval { get; init; } = TimeSpan.FromSeconds(EngineLimits.DefaultChangePollMaxIntervalSeconds);

    /// <summary>
    /// When true (the default), opening a folder also triggers a check for that folder if the last one is
    /// older than <see cref="MinInterval"/>.
    /// </summary>
    public bool CheckOnDirectoryOpen { get; init; } = true;

    /// <summary>
    /// When true (the default), a push or long-poll channel is used where the storage offers one, and
    /// polling is only the fallback.
    /// </summary>
    public bool UsePushChannel { get; init; } = true;
}

/// <summary>Tuning of on-demand downloads.</summary>
public sealed record VolumeReadOptions
{
    /// <summary>
    /// Granularity of the content cache and smallest ranged request, in bytes. A power of two from 64 KiB
    /// to 64 MiB. Default <see cref="EngineLimits.DefaultContentBlockSizeBytes"/>.
    /// </summary>
    public int BlockSizeBytes { get; init; } = EngineLimits.DefaultContentBlockSizeBytes;

    /// <summary>
    /// How far beyond the requested range a download may run while a handle reads sequentially, in bytes;
    /// read-ahead starts at one block and doubles up to this bound, and collapses to zero after a seek.
    /// 0 disables read-ahead. Default <see cref="EngineLimits.DefaultMaxReadAheadBytes"/>.
    /// </summary>
    public int MaxReadAheadBytes { get; init; } = EngineLimits.DefaultMaxReadAheadBytes;

    /// <summary>Ranged downloads of one file that may run at once. At least 1. Default <see cref="EngineLimits.DefaultParallelRangesPerFile"/>.</summary>
    public int MaxParallelRangesPerFile { get; init; } = EngineLimits.DefaultParallelRangesPerFile;

    /// <summary>Downloads of the drive that may run at once. At least 1. Default <see cref="EngineLimits.DefaultParallelDownloadsPerDrive"/>.</summary>
    public int MaxParallelDownloads { get; init; } = EngineLimits.DefaultParallelDownloadsPerDrive;
}

/// <summary>When the upload of a changed file is carried out relative to the program's close.</summary>
public enum UploadMode
{
    /// <summary>
    /// The upload runs inside the cleanup of the last writing handle: the program's close returns only when
    /// the file is stored remotely or the upload finally failed. A program that closed successfully can rely
    /// on the data being in the storage unless a failure notification follows. The default.
    /// </summary>
    Synchronous = 0,

    /// <summary>
    /// The close returns at once; the upload starts after <see cref="VolumeWriteOptions.DeferredDelay"/> unless
    /// the file is written, resized or replaced by a rename in the meantime (which restarts the wait).
    /// </summary>
    Deferred = 1,
}

/// <summary>Events that may start the upload of a file with unsent changes.</summary>
[Flags]
public enum UploadTriggers
{
    /// <summary>No event; uploads start only through <see cref="IVirtualVolume.FlushAsync"/>.</summary>
    None = 0,

    /// <summary>The last handle able to write content was cleaned up.</summary>
    Cleanup = 1 << 0,

    /// <summary>A handle was closed while the file still has unsent changes (the second round after a failed cleanup upload).</summary>
    Close = 1 << 1,

    /// <summary>A program flushed a handle of the file; the flush waits for the upload.</summary>
    Flush = 1 << 2,

    /// <summary>
    /// A program set the last-write time of a file that has unsent changes - the pattern of copy tools,
    /// which write, set the time and then close. The upload carries the given time when
    /// <see cref="VolumeWriteOptions.PreserveModifiedTime"/> is on.
    /// </summary>
    /// <remarks>
    /// In synchronous mode <see cref="IVirtualFile.SetBasicInfoAsync"/> waits for the upload and returns
    /// <see cref="VfsStatus.Retry"/> or the specific upload failure, exactly as
    /// <see cref="IVirtualFile.FlushAsync"/> does with <see cref="Flush"/>. This is the one place where a
    /// program can be told that its final upload failed: Windows discards whatever cleanup and close
    /// return. The round of attempts made here counts as the first of
    /// <see cref="UploadRetryPolicy.Rounds"/>; cleanup and close then find nothing left to send, or run
    /// the remaining rounds. In deferred mode the call does not wait: it restarts the waiting period.
    /// </remarks>
    SetTime = 1 << 3,

    /// <summary>
    /// The usual set: <see cref="Cleanup"/>, <see cref="Close"/> and <see cref="SetTime"/>. With it a copy
    /// tool receives the failure of the upload as the error of its copy, and a program that only writes
    /// and closes gets the upload at cleanup. <see cref="Flush"/> is left out on purpose: programs that
    /// flush repeatedly while they write would upload the same file again and again.
    /// </summary>
    Default = Cleanup | Close | SetTime,
}

/// <summary>How a failed upload is repeated.</summary>
public sealed record UploadRetryPolicy
{
    /// <summary>Attempts in one round, the first try included. At least 1. Default <see cref="EngineLimits.DefaultUploadAttemptsPerRound"/>.</summary>
    public int AttemptsPerRound { get; init; } = EngineLimits.DefaultUploadAttemptsPerRound;

    /// <summary>Pause before each repeated attempt. Default <see cref="EngineLimits.DefaultUploadRetryDelayMilliseconds"/>. Not negative.</summary>
    public TimeSpan Delay { get; init; } = TimeSpan.FromMilliseconds(EngineLimits.DefaultUploadRetryDelayMilliseconds);

    /// <summary>
    /// Factor by which the pause grows from one attempt to the next. Default 1 (constant pause). At least 1.
    /// A wait demanded by the storage itself always takes precedence.
    /// </summary>
    public double BackoffFactor { get; init; } = 1.0;

    /// <summary>
    /// Rounds of attempts for a final upload: the first at the event that starts the upload (a set-time
    /// call of a copy tool, otherwise cleanup), further ones at cleanup and close and, in deferred mode,
    /// after each <see cref="VolumeWriteOptions.DeferredDelay"/>. At least 1. Default
    /// <see cref="EngineLimits.DefaultUploadRounds"/>. After the last round the file becomes a
    /// <see cref="PendingUpload"/> in state <see cref="PendingUploadState.Failed"/>.
    /// </summary>
    public int Rounds { get; init; } = EngineLimits.DefaultUploadRounds;
}

/// <summary>Sending large files in parts.</summary>
public sealed record ChunkedUploadOptions
{
    /// <summary>
    /// When true, files larger than <see cref="PartSizeBytes"/> are sent in parts where the storage has a
    /// part protocol. Default false: the storage's own default upload method is used (which may itself be
    /// a part protocol with sizes the storage dictates).
    /// </summary>
    public bool Enabled { get; init; }

    /// <summary>
    /// Size of one part in bytes, between <see cref="EngineLimits.MinChunkSizeBytes"/> and
    /// <see cref="EngineLimits.MaxChunkSizeBytes"/>; adjusted by the volume to what the storage accepts.
    /// Default <see cref="EngineLimits.DefaultChunkSizeBytes"/>.
    /// </summary>
    public long PartSizeBytes { get; init; } = EngineLimits.DefaultChunkSizeBytes;

    /// <summary>
    /// Parts sent at the same time, 1 to <see cref="EngineLimits.MaxChunkParallelism"/>. Default
    /// <see cref="EngineLimits.DefaultChunkParallelism"/>.
    /// </summary>
    public int Parallelism { get; init; } = EngineLimits.DefaultChunkParallelism;
}

/// <summary>What deleting an item on the volume does in the storage.</summary>
public enum DeletePolicy
{
    /// <summary>
    /// Move the item to the storage's trash where the storage has one, delete it permanently where it has
    /// none. The default. The volume itself has no recycle bin.
    /// </summary>
    ProviderTrash = 0,

    /// <summary>Always delete permanently.</summary>
    Permanent = 1,
}

/// <summary>What to do when the remote file changed since the local copy was based on it.</summary>
public enum UploadConflictPolicy
{
    /// <summary>
    /// Keep both: the remote version stays, and the local version is uploaded next to it under a name that
    /// tells it apart. The user is notified. The default.
    /// </summary>
    KeepBoth = 0,

    /// <summary>The local version replaces the remote one (last writer wins).</summary>
    Overwrite = 1,

    /// <summary>
    /// The upload fails with <see cref="VfsStatus.SharingViolation"/> and the data stays as a failed
    /// pending upload until the user decides.
    /// </summary>
    Fail = 2,
}

/// <summary>How changes made on the volume reach the storage.</summary>
public sealed record VolumeWriteOptions
{
    /// <summary>Synchronous or deferred upload. Default <see cref="UploadMode.Synchronous"/>.</summary>
    public UploadMode Mode { get; init; } = UploadMode.Synchronous;

    /// <summary>
    /// In deferred mode, how long a file must stay untouched before its upload starts. Default
    /// <see cref="EngineLimits.DefaultDeferredUploadDelayMilliseconds"/>. Not negative.
    /// </summary>
    public TimeSpan DeferredDelay { get; init; } = TimeSpan.FromMilliseconds(EngineLimits.DefaultDeferredUploadDelayMilliseconds);

    /// <summary>
    /// Which events may start an upload. Default <see cref="UploadTriggers.Default"/> (cleanup, close and
    /// set-time). Without <see cref="UploadTriggers.SetTime"/> and <see cref="UploadTriggers.Flush"/> a
    /// failed final upload can only be reported by a notification, never as the error of a program's call.
    /// </summary>
    public UploadTriggers Triggers { get; init; } = UploadTriggers.Default;

    /// <summary>Repetition of failed uploads.</summary>
    public UploadRetryPolicy Retry { get; init; } = new();

    /// <summary>Sending in parts.</summary>
    public ChunkedUploadOptions Chunked { get; init; } = new();

    /// <summary>
    /// "Maintain date modified". When true, the last-write time a program sets on a file is also stored in
    /// the storage where the storage can store one, so that copies, moves and renames keep the original
    /// date. Default false: the storage's own modification time (the time of the upload) is shown after the
    /// next refresh.
    /// </summary>
    public bool PreserveModifiedTime { get; init; }

    /// <summary>Trash or permanent delete. Default <see cref="DeletePolicy.ProviderTrash"/>.</summary>
    public DeletePolicy DeletePolicy { get; init; } = DeletePolicy.ProviderTrash;

    /// <summary>Handling of edit conflicts. Default <see cref="UploadConflictPolicy.KeepBoth"/>.</summary>
    public UploadConflictPolicy Conflicts { get; init; } = UploadConflictPolicy.KeepBoth;

    /// <summary>
    /// When true (the default), data whose upload finally failed is kept in staging, listed as a failed
    /// <see cref="PendingUpload"/> and offered for retry, saving a copy, or discarding. When false it is
    /// discarded after the failure notification.
    /// </summary>
    public bool KeepFailedUploads { get; init; } = true;
}

/// <summary>Transfer speed caps of one drive, shared by all transfers in the same direction.</summary>
public sealed record BandwidthLimits
{
    /// <summary>The number of bytes per second that corresponds to one "MB/s" of the drive form: 1,048,576.</summary>
    public const long BytesPerMegabyte = 1L << 20;

    /// <summary>
    /// Download cap in bytes per second; <see langword="null"/> (the default) or a value not above 0 means
    /// unlimited. At most <see cref="EngineLimits.MaxBandwidthLimitMegabytesPerSecond"/> MB/s.
    /// </summary>
    public long? DownloadBytesPerSecond { get; init; }

    /// <summary>
    /// Upload cap in bytes per second; <see langword="null"/> (the default) or a value not above 0 means
    /// unlimited. At most <see cref="EngineLimits.MaxBandwidthLimitMegabytesPerSecond"/> MB/s.
    /// </summary>
    public long? UploadBytesPerSecond { get; init; }

    /// <summary>No cap in either direction.</summary>
    public static BandwidthLimits Unlimited { get; } = new();

    /// <summary>Builds limits from the form's values in MB/s.</summary>
    /// <param name="downloadMegabytesPerSecond">Download cap; <see langword="null"/> or not above 0 for unlimited; values above the maximum are capped.</param>
    /// <param name="uploadMegabytesPerSecond">Upload cap; <see langword="null"/> or not above 0 for unlimited; values above the maximum are capped.</param>
    /// <returns>The limits in bytes per second.</returns>
    public static BandwidthLimits FromMegabytesPerSecond(int? downloadMegabytesPerSecond, int? uploadMegabytesPerSecond) => new()
    {
        DownloadBytesPerSecond = ToBytesPerSecond(downloadMegabytesPerSecond),
        UploadBytesPerSecond = ToBytesPerSecond(uploadMegabytesPerSecond),
    };

    private static long? ToBytesPerSecond(int? megabytesPerSecond) =>
        megabytesPerSecond is >= EngineLimits.MinBandwidthLimitMegabytesPerSecond
            ? Math.Min(megabytesPerSecond.Value, EngineLimits.MaxBandwidthLimitMegabytesPerSecond) * BytesPerMegabyte
            : null;
}

/// <summary>The per-drive part of the cache behaviour, already resolved to a concrete folder.</summary>
/// <remarks>Built by <see cref="CacheSettings.ForDrive"/> from the application's cache settings.</remarks>
public sealed record VolumeCacheOptions
{
    /// <summary>
    /// Absolute path of the folder that holds everything the drive keeps locally (downloaded content,
    /// staged changes, the upload journal, local-only files, the optional metadata database). Owned
    /// exclusively by this drive; created by the volume when missing.
    /// </summary>
    public required string Directory { get; init; }

    /// <summary>
    /// How long downloaded content is kept after the file was last closed.
    /// <see cref="TimeSpan.Zero"/>: dropped as soon as no handle is open. Default
    /// <see cref="EngineLimits.DefaultReadCacheLifetimeSeconds"/>.
    /// </summary>
    public TimeSpan ReadLifetime { get; init; } = TimeSpan.FromSeconds(EngineLimits.DefaultReadCacheLifetimeSeconds);

    /// <summary>
    /// How long the local copy of an uploaded file is kept (as read cache) after the upload completed.
    /// Default <see cref="EngineLimits.DefaultWriteCacheLifetimeSeconds"/>. Data that is not uploaded yet
    /// is never subject to a lifetime.
    /// </summary>
    public TimeSpan WriteLifetime { get; init; } = TimeSpan.FromSeconds(EngineLimits.DefaultWriteCacheLifetimeSeconds);

    /// <summary>
    /// When true, cached content survives disconnect and restart and is reused at the next connection as
    /// long as the remote file is unchanged; it then lives for <see cref="RetainedLifetime"/> instead of
    /// <see cref="ReadLifetime"/>. Default false: the content cache is emptied at disconnect and at start.
    /// </summary>
    public bool RetainAcrossSessions { get; init; }

    /// <summary>Lifetime of retained content, counted from the last close. Default 7 days.</summary>
    public TimeSpan RetainedLifetime { get; init; } = TimeSpan.FromDays(7);

    /// <summary>
    /// When true (the default), small content read by preview and thumbnail generation is retained across
    /// sessions even when <see cref="RetainAcrossSessions"/> is off, so that folder views do not download
    /// the same thumbnails again after every connection.
    /// </summary>
    public bool RetainPreviewContent { get; init; } = true;

    /// <summary>
    /// Upper bound for the drive's cached content in bytes; when exceeded, the content closed longest ago
    /// is dropped first. <see langword="null"/> (the default) means no bound: only lifetimes limit the
    /// cache. Staged changes do not count and are never dropped.
    /// </summary>
    public long? MaxBytes { get; init; }

    /// <summary>
    /// When true, the drive's cache folders and retained files are encrypted at rest with Windows EFS.
    /// Preparing a volume fails if EFS cannot cover its cache; the setting has no silent fallback.
    /// Default false.
    /// </summary>
    public bool EncryptContent { get; init; }

    /// <summary>
    /// Free space on the cache disk that the cache never eats into. Default
    /// <see cref="EngineLimits.DefaultMinFreeCacheDiskSpaceBytes"/>.
    /// </summary>
    public long MinFreeDiskSpaceBytes { get; init; } = EngineLimits.DefaultMinFreeCacheDiskSpaceBytes;

    /// <summary>
    /// Free space below which <see cref="EngineNotificationKind.CacheDiskNearlyFull"/> is raised. Default
    /// <see cref="EngineLimits.DefaultLowCacheDiskSpaceWarningBytes"/>.
    /// </summary>
    public long LowDiskSpaceWarningBytes { get; init; } = EngineLimits.DefaultLowCacheDiskSpaceWarningBytes;
}

/// <summary>What the volume reports to its observers.</summary>
public sealed record MonitoringOptions
{
    /// <summary>
    /// "Monitor process access to files". When true, the volume resolves the process behind every open,
    /// raises <see cref="IVolumeObserver.OnFileActivity"/> for content operations and maintains the
    /// per-file figures of <see cref="DriveActivitySnapshot"/>. Default false: no per-operation events are
    /// raised (transfers, pending uploads and notifications are always reported).
    /// </summary>
    public bool MonitorProcessAccess { get; init; }

    /// <summary>
    /// When true, lookups, listings and metadata changes are reported as well as opens, reads, writes,
    /// renames and deletes. Default false, to keep the event volume low.
    /// </summary>
    public bool IncludeMetadataOperations { get; init; }

    /// <summary>
    /// Shortest distance between two progress events of the same transfer. Default
    /// <see cref="EngineLimits.DefaultTransferProgressIntervalMilliseconds"/>. State changes are always
    /// reported at once.
    /// </summary>
    public TimeSpan ProgressInterval { get; init; } =
        TimeSpan.FromMilliseconds(EngineLimits.DefaultTransferProgressIntervalMilliseconds);
}

/// <summary>What happens when a quick copy or move meets an existing target.</summary>
public enum QuickOperationConflictPolicy
{
    /// <summary>Replace the target.</summary>
    Overwrite = 0,

    /// <summary>Keep the target and give the incoming item a new name.</summary>
    Rename = 1,

    /// <summary>Keep the target and skip the incoming item.</summary>
    Skip = 2,

    /// <summary>Ask the user when a target exists. The default for new drives.</summary>
    Ask = 3,
}

/// <summary>Who performs a copy, move or delete that the user starts in the file manager inside a drive.</summary>
public enum QuickOperationDefaultAction
{
    /// <summary>Ask each time. The default.</summary>
    Ask = 0,

    /// <summary>The file manager's own implementation (download and upload through the volume).</summary>
    System = 1,

    /// <summary>The storage itself, server-side, through the Explorer integration.</summary>
    Storage = 2,
}

/// <summary>"Quick copy, move and delete in the storage": server-side operations offered through the Explorer integration.</summary>
public sealed record ShellIntegrationOptions
{
    /// <summary>
    /// When true, the volume serves the hidden, read-only, synthetic marker file
    /// (<see cref="EngineLimits.ShellMarkerFileName"/>) that lets the Explorer integration recognise
    /// folders of this drive and find its command channel. Default false.
    /// </summary>
    /// <remarks>
    /// The volume does not compose the file's content: it asks the <see cref="IShellMarkerSource"/> the
    /// engine handed to it, and a folder has a marker exactly while that source returns content. So the
    /// wire format of the marker stays with the engine, and the engine can withdraw the marker of a
    /// connected drive at once (for example when the application-wide switch is turned off).
    /// </remarks>
    public bool Enabled { get; init; }

    /// <summary>
    /// Conflict handling of quick copy and move: the drive's own stored choice. Default
    /// <see cref="QuickOperationConflictPolicy.Ask"/>.
    /// </summary>
    /// <remarks>
    /// Who handles a plain drag-and-drop or delete, and how many items are processed at the same time, are
    /// deliberately not options of a volume: they are application settings that apply at once, and the
    /// engine reads them whenever it composes a menu, fills the marker or starts an operation.
    /// </remarks>
    public QuickOperationConflictPolicy ConflictPolicy { get; init; } = QuickOperationConflictPolicy.Ask;
}

/// <summary>"File lock": protecting a file that is open for editing against being overwritten by other users of the storage.</summary>
public sealed record FileLockOptions
{
    /// <summary>
    /// When true, opening a file for writing takes a lock in the storage (where the storage has locks or
    /// check-out) and releases it when the last writing handle is closed and the upload is done. A file
    /// locked by somebody else opens read-only: write access fails with
    /// <see cref="VfsStatus.SharingViolation"/>. Default false.
    /// </summary>
    public bool Enabled { get; init; }

    /// <summary>How long a remote lock is requested for before it is renewed. Default 10 minutes. Positive.</summary>
    public TimeSpan LeaseDuration { get; init; } = TimeSpan.FromMinutes(10);
}

/// <summary>
/// The few option values the engine may replace on a running volume, without reconnecting the drive
/// (<see cref="IVolumeMonitor.TryUpdateOptions"/>): the cache behaviour that follows the application's
/// cache settings, and the volume's share of the metadata budget.
/// </summary>
public sealed record VolumeOptionsUpdate
{
    /// <summary>
    /// The new cache options. <see cref="VolumeCacheOptions.Directory"/> and
    /// <see cref="VolumeCacheOptions.EncryptContent"/> must equal the volume's current values (changing
    /// either needs a reconnect); lifetimes, retention, the size bound and the disk-space thresholds may
    /// differ. <see langword="null"/> (the default) leaves the cache options as they are.
    /// </summary>
    public VolumeCacheOptions? Cache { get; init; }

    /// <summary>The new value of <see cref="MetadataOptions.MaxCachedItems"/>; positive. <see langword="null"/> (the default) leaves it as it is.</summary>
    public int? MaxCachedItems { get; init; }
}

/// <summary>
/// Everything about one drive that changes how the virtual file system behaves while the drive is
/// connected. Built by the engine from the drive's definition and the application settings, handed to the
/// volume when it is created, and fixed for the lifetime of that volume: changing an option means
/// reconnecting the drive, except for the values of <see cref="VolumeOptionsUpdate"/>.
/// </summary>
/// <remarks>
/// What is <b>not</b> here: how the volume is presented to Windows (<see cref="MountOptions"/>), and how the
/// storage is reached (address, credentials, proxy, TLS - the provider's settings).
/// Use <see cref="Validate"/> to check the value ranges stated on the members.
/// </remarks>
public sealed record VolumeOptions
{
    /// <summary>The drive the volume belongs to; stamped on every activity, transfer and notification.</summary>
    public required Guid DriveId { get; init; }

    /// <summary>The cache folder and cache behaviour of the drive.</summary>
    public required VolumeCacheOptions Cache { get; init; }

    /// <summary>
    /// When true, the volume refuses every change with <see cref="VfsStatus.MediaWriteProtected"/>
    /// (reflected in <see cref="VolumeFacts.IsReadOnly"/>). Forced on by the engine when the storage or the
    /// account cannot write. Default false.
    /// </summary>
    public bool ReadOnly { get; init; }

    /// <summary>Name presentation.</summary>
    public NameOptions Names { get; init; } = new();

    /// <summary>Previews and instant properties.</summary>
    public PresentationOptions Presentation { get; init; } = new();

    /// <summary>Metadata cache and listing refresh.</summary>
    public MetadataOptions Metadata { get; init; } = new();

    /// <summary>Detection of remote changes.</summary>
    public ChangeDetectionOptions ChangeDetection { get; init; } = new();

    /// <summary>Download tuning.</summary>
    public VolumeReadOptions Read { get; init; } = new();

    /// <summary>Upload, delete and conflict behaviour.</summary>
    public VolumeWriteOptions Write { get; init; } = new();

    /// <summary>Speed caps.</summary>
    public BandwidthLimits Bandwidth { get; init; } = BandwidthLimits.Unlimited;

    /// <summary>Process monitoring and event volume.</summary>
    public MonitoringOptions Monitoring { get; init; } = new();

    /// <summary>
    /// Behaviour rules for particular programs and particular file names. Default
    /// <see cref="FilePolicySet.Default"/>.
    /// </summary>
    public FilePolicySet Policies { get; init; } = FilePolicySet.Default;

    /// <summary>Which programs may read and write on the drive. Default <see cref="ProcessAccessPolicy.Unrestricted"/>.</summary>
    public ProcessAccessPolicy ProcessAccess { get; init; } = ProcessAccessPolicy.Unrestricted;

    /// <summary>Server-side quick operations through the Explorer integration.</summary>
    public ShellIntegrationOptions ShellIntegration { get; init; } = new();

    /// <summary>Collaboration locks.</summary>
    public FileLockOptions FileLocks { get; init; } = new();

    /// <summary>
    /// Time limit of one storage request made by the volume. Default
    /// <see cref="EngineLimits.DefaultRemoteRequestTimeoutMilliseconds"/>. Positive.
    /// </summary>
    public TimeSpan RemoteRequestTimeout { get; init; } = TimeSpan.FromMilliseconds(EngineLimits.DefaultRemoteRequestTimeoutMilliseconds);

    /// <summary>
    /// Interval of the check that the storage is still reachable while the drive is idle. Default
    /// <see cref="EngineLimits.DefaultHealthCheckIntervalSeconds"/>. <see cref="TimeSpan.Zero"/> disables
    /// the check.
    /// </summary>
    public TimeSpan HealthCheckInterval { get; init; } = TimeSpan.FromSeconds(EngineLimits.DefaultHealthCheckIntervalSeconds);

    /// <summary>
    /// Checks the value ranges stated on the members of this record and its parts.
    /// </summary>
    /// <returns>
    /// One English diagnostic sentence per violated rule, each starting with the dotted member path (for
    /// example <c>"Read.BlockSizeBytes ..."</c>); empty when the options are valid. A volume refuses to
    /// start with invalid options.
    /// </returns>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();

        if (DriveId == Guid.Empty)
            problems.Add("DriveId must not be the empty id.");
        if (string.IsNullOrWhiteSpace(Cache.Directory) || !Path.IsPathFullyQualified(Cache.Directory))
            problems.Add("Cache.Directory must be an absolute path.");
        if (Cache.ReadLifetime < TimeSpan.Zero || Cache.WriteLifetime < TimeSpan.Zero || Cache.RetainedLifetime < TimeSpan.Zero)
            problems.Add("Cache lifetimes must not be negative.");
        if (Cache.MaxBytes is <= 0)
            problems.Add("Cache.MaxBytes must be positive when given.");
        if (Cache.MinFreeDiskSpaceBytes < 0 || Cache.LowDiskSpaceWarningBytes < 0)
            problems.Add("Cache disk-space thresholds must not be negative.");

        if (Presentation.InstantFilePropertiesMinInterval < TimeSpan.Zero)
            problems.Add("Presentation.InstantFilePropertiesMinInterval must not be negative.");

        if (Metadata.ListingLifetime < TimeSpan.Zero || Metadata.NegativeLookupLifetime < TimeSpan.Zero
            || Metadata.IdleListingThreshold < TimeSpan.Zero)
        {
            problems.Add("Metadata lifetimes must not be negative.");
        }

        if (Metadata.MaxListingLifetime < Metadata.ListingLifetime)
            problems.Add("Metadata.MaxListingLifetime must not be below Metadata.ListingLifetime.");
        if (Metadata.MaxCachedItems <= 0)
            problems.Add("Metadata.MaxCachedItems must be positive.");
        if (Metadata.RefreshQueueLimit < 0 || Metadata.RefreshQueueWarningThreshold <= 0 || Metadata.RefreshQueueWarningStep <= 0)
            problems.Add("Metadata refresh-queue values must be positive (the limit may be 0 for none).");

        if (ChangeDetection.Interval is { } interval && interval <= TimeSpan.Zero)
            problems.Add("ChangeDetection.Interval must be positive when given.");
        if (ChangeDetection.MinInterval <= TimeSpan.Zero || ChangeDetection.MaxInterval < ChangeDetection.MinInterval)
            problems.Add("ChangeDetection.MinInterval must be positive and not above MaxInterval.");

        if (Read.BlockSizeBytes < 64 * 1024 || Read.BlockSizeBytes > 64 * 1024 * 1024 || !int.IsPow2(Read.BlockSizeBytes))
            problems.Add("Read.BlockSizeBytes must be a power of two from 64 KiB to 64 MiB.");
        if (Read.MaxReadAheadBytes < 0)
            problems.Add("Read.MaxReadAheadBytes must not be negative.");
        if (Read.MaxParallelRangesPerFile < 1 || Read.MaxParallelDownloads < 1)
            problems.Add("Read parallelism values must be at least 1.");

        if (Write.DeferredDelay < TimeSpan.Zero)
            problems.Add("Write.DeferredDelay must not be negative.");
        if (Write.Retry.AttemptsPerRound < 1 || Write.Retry.Rounds < 1 || Write.Retry.Delay < TimeSpan.Zero
            || !(Write.Retry.BackoffFactor >= 1.0))
        {
            problems.Add("Write.Retry needs at least one attempt and one round, a non-negative delay and a factor of at least 1.");
        }

        if (Write.Chunked.PartSizeBytes < EngineLimits.MinChunkSizeBytes || Write.Chunked.PartSizeBytes > EngineLimits.MaxChunkSizeBytes)
            problems.Add("Write.Chunked.PartSizeBytes must be between 5 MiB and 5 GiB.");
        if (Write.Chunked.Parallelism < 1 || Write.Chunked.Parallelism > EngineLimits.MaxChunkParallelism)
            problems.Add("Write.Chunked.Parallelism must be between 1 and 16.");

        long maxBytesPerSecond = EngineLimits.MaxBandwidthLimitMegabytesPerSecond * BandwidthLimits.BytesPerMegabyte;
        if (Bandwidth.DownloadBytesPerSecond > maxBytesPerSecond || Bandwidth.UploadBytesPerSecond > maxBytesPerSecond)
            problems.Add("Bandwidth limits must not exceed 10,000 MB/s.");

        if (Monitoring.ProgressInterval < TimeSpan.Zero)
            problems.Add("Monitoring.ProgressInterval must not be negative.");
        if (FileLocks.LeaseDuration <= TimeSpan.Zero)
            problems.Add("FileLocks.LeaseDuration must be positive.");
        if (RemoteRequestTimeout <= TimeSpan.Zero)
            problems.Add("RemoteRequestTimeout must be positive.");
        if (HealthCheckInterval < TimeSpan.Zero)
            problems.Add("HealthCheckInterval must not be negative.");

        return problems;
    }
}
