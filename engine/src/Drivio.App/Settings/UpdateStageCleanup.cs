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
                    using var handle = OpenDirectory(stage.FullName, 0, FileShare.Read | FileShare.Write,
                        IntPtr.Zero, FileMode.Open, 0x02200000, IntPtr.Zero);
                    if (handle.IsInvalid || (stage.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    var cutoff = utcNow.AddHours(-24);
                    if (stage.LastWriteTimeUtc > cutoff) continue;
                    FileSystemInfo[] entries = stage.EnumerateFileSystemInfos().Take(2).ToArray();
                    if (entries is not [FileInfo file] || (file.Attributes & FileAttributes.ReparsePoint) != 0
                        || file.LastWriteTimeUtc > cutoff) continue;
                    Match name = InstallerName().Match(file.Name);
                    if (!name.Success || !Version.TryParse(name.Groups[1].Value, out var version) || version > installed) continue;

                    // Sharing only DELETE means an active download, verifier or installer takes precedence.
                    using (var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Delete))
                    {
                        long length = stream.Length;
                        file.Delete();
                        bytes += length;
                    }

                    handle.Dispose();
                    stage.Delete(recursive: false);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return bytes;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle OpenDirectory(string path, uint access, FileShare sharing,
        IntPtr security, FileMode mode, uint flags, IntPtr template);
}
