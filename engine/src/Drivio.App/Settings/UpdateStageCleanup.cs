using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace Drivio.App.Settings;

/// <summary>Reclaims completed downloads from older app runs. Installer repair and drive caches live elsewhere.</summary>
internal static partial class UpdateStageCleanup
{
    [GeneratedRegex(@"\ADrivio-update-[a-z0-9]{8}\.[a-z0-9]{3}\z", RegexOptions.CultureInvariant)]
    private static partial Regex StageName();

    [GeneratedRegex(@"\ADrivio-Setup-(\d+\.\d+\.\d+(?:\.\d+)?)-(?:x64|x86|arm64)\.exe\z", RegexOptions.CultureInvariant)]
    private static partial Regex InstallerName();

    internal static long Reclaim(string tempPath, Version installed, DateTime utcNow)
    {
        long bytes = 0;
        try
        {
            foreach (DirectoryInfo stage in new DirectoryInfo(tempPath).EnumerateDirectories("Drivio-update-*"))
            {
                if (!StageName().IsMatch(stage.Name)) continue;
                try
                {
                    // Prevent replacement of the directory during inspection. Never follow a directory junction.
                    using var handle = LockDirectory(stage);
                    if (handle.IsInvalid || (stage.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    var cutoff = utcNow.AddHours(-24);
                    if (stage.LastWriteTimeUtc > cutoff) continue;
                    FileSystemInfo[] entries = stage.EnumerateFileSystemInfos().Take(2).ToArray();
                    if (entries is not [FileInfo file] || (file.Attributes & FileAttributes.ReparsePoint) != 0
                        || file.LastWriteTimeUtc > cutoff) continue;
                    Match name = InstallerName().Match(file.Name);
                    if (!name.Success || !Version.TryParse(name.Groups[1].Value, out var version)) continue;
                    // A cancelled elevation prompt or an interrupted app can leave an uninstalled download.
                    // The updater never trusts or reuses a stage from another run.
                    if (version > installed)
                    {
                        cutoff = utcNow.AddDays(-7);
                        if (stage.LastWriteTimeUtc > cutoff || file.LastWriteTimeUtc > cutoff) continue;
                    }

                    if (!TryDeleteFile(file, cutoff, out long length)) continue;
                    bytes += length;
                    handle.Dispose();
                    stage.Delete(recursive: false);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return bytes;
    }

    internal static void Discard(string directory, string filePath)
    {
        try
        {
            var stage = new DirectoryInfo(directory);
            using var handle = LockDirectory(stage);
            if (handle.IsInvalid || (stage.Attributes & FileAttributes.ReparsePoint) != 0) return;
            var file = new FileInfo(filePath);
            if (!string.Equals(file.DirectoryName, stage.FullName, StringComparison.OrdinalIgnoreCase)) return;
            if (file.Exists && !TryDeleteFile(file, DateTime.MaxValue, out _)) return;
            handle.Dispose();
            stage.Delete(recursive: false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private const uint OpenReparsePoint = 0x00200000;
    private const uint BackupSemantics = 0x02000000;

    private static SafeFileHandle LockDirectory(DirectoryInfo stage)
    {
        var handle = OpenEntry(stage.FullName, 0, FileShare.Read, IntPtr.Zero, FileMode.Open,
            BackupSemantics | OpenReparsePoint, IntPtr.Zero);
        // EnumerateDirectories caches attributes before we hold the directory stable.
        stage.Refresh();
        return handle;
    }

    private static bool TryDeleteFile(FileInfo file, DateTime cutoff, out long length)
    {
        length = 0;
        const uint deleteAccess = 0x00010000;
        using var handle = OpenEntry(file.FullName, deleteAccess, FileShare.None, IntPtr.Zero,
            FileMode.Open, OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid) return false;
        file.Refresh();
        if (!file.Exists || (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0
            || file.LastWriteTimeUtc > cutoff) return false;
        length = file.Length;
        // Delete the exact inspected file on close. No pathname is reopened for deletion.
        byte deleteFile = 1;
        const int fileDispositionInfo = 4;
        return SetFileInformationByHandle(handle, fileDispositionInfo, ref deleteFile, 1);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle OpenEntry(string path, uint access, FileShare sharing,
        IntPtr security, FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, ref byte info, uint size);
}
