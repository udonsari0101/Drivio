using System.Net.Sockets;
using Drivio.Core.FileSystem;
using Drivio.Core.Storage;

namespace Drivio.Vfs.Common;

/// <summary>What a storage call was doing, which refines the status a failure maps to.</summary>
internal enum StorageContext
{
    /// <summary>Resolving a name or listing a folder.</summary>
    Lookup,

    /// <summary>Working on an item reached through an open handle (it existed when the handle was opened).</summary>
    Handle,

    /// <summary>Downloading content for a read.</summary>
    Read,

    /// <summary>Uploading content.</summary>
    Upload,

    /// <summary>Creating, moving, deleting or changing an item.</summary>
    Change,

    /// <summary>Opening for write with a collaboration lock.</summary>
    Lock,
}

/// <summary>
/// The one translation from storage failures to file-system statuses. Pure and thread-safe.
/// </summary>
/// <remarks>
/// The fixed rule of the seam: every failure that means "the user has to sign in again" reaches programs as
/// <see cref="VfsStatus.AccessDenied"/>; the reason reaches the user through the drive state.
/// </remarks>
internal static class StatusMapper
{
    /// <summary>Maps a storage failure.</summary>
    public static VfsStatus Map(StorageErrorKind kind, StorageContext context, ItemFlags itemFlags = ItemFlags.None) => kind switch
    {
        StorageErrorKind.NotFound => context switch
        {
            StorageContext.Handle or StorageContext.Read or StorageContext.Upload => VfsStatus.FileDeleted,
            _ => VfsStatus.ObjectNameNotFound,
        },
        StorageErrorKind.AlreadyExists => VfsStatus.ObjectNameCollision,
        StorageErrorKind.AccessDenied => VfsStatus.AccessDenied,
        StorageErrorKind.AuthenticationRequired => VfsStatus.AccessDenied,
        StorageErrorKind.AuthenticationCanceled => VfsStatus.AccessDenied,
        StorageErrorKind.ProxyAuthenticationRequired => VfsStatus.AccessDenied,
        StorageErrorKind.UntrustedServer => VfsStatus.AccessDenied,
        StorageErrorKind.InteractionRequired => VfsStatus.AccessDenied,
        StorageErrorKind.Conflict => context == StorageContext.Read ? VfsStatus.FileInvalid : VfsStatus.SharingViolation,
        StorageErrorKind.Locked => context == StorageContext.Upload ? VfsStatus.FileLockConflict : VfsStatus.SharingViolation,
        StorageErrorKind.CheckedOut => context == StorageContext.Upload ? VfsStatus.FileLockConflict : VfsStatus.SharingViolation,
        StorageErrorKind.QuotaExceeded => VfsStatus.DiskQuotaExceeded,
        StorageErrorKind.TransferLimitExceeded => VfsStatus.QuotaExceeded,
        StorageErrorKind.Throttled => VfsStatus.NetworkBusy,
        StorageErrorKind.Offline => VfsStatus.BadNetworkPath,
        StorageErrorKind.Timeout => VfsStatus.IoTimeout,
        StorageErrorKind.Transient => VfsStatus.UnexpectedNetworkError,
        StorageErrorKind.InvalidName => VfsStatus.ObjectNameInvalid,
        StorageErrorKind.TooLarge => VfsStatus.FileTooLarge,
        StorageErrorKind.NotEmpty => VfsStatus.DirectoryNotEmpty,
        StorageErrorKind.WrongItemType => context == StorageContext.Lookup ? VfsStatus.ObjectPathNotFound : VfsStatus.FileIsADirectory,
        StorageErrorKind.NotSupported => VfsStatus.NotSupported,
        StorageErrorKind.ContentUnavailable => (itemFlags & ItemFlags.Restricted) != 0 ? VfsStatus.VirusInfected : VfsStatus.FileNotAvailable,
        StorageErrorKind.Integrity => VfsStatus.CrcError,
        StorageErrorKind.SessionExpired => VfsStatus.Retry,
        StorageErrorKind.ReadOnly => VfsStatus.MediaWriteProtected,
        StorageErrorKind.InvalidConfiguration => VfsStatus.InvalidDeviceState,
        _ => VfsStatus.UnexpectedIoError,
    };

    /// <summary>Maps any exception that came out of a storage call or the cache.</summary>
    public static VfsStatus Map(Exception exception, StorageContext context, ItemFlags itemFlags = ItemFlags.None) => exception switch
    {
        VfsException vfs => vfs.Status == VfsStatus.Success ? VfsStatus.InternalError : vfs.Status,
        StorageException storage => Map(storage.Kind, context, itemFlags),
        AggregateException { InnerExceptions.Count: 1 } aggregate => Map(aggregate.InnerExceptions[0], context, itemFlags),
        OperationCanceledException => VfsStatus.Cancelled,
        TimeoutException => VfsStatus.IoTimeout,
        ObjectDisposedException => VfsStatus.NetworkNameDeleted,
        SocketException => VfsStatus.ConnectionDisconnected,
        HttpRequestException => VfsStatus.ConnectionDisconnected,
        IOException io when IsDiskFull(io) => VfsStatus.DiskFull,
        IOException when context == StorageContext.Read => VfsStatus.ConnectionDisconnected,
        IOException => VfsStatus.IoDeviceError,
        UnauthorizedAccessException => VfsStatus.AccessDenied,
        OutOfMemoryException => VfsStatus.InsufficientResources,
        _ => VfsStatus.InternalError,
    };

    /// <summary>Maps a failure of the local cache or staging store.</summary>
    public static VfsStatus MapLocal(Exception exception) => exception switch
    {
        VfsException vfs => vfs.Status == VfsStatus.Success ? VfsStatus.InternalError : vfs.Status,
        OperationCanceledException => VfsStatus.Cancelled,
        IOException io when IsDiskFull(io) => VfsStatus.DiskFull,
        UnauthorizedAccessException => VfsStatus.IoDeviceError,
        IOException => VfsStatus.IoDeviceError,
        _ => VfsStatus.InternalError,
    };

    /// <summary>The connection status of a drive whose storage refuses the session.</summary>
    public static bool IsSignInFailure(StorageErrorKind kind) => kind is
        StorageErrorKind.AuthenticationRequired or StorageErrorKind.ProxyAuthenticationRequired or StorageErrorKind.UntrustedServer;

    private static bool IsDiskFull(IOException exception)
    {
        // ERROR_DISK_FULL (112) and ERROR_HANDLE_DISK_FULL (39), as HRESULTs.
        int code = exception.HResult & 0xFFFF;
        return code is 112 or 39;
    }
}
