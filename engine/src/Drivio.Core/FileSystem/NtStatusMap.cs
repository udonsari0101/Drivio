using System.Collections.Frozen;

namespace Drivio.Core.FileSystem;

/// <summary>One row of <see cref="NtStatusMap.Table"/>.</summary>
/// <param name="Status">The member of <see cref="VfsStatus"/>.</param>
/// <param name="NtStatus">
/// The Windows NTSTATUS value as a signed 32-bit integer (the bit pattern Windows uses; error values are
/// negative), which is the form the driver binding expects.
/// </param>
/// <param name="Win32Error">
/// The Win32 error code Windows derives from <paramref name="NtStatus"/> and that a program typically reads
/// with <c>GetLastError</c>. Informational: some Win32 functions substitute their own code (for example
/// a create-new on an existing name reports 80 instead of 183).
/// </param>
/// <param name="SymbolicName">The Windows name of the value, for logs (for example <c>STATUS_DISK_FULL</c>).</param>
public readonly record struct NtStatusMapping(VfsStatus Status, int NtStatus, int Win32Error, string SymbolicName);

/// <summary>
/// The one place that knows which Windows NTSTATUS value belongs to which <see cref="VfsStatus"/> member.
/// </summary>
/// <remarks>
/// <para>
/// Every member of <see cref="VfsStatus"/> has exactly one row, and no two rows share an NTSTATUS value, so
/// <see cref="ToNtStatus"/> followed by <see cref="FromNtStatus"/> returns the original member. The values
/// were checked against the status tables of the Windows build this project is developed on.
/// </para>
/// <para>
/// The type is static, holds only immutable data and performs no I/O; all members are safe to call from
/// any thread. It contains no Windows API call, so it also works on platforms without Windows.
/// </para>
/// </remarks>
public static class NtStatusMap
{
    private static readonly NtStatusMapping[] Rows =
    [
        Row(VfsStatus.Success, 0x00000000, 0, "STATUS_SUCCESS"),
        Row(VfsStatus.Pending, 0x00000103, 997, "STATUS_PENDING"),
        Row(VfsStatus.BufferOverflow, 0x80000005, 234, "STATUS_BUFFER_OVERFLOW"),
        Row(VfsStatus.NoMoreFiles, 0x80000006, 18, "STATUS_NO_MORE_FILES"),

        Row(VfsStatus.ObjectNameNotFound, 0xC0000034, 2, "STATUS_OBJECT_NAME_NOT_FOUND"),
        Row(VfsStatus.ObjectPathNotFound, 0xC000003A, 3, "STATUS_OBJECT_PATH_NOT_FOUND"),
        Row(VfsStatus.ObjectNameCollision, 0xC0000035, 183, "STATUS_OBJECT_NAME_COLLISION"),
        Row(VfsStatus.ObjectNameInvalid, 0xC0000033, 123, "STATUS_OBJECT_NAME_INVALID"),
        Row(VfsStatus.ObjectPathInvalid, 0xC0000039, 161, "STATUS_OBJECT_PATH_INVALID"),
        Row(VfsStatus.NameTooLong, 0xC0000106, 206, "STATUS_NAME_TOO_LONG"),
        Row(VfsStatus.NoSuchFile, 0xC000000F, 2, "STATUS_NO_SUCH_FILE"),
        Row(VfsStatus.NotADirectory, 0xC0000103, 267, "STATUS_NOT_A_DIRECTORY"),
        Row(VfsStatus.FileIsADirectory, 0xC00000BA, 5, "STATUS_FILE_IS_A_DIRECTORY"),
        Row(VfsStatus.NotSameDevice, 0xC00000D4, 17, "STATUS_NOT_SAME_DEVICE"),

        Row(VfsStatus.AccessDenied, 0xC0000022, 5, "STATUS_ACCESS_DENIED"),
        Row(VfsStatus.SharingViolation, 0xC0000043, 32, "STATUS_SHARING_VIOLATION"),
        Row(VfsStatus.FileLockConflict, 0xC0000054, 33, "STATUS_FILE_LOCK_CONFLICT"),
        Row(VfsStatus.LockNotGranted, 0xC0000055, 33, "STATUS_LOCK_NOT_GRANTED"),
        Row(VfsStatus.DeletePending, 0xC0000056, 5, "STATUS_DELETE_PENDING"),
        Row(VfsStatus.CannotDelete, 0xC0000121, 5, "STATUS_CANNOT_DELETE"),
        Row(VfsStatus.DirectoryNotEmpty, 0xC0000101, 145, "STATUS_DIRECTORY_NOT_EMPTY"),
        Row(VfsStatus.MediaWriteProtected, 0xC00000A2, 19, "STATUS_MEDIA_WRITE_PROTECTED"),
        Row(VfsStatus.NetworkAccessDenied, 0xC00000CA, 65, "STATUS_NETWORK_ACCESS_DENIED"),
        Row(VfsStatus.LogonFailure, 0xC000006D, 1326, "STATUS_LOGON_FAILURE"),
        Row(VfsStatus.NetworkSessionExpired, 0xC000035C, 1394, "STATUS_NETWORK_SESSION_EXPIRED"),
        Row(VfsStatus.FileDeleted, 0xC0000123, 5, "STATUS_FILE_DELETED"),
        Row(VfsStatus.VirusInfected, 0xC0000906, 225, "STATUS_VIRUS_INFECTED"),
        Row(VfsStatus.UserMappedFile, 0xC0000243, 1224, "STATUS_USER_MAPPED_FILE"),

        Row(VfsStatus.EndOfFile, 0xC0000011, 38, "STATUS_END_OF_FILE"),
        Row(VfsStatus.DiskFull, 0xC000007F, 112, "STATUS_DISK_FULL"),
        Row(VfsStatus.QuotaExceeded, 0xC0000044, 1816, "STATUS_QUOTA_EXCEEDED"),
        Row(VfsStatus.DiskQuotaExceeded, 0xC0000802, 1295, "STATUS_DISK_QUOTA_EXCEEDED"),
        Row(VfsStatus.FileTooLarge, 0xC0000904, 223, "STATUS_FILE_TOO_LARGE"),
        Row(VfsStatus.CrcError, 0xC000003F, 23, "STATUS_CRC_ERROR"),
        Row(VfsStatus.FileInvalid, 0xC0000098, 1006, "STATUS_FILE_INVALID"),
        Row(VfsStatus.FileCorrupt, 0xC0000102, 1392, "STATUS_FILE_CORRUPT_ERROR"),
        Row(VfsStatus.FileNotAvailable, 0xC0000467, 32, "STATUS_FILE_NOT_AVAILABLE"),

        Row(VfsStatus.InvalidParameter, 0xC000000D, 87, "STATUS_INVALID_PARAMETER"),
        Row(VfsStatus.InvalidHandle, 0xC0000008, 6, "STATUS_INVALID_HANDLE"),
        Row(VfsStatus.FileClosed, 0xC0000128, 6, "STATUS_FILE_CLOSED"),
        Row(VfsStatus.InvalidDeviceRequest, 0xC0000010, 1, "STATUS_INVALID_DEVICE_REQUEST"),
        Row(VfsStatus.NotSupported, 0xC00000BB, 50, "STATUS_NOT_SUPPORTED"),
        Row(VfsStatus.NotImplemented, 0xC0000002, 1, "STATUS_NOT_IMPLEMENTED"),
        Row(VfsStatus.BufferTooSmall, 0xC0000023, 122, "STATUS_BUFFER_TOO_SMALL"),
        Row(VfsStatus.InvalidDeviceState, 0xC0000184, 22, "STATUS_INVALID_DEVICE_STATE"),

        Row(VfsStatus.IoTimeout, 0xC00000B5, 121, "STATUS_IO_TIMEOUT"),
        Row(VfsStatus.BadNetworkPath, 0xC00000BE, 53, "STATUS_BAD_NETWORK_PATH"),
        Row(VfsStatus.BadNetworkName, 0xC00000CC, 67, "STATUS_BAD_NETWORK_NAME"),
        Row(VfsStatus.NetworkUnreachable, 0xC000023C, 1231, "STATUS_NETWORK_UNREACHABLE"),
        Row(VfsStatus.HostUnreachable, 0xC000023D, 1232, "STATUS_HOST_UNREACHABLE"),
        Row(VfsStatus.ConnectionDisconnected, 0xC000020C, 64, "STATUS_CONNECTION_DISCONNECTED"),
        Row(VfsStatus.NetworkNameDeleted, 0xC00000C9, 64, "STATUS_NETWORK_NAME_DELETED"),
        Row(VfsStatus.NetworkBusy, 0xC00000BF, 54, "STATUS_NETWORK_BUSY"),
        Row(VfsStatus.UnexpectedNetworkError, 0xC00000C4, 59, "STATUS_UNEXPECTED_NETWORK_ERROR"),
        Row(VfsStatus.Retry, 0xC000022D, 1237, "STATUS_RETRY"),
        Row(VfsStatus.DeviceNotReady, 0xC00000A3, 21, "STATUS_DEVICE_NOT_READY"),
        Row(VfsStatus.DeviceBusy, 0x80000011, 170, "STATUS_DEVICE_BUSY"),
        Row(VfsStatus.VolumeDismounted, 0xC000026E, 21, "STATUS_VOLUME_DISMOUNTED"),
        Row(VfsStatus.RequestAborted, 0xC0000240, 1235, "STATUS_REQUEST_ABORTED"),

        Row(VfsStatus.Cancelled, 0xC0000120, 995, "STATUS_CANCELLED"),
        Row(VfsStatus.InsufficientResources, 0xC000009A, 1450, "STATUS_INSUFFICIENT_RESOURCES"),
        Row(VfsStatus.UnexpectedIoError, 0xC00000E9, 1117, "STATUS_UNEXPECTED_IO_ERROR"),
        Row(VfsStatus.IoDeviceError, 0xC0000185, 1117, "STATUS_IO_DEVICE_ERROR"),
        Row(VfsStatus.InternalError, 0xC00000E5, 1359, "STATUS_INTERNAL_ERROR"),
        Row(VfsStatus.Unsuccessful, 0xC0000001, 31, "STATUS_UNSUCCESSFUL"),
        Row(VfsStatus.TooManyOpenedFiles, 0xC000011F, 4, "STATUS_TOO_MANY_OPENED_FILES"),
    ];

    private static readonly FrozenDictionary<VfsStatus, NtStatusMapping> ByStatus =
        Rows.ToFrozenDictionary(static row => row.Status);

    private static readonly FrozenDictionary<int, NtStatusMapping> ByNtStatus =
        Rows.ToFrozenDictionary(static row => row.NtStatus);

    /// <summary>
    /// The complete table, one row per <see cref="VfsStatus"/> member, in declaration order of the enum's
    /// groups. The list is immutable.
    /// </summary>
    public static IReadOnlyList<NtStatusMapping> Table { get; } = Array.AsReadOnly(Rows);

    /// <summary>
    /// Returns the NTSTATUS value for a status, as a signed 32-bit integer (error values are negative).
    /// </summary>
    /// <param name="status">Any value; need not be a defined member.</param>
    /// <returns>
    /// The table value for a defined member; for an undefined numeric value, the value of
    /// <see cref="VfsStatus.InternalError"/> (never throws).
    /// </returns>
    public static int ToNtStatus(VfsStatus status) =>
        ByStatus.TryGetValue(status, out NtStatusMapping row) ? row.NtStatus : ByStatus[VfsStatus.InternalError].NtStatus;

    /// <summary>
    /// Translates an NTSTATUS value reported by Windows or the driver into a status.
    /// </summary>
    /// <param name="ntStatus">The NTSTATUS value as a signed 32-bit integer.</param>
    /// <returns>
    /// The member whose table value equals <paramref name="ntStatus"/>. For a value without a row:
    /// <see cref="VfsStatus.Success"/> when the value is a success or informational value (zero or
    /// positive), otherwise <see cref="VfsStatus.Unsuccessful"/>. Use <see cref="TryFromNtStatus"/> when the
    /// difference between "known" and "approximated" matters.
    /// </returns>
    public static VfsStatus FromNtStatus(int ntStatus)
    {
        if (ByNtStatus.TryGetValue(ntStatus, out NtStatusMapping row))
            return row.Status;
        return IsNtSuccess(ntStatus) ? VfsStatus.Success : VfsStatus.Unsuccessful;
    }

    /// <summary>Exact reverse lookup without approximation.</summary>
    /// <param name="ntStatus">The NTSTATUS value as a signed 32-bit integer.</param>
    /// <param name="status">The matching member, or <see cref="VfsStatus.Unsuccessful"/> when none matches.</param>
    /// <returns><see langword="true"/> when the table has a row for <paramref name="ntStatus"/>.</returns>
    public static bool TryFromNtStatus(int ntStatus, out VfsStatus status)
    {
        if (ByNtStatus.TryGetValue(ntStatus, out NtStatusMapping row))
        {
            status = row.Status;
            return true;
        }

        status = VfsStatus.Unsuccessful;
        return false;
    }

    /// <summary>
    /// Returns the Win32 error code that Windows derives from the status's NTSTATUS value.
    /// </summary>
    /// <param name="status">Any value; need not be a defined member.</param>
    /// <returns>
    /// The table value for a defined member (0 for <see cref="VfsStatus.Success"/>); for an undefined
    /// numeric value, the code of <see cref="VfsStatus.InternalError"/>.
    /// </returns>
    public static int ToWin32Error(VfsStatus status) =>
        ByStatus.TryGetValue(status, out NtStatusMapping row) ? row.Win32Error : ByStatus[VfsStatus.InternalError].Win32Error;

    /// <summary>Returns the Windows symbolic name of the status's NTSTATUS value, for logs.</summary>
    /// <param name="status">Any value; need not be a defined member.</param>
    /// <returns>
    /// For example <c>STATUS_OBJECT_NAME_NOT_FOUND</c>; for an undefined numeric value, the name of
    /// <see cref="VfsStatus.InternalError"/>. Never <see langword="null"/>.
    /// </returns>
    public static string GetSymbolicName(VfsStatus status) =>
        ByStatus.TryGetValue(status, out NtStatusMapping row) ? row.SymbolicName : ByStatus[VfsStatus.InternalError].SymbolicName;

    /// <summary>
    /// The Windows rule for "this NTSTATUS is not a failure": success and informational values are zero or
    /// positive when read as a signed 32-bit integer; warnings and errors are negative.
    /// </summary>
    /// <param name="ntStatus">The NTSTATUS value as a signed 32-bit integer.</param>
    /// <returns><see langword="true"/> for success and informational values.</returns>
    public static bool IsNtSuccess(int ntStatus) => ntStatus >= 0;

    private static NtStatusMapping Row(VfsStatus status, uint ntStatus, int win32Error, string symbolicName) =>
        new(status, unchecked((int)ntStatus), win32Error, symbolicName);
}
