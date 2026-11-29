using Drivio.Core.FileSystem;
using Drivio.Vfs.Content;
using Drivio.Vfs.Metadata;
using Drivio.Vfs.Monitoring;

namespace Drivio.Vfs.Upload;

/// <summary>
/// One file with unsent changes, live: its durable data, its node and staged content, and the scheduling
/// state of its upload. <see cref="Gate"/> guards the mutable members; <see cref="RunGate"/> makes sure only
/// one upload of the record runs at a time.
/// </summary>
internal sealed class UploadRecord
{
    public UploadRecord(UploadRecordData data)
    {
        Data = data;
    }

    public Lock Gate { get; } = new();

    public SemaphoreSlim RunGate { get; } = new(1, 1);

    public long UploadId => Data.UploadId;

    /// <summary>The durable data; changed under <see cref="Gate"/> and saved to the journal.</summary>
    public UploadRecordData Data { get; }

    /// <summary>The file on the volume; <see langword="null"/> for a recovered record whose folder is gone.</summary>
    public VfsNode? Node { get; set; }

    public StagedContent? Staged { get; set; }

    /// <summary>Rounds of attempts used since the content last changed.</summary>
    public int RoundsUsed { get; set; }

    /// <summary>The staged generation the last successful upload sent; -1 before the first.</summary>
    public long UploadedGeneration { get; set; } = -1;

    /// <summary>When a deferred upload is due (timestamp of the volume's clock); <see langword="null"/> when none is waiting.</summary>
    public long? DueAt { get; set; }

    /// <summary>True while an upload run is queued for the background worker.</summary>
    public bool Queued { get; set; }

    /// <summary>The transfer that is working on the record or waiting for it.</summary>
    public TransferTracker.Transfer? Transfer { get; set; }

    /// <summary>Cancels the running upload (user cancel, discard, delete, volume stop).</summary>
    public CancellationTokenSource? RunCancellation { get; set; }

    /// <summary>The conflict resolution chosen for the next run by a retry; <see langword="null"/> uses the drive's policy.</summary>
    public UploadConflictPolicy? ConflictOverride { get; set; }

    /// <summary>True once the record reached a final state.</summary>
    public bool Finished { get; set; }

    /// <summary>True when the last failure was final for this cycle (all rounds used).</summary>
    public bool NeedsAttention => Data.State is PendingUploadState.Failed or PendingUploadState.Conflict;

    /// <summary>The item as stored by the last successful upload, while the record lives on (file still open or written again).</summary>
    public Drivio.Core.Storage.StorageItem? LastUploadedItem { get; set; }

    /// <summary>The name the local version got when a conflict was resolved by keeping both versions.</summary>
    public string? ConflictName { get; set; }

    /// <summary>True once a round of this record failed (a later success is reported as "recovered").</summary>
    public bool EverFailedRound { get; set; }

    /// <summary>True when the in-memory state has changes that the journal does not have yet.</summary>
    public bool JournalDirty { get; set; }

    /// <summary>True while a round of attempts is running.</summary>
    public bool Running { get; set; }

    /// <summary>Bytes sent by the running attempt.</summary>
    public long UploadedBytes { get; set; }

    public DateTimeOffset? UploadStartedAt { get; set; }

    public DateTimeOffset? UploadFinishedAt { get; set; }

    public PendingUpload ToPending(Guid driveId)
    {
        lock (Gate)
        {
            return new PendingUpload
            {
                UploadId = Data.UploadId,
                DriveId = driveId,
                State = Data.State,
                Path = Data.Path,
                RemoteName = Data.RemoteName,
                RemoteParentId = Data.RemoteParentId,
                RemoteItemId = Data.RemoteItemId,
                BaseVersion = Data.BaseVersion,
                LocalSize = Staged is { } staged ? staged.Size : Data.LocalSize,
                RemoteSize = Data.RemoteSize,
                LocalModifiedTime = Data.LocalModifiedTime,
                RemoteModifiedTime = Data.RemoteModifiedTime,
                UploadedBytes = UploadedBytes,
                ProcessId = Data.ProcessId,
                ProcessName = Data.ProcessName,
                Causes = Data.Causes,
                AddedAt = Data.AddedAt,
                UploadStartedAt = UploadStartedAt,
                UploadFinishedAt = UploadFinishedAt,
                RetryCount = Data.RetryCount,
                ErrorStatus = Data.ErrorStatus,
                ErrorMessage = Data.ErrorMessage,
                TransferId = Transfer?.Id,
            };
        }
    }
}
