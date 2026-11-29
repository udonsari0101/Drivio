using System.Runtime.InteropServices;

namespace Drivio.Mount.WinFsp.Interop;

/// <summary>The volume information Windows reports for a root.</summary>
/// <param name="Label">The volume label.</param>
/// <param name="FileSystemName">The file-system name.</param>
/// <param name="SerialNumber">The volume serial number.</param>
/// <param name="MaxComponentLength">The longest path component.</param>
/// <param name="Flags">The file-system flags.</param>
internal readonly record struct VolumeInformation(string Label, string FileSystemName, uint SerialNumber, uint MaxComponentLength, uint Flags);

/// <summary>Managed wrappers of <see cref="NativeMethods"/>. Pure system calls without policy; never throw for Windows failures.</summary>
internal static unsafe class Win32
{
    /// <summary>The device name of a drive letter: <c>"R:"</c>.</summary>
    /// <param name="letter">An upper-case letter.</param>
    /// <returns>The DOS device name.</returns>
    public static string DeviceName(char letter) => string.Create(2, letter, static (span, l) =>
    {
        span[0] = l;
        span[1] = ':';
    });

    /// <summary>The root of a drive letter: <c>"R:\"</c>.</summary>
    /// <param name="letter">An upper-case letter.</param>
    /// <returns>The root path.</returns>
    public static string RootPath(char letter) => DeviceName(letter) + "\\";

    /// <summary>Returns the current target of a DOS device name in the caller's logon session.</summary>
    /// <param name="deviceName">The device name, for example <c>"R:"</c>.</param>
    /// <returns>The target path (the most recent definition), or <see langword="null"/> when the name is not defined.</returns>
    public static string? QueryDosDevice(string deviceName)
    {
        int size = 1024;
        while (size <= 65536)
        {
            char[] buffer = new char[size];
            uint length;
            fixed (char* pointer = buffer)
                length = NativeMethods.QueryDosDevice(deviceName, pointer, (uint)buffer.Length);

            if (length != 0)
            {
                int end = Array.IndexOf(buffer, '\0');
                return new string(buffer, 0, end < 0 ? (int)Math.Min(length, (uint)buffer.Length) : end);
            }

            int error = Marshal.GetLastPInvokeError();
            if (error != NativeMethods.ERROR_INSUFFICIENT_BUFFER)
                return null;
            size *= 4;
        }

        return null;
    }

    /// <summary>Removes one definition of a DOS device name, only when it still points at <paramref name="target"/>.</summary>
    /// <param name="deviceName">The device name.</param>
    /// <param name="target">The exact raw target that must match.</param>
    /// <returns>0 on success, otherwise the Win32 error.</returns>
    public static int RemoveDosDevice(string deviceName, string target)
    {
        const uint Flags = NativeMethods.DDD_RAW_TARGET_PATH | NativeMethods.DDD_REMOVE_DEFINITION | NativeMethods.DDD_EXACT_MATCH_ON_REMOVE;
        return NativeMethods.DefineDosDevice(Flags, deviceName, target) ? 0 : Marshal.GetLastPInvokeError();
    }

    /// <summary>Defines a DOS device name with a raw target path in the caller's logon session.</summary>
    /// <param name="deviceName">The device name.</param>
    /// <param name="target">The raw NT target path.</param>
    /// <returns>0 on success, otherwise the Win32 error.</returns>
    public static int DefineRawDosDevice(string deviceName, string target) =>
        NativeMethods.DefineDosDevice(NativeMethods.DDD_RAW_TARGET_PATH | NativeMethods.DDD_NO_BROADCAST_SYSTEM, deviceName, target)
            ? 0
            : Marshal.GetLastPInvokeError();

    /// <summary>The letters currently known to Windows in this session, as a bit mask (bit 0 = A).</summary>
    /// <returns>The mask; 0 when the call failed.</returns>
    public static uint GetLogicalDrives() => NativeMethods.GetLogicalDrives();

    /// <summary>Returns the Windows drive type of a root.</summary>
    /// <param name="rootPath">A root with a trailing backslash.</param>
    /// <returns>One of the <c>DRIVE_*</c> values.</returns>
    public static uint GetDriveType(string rootPath) => NativeMethods.GetDriveType(rootPath);

    /// <summary>Reads the volume information of a root without showing error dialogs.</summary>
    /// <param name="rootPath">A root with a trailing backslash (a drive root or a mount folder).</param>
    /// <param name="information">The information on success.</param>
    /// <returns>0 on success, otherwise the Win32 error.</returns>
    public static int TryGetVolumeInformation(string rootPath, out VolumeInformation information)
    {
        char* label = stackalloc char[261];
        char* fileSystem = stackalloc char[261];
        bool restore = NativeMethods.SetThreadErrorMode(NativeMethods.SEM_FAILCRITICALERRORS | NativeMethods.SEM_NOOPENFILEERRORBOX, out uint previous);
        try
        {
            if (!NativeMethods.GetVolumeInformation(rootPath, label, 261, out uint serial, out uint maxComponent, out uint flags, fileSystem, 261))
            {
                information = default;
                return Marshal.GetLastPInvokeError();
            }

            information = new VolumeInformation(new string(label), new string(fileSystem), serial, maxComponent, flags);
            return 0;
        }
        finally
        {
            if (restore)
                NativeMethods.SetThreadErrorMode(previous, out _);
        }
    }

    /// <summary>Returns the root of the volume a path lies on (<c>"C:\"</c> or a mount folder).</summary>
    /// <param name="path">An absolute path.</param>
    /// <returns>The volume root with a trailing backslash, or <see langword="null"/> when Windows cannot tell.</returns>
    public static string? GetVolumePathName(string path)
    {
        char* buffer = stackalloc char[1024];
        if (!NativeMethods.GetVolumePathName(path, buffer, 1024))
            return null;
        return new string(buffer);
    }

    /// <summary>Returns the remote name of a redirected drive letter.</summary>
    /// <param name="deviceName">The device name, <c>"R:"</c>.</param>
    /// <param name="remoteName">The remote name (UNC) when the call succeeded or the connection is remembered but unavailable.</param>
    /// <returns>0, <see cref="NativeMethods.ERROR_CONNECTION_UNAVAIL"/>, or another error such as <see cref="NativeMethods.ERROR_NOT_CONNECTED"/>.</returns>
    public static int TryGetNetworkConnection(string deviceName, out string? remoteName)
    {
        uint length = 520;
        char[] buffer = new char[length];
        int result;
        fixed (char* pointer = buffer)
            result = NativeMethods.WNetGetConnection(deviceName, pointer, ref length);

        if (result == NativeMethods.ERROR_MORE_DATA && length > buffer.Length)
        {
            buffer = new char[length];
            fixed (char* pointer = buffer)
                result = NativeMethods.WNetGetConnection(deviceName, pointer, ref length);
        }

        if (result is 0 or NativeMethods.ERROR_CONNECTION_UNAVAIL)
        {
            int end = Array.IndexOf(buffer, '\0');
            remoteName = end <= 0 ? null : new string(buffer, 0, end);
        }
        else
        {
            remoteName = null;
        }

        return result;
    }
}
