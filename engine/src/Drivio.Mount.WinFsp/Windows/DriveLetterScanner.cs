using Drivio.Core.FileSystem;
using Drivio.Mount.WinFsp.Interop;

namespace Drivio.Mount.WinFsp.Windows;

/// <summary>What one drive letter points at in the current logon session, read without touching the volume.</summary>
/// <param name="Letter">The letter, upper case.</param>
/// <param name="Target">The DOS device target, or <see langword="null"/> when the letter is not defined.</param>
/// <param name="RemoteName">The network remote name (UNC) when the letter is a network connection, including a remembered one.</param>
/// <param name="RememberedOnly">True for a remembered network connection that is not connected now.</param>
internal readonly record struct LetterOccupant(char Letter, string? Target, string? RemoteName, bool RememberedOnly)
{
    /// <summary>True when nothing occupies the letter.</summary>
    public bool IsFree => Target is null && RemoteName is null;
}

/// <summary>Reads and classifies drive letters. Never opens a volume it does not know to be a classic local disk.</summary>
internal static class DriveLetterScanner
{
    /// <summary>Reads the occupant of a letter.</summary>
    /// <param name="letter">An upper-case letter.</param>
    /// <returns>The occupant.</returns>
    public static LetterOccupant Read(char letter)
    {
        string device = Win32.DeviceName(letter);
        string? target = Win32.QueryDosDevice(device);
        if (target is not null)
            return new LetterOccupant(letter, target, null, RememberedOnly: false);

        // A letter without a definition may still be a remembered network connection that Windows would
        // reconnect on first use; the network providers know it without contacting anything.
        int connection = Win32.TryGetNetworkConnection(device, out string? remoteName);
        return connection == Interop.NativeMethods.ERROR_CONNECTION_UNAVAIL && remoteName is not null
            ? new LetterOccupant(letter, null, remoteName, RememberedOnly: true)
            : new LetterOccupant(letter, null, null, RememberedOnly: false);
    }

    /// <summary>Classifies an occupant that is not one of this mounter's own mounts.</summary>
    /// <param name="occupant">The occupant.</param>
    /// <returns>The use and a description (volume label or remote name) when one is available without touching a foreign volume.</returns>
    public static (DriveLetterUse Use, string? Description) Classify(LetterOccupant occupant)
    {
        if (occupant.IsFree)
            return (DriveLetterUse.Free, null);
        if (occupant.RemoteName is not null)
            return (DriveLetterUse.NetworkDrive, occupant.RemoteName);

        string target = occupant.Target!;
        if (IsNetworkTarget(target))
            return (DriveLetterUse.NetworkDrive, NetworkNameFromTarget(target));
        if (IsClassicLocalTarget(target))
            return (DriveLetterUse.LocalDrive, TryReadLabel(Win32.RootPath(occupant.Letter)));
        if (IsVolumeGuidTarget(target))
            return (DriveLetterUse.LocalDrive, null);
        return (DriveLetterUse.Other, null);
    }

    /// <summary>True for targets of the file-system driver's volume devices (with or without a UNC suffix).</summary>
    /// <param name="target">A DOS device target.</param>
    /// <returns><see langword="true"/> for <c>\Device\Volume{GUID}</c> and <c>\Device\Volume{GUID}\server\share</c>.</returns>
    public static bool IsVolumeGuidTarget(string target) =>
        target.StartsWith(@"\Device\Volume{", StringComparison.OrdinalIgnoreCase);

    /// <summary>Returns the volume device part of a target: <c>\Device\Volume{GUID}</c>.</summary>
    /// <param name="target">A volume target.</param>
    /// <returns>The device path, or the target itself when it has no suffix.</returns>
    public static string VolumeDevice(string target)
    {
        int close = target.IndexOf('}', StringComparison.Ordinal);
        return close < 0 ? target : target[..(close + 1)];
    }

    private static bool IsNetworkTarget(string target)
    {
        if (target.StartsWith(@"\Device\LanmanRedirector", StringComparison.OrdinalIgnoreCase)
            || target.StartsWith(@"\Device\Mup", StringComparison.OrdinalIgnoreCase)
            || target.StartsWith(@"\Device\WebDavRedirector", StringComparison.OrdinalIgnoreCase)
            || target.StartsWith(@"\Device\RdpDr", StringComparison.OrdinalIgnoreCase)
            || target.StartsWith(@"\Device\VBoxMiniRdr", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // A volume of the file-system driver with a UNC suffix is a network volume.
        return IsVolumeGuidTarget(target) && VolumeDevice(target).Length < target.Length;
    }

    private static bool IsClassicLocalTarget(string target) =>
        target.StartsWith(@"\Device\HarddiskVolume", StringComparison.OrdinalIgnoreCase)
        || target.StartsWith(@"\Device\CdRom", StringComparison.OrdinalIgnoreCase)
        || target.StartsWith(@"\Device\Floppy", StringComparison.OrdinalIgnoreCase)
        || target.StartsWith(@"\Device\Harddisk", StringComparison.OrdinalIgnoreCase);

    private static string? NetworkNameFromTarget(string target)
    {
        if (IsVolumeGuidTarget(target))
        {
            string suffix = target[VolumeDevice(target).Length..];
            return suffix.Length > 1 ? @"\" + suffix : null;
        }

        // Redirector targets carry the connection's "\;X:<id>" part before the server and share.
        string[] parts = target.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        int connection = Array.FindIndex(parts, part => part.StartsWith(';'));
        return connection >= 0 && connection + 2 < parts.Length
            ? @"\\" + string.Join('\\', parts[(connection + 1)..])
            : null;
    }

    private static string? TryReadLabel(string root) =>
        Win32.TryGetVolumeInformation(root, out VolumeInformation information) == 0 ? information.Label : null;
}
