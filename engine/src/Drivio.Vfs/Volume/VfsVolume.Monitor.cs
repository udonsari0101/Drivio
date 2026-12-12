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

/// <summary>The engine's view: observers, activity, transfers, pending uploads and the actions on them, journal replay.</summary>
internal sealed partial class VfsVolume
{
    private static readonly TimeSpan IndicatorHold = TimeSpan.FromSeconds(1);

    private long _lastReadIo;
    private long _lastWriteIo;
    private bool _readingIndicator;
    private bool _writingIndicator;

    // Only handles participate in usage, activity and periodic I/O reporting. Keep lock renewal,
    // checkout recovery and disposal on the full tree: those also need files after last close.
    private readonly Lock _activeFilesGate = new();
    private readonly Dictionary<FileState, VfsNode> _activeFiles = [];

    private KeyValuePair<FileState, VfsNode>[] ActiveFiles()
    {
        // Never take a state or tree lock while holding the index lock.
        lock (_activeFilesGate)
            return _activeFiles.Count == 0 ? [] : [.. _activeFiles];
    }

    public IDisposable Subscribe(IVolumeObserver observer) => _hub.Subscribe(observer);

    // ------------------------------------------------------------------ snapshots

    public DriveActivitySnapshot GetActivitySnapshot()
    {
        DateTimeOffset now = _time.GetUtcNow();
        if (IsDisposed)
            return new DriveActivitySnapshot { DriveId = _driveId, Timestamp = now };

        bool monitoring = Options.Monitoring.MonitorProcessAccess;
        (long download, long upload, _, _) = _transfers.Speeds();
        bool reading;
        bool writing;
        lock (_stateGate)
        {
            reading = _readingIndicator;
            writing = _writingIndicator;
        }

        (int total, IReadOnlyList<ListingRefreshQueueEntry> perProcess) = RefreshQueueSnapshot();
        return new DriveActivitySnapshot
        {
            DriveId = _driveId,
            Timestamp = now,
            MonitoringEnabled = monitoring,
            IsReading = reading,
            IsWriting = writing,
            Files = monitoring ? GetOpenFiles() : [],
            DownloadBytesPerSecond = download,
            UploadBytesPerSecond = upload,
            QueuedListingRefreshes = total,
            ListingRefreshQueue = perProcess,
        };
    }

    public IReadOnlyList<OpenFileActivity> GetOpenFiles()
    {
        if (IsDisposed)
            return [];

        var result = new List<(long Opened, OpenFileActivity Activity)>();
        var active = ActiveFiles();
        if (active.Length == 0)
            return [];
        var transfers = _transfers.Snapshot().ToLookup(t => t.Path, StringComparer.OrdinalIgnoreCase);
        foreach ((FileState state, VfsNode node) in active)
        {
            List<VfsFileHandle> handles;
            long readPosition;
            long writePosition;
            long opened;
            CacheEntry? entry;
            StagedContent? staged;
            lock (state.Gate)
            {
                if (state.Handles.Count == 0)
                    continue;
                handles = [.. state.Handles];
                readPosition = state.ReadPosition;
                writePosition = state.WritePosition;
                opened = state.OpenedAt;
                entry = state.Cache;
                staged = state.Staged;
            }

            string path;
            long size;
            lock (_tree)
            {
                path = GetPathLocked(node);
                size = staged?.Size ?? node.Size;
            }

            var processes = handles
                .GroupBy(h => h.Caller.ProcessId)
                .Select(g => new FileProcessUse(g.Key, g.First().Caller.ImageName, g.Any(h => h.CanRead), g.Any(h => h.CanWrite)))
                .ToArray();

            long downloadSpeed = 0;
            long uploadSpeed = 0;
            long uploaded = 0;
            foreach (TransferInfo transfer in transfers[path])
            {
                if (transfer.Direction == TransferDirection.Download)
                {
                    downloadSpeed += transfer.BytesPerSecond;
                }
                else
                {
                    uploadSpeed += transfer.BytesPerSecond;
                    uploaded += transfer.TransferredBytes;
                }
            }

            result.Add((opened, new OpenFileActivity
            {
                Path = path,
                Size = size,
                Processes = processes,
                IsReading = processes.Any(p => p.IsReading),
                IsWriting = processes.Any(p => p.IsWriting),
                ReadPosition = readPosition,
                WritePosition = writePosition,
                DownloadedBytes = staged?.Size ?? entry?.PresentBytes ?? 0,
                DownloadBytesPerSecond = downloadSpeed,
                UploadedBytes = uploaded,
                UploadBytesPerSecond = uploadSpeed,
            }));
        }

        return result.OrderByDescending(r => r.Opened).Select(r => r.Activity).ToArray();
    }

    private List<(VfsNode Node, FileState State)> OpenNodes()
    {
        var result = new List<(VfsNode, FileState)>();
        lock (_tree)
        {
            var stack = new Stack<VfsNode>();
            stack.Push(_root);
            while (stack.Count > 0)
            {
                VfsNode node = stack.Pop();
                if (node.File is { } state)
                    result.Add((node, state));
                if (node.Children is not null)
                {
                    foreach (VfsNode child in node.Children.Values)
                        stack.Push(child);
                }
            }

            foreach (VfsNode orphan in _detachedOpen)
            {
                if (orphan.File is { } state)
                    result.Add((orphan, state));
            }
        }

        return result;
    }

    public IReadOnlyList<TransferInfo> GetTransfers() => IsDisposed ? [] : _transfers.Snapshot();

    public IReadOnlyList<PendingUpload> GetPendingUploads()
    {
        if (IsDisposed)
            return [];
        return UploadsSnapshot()
            .Select(r => r.ToPending(_driveId))
            .Where(p => !p.IsFinished)
            .OrderBy(p => p.AddedAt)
            .ThenBy(p => p.UploadId)
            .ToArray();
    }

    // ------------------------------------------------------------------ actions

    public ValueTask<VfsResult> CancelTransferAsync(long transferId, CancellationToken cancellationToken)
    {
        if (IsDisposed)
            return ValueTask.FromResult<VfsResult>(VfsStatus.VolumeDismounted);

        TransferTracker.Transfer? transfer = _transfers.Find(transferId);
        if (transfer is null)
            return ValueTask.FromResult<VfsResult>(VfsStatus.ObjectNameNotFound);

        UploadRecord? waiting = UploadsSnapshot().FirstOrDefault(r => ReferenceEquals(r.Transfer, transfer));
        if (waiting is not null)
        {
            bool running;
            lock (waiting.Gate)
            {
                running = waiting.Running;
                if (!running)
                {
                    // A waiting (deferred or queued) upload is stopped: the file stays as a failed pending upload.
                    waiting.DueAt = null;
                    waiting.Data.State = PendingUploadState.Failed;
                    waiting.Data.ErrorStatus = VfsStatus.Cancelled;
                    waiting.RoundsUsed = Options.Write.Retry.Rounds;
                    waiting.Transfer = null;
                }
            }

            if (!running)
            {
                transfer.Cancelled(TransferStopReason.UserCancelled);
                SaveRecord(waiting);
                _hub.PendingUploadChanged(waiting.ToPending(_driveId));
                return ValueTask.FromResult(VfsResult.Success);
            }
        }

        return ValueTask.FromResult<VfsResult>(transfer.Cancel() ? VfsStatus.Success : VfsStatus.ObjectNameNotFound);
    }

    public ValueTask<VfsResult> RetryUploadAsync(long uploadId, UploadConflictPolicy? conflictPolicy, CancellationToken cancellationToken)
    {
        if (IsDisposed)
            return ValueTask.FromResult<VfsResult>(VfsStatus.VolumeDismounted);
        UploadRecord? record = FindRecord(uploadId);
        if (record is null)
            return ValueTask.FromResult<VfsResult>(VfsStatus.ObjectNameNotFound);
        if (IsReadOnly)
            return ValueTask.FromResult<VfsResult>(VfsStatus.MediaWriteProtected);
        if (!IsReleased(record))
            return ValueTask.FromResult<VfsResult>(VfsStatus.InvalidDeviceState);

        lock (record.Gate)
        {
            if (record.Running || record.Data.State == PendingUploadState.Editing && record.Node?.File is { Writers: > 0 })
                return ValueTask.FromResult<VfsResult>(VfsStatus.InvalidDeviceState);
            record.ConflictOverride = conflictPolicy;
            record.RoundsUsed = 0;
            record.DueAt = null;
            record.Data.State = PendingUploadState.Queued;
            record.Data.ErrorStatus = null;
            record.Data.ErrorMessage = null;
        }

        SaveRecord(record);
        QueueUpload(record);
        return ValueTask.FromResult(VfsResult.Success);
    }

    public ValueTask<VfsResult> DiscardUploadAsync(long uploadId, CancellationToken cancellationToken)
    {
        if (IsDisposed)
            return ValueTask.FromResult<VfsResult>(VfsStatus.VolumeDismounted);
        UploadRecord? record = FindRecord(uploadId);
        if (record is null)
            return ValueTask.FromResult<VfsResult>(VfsStatus.ObjectNameNotFound);
        if (record.Node?.File is { } state)
        {
            lock (state.Gate)
            {
                if (state.Handles.Count > 0)
                    return ValueTask.FromResult<VfsResult>(VfsStatus.SharingViolation);
            }
        }

        DiscardRecord(record, TransferStopReason.UserCancelled, revertNode: true);
        return ValueTask.FromResult(VfsResult.Success);
    }

    public async ValueTask<VfsResult> SaveUploadCopyAsync(long uploadId, string destinationPath, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destinationPath);
        if (IsDisposed)
            return VfsStatus.VolumeDismounted;
        UploadRecord? record = FindRecord(uploadId);
        if (record is null)
            return VfsStatus.ObjectNameNotFound;
        StagedContent? staged;
        lock (record.Gate)
            staged = record.Staged;
        if (staged is null)
            return VfsStatus.ObjectNameNotFound;
        if (!Path.IsPathFullyQualified(destinationPath) || Path.GetDirectoryName(destinationPath) is not { } directory)
            return VfsStatus.ObjectPathInvalid;

        try
        {
            List<(long Start, long End)> gaps = staged.GetBaseGaps(0, staged.Size);
            if (gaps.Count > 0 && record.Node is { } node)
                await FillBaseAsync(node, GetOrCreateState(node), staged, gaps, cachedOnly: false, null, cancellationToken).ConfigureAwait(false);
            else if (gaps.Count > 0)
                return VfsStatus.FileCorrupt;
        }
        catch (Exception ex)
        {
            return Fail(ex, StorageContext.Read);
        }

        string temporary = Path.Combine(directory, $".{Guid.NewGuid():N}.drivio-part");
        bool created = false;
        try
        {
            if (string.Equals(Path.GetFullPath(destinationPath), staged.DataPath, StringComparison.OrdinalIgnoreCase))
                return VfsStatus.ObjectPathInvalid;
            await using (Stream source = await staged.OpenCopyAsync(cancellationToken).ConfigureAwait(false))
            await using (var destination = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                created = true;
                await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, destinationPath, overwrite: true);
            return VfsStatus.Success;
        }
        catch (Exception ex)
        {
            if (created)
                AtomicFile.TryDelete(temporary);
            return ex switch
            {
                OperationCanceledException => VfsStatus.Cancelled,
                DirectoryNotFoundException => VfsStatus.ObjectPathNotFound,
                UnauthorizedAccessException => VfsStatus.AccessDenied,
                IOException io when (io.HResult & 0xFFFF) is 112 or 39 => VfsStatus.DiskFull,
                IOException => VfsStatus.FileCorrupt,
                _ => VfsStatus.InternalError,
            };
        }
    }

    private UploadRecord? FindRecord(long uploadId)
    {
        lock (_uploadsGate)
            return _uploads.GetValueOrDefault(uploadId) is { Finished: false } record ? record : null;
    }

    // ------------------------------------------------------------------ journal replay

    public async ValueTask<JournalReplayResult> ReplayJournalAsync(CancellationToken cancellationToken)
    {
        await _replayGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_replay is not null)
                return _replay with { Replayed = false };

            (List<UploadRecordData> records, int damaged) = _journal.LoadAll();
            int recovered = 0;
            long bytes = 0;
            var queue = new List<UploadRecord>();
            foreach (UploadRecordData data in records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                UploadRecord? restored;
                lock (_uploadsGate)
                    _uploads.TryGetValue(data.UploadId, out restored);
                if (restored is not null)
                {
                    // An earlier call can be cancelled while placing the next file, before
                    // lock recovery and dispatch. Reuse its attached record and staging.
                    lock (restored.Gate)
                    {
                        if (restored.Finished || (restored.Data.Causes & PendingUploadCauses.Recovered) == 0)
                            continue;
                        recovered++;
                        bytes += restored.Data.LocalSize;
                        if (restored.Data.State == PendingUploadState.Queued && !restored.Queued
                            && !restored.Running && restored.DueAt is null)
                            queue.Add(restored);
                    }
                    continue;
                }

                StagedContent staged;
                try
                {
                    staged = StagedContent.Open(
                        _journal.GetDataPath(data.UploadId),
                        data.LocalSize,
                        data.BaseLimit,
                        RangeSet.FromPairs(data.Valid),
                        truncateFile: false,
                        data.Changed is null ? null : RangeSet.FromPairs(data.Changed),
                        data.ChangedLowWater, recover: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "The staged data of pending upload {UploadId} could not be opened.", data.UploadId);
                    damaged++;
                    continue;
                }

                // Every record is tried again at the next connection, finally failed ones included; only a
                // conflict waits for the user's decision.
                data.Causes |= PendingUploadCauses.Recovered;
                if (data.State != PendingUploadState.Conflict)
                    data.State = PendingUploadState.Queued;
                var record = new UploadRecord(data) { Staged = staged, UploadedGeneration = -1 };
                if (data.ResumeToken is not null)
                    staged.BeforeEdit(() => InvalidateSessionBeforeEdit(record));
                try
                {
                    record.Node = await PlaceRecoveredAsync(record, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is StorageException or VfsException)
                {
                    _logger.LogWarning("Pending upload {UploadId} could not be placed in the folder tree yet ({Type}).", data.UploadId, ex.GetType().Name);
                }
                catch
                {
                    // This record has no owner yet. Keep the bytes for the next replay.
                    staged.Dispose();
                    throw;
                }

                lock (_uploadsGate)
                    _uploads[data.UploadId] = record;
                SaveRecord(record);
                _hub.PendingUploadChanged(record.ToPending(_driveId));
                recovered++;
                bytes += data.LocalSize;
                if (!record.NeedsAttention)
                    queue.Add(record);
            }

            _replay = new JournalReplayResult { RecoveredUploads = recovered, RecoveredBytes = bytes, DamagedRecords = damaged, Replayed = true };
            if (damaged > 0)
            {
                _hub.Notification(EngineNotification.Create(EngineNotificationKind.CacheFailure, _driveId, _time) with
                {
                    Status = VfsStatus.FileCorrupt,
                    Arguments = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        [FileSystemStringKeys.Arguments.Directory] = _locations.StagingDirectory,
                    },
                });
            }
            if (recovered > 0)
            {
                _logger.LogInformation("Recovered {Count} pending uploads ({Bytes} bytes) of drive {DriveId}.", recovered, bytes, _driveId);
                _hub.Notification(EngineNotification.Create(EngineNotificationKind.PendingUploadsRecovered, _driveId, _time) with
                {
                    Arguments = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        [FileSystemStringKeys.Arguments.Count] = recovered.ToString(CultureInfo.InvariantCulture),
                        [FileSystemStringKeys.Arguments.Bytes] = bytes.ToString(CultureInfo.InvariantCulture),
                    },
                });
            }

            // Locks an earlier session left behind are released before the recovered uploads start: a lock taken
            // through an earlier provider instance would refuse them.
            try
            {
                await ReleaseLeftoverLocksAsync(cancellationToken).ConfigureAwait(false);
                await RestoreCheckOutsAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The recovered uploads are queued all the same; the cancellation is reported below.
            }

            foreach (UploadRecord record in queue)
                QueueUpload(record);
            cancellationToken.ThrowIfCancellationRequested();
            return _replay;
        }
        finally
        {
            _replayGate.Release();
        }
    }

    /// <summary>Puts a recovered record back into the tree at its path (resolving its folder).</summary>
    private async ValueTask<VfsNode?> PlaceRecoveredAsync(UploadRecord record, CancellationToken cancellationToken)
    {
        UploadRecordData data = record.Data;
        if (VfsPath.GetParent(data.Path) is not { } folderPath)
            return null;
        string name = VfsPath.GetName(data.Path);
        string[] components = VfsPath.Split(folderPath);
        (VfsStatus status, VfsNode? folder) = await ResolveAsync(components, components.Length, FilePolicyDecision.Standard, cancellationToken).ConfigureAwait(false);
        if (status != VfsStatus.Success || folder is null || !folder.IsDirectory)
            return null;

        VfsNode? existing = await FindChildAsync(folder, name, cachedOnly: false, cancellationToken).ConfigureAwait(false);
        VfsNode node;
        if (existing is not null && !existing.IsDirectory)
        {
            node = existing;
        }
        else if (existing is not null)
        {
            return null;
        }
        else
        {
            DateTimeOffset when = data.LocalModifiedTime;
            node = new VfsNode(NextIndex(), isDirectory: false, data.RemoteItemId is null ? NodeKind.New : NodeKind.Remote)
            {
                RemoteName = data.RemoteName,
                Attributes = data.Attributes,
                CreationTime = data.CreationTime ?? when,
                LastAccessTime = when,
                LastWriteTime = data.RequestedModifiedTime ?? when,
                ChangeTime = when,
            };
            lock (_tree)
            {
                if (data.RemoteItemId is { Length: > 0 } remote)
                    node.Id = new ItemId(remote);
                AttachLocked(folder, node, name);
            }
        }

        FileState state = GetOrCreateState(node);
        lock (state.Gate)
        {
            state.Upload = record;
            state.Staged = record.Staged;
        }

        lock (_tree)
        {
            node.Size = record.Staged?.Size ?? data.LocalSize;
            if (data.RequestedModifiedTime is { } requested)
                node.LastWriteTime = requested;
        }

        return node;
    }

    // ------------------------------------------------------------------ activity

    private bool IsMetadataOperation(FileOperationKind operation) => operation is
        FileOperationKind.Lookup or FileOperationKind.ListDirectory or FileOperationKind.SetBasicInfo
        or FileOperationKind.Flush or FileOperationKind.Cleanup or FileOperationKind.Close;

    internal void RecordActivity(VfsFileHandle handle, FileOperationKind operation, string path, long bytes, long? offset, VfsStatus result, long started, string? targetPath = null)
    {
        MonitoringOptions monitoring = Options.Monitoring;
        if (!monitoring.MonitorProcessAccess || handle.Decision.Has(FilePolicyEffects.SuppressActivity))
            return;
        if (IsMetadataOperation(operation) && !monitoring.IncludeMetadataOperations)
            return;

        _hub.FileActivity(new FileActivity
        {
            Timestamp = _time.GetUtcNow(),
            DriveId = _driveId,
            Operation = operation,
            Path = path,
            TargetPath = targetPath,
            ProcessId = handle.Caller.ProcessId,
            ProcessName = handle.Caller.ImageName,
            Origin = handle.Caller.Origin,
            HandleId = handle.HandleId,
            Bytes = bytes,
            Offset = offset,
            Duration = _time.GetElapsedTime(started),
            Result = result,
            PolicyRuleId = handle.Decision.RuleId,
        });
    }

    private void RecordMetadataActivity(CallerInfo who, FileOperationKind operation, string path, VfsStatus result, long started, FilePolicyDecision decision)
    {
        MonitoringOptions monitoring = Options.Monitoring;
        if (!monitoring.MonitorProcessAccess || decision.Has(FilePolicyEffects.SuppressActivity))
            return;
        if (IsMetadataOperation(operation) && !monitoring.IncludeMetadataOperations)
            return;

        _hub.FileActivity(new FileActivity
        {
            Timestamp = _time.GetUtcNow(),
            DriveId = _driveId,
            Operation = operation,
            Path = path,
            ProcessId = who.ProcessId,
            ProcessName = who.ImageName,
            Origin = who.Origin,
            Duration = _time.GetElapsedTime(started),
            Result = result,
            PolicyRuleId = decision.RuleId,
        });
    }

    /// <summary>Reads and writes of one handle that follow each other within the progress interval become one event.</summary>
    private void RecordContentActivity(VfsFileHandle handle, FileOperationKind operation, long offset, long bytes, VfsStatus result, long started)
    {
        if (!Options.Monitoring.MonitorProcessAccess)
            return;
        long now = _time.GetTimestamp();
        TimeSpan duration = _time.GetElapsedTime(started, now);
        PendingActivity? flush = null;
        lock (handle.ReadGate)
        {
            PendingActivity? current = handle.Accumulated;
            if (current is not null && current.Operation == operation && result == VfsStatus.Success && current.Result == VfsStatus.Success
                && _time.GetElapsedTime(current.FirstTimestamp, now) < Options.Monitoring.ProgressInterval)
            {
                current.Bytes += bytes;
                current.Duration += duration;
                return;
            }

            flush = current;
            handle.Accumulated = new PendingActivity
            {
                Operation = operation,
                Path = GetPath(handle.Node),
                Offset = offset,
                Bytes = bytes,
                Duration = duration,
                FirstTimestamp = now,
                Result = result,
            };
        }

        if (flush is not null)
            EmitAccumulated(handle, flush);
    }

    private void FlushAccumulated(VfsFileHandle handle, bool onlyStale = false)
    {
        PendingActivity? flush;
        lock (handle.ReadGate)
        {
            flush = handle.Accumulated;
            if (flush is null)
                return;
            if (onlyStale && _time.GetElapsedTime(flush.FirstTimestamp) < Options.Monitoring.ProgressInterval)
                return;
            handle.Accumulated = null;
        }

        EmitAccumulated(handle, flush);
    }

    private void EmitAccumulated(VfsFileHandle handle, PendingActivity activity) =>
        _hub.FileActivity(new FileActivity
        {
            Timestamp = _time.GetUtcNow(),
            DriveId = _driveId,
            Operation = activity.Operation,
            Path = activity.Path,
            ProcessId = handle.Caller.ProcessId,
            ProcessName = handle.Caller.ImageName,
            Origin = handle.Caller.Origin,
            HandleId = handle.HandleId,
            Bytes = activity.Bytes,
            Offset = activity.Offset,
            Duration = activity.Duration,
            Result = activity.Result,
            PolicyRuleId = handle.Decision.RuleId,
        });

    /// <summary>Lights the drive's read or write indicator; the ticker turns it off after a second without traffic.</summary>
    internal void MarkIo(bool reading)
    {
        long now = _time.GetTimestamp();
        bool changed = false;
        bool readingNow;
        bool writingNow;
        lock (_stateGate)
        {
            if (reading)
            {
                _lastReadIo = now;
                if (!_readingIndicator)
                {
                    _readingIndicator = true;
                    changed = true;
                }
            }
            else
            {
                _lastWriteIo = now;
                if (!_writingIndicator)
                {
                    _writingIndicator = true;
                    changed = true;
                }
            }

            readingNow = _readingIndicator;
            writingNow = _writingIndicator;
        }

        if (changed)
            _hub.IoIndicators(_driveId, readingNow, writingNow);
    }

    private void DecayIndicators()
    {
        long now = _time.GetTimestamp();
        bool changed = false;
        bool reading;
        bool writing;
        lock (_stateGate)
        {
            if (_readingIndicator && _time.GetElapsedTime(_lastReadIo, now) >= IndicatorHold)
            {
                _readingIndicator = false;
                changed = true;
            }

            if (_writingIndicator && _time.GetElapsedTime(_lastWriteIo, now) >= IndicatorHold)
            {
                _writingIndicator = false;
                changed = true;
            }

            reading = _readingIndicator;
            writing = _writingIndicator;
        }

        if (changed)
            _hub.IoIndicators(_driveId, reading, writing);
    }
}
