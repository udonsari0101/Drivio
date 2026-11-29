using System.Text.Json.Serialization;

namespace Drivio.Core.FileSystem;

/// <summary>
/// The things the engine tells the user about on its own initiative (tray notifications, the activity list,
/// the drive row). The numeric values are stable.
/// </summary>
public enum EngineNotificationKind
{
    // ------------------------------------------------------------------ cache (1-9)

    /// <summary>
    /// Free space on the cache disk fell below the warning threshold
    /// (<see cref="CacheSettings.LowDiskSpaceWarningBytes"/>). Raised once when the threshold is crossed and
    /// not again until the space has recovered above it. Arguments: <c>free.bytes</c>, <c>directory</c>.
    /// </summary>
    CacheDiskNearlyFull = 1,

    /// <summary>
    /// A write or download failed because the cache disk has no usable space left. Arguments:
    /// <c>free.bytes</c>, <c>directory</c>.
    /// </summary>
    CacheDiskFull = 2,

    /// <summary>Reading or writing the cache failed for another reason (damaged file, device error). Arguments: <c>directory</c>.</summary>
    CacheFailure = 3,

    // ------------------------------------------------------------------ uploads and downloads (10-29)

    /// <summary>
    /// A round of upload attempts failed and another round follows. Informational; many drives never show
    /// it. Carries the path and the status. Arguments: <c>size.bytes</c> (the size of the staged file).
    /// </summary>
    UploadFailed = 10,

    /// <summary>
    /// An upload finally failed. The data is kept in staging as a failed pending upload; the user can
    /// retry, save a copy or discard. Carries the path, the status and the upload id. Arguments:
    /// <c>size.bytes</c> (the size of the staged file), so that the notice can name file, size and error
    /// without a look-up.
    /// </summary>
    UploadKeptForRetry = 11,

    /// <summary>
    /// An upload finally failed and the data was discarded (<see cref="VolumeWriteOptions.KeepFailedUploads"/> is
    /// off). Carries the path and the status. Arguments: <c>size.bytes</c> (the size of the discarded
    /// data; its pending-upload record no longer exists).
    /// </summary>
    UploadDiscarded = 12,

    /// <summary>
    /// The remote file had changed; both versions were kept. Carries the path. Arguments: <c>conflict.name</c>
    /// (the name the local version was stored under).
    /// </summary>
    UploadConflictKeptBoth = 13,

    /// <summary>The remote file had changed and the upload was held back for a decision. Carries the path and the upload id. Arguments: <c>size.bytes</c> (the size of the staged file).</summary>
    UploadConflictNeedsDecision = 14,

    /// <summary>
    /// At start, staged changes from an earlier run were found (crash, forced exit) and queued again.
    /// Arguments: <c>count</c>, <c>bytes</c>.
    /// </summary>
    PendingUploadsRecovered = 15,

    /// <summary>A previously failed upload has now succeeded. Carries the path.</summary>
    UploadRecovered = 16,

    /// <summary>A download failed after all attempts; the reading program received an error. Carries the path and the status. Arguments: <c>size.bytes</c> (the size of the remote file, when known).</summary>
    DownloadFailed = 17,

    /// <summary>The storage withheld a file because it flagged the content as malicious or abusive. Carries the path.</summary>
    ContentBlockedByStorage = 18,

    /// <summary>A remote file changed while it was being read; the reading program received an error and must reopen. Carries the path.</summary>
    RemoteFileChangedDuringRead = 19,

    // ------------------------------------------------------------------ storage limits (30-39)

    /// <summary>The storage is full or the account's quota is exhausted. Carries the path that could not be stored.</summary>
    StorageQuotaExceeded = 30,

    /// <summary>The storage is throttling this client; operations are slowed down. Arguments: <c>retry.after.seconds</c> when the storage stated one.</summary>
    StorageRateLimited = 31,

    /// <summary>A file is too large for the storage. Carries the path. Arguments: <c>limit.bytes</c> when known.</summary>
    FileTooLargeForStorage = 32,

    // ------------------------------------------------------------------ connection (40-49)

    /// <summary>The storage became unreachable; the drive stays mounted and is being reconnected.</summary>
    ConnectionLost = 40,

    /// <summary>The storage is reachable again.</summary>
    ConnectionRestored = 41,

    /// <summary>The storage no longer accepts the saved sign-in; the user has to sign in again.</summary>
    SignInRequired = 42,

    // ------------------------------------------------------------------ locks and policies (50-59)

    /// <summary>A file could not be opened for writing because another user holds its lock or has it checked out. Carries the path. Arguments: <c>owner</c> when known.</summary>
    FileLockedByOther = 50,

    /// <summary>A program was refused by the process access policy. Carries the process and, when known, the path.</summary>
    ProcessAccessDenied = 51,

    /// <summary>
    /// A program's folder views filled the background listing-refresh queue beyond a warning mark.
    /// Carries the process. Arguments: <c>queue.length</c>.
    /// </summary>
    ListingRefreshOverloaded = 52,

    /// <summary>
    /// A quick copy, move or delete through the Explorer integration finished. Arguments:
    /// <c>operation</c> (<c>copy</c>, <c>move</c> or <c>delete</c>), <c>total</c>, <c>succeeded</c>,
    /// <c>failed</c>, <c>skipped</c>.
    /// </summary>
    QuickOperationCompleted = 53,

    /// <summary>
    /// One item of a quick copy, move or delete failed; the operation continues. Carries the path and the
    /// status. Arguments: <c>operation</c>.
    /// </summary>
    QuickOperationItemFailed = 54,

    /// <summary>
    /// With "file lock" on, a storage lock or a check-out could not be taken for a reason other than
    /// somebody else holding it; the file was opened without the lock, or the open failed. Carries the path
    /// and the status. Arguments: <c>operation</c> (<c>lock</c> or <c>check.out</c>).
    /// </summary>
    FileLockFailed = 55,

    /// <summary>
    /// A lock or check-out taken by this drive could not be released, or the check-in failed, after the
    /// last writing handle was closed and the file uploaded - when no status can reach the program any
    /// more. The item stays locked for other users of the storage until somebody releases it. Carries the
    /// path and the status. Arguments: <c>operation</c> (<c>unlock</c>, <c>check.in</c> or
    /// <c>undo.check.out</c>).
    /// </summary>
    FileLockReleaseFailed = 56,

    // ------------------------------------------------------------------ volume and mount (60-69)

    /// <summary>The drive was renamed in the file manager. Arguments: <c>label</c>. The engine stores the new label with the drive.</summary>
    VolumeLabelChanged = 60,

    /// <summary>The mount was lost without a request (driver stopped, mount point removed). Raised by the engine from <see cref="IMountedVolume.Dismounted"/>.</summary>
    UnexpectedDismount = 61,

    /// <summary>The file-system driver is missing, too old, or needs a restart of Windows. Raised by the engine at start.</summary>
    DriverProblem = 62,

    /// <summary>
    /// A disconnect was requested while files are open or uploads are pending; the user is asked whether to
    /// proceed. Arguments: <c>open.files</c>, <c>pending.uploads</c>.
    /// </summary>
    DriveInUseOnDisconnect = 63,
}

/// <summary>How prominently a notification is shown.</summary>
public enum NotificationSeverity
{
    /// <summary>
    /// For the activity list; no tray notification unless the kind says otherwise (the summary of a quick
    /// operation and "connection restored" are shown in the tray although nothing is wrong).
    /// </summary>
    Information = 0,

    /// <summary>A tray notification; nothing is lost.</summary>
    Warning = 1,

    /// <summary>A tray notification; something failed and may need the user.</summary>
    Error = 2,
}

/// <summary>What the user can do about a notification; the UI offers a button per flag.</summary>
[Flags]
public enum NotificationActions
{
    /// <summary>Nothing to do.</summary>
    None = 0,

    /// <summary>Retry the failed upload (<see cref="IVolumeMonitor.RetryUploadAsync"/>).</summary>
    RetryUpload = 1 << 0,

    /// <summary>Save the staged data to a local file (<see cref="IVolumeMonitor.SaveUploadCopyAsync"/>).</summary>
    SaveCopy = 1 << 1,

    /// <summary>Discard the staged data (<see cref="IVolumeMonitor.DiscardUploadAsync"/>).</summary>
    DiscardUpload = 1 << 2,

    /// <summary>Sign in to the storage again.</summary>
    SignIn = 1 << 3,

    /// <summary>Open the cache settings.</summary>
    OpenCacheSettings = 1 << 4,

    /// <summary>Open the folder that contains the item in the file manager.</summary>
    OpenFolder = 1 << 5,

    /// <summary>Open the process access settings of the drive, or answer the access question.</summary>
    ReviewProcessAccess = 1 << 6,

    /// <summary>Reconnect the drive.</summary>
    Reconnect = 1 << 7,

    /// <summary>Install or repair the file-system driver.</summary>
    FixDriver = 1 << 8,
}

/// <summary>
/// One notification from the engine to the user interface. Immutable and serialisable.
/// </summary>
/// <remarks>
/// A notification carries no display text. The UI looks up <see cref="MessageKey"/> in its resources and
/// fills the placeholders from the typed members (<see cref="Path"/>, <see cref="ProcessName"/>, ...) and
/// from <see cref="Arguments"/>. Argument keys are dot-separated lower-case words; values are invariant
/// text (numbers without grouping, times in ISO 8601).
/// </remarks>
public sealed record EngineNotification
{
    /// <summary>What happened.</summary>
    public required EngineNotificationKind Kind { get; init; }

    /// <summary>When.</summary>
    public required DateTimeOffset Timestamp { get; init; }

    /// <summary>
    /// How prominently to show it. <see cref="Create"/> fills in <see cref="GetDefaultSeverity"/> of the
    /// kind; a notification constructed directly defaults to <see cref="NotificationSeverity.Information"/>.
    /// </summary>
    public NotificationSeverity Severity { get; init; }

    /// <summary>The drive concerned; <see langword="null"/> for notifications about the application as a whole (cache disk, driver).</summary>
    public Guid? DriveId { get; init; }

    /// <summary>The seam path of the item concerned; <see langword="null"/> when there is none.</summary>
    public string? Path { get; init; }

    /// <summary>The image file name of the program concerned; <see langword="null"/> when there is none.</summary>
    public string? ProcessName { get; init; }

    /// <summary>The process id of the program concerned; <see langword="null"/> when there is none.</summary>
    public int? ProcessId { get; init; }

    /// <summary>The status behind the notification; <see langword="null"/> when there is none.</summary>
    public VfsStatus? Status { get; init; }

    /// <summary>The <see cref="PendingUpload.UploadId"/> the actions refer to; <see langword="null"/> when there is none.</summary>
    public long? UploadId { get; init; }

    /// <summary>What the user can do.</summary>
    public NotificationActions Actions { get; init; }

    /// <summary>Further placeholders, as listed for each kind. Never <see langword="null"/>; keys are ordinal.</summary>
    public IReadOnlyDictionary<string, string> Arguments { get; init; } =
        System.Collections.Frozen.FrozenDictionary<string, string>.Empty;

    /// <summary>
    /// The resource key of the notification's text: <c>notification.</c> followed by the dot-separated
    /// lower-case words of the kind, for example <c>notification.cache.disk.nearly.full</c>. The title uses
    /// the same key with <c>.title</c> appended (<see cref="FileSystemStringKeys.NotificationTitle"/>).
    /// </summary>
    [JsonIgnore]
    public string MessageKey => GetMessageKey(Kind);

    /// <summary>Returns the resource key for a kind; see <see cref="MessageKey"/>.</summary>
    /// <param name="kind">The kind.</param>
    /// <returns>A dot-separated lower-case key; <c>notification.unknown</c> for undefined values.</returns>
    public static string GetMessageKey(EngineNotificationKind kind) => kind switch
    {
        EngineNotificationKind.CacheDiskNearlyFull => "notification.cache.disk.nearly.full",
        EngineNotificationKind.CacheDiskFull => "notification.cache.disk.full",
        EngineNotificationKind.CacheFailure => "notification.cache.failure",
        EngineNotificationKind.UploadFailed => "notification.upload.failed",
        EngineNotificationKind.UploadKeptForRetry => "notification.upload.kept.for.retry",
        EngineNotificationKind.UploadDiscarded => "notification.upload.discarded",
        EngineNotificationKind.UploadConflictKeptBoth => "notification.upload.conflict.kept.both",
        EngineNotificationKind.UploadConflictNeedsDecision => "notification.upload.conflict.needs.decision",
        EngineNotificationKind.PendingUploadsRecovered => "notification.pending.uploads.recovered",
        EngineNotificationKind.UploadRecovered => "notification.upload.recovered",
        EngineNotificationKind.DownloadFailed => "notification.download.failed",
        EngineNotificationKind.ContentBlockedByStorage => "notification.content.blocked.by.storage",
        EngineNotificationKind.RemoteFileChangedDuringRead => "notification.remote.file.changed.during.read",
        EngineNotificationKind.StorageQuotaExceeded => "notification.storage.quota.exceeded",
        EngineNotificationKind.StorageRateLimited => "notification.storage.rate.limited",
        EngineNotificationKind.FileTooLargeForStorage => "notification.file.too.large.for.storage",
        EngineNotificationKind.ConnectionLost => "notification.connection.lost",
        EngineNotificationKind.ConnectionRestored => "notification.connection.restored",
        EngineNotificationKind.SignInRequired => "notification.sign.in.required",
        EngineNotificationKind.FileLockedByOther => "notification.file.locked.by.other",
        EngineNotificationKind.ProcessAccessDenied => "notification.process.access.denied",
        EngineNotificationKind.ListingRefreshOverloaded => "notification.listing.refresh.overloaded",
        EngineNotificationKind.QuickOperationCompleted => "notification.quick.operation.completed",
        EngineNotificationKind.QuickOperationItemFailed => "notification.quick.operation.item.failed",
        EngineNotificationKind.FileLockFailed => "notification.file.lock.failed",
        EngineNotificationKind.FileLockReleaseFailed => "notification.file.lock.release.failed",
        EngineNotificationKind.VolumeLabelChanged => "notification.volume.label.changed",
        EngineNotificationKind.UnexpectedDismount => "notification.unexpected.dismount",
        EngineNotificationKind.DriverProblem => "notification.driver.problem",
        EngineNotificationKind.DriveInUseOnDisconnect => "notification.drive.in.use.on.disconnect",
        _ => "notification.unknown",
    };

    /// <summary>Returns how prominently a kind is shown unless the sender decides otherwise.</summary>
    /// <param name="kind">The kind.</param>
    /// <returns>
    /// <see cref="NotificationSeverity.Error"/> for losses and failures that need the user,
    /// <see cref="NotificationSeverity.Warning"/> for conditions the user should know about,
    /// <see cref="NotificationSeverity.Information"/> for the rest.
    /// </returns>
    public static NotificationSeverity GetDefaultSeverity(EngineNotificationKind kind) => kind switch
    {
        EngineNotificationKind.CacheDiskFull or
        EngineNotificationKind.CacheFailure or
        EngineNotificationKind.UploadKeptForRetry or
        EngineNotificationKind.UploadDiscarded or
        EngineNotificationKind.UploadConflictNeedsDecision or
        EngineNotificationKind.DownloadFailed or
        EngineNotificationKind.StorageQuotaExceeded or
        EngineNotificationKind.FileTooLargeForStorage or
        EngineNotificationKind.SignInRequired or
        EngineNotificationKind.UnexpectedDismount or
        EngineNotificationKind.DriverProblem => NotificationSeverity.Error,

        EngineNotificationKind.CacheDiskNearlyFull or
        EngineNotificationKind.UploadConflictKeptBoth or
        EngineNotificationKind.PendingUploadsRecovered or
        EngineNotificationKind.ContentBlockedByStorage or
        EngineNotificationKind.RemoteFileChangedDuringRead or
        EngineNotificationKind.StorageRateLimited or
        EngineNotificationKind.ConnectionLost or
        EngineNotificationKind.FileLockedByOther or
        EngineNotificationKind.ProcessAccessDenied or
        EngineNotificationKind.ListingRefreshOverloaded or
        EngineNotificationKind.QuickOperationItemFailed or
        EngineNotificationKind.FileLockFailed or
        EngineNotificationKind.FileLockReleaseFailed or
        EngineNotificationKind.DriveInUseOnDisconnect => NotificationSeverity.Warning,

        _ => NotificationSeverity.Information,
    };

    /// <summary>Creates a notification with the current time and the kind's default severity.</summary>
    /// <param name="kind">What happened.</param>
    /// <param name="driveId">The drive concerned, if any.</param>
    /// <param name="timeProvider">The clock; <see langword="null"/> uses the system clock.</param>
    /// <returns>A notification to be completed with a <see langword="with"/> expression.</returns>
    public static EngineNotification Create(EngineNotificationKind kind, Guid? driveId = null, TimeProvider? timeProvider = null) => new()
    {
        Kind = kind,
        Timestamp = (timeProvider ?? TimeProvider.System).GetUtcNow(),
        Severity = GetDefaultSeverity(kind),
        DriveId = driveId,
    };
}
