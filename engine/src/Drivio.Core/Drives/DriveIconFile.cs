using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security;
using Drivio.Core.FileSystem;
using Drivio.Core.Settings;

namespace Drivio.Core.Drives;

/// <summary>Validates per-drive icon references and reads bounded Windows icon containers without executing resources.</summary>
public static class DriveIconFile
{
    private const int MaximumBytes = 4 * 1024 * 1024;
    private const int DirectoryHeaderBytes = 6;
    private const int DirectoryEntryBytes = 16;
    private const int MaximumFrames = 32;
    private static ReadOnlySpan<byte> PngSignature => [137, 80, 78, 71, 13, 10, 26, 10];

    /// <summary>Whether the name is an absolute local icon path. Legacy shell references may name an executable resource.</summary>
    public static bool IsIconPath(string? path, bool allowLegacyResource = false)
    {
        if (!AppSettingsValidator.IsLocalAbsolutePath(path))
        {
            return false;
        }

        string? extension = Path.GetExtension(path!.Trim());
        return string.Equals(extension, ".ico", StringComparison.OrdinalIgnoreCase)
            || (allowLegacyResource && (string.Equals(extension, ".dll", StringComparison.OrdinalIgnoreCase)
                || string.Equals(extension, ".exe", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>The ICO preferred for the current theme. A single override applies to both themes.</summary>
    public static string? GetCustomPath(DriveIconOptions icon, bool dark)
    {
        ArgumentNullException.ThrowIfNull(icon);
        return PreferredPath(icon, dark, allowLegacyResource: false).Path;
    }

    internal static DriveIcon? GetCustomMountIcon(DriveIconOptions icon, bool dark)
    {
        (string? path, bool darkFile) = PreferredPath(icon, dark, allowLegacyResource: true);
        return path is null ? null : new DriveIcon(path, darkFile ? 0 : icon.IconIndex);
    }

    private static (string? Path, bool Dark) PreferredPath(DriveIconOptions icon, bool dark, bool allowLegacyResource)
    {
        if (icon.Mode != DriveIconMode.Custom)
        {
            return default;
        }

        string? light = IsIconPath(icon.IconPath, allowLegacyResource) ? icon.IconPath!.Trim() : null;
        string? night = IsIconPath(icon.DarkIconPath) ? icon.DarkIconPath!.Trim() : null;
        return (dark && night is not null) || light is null ? (night, true) : (light, false);
    }

    /// <summary>Checks that an Explorer icon resource exists on a local drive and resolves through no reparse point.</summary>
    public static bool IsLocalResource(string? path)
    {
        if (!IsIconPath(path, allowLegacyResource: true) || !Path.IsPathFullyQualified(path!.Trim()))
        {
            return false;
        }

        try
        {
            string fullPath = Path.GetFullPath(path.Trim());
            if (OperatingSystem.IsWindows() && !IsLocalWindowsDevice(fullPath[..2]))
            {
                return false;
            }

            var parents = new Stack<string>();
            for (string? parent = Path.GetDirectoryName(fullPath); parent is not null; parent = Path.GetDirectoryName(parent))
            {
                parents.Push(parent);
            }

            foreach (string parent in parents)
            {
                if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                {
                    return false;
                }
            }

            return (File.GetAttributes(fullPath) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or SecurityException)
        {
            return false;
        }
    }

    private static bool IsLocalWindowsDevice(string drive)
    {
        // Query the link itself without opening a volume, since virtual file systems can report NTFS.
        var target = new char[1024];
        if (QueryDosDevice(drive, target, (uint)target.Length) == 0)
        {
            return false;
        }

        ReadOnlySpan<char> path = target;
        return path.StartsWith(@"\Device\Harddisk", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(@"\Device\CdRom", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(@"\Device\Floppy", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(@"\Device\Ramdisk", StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", CharSet = CharSet.Unicode)]
    private static extern uint QueryDosDevice(string drive, [Out] char[] target, uint size);

    /// <summary>Reads a local ICO after checking container bounds and frame dimensions. Returns null for invalid or unavailable files.</summary>
    public static async Task<byte[]?> ReadAsync(string? path, CancellationToken cancellationToken = default)
    {
        if (!IsIconPath(path))
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!await Task.Run(() => IsLocalResource(path), cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            await using FileStream file = new(Path.GetFullPath(path!.Trim()), FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 8192, FileOptions.Asynchronous | FileOptions.SequentialScan);
            long length = file.Length;
            if (length < DirectoryHeaderBytes + DirectoryEntryBytes || length > MaximumBytes)
            {
                return null;
            }

            var data = new byte[(int)length];
            await file.ReadExactlyAsync(data, cancellationToken).ConfigureAwait(false);
            return IsValidIco(data) ? data : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or SecurityException)
        {
            return null;
        }
    }

    private static bool IsValidIco(ReadOnlySpan<byte> data)
    {
        if (BinaryPrimitives.ReadUInt16LittleEndian(data) != 0
            || BinaryPrimitives.ReadUInt16LittleEndian(data[2..]) != 1)
        {
            return false;
        }

        int count = BinaryPrimitives.ReadUInt16LittleEndian(data[4..]);
        int endOfDirectory = DirectoryHeaderBytes + count * DirectoryEntryBytes;
        if (count is < 1 or > MaximumFrames || endOfDirectory > data.Length)
        {
            return false;
        }

        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> entry = data.Slice(DirectoryHeaderBytes + i * DirectoryEntryBytes, DirectoryEntryBytes);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]);
            uint offset = BinaryPrimitives.ReadUInt32LittleEndian(entry[12..]);
            if (size < 12 || offset < endOfDirectory || (ulong)offset + size > (ulong)data.Length)
            {
                return false;
            }

            int width = entry[0] == 0 ? 256 : entry[0];
            int height = entry[1] == 0 ? 256 : entry[1];
            if (!IsValidFrame(data.Slice((int)offset, (int)size), width, height))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsValidFrame(ReadOnlySpan<byte> frame, int width, int height)
    {
        if (frame.StartsWith(PngSignature))
        {
            return frame.Length >= 33 && frame[12..16].SequenceEqual("IHDR"u8)
                && BinaryPrimitives.ReadUInt32BigEndian(frame[8..]) == 13
                && BinaryPrimitives.ReadUInt32BigEndian(frame[16..]) == width
                && BinaryPrimitives.ReadUInt32BigEndian(frame[20..]) == height;
        }

        uint headerSize = BinaryPrimitives.ReadUInt32LittleEndian(frame);
        if (headerSize == 12)
        {
            return BinaryPrimitives.ReadUInt16LittleEndian(frame[4..]) == width
                && BinaryPrimitives.ReadUInt16LittleEndian(frame[6..]) == height * 2;
        }

        int storedHeight = BinaryPrimitives.ReadInt32LittleEndian(frame[8..]);
        return headerSize is 40 or 52 or 56 or 108 or 124 && headerSize <= frame.Length
            && BinaryPrimitives.ReadInt32LittleEndian(frame[4..]) == width
            && (storedHeight == height * 2 || storedHeight == -height * 2);
    }
}
