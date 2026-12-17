using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Drivio.App.Interop;

/// <summary>The few Win32 functions the user interface needs.</summary>
internal static partial class NativeMethods
{
    /// <summary>Allow Windows to offer a restart after a crash or a hang of the installed application.</summary>
    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int RegisterApplicationRestart(string arguments, uint flags);

    /// <summary>The monitor that contains the point, or the nearest one.</summary>
    public const uint MonitorDefaultToNearest = 2;

    /// <summary>Effective DPI of a monitor.</summary>
    public const int MonitorDpiEffective = 0;

    /// <summary>Keeps the current size.</summary>
    public const uint SwpNoSize = 0x0001;

    /// <summary>Keeps the current Z order.</summary>
    public const uint SwpNoZOrder = 0x0004;

    /// <summary>Does not activate the window.</summary>
    public const uint SwpNoActivate = 0x0010;

    /// <summary>Restores a minimised window.</summary>
    public const int SwRestore = 9;

    /// <summary>A point in screen pixels.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Point
    {
        /// <summary>Horizontal coordinate.</summary>
        public int X;

        /// <summary>Vertical coordinate.</summary>
        public int Y;
    }

    /// <summary>A rectangle in screen pixels.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Rect
    {
        /// <summary>Left edge.</summary>
        public int Left;

        /// <summary>Top edge.</summary>
        public int Top;

        /// <summary>Right edge (exclusive).</summary>
        public int Right;

        /// <summary>Bottom edge (exclusive).</summary>
        public int Bottom;
    }

    /// <summary>What GetMonitorInfo returns.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MonitorInfo
    {
        /// <summary>Size of the structure in bytes.</summary>
        public int Size;

        /// <summary>The whole monitor.</summary>
        public Rect Monitor;

        /// <summary>The work area (without task bar).</summary>
        public Rect WorkArea;

        /// <summary>Flags.</summary>
        public uint Flags;
    }

    /// <summary>Lets another process take the foreground.</summary>
    /// <param name="processId">The process.</param>
    /// <returns>Whether it worked.</returns>
    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool AllowSetForegroundWindow(uint processId);

    /// <summary>Brings a window to the foreground.</summary>
    /// <param name="window">The window.</param>
    /// <returns>Whether it worked.</returns>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetForegroundWindow(IntPtr window);

    /// <summary>Shows a window in a given way.</summary>
    /// <param name="window">The window.</param>
    /// <param name="command">How.</param>
    /// <returns>Whether the window was visible before.</returns>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ShowWindow(IntPtr window, int command);

    /// <summary>The process id of the server end of a pipe.</summary>
    /// <param name="pipe">The client end.</param>
    /// <param name="serverProcessId">The server's process id.</param>
    /// <returns>Whether it worked.</returns>
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    /// <summary>The cursor position in screen pixels.</summary>
    /// <param name="point">The position.</param>
    /// <returns>Whether it worked.</returns>
    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetCursorPos(out Point point);

    /// <summary>The monitor that contains a point.</summary>
    /// <param name="point">The point.</param>
    /// <param name="flags">What to return when no monitor contains it.</param>
    /// <returns>The monitor handle.</returns>
    [LibraryImport("user32.dll")]
    public static partial IntPtr MonitorFromPoint(Point point, uint flags);

    /// <summary>Facts about a monitor.</summary>
    /// <param name="monitor">The monitor.</param>
    /// <param name="info">Receives the facts; its size must be set.</param>
    /// <returns>Whether it worked.</returns>
    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    /// <summary>The DPI of a monitor.</summary>
    /// <param name="monitor">The monitor.</param>
    /// <param name="type">Which DPI.</param>
    /// <param name="dpiX">Horizontal DPI.</param>
    /// <param name="dpiY">Vertical DPI.</param>
    /// <returns>An HRESULT.</returns>
    [LibraryImport("shcore.dll")]
    public static partial int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);

    /// <summary>Moves a window.</summary>
    /// <param name="window">The window.</param>
    /// <param name="insertAfter">Z-order anchor.</param>
    /// <param name="x">Left in pixels.</param>
    /// <param name="y">Top in pixels.</param>
    /// <param name="width">Width in pixels.</param>
    /// <param name="height">Height in pixels.</param>
    /// <param name="flags">Flags.</param>
    /// <returns>Whether it worked.</returns>
    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    /// <summary>Attaches to the console of the parent process, so that a window application can answer on the command line.</summary>
    /// <param name="processId">-1 for the parent.</param>
    /// <returns>Whether it worked.</returns>
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool AttachConsole(int processId);

    /// <summary>Writes a mini dump of a process.</summary>
    /// <param name="process">The process handle.</param>
    /// <param name="processId">The process id.</param>
    /// <param name="file">The file handle.</param>
    /// <param name="dumpType">What to include.</param>
    /// <param name="exceptionParam">Exception information; zero for none.</param>
    /// <param name="userStreamParam">Zero.</param>
    /// <param name="callbackParam">Zero.</param>
    /// <returns>Whether it worked.</returns>
    [LibraryImport("dbghelp.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool MiniDumpWriteDump(
        IntPtr process, int processId, SafeFileHandle file, int dumpType, IntPtr exceptionParam, IntPtr userStreamParam, IntPtr callbackParam);
}
