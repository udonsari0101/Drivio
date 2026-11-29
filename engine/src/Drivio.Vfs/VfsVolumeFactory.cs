using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;
using Drivio.Core.Storage;
using Drivio.Vfs.Common;
using Drivio.Vfs.Metadata;
using Drivio.Vfs.Volume;

namespace Drivio.Vfs;

/// <summary>
/// Creates the provider-neutral virtual file system of connected drives (<see cref="IVirtualVolumeFactory"/>):
/// prepares each drive's cache folder, reads the storage root and starts the volume. One instance per engine.
/// </summary>
/// <remarks>Thread-safe. A drive can have one open session at a time.</remarks>
public sealed class VfsVolumeFactory : IVirtualVolumeFactory
{
    internal const string PlainCacheMarkerFileName = ".drivio-cache-plain-v1";
    private static ReadOnlySpan<byte> PlainCacheMarkerBytes => "drivio-plain-cache-v1"u8;

    private readonly ILoggerFactory _loggerFactory;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<Guid, VfsVolume?> _sessions = new();

    /// <summary>Creates the factory.</summary>
    /// <param name="loggerFactory">The logger factory used when a request does not bring one of its own; must not be <see langword="null"/>.</param>
    /// <param name="timeProvider">The clock used when a request leaves its own at the system clock; must not be <see langword="null"/>.</param>
    public VfsVolumeFactory(ILoggerFactory loggerFactory, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _loggerFactory = loggerFactory;
        _time = timeProvider;
        _logger = loggerFactory.CreateLogger("Drivio.Vfs.Factory");
    }

    /// <summary>Overrides how free disk space is measured (tests). <see langword="null"/> measures the real disk.</summary>
    internal Func<string, long?>? DiskProbe { get; set; }

    /// <summary>Overrides one EFS operation in tests; production always uses Windows EFS.</summary>
    internal Action<FileSystemInfo>? EncryptEntryForTesting { get; set; }

    internal Action<FileSystemInfo>? DecryptEntryForTesting { get; set; }

    internal Func<DirectoryInfo, bool>? CacheEncryptedProbeForTesting { get; set; }

    internal Func<FileSystemInfo, bool>? ReparsePointProbeForTesting { get; set; }

    /// <inheritdoc/>
    public async ValueTask<IVirtualVolumeSession> CreateAsync(VirtualVolumeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Provider);
        ArgumentNullException.ThrowIfNull(request.Options);
        if (request.Options.DriveId != request.DriveId)
            throw new ArgumentException("The options belong to another drive.", nameof(request));
        IReadOnlyList<string> problems = request.Options.Validate();
        if (problems.Count > 0)
            throw new ArgumentException("The volume options are invalid: " + string.Join(" ", problems), nameof(request));

        if (!_sessions.TryAdd(request.DriveId, null))
            throw new InvalidOperationException("The drive already has an open volume.");

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            TimeProvider time = ReferenceEquals(request.TimeProvider, TimeProvider.System) ? _time : request.TimeProvider;
            ILoggerFactory loggers = request.LoggerFactory ?? _loggerFactory;
            VolumeCacheLocations locations = request.CacheLocations ?? VolumeCacheLocations.ForDriveDirectory(request.Options.Cache.Directory);
            PrepareFolders(locations, request.Options.Cache.EncryptContent, cancellationToken);
            string? metadataFingerprint = request.Options.Metadata.Persist && !string.IsNullOrWhiteSpace(request.MetadataDefinitionFingerprint)
                ? request.MetadataDefinitionFingerprint : null;

            StorageItem root;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(request.Options.RemoteRequestTimeout);
                root = await request.Provider.GetRootAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (StorageException ex)
            {
                VfsStatus status = StatusMapper.IsSignInFailure(ex.Kind) ? VfsStatus.NetworkSessionExpired : StatusMapper.Map(ex.Kind, StorageContext.Lookup);
                throw new VfsException(status, "The storage root could not be read.", ex);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new VfsException(VfsStatus.IoTimeout, "The storage did not answer in time.");
            }

            IChangeFeed? feed = request.Provider.Changes;
            MetadataSnapshot? snapshot = null;
            if (metadataFingerprint is null)
            {
                MetadataSnapshotStore.Drop(locations.IndexDirectory);
            }
            else
            {
                try
                {
                    snapshot = MetadataSnapshotStore.Load(locations.IndexDirectory, metadataFingerprint, root.Id);
                    if (feed is not null && snapshot is { ChangeCursor: null or "" })
                    {
                        MetadataSnapshotStore.Drop(locations.IndexDirectory);
                        snapshot = null;
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(exception, "The metadata checkpoint of drive {DriveId} could not be read.", request.DriveId);
                }
            }

            string? initialCursor = null;
            if (feed is not null && metadataFingerprint is not null && snapshot is null)
            {
                initialCursor = await TryGetInitialCursorAsync(feed, request.Options.RemoteRequestTimeout, cancellationToken).ConfigureAwait(false);
            }

            var volume = new VfsVolume(request with { TimeProvider = time, MetadataDefinitionFingerprint = metadataFingerprint }, locations, root, loggers, OnDisposed, DiskProbe, snapshot, initialCursor);
            if (feed is not null && volume.MetadataRestored)
            {
                try
                {
                    await volume.CatchUpMetadataAsync(feed, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is StorageException or VfsException or IOException or InvalidDataException or InvalidOperationException)
                {
                    _logger.LogWarning(exception, "The metadata checkpoint of drive {DriveId} could not be caught up; the volume starts with a fresh tree.", request.DriveId);
                    volume.DiscardRestoredMetadata();
                    volume.SetMetadataCursor(await TryGetInitialCursorAsync(feed, request.Options.RemoteRequestTimeout, cancellationToken).ConfigureAwait(false));
                }
            }

            volume.Start();
            _sessions[request.DriveId] = volume;
            _logger.LogInformation("Volume of drive {DriveId} created.", request.DriveId);
            return volume;
        }
        catch
        {
            _sessions.TryRemove(request.DriveId, out _);
            throw;
        }
    }

    /// <inheritdoc/>
    public IDriveCacheView OpenCache(Guid driveId, VolumeCacheOptions cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        if (_sessions.TryGetValue(driveId, out VfsVolume? volume) && volume is not null && !volume.IsDisposed)
            return volume;
        return new OfflineDriveCache(driveId, cache, _time, _loggerFactory.CreateLogger("Drivio.Vfs.Cache"), IsReparsePoint);
    }

    private void OnDisposed(VfsVolume volume) =>
        _sessions.TryRemove(new KeyValuePair<Guid, VfsVolume?>(volume.DriveId, volume));

    private async Task<string?> TryGetInitialCursorAsync(IChangeFeed feed, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeout);
            return await feed.GetCurrentCursorAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is StorageException or IOException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(exception, "A metadata change cursor could not be acquired; the drive will use live listings.");
            return null;
        }
    }

    /// <summary>Creates the drive's folder and its four areas; marks the folder not content indexed and, when asked, encrypts new and retained entries.</summary>
    internal void PrepareFolders(VolumeCacheLocations locations, bool encrypt, CancellationToken cancellationToken)
    {
        try
        {
            var drive = Directory.CreateDirectory(locations.DriveDirectory);
            if (IsReparsePoint(drive))
            {
                throw new VfsException(VfsStatus.AccessDenied, "The cache root cannot be a reparse point.");
            }

            string[] areas = [locations.ContentDirectory, locations.StagingDirectory, locations.LocalDirectory, locations.IndexDirectory];
            foreach (string area in areas)
                CheckCacheArea(new DirectoryInfo(area));

            try
            {
                if ((drive.Attributes & FileAttributes.NotContentIndexed) == 0)
                    drive.Attributes |= FileAttributes.NotContentIndexed;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "The cache folder could not be excluded from indexing.");
            }

            if (encrypt)
            {
                // A completed plain-cache scan must not suppress a later scan after encryption is disabled.
                string marker = Path.Combine(drive.FullName, PlainCacheMarkerFileName);
                RejectMarkerReparse(marker);
                File.Delete(marker);
                // New entries inherit EFS only after their parent is marked encrypted.
                EnsureEncrypted(drive);
            }

            foreach (string area in areas)
                CheckCacheArea(Directory.CreateDirectory(area));

            // Files kept only locally do not outlive a session.
            foreach (string leftover in Directory.EnumerateFiles(locations.LocalDirectory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                AtomicFile.TryDelete(leftover);
            }

            if (encrypt)
            {
                // Marking a directory does not retroactively encrypt its existing files. Finish migration
                // before the volume can expose cached content or replay pending uploads.
                EncryptExistingEntries(drive, cancellationToken);
            }
            else
            {
                // The option was turned off: clearing the directory's flag does not decrypt the content
                // already written, so walk the tree and decrypt what a previous run encrypted.
                DecryptExistingEntries(drive, cancellationToken);
            }
        }
        catch (PlatformNotSupportedException ex) when (encrypt)
        {
            throw new VfsException(VfsStatus.NotSupported, "The cache volume does not support file encryption.", ex);
        }
        catch (NotSupportedException ex) when (encrypt)
        {
            throw new VfsException(VfsStatus.NotSupported, "The cache volume does not support file encryption.", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new VfsException(VfsStatus.AccessDenied, encrypt ? "The cache could not be encrypted." : "The cache folder cannot be created.", ex);
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 112 or 39)
        {
            throw new VfsException(VfsStatus.DiskFull, "The cache disk is full.", ex);
        }
        catch (IOException ex)
        {
            throw new VfsException(VfsStatus.IoDeviceError, encrypt ? "The cache could not be encrypted." : "The cache folder cannot be prepared.", ex);
        }
    }

    private void DecryptExistingEntries(DirectoryInfo drive, CancellationToken cancellationToken)
    {
        string marker = Path.Combine(drive.FullName, PlainCacheMarkerFileName);
        bool encrypted;
        if (CacheEncryptedProbeForTesting is { } probe)
        {
            encrypted = probe(drive);
        }
        else
        {
            drive.Refresh();
            encrypted = (drive.Attributes & FileAttributes.Encrypted) != 0;
        }

        // A previous version decrypted the root before its children. A crash could therefore leave encrypted
        // descendants below a plain root. Scan once even when the root is plain, and trust only a completed
        // scan marker on later connections. The marker lives in the same user-owned cache trust boundary.
        if (!encrypted && HasPlainCacheMarker(marker))
            return;

        var pending = new Stack<(DirectoryInfo Directory, bool ChildrenDone)>();
        pending.Push((drive, false));
        while (pending.TryPop(out (DirectoryInfo Directory, bool ChildrenDone) item))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsReparsePoint(item.Directory))
            {
                throw new VfsException(VfsStatus.AccessDenied, "The cache cannot contain a reparse-point directory.");
            }

            if (item.ChildrenDone)
            {
                EnsureDecrypted(item.Directory);
                continue;
            }

            // Decrypt children before their parent so an interrupted pass leaves the root marked encrypted.
            pending.Push((item.Directory, true));
            foreach (FileSystemInfo entry in item.Directory.EnumerateFileSystemInfos())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsReparsePoint(entry))
                {
                    throw new VfsException(VfsStatus.AccessDenied, "The cache cannot contain a reparse point.");
                }

                if (entry is DirectoryInfo child)
                {
                    pending.Push((child, false));
                }
                else
                {
                    EnsureDecrypted(entry);
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        RejectMarkerReparse(marker);
        AtomicFile.WriteAllBytes(marker, PlainCacheMarkerBytes.ToArray());
    }

    private void RejectMarkerReparse(string path)
    {
        var file = new FileInfo(path);
        // LinkTarget also catches a dangling symbolic link, for which FileInfo.Exists can be false.
        if (file.LinkTarget is not null || Directory.Exists(path) && new DirectoryInfo(path).LinkTarget is not null
            || (File.Exists(path) || Directory.Exists(path)) && IsReparsePoint(file))
            throw new VfsException(VfsStatus.AccessDenied, "The plain-cache marker cannot be a reparse point.");
    }

    private bool HasPlainCacheMarker(string path)
    {
        RejectMarkerReparse(path);
        var marker = new FileInfo(path);
        if (!marker.Exists)
            return false;

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length != PlainCacheMarkerBytes.Length)
            return false;
        Span<byte> content = stackalloc byte[PlainCacheMarkerBytes.Length];
        stream.ReadExactly(content);
        return content.SequenceEqual(PlainCacheMarkerBytes);
    }

    private bool IsReparsePoint(FileSystemInfo entry)
    {
        entry.Refresh();
        return ReparsePointProbeForTesting?.Invoke(entry) ?? DriveCacheMeasure.IsReparsePoint(entry);
    }

    private void CheckCacheArea(DirectoryInfo area)
    {
        if (IsReparsePoint(area))
            throw new VfsException(VfsStatus.AccessDenied, "A cache area cannot be a reparse point.");
    }

    private void EnsureDecrypted(FileSystemInfo entry)
    {
        if (IsReparsePoint(entry))
            throw new VfsException(VfsStatus.AccessDenied, "The cache cannot contain a reparse point.");

        if (DecryptEntryForTesting is { } decryptForTest)
        {
            decryptForTest(entry);
            return;
        }

        if (!OperatingSystem.IsWindows())
            return;

        DecryptOnWindows(entry);
    }

    [SupportedOSPlatform("windows")]
    private static void DecryptOnWindows(FileSystemInfo entry)
    {
        if ((entry.Attributes & FileAttributes.Encrypted) == 0)
            return;

        // DecryptFileW, like EncryptFileW, handles both files and directories; the second argument is reserved.
        if (!DecryptFileW(entry.FullName, 0))
        {
            throw new IOException("Windows could not decrypt a cache entry.", new Win32Exception(Marshal.GetLastPInvokeError()));
        }
    }

    private void EncryptExistingEntries(DirectoryInfo drive, CancellationToken cancellationToken)
    {
        var pending = new Stack<DirectoryInfo>();
        pending.Push(drive);
        while (pending.TryPop(out DirectoryInfo? directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (FileSystemInfo entry in directory.EnumerateFileSystemInfos())
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsureEncrypted(entry);
                if (entry is DirectoryInfo child)
                {
                    pending.Push(child);
                }
            }
        }
    }

    private void EnsureEncrypted(FileSystemInfo entry)
    {
        if (IsReparsePoint(entry))
        {
            throw new VfsException(VfsStatus.AccessDenied, "The encrypted cache cannot contain a reparse point.");
        }

        if (EncryptEntryForTesting is { } encryptForTest)
        {
            encryptForTest(entry);
            return;
        }

        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows file encryption is unavailable.");
        }

        EncryptOnWindows(entry);
    }

    [SupportedOSPlatform("windows")]
    private static void EncryptOnWindows(FileSystemInfo entry)
    {
        if ((entry.Attributes & FileAttributes.Encrypted) != 0)
        {
            return;
        }

        // File.Encrypt rejects directory paths. EncryptFileW handles both files and directories.
        if (!EncryptFileW(entry.FullName))
        {
            throw new IOException("Windows could not encrypt a cache entry.", new Win32Exception(Marshal.GetLastPInvokeError()));
        }
        entry.Refresh();
        if ((entry.Attributes & FileAttributes.Encrypted) == 0)
        {
            throw new IOException("Windows did not mark a cache entry encrypted.");
        }
    }

    [DllImport("advapi32.dll", EntryPoint = "EncryptFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EncryptFileW(string path);

    [DllImport("advapi32.dll", EntryPoint = "DecryptFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DecryptFileW(string path, uint reserved);
}
