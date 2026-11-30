namespace Drivio.Core.FileSystem;

/// <summary>
/// Receives what a volume reports while it runs: operations of programs (the process monitor), transfers,
/// the save state of changed files, and notifications for the user. Implemented by the engine, which
/// forwards the events to the UI.
/// </summary>
/// <remarks>
/// <para><b>Threading.</b> Every method is called on arbitrary threads, possibly concurrently, and from
/// inside the volume's request paths. An implementation must return immediately (queue the value and
/// return), must not call back into the volume from within the call, and must not throw; an exception is
/// caught, logged and otherwise ignored by the volume.</para>
/// <para><b>Ordering.</b> For one <see cref="TransferInfo.TransferId"/> and for one
/// <see cref="PendingUpload.UploadId"/> the calls arrive in the order the states occurred, and the last one
/// carries a final state. Across different ids, and between the four methods, there is no ordering
/// guarantee.</para>
/// <para><b>Values.</b> Everything passed is immutable and may be kept or sent across processes.</para>
/// <para>All methods have empty default implementations, so an observer overrides only what it needs.</para>
/// </remarks>
public interface IVolumeObserver
{
    /// <summary>
    /// A program's operation finished. Raised only while
    /// <see cref="MonitoringOptions.MonitorProcessAccess"/> is on, and for metadata operations only with
    /// <see cref="MonitoringOptions.IncludeMetadataOperations"/>. Operations suppressed by a behaviour rule
    /// (<see cref="FilePolicyEffects.SuppressActivity"/>) are not raised.
    /// </summary>
    /// <param name="activity">The operation; never <see langword="null"/>.</param>
    void OnFileActivity(FileActivity activity)
    {
    }

    /// <summary>
    /// A transfer was created, changed state or made progress. State changes are reported at once; pure
    /// progress at most once per <see cref="MonitoringOptions.ProgressInterval"/> per transfer. Always
    /// raised, independent of process monitoring.
    /// </summary>
    /// <param name="transfer">The transfer's new state; never <see langword="null"/>.</param>
    void OnTransferChanged(TransferInfo transfer)
    {
    }

    /// <summary>
    /// A file's save state changed: it got unsent changes, was queued, is uploading, failed, or its record
    /// ended (<see cref="PendingUpload.IsFinished"/>). Always raised.
    /// </summary>
    /// <param name="upload">The record's new state; never <see langword="null"/>.</param>
    void OnPendingUploadChanged(PendingUpload upload)
    {
    }

    /// <summary>The result of a remote capacity read changed.</summary>
    /// <param name="space">The latest remote capacity snapshot.</param>
    void OnSpaceChanged(VolumeSpace space)
    {
    }

    /// <summary>
    /// The drive-level read / write indicators changed (see <see cref="DriveActivitySnapshot.IsReading"/>
    /// and <see cref="DriveActivitySnapshot.IsWriting"/>). Always raised, independent of process monitoring.
    /// </summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="isReading">The new state of the read indicator.</param>
    /// <param name="isWriting">The new state of the write indicator.</param>
    void OnIoIndicatorsChanged(Guid driveId, bool isReading, bool isWriting)
    {
    }

    /// <summary>
    /// Something happened that the user should be told about; see <see cref="EngineNotificationKind"/> for
    /// the kinds a volume raises.
    /// </summary>
    /// <param name="notification">The notification; never <see langword="null"/>.</param>
    void OnNotification(EngineNotification notification)
    {
    }
}

/// <summary>
/// The engine's view of a running volume beyond the file-system seam: its options, its observers, live
/// activity, transfers and pending uploads, and the actions the user can take on them. Implemented by the
/// same object that implements <see cref="IVirtualVolume"/>.
/// </summary>
/// <remarks>
/// All members are thread-safe. The methods documented as snapshots return from memory and never block.
/// The action methods use the result pattern of <see cref="VfsResult"/> and do not throw for failures.
/// After the volume was disposed, snapshots are empty and actions return
/// <see cref="VfsStatus.VolumeDismounted"/>.
/// </remarks>
public interface IVolumeMonitor
{
    /// <summary>
    /// The options in force: the ones the volume was created with, with the values replaced by a successful
    /// <see cref="TryUpdateOptions"/>. Everything else is fixed for the volume's lifetime.
    /// </summary>
    VolumeOptions Options { get; }

    /// <summary>
    /// Replaces, on the running volume, the option values that may change without a reconnect: cache
    /// lifetimes, retention, the cache size bound, the disk-space thresholds and the metadata budget.
    /// </summary>
    /// <remarks>
    /// The engine calls this when the application's cache settings change and when the number of connected
    /// drives changes. Never blocks: the volume notes the values and applies them to its maintenance from
    /// then on (content that is now too old is dropped by the next maintenance pass, not inside the call).
    /// The default implementation applies nothing; a volume that cannot take new values while it runs
    /// keeps its options, and the engine uses the new values when it creates the drive's next volume.
    /// </remarks>
    /// <param name="update">The new values; must not be <see langword="null"/>.</param>
    /// <returns>
    /// <see langword="true"/> when the values are in force (<see cref="Options"/> shows them);
    /// <see langword="false"/> when nothing was changed - the volume does not support live updates, was
    /// disposed, or the update names another cache folder or another encryption setting.
    /// </returns>
    bool TryUpdateOptions(VolumeOptionsUpdate update) => false;

    /// <summary>Registers an observer.</summary>
    /// <remarks>
    /// Several observers may be registered; each receives every event raised after its registration.
    /// Nothing is replayed: an observer that needs the current state calls the snapshot methods after
    /// subscribing (and tolerates seeing an item both in the snapshot and in an event).
    /// </remarks>
    /// <param name="observer">The observer; must not be <see langword="null"/>.</param>
    /// <returns>The registration; dispose it to unsubscribe. After disposal returns, no further call reaches the observer. Disposal is idempotent and thread-safe.</returns>
    IDisposable Subscribe(IVolumeObserver observer);

    /// <summary>Returns what is going on on the drive right now. A snapshot.</summary>
    /// <returns>The snapshot; with an empty file list when process monitoring is off.</returns>
    DriveActivitySnapshot GetActivitySnapshot();

    /// <summary>
    /// Returns the files that currently have at least one open handle, with the processes holding them.
    /// A snapshot. Unlike <see cref="GetActivitySnapshot"/> this works whether or not process monitoring is
    /// on (process names are resolved on demand); it is what the "can this drive be disconnected" check
    /// shows to the user.
    /// </summary>
    /// <returns>The open files, most recently opened first; empty when none. Never <see langword="null"/>.</returns>
    IReadOnlyList<OpenFileActivity> GetOpenFiles();

    /// <summary>Returns the transfers that are not finished, oldest first. A snapshot.</summary>
    /// <returns>The transfers; empty when none. Never <see langword="null"/>.</returns>
    IReadOnlyList<TransferInfo> GetTransfers();

    /// <summary>Returns every file with unsent changes, oldest record first. A snapshot.</summary>
    /// <returns>The records, including failed ones waiting for a decision; empty when none. Never <see langword="null"/>.</returns>
    IReadOnlyList<PendingUpload> GetPendingUploads();

    /// <summary>Cancels a transfer.</summary>
    /// <remarks>
    /// A cancelled download fails the reads waiting for it with <see cref="VfsStatus.Cancelled"/>. A
    /// cancelled upload stops and leaves its file as a pending upload in state
    /// <see cref="PendingUploadState.Failed"/>; nothing is discarded.
    /// </remarks>
    /// <param name="transferId">The transfer.</param>
    /// <param name="cancellationToken">Cancels the wait for the transfer to stop.</param>
    /// <returns><see cref="VfsStatus.Success"/>; <see cref="VfsStatus.ObjectNameNotFound"/> when no unfinished transfer has that id.</returns>
    ValueTask<VfsResult> CancelTransferAsync(long transferId, CancellationToken cancellationToken);

    /// <summary>
    /// Starts a new round of upload attempts for a record that failed or is waiting, without waiting for it
    /// to finish (progress arrives through the observer).
    /// </summary>
    /// <param name="uploadId">The record.</param>
    /// <param name="conflictPolicy">
    /// For a record in state <see cref="PendingUploadState.Conflict"/>: how to resolve it this time
    /// (<see cref="UploadConflictPolicy.KeepBoth"/> or <see cref="UploadConflictPolicy.Overwrite"/>);
    /// <see langword="null"/> uses the drive's policy.
    /// </param>
    /// <param name="cancellationToken">Cancels the request, not the upload it started.</param>
    /// <returns>
    /// <see cref="VfsStatus.Success"/> when the upload was queued;
    /// <see cref="VfsStatus.ObjectNameNotFound"/> for an unknown id;
    /// <see cref="VfsStatus.InvalidDeviceState"/> when the record is being edited or already uploading;
    /// <see cref="VfsStatus.MediaWriteProtected"/> on a read-only volume.
    /// </returns>
    ValueTask<VfsResult> RetryUploadAsync(long uploadId, UploadConflictPolicy? conflictPolicy, CancellationToken cancellationToken);

    /// <summary>
    /// Throws the unsent changes of a record away. The file reverts to its remote version, or disappears
    /// if it never existed remotely; the change is reported as <see cref="VolumeChange"/>.
    /// </summary>
    /// <param name="uploadId">The record.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// <see cref="VfsStatus.Success"/>; <see cref="VfsStatus.ObjectNameNotFound"/> for an unknown id;
    /// <see cref="VfsStatus.SharingViolation"/> while a program has the file open.
    /// </returns>
    ValueTask<VfsResult> DiscardUploadAsync(long uploadId, CancellationToken cancellationToken);

    /// <summary>
    /// Writes the staged content of a record to a local file chosen by the user, so that the data is safe
    /// before the record is discarded. The record itself is not changed.
    /// </summary>
    /// <param name="uploadId">The record.</param>
    /// <param name="destinationPath">Absolute path of the file to create outside the drive; an existing file is replaced. Must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the copy; a partial destination file is removed.</param>
    /// <returns>
    /// <see cref="VfsStatus.Success"/>; <see cref="VfsStatus.ObjectNameNotFound"/> for an unknown id;
    /// <see cref="VfsStatus.ObjectPathNotFound"/>, <see cref="VfsStatus.AccessDenied"/> or
    /// <see cref="VfsStatus.DiskFull"/> for problems with the destination;
    /// <see cref="VfsStatus.FileCorrupt"/> when the staged data is damaged.
    /// </returns>
    ValueTask<VfsResult> SaveUploadCopyAsync(long uploadId, string destinationPath, CancellationToken cancellationToken);
}
