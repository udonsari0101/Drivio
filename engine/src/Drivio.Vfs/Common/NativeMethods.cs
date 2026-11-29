using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Drivio.Vfs.Common;

/// <summary>The few Windows calls the cache needs that .NET does not wrap.</summary>
internal static class NativeMethods
{
    private const uint FsctlSetSparse = 0x000900C4;

    /// <summary>
    /// Marks a file as sparse, so that the unwritten blocks of a partially downloaded file take no disk space.
    /// Best effort: returns false where the file system or the platform cannot do it.
    /// </summary>
    public static bool TrySetSparse(SafeFileHandle handle)
    {
        if (!OperatingSystem.IsWindows() || handle.IsInvalid || handle.IsClosed)
            return false;

        return DeviceIoControl(handle, FsctlSetSparse, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle device,
        uint controlCode,
        IntPtr inBuffer,
        uint inBufferSize,
        IntPtr outBuffer,
        uint outBufferSize,
        out uint bytesReturned,
        IntPtr overlapped);
}
