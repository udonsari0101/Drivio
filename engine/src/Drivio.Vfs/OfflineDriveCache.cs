using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;
using Drivio.Vfs.Content;
using Drivio.Vfs.Upload;
using Drivio.Vfs.Volume;

namespace Drivio.Vfs;

/// <summary>
/// The cache of a drive that is not connected: usage, cached files, deletion and the start-up rules, read from
/// the drive's folder. Staged changes and the upload journal are never touched here.
/// </summary>
/// <remarks>Thread-safe; the folder is read lazily on first use and again after deletions.</remarks>
internal sealed class OfflineDriveCache : IDriveCacheView
{
    private readonly VolumeCacheOptions _options;
    private readonly VolumeCacheLocations _locations;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Func<FileSystemInfo, bool> _isReparsePoint;
    private readonly Lock _gate = new();
    private ContentStore? _store;

    public OfflineDriveCache(Guid driveId, VolumeCacheOptions options, TimeProvider time, ILogger logger, Func<FileSystemInfo, bool> isReparsePoint)
    {
        DriveId = driveId;
        _options = options;
        _locations = VolumeCacheLocations.ForDriveDirectory(options.Directory);
        _time = time;
        _logger = logger;
        _isReparsePoint = isReparsePoint;
    }

    public Guid DriveId { get; }

    public string Directory => _locations.DriveDirectory;

    public bool IsConnected => false;

    public ValueTask<DriveCacheUsage> GetUsageAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ContentStore store = Store();
        long cached = 0;
        int files = 0;
        foreach (CacheEntry entry in store.Snapshot())
        {
            long present = entry.PresentBytes;
            if (present <= 0)
                continue;
            cached += present;
            files++;
        }

        (long pendingBytes, int pendingFiles) = UploadJournal.Measure(_locations.StagingDirectory);
        return ValueTask.FromResult(new DriveCacheUsage
        {
            DriveId = DriveId,
            Directory = Directory,
            IsConnected = false,
            CachedBytes = cached,
            CachedFiles = files,
            PendingBytes = pendingBytes,
            PendingFiles = pendingFiles,
            OtherBytes = DriveCacheMeasure.FolderBytes(_locations.LocalDirectory) + DriveCacheMeasure.FolderBytes(_locations.IndexDirectory),
        });
    }

    public ValueTask<IReadOnlyList<CachedFileInfo>> ListFilesAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<CachedFileInfo> files = Store().Snapshot()
            .Select(entry => new CachedFileInfo
            {
                CacheKey = entry.Key,
                DriveId = DriveId,
                Path = entry.LastPath,
                FileSize = entry.Size,
                CachedBytes = entry.PresentBytes,
                RemoteWriteTime = entry.RemoteModified ?? entry.CreatedAt,
                LastClosedAt = entry.LastClosed,
            })
            .OrderByDescending(f => f.LastClosedAt)
            .ToArray();
        return ValueTask.FromResult(files);
    }

    public ValueTask<CacheDeleteResult> DeleteAsync(CacheDeleteRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ValueTask.FromResult(DriveCacheMeasure.Delete(Store(), request, _ => false, cancellationToken));
    }

    public ValueTask<CacheDeleteResult> TrimAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CacheDeleteResult result = Store().Trim(ContentRetention.From(_options), _ => false, sessionEnd: true);
        if (result.DeletedFiles > 0)
            _logger.LogInformation("Dropped {Count} cached files of a disconnected drive.", result.DeletedFiles);
        return ValueTask.FromResult(result);
    }

    private ContentStore Store()
    {
        lock (_gate)
        {
            // Opening a disconnected cache can also remove orphaned content. Check the folders even when a
            // completed EFS scan exists and before reusing a previously loaded store.
            foreach (string directory in new[]
            {
                _locations.DriveDirectory, _locations.ContentDirectory, _locations.StagingDirectory,
                _locations.LocalDirectory, _locations.IndexDirectory,
            })
            {
                if (_isReparsePoint(new DirectoryInfo(directory)))
                    throw new VfsException(VfsStatus.AccessDenied, "A cache folder cannot be a reparse point.");
            }

            if (_store is null)
            {
                var store = new ContentStore(_locations.ContentDirectory, _time, _logger);
                store.LoadExisting(ContentRetention.From(_options), sessionStart: false);
                _store = store;
            }

            return _store;
        }
    }
}
