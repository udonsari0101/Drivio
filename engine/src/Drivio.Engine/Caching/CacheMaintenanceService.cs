using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.FileSystem;
using Drivio.Core.Security;

namespace Drivio.Engine.Runtime;

/// <summary>
/// The engine's cache maintenance: usage figures of every drive folder under the cache root, the cached
/// files of one drive, and deleting cached content - each drive through the cache view of the virtual file
/// system (the running session's view for a connected drive). While the application is locked the members
/// answer with empty figures and delete nothing.
/// </summary>
internal sealed class CacheMaintenanceService : ICacheMaintenance
{
    private readonly EngineContext _engine;
    private readonly DriveManager _drives;
    private readonly ILogger _logger;

    public CacheMaintenanceService(EngineContext engine, DriveManager drives)
    {
        _engine = engine;
        _drives = drives;
        _logger = engine.LoggerFactory.CreateLogger<CacheMaintenanceService>();
    }

    public CacheSettings Settings => _engine.GetCacheSettings();

    public async ValueTask<CacheStatistics> GetStatisticsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CacheSettings settings = Settings;
        DateTimeOffset now = _engine.Time.GetUtcNow();
        if (!_engine.Lock.IsAllowed(GuardedOperation.ManageCacheAndUploads))
        {
            return new CacheStatistics { RootDirectory = settings.RootDirectory, Timestamp = now };
        }

        var usages = new List<DriveCacheUsage>();
        foreach (Guid driveId in EnumerateDriveFolders(settings))
        {
            try
            {
                usages.Add(await OpenView(driveId, settings).GetUsageAsync(cancellationToken).ConfigureAwait(false));
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
            {
                _logger.LogWarning(exception, "The cache of drive {DriveId} could not be measured.", driveId);
            }
        }

        (long? free, long? total) = GetDiskFigures(settings.RootDirectory);
        return new CacheStatistics
        {
            RootDirectory = settings.RootDirectory,
            Timestamp = now,
            Drives = usages,
            DiskFreeBytes = free,
            DiskTotalBytes = total,
        };
    }

    public async ValueTask<IReadOnlyList<CachedFileInfo>> ListFilesAsync(Guid driveId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_engine.Lock.IsAllowed(GuardedOperation.ManageCacheAndUploads))
        {
            return [];
        }

        CacheSettings settings = Settings;
        if (_drives.Find(driveId) is null && !Directory.Exists(settings.GetDriveDirectory(driveId)))
        {
            return [];
        }

        return await OpenView(driveId, settings).ListFilesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<CacheDeleteResult> DeleteAsync(CacheDeleteRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Scope == CacheDeleteScope.Selected && request.DriveId is null)
        {
            throw new ArgumentException("Deleting selected entries needs the drive.", nameof(request));
        }

        if (!_engine.Lock.IsAllowed(GuardedOperation.ManageCacheAndUploads))
        {
            return new CacheDeleteResult();
        }

        CacheSettings settings = Settings;
        IEnumerable<Guid> targets = request.DriveId is { } single ? [single] : EnumerateDriveFolders(settings);
        int deleted = 0;
        long freed = 0;
        int skipped = 0;
        int failed = 0;
        foreach (Guid driveId in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                CacheDeleteResult result = await OpenView(driveId, settings).DeleteAsync(request, cancellationToken).ConfigureAwait(false);
                deleted += result.DeletedFiles;
                freed += result.FreedBytes;
                skipped += result.SkippedFiles;
                failed += result.FailedFiles;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
            {
                _logger.LogWarning(exception, "The cache of drive {DriveId} could not be cleaned.", driveId);
                failed++;
            }
        }

        _logger.LogInformation("Cached content deleted: {Files} files, {Bytes} bytes; {Skipped} in use, {Failed} failed.", deleted, freed, skipped, failed);
        return new CacheDeleteResult { DeletedFiles = deleted, FreedBytes = freed, SkippedFiles = skipped, FailedFiles = failed };
    }

    private IDriveCacheView OpenView(Guid driveId, CacheSettings settings)
    {
        if (_drives.Find(driveId) is { } runtime)
        {
            if (runtime.Connection is { IsLive: true } connection)
            {
                return connection.Session.Cache;
            }

            DriveDefinition definition = runtime.Definition;
            VolumeCacheOptions options = DriveRuntimeMapper.ToVolumeOptions(
                definition, _engine.CreateRuntimeContext(definition.FindDescriptor(), null, null)).Cache;
            return _engine.VolumeFactory.OpenCache(driveId, options);
        }

        return _engine.VolumeFactory.OpenCache(driveId, settings.ForDrive(driveId));
    }

    private IEnumerable<Guid> EnumerateDriveFolders(CacheSettings settings)
    {
        var ids = new HashSet<Guid>();
        try
        {
            if (Directory.Exists(settings.RootDirectory))
            {
                foreach (string folder in Directory.EnumerateDirectories(settings.RootDirectory))
                {
                    if (Guid.TryParse(Path.GetFileName(folder), out Guid id) && id != Guid.Empty)
                    {
                        ids.Add(id);
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "The cache root could not be listed.");
        }

        foreach (DriveRuntime runtime in _drives.GetOrderedRuntimes().Where(runtime => runtime.Connection is { IsLive: true }))
        {
            ids.Add(runtime.Id);
        }

        return ids;
    }

    private static (long? Free, long? Total) GetDiskFigures(string root)
    {
        try
        {
            string? volume = Path.GetPathRoot(root);
            if (string.IsNullOrEmpty(volume))
            {
                return (null, null);
            }

            var drive = new DriveInfo(volume);
            return drive.IsReady ? (drive.AvailableFreeSpace, drive.TotalSize) : (null, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return (null, null);
        }
    }
}
