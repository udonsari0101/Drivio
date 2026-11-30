namespace Drivio.Core.FileSystem;

/// <summary>
/// Limits and default values of the mount engine, in one place.
/// </summary>
/// <remarks>
/// <para>Every constant is marked either <b>Fixed</b> - dictated by Windows or by the file-system driver;
/// changing the number here changes nothing in the outside world and only breaks the checks built on it -
/// or <b>Tunable</b> - a default of this product that an option record can override (the option is named
/// in the constant's documentation) or that a later revision may adjust.</para>
/// <para>Units are part of each name (<c>Bytes</c>, <c>Milliseconds</c>, <c>Seconds</c>) or stated in the
/// documentation; lengths of names are in UTF-16 code units and exclude any terminator.</para>
/// <para>A constant whose value is this project's own choice says "own default" (or "own choice") in its
/// documentation.</para>
/// </remarks>
public static class EngineLimits
{
    // ------------------------------------------------------------------ names and volume parameters

    /// <summary>
    /// Fixed. Longest path component a volume accepts and reports: 255 UTF-16 units. Also the size of the
    /// driver's name buffer for one directory entry.
    /// </summary>
    public const int MaxComponentLength = 255;

    /// <summary>
    /// Fixed. Longest path inside a volume that the driver transports: 1,024 UTF-16 units including the
    /// leading backslash. Longer paths never reach the volume; a volume refuses to create items whose path
    /// would exceed it with <see cref="VfsStatus.NameTooLong"/>.
    /// </summary>
    public const int MaxVolumePathLength = 1024;

    /// <summary>
    /// Fixed. Longest volume label the driver reports: 32 UTF-16 units. The adapter truncates longer
    /// labels.
    /// </summary>
    public const int MaxVolumeLabelLength = 32;

    /// <summary>
    /// Fixed. Longest UNC prefix (<c>\server\share</c>, counted with both backslashes): 191 UTF-16 units;
    /// the driver's buffer holds 192 including the terminator.
    /// </summary>
    public const int MaxUncPrefixLength = 191;

    /// <summary>
    /// Fixed. Longest file-system name the driver reports: 15 UTF-16 units; the driver's buffer holds 16
    /// including the terminator.
    /// </summary>
    public const int MaxFileSystemNameLength = 15;

    /// <summary>
    /// Fixed. Longest path one change record (<see cref="VolumeChange"/>) may carry. The driver binding's
    /// buffer for the name of one change record holds 2,048 units; the driver's own path limit is
    /// <see cref="MaxVolumePathLength"/>. The smaller number is used so that both limits hold.
    /// </summary>
    public const int MaxChangeNotificationPathLength = MaxVolumePathLength;

    /// <summary>
    /// Tunable (<see cref="VolumeFacts.FileSystemName"/>, <see cref="MountOptions.FileSystemName"/>).
    /// The file-system name reported to programs. Some programs enable features only for this name.
    /// </summary>
    public const string DefaultFileSystemName = "NTFS";

    /// <summary>
    /// Tunable (<see cref="VolumeFacts.SectorSize"/>). Bytes per sector reported to Windows. Own default,
    /// together with <see cref="DefaultSectorsPerAllocationUnit"/>: an allocation unit of 512 bytes, so
    /// that sizes on disk are reported without rounding losses.
    /// </summary>
    public const int DefaultSectorSize = 512;

    /// <summary>Tunable (<see cref="VolumeFacts.SectorsPerAllocationUnit"/>). Sectors per allocation unit; own default.</summary>
    public const int DefaultSectorsPerAllocationUnit = 1;

    /// <summary>
    /// Tunable through the two values above. The allocation unit in bytes: capacity figures are rounded
    /// down, allocation sizes rounded up, to a multiple of it.
    /// </summary>
    public const int DefaultAllocationUnitBytes = DefaultSectorSize * DefaultSectorsPerAllocationUnit;

    /// <summary>
    /// Native placeholder when the storage has responded without a usable total capacity.
    /// </summary>
    public const long PlaceholderCapacityBytes = long.MaxValue - 511;

    /// <summary>Temporary native capacity while a remote query is pending and the cache disk cannot be measured.</summary>
    public const long PendingCapacityBytes = 1L << 40;

    /// <summary>Fixed by the drive form's contract. Smallest user-declared capacity: 1 GiB.</summary>
    public const int MinCapacityOverrideGigabytes = 1;

    /// <summary>
    /// Fixed by the drive form's contract. Largest user-declared capacity
    /// (<see cref="MountOptions.CapacityOverrideBytes"/>): 1,000,000 GiB. Own choice.
    /// </summary>
    public const int MaxCapacityOverrideGigabytes = 1_000_000;

    /// <summary>
    /// Tunable (<see cref="UncPrefix.GetDefaultServerName"/>). First part of the default UNC server name of
    /// network-drive mounts; the Windows account name is appended after a hyphen.
    /// </summary>
    public const string DefaultUncServerNamePrefix = "Drivio";

    // ------------------------------------------------------------------ adapter and kernel cache

    /// <summary>
    /// Tunable (<see cref="KernelCacheOptions.FileInfoTimeout"/>). How long Windows may reuse file
    /// information without asking the volume, in milliseconds. Own default (the value this project's driver
    /// proof of concept ran with).
    /// </summary>
    public const int DefaultFileInfoTimeoutMilliseconds = 1_000;

    /// <summary>
    /// Tunable (<see cref="MountOptions.DispatcherThreadCount"/>). Number of driver dispatcher threads;
    /// 0 lets the driver decide. Own default.
    /// </summary>
    public const int DefaultDispatcherThreadCount = 0;

    /// <summary>
    /// Tunable (<see cref="MountTimeouts.SynchronousOperation"/>). Hard limit, in milliseconds, for a driver
    /// request that cannot be completed later (open, create, rename, metadata changes, cleanup excluded).
    /// Own default.
    /// </summary>
    public const int DefaultSynchronousOperationTimeoutMilliseconds = 30_000;

    /// <summary>
    /// Tunable (<see cref="MountTimeouts.Mount"/>). Limit for one mount call in milliseconds. Own default;
    /// a mount is expected to take well under one second once the storage is connected.
    /// </summary>
    public const int DefaultMountTimeoutMilliseconds = 30_000;

    /// <summary>
    /// Tunable (<see cref="MountTimeouts.Unmount"/>). Limit for one unmount call in milliseconds. Own
    /// default; an unmount without pending uploads is expected to take one to two seconds per drive.
    /// </summary>
    public const int DefaultUnmountTimeoutMilliseconds = 30_000;

    /// <summary>
    /// Tunable (<see cref="MountTimeouts.DriverAvailability"/>). How long the mounter waits, in
    /// milliseconds, for the file-system driver to become available before it reports the driver as
    /// unusable: 10,000.
    /// </summary>
    public const int DriverAvailabilityWaitMilliseconds = 10_000;

    /// <summary>
    /// Tunable (<see cref="MountTimeouts.VolumeReadyProbe"/>). How long the mounter waits, in milliseconds,
    /// for a freshly mounted volume to answer before it announces the drive to the shell anyway. Own default.
    /// </summary>
    public const int DefaultVolumeReadyProbeTimeoutMilliseconds = 5_000;

    // ------------------------------------------------------------------ storage requests and connection

    /// <summary>
    /// Tunable (<see cref="VolumeOptions.RemoteRequestTimeout"/>; per drive in the drive form). Time limit of
    /// one storage request in milliseconds: 100,000.
    /// </summary>
    public const int DefaultRemoteRequestTimeoutMilliseconds = 100_000;

    /// <summary>Tunable. Authentication attempts inside one connect attempt: 2.</summary>
    public const int AuthenticationAttemptsPerConnect = 2;

    /// <summary>Tunable. Pause between those authentication attempts in milliseconds: 1,000.</summary>
    public const int AuthenticationRetryDelayMilliseconds = 1_000;

    /// <summary>
    /// Tunable. Connect attempts per connect request: 1. Further attempts are the reconnect policy's
    /// business, not a loop inside the request.
    /// </summary>
    public const int ConnectAttemptsPerRequest = 1;

    /// <summary>
    /// Tunable. How long before its expiry an access token is refreshed, in seconds: 90. Own default.
    /// </summary>
    public const int TokenRefreshLeadSeconds = 90;

    /// <summary>Tunable. Delay before the first retry of a failed token refresh, in seconds: 2.</summary>
    public const int TokenRefreshFirstRetryDelaySeconds = 2;

    /// <summary>
    /// Tunable. Delay before the second retry of a failed token refresh, in seconds: 4. Later retries are
    /// driven by connectivity changes and by resume from sleep.
    /// </summary>
    public const int TokenRefreshSecondRetryDelaySeconds = 4;

    /// <summary>Tunable. Time limit of one connectivity probe in milliseconds: 3,000.</summary>
    public const int ConnectivityProbeTimeoutMilliseconds = 3_000;

    /// <summary>
    /// Tunable. Interval between connectivity probes while offline, in seconds: 18. Own default.
    /// </summary>
    public const int ConnectivityReprobeIntervalSeconds = 18;

    /// <summary>
    /// Tunable (<see cref="VolumeOptions.HealthCheckInterval"/>). Interval of the per-drive check that the
    /// storage is still reachable, in seconds. Own default.
    /// </summary>
    public const int DefaultHealthCheckIntervalSeconds = 60;

    // ------------------------------------------------------------------ cache lifetimes

    /// <summary>
    /// Tunable (<see cref="CacheSettings.ReadLifetime"/>). How long downloaded content stays in the cache
    /// after the file was last closed, in seconds: 1,800 (30 minutes).
    /// </summary>
    public const int DefaultReadCacheLifetimeSeconds = 1_800;

    /// <summary>
    /// Tunable (<see cref="CacheSettings.WriteLifetime"/>). How long the local copy of an uploaded file
    /// stays in the cache after the upload, in seconds: 30.
    /// </summary>
    public const int DefaultWriteCacheLifetimeSeconds = 30;

    /// <summary>
    /// Tunable. The eighteen cache lifetimes offered in the settings page, in seconds, ascending: 0, 10 s,
    /// 30 s, 1, 5, 10 and 30 minutes, 1, 2, 4, 8 and 12 hours, 23:59:59 (86,399 s, one second short of a
    /// day), 3, 7, 15, 30 and 180 days. Other values are valid in <see cref="CacheSettings"/>; this is
    /// only the list of choices. The list is immutable.
    /// </summary>
    public static IReadOnlyList<int> CacheLifetimeChoicesSeconds { get; } = Array.AsReadOnly(new[]
    {
        0, 10, 30, 60, 300, 600, 1_800, 3_600, 7_200, 14_400, 28_800, 43_200,
        86_399, 259_200, 604_800, 1_296_000, 2_592_000, 15_552_000,
    });

    /// <summary>
    /// Tunable (<see cref="CacheSettings.LowDiskSpaceWarningBytes"/>). Free space on the cache disk below
    /// which the "cache disk nearly full" notification is raised: 1 GiB. Own default.
    /// </summary>
    public const long DefaultLowCacheDiskSpaceWarningBytes = 1L << 30;

    /// <summary>
    /// Tunable (<see cref="CacheSettings.MinFreeDiskSpaceBytes"/>). Free space the cache never eats into;
    /// writes and downloads that would go below it fail with <see cref="VfsStatus.DiskFull"/>: 256 MiB.
    /// Own default.
    /// </summary>
    public const long DefaultMinFreeCacheDiskSpaceBytes = 256L << 20;

    // ------------------------------------------------------------------ uploads

    /// <summary>
    /// Tunable (<see cref="UploadRetryPolicy.AttemptsPerRound"/>). Upload attempts in one round, the first
    /// try included: 5.
    /// </summary>
    public const int DefaultUploadAttemptsPerRound = 5;

    /// <summary>
    /// Tunable (<see cref="UploadRetryPolicy.Delay"/>). Pause between two upload attempts in milliseconds:
    /// 2,000, constant (no growth).
    /// </summary>
    public const int DefaultUploadRetryDelayMilliseconds = 2_000;

    /// <summary>
    /// Tunable (<see cref="UploadRetryPolicy.Rounds"/>). Rounds of attempts for a final upload: 2 - one when
    /// the handle is cleaned up and, if that failed, one more when it is closed. When a program sets the
    /// file's time after writing, the round made inside that call is the first, and cleanup makes the second.
    /// </summary>
    public const int DefaultUploadRounds = 2;

    /// <summary>
    /// Tunable (<see cref="VolumeWriteOptions.DeferredDelay"/>). In deferred upload mode, how long a file must
    /// stay untouched after its last writing handle was released before its upload starts, in milliseconds.
    /// Own default.
    /// </summary>
    public const int DefaultDeferredUploadDelayMilliseconds = 3_000;

    /// <summary>Fixed by the option's contract. Smallest part size of a chunked upload: 5 MiB.</summary>
    public const long MinChunkSizeBytes = 5L << 20;

    /// <summary>Fixed by the option's contract. Largest part size of a chunked upload: 5 GiB.</summary>
    public const long MaxChunkSizeBytes = 5L << 30;

    /// <summary>Tunable (<see cref="ChunkedUploadOptions.PartSizeBytes"/>). Default part size: 10 MiB. Own default.</summary>
    public const long DefaultChunkSizeBytes = 10L << 20;

    /// <summary>Tunable (<see cref="ChunkedUploadOptions.Parallelism"/>). Parts sent at the same time. Own default.</summary>
    public const int DefaultChunkParallelism = 2;

    /// <summary>Fixed by the option's contract. Largest accepted value of <see cref="ChunkedUploadOptions.Parallelism"/>.</summary>
    public const int MaxChunkParallelism = 16;

    // ------------------------------------------------------------------ reads

    /// <summary>
    /// Fixed by the drive form's contract. Smallest speed cap of a drive: 1 MB/s
    /// (<see cref="BandwidthLimits.BytesPerMegabyte"/> bytes per second).
    /// </summary>
    public const int MinBandwidthLimitMegabytesPerSecond = 1;

    /// <summary>Fixed by the drive form's contract. Largest speed cap of a drive: 10,000 MB/s. Own choice.</summary>
    public const int MaxBandwidthLimitMegabytesPerSecond = 10_000;

    /// <summary>
    /// Tunable (<see cref="VolumeReadOptions.BlockSizeBytes"/>). Granularity of the content cache and smallest
    /// ranged download: 1 MiB. Own default.
    /// </summary>
    public const int DefaultContentBlockSizeBytes = 1 << 20;

    /// <summary>
    /// Tunable (<see cref="VolumeReadOptions.MaxReadAheadBytes"/>). Upper bound to which read-ahead grows while a
    /// handle reads sequentially: 8 MiB. Own default.
    /// </summary>
    public const int DefaultMaxReadAheadBytes = 8 << 20;

    /// <summary>
    /// Tunable (<see cref="VolumeReadOptions.MaxParallelRangesPerFile"/>). Ranged downloads of one file running at
    /// the same time. Own default.
    /// </summary>
    public const int DefaultParallelRangesPerFile = 4;

    /// <summary>
    /// Tunable (<see cref="VolumeReadOptions.MaxParallelDownloads"/>). Downloads of one drive running at the same
    /// time. Own default.
    /// </summary>
    public const int DefaultParallelDownloadsPerDrive = 8;

    // ------------------------------------------------------------------ metadata

    /// <summary>
    /// Tunable (<see cref="MetadataOptions.ListingLifetime"/>). How long a folder listing is served without
    /// a refresh, in seconds. Own default.
    /// </summary>
    public const int DefaultListingLifetimeSeconds = 30;

    /// <summary>
    /// Tunable (<see cref="MetadataOptions.NegativeLookupLifetime"/>). How long "this name does not exist"
    /// is remembered, in milliseconds. Own default.
    /// </summary>
    public const int DefaultNegativeLookupLifetimeMilliseconds = 2_000;

    /// <summary>
    /// Tunable. The metadata budget of one engine: items (files and folders of cached listings) that all
    /// connected drives together keep in memory before least recently used folders are released: 250,000.
    /// Own default. It is not a per-drive number: the engine gives every volume its share
    /// (<see cref="MetadataOptions.MaxCachedItems"/>) - the budget divided by the number of connected
    /// drives, never less than <see cref="MinCachedItemsPerDrive"/> - and adjusts the shares of running
    /// volumes when the number of connected drives changes (<see cref="IVolumeMonitor.TryUpdateOptions"/>).
    /// A volume created without an engine (tests) may use the whole budget.
    /// </summary>
    public const int DefaultMaxCachedItems = 250_000;

    /// <summary>
    /// Tunable. The smallest share of <see cref="DefaultMaxCachedItems"/> one drive gets, however many
    /// drives are connected: 20,000 items. Own default; with more than twelve connected drives the sum of
    /// the shares therefore exceeds the budget.
    /// </summary>
    public const int MinCachedItemsPerDrive = 20_000;

    /// <summary>
    /// Tunable (<see cref="MetadataOptions.IdleListingThreshold"/>). Idle time after which a folder listing
    /// is released from memory, in seconds. Own default.
    /// </summary>
    public const int DefaultIdleListingThresholdSeconds = 600;

    /// <summary>
    /// Tunable (<see cref="MetadataOptions.RefreshQueueLimit"/>). Largest number of folders that may wait
    /// for a background listing refresh; beyond it the oldest waiting requests are dropped. Own default.
    /// </summary>
    public const int DefaultListingRefreshQueueLimit = 10_000;

    /// <summary>
    /// Tunable (<see cref="MetadataOptions.RefreshQueueWarningThreshold"/>). Length of the background
    /// listing-refresh queue at which the first overload warning is raised: 101 folders.
    /// </summary>
    public const int ListingRefreshQueueWarningThreshold = 101;

    /// <summary>
    /// Tunable (<see cref="MetadataOptions.RefreshQueueWarningStep"/>). After the first warning, a further
    /// one is raised at every multiple of this many queued folders: 100.
    /// </summary>
    public const int ListingRefreshQueueWarningStep = 100;

    /// <summary>
    /// Tunable (<see cref="ChangeDetectionOptions.MinInterval"/>). Shortest interval of automatic change
    /// polling, in seconds, for storages whose changes can only be found by listing folders again: 10.
    /// Own default, chosen to keep the request load of idle drives low; storages with a change feed use
    /// <see cref="DefaultChangeFeedPollMinIntervalSeconds"/>.
    /// </summary>
    public const int DefaultChangePollMinIntervalSeconds = 10;

    /// <summary>
    /// Tunable (<see cref="ChangeDetectionOptions.MinInterval"/>, set by the engine per storage type).
    /// Shortest interval of automatic change polling, in seconds, for storages that offer a change feed
    /// (one cheap request per poll): 2. Own default.
    /// </summary>
    public const int DefaultChangeFeedPollMinIntervalSeconds = 2;

    /// <summary>
    /// Tunable (<see cref="ChangeDetectionOptions.MaxInterval"/>). Longest interval of automatic change
    /// polling, in seconds. Own default.
    /// </summary>
    public const int DefaultChangePollMaxIntervalSeconds = 300;

    /// <summary>
    /// Tunable. The fixed polling intervals offered in the drive form next to "automatic", in seconds,
    /// ascending: 10, 30, 60, 300, 900, 3,600. Own choice; other values are valid in
    /// <see cref="ChangeDetectionOptions.Interval"/>. The list is immutable.
    /// </summary>
    public static IReadOnlyList<int> ChangePollIntervalChoicesSeconds { get; } = Array.AsReadOnly(new[]
    {
        10, 30, 60, 300, 900, 3_600,
    });

    /// <summary>
    /// Tunable (<see cref="PresentationOptions.InstantFilePropertiesMinInterval"/>). Shortest distance
    /// between two remote checks of the same item for "instant file properties", in milliseconds. Own default.
    /// </summary>
    public const int DefaultInstantPropertiesMinIntervalMilliseconds = 5_000;

    // ------------------------------------------------------------------ host processes and shell

    /// <summary>
    /// Tunable. Clients one control pipe of the host accepts at the same time: 10.
    /// </summary>
    public const int DefaultMaxPipeClients = 10;

    /// <summary>
    /// Tunable. Time limit, in milliseconds, of one storage request the engine makes on behalf of the
    /// add / edit form before a drive exists - loading a remote list, browsing remote folders, resolving a
    /// pasted folder link: 30,000. Shorter than <see cref="DefaultRemoteRequestTimeoutMilliseconds"/>
    /// because somebody is waiting in front of the form. Used through <c>ProviderTimeouts.Interactive</c>.
    /// </summary>
    public const int FormRequestTimeoutMilliseconds = 30_000;

    /// <summary>
    /// Tunable. Time the host may take at shutdown, sign-out or exit to send pending uploads before it
    /// unmounts regardless, in milliseconds: 300,000 (5 minutes), the allowance Windows grants a
    /// pre-shutdown handler.
    /// </summary>
    public const int ShutdownFlushAllowanceMilliseconds = 300_000;

    /// <summary>
    /// Fixed by the dialog's contract. Longest text accepted by a text prompt of the Explorer integration:
    /// 1,000 characters.
    /// </summary>
    public const int ShellTextInputMaxLength = 1_000;

    /// <summary>
    /// Fixed (a contract between the volume and the Explorer integration). Name of the synthetic marker
    /// file that every folder of a drive answers when <see cref="ShellIntegrationOptions.Enabled"/> is on.
    /// The file is hidden, read-only, never listed and never uploaded; its content is a small JSON record
    /// that identifies the drive, supplied by the engine through <see cref="IShellMarkerSource"/>.
    /// </summary>
    public const string ShellMarkerFileName = ".drivio-shell";

    /// <summary>
    /// Fixed (same contract). Largest size of the marker file's content in bytes: 8 KiB, which is all the
    /// Explorer integration reads.
    /// </summary>
    public const int ShellMarkerMaxBytes = 8 * 1024;

    /// <summary>
    /// Tunable (the application setting <c>QuickOperationSettings.Parallelism</c>). Items a quick copy,
    /// move or delete processes at the same time. Own default.
    /// </summary>
    public const int DefaultQuickOperationParallelism = 4;

    /// <summary>
    /// Tunable (<see cref="MonitoringOptions.ProgressInterval"/>). Shortest distance between two progress
    /// events of the same transfer, in milliseconds. Own default.
    /// </summary>
    public const int DefaultTransferProgressIntervalMilliseconds = 500;
}
