using System.Collections.Concurrent;
using System.Diagnostics;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Storage;

namespace Drivio.Engine.Runtime;

internal sealed partial class DriveItemService
{
    private readonly ConcurrentDictionary<Guid, SpeedTestRun> _speedTests = new();

    public async ValueTask<DriveSpeedTestResult> RunSpeedTestAsync(
        DriveSpeedTestRequest request, IProgress<DriveSpeedTestProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        Guid id = request.DriveId;
        if (CheckLock() is { } locked)
        {
            return new DriveSpeedTestResult { Error = locked };
        }
        if (!ValidSpeedTestRequest(request))
        {
            return new DriveSpeedTestResult
            {
                Error = ToError(StorageException.InvalidConfiguration("speedTest", "Invalid speed test folder, file count, size or identifier."), id),
            };
        }

        using var active = new SpeedTestRun(request.RunId);
        if (!_speedTests.TryAdd(id, active))
        {
            return new DriveSpeedTestResult { Error = SpeedTestBusy(id) };
        }

        try
        {
            if (await FindPendingSpeedTestAsync(id, cancellationToken).ConfigureAwait(false) is { } pending)
            {
                return NeedsSpeedTestCleanup(pending, EngineError.Create(EngineErrorKind.DriveBusy,
                    "Remove the previous speed test files before starting another test.", id));
            }

            (DriveRuntime? drive, DriveConnection? connection, EngineError? unavailable) =
                GetSpeedTestConnection(id, request.ServerTrashDisabled);
            if (unavailable is not null)
            {
                return new DriveSpeedTestResult { Error = unavailable };
            }
            IStorageProvider provider = connection!.Provider;
            ProviderLimits limits = provider.Info.Limits;
            if (limits.MaxFileSize is { } maximum && request.FileSizeBytes > maximum
                || limits.MaxSimpleUploadSize is { } simple && request.FileSizeBytes > simple)
            {
                return new DriveSpeedTestResult
                {
                    Error = ToError(new StorageException(StorageErrorKind.TooLarge,
                        "The storage's direct upload limit is smaller than the selected test file size."), id),
                };
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, active.Cancellation.Token, connection.Lifetime.Token);
            return await RunSpeedTestCoreAsync(request, drive!, connection, provider, progress, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new DriveSpeedTestResult { Cancelled = true };
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new DriveSpeedTestResult { Error = ToError(exception, id, cancellationToken) };
        }
        finally
        {
            _speedTests.TryRemove(id, out _);
        }
    }

    public async ValueTask<EngineResult> CancelSpeedTestAsync(DriveSpeedTestControlRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (_speedTests.TryGetValue(request.DriveId, out SpeedTestRun? active) && active.Id == request.RunId)
        {
            try
            {
                await active.Cancellation.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // The operation already completed.
            }
        }
        return EngineResult.Success;
    }

    private async Task<DriveSpeedTestResult> RunSpeedTestCoreAsync(DriveSpeedTestRequest request, DriveRuntime drive,
        DriveConnection connection, IStorageProvider provider, IProgress<DriveSpeedTestProgress>? progress, CancellationToken token)
    {
        long total = request.FileSizeBytes * request.FileCount;
        using var report = new SpeedTestReporter(progress, total, request.FileCount, _engine.Time);
        using var cancellation = token.Register(report.StopClock);
        report.Report(DriveSpeedTestPhase.Preparing, 0, 0, force: true);
        StorageItem folder = await ResolveSpeedTestFolderAsync(connection, request.FolderPath, token).ConfigureAwait(false);
        SpaceInfo? before = await ReadSpeedTestSpaceAsync(provider, token).ConfigureAwait(false);
        // The provider reports space for its configured root. A nested NAS share can have its own quota.
        if (request.FolderPath == "/" && before?.FreeBytes is { } free && total > free)
        {
            return new DriveSpeedTestResult
            {
                SpaceBefore = before,
                Error = ToError(new StorageException(StorageErrorKind.QuotaExceeded,
                    "The reported free space is smaller than the size of the test files."), request.DriveId),
            };
        }

        SpeedTestRecovery recovery = SpeedTestRecovery.Create(request, SpeedTestDestination(drive, connection, provider, folder.Id), before);
        var result = new DriveSpeedTestResult { SpaceBefore = before };
        var uploaded = new List<StorageItem>(request.FileCount);
        var uploadOptions = new UploadOptions { Conflict = ConflictPolicy.Fail, AllowPartialNewFile = true };
        try
        {
            TimeSpan uploadTime = TimeSpan.Zero;
            report.Report(DriveSpeedTestPhase.Uploading, 0, 0, force: true);
            for (int index = 0; index < request.FileCount; index++)
            {
                token.ThrowIfCancellationRequested();
                if (CheckLock() is { } locked)
                {
                    throw new EngineException(locked);
                }
                string name = recovery.GetFileName(index);
                if (await provider.TryGetChildAsync(folder.Id, name, token).ConfigureAwait(false) is not null)
                {
                    throw StorageException.AlreadyExists(folder.Id, name);
                }
                // Persist the attempted index before a server can commit anything. Recovery can recognize the
                // exact bytes even when the final upload response is lost or the host is restarted.
                SpeedTestRecovery attempted = recovery with { Attempts = index + 1 };
                await WriteSpeedTestRecoveryAsync(attempted, token).ConfigureAwait(false);
                recovery = attempted;
                using var data = new SpeedTestDataStream(recovery.GetFileKey(index), request.FileSizeBytes);
                using var budgeted = new BudgetedReadStream(data, connection.Session);
                long baseBytes = index * request.FileSizeBytes;
                int completedFiles = index;
                var transferred = new InlineProgress<long>(sent => report.Report(DriveSpeedTestPhase.Uploading,
                    baseBytes + Math.Clamp(sent, 0, request.FileSizeBytes), completedFiles));
                long started = Stopwatch.GetTimestamp();
                StorageItem item = await provider.UploadAsync(UploadTarget.NewChild(folder.Id, name), budgeted,
                    request.FileSizeBytes, uploadOptions, transferred, token).ConfigureAwait(false);
                uploadTime += Stopwatch.GetElapsedTime(started);
                if (item.Kind != ItemKind.File || item.Name != name || item.Size is { } size && size != request.FileSizeBytes)
                {
                    throw new StorageException(StorageErrorKind.Integrity, "The server did not return the expected test file.");
                }
                uploaded.Add(item);
                report.Report(DriveSpeedTestPhase.Uploading, baseBytes + request.FileSizeBytes, index + 1, force: true);
            }
            result = result with { Upload = new DriveSpeedTestMeasurement(total, uploadTime) };
            report.Finish(result.Upload);

            token.ThrowIfCancellationRequested();
            report.Report(DriveSpeedTestPhase.Downloading, 0, 0, force: true);
            var buffer = new byte[TransferBudgetChunkBytes];
            long startedDownload = Stopwatch.GetTimestamp();
            for (int index = 0; index < uploaded.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                if (CheckLock() is { } locked)
                {
                    throw new EngineException(locked);
                }
                long baseBytes = index * request.FileSizeBytes;
                await ReadSpeedTestFileAsync(provider, connection.Session, uploaded[index], request.FileSizeBytes,
                    recovery.GetFileMarker(index), buffer, index, baseBytes, report, token).ConfigureAwait(false);
                report.Report(DriveSpeedTestPhase.Downloading, baseBytes + request.FileSizeBytes, index + 1, force: true);
            }
            result = result with { Download = new DriveSpeedTestMeasurement(total, Stopwatch.GetElapsedTime(startedDownload)) };
            report.Finish(result.Download);
        }
        catch (Exception exception) when (token.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            result = result with { Cancelled = true };
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            result = result with { Error = ToError(exception, request.DriveId, token) };
        }
        finally
        {
            if (report.Finish(null) is { } partial)
                result = report.Phase == DriveSpeedTestPhase.Uploading
                    ? result with { Upload = partial } : result with { Download = partial };
            if (recovery.Attempts != 0)
            {
                report.Report(DriveSpeedTestPhase.CleaningUp, 0, 0, force: true);
            }
        }

        if (recovery.Attempts > 0)
        {
            using var cleanupTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            DriveSpeedTestResult cleanup = await CompleteSpeedTestCleanupAsync(recovery, drive, connection, provider, folder.Id,
                cleanupTimeout.Token).ConfigureAwait(false);
            result = result with
            {
                CleanupError = cleanup.CleanupError,
                CleanupRunId = cleanup.CleanupRunId,
                CleanupFolderPath = cleanup.CleanupFolderPath,
                TemporaryLocation = cleanup.TemporaryLocation,
                SpaceAfter = cleanup.SpaceAfter,
            };
        }
        return result;
    }

    private static async Task ReadSpeedTestFileAsync(IStorageProvider provider, IVirtualVolumeSession session, StorageItem item,
        long length, byte[] marker, byte[] buffer, int index, long baseBytes, SpeedTestReporter reporter, CancellationToken cancellationToken)
    {
        await using Stream source = await provider.OpenReadAsync(item.Id, 0, null,
            new ReadOptions { Sequential = true, IfVersion = item.Version }, cancellationToken).ConfigureAwait(false);
        await source.ReadExactlyAsync(buffer.AsMemory(0, marker.Length), cancellationToken).ConfigureAwait(false);
        if (!buffer.AsSpan(0, marker.Length).SequenceEqual(marker))
        {
            throw new StorageException(StorageErrorKind.Integrity, "The downloaded test file does not match the generated data.");
        }
        long count = marker.Length;
        reporter.Report(DriveSpeedTestPhase.Downloading, baseBytes + count, index);
        await session.ReserveTransferAsync(TransferDirection.Download, marker.Length, cancellationToken).ConfigureAwait(false);
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
        {
            count += read;
            if (count > length)
            {
                break;
            }
            reporter.Report(DriveSpeedTestPhase.Downloading, baseBytes + count, index);
            await session.ReserveTransferAsync(TransferDirection.Download, read, cancellationToken).ConfigureAwait(false);
        }
        if (count != length)
        {
            throw new StorageException(StorageErrorKind.Integrity, "The downloaded test file has a different length.");
        }
    }

    private (DriveRuntime? Drive, DriveConnection? Connection, EngineError? Error) GetSpeedTestConnection(Guid id, bool confirmed)
    {
        DriveRuntime? drive = _drives.Find(id);
        if (drive is null)
        {
            return (null, null, EngineError.Create(EngineErrorKind.DriveNotFound, "The drive does not exist.", id));
        }
        DriveStatus status = drive.Status;
        DriveConnection? connection = drive.Connection;
        if (connection is not { IsLive: true } || !status.IsConnected || !status.IsMounted)
        {
            return (null, null, EngineError.Create(EngineErrorKind.NotConnected, "Connect the drive before running a speed test.", id));
        }
        if (status.Access != DriveAccessMode.ReadWrite || connection.Effective.IsReadOnly
            || !DriveSpeedTestRequest.SupportsPermanentCleanup(drive.Definition, connection.Provider.Info.Capabilities))
        {
            return (null, null, EngineError.Create(EngineErrorKind.NotSupported, "This drive does not support safe speed test cleanup.", id));
        }
        if (DriveSpeedTestRequest.RequiresServerTrashConfirmation(drive.Definition) && !confirmed)
        {
            return (null, null, ToError(StorageException.InvalidConfiguration("speedTest",
                "Confirm that the server's recycle bin is disabled at this test location."), id));
        }
        return (drive, connection, null);
    }

    private static async Task<StorageItem> ResolveSpeedTestFolderAsync(DriveConnection connection, string path, CancellationToken token)
    {
        IStorageProvider provider = connection.Provider;
        StorageItem folder = await provider.GetRootAsync(token).ConfigureAwait(false);
        string mountedPath = "\\";
        foreach (string name in StoragePath.Parse(path).Segments)
        {
            mountedPath = VfsPath.Combine(mountedPath, name);
            // The mounted spelling can differ from the service name (reserved characters or case collisions).
            VolumeItemReference? reference = await connection.Session.ResolveItemAsync(mountedPath, token).ConfigureAwait(false);
            StorageItem? child = reference is null
                ? await provider.TryGetChildAsync(folder.Id, name, token).ConfigureAwait(false)
                : await provider.TryGetItemAsync(reference.Id, token).ConfigureAwait(false);
            if (child is null)
                throw StorageException.NotFound(StoragePath.Parse(path));
            if (child.Kind != ItemKind.Folder || child.LinkTarget is not null || child.TargetId is not null
                || child.ParentId is { } parent && parent != folder.Id)
                throw StorageException.InvalidConfiguration("speedTestFolder", "Choose an existing folder inside this drive.");
            folder = child;
        }
        return folder;
    }

    private static bool ValidSpeedTestRequest(DriveSpeedTestRequest request) =>
        request.DriveId != Guid.Empty && request.RunId != Guid.Empty
        && DriveSpeedTestRequest.IsValidFolderPath(request.FolderPath)
        && request.FileCount is >= 1 and <= DriveSpeedTestRequest.MaxFileCount
        && request.FileSizeBytes is >= DriveSpeedTestRequest.MinFileSizeBytes and <= DriveSpeedTestRequest.MaxFileSizeBytes
        && request.FileSizeBytes * request.FileCount <= DriveSpeedTestRequest.MaxTotalBytes;

    private static EngineError SpeedTestBusy(Guid id) =>
        EngineError.Create(EngineErrorKind.DriveBusy, "A speed test or its cleanup is already running.", id);

    private sealed class SpeedTestRun(Guid id) : IDisposable
    {
        public Guid Id { get; } = id;
        public CancellationTokenSource Cancellation { get; } = new();
        public void Dispose() => Cancellation.Dispose();
    }

    private sealed class SpeedTestReporter : IDisposable
    {
        private readonly object _gate = new();
        private readonly IProgress<DriveSpeedTestProgress>? _progress;
        private readonly long _totalBytes;
        private readonly int _totalFiles;
        private readonly TimeProvider _clock;
        private readonly ITimer? _timer;
        private long _started, _sampledAt, _sampledBytes, _bytes;
        private long? _stoppedAt;
        private int _files;
        private bool _measuring;
        public DriveSpeedTestPhase Phase { get; private set; }

        public SpeedTestReporter(IProgress<DriveSpeedTestProgress>? progress, long totalBytes, int totalFiles, TimeProvider clock)
        {
            _progress = progress;
            _totalBytes = totalBytes;
            _totalFiles = totalFiles;
            _clock = clock;
            if (progress is not null)
                _timer = clock.CreateTimer(_ => Tick(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        public void Report(DriveSpeedTestPhase phase, long bytes, int files, bool force = false)
        {
            lock (_gate)
            {
                if (phase < Phase || phase == Phase && bytes < _bytes) return;
                if (phase != Phase)
                {
                    Phase = phase;
                    _measuring = phase is DriveSpeedTestPhase.Uploading or DriveSpeedTestPhase.Downloading;
                    _started = _sampledAt = _clock.GetTimestamp();
                    _sampledBytes = 0;
                    if (_measuring)
                        _timer?.Change(TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(500));
                }
                _bytes = bytes;
                _files = files;
                if (force) Publish(TimeSpan.Zero, null, null);
            }
        }

        public void StopClock()
        {
            lock (_gate) _stoppedAt ??= _clock.GetTimestamp();
        }

        private void Tick()
        {
            lock (_gate)
                if (_measuring && _stoppedAt is null) Sample(_clock.GetTimestamp(), null);
        }

        public DriveSpeedTestMeasurement? Finish(DriveSpeedTestMeasurement? completed)
        {
            lock (_gate)
            {
                if (!_measuring) return null;
                _measuring = false;
                _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                long end = Math.Max(_started, _stoppedAt ?? _clock.GetTimestamp());
                var measurement = completed ?? new DriveSpeedTestMeasurement(_bytes, _clock.GetElapsedTime(_started, end));
                Sample(end, measurement);
                return measurement;
            }
        }

        private void Sample(long now, DriveSpeedTestMeasurement? measurement)
        {
            var interval = _clock.GetElapsedTime(_sampledAt, now);
            // A transfer can finish immediately after a tick. Don't plot a spurious zero-length sample.
            double? rate = interval.TotalSeconds > 0 && (measurement is null || _bytes != _sampledBytes)
                ? (_bytes - _sampledBytes) / interval.TotalSeconds : null;
            Publish(_clock.GetElapsedTime(_started, now), rate, measurement);
            _sampledAt = now;
            _sampledBytes = _bytes;
        }

        private void Publish(TimeSpan elapsed, double? rate, DriveSpeedTestMeasurement? measurement)
        {
            try
            {
                _progress?.Report(new DriveSpeedTestProgress
                {
                    Phase = Phase, BytesCompleted = _bytes, TotalBytes = _totalBytes, FilesCompleted = _files,
                    TotalFiles = _totalFiles, Elapsed = elapsed, BytesPerSecond = rate, Measurement = measurement,
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // Losing a progress recipient must not prevent cleanup.
            }
        }

        public void Dispose()
        {
            lock (_gate) _measuring = false;
            _timer?.Dispose();
        }
    }
}
