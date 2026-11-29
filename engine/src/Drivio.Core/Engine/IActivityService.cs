using System.Text.Json.Serialization;
using Drivio.Core.Drives;
using Drivio.Core.FileSystem;
using Drivio.Core.Security;

namespace Drivio.Core.Engine;

/// <summary>The kinds of live data an activity subscription can carry.</summary>
[Flags]
[JsonConverter(typeof(JsonStringEnumConverter<ActivityStreams>))]
public enum ActivityStreams
{
    /// <summary>Nothing.</summary>
    None = 0,

    /// <summary>Periodic snapshots of every drive: open files with their processes, read and write marks, positions and speeds - the list of the process monitor.</summary>
    Snapshots = 1 << 0,

    /// <summary>The single operations of programs as they finish - the log of the process monitor. Only produced for drives with process monitoring on.</summary>
    FileOperations = 1 << 1,

    /// <summary>Every change of every upload and download: state, progress, speed, retries, failure.</summary>
    Transfers = 1 << 2,

    /// <summary>Every change of the save state of files with unsent changes - the pending-uploads view.</summary>
    PendingUploads = 1 << 3,

    /// <summary>Everything.</summary>
    All = Snapshots | FileOperations | Transfers | PendingUploads,
}

/// <summary>What an activity subscription wants.</summary>
public sealed record ActivitySubscription
{
    /// <summary>The streams. Default transfers and pending uploads.</summary>
    public ActivityStreams Streams { get; init; } = ActivityStreams.Transfers | ActivityStreams.PendingUploads;

    /// <summary>Limit the subscription to one drive; <see langword="null"/> (the default) for all drives.</summary>
    public Guid? DriveId { get; init; }

    /// <summary>
    /// The shortest time between two batches. Default
    /// <see cref="EngineLimits.DefaultTransferProgressIntervalMilliseconds"/>; values below
    /// <see cref="MinIntervalMilliseconds"/> are raised to it. Everything that happens within one interval
    /// arrives in one batch.
    /// </summary>
    public int IntervalMilliseconds { get; init; } = EngineLimits.DefaultTransferProgressIntervalMilliseconds;

    /// <summary>When true (the default), the first batch carries the current state of the subscribed streams: a snapshot per drive, every unfinished transfer, every pending upload.</summary>
    public bool IncludeCurrentState { get; init; } = true;

    /// <summary>The largest number of file operations per batch; what exceeds it is dropped and counted in <see cref="ActivityBatch.DroppedFileOperations"/>. Default 500.</summary>
    public int MaxFileOperationsPerBatch { get; init; } = 500;

    /// <summary>The smallest accepted <see cref="IntervalMilliseconds"/>: 100.</summary>
    public const int MinIntervalMilliseconds = 100;
}

/// <summary>What happened on the drives during one interval of an activity subscription.</summary>
/// <remarks>
/// Immutable and serialisable. A transfer or a pending upload appears with its latest state only; its final
/// state is always delivered (<see cref="TransferInfo.IsFinished"/>, <see cref="PendingUpload.IsFinished"/>).
/// File operations are in the order they finished.
/// </remarks>
public sealed record ActivityBatch
{
    /// <summary>The subscription the batch belongs to.</summary>
    public long SubscriptionId { get; init; }

    /// <summary>The position of the batch in its subscription, starting at 1; a gap means lost batches.</summary>
    public long Sequence { get; init; }

    /// <summary>When the batch was closed (UTC).</summary>
    public DateTimeOffset TimestampUtc { get; init; }

    /// <summary>True for the first batch of a subscription that asked for the current state.</summary>
    public bool IsInitial { get; init; }

    /// <summary>One snapshot per drive that is mounted (<see cref="ActivityStreams.Snapshots"/>). Never <see langword="null"/>.</summary>
    public IReadOnlyList<DriveActivitySnapshot> Snapshots { get; init; } = [];

    /// <summary>The operations that finished (<see cref="ActivityStreams.FileOperations"/>). Never <see langword="null"/>.</summary>
    public IReadOnlyList<FileActivity> FileOperations { get; init; } = [];

    /// <summary>The number of file operations left out of this batch because it was full.</summary>
    public int DroppedFileOperations { get; init; }

    /// <summary>The transfers that changed (<see cref="ActivityStreams.Transfers"/>). Never <see langword="null"/>.</summary>
    public IReadOnlyList<TransferInfo> Transfers { get; init; } = [];

    /// <summary>The pending uploads that changed (<see cref="ActivityStreams.PendingUploads"/>). Never <see langword="null"/>.</summary>
    public IReadOnlyList<PendingUpload> PendingUploads { get; init; } = [];
}

/// <summary>Receives the batches of an activity subscription.</summary>
public interface IActivityObserver
{
    /// <summary>
    /// A batch is ready. Called on an arbitrary thread, one batch at a time and in sequence order for one
    /// subscription. The implementation returns quickly and does not throw; a slow observer delays its own
    /// subscription only.
    /// </summary>
    /// <param name="batch">The batch; never <see langword="null"/>.</param>
    void OnActivity(ActivityBatch batch);
}

/// <summary>Why pending uploads are being saved.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SaveReason>))]
public enum SaveReason
{
    /// <summary>Nothing is being saved.</summary>
    None = 0,

    /// <summary>One or more drives are being disconnected.</summary>
    Disconnect = 1,

    /// <summary>The application is exiting.</summary>
    Exit = 2,

    /// <summary>The application lock disconnects the drives.</summary>
    Lock = 3,

    /// <summary>The Windows session is ending or Windows is shutting down.</summary>
    SessionEnding = 4,

    /// <summary>A change of the settings, of a drive or an import reconnects drives.</summary>
    Reconfiguration = 5,
}

/// <summary>The saving state of one drive.</summary>
public sealed record DriveSaveStatus
{
    /// <summary>The drive.</summary>
    public required Guid DriveId { get; init; }

    /// <summary>The drive's name.</summary>
    public required string Name { get; init; }

    /// <summary>Files still waiting to be uploaded.</summary>
    public int PendingUploads { get; init; }

    /// <summary>Of those, files whose upload finally failed; they will not get further by waiting.</summary>
    public int FailedUploads { get; init; }

    /// <summary>Bytes still to send.</summary>
    public long PendingBytes { get; init; }

    /// <summary>The file being uploaded right now (path inside the drive); <see langword="null"/> when none.</summary>
    public string? CurrentPath { get; init; }
}

/// <summary>
/// The "saving" state: drives that are about to be taken away still have changes the storage does not have,
/// and the engine is uploading them first. The data of the saving screen.
/// </summary>
public sealed record SaveStatus
{
    /// <summary>The status when nothing is being saved.</summary>
    public static SaveStatus Idle { get; } = new();

    /// <summary>Why. <see cref="SaveReason.None"/> when nothing is being saved.</summary>
    public SaveReason Reason { get; init; }

    /// <summary>The drives being saved, in list order. Never <see langword="null"/>; empty when nothing is being saved.</summary>
    public IReadOnlyList<DriveSaveStatus> Drives { get; init; } = [];

    /// <summary>Files still waiting, over all drives.</summary>
    public int PendingUploads { get; init; }

    /// <summary>Bytes still to send, over all drives.</summary>
    public long PendingBytes { get; init; }

    /// <summary>Bytes sent since saving started.</summary>
    public long SentBytes { get; init; }

    /// <summary>The sum of the current upload speeds in bytes per second.</summary>
    public long BytesPerSecond { get; init; }

    /// <summary>Since when saving runs (UTC); <see langword="null"/> when nothing is being saved.</summary>
    public DateTimeOffset? StartedUtc { get; init; }

    /// <summary>When the engine stops waiting by itself and leaves the rest for later (UTC); <see langword="null"/> when it waits without limit.</summary>
    public DateTimeOffset? DeadlineUtc { get; init; }

    /// <summary>True when the wait can be cancelled so that the drives stay connected (not while the Windows session is ending).</summary>
    public bool CanCancel { get; init; }

    /// <summary>True while something is being saved.</summary>
    [JsonIgnore]
    public bool IsSaving => Reason != SaveReason.None;
}

/// <summary>What the user decides while pending uploads are being saved.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SaveDecision>))]
public enum SaveDecision
{
    /// <summary>Stop waiting and go on with the disconnect or exit. What is not uploaded stays in the upload journal and is sent at the next connection. Nothing is lost.</summary>
    LeaveForLater = 0,

    /// <summary>Call the disconnect or exit off: the drives stay connected and the uploads continue.</summary>
    Cancel = 1,
}

/// <summary>The outcome of an action on a transfer or a pending upload.</summary>
public sealed record ActivityActionResult
{
    /// <summary>The result of an action that succeeded.</summary>
    public static ActivityActionResult Success { get; } = new();

    /// <summary>The status the drive's file system answered with. <see cref="VfsStatus.Success"/> when the action was carried out.</summary>
    public VfsStatus Status { get; init; } = VfsStatus.Success;

    /// <summary>The failure when the engine itself refused or could not route the action (unknown drive, drive not connected, application locked); <see langword="null"/> otherwise.</summary>
    public EngineError? Error { get; init; }

    /// <summary>True when the action was carried out.</summary>
    [JsonIgnore]
    public bool Succeeded => Error is null && Status == VfsStatus.Success;
}

/// <summary>The outcome of an action on several pending uploads.</summary>
/// <param name="Started">Uploads for which a new round of attempts was started.</param>
/// <param name="Skipped">Records left alone because they are being edited or already uploading.</param>
/// <param name="Error">The failure when the action as a whole was refused; otherwise <see langword="null"/>.</param>
public sealed record ActivityBatchResult(int Started, int Skipped, EngineError? Error = null);

/// <summary>
/// What is going on on the drives, live: which program has which file open, uploads and downloads, files
/// with changes that are not uploaded yet - and the actions the user can take on them. Also the "saving"
/// state of a disconnect or exit that waits for uploads.
/// </summary>
/// <remarks>
/// <para><b>Sources.</b> The service forwards what the mounted volumes report
/// (<see cref="IVolumeMonitor"/>, <see cref="IVolumeObserver"/>) and adds routing by drive. Drives that are
/// not mounted have no activity; their pending uploads of an earlier session become visible when they
/// connect.</para>
/// <para><b>Volume.</b> Live data flows only to subscriptions (<see cref="SubscribeAsync"/>), batched by
/// interval, so that a client that shows nothing costs nothing. The drive rows get their counters and
/// read / write marks from <see cref="DriveStatus"/> without a subscription.</para>
/// <para><b>Lock.</b> While the application is locked, subscriptions that include
/// <see cref="ActivityStreams.Snapshots"/> or <see cref="ActivityStreams.FileOperations"/> deliver nothing
/// (<see cref="GuardedOperation.ViewProcessMonitor"/>), and the actions on transfers and uploads are refused
/// with <see cref="EngineErrorKind.AppLocked"/> (<see cref="GuardedOperation.ManageCacheAndUploads"/>). The
/// saving state stays visible and can be resolved.</para>
/// <para><b>Threading and errors.</b> All members are thread-safe. Observers and
/// <see cref="SaveStatusChanged"/> are called on arbitrary threads. Outcomes are returned, not thrown. See
/// <see cref="IDrivioEngine"/> for the exceptions common to all members.</para>
/// </remarks>
public interface IActivityService
{
    /// <summary>The saving state right now. A snapshot; never <see langword="null"/>; never blocks.</summary>
    SaveStatus SaveStatus { get; }

    /// <summary>
    /// Raised when saving starts, at most twice per second while it progresses, and when it ends (with
    /// <see cref="SaveStatus.Idle"/>). Every attached client receives it, so that whichever window is open
    /// shows the saving screen.
    /// </summary>
    event EventHandler<EngineEventArgs<SaveStatus>>? SaveStatusChanged;

    /// <summary>Starts a stream of activity batches.</summary>
    /// <param name="subscription">What to deliver; <see langword="null"/> for transfers and pending uploads of all drives.</param>
    /// <param name="observer">Receives the batches; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the call, not the subscription.</param>
    /// <returns>The subscription; dispose it to stop the stream. After disposal has completed no further batch reaches the observer. A subscription also ends when the engine stops.</returns>
    ValueTask<IAsyncDisposable> SubscribeAsync(ActivitySubscription? subscription, IActivityObserver observer, CancellationToken cancellationToken);

    /// <summary>Returns what is going on right now, once.</summary>
    /// <param name="driveId">The drive; <see langword="null"/> for every mounted drive.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>One snapshot per mounted drive asked for, in list order; empty when none is mounted or the application is locked. Never <see langword="null"/>.</returns>
    ValueTask<IReadOnlyList<DriveActivitySnapshot>> GetSnapshotsAsync(Guid? driveId, CancellationToken cancellationToken);

    /// <summary>Returns the transfers that are not finished.</summary>
    /// <param name="driveId">The drive; <see langword="null"/> for every mounted drive.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The transfers, oldest first per drive; empty when none. Never <see langword="null"/>.</returns>
    ValueTask<IReadOnlyList<TransferInfo>> GetTransfersAsync(Guid? driveId, CancellationToken cancellationToken);

    /// <summary>Returns every file with changes that are not uploaded yet, failed ones included.</summary>
    /// <param name="driveId">The drive; <see langword="null"/> for every mounted drive.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The records, oldest first per drive; empty when none. Never <see langword="null"/>.</returns>
    ValueTask<IReadOnlyList<PendingUpload>> GetPendingUploadsAsync(Guid? driveId, CancellationToken cancellationToken);

    /// <summary>Cancels a transfer. A cancelled upload stays as a failed pending upload; nothing is discarded.</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="transferId">The transfer (<see cref="TransferInfo.TransferId"/>).</param>
    /// <param name="cancellationToken">Cancels the wait for the transfer to stop.</param>
    /// <returns>
    /// Success, or a status: <see cref="VfsStatus.ObjectNameNotFound"/> (no unfinished transfer has that id);
    /// or an engine error: <see cref="EngineErrorKind.DriveNotFound"/>, <see cref="EngineErrorKind.NotConnected"/>,
    /// <see cref="EngineErrorKind.AppLocked"/>.
    /// </returns>
    ValueTask<ActivityActionResult> CancelTransferAsync(Guid driveId, long transferId, CancellationToken cancellationToken);

    /// <summary>Starts a new round of upload attempts for a pending upload that failed or is waiting. Returns when the upload is queued; its progress arrives through subscriptions.</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="uploadId">The record (<see cref="PendingUpload.UploadId"/>).</param>
    /// <param name="conflictPolicy">For a record held back by a conflict: keep both versions or overwrite the remote one; <see langword="null"/> uses the drive's policy.</param>
    /// <param name="cancellationToken">Cancels the request, not the upload it started.</param>
    /// <returns>
    /// Success, or a status: <see cref="VfsStatus.ObjectNameNotFound"/>, <see cref="VfsStatus.InvalidDeviceState"/>
    /// (being edited or already uploading), <see cref="VfsStatus.MediaWriteProtected"/>; or an engine error
    /// as for <see cref="CancelTransferAsync"/>.
    /// </returns>
    ValueTask<ActivityActionResult> RetryUploadAsync(Guid driveId, long uploadId, UploadConflictPolicy? conflictPolicy, CancellationToken cancellationToken);

    /// <summary>Starts a new round of attempts for every failed pending upload.</summary>
    /// <param name="driveId">The drive; <see langword="null"/> for every mounted drive.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>How many uploads were started and how many were left alone; an error when the application is locked.</returns>
    ValueTask<ActivityBatchResult> RetryAllUploadsAsync(Guid? driveId, CancellationToken cancellationToken);

    /// <summary>Throws the unsent changes of a pending upload away: the file reverts to its remote version, or disappears if it never existed remotely. Cannot be undone.</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="uploadId">The record.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// Success, or a status: <see cref="VfsStatus.ObjectNameNotFound"/>, <see cref="VfsStatus.SharingViolation"/>
    /// (a program has the file open); or an engine error as for <see cref="CancelTransferAsync"/>.
    /// </returns>
    ValueTask<ActivityActionResult> DiscardUploadAsync(Guid driveId, long uploadId, CancellationToken cancellationToken);

    /// <summary>Writes the staged content of a pending upload to a local file the user chose, so that the data is safe whatever happens to the upload. The record is not changed.</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="uploadId">The record.</param>
    /// <param name="destinationPath">The absolute path of the file to create, outside the drives of this product; an existing file is replaced. Must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the copy; a partial file is removed.</param>
    /// <returns>
    /// Success, or a status: <see cref="VfsStatus.ObjectNameNotFound"/>, <see cref="VfsStatus.ObjectPathNotFound"/>,
    /// <see cref="VfsStatus.AccessDenied"/>, <see cref="VfsStatus.DiskFull"/>, <see cref="VfsStatus.FileCorrupt"/>;
    /// or an engine error as for <see cref="CancelTransferAsync"/>.
    /// </returns>
    ValueTask<ActivityActionResult> SaveUploadCopyAsync(Guid driveId, long uploadId, string destinationPath, CancellationToken cancellationToken);

    /// <summary>Reads the saving state from the engine.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The state; <see cref="SaveStatus.Idle"/> when nothing is being saved.</returns>
    ValueTask<SaveStatus> GetSaveStatusAsync(CancellationToken cancellationToken);

    /// <summary>Ends the saving state by the user's decision.</summary>
    /// <param name="decision">Leave the rest for later, or call the disconnect or exit off.</param>
    /// <param name="driveIds">The drives the decision is for; <see langword="null"/> for every drive that is being saved.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>
    /// Success (also when nothing was being saved), or <see cref="EngineErrorKind.NotSupported"/> for
    /// <see cref="SaveDecision.Cancel"/> when <see cref="SaveStatus.CanCancel"/> is false. Allowed while locked.
    /// </returns>
    ValueTask<EngineResult> ResolveSavingAsync(SaveDecision decision, IReadOnlyList<Guid>? driveIds, CancellationToken cancellationToken);
}
