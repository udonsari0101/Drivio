namespace Drivio.Core.FileSystem;

/// <summary>How the offset of a write is to be interpreted.</summary>
public enum WriteMode
{
    /// <summary>Write at the given offset; the file grows when the write ends beyond its current end.</summary>
    Normal = 0,

    /// <summary>
    /// Append: the offset argument is ignored and the data is written at the current end of file, which
    /// is determined atomically with the write.
    /// </summary>
    Append = 1,

    /// <summary>
    /// A write issued by the Windows cache manager (paging I/O). It must never move the end of the file:
    /// data beyond the current end is dropped, a write that starts at or beyond the end succeeds with zero
    /// bytes. Such writes can arrive after the program closed its handle and can be very large (tens of
    /// megabytes in one call).
    /// </summary>
    Constrained = 2,
}

/// <summary>The successful answer to a write.</summary>
/// <param name="BytesWritten">
/// Number of bytes taken from the caller's buffer: the full length for <see cref="WriteMode.Normal"/> and
/// <see cref="WriteMode.Append"/> (a volume never writes partially - it fails instead); possibly fewer,
/// including zero, for <see cref="WriteMode.Constrained"/>.
/// </param>
/// <param name="Info">The file's information after the write (new size, allocation and time stamps).</param>
public readonly record struct WriteResult(int BytesWritten, NodeInfo Info);

/// <summary>
/// What Windows wants done when the last user handle of an open is released ("cleanup"). The numeric values
/// are this project's own.
/// </summary>
[Flags]
public enum CleanupIntent
{
    /// <summary>Nothing beyond the release itself.</summary>
    None = 0,

    /// <summary>
    /// Delete the item now. This flag - not an earlier <see cref="IVirtualFile.SetDeleteOnCleanupAsync"/>
    /// call - is the authoritative order to delete. Windows sets it only for the last handle of an item
    /// and only after the volume agreed that the item can be deleted.
    /// </summary>
    Delete = 1 << 0,

    /// <summary>Reduce the file's allocation to its size (release any reservation made for it).</summary>
    SetAllocationSize = 1 << 1,

    /// <summary>The content was modified through this handle: set <see cref="NodeAttributes.Archive"/> (files only).</summary>
    SetArchive = 1 << 2,

    /// <summary>Set the last-access time to now.</summary>
    SetLastAccessTime = 1 << 3,

    /// <summary>The content was modified through this handle: set the last-write time to now.</summary>
    SetLastWriteTime = 1 << 4,

    /// <summary>Content or metadata was modified through this handle: set the change time to now.</summary>
    SetChangeTime = 1 << 5,
}

/// <summary>One request for a part of a folder's listing through an open folder handle.</summary>
/// <remarks>
/// <para><b>Model.</b> Each folder handle owns at most one listing snapshot. A request with a
/// <see langword="null"/> <see cref="Marker"/> discards the handle's snapshot and takes a new one (this is
/// the "restart scan" of Windows); a request with a marker continues in the existing snapshot, or takes
/// one first if the handle has none. Within a snapshot the order of entries is fixed and total: ascending
/// by Windows name under the volume's name comparison (<see cref="VfsPath.GetComparer"/>), ties - possible
/// only on a case-sensitive volume - broken by ordinal comparison. Entries never include <c>"."</c> or
/// <c>".."</c>; the adapter adds those for folders other than the root.</para>
/// <para><b>Continuation.</b> The continuation token is a name: to fetch the next part, pass the
/// <see cref="DirectoryEntry.Name"/> of the last entry received as <see cref="Marker"/>. Because markers
/// are names, the same call also serves the driver's own marker-based continuation, and a marker need not
/// name an entry that (still) exists: the answer is "everything that sorts after it".</para>
/// <para><b>Buffered directory reads.</b> An adapter that keeps the whole listing in a per-handle driver
/// buffer calls with a <see langword="null"/> marker when the driver restarts the scan, repeats the call
/// with markers until <see cref="DirectoryPage.EndOfDirectory"/>, and from then on answers the driver from
/// its buffer without calling the volume.</para>
/// </remarks>
public sealed record DirectoryQuery
{
    /// <summary>
    /// <see langword="null"/> to start a fresh snapshot from its first entry; otherwise a name, and the
    /// answer starts with the first entry that sorts strictly after it. The names <c>"."</c> and
    /// <c>".."</c> sort before every entry.
    /// </summary>
    public string? Marker { get; init; }

    /// <summary>
    /// Upper bound for the number of entries in the answer; 0 means "no bound - everything that remains".
    /// A volume may return fewer than asked for only when it also reports
    /// <see cref="DirectoryPage.EndOfDirectory"/>. Never negative.
    /// </summary>
    public int MaxEntries { get; init; }

    /// <summary>
    /// A Windows wildcard expression that entries must match, or <see langword="null"/> for all entries.
    /// Normally <see langword="null"/>: by default the driver filters wildcards itself
    /// (<see cref="AdapterOptions.PassDirectoryPattern"/>). When present, the volume applies it with the
    /// Windows wildcard rules and its own case rule; the snapshot itself is not affected.
    /// </summary>
    public string? Pattern { get; init; }

    /// <summary>A query for the complete listing from the start.</summary>
    public static DirectoryQuery All { get; } = new();
}

/// <summary>A part of a folder listing; the answer to a <see cref="DirectoryQuery"/>.</summary>
public sealed record DirectoryPage
{
    /// <summary>
    /// The entries, in snapshot order. Never <see langword="null"/>; empty only together with
    /// <see cref="EndOfDirectory"/>.
    /// </summary>
    public required IReadOnlyList<DirectoryEntry> Entries { get; init; }

    /// <summary>
    /// True when no entry follows the last one of <see cref="Entries"/> in the snapshot. When false, the
    /// caller continues with the name of the last entry as marker.
    /// </summary>
    public required bool EndOfDirectory { get; init; }

    /// <summary>
    /// True when the snapshot was served from cached metadata that is being refreshed in the background
    /// (see <see cref="MetadataOptions.ListingRefresh"/>), so entries may be slightly out of date. The
    /// volume reports the differences later as <see cref="VolumeChange"/>. Informational.
    /// </summary>
    public bool FromCache { get; init; }

    /// <summary>An empty, complete listing.</summary>
    public static DirectoryPage Empty { get; } = new() { Entries = [], EndOfDirectory = true };
}

/// <summary>
/// One open handle on a file or folder of an <see cref="IVirtualVolume"/>; the per-open half of the seam
/// between the driver adapter and the provider-neutral virtual file system.
/// </summary>
/// <remarks>
/// <para><b>Lifetime.</b> A handle is produced by <see cref="IVirtualVolume.OpenAsync"/>. Windows releases
/// it in two steps: <see cref="CleanupAsync"/> when the program closes its handle (exactly once per open,
/// except that the driver may skip it for opens that changed nothing, see
/// <see cref="KernelCacheOptions.CleanupOnlyWhenModified"/>), and <see cref="IAsyncDisposable.DisposeAsync"/>
/// ("close") when Windows drops its last reference, which can be much later when the Windows cache manager
/// is in use. Reads and constrained writes can still arrive between the two. After disposal every member
/// that returns a result returns <see cref="VfsStatus.FileClosed"/>; the properties keep their last values.
/// Disposal is idempotent, never throws and never blocks on the network longer than the upload rules of
/// <see cref="VolumeWriteOptions"/> prescribe.</para>
/// <para><b>Threading.</b> All members are safe to call concurrently from any thread. The volume serialises
/// conflicting operations per item itself (never with one volume-wide lock); independent items never wait
/// for each other. Reads and writes on one handle may run concurrently; their relative order is the
/// caller's business.</para>
/// <para><b>Completion.</b> Every method returns a task that may complete synchronously (the fast path:
/// cached data) or later. The adapter answers the driver immediately when the task is complete and
/// otherwise uses the driver's deferred completion (for reads, writes and listings) or waits within its
/// hard time limit (<see cref="MountTimeouts.SynchronousOperation"/>).</para>
/// <para><b>Failure model.</b> The result pattern of <see cref="VfsResult"/>: no exceptions for file-system
/// outcomes; cancellation yields <see cref="VfsStatus.Cancelled"/>. Statuses that any member can return and
/// that are therefore not repeated below: <see cref="VfsStatus.FileClosed"/>,
/// <see cref="VfsStatus.Cancelled"/>, <see cref="VfsStatus.VolumeDismounted"/>,
/// <see cref="VfsStatus.DeviceNotReady"/>, <see cref="VfsStatus.InsufficientResources"/>,
/// <see cref="VfsStatus.InternalError"/>; and, for members that may need the storage, the transport group
/// (<see cref="VfsStatus.IoTimeout"/> to <see cref="VfsStatus.RequestAborted"/>), the sign-in group
/// (<see cref="VfsStatusExtensions.IsSignInRequired"/>), <see cref="VfsStatus.AccessDenied"/> and
/// <see cref="VfsStatus.UnexpectedIoError"/>.</para>
/// <para><b>Read-only volumes.</b> Every member that changes anything returns
/// <see cref="VfsStatus.MediaWriteProtected"/> on a read-only volume
/// (<see cref="VolumeFacts.IsReadOnly"/>), before any other check.</para>
/// </remarks>
public interface IVirtualFile : IAsyncDisposable
{
    /// <summary>
    /// A number that identifies this open within the volume for the lifetime of the volume object: positive,
    /// unique, never reused. For logs, the activity view and the adapter's descriptor table.
    /// </summary>
    long HandleId { get; }

    /// <summary>
    /// The item's current full seam path in stored spelling. Changes when the item is renamed or moved
    /// through this or another handle. Never blocks.
    /// </summary>
    string Path { get; }

    /// <summary>True when the handle is on a folder. Fixed for the lifetime of the handle.</summary>
    bool IsDirectory { get; }

    /// <summary>
    /// The item's information as the volume currently knows it, including changes made through any handle
    /// and data not yet uploaded. Never blocks and never contacts the storage; see
    /// <see cref="GetInfoAsync"/> for the variant that may.
    /// </summary>
    NodeInfo Info { get; }

    /// <summary>The caller captured when the handle was opened; fixed for the lifetime of the handle.</summary>
    OperationContext Opener { get; }

    /// <summary>The access rights the handle was opened with; fixed for the lifetime of the handle.</summary>
    FileAccessRights GrantedAccess { get; }

    /// <summary>
    /// Returns the item's information for a "get file information" request.
    /// </summary>
    /// <remarks>
    /// Normally answers from memory like <see cref="Info"/>. With
    /// <see cref="PresentationOptions.InstantFileProperties"/> on, the volume first asks the storage for the
    /// item's current metadata, at most once per
    /// <see cref="PresentationOptions.InstantFilePropertiesMinInterval"/> per item; if that check fails for a
    /// transport reason the cached information is returned with <see cref="VfsStatus.Success"/>.
    /// </remarks>
    /// <param name="cancellationToken">Cancels the wait for the storage.</param>
    /// <returns>
    /// The information; or <see cref="VfsStatus.FileDeleted"/> when the item no longer exists.
    /// </returns>
    ValueTask<VfsResult<NodeInfo>> GetInfoAsync(CancellationToken cancellationToken);

    /// <summary>Reads file content.</summary>
    /// <remarks>
    /// <para>Fills <paramref name="buffer"/> from <paramref name="offset"/>. The result is the number of
    /// bytes placed at the start of the buffer. A volume never returns a short read except at the end of
    /// the file: either the whole buffer is filled, or the read reached the end of the file (fewer bytes,
    /// still <see cref="VfsStatus.Success"/>), or the call fails and the buffer content is undefined.</para>
    /// <para>Data that is not in the local cache is fetched from the storage; the task then completes when
    /// the range has arrived, without holding a thread. Data written through any handle and not yet
    /// uploaded is always served from the local staging copy, never re-downloaded.</para>
    /// <para>The buffer may be a window onto memory owned by the driver. It stays valid until the returned
    /// task completes; the volume must not touch it afterwards. On cancellation the volume stops writing to
    /// the buffer <i>before</i> it completes the task.</para>
    /// </remarks>
    /// <param name="buffer">Destination; its length is the number of bytes wanted. A zero-length buffer succeeds with 0.</param>
    /// <param name="offset">Byte position in the file, zero or positive.</param>
    /// <param name="cancellationToken">Cancels the read; pending downloads for this request are released.</param>
    /// <returns>
    /// The byte count; or
    /// <see cref="VfsStatus.EndOfFile"/> when <paramref name="offset"/> is at or beyond the end;
    /// <see cref="VfsStatus.FileIsADirectory"/> for a folder handle;
    /// <see cref="VfsStatus.InvalidParameter"/> for a negative offset;
    /// <see cref="VfsStatus.AccessDenied"/> when the handle lacks read access or the process policy denies content to the opener;
    /// <see cref="VfsStatus.FileNotAvailable"/> when the handle may only use cached content and the range is not cached;
    /// <see cref="VfsStatus.FileInvalid"/> when the remote file changed size or version during the download;
    /// <see cref="VfsStatus.FileDeleted"/> when it disappeared;
    /// <see cref="VfsStatus.VirusInfected"/> when the storage withholds the content;
    /// <see cref="VfsStatus.CrcError"/> on an integrity failure;
    /// <see cref="VfsStatus.DiskFull"/> when the cache disk cannot hold the download;
    /// <see cref="VfsStatus.IoDeviceError"/> or <see cref="VfsStatus.FileCorrupt"/> on a cache failure.
    /// A storage that cannot serve byte ranges is not an error: the volume then downloads the file from its
    /// beginning into the cache up to the requested range, which makes the read slow, not unsupported.
    /// </returns>
    ValueTask<VfsResult<int>> ReadAsync(Memory<byte> buffer, long offset, CancellationToken cancellationToken);

    /// <summary>Writes file content into the local staging copy.</summary>
    /// <remarks>
    /// <para>The data is durable in local staging when the task completes (flushed to disk only when the
    /// handle was opened with <see cref="CreateOptions.WriteThrough"/> or on <see cref="FlushAsync"/>).
    /// Nothing is sent to the storage by a write; the upload is started according to
    /// <see cref="VolumeWriteOptions"/> (normally at cleanup). A write to a file that already has a waiting
    /// deferred upload postpones that upload. The first partial rewrite of an existing file may have to
    /// download the parts that are not being overwritten.</para>
    /// <para><paramref name="data"/> may be a window onto driver memory and is valid only until the returned
    /// task completes.</para>
    /// </remarks>
    /// <param name="data">The bytes to write. An empty buffer succeeds with 0 bytes and changes nothing.</param>
    /// <param name="offset">Byte position, zero or positive; ignored for <see cref="WriteMode.Append"/>.</param>
    /// <param name="mode">How to interpret <paramref name="offset"/>; see <see cref="WriteMode"/>.</param>
    /// <param name="cancellationToken">Cancels the write; the file may then contain part of the data.</param>
    /// <returns>
    /// Bytes written and the new information; or
    /// <see cref="VfsStatus.MediaWriteProtected"/>;
    /// <see cref="VfsStatus.FileIsADirectory"/>;
    /// <see cref="VfsStatus.InvalidParameter"/> for a negative offset;
    /// <see cref="VfsStatus.AccessDenied"/> when the handle lacks write access, the item is synthetic, the
    /// storage forbids changes or the process policy denies writing to the opener;
    /// <see cref="VfsStatus.DiskFull"/> when the cache disk is full;
    /// <see cref="VfsStatus.DiskQuotaExceeded"/> when the storage is known to have no room for the new size;
    /// <see cref="VfsStatus.FileTooLarge"/> when the new size exceeds the storage's limit;
    /// <see cref="VfsStatus.FileLockConflict"/> when another user holds the collaboration lock;
    /// <see cref="VfsStatus.DeletePending"/> or <see cref="VfsStatus.FileDeleted"/>;
    /// <see cref="VfsStatus.IoDeviceError"/> on a staging failure;
    /// the read statuses of <see cref="ReadAsync"/> when existing content had to be fetched first.
    /// </returns>
    ValueTask<VfsResult<WriteResult>> WriteAsync(ReadOnlyMemory<byte> data, long offset, WriteMode mode, CancellationToken cancellationToken);

    /// <summary>
    /// Empties an existing file and applies attributes: the second half of an "overwrite" or "supersede"
    /// open as the driver delivers it.
    /// </summary>
    /// <remarks>
    /// The file's size becomes 0, its last-write and change times become now, and any download in progress
    /// for it is abandoned. With <paramref name="replaceAttributes"/> the attribute set becomes
    /// <paramref name="attributes"/> plus <see cref="NodeAttributes.Archive"/>; without it the given
    /// attributes and <see cref="NodeAttributes.Archive"/> are added to the existing set. The remote file is
    /// replaced only when the new content is uploaded.
    /// </remarks>
    /// <param name="attributes">Attributes to set or add; <see cref="NodeAttributes.Directory"/> is ignored.</param>
    /// <param name="replaceAttributes">True for supersede semantics (replace the set), false for overwrite semantics (merge).</param>
    /// <param name="allocationSize">Bytes the caller intends to write, 0 when not stated; a hint as in <see cref="OpenRequest.AllocationSize"/>.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// The new information; or <see cref="VfsStatus.MediaWriteProtected"/>,
    /// <see cref="VfsStatus.FileIsADirectory"/>, <see cref="VfsStatus.AccessDenied"/>,
    /// <see cref="VfsStatus.DiskFull"/>, <see cref="VfsStatus.FileTooLarge"/>,
    /// <see cref="VfsStatus.FileLockConflict"/>, <see cref="VfsStatus.DeletePending"/>,
    /// <see cref="VfsStatus.FileDeleted"/>.
    /// </returns>
    ValueTask<VfsResult<NodeInfo>> OverwriteAsync(NodeAttributes attributes, bool replaceAttributes, long allocationSize, CancellationToken cancellationToken);

    /// <summary>Sets the logical length of a file (truncate or extend).</summary>
    /// <remarks>
    /// Extending fills with zeros. A change of length marks the file as modified, abandons a download in
    /// progress for it and postpones a waiting deferred upload. Setting the current length changes nothing
    /// and succeeds.
    /// </remarks>
    /// <param name="length">The new length in bytes, zero or positive.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// The new information; or the statuses of <see cref="WriteAsync"/>.
    /// </returns>
    ValueTask<VfsResult<NodeInfo>> SetLengthAsync(long length, CancellationToken cancellationToken);

    /// <summary>Sets the space reserved for a file.</summary>
    /// <remarks>
    /// A reservation larger than the current length is a hint (the volume may reserve cache space) and does
    /// not change the length. A reservation <i>smaller</i> than the current length truncates the file to
    /// the reservation, exactly as <see cref="SetLengthAsync"/> would. The reported
    /// <see cref="NodeInfo.AllocationSize"/> is always at least the length, rounded up to the allocation unit.
    /// </remarks>
    /// <param name="allocationSize">The reservation in bytes, zero or positive.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The new information; or the statuses of <see cref="WriteAsync"/>.</returns>
    ValueTask<VfsResult<NodeInfo>> SetAllocationSizeAsync(long allocationSize, CancellationToken cancellationToken);

    /// <summary>Changes attributes and time stamps.</summary>
    /// <remarks>
    /// Members of <paramref name="info"/> that are <see langword="null"/> stay as they are. Attributes and
    /// times are kept by the volume for as long as it knows the item; what also reaches the storage depends
    /// on the storage and on <see cref="VolumeWriteOptions.PreserveModifiedTime"/>. An empty request
    /// succeeds and changes nothing.
    /// <para>Setting the last-write time of a file with unsent changes starts its upload when
    /// <see cref="UploadTriggers.SetTime"/> is among <see cref="VolumeWriteOptions.Triggers"/> (it is by
    /// default). In synchronous upload mode the call then waits for the upload, as
    /// <see cref="FlushAsync"/> does, and its result is the result of the upload; the time itself is set
    /// in either case. In deferred mode the call returns at once and the waiting period starts again.</para>
    /// </remarks>
    /// <param name="info">The requested changes; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the operation, including the wait for an upload it started; staged data is kept.</param>
    /// <returns>
    /// The new information; or <see cref="VfsStatus.MediaWriteProtected"/>,
    /// <see cref="VfsStatus.AccessDenied"/> (synthetic item, storage forbids it, process policy),
    /// <see cref="VfsStatus.FileDeleted"/>;
    /// when the call uploads: <see cref="VfsStatus.Retry"/> if the upload failed after all attempts of the
    /// round (the data is kept), or the specific upload failure (<see cref="VfsStatus.DiskQuotaExceeded"/>,
    /// <see cref="VfsStatus.FileTooLarge"/>, <see cref="VfsStatus.SharingViolation"/> for a conflict that
    /// could not be resolved).
    /// A storage that cannot store a time is not an error: the value is kept locally.
    /// </returns>
    ValueTask<VfsResult<NodeInfo>> SetBasicInfoAsync(BasicInfo info, CancellationToken cancellationToken);

    /// <summary>Makes written data durable.</summary>
    /// <remarks>
    /// Forces the staging copy to disk. Whether the call also uploads and waits for the upload is governed
    /// by <see cref="UploadTriggers.Flush"/> in <see cref="VolumeWriteOptions.Triggers"/>. A flush on a handle
    /// without unsent changes, on a folder handle or on a read-only volume succeeds and does nothing.
    /// </remarks>
    /// <param name="cancellationToken">Cancels the wait; staged data is kept.</param>
    /// <returns>
    /// The current information; or <see cref="VfsStatus.DiskFull"/>, <see cref="VfsStatus.IoDeviceError"/>;
    /// when the flush uploads: <see cref="VfsStatus.Retry"/> if the upload failed after all attempts (the
    /// data is kept), or the specific upload failure (<see cref="VfsStatus.DiskQuotaExceeded"/>,
    /// <see cref="VfsStatus.FileTooLarge"/>, <see cref="VfsStatus.SharingViolation"/> for a conflict that
    /// could not be resolved).
    /// </returns>
    ValueTask<VfsResult<NodeInfo>> FlushAsync(CancellationToken cancellationToken);

    /// <summary>Flushes a closing descriptor and reports remote failures when uploads are synchronous.</summary>
    ValueTask<VfsResult<NodeInfo>> FlushClosingDescriptorAsync(CancellationToken cancellationToken) => FlushAsync(cancellationToken);

    /// <summary>Commits a file's pending data to storage for an explicit filesystem sync request.</summary>
    ValueTask<VfsResult<NodeInfo>> SyncAsync(CancellationToken cancellationToken) => FlushAsync(cancellationToken);

    /// <summary>
    /// Asks whether the item could be deleted now, without changing anything.
    /// </summary>
    /// <param name="cancellationToken">Cancels the question.</param>
    /// <returns>
    /// <see cref="VfsStatus.Success"/> when a delete would be accepted; otherwise the status the delete
    /// would produce:
    /// <see cref="VfsStatus.MediaWriteProtected"/>;
    /// <see cref="VfsStatus.DirectoryNotEmpty"/> for a folder with at least one child, judged from the
    /// volume's current knowledge of the folder (children hidden from listings count; the answer may
    /// require listing the folder remotely once);
    /// <see cref="VfsStatus.CannotDelete"/> for the root and for synthetic items;
    /// <see cref="VfsStatus.AccessDenied"/> when the item is read-only
    /// (<see cref="NodeAttributes.ReadOnly"/>), the storage forbids it or the process policy denies it;
    /// <see cref="VfsStatus.SharingViolation"/> when another process's upload of the item is in progress;
    /// <see cref="VfsStatus.FileLockConflict"/> when another user holds the collaboration lock;
    /// <see cref="VfsStatus.FileDeleted"/> when it is already gone.
    /// </returns>
    ValueTask<VfsResult> CanDeleteAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Sets or clears the "delete when the last handle is cleaned up" mark (the Windows delete disposition).
    /// </summary>
    /// <remarks>
    /// With <paramref name="deleteOnCleanup"/> true the volume performs the checks of <see cref="CanDeleteAsync"/>
    /// and, when they pass, marks the item (<see cref="NodeFlags.DeletePending"/>): a waiting upload of the
    /// item is held back, and new opens of it fail with <see cref="VfsStatus.DeletePending"/>. With false
    /// the mark is removed and a held upload resumes. The mark alone never deletes anything; the delete
    /// happens in <see cref="CleanupAsync"/> when it carries <see cref="CleanupIntent.Delete"/>.
    /// </remarks>
    /// <param name="deleteOnCleanup">True to mark, false to unmark.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns><see cref="VfsStatus.Success"/>, or the statuses of <see cref="CanDeleteAsync"/> (marking only).</returns>
    ValueTask<VfsResult> SetDeleteOnCleanupAsync(bool deleteOnCleanup, CancellationToken cancellationToken);

    /// <summary>Renames or moves the item, optionally replacing an existing target.</summary>
    /// <remarks>
    /// <para>On success <see cref="Path"/> of every handle on the item (and on items below a moved folder)
    /// reflects the new location, and the item keeps its <see cref="NodeInfo.IndexNumber"/>, its cached
    /// content and its unsent changes. A rename that only changes letter case succeeds and changes the
    /// stored spelling. Renaming onto the item's own current name succeeds and does nothing.</para>
    /// <para>When the target exists and <paramref name="replaceIfExists"/> is true, a target <i>file</i> is
    /// replaced atomically from the point of view of Windows (Windows guarantees it has no open handle);
    /// the replaced file is removed according to <see cref="VolumeWriteOptions.DeletePolicy"/>, and if it had unsent
    /// changes they are discarded. This is the "save by rename" sequence of editors: the volume keeps the
    /// identity of the replaced remote file where the storage allows (see
    /// <see cref="FilePolicyEffects.SafeSaveReplace"/>). A target folder is never replaced.</para>
    /// <para>A file with unsent changes can be renamed; its pending upload follows the new name.</para>
    /// </remarks>
    /// <param name="newPath">The full target seam path; its parent folder must exist. Must not be <see langword="null"/>.</param>
    /// <param name="replaceIfExists">Whether an existing target file may be replaced.</param>
    /// <param name="cancellationToken">Cancels the operation; the item is then at either the old or the new location.</param>
    /// <returns>
    /// <see cref="VfsStatus.Success"/>; or
    /// <see cref="VfsStatus.MediaWriteProtected"/>;
    /// <see cref="VfsStatus.ObjectNameCollision"/> when the target exists and may not be replaced;
    /// <see cref="VfsStatus.AccessDenied"/> when the target is a folder, when a folder would move into its
    /// own subtree, when the item is the root or synthetic, or when the storage or the process policy forbids it;
    /// <see cref="VfsStatus.ObjectPathNotFound"/> when the target's parent does not exist;
    /// <see cref="VfsStatus.ObjectNameInvalid"/> or <see cref="VfsStatus.NameTooLong"/> for an unusable target name;
    /// <see cref="VfsStatus.ObjectPathInvalid"/> for a malformed path;
    /// <see cref="VfsStatus.SharingViolation"/> when an upload in progress prevents the move;
    /// <see cref="VfsStatus.FileLockConflict"/>;
    /// <see cref="VfsStatus.NotSupported"/> when the storage cannot move this kind of item;
    /// <see cref="VfsStatus.FileDeleted"/>.
    /// </returns>
    ValueTask<VfsResult> RenameAsync(string newPath, bool replaceIfExists, CancellationToken cancellationToken);

    /// <summary>Returns a part of the folder's listing; see <see cref="DirectoryQuery"/> for the model.</summary>
    /// <remarks>
    /// Taking a snapshot may require listing the folder remotely; depending on
    /// <see cref="MetadataOptions.ListingRefresh"/> the volume instead serves its cached listing and
    /// refreshes in the background. When a refresh fails and an older listing exists, the older listing is
    /// served (<see cref="DirectoryPage.FromCache"/>) rather than an error. Items flagged
    /// <see cref="NodeFlags.HiddenFromListing"/> are not part of a snapshot.
    /// </remarks>
    /// <param name="query">What part to return; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the wait for the storage.</param>
    /// <returns>
    /// The page; or <see cref="VfsStatus.NotADirectory"/> for a file handle;
    /// <see cref="VfsStatus.InvalidParameter"/> for a negative <see cref="DirectoryQuery.MaxEntries"/>;
    /// <see cref="VfsStatus.FileDeleted"/> when the folder no longer exists;
    /// <see cref="VfsStatus.AccessDenied"/> when the handle lacks the right to list or the process policy denies it.
    /// </returns>
    ValueTask<VfsResult<DirectoryPage>> ReadDirectoryAsync(DirectoryQuery query, CancellationToken cancellationToken);

    /// <summary>
    /// Looks up one child of the folder by name: the answer to a single-name directory query.
    /// </summary>
    /// <remarks>
    /// Independent of the handle's listing snapshot; uses the same resolution as
    /// <see cref="IVirtualVolume.LookupAsync"/> for the combined path, including items that are hidden from
    /// listings.
    /// </remarks>
    /// <param name="name">One path component as typed by the caller; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the wait for the storage.</param>
    /// <returns>
    /// The entry with the stored spelling of the name; or
    /// <see cref="VfsStatus.ObjectNameNotFound"/> when there is no such child;
    /// <see cref="VfsStatus.NotADirectory"/> for a file handle;
    /// <see cref="VfsStatus.ObjectNameInvalid"/> for an empty name or one containing a separator.
    /// </returns>
    ValueTask<VfsResult<DirectoryEntry>> GetChildAsync(string name, CancellationToken cancellationToken);

    /// <summary>
    /// The program released its handle: apply the final metadata changes, delete if ordered, and schedule
    /// or perform the upload of unsent changes.
    /// </summary>
    /// <remarks>
    /// <para>Called at most once per handle, before disposal. The steps, in order:</para>
    /// <list type="number">
    /// <item><description>Apply the time-stamp and archive flags of <paramref name="intent"/>.</description></item>
    /// <item><description>With <see cref="CleanupIntent.Delete"/>: remove the item from the volume at once (it disappears
    /// from lookups and listings immediately), discard its unsent changes and cached content, and delete it
    /// in the storage according to <see cref="VolumeWriteOptions.DeletePolicy"/>. Nothing else follows.</description></item>
    /// <item><description>Otherwise, if this was the last handle able to write content and the file has unsent changes:
    /// start the final upload. In <see cref="UploadMode.Synchronous"/> mode the task completes only when the
    /// upload succeeded or finally failed (the calling program's close blocks for that long); in
    /// <see cref="UploadMode.Deferred"/> mode the upload is queued and the task completes at once.</description></item>
    /// </list>
    /// <para>Windows cannot report a cleanup failure to the program, so the returned status serves logs and
    /// the activity view only; the user learns of a failed upload through
    /// <see cref="IVolumeObserver.OnNotification"/>. A final upload that failed during cleanup is attempted
    /// once more during disposal (<see cref="UploadRetryPolicy.Rounds"/>); after that the data stays in
    /// staging as a <see cref="PendingUpload"/> in state <see cref="PendingUploadState.Failed"/>.</para>
    /// </remarks>
    /// <param name="intent">What to do; see <see cref="CleanupIntent"/>.</param>
    /// <param name="cancellationToken">
    /// Cancels the wait. Staged data is never lost by cancellation: an interrupted synchronous upload
    /// continues as a deferred one.
    /// </param>
    /// <returns>
    /// <see cref="VfsStatus.Success"/>; or, for a delete, the statuses of <see cref="CanDeleteAsync"/>
    /// (the item then still exists); or, for a synchronous upload, <see cref="VfsStatus.Retry"/> or the
    /// specific upload failure as described for <see cref="FlushAsync"/>.
    /// </returns>
    ValueTask<VfsResult> CleanupAsync(CleanupIntent intent, CancellationToken cancellationToken);
}
