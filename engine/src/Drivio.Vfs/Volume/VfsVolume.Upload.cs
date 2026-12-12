using System.Globalization;
using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;
using Drivio.Core.Storage;
using Drivio.Vfs.Common;
using Drivio.Vfs.Content;
using Drivio.Vfs.Metadata;
using Drivio.Vfs.Monitoring;
using Drivio.Vfs.Policy;
using Drivio.Vfs.Upload;

namespace Drivio.Vfs.Volume;

/// <summary>What started a round of upload attempts.</summary>
internal enum UploadTrigger
{
    Cleanup,
    Close,
    Flush,
    SetTime,
    Deferred,
    Background,
    FlushAll,
    Retry,
}

/// <summary>Staging, the upload journal, rounds of attempts, conflicts, sessions.</summary>
internal sealed partial class VfsVolume
{
    private long _flushSentBytes;

    /// <summary>Test seam for a write between a successful upload and its final journal detach.</summary>
    internal Action? BeforeUploadFinalizationForTest { get; set; }

    // ------------------------------------------------------------------ records and staging

    /// <summary>Creates the pending-upload record (and its staging file) of a file that gets local changes.</summary>
    private UploadRecord CreateUploadRecord(VfsNode node, FileState state, CallerInfo who, PendingUploadCauses causes, StorageItem? baseItem, long size, long baseLimit)
    {
        long id = _journal.Allocate();
        string path;
        string remoteName;
        string? parentId;
        NodeAttributes attributes;
        DateTimeOffset? created;
        lock (_tree)
        {
            path = GetPathLocked(node);
            remoteName = node.RemoteName;
            parentId = node.Parent is { Id.IsEmpty: false } parent ? parent.Id.Value : null;
            attributes = node.Attributes;
            created = node.CreationTime;
        }

        DateTimeOffset now = _time.GetUtcNow();
        var data = new UploadRecordData
        {
            UploadId = id,
            Path = path,
            RemoteName = remoteName,
            RemoteParentId = parentId,
            RemoteItemId = baseItem?.Id.Value,
            BaseVersion = baseItem?.Version,
            BaseContentVersion = baseItem?.EffectiveContentVersion,
            RemoteSize = baseItem?.Size,
            RemoteModifiedTime = baseItem?.ModifiedUtc,
            LocalSize = size,
            LocalModifiedTime = now,
            CreationTime = created,
            Attributes = attributes,
            ProcessId = who.ProcessId,
            ProcessName = who.ImageName,
            Causes = causes,
            AddedAt = now,
            State = PendingUploadState.Editing,
            BaseLimit = baseLimit,
        };

        StagedContent staged = StagedContent.CreateUpload(_journal.GetDataPath(id), size, baseLimit);
        if (baseItem is not null)
        {
            // The changes of a file the storage has can later be saved in place (IRandomWriteOperations).
            staged.StartChangeTracking(size);
        }

        var record = new UploadRecord(data) { Node = node, Staged = staged };
        lock (state.Gate)
        {
            state.Staged = staged;
            state.Upload = record;
            if (state.OwnedCheckOut is not null)
            {
                state.CheckOutUploadCompleted = false;
                state.CheckOutUploadedContentVersion = null;
            }
        }

        if (state.OwnedCheckOut is { } ownedCheckOut)
        {
            try
            {
                _checkOutJournal.RecordOwned(ownedCheckOut, path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogError(ex, "A collaboration check-out record could not be updated for a new staged edit.");
            }
        }

        lock (_uploadsGate)
            _uploads[id] = record;
        SaveRecord(record);
        _hub.PendingUploadChanged(record.ToPending(_driveId));
        return record;
    }

    /// <summary>Returns the staged content of a file, creating it (and the pending-upload record) on first change.</summary>
    internal StagedContent EnsureStaged(VfsNode node, FileState state, CallerInfo who, bool truncate, PendingUploadCauses causes)
    {
        lock (state.CreateGate)
            return EnsureStagedLocked(node, state, who, truncate, causes);
    }

    private StagedContent EnsureStagedLocked(VfsNode node, FileState state, CallerInfo who, bool truncate, PendingUploadCauses causes)
    {
        lock (state.Gate)
        {
            if (state.Staged is { } existing)
            {
                if (state.Upload is null && node.Kind == NodeKind.New)
                {
                    // An empty new file whose creation was deferred (the storage holds no empty files) gets data.
                    existing.Dispose();
                    state.Staged = null;
                }
                else if (state.Upload is null && state.StagedCleanItem is not null)
                {
                    // The uploaded copy was kept for an open reader. A new write needs its own
                    // journal entry; the old copy may still be used by a read already in flight.
                    state.RetiredCleanStaged.Add(existing);
                    state.Staged = null;
                    state.StagedCleanItem = null;
                }
                else
                {
                    return existing;
                }
            }
        }

        NodeKind kind;
        StorageItem? remote;
        long size;
        lock (_tree)
        {
            kind = node.Kind;
            remote = node.Remote;
            size = node.Size;
        }

        if (kind == NodeKind.LocalOnly)
        {
            string file = Path.Combine(_locations.LocalDirectory, Interlocked.Increment(ref _localCounter).ToString(CultureInfo.InvariantCulture) + "-" + node.Index.ToString(CultureInfo.InvariantCulture) + ".dat");
            StagedContent local = StagedContent.Open(file, 0, 0, null, truncateFile: true);
            lock (state.Gate)
                return state.Staged ??= local;
        }

        StorageItem? baseItem = kind == NodeKind.Remote ? remote : null;
        long baseSize = truncate ? 0 : size;
        lock (state.Gate)
        {
            if (state.Staged is { } raced)
                return raced;
        }

        UploadRecord record = CreateUploadRecord(node, state, who, causes, baseItem, baseSize, baseItem is null ? 0 : baseSize);
        return record.Staged!;
    }

    /// <summary>Notes a change of a file's content: the record is "editing" again and a waiting upload restarts its wait.</summary>
    private void TouchUpload(FileState state, PendingUploadCauses cause)
    {
        UploadRecord? record;
        int writers;
        lock (state.Gate)
        {
            record = state.Upload;
            writers = state.Writers;
            if (state.OwnedCheckOut is not null)
            {
                state.CheckOutUploadCompleted = false;
                state.CheckOutUploadedContentVersion = null;
            }
        }

        if (record is null)
            return;

        bool report;
        lock (record.Gate)
        {
            record.Data.Causes |= cause;
            record.Data.LocalModifiedTime = _time.GetUtcNow();
            record.RoundsUsed = 0;
            record.JournalDirty = true;
            report = record.Data.State != PendingUploadState.Editing && !record.Running;
            if (record.DueAt is not null)
            {
                // A deferred upload waits again from now.
                record.DueAt = _time.GetTimestamp() + DeferredDelayTicks();
                record.Transfer?.Cancelled(TransferStopReason.WrittenAgain);
                record.Transfer = null;
                report = true;
            }

            if (report && !record.Running)
                record.Data.State = writers > 0 ? PendingUploadState.Editing : record.DueAt is null ? PendingUploadState.Queued : PendingUploadState.Delayed;
        }

        if (report)
            _hub.PendingUploadChanged(record.ToPending(_driveId));
    }

    private long DeferredDelayTicks() => (long)(Options.Write.DeferredDelay.TotalSeconds * _time.TimestampFrequency);

    private void SetUploadState(UploadRecord record, PendingUploadState state, bool clearDue)
    {
        lock (record.Gate)
        {
            if (record.Finished || record.Running)
                return;
            record.Data.State = state;
            if (clearDue)
                record.DueAt = null;
            record.JournalDirty = true;
        }

        _hub.PendingUploadChanged(record.ToPending(_driveId));
    }

    internal bool SaveRecord(FileState state)
    {
        UploadRecord? record;
        lock (state.Gate)
            record = state.Upload;
        return record is null || SaveRecord(record);
    }

    /// <summary>Writes a record to the journal (with the current staging bookkeeping).</summary>
    internal bool SaveRecord(UploadRecord record, bool flushData = false)
    {
        try
        {
            lock (record.Gate)
            {
                if (record.Finished)
                    return true;
                if (record.Staged is { } staged)
                {
                    if (flushData)
                        staged.Flush();
                    // A concurrent truncate or append must not split one checkpoint across revisions.
                    lock (staged.Gate)
                    {
                        (long size, long baseLimit, List<long[]> valid, _) = staged.Snapshot();
                        record.Data.LocalSize = size;
                        record.Data.BaseLimit = baseLimit;
                        record.Data.Valid = valid;
                        (record.Data.Changed, record.Data.ChangedLowWater) = staged.ChangeSnapshot();
                    }
                }

                if (record.Node is { } node)
                {
                    lock (_tree)
                    {
                        if (!node.Removed)
                        {
                            record.Data.Path = GetPathLocked(node);
                            record.Data.RemoteName = node.RemoteName;
                            record.Data.Attributes = node.Attributes;
                            if (node.Parent is { Id.IsEmpty: false } parent)
                                record.Data.RemoteParentId = parent.Id.Value;
                        }
                    }
                }

                _journal.Save(record.Data);
                record.JournalDirty = false;
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "The upload journal record {UploadId} could not be written.", record.UploadId);
            _hub.Notification(EngineNotification.Create(EngineNotificationKind.CacheFailure, _driveId, _time) with
            {
                Status = VfsStatus.IoDeviceError,
                Arguments = new Dictionary<string, string>(StringComparer.Ordinal) { [FileSystemStringKeys.Arguments.Directory] = _locations.StagingDirectory },
            });
            return false;
        }
    }

    // ------------------------------------------------------------------ when uploads start

    /// <summary>The upload mode that applies to a file (behaviour rules can force one).</summary>
    private UploadMode ModeFor(UploadRecord record)
    {
        UploadMode mode = Options.Write.Mode;
        string? name = record.Node?.Name;
        if (name is null)
            return mode;
        var caller = new CallerInfo { ProcessId = record.Data.ProcessId, Identity = record.Data.ProcessName is { } process ? new ProcessIdentity { ProcessId = record.Data.ProcessId, ImageName = process } : null };
        FilePolicyDecision decision = _policy.Evaluate(caller, name, false, PolicyOperations.Upload);
        if (decision.Has(FilePolicyEffects.SynchronousUpload))
            return UploadMode.Synchronous;
        if (decision.Has(FilePolicyEffects.DeferUpload))
            return UploadMode.Deferred;
        return mode;
    }

    /// <summary>The last writer released a file with unsent changes: upload now (synchronous) or after the delay (deferred).</summary>
    private async ValueTask<VfsStatus> OnLastWriterReleasedAsync(UploadRecord record, UploadTrigger trigger, CancellationToken cancellationToken)
    {
        bool deferred = ModeFor(record) == UploadMode.Deferred;
        bool saved = SaveRecord(record, flushData: deferred);
        bool hasRounds;
        lock (record.Gate)
            hasRounds = record.RoundsUsed < Options.Write.Retry.Rounds && !record.NeedsAttention;
        if (!hasRounds)
            return record.NeedsAttention ? VfsStatus.Retry : VfsStatus.Success;

        if (deferred)
        {
            ScheduleDeferred(record);
            return saved ? VfsStatus.Success : VfsStatus.IoDeviceError;
        }

        return await RunRoundAsync(record, trigger, cancellationToken).ConfigureAwait(false);
    }

    private void ScheduleDeferred(UploadRecord record)
    {
        lock (record.Gate)
        {
            if (record.Finished || record.NeedsAttention)
                return;
            record.DueAt = _time.GetTimestamp() + DeferredDelayTicks();
            record.Data.State = PendingUploadState.Delayed;
            if (record.Transfer is null)
            {
                string path = record.Data.Path;
                record.Transfer = _transfers.Start(TransferDirection.Upload, path, null, record.Staged?.Size ?? record.Data.LocalSize, record.Data.ProcessId, record.Data.ProcessName, TransferState.Delayed);
            }
            else
            {
                record.Transfer.Delayed();
            }
        }

        _hub.PendingUploadChanged(record.ToPending(_driveId));
    }

    /// <summary>Queues a record for the background uploader (after a rename made it an ordinary file, at recovery, retry).</summary>
    private void QueueUpload(UploadRecord record)
    {
        if (IsReadOnly)
            return;
        lock (record.Gate)
        {
            if (record.Finished || record.Queued)
                return;
            record.Queued = true;
            record.DueAt = null;
            if (!record.Running)
                record.Data.State = PendingUploadState.Queued;
        }

        _hub.PendingUploadChanged(record.ToPending(_driveId));
        RunBackground(async ct =>
        {
            lock (record.Gate)
                record.Queued = false;
            await RunRoundAsync(record, UploadTrigger.Background, ct).ConfigureAwait(false);
        });
    }

    /// <summary>Starts deferred uploads whose waiting period is over (called by the ticker).</summary>
    private void KickUploads()
    {
        if (IsReadOnly)
            return;
        long now = _time.GetTimestamp();
        foreach (UploadRecord record in UploadsSnapshot())
        {
            bool start;
            lock (record.Gate)
                start = !record.Finished && !record.Running && !record.Queued && !record.NeedsAttention && record.DueAt is { } due && due <= now;

            if (start && IsReleased(record))
                QueueUpload(record);
        }
    }

    /// <summary>
    /// After a reconnect: uploads that wait for their next round, and uploads that finally failed because the
    /// storage could not be reached, start again.
    /// </summary>
    private void RetryAfterReconnect()
    {
        if (IsReadOnly)
            return;
        foreach (UploadRecord record in UploadsSnapshot())
        {
            if (!IsReleased(record))
                continue;
            bool start;
            lock (record.Gate)
            {
                bool waiting = record.Data.State is PendingUploadState.Queued or PendingUploadState.Retrying && record.DueAt is null;
                bool failedOffline = record.Data.State == PendingUploadState.Failed && record.Data.ErrorStatus is { } error
                    && (error.IsTransient() || error == VfsStatus.NetworkNameDeleted || error == VfsStatus.AccessDenied);
                start = !record.Finished && !record.Running && !record.Queued && (waiting || failedOffline);
                if (start)
                {
                    record.RoundsUsed = 0;
                    record.Data.State = PendingUploadState.Queued;
                }
            }

            if (start)
                QueueUpload(record);
        }
    }

    private static bool IsReleased(UploadRecord record)
    {
        if (record.Node?.File is not { } state)
            return true;
        lock (state.Gate)
            return state.Writers == 0;
    }

    // ------------------------------------------------------------------ one round of attempts

    /// <summary>
    /// Runs one round of upload attempts for a record (at most <see cref="UploadRetryPolicy.AttemptsPerRound"/>,
    /// paused by the retry policy or the storage's wish). Returns the status a program gets for it.
    /// </summary>
    internal async ValueTask<VfsStatus> RunRoundAsync(UploadRecord record, UploadTrigger trigger, CancellationToken cancellationToken)
    {
        try
        {
            await record.RunGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return VfsStatus.Cancelled;
        }

        try
        {
            return await RunRoundLockedAsync(record, trigger, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            record.RunGate.Release();
        }
    }

    private async ValueTask<VfsStatus> RunRoundLockedAsync(UploadRecord record, UploadTrigger trigger, CancellationToken cancellationToken)
    {
        UploadRetryPolicy retry = Options.Write.Retry;
        StagedContent? staged;
        long generation;
        int round;
        CancellationTokenSource runCancellation;
        TransferTracker.Transfer transfer;
        StorageItem? alreadySent = null;
        bool released = IsReleased(record);
        lock (record.Gate)
        {
            if (record.Finished)
                return VfsStatus.Success;
            if (IsReadOnly)
                return VfsStatus.MediaWriteProtected;
            if (record.NeedsAttention && trigger is not UploadTrigger.Retry)
                return VfsStatus.Retry;
            if (record.Node is { DeletePending: true })
                return VfsStatus.Success;
            staged = record.Staged;
            if (staged is null)
                return VfsStatus.Success;
            generation = staged.Generation;
            if (record.UploadedGeneration == generation)
            {
                // Everything was sent already (by a set-time or flush upload while the file was open).
                if (!released || record.LastUploadedItem is null)
                    return VfsStatus.Success;
                alreadySent = record.LastUploadedItem;
            }
        }

        if (alreadySent is not null)
        {
            BeforeUploadFinalizationForTest?.Invoke();
            if (FinishRecord(record, PendingUploadState.Completed, adopt: staged, alreadySent, expectedGeneration: generation))
            {
                if (record.Node is { File: { } idleState } idleNode)
                    ReleaseFileLockIfIdle(idleNode, idleState);
            }
            else
            {
                ContinueAfterSuccessfulUpload(record, staged, generation, alreadySent);
            }
            return VfsStatus.Success;
        }

        lock (record.Gate)
        {
            if (record.Finished)
                return VfsStatus.Success;
            record.RoundsUsed++;
            round = record.RoundsUsed;
            record.Running = true;
            record.DueAt = null;
            record.Data.State = PendingUploadState.Queued;
            runCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Lifetime);
            record.RunCancellation = runCancellation;
            record.UploadStartedAt = null;
            record.UploadedBytes = 0;
            transfer = record.Transfer ?? _transfers.Start(TransferDirection.Upload, record.Data.Path, null, staged.Size, record.Data.ProcessId, record.Data.ProcessName);
            record.Transfer = transfer;
        }

        transfer.Attach(runCancellation);
        transfer.SetPath(record.Data.Path);
        _hub.PendingUploadChanged(record.ToPending(_driveId));

        VfsStatus status = VfsStatus.Success;
        string? message = null;
        StorageItem? uploaded = null;
        bool conflictHeld = false;
        bool emptyDeferred = false;
        try
        {
            for (int attempt = 1; attempt <= Math.Max(1, retry.AttemptsPerRound); attempt++)
            {
                await WaitWhilePausedAsync(runCancellation.Token).ConfigureAwait(false);
                try
                {
                    await _uploadSlots.WaitAsync(runCancellation.Token).ConfigureAwait(false);
                    try
                    {
                        if (IsReadOnly)
                        {
                            status = VfsStatus.MediaWriteProtected;
                            break;
                        }
                        lock (record.Gate)
                            record.UploadStartedAt ??= _time.GetUtcNow();
                        transfer.Running(round);
                        SetRunningState(record, PendingUploadState.Uploading);
                        (uploaded, generation) = await UploadOnceAsync(record, staged, transfer, runCancellation.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        _uploadSlots.Release();
                    }
                    status = VfsStatus.Success;
                    break;
                }
                catch (VfsException ex) when (ex.Status == VfsStatus.MediaWriteProtected)
                {
                    status = ex.Status;
                    break;
                }
                catch (UploadConflictException)
                {
                    conflictHeld = true;
                    status = VfsStatus.SharingViolation;
                    break;
                }
                catch (EmptyFileDeferredException)
                {
                    emptyDeferred = true;
                    status = VfsStatus.Success;
                    break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !runCancellation.IsCancellationRequested)
                {
                    status = ex is StorageException storage ? StatusMapper.Map(storage.Kind, StorageContext.Upload) : StatusMapper.Map(ex, StorageContext.Upload);
                    message = ex is StorageException se ? se.ProviderMessage ?? se.Message : ex.Message;
                    lock (record.Gate)
                    {
                        record.Data.RetryCount++;
                        record.Data.ErrorStatus = status;
                        record.Data.ErrorMessage = message;
                    }

                    if (status == VfsStatus.DiskQuotaExceeded)
                        NotifyQuota(record);
                    StorageRetryHint hint = ex is StorageException hinted ? hinted.RetryHint : IsRetryableLocal(ex) ? StorageRetryHint.Backoff : StorageRetryHint.Never;
                    if (hint == StorageRetryHint.Never || attempt == retry.AttemptsPerRound)
                        break;

                    transfer.Retrying(status, message);
                    SetRunningState(record, PendingUploadState.Retrying);
                    TimeSpan delay = ex is StorageException { RetryAfter: { } after } && after > TimeSpan.Zero
                        ? after
                        : hint == StorageRetryHint.Once ? TimeSpan.Zero
                        : TimeSpan.FromMilliseconds(retry.Delay.TotalMilliseconds * Math.Pow(retry.BackoffFactor, attempt - 1));
                    await Task.Delay(delay, _time, runCancellation.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            status = VfsStatus.Cancelled;
        }
        catch (VfsException ex) when (ex.Status == VfsStatus.VolumeDismounted)
        {
            status = VfsStatus.VolumeDismounted;
        }
        finally
        {
            lock (record.Gate)
            {
                record.Running = false;
                record.RunCancellation = null;
            }

            runCancellation.Dispose();
        }

        if (status == VfsStatus.Success && uploaded is not null)
        {
            OnUploadSucceeded(record, staged, generation, uploaded, transfer);
            return VfsStatus.Success;
        }

        if (emptyDeferred)
        {
            // The storage cannot hold an empty file: it stays a local, empty new file until data arrives.
            transfer.Completed();
            if (!FinishRecord(record, PendingUploadState.Completed, adopt: null, item: null, expectedGeneration: generation))
            {
                lock (record.Gate)
                {
                    record.Transfer = null;
                    record.Data.State = PendingUploadState.Editing;
                }
                if (IsReleased(record))
                    QueueUpload(record);
            }
            return VfsStatus.Success;
        }

        if (status is VfsStatus.Cancelled or VfsStatus.VolumeDismounted or VfsStatus.MediaWriteProtected)
        {
            bool user = transfer.UserCancelled;
            lock (record.Gate)
            {
                if (user)
                {
                    record.Data.State = PendingUploadState.Failed;
                    record.Data.ErrorStatus = VfsStatus.Cancelled;
                    record.RoundsUsed = Math.Max(record.RoundsUsed, Options.Write.Retry.Rounds);
                }
                else
                {
                    record.Data.State = PendingUploadState.Queued;
                    record.RoundsUsed = Math.Max(0, record.RoundsUsed - 1);
                }

                record.Transfer = null;
            }

            transfer.Cancelled(user ? TransferStopReason.UserCancelled : Lifetime.IsCancellationRequested ? TransferStopReason.DriveStopping : TransferStopReason.None);
            if (!user && status == VfsStatus.Cancelled && trigger == UploadTrigger.FlushAll && !Lifetime.IsCancellationRequested
                && ModeFor(record) == UploadMode.Deferred && IsReleased(record))
                ScheduleDeferred(record);
            SaveRecord(record);
            _hub.PendingUploadChanged(record.ToPending(_driveId));
            return status == VfsStatus.MediaWriteProtected ? status : VfsStatus.Cancelled;
        }

        return OnRoundFailed(record, status, message, conflictHeld, transfer);
    }

    private static bool IsRetryableLocal(Exception exception) => exception is IOException or HttpRequestException;

    private void SetRunningState(UploadRecord record, PendingUploadState state)
    {
        lock (record.Gate)
            record.Data.State = state;
        _hub.PendingUploadChanged(record.ToPending(_driveId));
    }

    private VfsStatus OnRoundFailed(UploadRecord record, VfsStatus status, string? message, bool conflictHeld, TransferTracker.Transfer transfer)
    {
        bool final;
        long size;
        string path;
        lock (record.Gate)
        {
            final = conflictHeld || record.RoundsUsed >= Math.Max(1, Options.Write.Retry.Rounds);
            size = record.Staged?.Size ?? record.Data.LocalSize;
            path = record.Data.Path;
            record.UploadFinishedAt = _time.GetUtcNow();
            record.Transfer = null;
            record.EverFailedRound = true;
            if (conflictHeld)
                record.Data.State = PendingUploadState.Conflict;
            else if (final)
                record.Data.State = PendingUploadState.Failed;
            else
                record.Data.State = PendingUploadState.Queued;
        }

        transfer.Failed(status, message);
        var arguments = new Dictionary<string, string>(StringComparer.Ordinal) { [FileSystemStringKeys.Arguments.SizeBytes] = size.ToString(CultureInfo.InvariantCulture) };

        if (conflictHeld)
        {
            SaveRecord(record);
            _hub.PendingUploadChanged(record.ToPending(_driveId));
            _hub.Notification(EngineNotification.Create(EngineNotificationKind.UploadConflictNeedsDecision, _driveId, _time) with
            {
                Path = path,
                UploadId = record.UploadId,
                Status = VfsStatus.SharingViolation,
                Actions = NotificationActions.RetryUpload | NotificationActions.SaveCopy | NotificationActions.DiscardUpload,
                Arguments = arguments,
            });
            return VfsStatus.SharingViolation;
        }

        if (!final)
        {
            SaveRecord(record);
            _hub.PendingUploadChanged(record.ToPending(_driveId));
            _hub.Notification(EngineNotification.Create(EngineNotificationKind.UploadFailed, _driveId, _time) with
            {
                Path = path,
                Status = status,
                UploadId = record.UploadId,
                Arguments = arguments,
            });
            if (ModeFor(record) == UploadMode.Deferred && IsReleased(record))
                ScheduleDeferred(record);
            return ProgramStatus(status);
        }

        if (!Options.Write.KeepFailedUploads)
        {
            DiscardRecord(record, TransferStopReason.None, revertNode: true);
            _hub.Notification(EngineNotification.Create(EngineNotificationKind.UploadDiscarded, _driveId, _time) with
            {
                Path = path,
                Status = status,
                Arguments = arguments,
            });
            return ProgramStatus(status);
        }

        SaveRecord(record);
        _hub.PendingUploadChanged(record.ToPending(_driveId));
        _hub.Notification(EngineNotification.Create(EngineNotificationKind.UploadKeptForRetry, _driveId, _time) with
        {
            Path = path,
            Status = status,
            UploadId = record.UploadId,
            Actions = NotificationActions.RetryUpload | NotificationActions.SaveCopy | NotificationActions.DiscardUpload,
            Arguments = arguments,
        });
        return ProgramStatus(status);
    }

    /// <summary>What a program learns about a failed final upload: the specific reason where it matters, otherwise "retry".</summary>
    private static VfsStatus ProgramStatus(VfsStatus status) => status switch
    {
        VfsStatus.DiskQuotaExceeded or VfsStatus.QuotaExceeded or VfsStatus.FileTooLarge or VfsStatus.SharingViolation or VfsStatus.DiskFull => status,
        VfsStatus.AccessDenied or VfsStatus.MediaWriteProtected => status,
        _ => VfsStatus.Retry,
    };

    private void NotifyQuota(UploadRecord record)
    {
        string path;
        lock (record.Gate)
            path = record.Data.Path;
        _hub.Notification(EngineNotification.Create(EngineNotificationKind.StorageQuotaExceeded, _driveId, _time) with
        {
            Path = path,
            Status = VfsStatus.DiskQuotaExceeded,
        });
    }

    // ------------------------------------------------------------------ one attempt

    /// <summary>Thrown when a conflict holds the upload back for a decision.</summary>
    private sealed class UploadConflictException : Exception
    {
        public UploadConflictException()
            : base("The remote file changed and the upload waits for a decision.")
        {
        }
    }

    /// <summary>
    /// Sends the staged content once: decides the target, handles conflicts, saves a few changed ranges of a
    /// large file in place, or picks a simple or a session upload of the whole file.
    /// </summary>
    private async Task<(StorageItem Item, long Generation)> UploadOnceAsync(UploadRecord record, StagedContent staged, TransferTracker.Transfer transfer, CancellationToken cancellationToken)
    {
        VfsNode? node = record.Node;
        if (node is not null)
        {
            List<(long Start, long End)> gaps = staged.GetBaseGaps(0, staged.Size);
            if (gaps.Count > 0)
            {
                FileState state = GetOrCreateState(node);
                await FillBaseAsync(node, state, staged, gaps, cachedOnly: false, null, cancellationToken).ConfigureAwait(false);
            }
        }

        // A recovered edit may still be waiting for its parent folder to become available.
        // Never send sparse placeholders in place of the missing remote ranges.
        if (!staged.IsMaterialized)
            throw new VfsException(VfsStatus.FileCorrupt, "The base content of this upload is unavailable.");

        // The attempt takes over the changes made so far; writes that arrive meanwhile are tracked for the next one.
        ChangePlan plan = await staged.BeginSendAsync(cancellationToken).ConfigureAwait(false);
        bool sent = false;
        try
        {
            StorageItem item = await UploadPlannedAsync(record, staged, plan, transfer, cancellationToken).ConfigureAwait(false);
            sent = true;
            return (item, plan.Generation);
        }
        finally
        {
            staged.EndSend(sent);
        }
    }

    private async Task<StorageItem> UploadPlannedAsync(UploadRecord record, StagedContent staged, ChangePlan plan, TransferTracker.Transfer transfer, CancellationToken cancellationToken)
    {
        VfsNode? node = record.Node;
        long size = plan.Size;
        UploadRecordData data;
        UploadConflictPolicy policy;
        lock (record.Gate)
        {
            data = record.Data.Clone();
            policy = record.ConflictOverride ?? Options.Write.Conflicts;
        }

        ItemId parentId = await ResolveUploadParentAsync(record, data, cancellationToken).ConfigureAwait(false);
        ProviderInfo info = ProviderInfo;
        if (size == 0 && !info.Can(ProviderCapabilities.EmptyFiles))
            throw new EmptyFileDeferredException();

        DateTimeOffset? modified = null;
        if (Options.Write.PreserveModifiedTime)
            modified = data.RequestedModifiedTime ?? (node is null ? data.LocalModifiedTime : GetWriteTime(node));

        UploadTarget target;
        // Reserve the original name first. A collision must go through the conflict path so that
        // the new copy has its own visible name and the original is not attached to the wrong node.
        ConflictPolicy collision = policy == UploadConflictPolicy.Overwrite ? ConflictPolicy.Replace : ConflictPolicy.Fail;
        string? ifVersion = null;
        string? conflictName = null;

        if (data.RemoteItemId is { Length: > 0 } inPlaceId
            && ChooseInPlace(info, plan, data) is var mode and not InPlaceMode.None
            && await TrySendInPlaceAsync(record, staged, new ItemId(inPlaceId), plan, data, mode, transfer, cancellationToken).ConfigureAwait(false) is { } savedInPlace)
        {
            StorageItem saved = savedInPlace;
            if (modified is { } keptTime && info.Can(ProviderCapabilities.SetModifiedTime))
            {
                try
                {
                    saved = await CallAsync((p, ct) => p.SetTimesAsync(saved.Id, keptTime, null, ct), StorageContext.Change, cancellationToken).ConfigureAwait(false);
                }
                catch (StorageException ex)
                {
                    _logger.LogWarning("The modified time of a file saved in place could not be stored ({Kind}).", ex.Kind);
                }
            }

            return saved;
        }

        // A remote file that holds part of this drive's own in-place save is no conflict: it is replaced whole.
        bool ownPartialSave;
        lock (record.Gate)
            ownPartialSave = record.Data.InPlacePending;
        UploadConflictPolicy changeCheck = ownPartialSave ? UploadConflictPolicy.Overwrite : policy;

        if (data.RemoteItemId is { Length: > 0 } existingId)
        {
            var existing = new ItemId(existingId);
            bool changed = false;
            bool gone = false;
            if (changeCheck != UploadConflictPolicy.Overwrite && data.BaseVersion is not null && info.Can(ProviderCapabilities.ConditionalWrite))
            {
                ifVersion = data.BaseVersion;
            }
            else if (changeCheck != UploadConflictPolicy.Overwrite)
            {
                StorageItem? current = await CallAsync((p, ct) => p.TryGetItemAsync(existing, ct).AsTask(), StorageContext.Upload, cancellationToken).ConfigureAwait(false);
                gone = current is null;
                changed = current is not null && HasChangedSince(current, data);
            }
            else
            {
                StorageItem? current = await CallAsync((p, ct) => p.TryGetItemAsync(existing, ct).AsTask(), StorageContext.Upload, cancellationToken).ConfigureAwait(false);
                gone = current is null;
            }

            if (gone)
            {
                target = UploadTarget.NewChild(parentId, data.RemoteName);
                collision = ConflictPolicy.Rename;
            }
            else if (changed)
            {
                if (policy == UploadConflictPolicy.Fail)
                    throw new UploadConflictException();
                conflictName = BuildConflictName(data.RemoteName);
                target = UploadTarget.NewChild(parentId, conflictName);
                collision = ConflictPolicy.Rename;
            }
            else
            {
                target = UploadTarget.Replace(existing);
            }
        }
        else
        {
            target = UploadTarget.NewChild(parentId, data.RemoteName);
        }

        var options = new UploadOptions
        {
            Conflict = collision,
            IfVersion = ifVersion,
            ModifiedUtc = modified,
            CreatedUtc = Options.Write.PreserveModifiedTime ? data.CreationTime : null,
        };

        StorageItem item;
        try
        {
            try
            {
                item = await SendAsync(record, staged, target, size, options, transfer, cancellationToken).ConfigureAwait(false);
            }
            catch (StorageException ex) when (ex.Kind == StorageErrorKind.Conflict && ifVersion is not null
                                              && data.BaseContentVersion is not null && data.RemoteItemId is { } replaceId)
            {
                // A lock, rename or edit to metadata can advance the request validator independently
                // of the content. Retry once with the new validator only when the content still matches.
                StorageItem? current = await CallAsync((p, ct) => p.TryGetItemAsync(new ItemId(replaceId), ct).AsTask(),
                    StorageContext.Upload, cancellationToken).ConfigureAwait(false);
                if (current is not { Version: { } currentVersion, ContentVersion: { } contentVersion }
                    || currentVersion == ifVersion || contentVersion != data.BaseContentVersion)
                    throw;

                options = options with { IfVersion = currentVersion };
                item = await SendAsync(record, staged, target, size, options, transfer, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (StorageException ex) when (ex.Kind == StorageErrorKind.NotFound && target.IsReplace)
        {
            // The remote file was deleted while it was edited here: the local version is stored again.
            target = UploadTarget.NewChild(parentId, data.RemoteName);
            options = options with { IfVersion = null, Conflict = collision == ConflictPolicy.Fail ? ConflictPolicy.Rename : collision };
            item = await SendAsync(record, staged, target, size, options, transfer, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException ex) when (conflictName is null
                                          && ((ex.Kind == StorageErrorKind.Conflict && ifVersion is not null) || ex.Kind == StorageErrorKind.AlreadyExists))
        {
            // The remote file changed after the changes were based on it (or a new file's name is taken now).
            if (policy == UploadConflictPolicy.Fail)
                throw new UploadConflictException();
            conflictName = BuildConflictName(data.RemoteName);
            target = UploadTarget.NewChild(parentId, conflictName);
            options = options with { Conflict = ConflictPolicy.Rename, IfVersion = null };
            if (policy == UploadConflictPolicy.Overwrite && data.RemoteItemId is null)
            {
                target = UploadTarget.NewChild(parentId, data.RemoteName);
                options = options with { Conflict = ConflictPolicy.Replace };
                conflictName = null;
            }

            item = await SendAsync(record, staged, target, size, options, transfer, cancellationToken).ConfigureAwait(false);
        }

        if (modified is { } time && !info.Can(ProviderCapabilities.ModifiedTimeOnUpload) && info.Can(ProviderCapabilities.SetModifiedTime))
        {
            try
            {
                item = await CallAsync((p, ct) => p.SetTimesAsync(item.Id, time, null, ct), StorageContext.Change, cancellationToken).ConfigureAwait(false);
            }
            catch (StorageException ex)
            {
                _logger.LogWarning("The modified time of an uploaded file could not be stored ({Kind}).", ex.Kind);
            }
        }

        if (conflictName is not null)
        {
            lock (record.Gate)
                record.ConflictName = item.Name;
        }

        return item;
    }

    // ------------------------------------------------------------------ in-place saves

    /// <summary>Files below this size are always sent whole: one request, and the storage replaces them at once.</summary>
    internal const long InPlaceMinimumFileSize = 1024 * 1024;

    /// <summary>At most this many separate ranges are written in place; a change scattered wider is sent whole.</summary>
    internal const int InPlaceMaximumRanges = 64;

    private enum InPlaceMode
    {
        None,
        RandomWrite,
        AppendOnly,
    }

    /// <summary>
    /// Decides whether an upload can change the remote file in place (<see cref="IRandomWriteOperations"/>): a
    /// large file of the storage whose tracked changes are at most half of it in a few ranges; with only
    /// <see cref="ProviderCapabilities.Append"/>, changes that only added bytes at the end.
    /// </summary>
    private InPlaceMode ChooseInPlace(ProviderInfo info, ChangePlan plan, UploadRecordData data)
    {
        if (plan.Changed is not { } changed || data.RemoteSize is not { } baseLength || _provider.Current.GetFeature<IRandomWriteOperations>() is null)
            return InPlaceMode.None;
        if (plan.Size < InPlaceMinimumFileSize || changed.Count > InPlaceMaximumRanges || plan.ChangedBytes > plan.Size / 2)
            return InPlaceMode.None;

        // A kept date that only an upload can carry would be lost.
        if (Options.Write.PreserveModifiedTime && info.Can(ProviderCapabilities.ModifiedTimeOnUpload) && !info.Can(ProviderCapabilities.SetModifiedTime))
            return InPlaceMode.None;

        if (info.Can(ProviderCapabilities.RandomWrite))
            return InPlaceMode.RandomWrite;
        bool appendedOnly = plan.LowWater >= baseLength && plan.Size >= baseLength
            && (changed.Count == 0 ? plan.Size == baseLength : changed.Count == 1 && changed[0].Start == baseLength && changed[0].End == plan.Size);
        return info.Can(ProviderCapabilities.Append) && appendedOnly ? InPlaceMode.AppendOnly : InPlaceMode.None;
    }

    /// <summary>
    /// Saves the tracked changes of a file in place: cuts the remote file back to the lowest length the local
    /// copy had, writes the changed ranges and checks the resulting length. Returns <see langword="null"/>
    /// before anything changed when the remote file is gone or was changed by somebody else, and afterwards
    /// when the result is in doubt; the caller then sends the whole file. Writing the same plan again after a
    /// failure gives the same result, so a retry repeats it.
    /// </summary>
    private async Task<StorageItem?> TrySendInPlaceAsync(UploadRecord record, StagedContent staged, ItemId file, ChangePlan plan, UploadRecordData data, InPlaceMode mode, TransferTracker.Transfer transfer, CancellationToken cancellationToken)
    {
        // The in-place members take no version condition: the remote version is compared first.
        StorageItem? current = await CallAsync((p, ct) => p.TryGetItemAsync(file, ct).AsTask(), StorageContext.Upload, cancellationToken).ConfigureAwait(false);
        if (current is null || current.IsFolder || current.Size is not { } remoteLength)
            return null;

        long baseLength = data.RemoteSize ?? -1;
        bool ownPartialSave = data.InPlacePending;
        if (!ownPartialSave && (remoteLength != baseLength || HasChangedSince(current, data)))
            return null;
        if (remoteLength < plan.LowWater || (mode == InPlaceMode.AppendOnly && remoteLength != baseLength))
            return null;

        IReadOnlyList<(long Start, long End)> ranges = plan.Changed ?? [];
        if (ranges.Count == 0 && remoteLength == plan.Size && !ownPartialSave)
        {
            _logger.LogDebug("Pending upload {UploadId} has no content change; nothing is sent.", record.UploadId);
            transfer.SetTotal(0);
            return current;
        }

        // From here on the remote file changes. The journal learns it first, so that neither a retry nor a restart
        // takes the half-saved remote file for somebody else's change.
        if (!ownPartialSave)
        {
            lock (record.Gate)
                record.Data.InPlacePending = true;
            SaveRecord(record);
        }

        // The transfer shows what is really sent: the changed ranges.
        transfer.SetTotal(plan.ChangedBytes);
        var progress = new UploadProgress(this, record, transfer, 0);
        StorageItem result = current;
        try
        {
            if (mode == InPlaceMode.RandomWrite && remoteLength > plan.LowWater)
            {
                long lowWater = plan.LowWater;
                result = await CallAsync((p, ct) => RandomWriter(p).SetLengthAsync(file, lowWater, ct), StorageContext.Upload, cancellationToken, retries: 0).ConfigureAwait(false);
            }

            foreach ((long start, long end) in ranges)
            {
                long length = end - start;
                result = await CallWithDeadlineAsync(async (p, deadline, timeout) =>
                {
                    await using Stream window = new ThrottledReadStream(staged.OpenWindow(start, length), _uploadBucket, progress, deadline, timeout);
                    IRandomWriteOperations writer = RandomWriter(p);
                    return mode == InPlaceMode.AppendOnly
                        ? await writer.AppendAsync(file, window, length, null, deadline.Token).ConfigureAwait(false)
                        : await writer.WriteAtAsync(file, start, window, length, null, deadline.Token).ConfigureAwait(false);
                }, StorageContext.Upload, cancellationToken, retries: 0).ConfigureAwait(false);
            }
        }
        catch (StorageException ex) when (ex.Kind == StorageErrorKind.NotSupported)
        {
            // The storage refused the in-place change after all (another provider after a reconnect).
            _logger.LogWarning("The storage refused an in-place save of pending upload {UploadId}; the whole file is sent.", record.UploadId);
            transfer.SetTotal(plan.Size);
            return null;
        }

        if (result.Size != plan.Size)
        {
            _logger.LogWarning("An in-place save of pending upload {UploadId} left {Stored} bytes instead of {Expected}; the whole file is sent.", record.UploadId, result.Size, plan.Size);
            transfer.SetTotal(plan.Size);
            return null;
        }

        _logger.LogDebug("Pending upload {UploadId} was saved in place ({Ranges} ranges, {Bytes} bytes).", record.UploadId, ranges.Count, plan.ChangedBytes);
        return result;
    }

    private static IRandomWriteOperations RandomWriter(IStorageProvider provider) =>
        provider.GetFeature<IRandomWriteOperations>() ?? throw StorageException.NotSupported("in-place writes");

    /// <summary>Thrown for an empty file on a storage that cannot hold empty files: the file stays local until it gets data.</summary>
    private sealed class EmptyFileDeferredException : Exception
    {
        public EmptyFileDeferredException()
            : base("The storage cannot hold an empty file; its creation waits for data.")
        {
        }
    }

    private DateTimeOffset GetWriteTime(VfsNode node)
    {
        lock (_tree)
            return node.LastWriteTime;
    }

    private static bool HasChangedSince(StorageItem current, UploadRecordData data)
    {
        // The content version tells content changes apart from metadata changes (locks, renames) where the storage has one.
        if (data.BaseContentVersion is not null && current.EffectiveContentVersion is not null && current.ContentVersion is not null)
            return !string.Equals(current.EffectiveContentVersion, data.BaseContentVersion, StringComparison.Ordinal);
        if (data.BaseVersion is not null && current.Version is not null)
            return !string.Equals(current.Version, data.BaseVersion, StringComparison.Ordinal);
        if (data.RemoteSize is { } size && current.Size is { } now && size != now)
            return true;
        if (data.RemoteModifiedTime is { } before && current.ModifiedUtc is { } after && before != after)
            return true;
        return false;
    }

    private string BuildConflictName(string remoteName)
    {
        string stamp = _time.GetLocalNow().ToString("yyyy-MM-dd HHmmss", CultureInfo.InvariantCulture);
        return WindowsNames.InsertBeforeExtension(remoteName, " (conflict " + stamp + ")");
    }

    private async ValueTask<ItemId> ResolveUploadParentAsync(UploadRecord record, UploadRecordData data, CancellationToken cancellationToken)
    {
        if (record.Node is { } node)
        {
            VfsNode? parent;
            lock (_tree)
                parent = node.Parent;
            if (parent is not null)
                return await EnsureIdAsync(parent, cancellationToken).ConfigureAwait(false);
        }

        if (data.RemoteParentId is { Length: > 0 } parentId)
            return new ItemId(parentId);

        // A recovered record whose folder is not in the tree: resolve the folder by path.
        string? folderPath = VfsPath.GetParent(data.Path);
        if (folderPath is null)
            return _root.Id;
        string[] components = VfsPath.Split(folderPath);
        (VfsStatus status, VfsNode? folder) = await ResolveAsync(components, components.Length, FilePolicyDecision.Standard, cancellationToken).ConfigureAwait(false);
        if (status != VfsStatus.Success || folder is null || !folder.IsDirectory)
            throw new VfsException(VfsStatus.ObjectPathNotFound, "The folder of the pending upload no longer exists.");
        return await EnsureIdAsync(folder, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Picks the upload method: one request, or an upload session in parts (resumable).</summary>
    private async Task<StorageItem> SendAsync(UploadRecord record, StagedContent staged, UploadTarget target, long size, UploadOptions options, TransferTracker.Transfer transfer, CancellationToken cancellationToken)
    {
        ProviderInfo info = ProviderInfo;
        ChunkedUploadOptions chunked = Options.Write.Chunked;
        bool sessionCapable = info.Can(ProviderCapabilities.UploadSessions);
        bool mustUseSession = info.Limits.MaxSimpleUploadSize is { } maxSimple && size > maxSimple;
        bool wantsSession = chunked.Enabled && size > chunked.PartSizeBytes;
        if (sessionCapable && (mustUseSession || wantsSession))
            return await SendWithSessionAsync(record, staged, target, size, options, transfer, cancellationToken).ConfigureAwait(false);
        if (mustUseSession)
            throw StorageException.TooLarge(size, info.Limits.MaxSimpleUploadSize);

        var progress = new UploadProgress(this, record, transfer, 0);
        return await CallWithDeadlineAsync(async (p, deadline, timeout) =>
        {
            await using Stream window = new ThrottledReadStream(staged.OpenWindow(0, size), _uploadBucket, progress, deadline, timeout);
            return await p.UploadAsync(target, window, size, options, null, deadline.Token).ConfigureAwait(false);
        }, StorageContext.Upload, cancellationToken, retries: 0).ConfigureAwait(false);
    }

    private void InvalidateSessionBeforeEdit(UploadRecord record)
    {
        string? abandoned;
        lock (record.Gate)
        {
            if (record.Finished || record.Data.ResumeToken is not { } token)
                return;
            // Journal the invalidation first. If this fails the edit must not change the file.
            UploadRecordData cleared = record.Data.Clone();
            cleared.ResumeToken = null;
            cleared.ResumeBinding = null;
            _journal.Save(cleared);
            record.Data.ResumeToken = null;
            record.Data.ResumeBinding = null;
            // A running attempt owns the session until all of its part requests have settled.
            abandoned = record.Running ? null : token;
        }
        if (abandoned is not null)
            AbortAbandonedSession(abandoned);
    }

    private async Task<StorageItem> SendWithSessionAsync(UploadRecord record, StagedContent staged, UploadTarget target, long size, UploadOptions options, TransferTracker.Transfer transfer, CancellationToken cancellationToken)
    {
        ProviderInfo info = ProviderInfo;
        long wanted = Options.Write.Chunked.Enabled ? Options.Write.Chunked.PartSizeBytes : info.Limits.PreferredPartSize ?? EngineLimits.DefaultChunkSizeBytes;
        var binding = new UploadSessionBinding(target.Parent?.Value, target.Name, target.Existing?.Value,
            options.IfVersion, options.Conflict, size, wanted);
        IUploadSession? session = null;
        string? resumeToken;
        string? abandoned = null;
        lock (record.Gate)
        {
            if (!staged.IsCurrentSend)
                throw new IOException("The staged file changed before the transfer started.");
            resumeToken = record.Data.ResumeToken;
            if (resumeToken is not null && record.Data.ResumeBinding != binding)
            {
                // Includes legacy tokens for which the destination cannot be verified.
                abandoned = resumeToken;
                resumeToken = record.Data.ResumeToken = null;
                record.Data.ResumeBinding = null;
            }
        }
        if (abandoned is not null)
        {
            SaveRecord(record);
            AbortAbandonedSession(abandoned);
        }

        if (resumeToken is not null && info.Can(ProviderCapabilities.PersistentUploadSession))
        {
            try
            {
                session = await CallAsync((p, ct) => p.ResumeUploadAsync(resumeToken, ct), StorageContext.Upload, cancellationToken, retries: 0).ConfigureAwait(false);
            }
            catch (StorageException ex) when (ex.Kind == StorageErrorKind.SessionExpired)
            {
                // Start a fresh session below, just as for a null resume result.
            }
            if (session is not null)
                _logger.LogInformation("Pending upload {UploadId} resumes its upload session at {Bytes} bytes.", record.UploadId, session.CommittedBytes);
            else
                ClearResumeToken(record);
        }

        session ??= await CallAsync((p, ct) => p.BeginUploadAsync(target, size, options, ct), StorageContext.Upload, cancellationToken, retries: 0).ConfigureAwait(false);
        try
        {
            return await SendPartsAsync(record, staged, session, binding, transfer, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!staged.IsCurrentSend || ex is StorageException { Kind: StorageErrorKind.SessionExpired or StorageErrorKind.Integrity
                or StorageErrorKind.Conflict or StorageErrorKind.AlreadyExists } || session.ResumeToken is null)
            {
                ClearResumeToken(record);
                try
                {
                    await CallAsync((_, ct) => session.AbortAsync(ct), StorageContext.Upload, Lifetime, retries: 0).ConfigureAwait(false);
                }
                catch (Exception cleanup) when (cleanup is not OutOfMemoryException)
                {
                    _logger.LogDebug("A failed upload session could not be aborted ({Type}).", cleanup.GetType().Name);
                }
            }
            throw;
        }
        finally
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void ClearResumeToken(UploadRecord record)
    {
        lock (record.Gate)
        {
            record.Data.ResumeToken = null;
            record.Data.ResumeBinding = null;
        }
        SaveRecord(record);
    }

    private async Task<StorageItem> SendPartsAsync(UploadRecord record, StagedContent staged, IUploadSession session, UploadSessionBinding binding, TransferTracker.Transfer transfer, CancellationToken cancellationToken)
    {
        ProviderInfo info = ProviderInfo;
        PersistResumeToken(record, staged, session, binding);

        IReadOnlyList<UploadPart> parts = UploadPlan.Create(binding.Size, binding.PartSize, info.Limits, session.PartSize);
        long committed = session.CommittedBytes;
        if (committed < 0 || committed > binding.Size)
            throw StorageException.Integrity("invalid committed upload length");

        bool unordered = info.Can(ProviderCapabilities.ParallelParts);
        int parallel = unordered ? Math.Max(1, Math.Min(Options.Write.Chunked.Parallelism, info.Limits.MaxParallelParts)) : 1;
        var progress = new UploadProgress(this, record, transfer, committed);
        int first = 0;
        while (first < parts.Count && parts[first].Length > 0 && parts[first].Offset + parts[first].Length <= committed)
            first++;

        async ValueTask SendAsync(int index, CancellationToken token)
        {
            UploadPart part = parts[index];
            // A sequential service can retain a prefix ending in the middle of a part.
            if (!unordered && part.Offset < committed)
                part = part with { Offset = committed, Length = part.Offset + part.Length - committed };
            await SendPartAsync(session, staged, part, progress, token).ConfigureAwait(false);
            PersistResumeToken(record, staged, session, binding);
        }

        if (parallel == 1)
        {
            for (int index = first; index < parts.Count; index++)
                await SendAsync(index, cancellationToken).ConfigureAwait(false);
        }
        else if (first < parts.Count)
        {
            // Drain every worker before disposing the session, including on cancellation. The final
            // range can commit the object, so it cannot race any of the preceding requests.
            await Parallel.ForEachAsync(Enumerable.Range(first, parts.Count - first - 1),
                new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = cancellationToken },
                SendAsync).ConfigureAwait(false);
            await SendAsync(parts.Count - 1, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        StorageItem item = await CallAsync((_, ct) => session.CompleteAsync(ct), StorageContext.Upload, cancellationToken, retries: 1).ConfigureAwait(false);
        lock (record.Gate)
        {
            record.Data.ResumeToken = null;
            record.Data.ResumeBinding = null;
        }
        return item;
    }

    /// <summary>
    /// Writes the session's resume token to the journal when it is new. A service may change the token after
    /// every part (for example to carry a running checksum), so it is read again after each one; a restart then
    /// resumes with what the service last handed out.
    /// </summary>
    private void PersistResumeToken(UploadRecord record, StagedContent staged, IUploadSession session, UploadSessionBinding binding)
    {
        bool changed;
        lock (record.Gate)
        {
            if (record.Finished || session.ResumeToken is not { } token)
                return;
            if (record.Data.ResumeToken is null)
                staged.BeforeEdit(() => InvalidateSessionBeforeEdit(record));
            if (!staged.IsCurrentSend)
                return;
            changed = !string.Equals(record.Data.ResumeToken, token, StringComparison.Ordinal);
            if (changed)
            {
                record.Data.ResumeToken = token;
                record.Data.ResumeBinding = binding;
            }
        }

        if (changed)
            SaveRecord(record);
    }

    /// <summary>
    /// Sends one part. After a transient failure a resumable session is asked how much it has; a sequential
    /// session then continues from there, a parallel one gets the whole part again.
    /// </summary>
    private async Task SendPartAsync(IUploadSession session, StagedContent staged, UploadPart part, UploadProgress progress, CancellationToken cancellationToken)
    {
        bool sequential = !ProviderInfo.Can(ProviderCapabilities.ParallelParts);
        long offset = part.Offset;
        long end = part.Offset + part.Length;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                long sendOffset = offset;
                long sendLength = end - offset;
                await CallWithDeadlineAsync(async (_, deadline, timeout) =>
                {
                    await using Stream window = new ThrottledReadStream(staged.OpenWindow(sendOffset, sendLength), _uploadBucket, progress, deadline, timeout);
                    await session.WritePartAsync(sendOffset, window, sendLength, part.IsLast, null, deadline.Token).ConfigureAwait(false);
                    return true;
                }, StorageContext.Upload, cancellationToken, retries: 0).ConfigureAwait(false);
                return;
            }
            catch (StorageException ex) when (attempt < 3 && ex.RetryHint is StorageRetryHint.Backoff or StorageRetryHint.AfterDelay or StorageRetryHint.Once
                                              && ProviderInfo.Can(ProviderCapabilities.ResumableUpload))
            {
                await Task.Delay(GetRetryDelay(ex, attempt), _time, cancellationToken).ConfigureAwait(false);
                // QueryCommittedAsync is not safe while sibling part requests are active.
                if (!sequential)
                    continue;
                long committed = await CallAsync((_, ct) => session.QueryCommittedAsync(ct), StorageContext.Upload, cancellationToken).ConfigureAwait(false);
                if (committed < offset || committed > end)
                    throw StorageException.Integrity("the upload position is outside the current part");
                if (committed == end && part.Length > 0)
                    return;
                if (committed > offset && committed < end)
                    offset = committed;
            }
        }
    }

    // ------------------------------------------------------------------ outcomes

    private void OnUploadSucceeded(UploadRecord record, StagedContent staged, long generation, StorageItem item, TransferTracker.Transfer transfer)
    {
        VfsNode? node = record.Node;
        FileState? state = node?.File;
        bool clean;
        bool hadFailed;
        string path;
        string? conflictName = record.ConflictName;
        lock (record.Gate)
        {
            hadFailed = record.EverFailedRound;
            clean = staged.Generation == generation;
            path = record.Data.Path;
        }

        int writers = 0;
        if (state is not null)
        {
            lock (state.Gate)
                writers = state.Writers;
        }

        if (conflictName is not null)
        {
            // The local version went next to the remote one; the original name shows the remote version again.
            _hub.Notification(EngineNotification.Create(EngineNotificationKind.UploadConflictKeptBoth, _driveId, _time) with
            {
                Path = path,
                Arguments = new Dictionary<string, string>(StringComparer.Ordinal) { [FileSystemStringKeys.Arguments.ConflictName] = conflictName },
            });
            transfer.Completed();
            BeforeUploadFinalizationForTest?.Invoke();
            if (FinishRecord(record, PendingUploadState.Completed, adopt: null, item, expectedGeneration: generation))
            {
                if (node?.File is { } conflictedState)
                    ReleaseFileLockIfIdle(node, conflictedState);
            }
            else
            {
                ContinueAfterSuccessfulUpload(record, staged, generation, item);
            }
            if (node is not null)
            {
                lock (_tree)
                {
                    if (node.Parent is { } parent)
                        parent.ListingStale = true;
                }
            }

            return;
        }

        VolumeChange? phantomRemoved = null;
        if (node is not null)
        {
            lock (_tree)
            {
                if (!node.Removed || node.Kind == NodeKind.New)
                {
                    if (node.Kind == NodeKind.New)
                        node.Kind = NodeKind.Remote;
                    phantomRemoved = RemoveStandInLocked(node, item.Id);
                    SetIdLocked(node, item.Id);
                    node.IdStale = false;
                    node.RemoteName = item.Name;
                    bool keepTimes = !clean || writers > 0;
                    DateTimeOffset write = node.LastWriteTime;
                    DateTimeOffset creation = node.CreationTime;
                    NodeAttributes attributes = node.Attributes;
                    ApplyRemoteMetadata(node, item, keepLocalTimes: keepTimes);
                    node.Attributes = attributes;
                    if (Options.Write.PreserveModifiedTime || keepTimes)
                    {
                        node.LastWriteTime = write;
                        node.CreationTime = creation;
                    }
                }
            }
        }

        transfer.Completed();
        if (clean && writers == 0)
            BeforeUploadFinalizationForTest?.Invoke();
        if (!clean || writers > 0 || !FinishRecord(record, PendingUploadState.Completed, adopt: staged, item, expectedGeneration: generation))
        {
            ContinueAfterSuccessfulUpload(record, staged, generation, item);
        }
        else
        {
            if (hadFailed)
                _hub.Notification(EngineNotification.Create(EngineNotificationKind.UploadRecovered, _driveId, _time) with { Path = path });
            if (node is not null && state is not null)
                ReleaseFileLockIfIdle(node, state);
        }

        if (node is not null)
        {
            string current = GetPath(node);
            _hub.Changes(phantomRemoved is { } removed ? [removed, VolumeChange.Modified(current)] : [VolumeChange.Modified(current)]);
        }

        RequestSpaceRefresh();
    }

    /// <summary>Preserves an upload record when a writer changed the staging after the sent generation.</summary>
    private void ContinueAfterSuccessfulUpload(UploadRecord record, StagedContent staged, long generation, StorageItem item)
    {
        FileState? state = record.Node?.File;
        int writers = 0;
        int opening = 0;
        if (state is not null)
        {
            lock (state.Gate)
            {
                writers = state.Writers;
                opening = state.PendingWriteOpens;
            }
        }

        lock (record.Gate)
        {
            record.UploadedGeneration = generation;
            record.LastUploadedItem = staged.Generation == generation ? item : null;
            record.Data.RemoteItemId = item.Id.Value;
            record.Data.BaseVersion = item.Version;
            record.Data.BaseContentVersion = item.EffectiveContentVersion;
            record.Data.RemoteSize = item.Size;
            record.Data.RemoteModifiedTime = item.ModifiedUtc;
            record.Data.InPlacePending = false;
            record.Data.State = writers > 0 ? PendingUploadState.Editing : PendingUploadState.Queued;
            record.Data.ErrorStatus = null;
            record.Data.ErrorMessage = null;
            record.Transfer = null;
            record.RoundsUsed = 0;
        }

        SaveRecord(record);
        _hub.PendingUploadChanged(record.ToPending(_driveId));
        if (writers == 0 && opening == 0)
            QueueUpload(record);
    }

    /// <summary>
    /// Removes a node a listing created for an uploaded item while its upload was still running (the listing
    /// arrived between the storage accepting the content and the upload's answer): the uploading node is that
    /// item. Called under the tree lock, before the uploading node takes the item's handle.
    /// </summary>
    /// <returns>The change Windows must learn when a stand-in was shown and is now gone; otherwise <see langword="null"/>.</returns>
    private VolumeChange? RemoveStandInLocked(VfsNode uploading, ItemId uploadedId)
    {
        if (!_byId.TryGetValue(uploadedId, out VfsNode? other) || ReferenceEquals(other, uploading) || other.Removed
            || other.Kind != NodeKind.Remote || other.IsDirectory || !ReferenceEquals(other.Parent, uploading.Parent))
        {
            return null;
        }

        if (HasPendingUpload(other) || (other.File is { } state && state.IsBusy))
            return null;

        string path = GetPathLocked(other);
        RemoveSubtreeLocked(other);
        _logger.LogDebug("A second entry of an uploaded file, listed while its upload ran, was removed.");
        return VolumeChange.Removed(path, isDirectory: false);
    }

    /// <summary>Ends a record: the staged data becomes cached content (or is deleted), the journal entry goes.</summary>
    /// <returns>False when a successful upload became stale before the record could be detached.</returns>
    private bool FinishRecord(UploadRecord record, PendingUploadState finalState, StagedContent? adopt, StorageItem? item, long? expectedGeneration = null)
    {
        VfsNode? node = record.Node;
        FileState? state = node?.File;
        bool keepStagedForReaders = false;
        lock (record.Gate)
        {
            if (record.Finished)
                return true;
            if (state is not null)
            {
                lock (state.Gate)
                {
                    if (expectedGeneration is { } expected &&
                        (!ReferenceEquals(state.Upload, record) || state.Writers > 0 || state.PendingWriteOpens > 0
                         || record.Staged?.Generation != expected))
                        return false;

                    record.Finished = true;
                    record.Data.State = finalState;
                    record.UploadFinishedAt = _time.GetUtcNow();
                    if (ReferenceEquals(state.Upload, record))
                        state.Upload = null;
                    if (adopt is not null && ReferenceEquals(state.Staged, adopt))
                    {
                        keepStagedForReaders = state.Handles.Count > 0;
                        if (!keepStagedForReaders)
                            state.Staged = null;
                        state.StagedCleanItem = keepStagedForReaders ? item : null;
                    }
                    else if (adopt is null && ReferenceEquals(state.Staged, record.Staged))
                    {
                        keepStagedForReaders = state.Handles.Count > 0 && finalState == PendingUploadState.Completed;
                        if (!keepStagedForReaders)
                            state.Staged = null;
                        state.StagedCleanItem = keepStagedForReaders ? item : null;
                    }

                    if (expectedGeneration is not null && state.OwnedCheckOut is not null)
                    {
                        state.CheckOutUploadCompleted = true;
                        state.CheckOutUploadedContentVersion = item?.EffectiveContentVersion;
                    }
                }
            }
            else
            {
                if (expectedGeneration is { } expected && record.Staged?.Generation != expected)
                    return false;
                record.Finished = true;
                record.Data.State = finalState;
                record.UploadFinishedAt = _time.GetUtcNow();
            }
        }

        lock (_uploadsGate)
            _uploads.Remove(record.UploadId);

        StagedContent? staged = record.Staged;
        if (keepStagedForReaders)
        {
            // Open handles keep reading the local copy; it is handed to the cache at the last close.
            _journal.DeleteRecord(record.UploadId);
        }
        else if (adopt is not null && item is not null && staged is not null)
        {
            AdoptStaged(staged, item, record.Data.Path);
            _journal.DeleteRecord(record.UploadId);
        }
        else
        {
            staged?.Dispose();
            _journal.Delete(record.UploadId);
        }

        _hub.PendingUploadChanged(record.ToPending(_driveId));
        return true;
    }

    /// <summary>Moves an uploaded staging file into the content cache as complete content of the item's new version.</summary>
    private void AdoptStaged(StagedContent staged, StorageItem item, string path)
    {
        long size = staged.Size;
        staged.Dispose();
        try
        {
            if (Options.Cache.WriteLifetime <= TimeSpan.Zero)
            {
                AtomicFile.TryDelete(staged.DataPath);
                return;
            }

            string? version = item.EffectiveContentVersion;
            _content.AdoptFile(staged.DataPath, item.Id, version, item.Size ?? size, CacheMatchTime(version, item.ModifiedUtc), BlockSize, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "An uploaded file could not be kept as cached content.");
            AtomicFile.TryDelete(staged.DataPath);
        }
    }

    /// <summary>Throws the unsent changes of a record away; optionally the node reverts to its remote version or disappears.</summary>
    /// <summary>An upload session of discarded data is aborted on the service, so that its parts do not linger (best effort).</summary>
    private void AbortAbandonedSession(string resumeToken)
    {
        if (!ProviderInfo.Can(ProviderCapabilities.PersistentUploadSession))
            return;
        RunBackground(async ct =>
        {
            try
            {
                IUploadSession? session = await CallAsync((p, c) => p.ResumeUploadAsync(resumeToken, c), StorageContext.Upload, ct, retries: 0).ConfigureAwait(false);
                if (session is null)
                    return;
                await using (session.ConfigureAwait(false))
                    await CallAsync((_, c) => session.AbortAsync(c), StorageContext.Upload, ct, retries: 0).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is StorageException or VfsException)
            {
                _logger.LogDebug("An abandoned upload session could not be aborted ({Type}).", ex.GetType().Name);
            }
        });
    }

    private void DiscardRecord(UploadRecord record, TransferStopReason reason, bool revertNode)
    {
        CancellationTokenSource? run;
        lock (record.Gate)
            run = record.RunCancellation;
        try
        {
            run?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The run ended meanwhile.
        }

        record.Transfer?.Cancelled(reason);
        VfsNode? node = record.Node;
        string? resumeToken;
        bool partlySaved;
        lock (record.Gate)
        {
            resumeToken = record.Data.ResumeToken;
            partlySaved = record.Data.InPlacePending;
        }

        if (partlySaved)
            _logger.LogWarning("Pending upload {UploadId} was discarded while the remote file held part of its in-place save; the remote file stays as it is.", record.UploadId);
        FinishRecord(record, PendingUploadState.Discarded, adopt: null, item: null);
        if (node?.File is { } discardedState)
            ReleaseFileLockIfIdle(node, discardedState);
        if (resumeToken is not null)
            AbortAbandonedSession(resumeToken);
        if (!revertNode || node is null)
            return;

        string path;
        bool removed = false;
        lock (_tree)
        {
            path = GetPathLocked(node);
            if (node.Kind == NodeKind.New && !node.Removed)
            {
                RemoveSubtreeLocked(node);
                removed = true;
            }
            else if (node.Remote is { } remote)
            {
                ApplyRemoteMetadata(node, remote, keepLocalTimes: false);
            }
        }

        _hub.Changes([removed ? VolumeChange.Removed(path, false) : VolumeChange.Modified(path)]);
    }

    // ------------------------------------------------------------------ flush of the whole volume

    public ValueTask<VfsResult> FlushAsync(CancellationToken cancellationToken) => FlushAsync(null, cancellationToken);

    public async ValueTask<VfsResult> FlushAsync(IProgress<VolumeFlushProgress>? progress, CancellationToken cancellationToken)
    {
        if (IsDisposed)
            return VfsStatus.VolumeDismounted;
        if (cancellationToken.IsCancellationRequested)
            return VfsStatus.Cancelled;
        if (IsReadOnly)
        {
            lock (_uploadsGate)
                return _uploads.Count == 0 ? VfsStatus.Success : VfsStatus.MediaWriteProtected;
        }

        Interlocked.Exchange(ref _flushSentBytes, 0);
        long started = _time.GetTimestamp();
        ReportFlush(progress, started);
        Task<VfsStatus> all = FlushPendingAsync(cancellationToken);
        while (!all.IsCompleted)
        {
            Task delay = Task.Delay(TimeSpan.FromMilliseconds(500), _time, cancellationToken);
            Task finished = await Task.WhenAny(all, delay).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
                return VfsStatus.Cancelled;
            if (finished == all)
                break;
            ReportFlush(progress, started);
        }

        VfsStatus outcome = await all.ConfigureAwait(false);
        ReportFlush(progress, started);
        if (cancellationToken.IsCancellationRequested)
            return VfsStatus.Cancelled;

        bool failed = outcome != VfsStatus.Success;
        foreach (UploadRecord record in UploadsSnapshot())
        {
            lock (record.Gate)
            {
                if (record.Finished)
                    continue;
                if (record.NeedsAttention || record.Data.State is PendingUploadState.Queued or PendingUploadState.Retrying)
                    failed = true;
            }
        }

        return failed ? VfsStatus.Retry : VfsStatus.Success;
    }

    private async Task<VfsStatus> FlushPendingAsync(CancellationToken token)
    {
        // Do not create a task, timer and transfer entry for every file at disconnect. Entries
        // that never start keep their deferred deadlines if the user cancels the disconnect.
        try
        {
            int failed = 0;
            await Parallel.ForEachAsync(UploadsSnapshot(),
                new ParallelOptions { MaxDegreeOfParallelism = _uploadConcurrency, CancellationToken = token },
                async (record, ct) =>
                {
                    lock (record.Gate)
                    {
                        if (record.Finished || record.NeedsAttention || record.Staged is null)
                            return;
                    }
                    if (await RunRoundAsync(record, UploadTrigger.FlushAll, ct).ConfigureAwait(false) != VfsStatus.Success)
                        Interlocked.Exchange(ref failed, 1);
                }).ConfigureAwait(false);
            return failed == 0 ? VfsStatus.Success : VfsStatus.Retry;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return VfsStatus.Cancelled;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogError(ex, "Saving pending uploads on drive {DriveId} failed.", _driveId);
            return VfsStatus.Retry;
        }
    }

    private void ReportFlush(IProgress<VolumeFlushProgress>? progress, long started)
    {
        if (progress is null)
            return;
        int pending = 0;
        int failed = 0;
        long bytes = 0;
        string? current = null;
        foreach (UploadRecord record in UploadsSnapshot())
        {
            PendingUpload snapshot = record.ToPending(_driveId);
            if (snapshot.IsFinished)
                continue;
            pending++;
            if (snapshot.NeedsAttention)
                failed++;
            bytes += Math.Max(0, snapshot.LocalSize - snapshot.UploadedBytes);
            if (snapshot.State == PendingUploadState.Uploading)
                current ??= snapshot.Path;
        }

        (_, long upload, _, _) = _transfers.Speeds();
        try
        {
            progress.Report(new VolumeFlushProgress
            {
                PendingUploads = pending,
                FailedUploads = failed,
                PendingBytes = bytes,
                SentBytes = Interlocked.Read(ref _flushSentBytes),
                BytesPerSecond = upload,
                CurrentPath = current,
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The flush progress receiver failed.");
        }
    }

    // ------------------------------------------------------------------ progress and throttling of upload streams

    /// <summary>Counts the bytes an upload stream hands to the provider.</summary>
    private sealed class UploadProgress(VfsVolume volume, UploadRecord record, TransferTracker.Transfer transfer, long baseBytes)
    {
        private long _sent = baseBytes;

        public void Add(int bytes)
        {
            long total = Interlocked.Add(ref _sent, bytes);
            Interlocked.Add(ref volume._flushSentBytes, bytes);
            lock (record.Gate)
                record.UploadedBytes = total;
            transfer.Progress(total);
            volume.MarkIo(reading: false);
        }
    }

    /// <summary>Throttles and reports upload progress, restarting the request deadline as the provider reads.</summary>
    private sealed class ThrottledReadStream(
        Stream inner,
        TokenBucket bucket,
        UploadProgress progress,
        CancellationTokenSource deadline,
        TimeSpan timeout) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => inner.CanSeek;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!cancellationToken.CanBeCanceled)
                cancellationToken = deadline.Token;

            int count = Math.Min(buffer.Length, TransferChunkBytes);
            int read = await inner.ReadAsync(buffer[..count], cancellationToken).ConfigureAwait(false);
            if (read > 0)
            {
                // Providers often ask for a full buffer even on the last read and at EOF.
                await bucket.AcquireAsync(read, cancellationToken).ConfigureAwait(false);
                deadline.CancelAfter(timeout);
                progress.Add(read);
            }
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                inner.Dispose();
            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync()
        {
            inner.Dispose();
            return base.DisposeAsync();
        }
    }
}
