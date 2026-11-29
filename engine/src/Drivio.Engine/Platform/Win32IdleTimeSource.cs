using System.Runtime.InteropServices;
using Drivio.Core.Security;

namespace Drivio.Engine.Platform;

/// <summary>
/// The time since the last keyboard or mouse input in the current user's session, from the Windows
/// last-input time (<c>GetLastInputInfo</c>). Input of background programs and of other sessions does not
/// count. Stateless and thread-safe.
/// </summary>
public sealed class Win32IdleTimeSource : IIdleTimeSource
{
    /// <inheritdoc />
    public TimeSpan GetIdleTime()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!NativeMethods.GetLastInputInfo(ref info))
        {
            return TimeSpan.Zero;
        }

        // Both values are the low 32 bits of the tick count; the unsigned difference survives the wrap
        // every 49.7 days.
        uint now = unchecked((uint)Environment.TickCount);
        uint idleMilliseconds = unchecked(now - info.Time);
        return TimeSpan.FromMilliseconds(idleMilliseconds);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    private static class NativeMethods
    {
        [DllImport("user32.dll", SetLastError = false)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetLastInputInfo(ref LastInputInfo info);
    }
}
