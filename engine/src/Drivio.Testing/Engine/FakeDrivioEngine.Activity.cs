using System.Collections.Frozen;
using System.Globalization;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Security;

namespace Drivio.Testing.Engine;

public sealed partial class FakeDrivioEngine
{
    /// <summary>Live activity, transfers, pending uploads and the saving state.</summary>
    internal sealed class ActivityService(FakeDrivioEngine engine) : IActivityService
    {
        private readonly List<Subscription> _subscriptions = [];
        private SaveStatus _saveStatus = SaveStatus.Idle;
        private long _nextId;

        public event EventHandler<EngineEventArgs<SaveStatus>>? SaveStatusChanged;

        internal FakeDrivioEngine Engine => engine;

        public SaveStatus SaveStatus => Volatile.Read(ref _saveStatus);

        public ValueTask<IAsyncDisposable> SubscribeAsync(ActivitySubscription? subscription, IActivityObserver observer, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(observer);
            cancellationToken.ThrowIfCancellationRequested();
            subscription ??= new ActivitySubscription();
            lock (engine.Gate)
            {
                var entry = new Subscription(this, ++_nextId, subscription, observer);
                _subscriptions.Add(entry);
                if (subscription.IncludeCurrentState)
                {
                    Guid? drive = subscription.DriveId;
                    entry.Deliver(engine, new ActivityBatch
                    {
                        IsInitial = true,
                        Snapshots = Wants(subscription, ActivityStreams.Snapshots) ? Snapshots(drive) : [],
                        Transfers = Wants(subscription, ActivityStreams.Transfers) ? Transfers(drive) : [],
                        PendingUploads = Wants(subscription, ActivityStreams.PendingUploads) ? Uploads(drive) : [],
                    });
                }

                return ValueTask.FromResult<IAsyncDisposable>(entry);
            }
        }

        public ValueTask<IReadOnlyList<DriveActivitySnapshot>> GetSnapshotsAsync(Guid? driveId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (engine.Gate)
            {
                return ValueTask.FromResult(engine.Guard(GuardedOperation.ViewProcessMonitor) is null ? Snapshots(driveId) : []);
            }
        }

        public ValueTask<IReadOnlyList<TransferInfo>> GetTransfersAsync(Guid? driveId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (engine.Gate)
            {
                return ValueTask.FromResult(engine.Guard(GuardedOperation.ManageCacheAndUploads) is null ? Transfers(driveId) : []);
            }
        }

        public ValueTask<IReadOnlyList<PendingUpload>> GetPendingUploadsAsync(Guid? driveId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (engine.Gate)
            {
                return ValueTask.FromResult(engine.Guard(GuardedOperation.ManageCacheAndUploads) is null ? Uploads(driveId) : []);
            }
        }

        public ValueTask<ActivityActionResult> CancelTransferAsync(Guid driveId, long transferId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (engine.Gate)
            {
                if (Refuse(driveId, out DriveEntry? entry) is { } refused)
                {
                    return ValueTask.FromResult(refused);
                }

                int index = entry!.Transfers.FindIndex(transfer => transfer.TransferId == transferId && !transfer.IsFinished);
                if (index < 0)
                {
                    return ValueTask.FromResult(new ActivityActionResult { Status = VfsStatus.ObjectNameNotFound });
                }

                TransferInfo cancelled = entry.Transfers[index] with { State = TransferState.Cancelled, StopReason = TransferStopReason.UserCancelled, CompletedAt = engine.Now, BytesPerSecond = 0 };
                entry.Transfers[index] = cancelled;
                var changedUploads = new List<PendingUpload>();
                if (cancelled.Direction == TransferDirection.Upload)
                {
                    for (int i = 0; i < entry.Uploads.Count; i++)
                    {
                        if (entry.Uploads[i] is { IsFinished: false } upload && upload.Path == cancelled.Path)
                        {
                            entry.Uploads[i] = upload with { State = PendingUploadState.Failed };
                            changedUploads.Add(entry.Uploads[i]);
                        }
                    }
                }

                Publish(driveId, transfers: [cancelled], uploads: changedUploads);
                return ValueTask.FromResult(ActivityActionResult.Success);
            }
        }

        public ValueTask<ActivityActionResult> RetryUploadAsync(Guid driveId, long uploadId, UploadConflictPolicy? conflictPolicy, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (engine.Gate)
            {
                if (Refuse(driveId, out DriveEntry? entry) is { } refused)
                {
                    return ValueTask.FromResult(refused);
                }

                int index = entry!.Uploads.FindIndex(upload => upload.UploadId == uploadId && !upload.IsFinished);
                if (index < 0)
                {
                    return ValueTask.FromResult(new ActivityActionResult { Status = VfsStatus.ObjectNameNotFound });
                }

                if (entry.Uploads[index].State is PendingUploadState.Editing or PendingUploadState.Uploading or PendingUploadState.Retrying)
                {
                    return ValueTask.FromResult(new ActivityActionResult { Status = VfsStatus.InvalidDeviceState });
                }

                if (entry.Definition.Behavior.ReadOnly)
                {
                    return ValueTask.FromResult(new ActivityActionResult { Status = VfsStatus.MediaWriteProtected });
                }

                entry.Uploads[index] = entry.Uploads[index] with { State = PendingUploadState.Queued };
                Publish(driveId, uploads: [entry.Uploads[index]]);
                _ = RunUploadAsync(driveId, uploadId);
                return ValueTask.FromResult(ActivityActionResult.Success);
            }
        }

        public async ValueTask<ActivityBatchResult> RetryAllUploadsAsync(Guid? driveId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            List<(Guid Drive, long Upload)> candidates;
            lock (engine.Gate)
            {
                if (engine.Guard(GuardedOperation.ManageCacheAndUploads, driveId) is { } locked)
                {
                    return new ActivityBatchResult(0, 0, locked);
                }

                candidates = [.. engine.DriveEntries.Values
                    .Where(entry => driveId is null || entry.Definition.Id == driveId)
                    .SelectMany(entry => entry.Uploads.Where(upload => upload.State is PendingUploadState.Failed or PendingUploadState.Conflict)
                        .Select(upload => (entry.Definition.Id, upload.UploadId)))];
            }

            int started = 0;
            int skipped = 0;
            foreach ((Guid drive, long upload) in candidates)
            {
                ActivityActionResult result = await RetryUploadAsync(drive, upload, null, cancellationToken).ConfigureAwait(false);
                if (result.Succeeded)
                {
                    started++;
                }
                else
                {
                    skipped++;
                }
            }

            return new ActivityBatchResult(started, skipped);
        }

        public ValueTask<ActivityActionResult> DiscardUploadAsync(Guid driveId, long uploadId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (engine.Gate)
            {
                if (Refuse(driveId, out DriveEntry? entry) is { } refused)
                {
                    return ValueTask.FromResult(refused);
                }

                int index = entry!.Uploads.FindIndex(upload => upload.UploadId == uploadId && !upload.IsFinished);
                if (index < 0)
                {
                    return ValueTask.FromResult(new ActivityActionResult { Status = VfsStatus.ObjectNameNotFound });
                }

                PendingUpload upload = entry.Uploads[index];
                if (entry.OpenFiles.Any(file => string.Equals(file.Path, upload.Path, StringComparison.OrdinalIgnoreCase)))
                {
                    return ValueTask.FromResult(new ActivityActionResult { Status = VfsStatus.SharingViolation });
                }

                entry.Uploads[index] = upload with { State = PendingUploadState.Discarded, UploadFinishedAt = engine.Now };
                Publish(driveId, uploads: [entry.Uploads[index]]);
                return ValueTask.FromResult(ActivityActionResult.Success);
            }
        }

        public ValueTask<ActivityActionResult> SaveUploadCopyAsync(Guid driveId, long uploadId, string destinationPath, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(destinationPath);
            cancellationToken.ThrowIfCancellationRequested();
            lock (engine.Gate)
            {
                if (Refuse(driveId, out DriveEntry? entry) is { } refused)
                {
                    return ValueTask.FromResult(refused);
                }

                PendingUpload? upload = entry!.Uploads.Find(candidate => candidate.UploadId == uploadId && !candidate.IsFinished);
                if (upload is null)
                {
                    return ValueTask.FromResult(new ActivityActionResult { Status = VfsStatus.ObjectNameNotFound });
                }

                if (!Path.IsPathFullyQualified(destinationPath))
                {
                    return ValueTask.FromResult(new ActivityActionResult { Status = VfsStatus.ObjectPathNotFound });
                }

                engine.Files[destinationPath] = new byte[Math.Clamp(upload.LocalSize, 0, 1 << 20)];
                return ValueTask.FromResult(ActivityActionResult.Success);
            }
        }

        public ValueTask<SaveStatus> GetSaveStatusAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(SaveStatus);
        }

        public ValueTask<EngineResult> ResolveSavingAsync(SaveDecision decision, IReadOnlyList<Guid>? driveIds, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (engine.Gate)
            {
                foreach (DriveEntry entry in engine.DriveEntries.Values.Where(entry => driveIds is null || driveIds.Contains(entry.Definition.Id)))
                {
                    entry.SaveDecision?.TrySetResult(decision);
                }
            }

            return ValueTask.FromResult(EngineResult.Success);
        }

        // ------------------------------------------------------------------ internal

        internal PendingUpload AddPendingUpload(Guid driveId, string path, long bytes, PendingUploadState state)
        {
            ArgumentNullException.ThrowIfNull(path);
            lock (engine.Gate)
            {
                DriveEntry entry = engine.Entry(driveId);
                var upload = new PendingUpload
                {
                    UploadId = ++_nextId,
                    DriveId = driveId,
                    State = state,
                    Path = path,
                    RemoteName = VfsPath.GetName(path),
                    LocalSize = bytes,
                    LocalModifiedTime = engine.Now,
                    AddedAt = engine.Now,
                };
                entry.Uploads.Add(upload);
                Publish(driveId, uploads: [upload]);
                return upload;
            }
        }

        internal TransferInfo AddTransfer(Guid driveId, string path, TransferDirection direction, long totalBytes)
        {
            ArgumentNullException.ThrowIfNull(path);
            lock (engine.Gate)
            {
                DriveEntry entry = engine.Entry(driveId);
                var transfer = new TransferInfo
                {
                    TransferId = ++_nextId,
                    DriveId = driveId,
                    Direction = direction,
                    Path = path,
                    State = TransferState.Running,
                    TotalBytes = totalBytes,
                    QueuedAt = engine.Now,
                    StartedAt = engine.Now,
                };
                entry.Transfers.Add(transfer);
                Publish(driveId, transfers: [transfer]);
                return transfer;
            }
        }

        internal void UpdateTransfer(Guid driveId, long transferId, long transferredBytes, TransferState? state)
        {
            lock (engine.Gate)
            {
                DriveEntry entry = engine.Entry(driveId);
                int index = entry.Transfers.FindIndex(transfer => transfer.TransferId == transferId);
                if (index < 0)
                {
                    throw new ArgumentException("No transfer has this id.", nameof(transferId));
                }

                TransferInfo current = entry.Transfers[index];
                TransferState next = state ?? current.State;
                bool finished = next is TransferState.Completed or TransferState.Failed or TransferState.Cancelled;
                TimeSpan elapsed = engine.Now - (current.StartedAt ?? current.QueuedAt);
                TransferInfo updated = current with
                {
                    State = next,
                    TransferredBytes = transferredBytes,
                    BytesPerSecond = finished || elapsed <= TimeSpan.Zero ? 0 : (long)(transferredBytes / elapsed.TotalSeconds),
                    CompletedAt = finished ? engine.Now : null,
                    StopReason = next == TransferState.Completed ? TransferStopReason.Completed : current.StopReason,
                };
                entry.Transfers[index] = updated;
                Publish(driveId, transfers: [updated]);
                if (finished)
                {
                    entry.Transfers.RemoveAt(index);
                    engine.DriveManagerImpl.UpdateCounters(entry);
                }
            }
        }

        internal void AddFileActivity(FileActivity activity)
        {
            ArgumentNullException.ThrowIfNull(activity);
            lock (engine.Gate)
            {
                Publish(activity.DriveId, fileOperations: [activity]);
            }
        }

        internal void CompleteUploads(Guid driveId)
        {
            lock (engine.Gate)
            {
                if (!engine.DriveEntries.TryGetValue(driveId, out DriveEntry? entry))
                {
                    return;
                }

                var changed = new List<PendingUpload>();
                for (int i = 0; i < entry.Uploads.Count; i++)
                {
                    if (!entry.Uploads[i].IsFinished)
                    {
                        entry.Uploads[i] = entry.Uploads[i] with { State = PendingUploadState.Completed, UploadedBytes = entry.Uploads[i].LocalSize, UploadFinishedAt = engine.Now };
                        changed.Add(entry.Uploads[i]);
                    }
                }

                if (changed.Count > 0)
                {
                    Publish(driveId, uploads: changed);
                }
            }
        }

        /// <summary>Announces the saving state: <see langword="null"/> when nothing is being saved any more.</summary>
        internal void PublishSaving(SaveReason? reason)
        {
            lock (engine.Gate)
            {
                List<DriveEntry> saving = [.. engine.OrderedEntries().Where(entry => entry.Status.State == DriveState.SavingPendingUploads)];
                SaveStatus next = reason is null && saving.Count == 0
                    ? SaveStatus.Idle
                    : new SaveStatus
                    {
                        Reason = reason ?? (_saveStatus.Reason == SaveReason.None ? SaveReason.Disconnect : _saveStatus.Reason),
                        Drives = [.. saving.Select(entry => new DriveSaveStatus
                        {
                            DriveId = entry.Definition.Id,
                            Name = entry.Definition.Name,
                            PendingUploads = entry.ActivePendingUploads,
                            FailedUploads = entry.Uploads.Count(upload => upload.State == PendingUploadState.Failed),
                            PendingBytes = entry.Uploads.Where(upload => !upload.IsFinished).Sum(upload => upload.LocalSize - upload.UploadedBytes),
                        })],
                        PendingUploads = saving.Sum(entry => entry.ActivePendingUploads),
                        PendingBytes = saving.Sum(entry => entry.Uploads.Where(upload => !upload.IsFinished).Sum(upload => upload.LocalSize - upload.UploadedBytes)),
                        StartedUtc = _saveStatus.StartedUtc ?? engine.Now,
                        CanCancel = true,
                    };
                if (saving.Count == 0 && reason is null && _saveStatus == SaveStatus.Idle)
                {
                    return;
                }

                Volatile.Write(ref _saveStatus, next);
                engine.Raise(SaveStatusChanged, engine, next);
                engine.LifetimeImpl.SavingChanged(next.IsSaving);
            }
        }

        private async Task RunUploadAsync(Guid driveId, long uploadId)
        {
            await engine.StepDelayAsync(CancellationToken.None).ConfigureAwait(false);
            Step(PendingUploadState.Uploading);
            await engine.StepDelayAsync(CancellationToken.None).ConfigureAwait(false);
            Step(PendingUploadState.Completed);

            void Step(PendingUploadState state)
            {
                lock (engine.Gate)
                {
                    if (!engine.DriveEntries.TryGetValue(driveId, out DriveEntry? entry))
                    {
                        return;
                    }

                    int index = entry.Uploads.FindIndex(upload => upload.UploadId == uploadId && !upload.IsFinished);
                    if (index >= 0)
                    {
                        PendingUpload upload = entry.Uploads[index];
                        entry.Uploads[index] = upload with
                        {
                            State = state,
                            UploadStartedAt = state == PendingUploadState.Uploading ? engine.Now : upload.UploadStartedAt,
                            UploadedBytes = state == PendingUploadState.Completed ? upload.LocalSize : upload.UploadedBytes,
                            UploadFinishedAt = state == PendingUploadState.Completed ? engine.Now : null,
                        };
                        Publish(driveId, uploads: [entry.Uploads[index]]);
                    }
                }
            }
        }

        private ActivityActionResult? Refuse(Guid driveId, out DriveEntry? entry)
        {
            entry = null;
            if (engine.Guard(GuardedOperation.ManageCacheAndUploads, driveId) is { } locked)
            {
                return new ActivityActionResult { Error = locked };
            }

            if (!engine.DriveEntries.TryGetValue(driveId, out entry))
            {
                return new ActivityActionResult { Error = EngineError.Create(EngineErrorKind.DriveNotFound, "No drive has this id.", driveId) };
            }

            return null;
        }

        private void Publish(
            Guid driveId,
            IReadOnlyList<TransferInfo>? transfers = null,
            IReadOnlyList<PendingUpload>? uploads = null,
            IReadOnlyList<FileActivity>? fileOperations = null)
        {
            if (engine.DriveEntries.TryGetValue(driveId, out DriveEntry? entry))
            {
                engine.DriveManagerImpl.UpdateCounters(entry);
            }

            foreach (Subscription subscription in _subscriptions.ToArray())
            {
                ActivitySubscription wanted = subscription.Options;
                if (wanted.DriveId is { } only && only != driveId)
                {
                    continue;
                }

                IReadOnlyList<FileActivity> operations = Wants(wanted, ActivityStreams.FileOperations) ? fileOperations ?? [] : [];
                int dropped = Math.Max(0, operations.Count - Math.Max(1, wanted.MaxFileOperationsPerBatch));
                var batch = new ActivityBatch
                {
                    Transfers = Wants(wanted, ActivityStreams.Transfers) ? transfers ?? [] : [],
                    PendingUploads = Wants(wanted, ActivityStreams.PendingUploads) ? uploads ?? [] : [],
                    FileOperations = dropped > 0 ? [.. operations.Skip(dropped)] : operations,
                    DroppedFileOperations = dropped,
                    Snapshots = Wants(wanted, ActivityStreams.Snapshots) ? Snapshots(driveId) : [],
                };
                if (batch.Transfers.Count + batch.PendingUploads.Count + batch.FileOperations.Count + batch.Snapshots.Count > 0)
                {
                    subscription.Deliver(engine, batch);
                }
            }
        }

        private IReadOnlyList<DriveActivitySnapshot> Snapshots(Guid? driveId) =>
        [
            .. engine.OrderedEntries()
                .Where(entry => entry.Status.Mount is not null && (driveId is null || entry.Definition.Id == driveId))
                .Select(entry => new DriveActivitySnapshot
                {
                    DriveId = entry.Definition.Id,
                    Timestamp = engine.Now,
                    MonitoringEnabled = entry.Definition.Advanced.MonitorProcessAccess,
                    IsReading = entry.Transfers.Any(transfer => transfer is { Direction: TransferDirection.Download, IsFinished: false }),
                    IsWriting = entry.Transfers.Any(transfer => transfer is { Direction: TransferDirection.Upload, IsFinished: false }),
                    Files = entry.Definition.Advanced.MonitorProcessAccess
                        ? [.. entry.OpenFiles.Where(file => !file.IsFolder).GroupBy(file => file.Path, StringComparer.OrdinalIgnoreCase).Reverse().Select(group => new OpenFileActivity
                        {
                            Path = group.Key,
                            Processes = [.. group.Select(file => new FileProcessUse(file.ProcessId, file.ProcessName, true, file.IsWriting))],
                            IsReading = true,
                            IsWriting = group.Any(file => file.IsWriting),
                        })]
                        : [],
                    DownloadBytesPerSecond = entry.Status.Transfers.DownloadBytesPerSecond,
                    UploadBytesPerSecond = entry.Status.Transfers.UploadBytesPerSecond,
                }),
        ];

        private IReadOnlyList<TransferInfo> Transfers(Guid? driveId) =>
            [.. engine.OrderedEntries().Where(entry => driveId is null || entry.Definition.Id == driveId).SelectMany(entry => entry.Transfers.Where(transfer => !transfer.IsFinished))];

        private IReadOnlyList<PendingUpload> Uploads(Guid? driveId) =>
            [.. engine.OrderedEntries().Where(entry => driveId is null || entry.Definition.Id == driveId).SelectMany(entry => entry.Uploads.Where(upload => !upload.IsFinished))];

        private static bool Wants(ActivitySubscription subscription, ActivityStreams stream) => (subscription.Streams & stream) != 0;

        private sealed class Subscription(ActivityService owner, long id, ActivitySubscription options, IActivityObserver observer) : IAsyncDisposable
        {
            private long _sequence;
            private bool _disposed;

            public ActivitySubscription Options => options;

            public void Deliver(FakeDrivioEngine engine, ActivityBatch batch)
            {
                if (_disposed)
                {
                    return;
                }

                ActivityBatch numbered = batch with { SubscriptionId = id, Sequence = ++_sequence, TimestampUtc = engine.Now };
                engine.Invoke(() => observer.OnActivity(numbered));
            }

            public ValueTask DisposeAsync()
            {
                lock (owner.Engine.Gate)
                {
                    _disposed = true;
                    owner._subscriptions.Remove(this);
                }

                return ValueTask.CompletedTask;
            }
        }
    }

    /// <summary>The engine's notices, with their short history.</summary>
    internal sealed class NotificationService(FakeDrivioEngine engine) : INotificationSource
    {
        private readonly List<EngineNotice> _history = [];
        private readonly HashSet<string> _activeRepeatKeys = new(StringComparer.Ordinal);
        private long _sequence;

        public event EventHandler<EngineEventArgs<EngineNotice>>? NoticeRaised;

        public ValueTask<IReadOnlyList<EngineNotice>> GetRecentAsync(long afterSequence, int maxCount, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int limit = maxCount < 1 ? INotificationSource.HistoryLength : maxCount;
            lock (engine.Gate)
            {
                List<EngineNotice> newer = [.. _history.Where(notice => notice.Sequence > afterSequence)];
                return ValueTask.FromResult<IReadOnlyList<EngineNotice>>([.. newer.Skip(Math.Max(0, newer.Count - limit))]);
            }
        }

        public ValueTask<EngineResult> AcknowledgeAsync(string repeatKey, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(repeatKey);
            cancellationToken.ThrowIfCancellationRequested();
            lock (engine.Gate)
            {
                _activeRepeatKeys.Remove(repeatKey);
            }

            return ValueTask.FromResult(EngineResult.Success);
        }

        internal void Raise(EngineNoticeKind kind, Guid? driveId, params (string Name, string Value)[] arguments)
        {
            lock (engine.Gate)
            {
                EngineNotice notice = EngineNotice.Create(kind, _sequence + 1, engine.Now, driveId) with
                {
                    Arguments = arguments.ToFrozenDictionary(argument => argument.Name, argument => argument.Value, StringComparer.Ordinal),
                };
                Publish(notice);
            }
        }

        internal void RaiseVolume(EngineNotification notification)
        {
            ArgumentNullException.ThrowIfNull(notification);
            lock (engine.Gate)
            {
                Publish(EngineNotice.FromVolume(notification, _sequence + 1));
            }
        }

        internal IEnumerable<EngineError> RecentErrors(int max)
        {
            lock (engine.Gate)
            {
                return [.. _history.Where(notice => notice.Error is not null).Reverse().Take(max).Select(notice => notice.Error!)];
            }
        }

        private void Publish(EngineNotice notice)
        {
            if (notice.RepeatKey is { } key && !_activeRepeatKeys.Add(key))
            {
                return;
            }

            _sequence = notice.Sequence;
            _history.Add(notice);
            if (_history.Count > INotificationSource.HistoryLength)
            {
                _history.RemoveAt(0);
            }

            engine.Raise(NoticeRaised, engine, notice);
        }
    }

    /// <summary>Cache figures, cached files, and deleting cached content.</summary>
    internal sealed class CacheService(FakeDrivioEngine engine) : ICacheMaintenance
    {
        private const string DefaultRoot = @"C:\DrivioFake\Cache";
        private readonly List<CachedFileInfo> _files = [];

        public CacheSettings Settings => engine.SettingsImpl.Stored.Cache.ToCacheSettings(DefaultRoot);

        public ValueTask<CacheStatistics> GetStatisticsAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (engine.Gate)
            {
                string root = Settings.RootDirectory;
                if (engine.Guard(GuardedOperation.ManageCacheAndUploads) is not null)
                {
                    return ValueTask.FromResult(new CacheStatistics { RootDirectory = root, Timestamp = engine.Now });
                }

                return ValueTask.FromResult(new CacheStatistics
                {
                    RootDirectory = root,
                    Timestamp = engine.Now,
                    Drives = [.. engine.OrderedEntries().Select(entry => new DriveCacheUsage
                    {
                        DriveId = entry.Definition.Id,
                        Directory = Path.Combine(root, entry.Definition.Id.ToString("D")),
                        IsConnected = entry.Status.State == DriveState.Connected,
                        CachedBytes = _files.Where(file => file.DriveId == entry.Definition.Id).Sum(file => file.CachedBytes),
                        CachedFiles = _files.Count(file => file.DriveId == entry.Definition.Id),
                        PendingBytes = entry.Uploads.Where(upload => !upload.IsFinished).Sum(upload => upload.LocalSize),
                        PendingFiles = entry.ActivePendingUploads,
                    })],
                    DiskFreeBytes = 100L << 30,
                    DiskTotalBytes = 500L << 30,
                });
            }
        }

        public async ValueTask<IReadOnlyList<CachedFileInfo>> ListFilesAsync(Guid driveId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (engine.Options.BeforeCacheList is { } beforeList)
            {
                await beforeList(driveId, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            lock (engine.Gate)
            {
                return engine.Guard(GuardedOperation.ManageCacheAndUploads) is null
                    ? [.. _files.Where(file => file.DriveId == driveId)]
                    : [];
            }
        }

        public ValueTask<CacheDeleteResult> DeleteAsync(CacheDeleteRequest request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            cancellationToken.ThrowIfCancellationRequested();
            lock (engine.Gate)
            {
                if (engine.Guard(GuardedOperation.ManageCacheAndUploads) is not null)
                {
                    return ValueTask.FromResult(new CacheDeleteResult());
                }

                List<CachedFileInfo> chosen = [.. _files.Where(file => (request.DriveId is null || file.DriveId == request.DriveId) && request.Scope switch
                {
                    CacheDeleteScope.Selected => request.CacheKeys.Contains(file.CacheKey, StringComparer.Ordinal),
                    CacheDeleteScope.OlderThan => request.OlderThan is { } limit && file.LastClosedAt < limit,
                    _ => true,
                })];
                int deleted = 0;
                int skipped = 0;
                long freed = 0;
                foreach (CachedFileInfo file in chosen)
                {
                    if (file.IsInUse || file.HasPendingChanges)
                    {
                        skipped++;
                        continue;
                    }

                    _files.Remove(file);
                    deleted++;
                    freed += file.CachedBytes;
                }

                return ValueTask.FromResult(new CacheDeleteResult { DeletedFiles = deleted, FreedBytes = freed, SkippedFiles = skipped });
            }
        }

        internal void Add(CachedFileInfo file)
        {
            ArgumentNullException.ThrowIfNull(file);
            lock (engine.Gate)
            {
                _files.RemoveAll(existing => existing.CacheKey == file.CacheKey);
                _files.Add(file);
            }
        }
    }
}
