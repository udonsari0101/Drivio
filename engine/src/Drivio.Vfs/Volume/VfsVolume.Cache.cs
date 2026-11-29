using Drivio.Core.FileSystem;
using Drivio.Vfs.Content;
using Drivio.Vfs.Metadata;
using Drivio.Vfs.Upload;

namespace Drivio.Vfs.Volume;

/// <summary>The per-drive cache view of a connected drive.</summary>
internal sealed partial class VfsVolume
{
    string IDriveCacheView.Directory => _locations.DriveDirectory;

    bool IDriveCacheView.IsConnected => !IsDisposed;

    ValueTask<DriveCacheUsage> IDriveCacheView.GetUsageAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        long cached = 0;
        int files = 0;
        foreach (CacheEntry entry in _content.Snapshot())
        {
            long present = entry.PresentBytes;
            if (present <= 0)
                continue;
            cached += present;
            files++;
        }

        long pending = 0;
        int pendingFiles = 0;
        foreach (UploadRecord record in UploadsSnapshot())
        {
            PendingUpload snapshot = record.ToPending(_driveId);
            if (snapshot.IsFinished)
                continue;
            pending += snapshot.LocalSize;
            pendingFiles++;
        }

        long other = DriveCacheMeasure.FolderBytes(_locations.LocalDirectory) + DriveCacheMeasure.FolderBytes(_locations.IndexDirectory);
        return ValueTask.FromResult(new DriveCacheUsage
        {
            DriveId = _driveId,
            Directory = _locations.DriveDirectory,
            IsConnected = !IsDisposed,
            CachedBytes = cached,
            CachedFiles = files,
            PendingBytes = pending,
            PendingFiles = pendingFiles,
            OtherBytes = other,
        });
    }

    ValueTask<IReadOnlyList<CachedFileInfo>> IDriveCacheView.ListFilesAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = new List<CachedFileInfo>();
        foreach (CacheEntry entry in _content.Snapshot())
        {
            bool inUse;
            lock (entry.Gate)
                inUse = entry.Users > 0 || entry.Inflight.Count > 0;
            result.Add(new CachedFileInfo
            {
                CacheKey = entry.Key,
                DriveId = _driveId,
                Path = entry.LastPath,
                FileSize = entry.Size,
                CachedBytes = entry.PresentBytes,
                RemoteWriteTime = entry.RemoteModified ?? entry.CreatedAt,
                LastClosedAt = entry.LastClosed,
                IsInUse = inUse || IsProtected(entry),
                HasPendingChanges = HasPendingChanges(entry),
            });
        }

        return ValueTask.FromResult<IReadOnlyList<CachedFileInfo>>(result.OrderByDescending(f => f.LastClosedAt).ToArray());
    }

    private bool HasPendingChanges(CacheEntry entry)
    {
        lock (_tree)
        {
            if (!_byId.TryGetValue(entry.Id, out VfsNode? node) || node.File is not { } state)
                return false;
            lock (state.Gate)
                return state.Upload is not null;
        }
    }

    ValueTask<CacheDeleteResult> IDriveCacheView.DeleteAsync(CacheDeleteRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ValueTask.FromResult(DriveCacheMeasure.Delete(_content, request, entry => IsProtected(entry) || HasPendingChanges(entry), cancellationToken));
    }

    ValueTask<CacheDeleteResult> IDriveCacheView.TrimAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(IsDisposed ? new CacheDeleteResult() : RunMaintenance());
    }
}

/// <summary>Shared helpers of the connected and the offline cache views.</summary>
internal static class DriveCacheMeasure
{
    public static bool IsReparsePoint(FileSystemInfo entry)
    {
        FileAttributes attributes = entry.Attributes;
        return attributes != (FileAttributes)(-1) && (attributes & FileAttributes.ReparsePoint) != 0
            || entry.LinkTarget is not null;
    }

    public static long FolderBytes(string directory)
    {
        if (!Directory.Exists(directory))
            return 0;
        long total = 0;
        try
        {
            var root = new DirectoryInfo(directory);
            if (IsReparsePoint(root))
                return 0;

            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (FileInfo file in root.EnumerateFiles("*", options))
            {
                try
                {
                    total += file.Length;
                }
                catch (IOException)
                {
                    // Gone while measured.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An unreadable folder counts as empty.
        }

        return total;
    }

    /// <summary>Deletes the entries a request covers, skipping protected ones and counting failures.</summary>
    public static CacheDeleteResult Delete(ContentStore store, CacheDeleteRequest request, Func<CacheEntry, bool> isProtected, CancellationToken cancellationToken)
    {
        var keys = request.Scope == CacheDeleteScope.Selected ? new HashSet<string>(request.CacheKeys, StringComparer.Ordinal) : null;
        int deleted = 0;
        int skipped = 0;
        int failed = 0;
        long freed = 0;
        foreach (CacheEntry entry in store.Snapshot())
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool covered = request.Scope switch
            {
                CacheDeleteScope.All => true,
                CacheDeleteScope.Selected => keys!.Contains(entry.Key),
                CacheDeleteScope.OlderThan => request.OlderThan is { } cutoff && entry.LastClosed < cutoff,
                _ => false,
            };
            if (!covered)
                continue;

            bool busy;
            lock (entry.Gate)
                busy = entry.Users > 0 || entry.Inflight.Count > 0;
            if (busy || isProtected(entry))
            {
                skipped++;
                continue;
            }

            long bytes = entry.PresentBytes;
            if (store.Drop(entry))
            {
                deleted++;
                freed += bytes;
            }
            else
            {
                failed++;
            }
        }

        return new CacheDeleteResult { DeletedFiles = deleted, FreedBytes = freed, SkippedFiles = skipped, FailedFiles = failed };
    }
}
