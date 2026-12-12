namespace Drivio.Core.FileSystem;

/// <summary>
/// What a volume declares about itself to Windows. Immutable; a volume returns a new instance when a fact
/// changes (in practice only <see cref="Label"/>).
/// </summary>
/// <remarks>
/// The facts describe how the volume actually behaves. A <see cref="MountOptions"/> may override how some
/// of them are <i>presented</i> (label, file-system name, read-only); the effective values are computed by
/// <see cref="MountOptions.GetEffectiveLabel"/>, <see cref="MountOptions.GetEffectiveFileSystemName"/> and
/// <see cref="MountOptions.IsEffectivelyReadOnly"/>.
/// </remarks>
public sealed record VolumeFacts
{
    /// <summary>
    /// The volume label. May be empty. Longer than <see cref="EngineLimits.MaxVolumeLabelLength"/> UTF-16
    /// units is allowed here; the adapter truncates when it reports the label to Windows.
    /// </summary>
    public string Label { get; init; } = string.Empty;

    /// <summary>
    /// The file-system name programs see. Default <see cref="EngineLimits.DefaultFileSystemName"/>; at most
    /// <see cref="EngineLimits.MaxFileSystemNameLength"/> UTF-16 units.
    /// </summary>
    public string FileSystemName { get; init; } = EngineLimits.DefaultFileSystemName;

    /// <summary>
    /// True when the volume refuses every change with <see cref="VfsStatus.MediaWriteProtected"/>.
    /// </summary>
    public bool IsReadOnly { get; init; }

    /// <summary>
    /// Longest allowed path component in UTF-16 units. Default and maximum:
    /// <see cref="EngineLimits.MaxComponentLength"/> (255).
    /// </summary>
    public int MaxComponentLength { get; init; } = EngineLimits.MaxComponentLength;

    /// <summary>Bytes per sector reported to Windows. A power of two from 512 to 4096; default <see cref="EngineLimits.DefaultSectorSize"/>.</summary>
    public int SectorSize { get; init; } = EngineLimits.DefaultSectorSize;

    /// <summary>Sectors per allocation unit reported to Windows. A power of two, at least 1; default <see cref="EngineLimits.DefaultSectorsPerAllocationUnit"/>.</summary>
    public int SectorsPerAllocationUnit { get; init; } = EngineLimits.DefaultSectorsPerAllocationUnit;

    /// <summary>
    /// True when names differing only in letter case are different items and lookups match case exactly.
    /// Default false: lookups ignore case (ordinal).
    /// </summary>
    public bool CaseSensitiveSearch { get; init; }

    /// <summary>
    /// True when the volume stores and returns names in the spelling they were created with. Always true
    /// for volumes of this product; present so that the adapter does not hard-code it.
    /// </summary>
    public bool CasePreservedNames { get; init; } = true;

    /// <summary>True when names are full Unicode (UTF-16). Always true for volumes of this product.</summary>
    public bool UnicodeNames { get; init; } = true;

    /// <summary>
    /// The volume serial number programs see. Stable for a drive across mounts and restarts; never 0.
    /// See <see cref="CreateSerialNumber"/>.
    /// </summary>
    public uint SerialNumber { get; init; } = 1;

    /// <summary>The creation time of the volume reported to Windows; by convention the time the drive was defined.</summary>
    public DateTimeOffset CreationTime { get; init; } = DateTimeOffset.UnixEpoch;

    /// <summary>
    /// True when access control lists are stored per item. Always false: the adapter serves one fixed
    /// security descriptor for every item and refuses changes (an invalid device request). The WinFsp driver
    /// does not pass that refusal on to programs: a program that sets a descriptor is told it succeeded while
    /// nothing changes.
    /// </summary>
    public bool PersistentAcls { get; init; }

    /// <summary>True when files can have named streams. Always false at present.</summary>
    public bool NamedStreams { get; init; }

    /// <summary>
    /// True when items can be reparse points (symbolic links). False at present; reserved for
    /// <see cref="NameOptions.ExposeSymbolicLinks"/>.
    /// </summary>
    public bool ReparsePoints { get; init; }

    /// <summary>True when items can carry extended attributes. Always false at present.</summary>
    public bool ExtendedAttributes { get; init; }

    /// <summary>The allocation unit in bytes: <see cref="SectorSize"/> times <see cref="SectorsPerAllocationUnit"/>.</summary>
    public int AllocationUnitSize => SectorSize * SectorsPerAllocationUnit;

    /// <summary>
    /// Derives a stable, non-zero volume serial number from a drive id (32-bit FNV-1a over the 16 bytes of
    /// the id in their big-endian text order; a result of 0 is replaced by 1).
    /// </summary>
    /// <param name="driveId">The drive's id.</param>
    /// <returns>The same number for the same id on every machine and in every run.</returns>
    public static uint CreateSerialNumber(Guid driveId)
    {
        Span<byte> bytes = stackalloc byte[16];
        driveId.TryWriteBytes(bytes, bigEndian: true, out _);

        uint hash = 2166136261;
        foreach (byte b in bytes)
        {
            hash ^= b;
            hash *= 16777619;
        }

        return hash == 0 ? 1 : hash;
    }
}

/// <summary>The outcome of reading a drive's capacity.</summary>
public enum CapacityState
{
    /// <summary>The read is pending or can be retried.</summary>
    Pending,
    /// <summary>At least one remote capacity figure is known.</summary>
    Available,
    /// <summary>The storage cannot provide a capacity figure.</summary>
    Unavailable,
}

/// <summary>The storage's capacity figures as the volume last learned them. Any figure may be unknown.</summary>
/// <remarks>
/// A snapshot, immutable. Use <see cref="ToReported"/> to turn it into the two numbers Windows wants.
/// </remarks>
public sealed record VolumeSpace
{
    /// <summary>Total capacity of the account or share in bytes; <see langword="null"/> when the storage reports none.</summary>
    public long? TotalBytes { get; init; }

    /// <summary>Bytes in use; <see langword="null"/> when unknown.</summary>
    public long? UsedBytes { get; init; }

    /// <summary>
    /// Bytes free as stated by the storage; <see langword="null"/> when the storage states only total and
    /// used (the free amount is then derived).
    /// </summary>
    public long? FreeBytes { get; init; }

    /// <summary>When a definitive response or unsupported capability was observed.</summary>
    public DateTimeOffset? AsOf { get; init; }

    /// <summary>Whether capacity was reported, unavailable, or still pending.</summary>
    public CapacityState State => TotalBytes is not null || UsedBytes is not null || FreeBytes is not null
        ? CapacityState.Available : AsOf is null ? CapacityState.Pending : CapacityState.Unavailable;

    /// <summary>The initial value before a definitive response.</summary>
    public static VolumeSpace Unknown { get; } = new();

    /// <summary>
    /// Computes the total and free sizes to report to a mounted filesystem.
    /// </summary>
    /// <remarks>
    /// A user capacity override or the remote total takes precedence. While the query is pending the
    /// driver uses the backing cache's measured capacity when available. After a response without a
    /// usable total it uses the native placeholder, with any remote usage or free figure still applied.
    /// Results are rounded down to the volume's allocation unit.
    /// </remarks>
    /// <param name="capacityOverrideBytes">
    /// The user-declared capacity (<see cref="MountOptions.CapacityOverrideBytes"/>); <see langword="null"/>
    /// or a value not above 0 means "no override".
    /// </param>
    /// <param name="allocationUnitSize">The volume's allocation unit in bytes, positive.</param>
    /// <param name="cacheSpace">The backing cache's measured capacity after its free-space reserve.</param>
    /// <returns>The figures to report.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="allocationUnitSize"/> is not positive.</exception>
    public ReportedVolumeSpace ToReported(long? capacityOverrideBytes, int allocationUnitSize, ReportedVolumeSpace? cacheSpace = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(allocationUnitSize);

        bool overridden = capacityOverrideBytes is > 0;
        long? reportedTotal = TotalBytes is >= 0 ? TotalBytes : null;
        if (reportedTotal is null && UsedBytes is >= 0 and var used && FreeBytes is >= 0 and var available
            && used <= long.MaxValue - available)
        {
            reportedTotal = used + available;
        }

        bool usePlaceholder = reportedTotal is null && State != CapacityState.Pending;
        long cacheTotal = cacheSpace?.TotalBytes ?? EngineLimits.PendingCapacityBytes;
        long cacheFree = cacheSpace?.FreeBytes ?? cacheTotal;
        long fallbackTotal = usePlaceholder ? EngineLimits.PlaceholderCapacityBytes : cacheTotal;
        long total = overridden ? capacityOverrideBytes!.Value : reportedTotal ?? fallbackTotal;
        long free = usePlaceholder ? total : cacheFree;
        if (overridden)
            free = UsedBytes is >= 0 ? total - UsedBytes.Value : total;
        else if (FreeBytes is >= 0 and var remoteFree)
            free = remoteFree;
        else if (UsedBytes is >= 0 and var remoteUsed)
            free = total - remoteUsed;
        free = Math.Clamp(free, 0, total);
        return new ReportedVolumeSpace(RoundDown(total, allocationUnitSize), RoundDown(free, allocationUnitSize));

        static long RoundDown(long value, int unit) => value - (value % unit);
    }
}

/// <summary>The two capacity numbers Windows asks a volume for, in bytes, both multiples of the allocation unit.</summary>
/// <param name="TotalBytes">Total size of the volume.</param>
/// <param name="FreeBytes">Free space; never above <paramref name="TotalBytes"/>.</param>
public readonly record struct ReportedVolumeSpace(long TotalBytes, long FreeBytes);

/// <summary>
/// How busy a volume is right now. A snapshot produced without blocking; the numbers are mutually
/// consistent only approximately.
/// </summary>
public sealed record VolumeUsage
{
    /// <summary>Open handles (files and folders) that were not yet disposed.</summary>
    public int OpenHandles { get; init; }

    /// <summary>Distinct files that have at least one open handle.</summary>
    public int OpenFiles { get; init; }

    /// <summary>Distinct files that have at least one open handle able to write content.</summary>
    public int FilesOpenForWrite { get; init; }

    /// <summary>Files with unsent changes: being edited, queued, uploading, or failed and kept.</summary>
    public int PendingUploads { get; init; }

    /// <summary>Bytes of content those files still have to send.</summary>
    public long PendingUploadBytes { get; init; }

    /// <summary>Pending uploads requiring attention, when available without a detailed listing.</summary>
    public int? FailedUploads { get; init; }

    /// <summary>Aggregate transfer speeds when the volume supplies them with its usage report.</summary>
    public long? UploadBytesPerSecond { get; init; }

    /// <summary>Aggregate download speed in bytes per second, when supplied.</summary>
    public long? DownloadBytesPerSecond { get; init; }

    /// <summary>Uploads that are transferring at this moment.</summary>
    public int ActiveUploads { get; init; }

    /// <summary>Downloads that are transferring at this moment.</summary>
    public int ActiveDownloads { get; init; }

    /// <summary>Folders waiting in the background listing-refresh queue.</summary>
    public int QueuedListingRefreshes { get; init; }

    /// <summary>
    /// True when unmounting now would lose nothing and disturb nobody: no open handle and no unsent change.
    /// An open handle is one a program has not released; see <see cref="UnmountOptions.Force"/> for the short
    /// wait the mounter allows for closes that Windows has not delivered yet.
    /// </summary>
    public bool IsIdle => OpenHandles == 0 && PendingUploads == 0 && ActiveUploads == 0;
}

/// <summary>Where and how a volume ended up mounted; told to the volume by the mounter.</summary>
public sealed record VolumeMountInfo
{
    /// <summary>The drive this mount belongs to.</summary>
    public required Guid DriveId { get; init; }

    /// <summary>
    /// The root of the volume as programs address it, with a trailing backslash: <c>"R:\"</c> for a letter
    /// mount, the folder path for a folder mount.
    /// </summary>
    public required string RootPath { get; init; }

    /// <summary>
    /// The UNC root with a trailing backslash (<c>"\\server\share\"</c>) for a network-drive mount;
    /// <see langword="null"/> for a local-disk mount.
    /// </summary>
    public string? UncRootPath { get; init; }

    /// <summary>True when the volume is presented as a network drive.</summary>
    public bool IsNetworkDrive { get; init; }

    /// <summary>True when the mount is visible to all Windows accounts and services of the machine.</summary>
    public bool IsPublic { get; init; }

    /// <summary>The effective read-only state of the mount (volume fact or mount option).</summary>
    public bool IsReadOnly { get; init; }
}

/// <summary>Why a volume stopped being mounted; told to the volume by the mounter.</summary>
public enum UnmountReason
{
    /// <summary>The engine asked for it (user disconnect, exit, drive edit).</summary>
    Requested = 0,

    /// <summary>The Windows session is ending or the machine is shutting down.</summary>
    SessionEnding = 1,

    /// <summary>The driver stopped serving the volume on its own (driver stopped, updated or removed).</summary>
    DriverStopped = 2,

    /// <summary>
    /// The mount point was taken away by something else. In practice this concerns folder mounts (the folder
    /// was moved or deleted): the driver owns the links of drive letters, which other programs cannot remove.
    /// </summary>
    MountPointRemoved = 3,

    /// <summary>Mounting did not complete; the volume was never visible.</summary>
    MountFailed = 4,
}

/// <summary>
/// A provider-neutral virtual file system for one drive, as the driver adapter sees it: the per-volume half
/// of the seam between the adapter and everything below (metadata cache, content cache, write staging,
/// upload queue, storage provider).
/// </summary>
/// <remarks>
/// <para><b>Division of labour.</b> The adapter owns everything that is specific to the driver: the
/// descriptor table (number to <see cref="IVirtualFile"/>), buffers, the fixed security descriptor returned
/// for every item, volume parameters, status translation (<see cref="NtStatusMap"/>) and deferred
/// completion. It answers on its own, without calling the volume, the request classes the volume does not
/// have: setting security, named streams, reparse points, extended attributes and device control are
/// answered with <see cref="VfsStatus.InvalidDeviceRequest"/>; a request on a descriptor it no longer knows
/// with <see cref="VfsStatus.FileClosed"/>. The volume owns the meaning of every path and every byte.</para>
/// <para><b>Paths.</b> All paths are seam paths as defined by <see cref="VfsPath"/>. A path with a
/// named-stream suffix is answered with <see cref="VfsStatus.ObjectNameInvalid"/>; a malformed path with
/// <see cref="VfsStatus.ObjectPathInvalid"/>.</para>
/// <para><b>Threading.</b> All members are safe to call concurrently from any number of threads. The
/// volume serialises conflicting operations per name itself and never holds a volume-wide lock across a
/// storage call. Properties and the methods documented as non-blocking return from memory at once.</para>
/// <para><b>Failure model.</b> The result pattern of <see cref="VfsResult"/>; the statuses common to all
/// members are listed in the remarks of <see cref="IVirtualFile"/>.</para>
/// <para><b>Lifetime.</b> The engine creates a volume for a connected drive, hands it to
/// <see cref="IVolumeMounter.MountAsync"/>, and disposes it after the mount is gone. The mounter never
/// disposes a volume. After disposal every method returns <see cref="VfsStatus.VolumeDismounted"/>.
/// Disposal does not wait for uploads; call <see cref="FlushAsync"/> first when they matter.</para>
/// </remarks>
public interface IVirtualVolume : IAsyncDisposable
{
    /// <summary>
    /// The volume's facts. Never blocks. The instance changes only when a fact changes (the label after
    /// <see cref="SetLabelAsync"/>); the adapter reads the property each time it needs a current value and
    /// reads the fixed facts once at mount.
    /// </summary>
    VolumeFacts Facts { get; }

    /// <summary>
    /// Returns the capacity figures last obtained from the storage. Never blocks and never contacts the
    /// storage; the volume refreshes the figures on its own schedule and after changes it made.
    /// </summary>
    /// <returns>The last known figures; <see cref="VolumeSpace.Unknown"/> before the first answer.</returns>
    VolumeSpace GetSpace();

    /// <summary>Returns the capacity figures for the native mount from local snapshots.</summary>
    /// <param name="capacityOverrideBytes">The user-declared capacity, if applicable.</param>
    /// <param name="allocationUnitSize">The volume's allocation unit in bytes, positive.</param>
    /// <returns>The figures for the native mount.</returns>
    ReportedVolumeSpace GetReportedSpace(long? capacityOverrideBytes, int allocationUnitSize) =>
        GetSpace().ToReported(capacityOverrideBytes, allocationUnitSize);

    /// <summary>Asks the storage for current capacity figures and returns them.</summary>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>
    /// The fresh figures (also returned by <see cref="GetSpace"/> from then on); or
    /// <see cref="VfsStatus.NotSupported"/> when the storage has no capacity information (the figures stay
    /// unknown), or a transport status.
    /// </returns>
    ValueTask<VfsResult<VolumeSpace>> RefreshSpaceAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Returns how busy the volume is. Never blocks. Used to decide whether a disconnect needs a question
    /// to the user and whether a flush is needed before unmounting.
    /// </summary>
    /// <returns>A snapshot.</returns>
    VolumeUsage GetUsage();

    /// <summary>
    /// A program renamed the volume in the file manager.
    /// </summary>
    /// <remarks>
    /// The volume adopts the label (<see cref="Facts"/> returns a new instance) and announces it with an
    /// <see cref="EngineNotificationKind.VolumeLabelChanged"/> notification so that the engine can store it
    /// with the drive. Nothing is sent to the storage.
    /// </remarks>
    /// <param name="label">The new label; may be empty; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// The new facts; or <see cref="VfsStatus.MediaWriteProtected"/> on a read-only volume,
    /// <see cref="VfsStatus.InvalidParameter"/> when the label is longer than
    /// <see cref="EngineLimits.MaxVolumeLabelLength"/>.
    /// </returns>
    ValueTask<VfsResult<VolumeFacts>> SetLabelAsync(string label, CancellationToken cancellationToken);

    /// <summary>
    /// Resolves a path to the item's stored name and information without opening it: the answer to
    /// "does this exist and what is it" that precedes every open, and to single-name queries.
    /// </summary>
    /// <remarks>
    /// <para>This is the hottest call of the seam. It is answered from the metadata cache whenever possible,
    /// including a short-lived memory of names known not to exist
    /// (<see cref="MetadataOptions.NegativeLookupLifetime"/>); otherwise it costs one storage request.</para>
    /// <para>The per-process and per-name behaviour rules (<see cref="FilePolicySet"/>) apply: a rule may
    /// answer "not found" without asking the storage, or deny the caller.</para>
    /// </remarks>
    /// <param name="path">A seam path; must not be <see langword="null"/>.</param>
    /// <param name="caller">Who is asking.</param>
    /// <param name="cancellationToken">Cancels the wait for the storage.</param>
    /// <returns>
    /// The entry, whose <see cref="DirectoryEntry.Name"/> is the stored spelling of the last component
    /// (empty for the root); or
    /// <see cref="VfsStatus.ObjectNameNotFound"/> when only the last component is missing;
    /// <see cref="VfsStatus.ObjectPathNotFound"/> when a folder on the way is missing or is a file;
    /// <see cref="VfsStatus.ObjectNameInvalid"/>, <see cref="VfsStatus.ObjectPathInvalid"/>,
    /// <see cref="VfsStatus.NameTooLong"/> for unusable paths;
    /// <see cref="VfsStatus.AccessDenied"/> when the process policy denies the caller.
    /// </returns>
    ValueTask<VfsResult<DirectoryEntry>> LookupAsync(string path, OperationContext caller, CancellationToken cancellationToken);

    /// <summary>Opens, creates, overwrites or supersedes a file or folder.</summary>
    /// <remarks>
    /// <para>Opening never downloads content; content moves only on read. Creating a file creates it in the
    /// volume at once (visible to lookups and listings, flagged <see cref="NodeFlags.PendingUpload"/>); when
    /// and how it appears in the storage is the volume's business (some storages cannot hold an empty file,
    /// so creation may wait for the first upload). Creating a folder creates it in the storage before the
    /// call completes.</para>
    /// <para>The request's <see cref="OpenRequest.Caller"/> is captured in the handle and evaluated against
    /// the access policy (<see cref="ProcessAccessPolicy"/>) and the behaviour rules
    /// (<see cref="FilePolicySet"/>) before anything else.</para>
    /// </remarks>
    /// <param name="path">A seam path; must not be <see langword="null"/>.</param>
    /// <param name="request">What to do; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the wait for the storage; on cancellation no handle exists and a half-created item is rolled back where possible.</param>
    /// <returns>
    /// The handle and what happened; or
    /// the lookup statuses of <see cref="LookupAsync"/>;
    /// <see cref="VfsStatus.ObjectNameCollision"/> for <see cref="CreateDisposition.Create"/> on an existing
    /// name, and for creating or superseding where an item of the other kind exists;
    /// <see cref="VfsStatus.NotADirectory"/> when <see cref="CreateOptions.DirectoryFile"/> meets a file;
    /// <see cref="VfsStatus.FileIsADirectory"/> when <see cref="CreateOptions.NonDirectoryFile"/> meets a
    /// folder, or an overwrite targets a folder;
    /// <see cref="VfsStatus.MediaWriteProtected"/> on a read-only volume for every disposition other than
    /// <see cref="CreateDisposition.Open"/> (and for <see cref="CreateDisposition.OpenIf"/> only when the
    /// item does not exist), and for <see cref="CreateOptions.DeleteOnClose"/>;
    /// <see cref="VfsStatus.AccessDenied"/> when the access policy or a rule denies the caller, the storage
    /// forbids it, or content access is asked on an item that has none;
    /// <see cref="VfsStatus.DeletePending"/> when the item is marked for deletion;
    /// <see cref="VfsStatus.SharingViolation"/> or <see cref="VfsStatus.FileLockConflict"/> when a
    /// collaboration lock or an unresolved conflict blocks write access;
    /// <see cref="VfsStatus.DiskFull"/>, <see cref="VfsStatus.DiskQuotaExceeded"/>,
    /// <see cref="VfsStatus.FileTooLarge"/> from the allocation hint;
    /// <see cref="VfsStatus.TooManyOpenedFiles"/>;
    /// <see cref="VfsStatus.NotSupported"/> for <see cref="CreateOptions.OpenByFileId"/>.
    /// </returns>
    ValueTask<VfsResult<OpenResult>> OpenAsync(string path, OpenRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Sends everything that is staged: starts every waiting upload immediately and completes when no file
    /// has unsent changes any more or the token is cancelled.
    /// </summary>
    /// <remarks>
    /// Used for "flush the whole volume" requests from Windows and by the engine before disconnect, exit
    /// and shutdown, with a token that carries the allowed time. Files still open for writing are uploaded
    /// in their current state and stay open. Failed uploads are not retried beyond the normal policy; they
    /// remain pending.
    /// </remarks>
    /// <param name="cancellationToken">Bounds the wait. Staged data is kept on cancellation.</param>
    /// <returns>
    /// <see cref="VfsStatus.Success"/> when nothing is pending any more; <see cref="VfsStatus.Retry"/> when
    /// at least one upload finally failed and its data was kept; <see cref="VfsStatus.Cancelled"/> when the
    /// token ended the wait first.
    /// </returns>
    ValueTask<VfsResult> FlushAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Registers a receiver for changes the volume makes or discovers on its own (remote changes found by
    /// change detection or a listing refresh, changes made by engine or Explorer-integration calls,
    /// completed uploads that altered size or times).
    /// </summary>
    /// <remarks>
    /// The adapter subscribes while mounted and forwards the batches to the driver so that Windows drops its
    /// cached information and file managers refresh open folders. Changes that Windows itself requested
    /// through the adapter (<see cref="OperationOrigin.Kernel"/>) are not reported. Several receivers may be
    /// registered; each gets every batch. Disposing the returned object ends the registration; after it
    /// returns, no further call reaches the receiver.
    /// </remarks>
    /// <param name="sink">The receiver; must not be <see langword="null"/>.</param>
    /// <returns>The registration; dispose it to unsubscribe. Disposal is idempotent and thread-safe.</returns>
    IDisposable SubscribeChanges(IVolumeChangeSink sink);

    /// <summary>
    /// The mounter made the volume visible. Called once per successful mount, before the mounter reports
    /// success, and before programs can reach the volume through its final path where the driver allows
    /// that ordering.
    /// </summary>
    /// <remarks>
    /// The volume learns its root spellings here - it hands them on to the <see cref="IShellMarkerSource"/>
    /// that supplies the content of the marker file served to the Explorer integration - and starts
    /// mount-dependent work.
    /// </remarks>
    /// <param name="info">Where and how the volume is mounted; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the notification.</param>
    /// <returns>
    /// <see cref="VfsStatus.Success"/>; any failure makes the mounter undo the mount and report
    /// <see cref="MountErrorKind.VolumeRejectedMount"/>.
    /// </returns>
    ValueTask<VfsResult> OnMountedAsync(VolumeMountInfo info, CancellationToken cancellationToken);

    /// <summary>
    /// The volume is no longer mounted. Called once for every mount that reached
    /// <see cref="OnMountedAsync"/>, after the driver stopped delivering requests, and with
    /// <see cref="UnmountReason.MountFailed"/> when the mount was undone. Must not throw and must not
    /// wait for the storage.
    /// </summary>
    /// <param name="reason">Why the mount ended.</param>
    /// <returns>A task that completes when the volume has noted the fact.</returns>
    ValueTask OnUnmountedAsync(UnmountReason reason);
}
