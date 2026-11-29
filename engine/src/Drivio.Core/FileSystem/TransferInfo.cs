using System.Text.Json.Serialization;

namespace Drivio.Core.FileSystem;

/// <summary>The direction of a transfer between the storage and the local machine.</summary>
public enum TransferDirection
{
    /// <summary>From the storage into the local cache or a local download.</summary>
    Download = 0,

    /// <summary>From local staging or a local upload to the storage.</summary>
    Upload = 1,
}

/// <summary>The life cycle of one transfer.</summary>
public enum TransferState
{
    /// <summary>Waiting for a free transfer slot.</summary>
    Queued = 0,

    /// <summary>A deferred upload waiting for its delay to pass (see <see cref="VolumeWriteOptions.DeferredDelay"/>).</summary>
    Delayed = 1,

    /// <summary>Bytes are moving.</summary>
    Running = 2,

    /// <summary>An attempt failed; waiting for the pause before the next attempt.</summary>
    Retrying = 3,

    /// <summary>Finished successfully. Final.</summary>
    Completed = 4,

    /// <summary>Finished unsuccessfully after all attempts; see <see cref="TransferInfo.ErrorStatus"/>. Final.</summary>
    Failed = 5,

    /// <summary>Stopped before completion; see <see cref="TransferInfo.StopReason"/>. Final.</summary>
    Cancelled = 6,
}

/// <summary>Why a transfer ended before it completed, or that it did not.</summary>
public enum TransferStopReason
{
    /// <summary>The transfer has not been stopped (it is waiting or running), or it failed on its own.</summary>
    None = 0,

    /// <summary>The transfer completed.</summary>
    Completed = 1,

    /// <summary>The last handle that needed the data was closed.</summary>
    HandleClosed = 2,

    /// <summary>The remote file changed; what was being downloaded is no longer current.</summary>
    RemoteChanged = 3,

    /// <summary>The file was deleted.</summary>
    Deleted = 4,

    /// <summary>The file's length was changed locally.</summary>
    Resized = 5,

    /// <summary>
    /// A reader moved to a position outside the range being downloaded, and the download was restarted
    /// there.
    /// </summary>
    Repositioned = 6,

    /// <summary>The file was written again while its upload was waiting or running; a new upload follows.</summary>
    WrittenAgain = 7,

    /// <summary>
    /// A rename put this file in the place of another one that had a waiting upload; the two uploads were
    /// merged into one.
    /// </summary>
    MergedByRename = 8,

    /// <summary>The user cancelled the transfer.</summary>
    UserCancelled = 9,

    /// <summary>All transfers of the drive were stopped because the drive is disconnecting.</summary>
    DriveStopping = 10,
}

/// <summary>
/// The state of one upload or download, as shown in the transfer display. Immutable; every change produces
/// a new instance with the same <see cref="TransferId"/>, delivered through
/// <see cref="IVolumeObserver.OnTransferChanged"/>.
/// </summary>
public sealed record TransferInfo
{
    /// <summary>Identifies the transfer within the drive for the lifetime of the volume object; positive, never reused.</summary>
    public required long TransferId { get; init; }

    /// <summary>The drive.</summary>
    public required Guid DriveId { get; init; }

    /// <summary>Upload or download.</summary>
    public required TransferDirection Direction { get; init; }

    /// <summary>The seam path of the file in stored spelling, as of the latest state.</summary>
    public required string Path { get; init; }

    /// <summary>
    /// The item's original name in the storage when it differs from the last component of
    /// <see cref="Path"/>; otherwise <see langword="null"/>.
    /// </summary>
    public string? RemoteName { get; init; }

    /// <summary>The current state.</summary>
    public TransferState State { get; init; }

    /// <summary>
    /// Bytes the transfer has to move in total: the file size for an upload, the length of the requested
    /// range (read-ahead included) for a download; <see langword="null"/> when not known in advance.
    /// </summary>
    public long? TotalBytes { get; init; }

    /// <summary>Bytes moved so far in the current attempt. Not above <see cref="TotalBytes"/> when that is known.</summary>
    public long TransferredBytes { get; init; }

    /// <summary>Current speed in bytes per second, averaged over the last few seconds; 0 when not running.</summary>
    public long BytesPerSecond { get; init; }

    /// <summary>Number of failed attempts so far, over all rounds. 0 while the first attempt runs.</summary>
    public int RetryCount { get; init; }

    /// <summary>The current round of attempts, starting at 1 (see <see cref="UploadRetryPolicy.Rounds"/>). Always 1 for downloads.</summary>
    public int Round { get; init; } = 1;

    /// <summary>
    /// The status of the last failed attempt; <see langword="null"/> when no attempt failed. Final for
    /// <see cref="TransferState.Failed"/>.
    /// </summary>
    public VfsStatus? ErrorStatus { get; init; }

    /// <summary>
    /// Diagnostic text of the last failure as reported by the storage, for the detail line of the display;
    /// <see langword="null"/> when none. Not localised; contains no secret.
    /// </summary>
    public string? ErrorMessage { get; init; }

    /// <summary>Why the transfer was stopped; <see cref="TransferStopReason.None"/> while it is alive or when it failed.</summary>
    public TransferStopReason StopReason { get; init; }

    /// <summary>The process whose request caused the transfer; 0 when unknown or caused by the engine.</summary>
    public int ProcessId { get; init; }

    /// <summary>That process's image file name; <see langword="null"/> when unknown.</summary>
    public string? ProcessName { get; init; }

    /// <summary>When the transfer was created.</summary>
    public DateTimeOffset QueuedAt { get; init; }

    /// <summary>When the first byte of the first attempt moved; <see langword="null"/> before that.</summary>
    public DateTimeOffset? StartedAt { get; init; }

    /// <summary>When the transfer reached a final state; <see langword="null"/> before that.</summary>
    public DateTimeOffset? CompletedAt { get; init; }

    /// <summary>True when the state is final (<see cref="TransferState.Completed"/>, <see cref="TransferState.Failed"/> or <see cref="TransferState.Cancelled"/>).</summary>
    [JsonIgnore]
    public bool IsFinished => State is TransferState.Completed or TransferState.Failed or TransferState.Cancelled;

    /// <summary>
    /// The completed fraction from 0 to 1; <see langword="null"/> when <see cref="TotalBytes"/> is unknown.
    /// An empty transfer reports 1.
    /// </summary>
    [JsonIgnore]
    public double? Progress => TotalBytes switch
    {
        null => null,
        <= 0 => 1.0,
        long total => Math.Clamp((double)TransferredBytes / total, 0.0, 1.0),
    };
}

/// <summary>The save state of a file that has changes the storage does not have yet.</summary>
public enum PendingUploadState
{
    /// <summary>The file is open for writing and has unsent changes; nothing is queued yet.</summary>
    Editing = 0,

    /// <summary>Released by the program and waiting for a transfer slot.</summary>
    Queued = 1,

    /// <summary>Released by the program and waiting for the deferred-upload delay.</summary>
    Delayed = 2,

    /// <summary>Being uploaded.</summary>
    Uploading = 3,

    /// <summary>An attempt failed; another one follows.</summary>
    Retrying = 4,

    /// <summary>
    /// All attempts failed. The data is kept in staging and nothing further happens until the user (or a
    /// reconnect) retries, saves a copy, or discards it.
    /// </summary>
    Failed = 5,

    /// <summary>
    /// The remote file changed in the meantime and <see cref="UploadConflictPolicy.Fail"/> is in force; kept
    /// like <see cref="Failed"/>.
    /// </summary>
    Conflict = 6,

    /// <summary>The changes are stored remotely. Final; the record is removed after this report.</summary>
    Completed = 7,

    /// <summary>The changes were thrown away (the file was deleted, or the user discarded them). Final; the record is removed after this report.</summary>
    Discarded = 8,
}

/// <summary>Why a file entered the set of files with unsent changes. Informational.</summary>
[Flags]
public enum PendingUploadCauses
{
    /// <summary>Not recorded.</summary>
    None = 0,

    /// <summary>It was created, or opened in a way that empties it.</summary>
    CreatedOrOverwritten = 1 << 0,

    /// <summary>Its length was changed.</summary>
    Resized = 1 << 1,

    /// <summary>Data was written to it.</summary>
    Written = 1 << 2,

    /// <summary>It was recovered from staging after a crash or an unclean disconnect.</summary>
    Recovered = 1 << 3,

    /// <summary>Its last-write time is to be stored remotely.</summary>
    TimeChanged = 1 << 4,
}

/// <summary>
/// One file whose current content exists only locally: the durable record behind "pending uploads" and the
/// save state of a file. Survives restarts of the host (the record and the staged data are stored in the
/// drive's cache folder). Immutable; every change produces a new instance with the same
/// <see cref="UploadId"/>, delivered through <see cref="IVolumeObserver.OnPendingUploadChanged"/>.
/// </summary>
public sealed record PendingUpload
{
    /// <summary>Identifies the record within the drive, across restarts; positive, never reused.</summary>
    public required long UploadId { get; init; }

    /// <summary>The drive.</summary>
    public required Guid DriveId { get; init; }

    /// <summary>The current state.</summary>
    public required PendingUploadState State { get; init; }

    /// <summary>The seam path of the file in stored spelling (its Windows name), as of the latest state.</summary>
    public required string Path { get; init; }

    /// <summary>The name the file has, or will get, in the storage; equal to the last component of <see cref="Path"/> unless the name had to be substituted.</summary>
    public required string RemoteName { get; init; }

    /// <summary>The storage's identifier of the parent folder, as opaque text; <see langword="null"/> when the parent itself does not exist remotely yet.</summary>
    public string? RemoteParentId { get; init; }

    /// <summary>The storage's identifier of the file being replaced, as opaque text; <see langword="null"/> for a file that does not exist remotely yet.</summary>
    public string? RemoteItemId { get; init; }

    /// <summary>
    /// The version marker of the remote file the local changes are based on (for conflict detection), as
    /// opaque text; <see langword="null"/> for a new file or a storage without version markers.
    /// </summary>
    public string? BaseVersion { get; init; }

    /// <summary>Size of the staged content in bytes.</summary>
    public long LocalSize { get; init; }

    /// <summary>Size of the remote file the changes are based on; <see langword="null"/> for a new file.</summary>
    public long? RemoteSize { get; init; }

    /// <summary>Last-write time of the staged content.</summary>
    public DateTimeOffset LocalModifiedTime { get; init; }

    /// <summary>Last-write time of the remote file the changes are based on; <see langword="null"/> for a new file.</summary>
    public DateTimeOffset? RemoteModifiedTime { get; init; }

    /// <summary>Bytes of the current upload attempt already sent.</summary>
    public long UploadedBytes { get; init; }

    /// <summary>The process that made the changes; 0 when unknown.</summary>
    public int ProcessId { get; init; }

    /// <summary>That process's image file name; <see langword="null"/> when unknown.</summary>
    public string? ProcessName { get; init; }

    /// <summary>How the file came to have unsent changes.</summary>
    public PendingUploadCauses Causes { get; init; }

    /// <summary>When the record was created.</summary>
    public DateTimeOffset AddedAt { get; init; }

    /// <summary>When the latest upload attempt started; <see langword="null"/> before the first.</summary>
    public DateTimeOffset? UploadStartedAt { get; init; }

    /// <summary>When the upload completed or finally failed; <see langword="null"/> before that.</summary>
    public DateTimeOffset? UploadFinishedAt { get; init; }

    /// <summary>Number of failed attempts so far, over all rounds and across restarts.</summary>
    public int RetryCount { get; init; }

    /// <summary>The status of the last failed attempt; <see langword="null"/> when none failed.</summary>
    public VfsStatus? ErrorStatus { get; init; }

    /// <summary>Diagnostic text of the last failure, as for <see cref="TransferInfo.ErrorMessage"/>.</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>The <see cref="TransferInfo.TransferId"/> of the upload currently working on this record; <see langword="null"/> when none is.</summary>
    public long? TransferId { get; init; }

    /// <summary>True when the record waits for a decision (<see cref="PendingUploadState.Failed"/> or <see cref="PendingUploadState.Conflict"/>).</summary>
    [JsonIgnore]
    public bool NeedsAttention => State is PendingUploadState.Failed or PendingUploadState.Conflict;

    /// <summary>True when the record is final and about to be removed.</summary>
    [JsonIgnore]
    public bool IsFinished => State is PendingUploadState.Completed or PendingUploadState.Discarded;
}
