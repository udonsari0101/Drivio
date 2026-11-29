namespace Drivio.Engine.Platform;

/// <summary>Classifies the Windows error codes carried by file-system exceptions.</summary>
internal static class FileErrors
{
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;
    private const int ErrorHandleDiskFull = 39;
    private const int ErrorDiskFull = 112;
    private const int ErrorUserMappedFile = 1224;

    /// <summary>The Windows error code of an exception whose HRESULT has the Win32 facility; 0 otherwise.</summary>
    public static int GetWin32Code(Exception exception)
    {
        int hresult = exception.HResult;
        return (hresult & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000) ? hresult & 0xFFFF : 0;
    }

    /// <summary>True when the file is open in another process (sharing or lock violation, mapped section).</summary>
    public static bool IsInUse(Exception exception) =>
        exception is IOException && GetWin32Code(exception) is ErrorSharingViolation or ErrorLockViolation or ErrorUserMappedFile;

    /// <summary>True when the disk is full.</summary>
    public static bool IsDiskFull(Exception exception) =>
        exception is IOException && GetWin32Code(exception) is ErrorDiskFull or ErrorHandleDiskFull;

    /// <summary>True when the file or a folder of its path does not exist.</summary>
    public static bool IsNotFound(Exception exception) =>
        exception is FileNotFoundException or DirectoryNotFoundException
        || (exception is IOException && GetWin32Code(exception) is ErrorFileNotFound or ErrorPathNotFound);

    /// <summary>True when access was refused.</summary>
    public static bool IsAccessDenied(Exception exception) =>
        exception is UnauthorizedAccessException
        || (exception is IOException && GetWin32Code(exception) == ErrorAccessDenied);

    /// <summary>True for the exceptions file operations raise for reasons outside the program: I/O, access, security.</summary>
    public static bool IsFileSystemException(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or System.Security.SecurityException;
}
