using Drivio.Core.FileSystem;
using Drivio.Mount.WinFsp.Interop;

namespace Drivio.Mount.WinFsp.Windows;

/// <summary>
/// The checks and preparations of a folder mount point. The driver creates the mount folder itself (it
/// must not exist) and deletes it when the mount ends - also when the process dies - so an existing empty
/// folder is removed before the mount and created again after it.
/// </summary>
internal static class FolderMountPoint
{
    /// <summary>Normalises a folder path: full path, no trailing backslash.</summary>
    /// <param name="folderPath">The requested path.</param>
    /// <returns>The normalised path.</returns>
    public static string Normalize(string folderPath) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath));

    /// <summary>Checks that a folder can become a mount point now, without changing anything.</summary>
    /// <param name="folderPath">A normalised absolute path.</param>
    /// <returns><see langword="null"/> when usable; otherwise the problem.</returns>
    public static MountError? Check(string folderPath)
    {
        string? parent = Path.GetDirectoryName(folderPath);
        if (parent is null)
            return Error(MountErrorKind.InvalidMountPoint, "A drive root cannot be a mount folder.");

        if (File.Exists(folderPath))
            return Error(MountErrorKind.FolderNotFound, "The mount path names a file.");
        if (!Directory.Exists(parent))
            return Error(MountErrorKind.FolderNotFound, "The parent of the mount folder does not exist.", NativeMethods.ERROR_PATH_NOT_FOUND);

        string? volumeRoot = Win32.GetVolumePathName(parent);
        if (volumeRoot is null)
            return Error(MountErrorKind.FolderLocationUnsupported, "The volume of the mount folder could not be determined.");

        uint driveType = Win32.GetDriveType(volumeRoot);
        if (driveType is not (NativeMethods.DRIVE_FIXED or NativeMethods.DRIVE_REMOVABLE))
            return Error(MountErrorKind.FolderLocationUnsupported, "Mount folders must lie on a local disk.");

        int error = Win32.TryGetVolumeInformation(volumeRoot, out VolumeInformation information);
        if (error != 0)
            return Error(MountErrorKind.FolderLocationUnsupported, "The file system of the mount folder could not be read.", error);
        if ((information.Flags & NativeMethods.FILE_SUPPORTS_REPARSE_POINTS) == 0)
            return Error(MountErrorKind.FolderLocationUnsupported, "The file system of the mount folder does not support mount points.");

        if (Directory.Exists(folderPath))
        {
            var info = new DirectoryInfo(folderPath);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                return Error(MountErrorKind.MountPointInUse, "The mount folder is already a link or a mount point.");

            try
            {
                if (Directory.EnumerateFileSystemEntries(folderPath).Any())
                    return Error(MountErrorKind.FolderNotEmpty, "The mount folder is not empty.", NativeMethods.ERROR_DIR_NOT_EMPTY);
            }
            catch (UnauthorizedAccessException)
            {
                return Error(MountErrorKind.AccessDenied, "The mount folder cannot be read.", NativeMethods.ERROR_ACCESS_DENIED);
            }
            catch (IOException ex)
            {
                return Error(MountErrorKind.InvalidMountPoint, "The mount folder cannot be read: " + ex.Message, ex.HResult & 0xFFFF);
            }
        }

        return null;
    }

    /// <summary>
    /// Removes an existing empty mount folder so that the driver can create it; remembers its attributes so
    /// that <see cref="Restore"/> can put it back.
    /// </summary>
    /// <param name="folderPath">The normalised path.</param>
    /// <param name="attributes">The folder's attributes when it existed; otherwise <see langword="null"/>.</param>
    /// <returns><see langword="null"/> on success; otherwise the problem.</returns>
    public static MountError? Prepare(string folderPath, out FileAttributes? attributes)
    {
        attributes = null;
        if (!Directory.Exists(folderPath))
            return null;

        try
        {
            attributes = File.GetAttributes(folderPath);
            if ((attributes.Value & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(folderPath, attributes.Value & ~FileAttributes.ReadOnly);
            Directory.Delete(folderPath, recursive: false);
            return null;
        }
        catch (UnauthorizedAccessException ex)
        {
            attributes = null;
            return Error(MountErrorKind.AccessDenied, "The empty mount folder could not be replaced: " + ex.Message, NativeMethods.ERROR_ACCESS_DENIED);
        }
        catch (IOException ex)
        {
            attributes = null;
            return Error(MountErrorKind.MountPointInUse, "The empty mount folder is in use: " + ex.Message, ex.HResult & 0xFFFF);
        }
    }

    /// <summary>Creates the mount folder again after the mount ended, when it existed before.</summary>
    /// <param name="folderPath">The normalised path.</param>
    /// <param name="attributes">The attributes it had.</param>
    /// <returns><see langword="null"/> on success; otherwise a description of the failure.</returns>
    public static string? Restore(string folderPath, FileAttributes attributes)
    {
        try
        {
            if (!Directory.Exists(folderPath))
            {
                Directory.CreateDirectory(folderPath);
                FileAttributes kept = attributes & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive | FileAttributes.NotContentIndexed);
                if (kept != 0)
                    File.SetAttributes(folderPath, kept | FileAttributes.Directory);
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }

    /// <summary>Reads where a mount folder leads, for diagnostics and stale detection.</summary>
    /// <param name="folderPath">The path.</param>
    /// <returns>The link target, or <see langword="null"/>.</returns>
    public static string? ReadTarget(string folderPath)
    {
        try
        {
            var info = new DirectoryInfo(folderPath);
            return info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0 ? info.LinkTarget : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static MountError Error(MountErrorKind kind, string message, int? win32 = null) =>
        new() { Kind = kind, Message = message, Win32Error = win32 };
}
