using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;

namespace Drivio.Core.FileSystem;

/// <summary>
/// The engine's way to obtain a virtual file system for a connected drive without knowing the
/// implementation: one factory per process, one <see cref="IVirtualVolumeSession"/> per connection.
/// </summary>
/// <remarks>
/// <para><b>Order of use.</b> The engine connects the provider, calls <see cref="CreateAsync"/>, calls
/// <see cref="IVirtualVolumeSession.ReplayJournalAsync"/> (staged changes of an earlier run are restored
/// and queued), hands <see cref="IVirtualVolumeSession.Volume"/> to the mounter, and after the mount is
/// gone flushes (<see cref="IVirtualVolumeSession.FlushAsync"/>) and disposes the session.</para>
/// <para><b>Threading.</b> All members are thread-safe. The factory holds no per-drive state of its own;
/// two sessions for the same drive at the same time are a caller error (they would share one cache
/// folder) and are refused.</para>
/// </remarks>
public interface IVirtualVolumeFactory
{
    /// <summary>
    /// Creates the volume of one drive over a connected provider. Prepares the drive's cache folder
    /// (creates the four areas of <see cref="CacheLayout"/>, applies the session rules of the content
    /// cache) but neither contacts the storage beyond reading its root nor uploads anything.
    /// </summary>
    /// <param name="request">What to build; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the creation; nothing is left open on cancellation.</param>
    /// <returns>The running session.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <see cref="VirtualVolumeRequest.Options"/> fails <see cref="VolumeOptions.Validate"/>, or its drive id
    /// differs from <see cref="VirtualVolumeRequest.DriveId"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">A session for the same drive is still open in this factory.</exception>
    /// <exception cref="VfsException">
    /// The cache folder cannot be prepared (<see cref="VfsStatus.AccessDenied"/>,
    /// <see cref="VfsStatus.DiskFull"/>, <see cref="VfsStatus.IoDeviceError"/>), or the storage root cannot
    /// be read (the status the provider failure maps to; a sign-in failure is
    /// <see cref="VfsStatus.NetworkSessionExpired"/> here).
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    ValueTask<IVirtualVolumeSession> CreateAsync(VirtualVolumeRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Opens the cache of a drive that has no session in this factory (not connected), so that the engine
    /// can show its usage, list and delete cached content and apply the start-up rules. For a drive that
    /// has a session, the session's <see cref="IVirtualVolumeSession.Cache"/> is returned instead. Never
    /// creates anything on disk.
    /// </summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="cache">The drive's cache options (<see cref="CacheSettings.ForDrive"/>); must not be <see langword="null"/>.</param>
    /// <returns>The view; usable while the drive stays disconnected.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="cache"/> is <see langword="null"/>.</exception>
    IDriveCacheView OpenCache(Guid driveId, VolumeCacheOptions cache);
}

/// <summary>Everything the factory needs to build the volume of one connected drive. Immutable.</summary>
public sealed record VirtualVolumeRequest
{
    /// <summary>The drive; equal to <see cref="VolumeOptions.DriveId"/> of <see cref="Options"/>.</summary>
    public required Guid DriveId { get; init; }

    /// <summary>
    /// The drive's provider, already connected (<see cref="IStorageProvider.ConnectAsync"/> succeeded). Owned
    /// by the engine: the volume never connects again on its own and never disposes it.
    /// </summary>
    public required IStorageProvider Provider { get; init; }

    /// <summary>The drive's options; valid according to <see cref="VolumeOptions.Validate"/>.</summary>
    public required VolumeOptions Options { get; init; }

    /// <summary>
    /// Where the four areas of the drive's cache folder are. <see langword="null"/> (the default) derives them
    /// from <see cref="VolumeCacheOptions.Directory"/> of <see cref="Options"/> with
    /// <see cref="VolumeCacheLocations.ForDriveDirectory"/>.
    /// </summary>
    public VolumeCacheLocations? CacheLocations { get; init; }

    /// <summary>
    /// A stable SHA-256 fingerprint of the drive definition, without secret values. A metadata snapshot is
    /// reusable only when its fingerprint matches; <see langword="null"/> disables persistent metadata for
    /// callers that cannot establish a definition identity. Content and upload caches are independent.
    /// </summary>
    public string? MetadataDefinitionFingerprint { get; init; }

    /// <summary>The volume label at creation (the drive's stored label or its name). Default empty.</summary>
    public string Label { get; init; } = string.Empty;

    /// <summary>The volume creation time reported to Windows: by convention when the drive was defined.</summary>
    public DateTimeOffset CreationTime { get; init; } = DateTimeOffset.UnixEpoch;

    /// <summary>
    /// An observer registered before the volume can raise anything, so that no event of the creation and the
    /// journal replay is lost; <see langword="null"/> for none. Further observers subscribe through
    /// <see cref="IVolumeMonitor.Subscribe"/>.
    /// </summary>
    public IVolumeObserver? Observer { get; init; }

    /// <summary>
    /// A change receiver registered before the volume can report anything (the engine's own view of the
    /// namespace, for example its marker or menu logic); <see langword="null"/> for none. The driver adapter
    /// subscribes separately through <see cref="IVirtualVolume.SubscribeChanges"/>.
    /// </summary>
    public IVolumeChangeSink? ChangeSink { get; init; }

    /// <summary>Receives connectivity problems the volume detects; <see langword="null"/> for none.</summary>
    public IVolumeConnectionListener? ConnectionListener { get; init; }

    /// <summary>Resolves process ids for the access policy and the process monitor; <see langword="null"/> when processes cannot be inspected (every caller is then unidentified).</summary>
    public IProcessResolver? ProcessResolver { get; init; }

    /// <summary>Asks the user about programs the access policy leaves to the user; <see langword="null"/> refuses them.</summary>
    public IProcessAccessPrompt? AccessPrompt { get; init; }

    /// <summary>Supplies the marker file of the Explorer integration; <see langword="null"/> means no folder ever has a marker.</summary>
    public IShellMarkerSource? ShellMarkerSource { get; init; }

    /// <summary>
    /// Where the volume records the tokens of the server-side locks it takes, so that a lock left by a crash
    /// can be released at the next connection (<see cref="IHeldLockStore"/>); <see langword="null"/> when the
    /// tokens are kept in memory only.
    /// </summary>
    public IHeldLockStore? LockStore { get; init; }

    /// <summary>The logger factory for the volume's components.</summary>
    public required ILoggerFactory LoggerFactory { get; init; }

    /// <summary>The clock and timer source of every lifetime, interval and time-out of the volume. Default the system clock.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}

/// <summary>
/// The resolved folders of one drive's cache. Pure data; nothing is created by this record.
/// </summary>
public sealed record VolumeCacheLocations
{
    /// <summary>The drive's cache folder (<see cref="VolumeCacheOptions.Directory"/>).</summary>
    public required string DriveDirectory { get; init; }

    /// <summary>Downloaded content (<see cref="CacheLayout.ContentFolderName"/>).</summary>
    public required string ContentDirectory { get; init; }

    /// <summary>Staged changes and the upload journal (<see cref="CacheLayout.StagingFolderName"/>).</summary>
    public required string StagingDirectory { get; init; }

    /// <summary>Files kept only locally (<see cref="CacheLayout.LocalFolderName"/>).</summary>
    public required string LocalDirectory { get; init; }

    /// <summary>The cache index and its replaceable metadata checkpoint (<see cref="CacheLayout.IndexFolderName"/>).</summary>
    public required string IndexDirectory { get; init; }

    /// <summary>Derives the four areas from a drive's cache folder with the names of <see cref="CacheLayout"/>.</summary>
    /// <param name="driveDirectory">Absolute path of the drive's cache folder; must not be <see langword="null"/>.</param>
    /// <returns>The locations.</returns>
    /// <exception cref="ArgumentException"><paramref name="driveDirectory"/> is empty or not fully qualified.</exception>
    public static VolumeCacheLocations ForDriveDirectory(string driveDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(driveDirectory);
        if (!Path.IsPathFullyQualified(driveDirectory))
            throw new ArgumentException("The cache folder must be an absolute path.", nameof(driveDirectory));

        string root = Path.TrimEndingDirectorySeparator(driveDirectory);
        return new VolumeCacheLocations
        {
            DriveDirectory = root,
            ContentDirectory = Path.Combine(root, CacheLayout.ContentFolderName),
            StagingDirectory = Path.Combine(root, CacheLayout.StagingFolderName),
            LocalDirectory = Path.Combine(root, CacheLayout.LocalFolderName),
            IndexDirectory = Path.Combine(root, CacheLayout.IndexFolderName),
        };
    }
}

/// <summary>What a volume found wrong with its storage connection.</summary>
public enum VolumeConnectionProblem
{
    /// <summary>
    /// The storage cannot be reached (requests fail with connectivity statuses, see
    /// <see cref="VfsStatusExtensions.IsConnectivityFailure"/>). The engine moves the drive to
    /// "reconnecting" and normally calls <see cref="IVirtualVolumeSession.Pause"/>.
    /// </summary>
    ConnectionLost = 1,

    /// <summary>
    /// The storage no longer accepts the session and a forced session refresh did not help: the user has
    /// to sign in again. Programs already receive <see cref="VfsStatus.AccessDenied"/>.
    /// </summary>
    SignInRequired = 2,
}

/// <summary>Receives the connectivity problems a volume detects. Implemented by the engine.</summary>
/// <remarks>
/// Called on arbitrary threads from inside request paths; must return at once, must not call back into the
/// volume from within the call and must not throw (an exception is logged and ignored). The volume reports a
/// problem once when it starts and again only after a <see cref="IVirtualVolumeSession.ResumeAsync"/> or a
/// request that succeeded in between.
/// </remarks>
public interface IVolumeConnectionListener
{
    /// <summary>A problem was detected.</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="problem">What is wrong.</param>
    /// <param name="status">The status of the failure that revealed it (for logs and the drive state).</param>
    void OnConnectionProblem(Guid driveId, VolumeConnectionProblem problem, VfsStatus status);
}

/// <summary>Why a volume is paused.</summary>
public enum VolumePauseReason
{
    /// <summary>The storage cannot be reached; requests that need it fail with <see cref="VfsStatus.NetworkNameDeleted"/>.</summary>
    ConnectionLost = 0,

    /// <summary>The user has to sign in again; requests that need the storage fail with <see cref="VfsStatus.AccessDenied"/>.</summary>
    SignInRequired = 1,
}

/// <summary>Progress of a flush of staged changes: the data of one drive's row on the "saving" screen.</summary>
public sealed record VolumeFlushProgress
{
    /// <summary>Files that still have unsent changes, failed ones included.</summary>
    public int PendingUploads { get; init; }

    /// <summary>Of those, files whose upload finally failed in this flush or before it.</summary>
    public int FailedUploads { get; init; }

    /// <summary>Bytes still to send.</summary>
    public long PendingBytes { get; init; }

    /// <summary>Bytes sent since the flush started.</summary>
    public long SentBytes { get; init; }

    /// <summary>Current upload speed of the drive in bytes per second.</summary>
    public long BytesPerSecond { get; init; }

    /// <summary>The seam path of the file being uploaded right now; <see langword="null"/> when none.</summary>
    public string? CurrentPath { get; init; }
}

/// <summary>What a journal replay found and queued.</summary>
public sealed record JournalReplayResult
{
    /// <summary>Records restored from the journal of an earlier run and queued for upload (failed ones are restored as failed).</summary>
    public int RecoveredUploads { get; init; }

    /// <summary>Bytes of staged content behind them.</summary>
    public long RecoveredBytes { get; init; }

    /// <summary>Records that could not be restored because their staged data was missing or damaged; logged and dropped.</summary>
    public int DamagedRecords { get; init; }

    /// <summary>True when this call did the replay; false when it had already been done for this session.</summary>
    public bool Replayed { get; init; }
}

/// <summary>
/// One running volume as the engine holds it: the file-system seam, the monitor, the per-drive cache and
/// the connection controls. Disposing the session disposes the volume (equivalent to disposing
/// <see cref="Volume"/>); it never disposes the provider.
/// </summary>
/// <remarks>
/// All members are thread-safe. After disposal, actions return <see cref="VfsStatus.VolumeDismounted"/>
/// and snapshots are empty.
/// </remarks>
public interface IVirtualVolumeSession : IAsyncDisposable
{
    /// <summary>The drive.</summary>
    Guid DriveId { get; }

    /// <summary>The volume to hand to the mounter.</summary>
    IVirtualVolume Volume { get; }

    /// <summary>The engine's view of the same volume: activity, transfers, pending uploads, options.</summary>
    IVolumeMonitor Monitor { get; }

    /// <summary>The drive's cache: usage, cached files, deletion, maintenance.</summary>
    IDriveCacheView Cache { get; }

    /// <summary>The reason the volume is paused; <see langword="null"/> while it runs normally.</summary>
    VolumePauseReason? PauseReason { get; }

    /// <summary>The provider in use (the one of the request, or the last one passed to <see cref="ResumeAsync"/>).</summary>
    IStorageProvider Provider { get; }

    /// <summary>
    /// Reserves transfer capacity from this drive's shared bandwidth limit before bytes move through a
    /// provider operation outside the mounted file system (for example a shell upload or download).
    /// Implementations that do not limit bandwidth may return at once. Callers use bounded chunks so that
    /// cancellation remains responsive and one operation cannot reserve an entire file ahead of others.
    /// </summary>
    /// <param name="direction">The direction relative to the storage.</param>
    /// <param name="bytes">The number of bytes about to move; zero is a no-op.</param>
    /// <param name="cancellationToken">Cancels a wait without consuming the reservation.</param>
    /// <returns>A wait that completes when the bytes may move.</returns>
    ValueTask ReserveTransferAsync(TransferDirection direction, int bytes, CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested
            ? ValueTask.FromCanceled(cancellationToken)
            : ValueTask.CompletedTask;

    /// <summary>
    /// Restores the staged changes of an earlier run from the drive's upload journal and queues their
    /// uploads; raises <see cref="EngineNotificationKind.PendingUploadsRecovered"/> when there were any.
    /// Called once after <see cref="IVirtualVolumeFactory.CreateAsync"/> and before mounting; later calls
    /// return at once with <see cref="JournalReplayResult.Replayed"/> false. When the engine did not call
    /// it, the volume does it at <see cref="IVirtualVolume.OnMountedAsync"/>.
    /// </summary>
    /// <param name="cancellationToken">Cancels the replay; records already restored stay restored.</param>
    /// <returns>What was found.</returns>
    ValueTask<JournalReplayResult> ReplayJournalAsync(CancellationToken cancellationToken);

    /// <summary>
    /// <see cref="IVirtualVolume.FlushAsync"/> with progress for the "saving" screen: starts every waiting
    /// upload at once and completes when nothing is pending any more, when only finally failed uploads are
    /// left, or when the token ends the wait. Works while paused only in the sense that it reports progress;
    /// uploads wait for <see cref="ResumeAsync"/>.
    /// </summary>
    /// <param name="progress">Receives the state at the start, after every change and at most twice per second; may be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Bounds the wait; staged data is kept.</param>
    /// <returns>As <see cref="IVirtualVolume.FlushAsync"/>.</returns>
    ValueTask<VfsResult> FlushAsync(IProgress<VolumeFlushProgress>? progress, CancellationToken cancellationToken);

    /// <summary>
    /// Stops using the storage until <see cref="ResumeAsync"/>: uploads wait in the queue, change detection
    /// and background refreshes stop, cached content and staged changes stay available to programs, and
    /// requests that need the storage fail at once with the status of <paramref name="reason"/>. Never
    /// blocks; calling it again replaces the reason.
    /// </summary>
    /// <param name="reason">Why.</param>
    void Pause(VolumePauseReason reason);

    /// <summary>
    /// Ends a pause (or, when not paused, just switches providers). With a provider, the volume uses it from
    /// now on and re-reads its <see cref="IStorageProvider.Info"/>; calls already running on the old provider
    /// are allowed to finish (or are cancelled when the token ends the wait), after which the engine may
    /// dispose the old provider. Listings become due for refresh, waiting uploads start, and
    /// <see cref="EngineNotificationKind.ConnectionRestored"/> is raised when the volume had been paused.
    /// </summary>
    /// <param name="provider">The reconnected provider; <see langword="null"/> keeps the current one.</param>
    /// <param name="cancellationToken">Bounds the wait for calls on the old provider.</param>
    /// <returns><see cref="VfsStatus.Success"/>; <see cref="VfsStatus.Cancelled"/> when the wait was cut short (the new provider is in use anyway); <see cref="VfsStatus.VolumeDismounted"/> after disposal.</returns>
    ValueTask<VfsResult> ResumeAsync(IStorageProvider? provider, CancellationToken cancellationToken);

    /// <summary>
    /// Replaces the access policy of the running volume (the user answered a question "for every run", or
    /// edited the drive's list). Decisions cached for running processes are dropped. Never blocks.
    /// </summary>
    /// <param name="policy">The new policy; must not be <see langword="null"/>.</param>
    void UpdateAccessPolicy(ProcessAccessPolicy policy);

    /// <summary>
    /// The server-side locks the volume holds right now (taken when programs opened files, see
    /// <see cref="IFileLockOperations"/>), with their tokens. A snapshot for diagnostics and for an engine
    /// that keeps the tokens itself; the volume records them in <see cref="VirtualVolumeRequest.LockStore"/>
    /// as it takes and releases them. Never blocks.
    /// </summary>
    /// <returns>The locks; empty when none are held or the storage has no locks. The default implementation returns an empty list.</returns>
    IReadOnlyList<HeldItemLock> GetHeldLocks() => [];

    /// <summary>
    /// Finds the storage item behind a seam path from what the volume already knows - its metadata tree,
    /// with the display names it gave to duplicate names, names Windows cannot show, and names that differ
    /// only in letter case - and only when needed by reading the parent folder. Item operations of the
    /// engine use it so that they address exactly the item the user sees.
    /// </summary>
    /// <param name="path">The seam path (<see cref="VfsPath"/> form, <c>\</c> for the root).</param>
    /// <param name="cancellationToken">Cancels a listing the lookup needs.</param>
    /// <returns>
    /// The item, or <see langword="null"/> when the path names nothing, the volume is disposed, or the
    /// implementation cannot tell (the default implementation returns <see langword="null"/>; the engine then
    /// resolves the path through the provider name by name).
    /// </returns>
    ValueTask<VolumeItemReference?> ResolveItemAsync(string path, CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested
            ? ValueTask.FromCanceled<VolumeItemReference?>(cancellationToken)
            : ValueTask.FromResult<VolumeItemReference?>(null);

    /// <summary>
    /// Marks a folder's listing as stale after a change the engine made on the storage outside the volume
    /// (an item operation: server-side copy, move, delete, restore). The next look at the folder reads it
    /// again, and Windows is told that the folder changed. Never blocks; a path the volume does not know is
    /// ignored. The default implementation does nothing; the engine then refreshes through the file system.
    /// </summary>
    /// <param name="folderPath">The seam path of the folder.</param>
    /// <param name="recursive">True to mark everything below the folder as well (a moved or restored folder).</param>
    void MarkStale(string folderPath, bool recursive)
    {
    }
}

/// <summary>A storage item as the volume knows it behind one seam path (<see cref="IVirtualVolumeSession.ResolveItemAsync"/>).</summary>
/// <param name="Id">The item's handle.</param>
/// <param name="ParentId">The handle of its folder; <see langword="null"/> for the root.</param>
/// <param name="RemoteName">The name on the storage, which can differ from the name Windows sees.</param>
/// <param name="IsDirectory">True for a folder.</param>
/// <param name="Version">The version the volume last saw (<see cref="StorageItem.Version"/>); <see langword="null"/> when unknown.</param>
public sealed record VolumeItemReference(ItemId Id, ItemId? ParentId, string RemoteName, bool IsDirectory, string? Version = null);

/// <summary>A server-side lock a volume holds.</summary>
public sealed record HeldItemLock
{
    /// <summary>The locked item.</summary>
    public required ItemId Item { get; init; }

    /// <summary>The seam path of the item when the lock was taken, for display and diagnostics.</summary>
    public string? Path { get; init; }

    /// <summary>The lock token (<see cref="FileLock.Token"/>). Treated like a credential: never logged, never shown, kept only in protected storage.</summary>
    public required string Token { get; init; }

    /// <summary>When the lock expires on its own (UTC); <see langword="null"/> when unknown or never.</summary>
    public DateTimeOffset? ExpiresUtc { get; init; }

    /// <summary>A text form without the token.</summary>
    /// <returns>The item and the expiry.</returns>
    public override string ToString() => $"HeldItemLock {{ Item = {Item}, Path = {Path}, ExpiresUtc = {ExpiresUtc} }}";
}

/// <summary>
/// The engine's protected record of the server-side locks a drive's volume holds, so that locks left by a
/// crash or a forced disconnect can be released at the next connection.
/// </summary>
/// <remarks>
/// <para><b>Use by the volume.</b> After taking a lock the volume calls <see cref="Record"/>; after releasing
/// it (or learning that it is gone), <see cref="Forget"/>. In <see cref="IVirtualVolumeSession.ReplayJournalAsync"/>
/// it reads <see cref="GetLeftovers"/> - locks recorded by an earlier session of the same drive - releases each
/// with <see cref="IFileLockOperations.UnlockAsync"/> (a lock that is gone counts as released) and forgets it;
/// a lock that cannot be released now stays recorded for the next attempt.</para>
/// <para><b>Implementation.</b> The engine keeps the records in the drive's protected secret scope, because the
/// tokens are credentials. Members are thread-safe, return after the change is safe from a crash, and never
/// throw for a failure of the store (they log it); they throw only for <see langword="null"/> arguments.</para>
/// </remarks>
public interface IHeldLockStore
{
    /// <summary>Records a lock that was just taken; replaces an earlier record of the same item.</summary>
    /// <param name="held">The lock; must not be <see langword="null"/>.</param>
    void Record(HeldItemLock held);

    /// <summary>Removes the record of an item's lock; nothing happens when there is none.</summary>
    /// <param name="item">The item.</param>
    void Forget(ItemId item);

    /// <summary>The locks recorded and not forgotten, including those of earlier sessions of the drive.</summary>
    /// <returns>A snapshot; never <see langword="null"/>.</returns>
    IReadOnlyList<HeldItemLock> GetLeftovers();
}

/// <summary>
/// The cache of one drive as the engine's cache maintenance sees it. Implemented by the virtual file system,
/// which alone knows what is stored inside the areas of <see cref="CacheLayout"/>.
/// </summary>
/// <remarks>
/// All members are thread-safe, never touch entries that are open or hold unsent changes, count single
/// failures instead of throwing, and throw only for <see langword="null"/> arguments and cancellation.
/// </remarks>
public interface IDriveCacheView
{
    /// <summary>The drive.</summary>
    Guid DriveId { get; }

    /// <summary>The drive's cache folder.</summary>
    string Directory { get; }

    /// <summary>True when this view belongs to a running volume.</summary>
    bool IsConnected { get; }

    /// <summary>Measures the drive's cache.</summary>
    /// <param name="cancellationToken">Cancels the scan.</param>
    /// <returns>The figures; all zero when the folder does not exist.</returns>
    ValueTask<DriveCacheUsage> GetUsageAsync(CancellationToken cancellationToken);

    /// <summary>Lists the cached files, most recently closed first.</summary>
    /// <param name="cancellationToken">Cancels the listing.</param>
    /// <returns>The entries; never <see langword="null"/>.</returns>
    ValueTask<IReadOnlyList<CachedFileInfo>> ListFilesAsync(CancellationToken cancellationToken);

    /// <summary>Deletes cached content of this drive; <see cref="CacheDeleteRequest.DriveId"/> is ignored.</summary>
    /// <param name="request">What to delete; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the operation; entries already deleted stay deleted.</param>
    /// <returns>What was done.</returns>
    ValueTask<CacheDeleteResult> DeleteAsync(CacheDeleteRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Runs one maintenance pass now: drops content whose lifetime ended, content beyond the size bound
    /// (closed longest ago first) and, for a drive that is not connected and does not retain its content
    /// across sessions, all downloaded content except retained preview content. Raises nothing.
    /// </summary>
    /// <param name="cancellationToken">Cancels the pass.</param>
    /// <returns>What was removed.</returns>
    ValueTask<CacheDeleteResult> TrimAsync(CancellationToken cancellationToken);
}
