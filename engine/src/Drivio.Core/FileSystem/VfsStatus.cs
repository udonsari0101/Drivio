namespace Drivio.Core.FileSystem;

/// <summary>
/// Outcome of a file-system operation as it crosses the seam between the driver adapter and the
/// provider-neutral virtual file system (<see cref="IVirtualVolume"/> / <see cref="IVirtualFile"/>).
/// </summary>
/// <remarks>
/// <para>
/// The enum is this project's own vocabulary; its numeric values are stable (they may be logged and sent
/// over IPC) and are <b>not</b> Windows status values. The exact Windows NTSTATUS value, the Win32 error an
/// application finally sees and the symbolic Windows name of every member live in <see cref="NtStatusMap"/>.
/// The member documentation repeats them for convenience; <see cref="NtStatusMap"/> is authoritative.
/// </para>
/// <para>
/// Only <see cref="Success"/> means that the operation did what was asked. <see cref="Pending"/>,
/// <see cref="BufferOverflow"/> and <see cref="NoMoreFiles"/> exist for the adapter's own bookkeeping and are
/// never returned by a seam method (see the remarks of each).
/// </para>
/// <para>
/// The translation from storage-provider failures to these members is implemented by the virtual file
/// system, not here; this folder deliberately has no dependency on the storage contracts.
/// </para>
/// <para>
/// <b>Sign-in required.</b> One rule of that translation is fixed here because programs depend on it: a
/// storage failure that means "the user has to sign in again" (credentials missing, expired beyond
/// refresh or revoked) is reported to the program that made the request as <see cref="AccessDenied"/>.
/// Programs handle "access denied" well; the reason reaches the user through the drive's state
/// ("sign-in required") and its notification, not through the status. <see cref="LogonFailure"/>,
/// <see cref="NetworkSessionExpired"/> and <see cref="NetworkAccessDenied"/> are not used for file
/// operations of a mounted drive; they describe the outcome of a connect or reconnect attempt in logs,
/// transfer records and notifications (see <see cref="VfsStatusExtensions.IsSignInRequired"/>).
/// </para>
/// <para>
/// <b>Text.</b> A status that is shown to the user (the failure of a transfer, of a pending upload or of
/// an item operation) has a string key: <see cref="VfsStatusExtensions.GetMessageKey"/>.
/// </para>
/// </remarks>
public enum VfsStatus
{
    // ------------------------------------------------------------------ success and bookkeeping (0-9)

    /// <summary>The operation completed. NTSTATUS <c>STATUS_SUCCESS</c> (0x00000000), Win32 0.</summary>
    Success = 0,

    /// <summary>
    /// The request was accepted and will be answered later through the driver's asynchronous completion
    /// path. NTSTATUS <c>STATUS_PENDING</c> (0x00000103), Win32 997.
    /// Adapter-internal: a seam method expresses "not finished yet" by returning an incomplete
    /// <see cref="System.Threading.Tasks.ValueTask"/>, never by returning this member.
    /// </summary>
    Pending = 1,

    /// <summary>
    /// The caller's buffer was too small for all the data; what fitted was returned. NTSTATUS
    /// <c>STATUS_BUFFER_OVERFLOW</c> (0x80000005), Win32 234. Adapter-internal (label, name and security
    /// descriptor marshalling).
    /// </summary>
    BufferOverflow = 2,

    /// <summary>
    /// A directory enumeration has no further entry. NTSTATUS <c>STATUS_NO_MORE_FILES</c> (0x80000006),
    /// Win32 18. Adapter-internal: the seam reports the end of a listing through
    /// <see cref="DirectoryPage.EndOfDirectory"/>.
    /// </summary>
    NoMoreFiles = 3,

    // ------------------------------------------------------------------ names and lookup (10-29)

    /// <summary>
    /// The last component of the path does not exist while its parent folder does. NTSTATUS
    /// <c>STATUS_OBJECT_NAME_NOT_FOUND</c> (0xC0000034), Win32 2.
    /// </summary>
    ObjectNameNotFound = 10,

    /// <summary>
    /// A folder on the way to the last component does not exist, or is a file. NTSTATUS
    /// <c>STATUS_OBJECT_PATH_NOT_FOUND</c> (0xC000003A), Win32 3.
    /// </summary>
    ObjectPathNotFound = 11,

    /// <summary>
    /// The name is already taken (create-new, or rename without replace). NTSTATUS
    /// <c>STATUS_OBJECT_NAME_COLLISION</c> (0xC0000035), Win32 183.
    /// </summary>
    ObjectNameCollision = 12,

    /// <summary>
    /// The name is not acceptable: characters or a form the volume or the storage rejects, a named-stream
    /// suffix, or an empty component. NTSTATUS <c>STATUS_OBJECT_NAME_INVALID</c> (0xC0000033), Win32 123.
    /// </summary>
    ObjectNameInvalid = 13,

    /// <summary>
    /// The path is malformed as a whole (does not start at the volume root, relative components).
    /// NTSTATUS <c>STATUS_OBJECT_PATH_INVALID</c> (0xC0000039), Win32 161.
    /// </summary>
    ObjectPathInvalid = 14,

    /// <summary>
    /// A component is longer than <see cref="VolumeFacts.MaxComponentLength"/> or the whole path is longer
    /// than the storage accepts. NTSTATUS <c>STATUS_NAME_TOO_LONG</c> (0xC0000106), Win32 206.
    /// </summary>
    NameTooLong = 15,

    /// <summary>
    /// No entry matches a single-name directory query. NTSTATUS <c>STATUS_NO_SUCH_FILE</c> (0xC000000F),
    /// Win32 2.
    /// </summary>
    NoSuchFile = 16,

    /// <summary>
    /// A folder was required (directory open, listing, child lookup) but the item is a file. NTSTATUS
    /// <c>STATUS_NOT_A_DIRECTORY</c> (0xC0000103), Win32 267.
    /// </summary>
    NotADirectory = 17,

    /// <summary>
    /// A file was required (non-directory open, read, write, overwrite, resize) but the item is a folder.
    /// NTSTATUS <c>STATUS_FILE_IS_A_DIRECTORY</c> (0xC00000BA), Win32 5.
    /// </summary>
    FileIsADirectory = 18,

    /// <summary>
    /// A rename target lies on another volume. NTSTATUS <c>STATUS_NOT_SAME_DEVICE</c> (0xC00000D4),
    /// Win32 17. Normally decided by Windows before the request reaches the volume.
    /// </summary>
    NotSameDevice = 19,

    // ------------------------------------------------------------------ access, sharing, deletion (30-49)

    /// <summary>
    /// The caller may not do this: the storage refused it, the per-process access policy denied the calling
    /// process, a folder was targeted by a replace, or the storage wants the user to sign in again (every
    /// storage failure of the kind "sign-in required" is reported to programs as this status).
    /// NTSTATUS <c>STATUS_ACCESS_DENIED</c> (0xC0000022), Win32 5.
    /// </summary>
    AccessDenied = 30,

    /// <summary>
    /// The item is in use in a way that conflicts with the request: an upload or a remote edit conflict,
    /// a remote lock held by somebody else, or incompatible share modes. NTSTATUS
    /// <c>STATUS_SHARING_VIOLATION</c> (0xC0000043), Win32 32.
    /// </summary>
    SharingViolation = 31,

    /// <summary>
    /// A read or write touches a range locked by another opener, or a collaboration lock held by another
    /// user forbids the write. NTSTATUS <c>STATUS_FILE_LOCK_CONFLICT</c> (0xC0000054), Win32 33.
    /// </summary>
    FileLockConflict = 32,

    /// <summary>
    /// A lock could not be obtained (remote collaboration lock, check-out). NTSTATUS
    /// <c>STATUS_LOCK_NOT_GRANTED</c> (0xC0000055), Win32 33.
    /// </summary>
    LockNotGranted = 33,

    /// <summary>
    /// The item is marked for deletion and cannot be opened or changed any more. NTSTATUS
    /// <c>STATUS_DELETE_PENDING</c> (0xC0000056), Win32 5.
    /// </summary>
    DeletePending = 34,

    /// <summary>
    /// The item can never be deleted (volume root, synthetic items, items the storage protects). NTSTATUS
    /// <c>STATUS_CANNOT_DELETE</c> (0xC0000121), Win32 5.
    /// </summary>
    CannotDelete = 35,

    /// <summary>
    /// A folder that still has children cannot be deleted or replaced. NTSTATUS
    /// <c>STATUS_DIRECTORY_NOT_EMPTY</c> (0xC0000101), Win32 145.
    /// </summary>
    DirectoryNotEmpty = 36,

    /// <summary>
    /// A mutating request reached a read-only volume. Returned for <b>every</b> create, write, resize,
    /// rename, delete and metadata change on a read-only drive. NTSTATUS
    /// <c>STATUS_MEDIA_WRITE_PROTECTED</c> (0xC00000A2), Win32 19.
    /// </summary>
    MediaWriteProtected = 37,

    /// <summary>
    /// The storage refused the account's access as a whole (permission revoked, account suspended).
    /// NTSTATUS <c>STATUS_NETWORK_ACCESS_DENIED</c> (0xC00000CA), Win32 65.
    /// </summary>
    NetworkAccessDenied = 38,

    /// <summary>
    /// Credentials were rejected by the storage at a connect or reconnect attempt. Not returned to programs
    /// for file operations (those get <see cref="AccessDenied"/>). NTSTATUS <c>STATUS_LOGON_FAILURE</c>
    /// (0xC000006D), Win32 1326.
    /// </summary>
    LogonFailure = 39,

    /// <summary>
    /// The storage session expired and the user has to sign in again before anything else works. Recorded
    /// with the drive's state, transfers and notifications; programs get <see cref="AccessDenied"/> for
    /// their file operations. NTSTATUS <c>STATUS_NETWORK_SESSION_EXPIRED</c> (0xC000035C), Win32 1394.
    /// </summary>
    NetworkSessionExpired = 40,

    /// <summary>
    /// The item was deleted (remotely or through another handle) while this handle was open. NTSTATUS
    /// <c>STATUS_FILE_DELETED</c> (0xC0000123), Win32 5.
    /// </summary>
    FileDeleted = 41,

    /// <summary>
    /// The storage refuses to hand out the content because it flagged the file as malicious or abusive.
    /// NTSTATUS <c>STATUS_VIRUS_INFECTED</c> (0xC0000906), Win32 225.
    /// </summary>
    VirusInfected = 42,

    /// <summary>
    /// A file cannot be shortened while a program has it memory-mapped. NTSTATUS
    /// <c>STATUS_USER_MAPPED_FILE</c> (0xC0000243), Win32 1224. Normally decided by Windows.
    /// </summary>
    UserMappedFile = 43,

    // ------------------------------------------------------------------ data and space (50-69)

    /// <summary>
    /// A read started at or beyond the end of the file. NTSTATUS <c>STATUS_END_OF_FILE</c> (0xC0000011),
    /// Win32 38. A read that starts before the end and is cut short by it is <see cref="Success"/> with
    /// fewer bytes.
    /// </summary>
    EndOfFile = 50,

    /// <summary>
    /// No room: the storage is full, or the local cache disk cannot hold the data being written or
    /// downloaded. NTSTATUS <c>STATUS_DISK_FULL</c> (0xC000007F), Win32 112.
    /// </summary>
    DiskFull = 51,

    /// <summary>
    /// A storage-side allowance other than plain capacity was exhausted (item count, daily transfer
    /// volume). NTSTATUS <c>STATUS_QUOTA_EXCEEDED</c> (0xC0000044), Win32 1816.
    /// </summary>
    QuotaExceeded = 52,

    /// <summary>
    /// The account's storage quota is exhausted and the storage says so explicitly. NTSTATUS
    /// <c>STATUS_DISK_QUOTA_EXCEEDED</c> (0xC0000802), Win32 1295.
    /// </summary>
    DiskQuotaExceeded = 53,

    /// <summary>
    /// The file is larger than the storage accepts. NTSTATUS <c>STATUS_FILE_TOO_LARGE</c> (0xC0000904),
    /// Win32 223.
    /// </summary>
    FileTooLarge = 54,

    /// <summary>
    /// Transferred data failed an integrity check (checksum, length). NTSTATUS <c>STATUS_CRC_ERROR</c>
    /// (0xC000003F), Win32 23.
    /// </summary>
    CrcError = 55,

    /// <summary>
    /// The remote file changed (size or version) while it was being read through this handle, so the
    /// handle's view is no longer valid. NTSTATUS <c>STATUS_FILE_INVALID</c> (0xC0000098), Win32 1006.
    /// </summary>
    FileInvalid = 56,

    /// <summary>
    /// Locally cached or staged data is damaged and cannot be served. NTSTATUS
    /// <c>STATUS_FILE_CORRUPT_ERROR</c> (0xC0000102), Win32 1392.
    /// </summary>
    FileCorrupt = 57,

    /// <summary>
    /// The content cannot be produced right now but may be later (for example an item still being
    /// processed by the storage). NTSTATUS <c>STATUS_FILE_NOT_AVAILABLE</c> (0xC0000467), Win32 32.
    /// </summary>
    FileNotAvailable = 58,

    // ------------------------------------------------------------------ request validity (70-89)

    /// <summary>
    /// An argument is out of range (negative offset or length, contradictory options). NTSTATUS
    /// <c>STATUS_INVALID_PARAMETER</c> (0xC000000D), Win32 87.
    /// </summary>
    InvalidParameter = 70,

    /// <summary>
    /// The adapter was asked about a file descriptor it does not know. NTSTATUS
    /// <c>STATUS_INVALID_HANDLE</c> (0xC0000008), Win32 6.
    /// </summary>
    InvalidHandle = 71,

    /// <summary>
    /// The handle was already closed (a request raced with, or arrived after, the close). NTSTATUS
    /// <c>STATUS_FILE_CLOSED</c> (0xC0000128), Win32 6. Every <see cref="IVirtualFile"/> member returns it
    /// after disposal instead of throwing.
    /// </summary>
    FileClosed = 72,

    /// <summary>
    /// The volume does not implement this class of request at all: setting security, named streams,
    /// reparse points, extended attributes, device control. NTSTATUS
    /// <c>STATUS_INVALID_DEVICE_REQUEST</c> (0xC0000010), Win32 1.
    /// </summary>
    InvalidDeviceRequest = 73,

    /// <summary>
    /// The request is understood but this storage or this item cannot do it. NTSTATUS
    /// <c>STATUS_NOT_SUPPORTED</c> (0xC00000BB), Win32 50.
    /// </summary>
    NotSupported = 74,

    /// <summary>
    /// The operation exists in the contract but is not built yet. NTSTATUS <c>STATUS_NOT_IMPLEMENTED</c>
    /// (0xC0000002), Win32 1.
    /// </summary>
    NotImplemented = 75,

    /// <summary>
    /// The caller's buffer cannot hold even one item. NTSTATUS <c>STATUS_BUFFER_TOO_SMALL</c>
    /// (0xC0000023), Win32 122. Adapter-internal.
    /// </summary>
    BufferTooSmall = 76,

    /// <summary>
    /// The volume or the handle is in a state that does not allow the request (volume not started, handle
    /// opened for another purpose). NTSTATUS <c>STATUS_INVALID_DEVICE_STATE</c> (0xC0000184), Win32 22.
    /// </summary>
    InvalidDeviceState = 77,

    // ------------------------------------------------------------------ transport and availability (90-119)

    /// <summary>
    /// The storage did not answer in time, or throttling outlasted the internal retries. NTSTATUS
    /// <c>STATUS_IO_TIMEOUT</c> (0xC00000B5), Win32 121.
    /// </summary>
    IoTimeout = 90,

    /// <summary>
    /// The storage cannot be reached: the machine is offline or name resolution failed. NTSTATUS
    /// <c>STATUS_BAD_NETWORK_PATH</c> (0xC00000BE), Win32 53.
    /// </summary>
    BadNetworkPath = 91,

    /// <summary>
    /// The server answers but the configured share, bucket, container or root folder does not exist.
    /// NTSTATUS <c>STATUS_BAD_NETWORK_NAME</c> (0xC00000CC), Win32 67.
    /// </summary>
    BadNetworkName = 92,

    /// <summary>
    /// No route to the storage network. NTSTATUS <c>STATUS_NETWORK_UNREACHABLE</c> (0xC000023C),
    /// Win32 1231.
    /// </summary>
    NetworkUnreachable = 93,

    /// <summary>
    /// The storage host does not respond at the transport level. NTSTATUS <c>STATUS_HOST_UNREACHABLE</c>
    /// (0xC000023D), Win32 1232.
    /// </summary>
    HostUnreachable = 94,

    /// <summary>
    /// The connection dropped in the middle of the request. NTSTATUS
    /// <c>STATUS_CONNECTION_DISCONNECTED</c> (0xC000020C), Win32 64.
    /// </summary>
    ConnectionDisconnected = 95,

    /// <summary>
    /// The drive's connection to the storage was closed and is not (yet) re-established. NTSTATUS
    /// <c>STATUS_NETWORK_NAME_DELETED</c> (0xC00000C9), Win32 64.
    /// </summary>
    NetworkNameDeleted = 96,

    /// <summary>
    /// The storage asked the client to slow down and the request was not retried further. NTSTATUS
    /// <c>STATUS_NETWORK_BUSY</c> (0xC00000BF), Win32 54.
    /// </summary>
    NetworkBusy = 97,

    /// <summary>
    /// The storage answered with something that is not a valid response (protocol violation, server-side
    /// failure without detail). NTSTATUS <c>STATUS_UNEXPECTED_NETWORK_ERROR</c> (0xC00000C4), Win32 59.
    /// </summary>
    UnexpectedNetworkError = 98,

    /// <summary>
    /// The operation failed for now and repeating it later may work; used when a final upload could not be
    /// completed and the data was kept. NTSTATUS <c>STATUS_RETRY</c> (0xC000022D), Win32 1237.
    /// </summary>
    Retry = 99,

    /// <summary>
    /// The volume is not ready to serve requests yet (still connecting, or reconnecting after a loss).
    /// NTSTATUS <c>STATUS_DEVICE_NOT_READY</c> (0xC00000A3), Win32 21.
    /// </summary>
    DeviceNotReady = 100,

    /// <summary>
    /// The volume is too busy to take the request (queue limits reached). NTSTATUS
    /// <c>STATUS_DEVICE_BUSY</c> (0x80000011), Win32 170.
    /// </summary>
    DeviceBusy = 101,

    /// <summary>
    /// The request arrived after the volume was unmounted or disposed. NTSTATUS
    /// <c>STATUS_VOLUME_DISMOUNTED</c> (0xC000026E), Win32 21.
    /// </summary>
    VolumeDismounted = 102,

    /// <summary>
    /// The request was abandoned by the volume itself (drive stopping, superseded transfer). NTSTATUS
    /// <c>STATUS_REQUEST_ABORTED</c> (0xC0000240), Win32 1235.
    /// </summary>
    RequestAborted = 103,

    // ------------------------------------------------------------------ failures (120-139)

    /// <summary>
    /// The request was cancelled through its cancellation token (the calling program cancelled the I/O, the
    /// adapter's hard time limit elapsed, or the volume is unmounting). NTSTATUS <c>STATUS_CANCELLED</c>
    /// (0xC0000120), Win32 995.
    /// </summary>
    Cancelled = 120,

    /// <summary>
    /// Memory, handles or another local resource ran out. NTSTATUS
    /// <c>STATUS_INSUFFICIENT_RESOURCES</c> (0xC000009A), Win32 1450.
    /// </summary>
    InsufficientResources = 121,

    /// <summary>
    /// A transient storage failure survived all retries, or a failure has no better description. NTSTATUS
    /// <c>STATUS_UNEXPECTED_IO_ERROR</c> (0xC00000E9), Win32 1117.
    /// </summary>
    UnexpectedIoError = 122,

    /// <summary>
    /// Reading or writing the local cache or staging store failed. NTSTATUS
    /// <c>STATUS_IO_DEVICE_ERROR</c> (0xC0000185), Win32 1117.
    /// </summary>
    IoDeviceError = 123,

    /// <summary>
    /// A defect in this product: an exception escaped an implementation, or an invariant was broken.
    /// NTSTATUS <c>STATUS_INTERNAL_ERROR</c> (0xC00000E5), Win32 1359.
    /// </summary>
    InternalError = 124,

    /// <summary>
    /// A failure reported by Windows or the driver that has no member of its own (the result of
    /// <see cref="NtStatusMap.FromNtStatus"/> for an unknown error value). NTSTATUS
    /// <c>STATUS_UNSUCCESSFUL</c> (0xC0000001), Win32 31.
    /// </summary>
    Unsuccessful = 125,

    /// <summary>
    /// The storage or the volume refuses to open more items at once. NTSTATUS
    /// <c>STATUS_TOO_MANY_OPENED_FILES</c> (0xC000011F), Win32 4.
    /// </summary>
    TooManyOpenedFiles = 126,
}

/// <summary>Classification helpers for <see cref="VfsStatus"/>. Pure; safe from any thread.</summary>
public static class VfsStatusExtensions
{
    /// <summary>True only for <see cref="VfsStatus.Success"/>.</summary>
    /// <param name="status">The status to test.</param>
    /// <returns><see langword="true"/> when the operation did what was asked.</returns>
    public static bool IsSuccess(this VfsStatus status) => status == VfsStatus.Success;

    /// <summary>
    /// True when the item (or a folder leading to it) does not exist:
    /// <see cref="VfsStatus.ObjectNameNotFound"/>, <see cref="VfsStatus.ObjectPathNotFound"/> or
    /// <see cref="VfsStatus.NoSuchFile"/>.
    /// </summary>
    /// <param name="status">The status to test.</param>
    /// <returns><see langword="true"/> for the three "does not exist" members.</returns>
    public static bool IsNotFound(this VfsStatus status) =>
        status is VfsStatus.ObjectNameNotFound or VfsStatus.ObjectPathNotFound or VfsStatus.NoSuchFile;

    /// <summary>
    /// True when repeating the same request later may succeed without the user doing anything: time-outs,
    /// connectivity losses, throttling, "not ready" and "busy" states and <see cref="VfsStatus.Retry"/>.
    /// Sign-in problems, permission problems, name problems and space problems are not transient.
    /// </summary>
    /// <param name="status">The status to test.</param>
    /// <returns><see langword="true"/> for transient failures.</returns>
    public static bool IsTransient(this VfsStatus status) => status is
        VfsStatus.IoTimeout or
        VfsStatus.BadNetworkPath or
        VfsStatus.NetworkUnreachable or
        VfsStatus.HostUnreachable or
        VfsStatus.ConnectionDisconnected or
        VfsStatus.NetworkNameDeleted or
        VfsStatus.NetworkBusy or
        VfsStatus.UnexpectedNetworkError or
        VfsStatus.Retry or
        VfsStatus.DeviceNotReady or
        VfsStatus.DeviceBusy or
        VfsStatus.FileNotAvailable or
        VfsStatus.UnexpectedIoError;

    /// <summary>
    /// True when the failure means the storage cannot be reached at all (as opposed to one request failing),
    /// which is what moves a drive into its reconnecting state.
    /// </summary>
    /// <param name="status">The status to test.</param>
    /// <returns><see langword="true"/> for connectivity failures.</returns>
    public static bool IsConnectivityFailure(this VfsStatus status) => status is
        VfsStatus.BadNetworkPath or
        VfsStatus.NetworkUnreachable or
        VfsStatus.HostUnreachable or
        VfsStatus.ConnectionDisconnected or
        VfsStatus.NetworkNameDeleted;

    /// <summary>
    /// True when the user has to sign in again before the drive can work:
    /// <see cref="VfsStatus.LogonFailure"/>, <see cref="VfsStatus.NetworkSessionExpired"/> or
    /// <see cref="VfsStatus.NetworkAccessDenied"/>. These are the statuses of the drive's connection; a
    /// program's own file operation reports the same condition as <see cref="VfsStatus.AccessDenied"/>,
    /// which this method does not (and cannot) recognise.
    /// </summary>
    /// <param name="status">The status to test.</param>
    /// <returns><see langword="true"/> for sign-in failures.</returns>
    public static bool IsSignInRequired(this VfsStatus status) =>
        status is VfsStatus.LogonFailure or VfsStatus.NetworkSessionExpired or VfsStatus.NetworkAccessDenied;

    /// <summary>
    /// The string key of the user-visible text of a status: <c>status.</c> followed by the dot-separated
    /// lower-case words of the member name, for example <c>status.object.name.not.found</c> or
    /// <c>status.disk.full</c>. Shown as the error of a failed transfer, pending upload or item operation.
    /// </summary>
    /// <param name="status">The status.</param>
    /// <returns>The key; <c>status.unknown</c> for a value that is not a member.</returns>
    public static string GetMessageKey(this VfsStatus status) =>
        Enum.IsDefined(status) ? "status." + KeyWords.FromMemberName(status.ToString()) : "status.unknown";
}

/// <summary>Turns member names into the dot-separated lower-case words string keys are made of.</summary>
internal static class KeyWords
{
    /// <summary>
    /// Splits a Pascal-case name before every upper-case letter and joins the parts, lower-cased, with full
    /// stops: <c>ObjectNameNotFound</c> gives <c>object.name.not.found</c>, <c>NotADirectory</c> gives
    /// <c>not.a.directory</c>.
    /// </summary>
    public static string FromMemberName(string name)
    {
        var builder = new System.Text.StringBuilder(name.Length + 8);
        for (int index = 0; index < name.Length; index++)
        {
            char c = name[index];
            if (char.IsAsciiLetterUpper(c))
            {
                if (index > 0)
                {
                    builder.Append('.');
                }

                builder.Append(char.ToLowerInvariant(c));
            }
            else
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }
}
