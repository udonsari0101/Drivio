using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Drivio.App.Interop;

namespace Drivio.App.Shell;

/// <summary>Shows, places and hides the real main window.</summary>
/// <param name="window">The main window.</param>
internal sealed class MainWindowController(MainWindow window) : IMainWindowController
{
    private bool _placed;

    /// <inheritdoc />
    public bool IsVisible => window.IsVisible;

    /// <inheritdoc />
    public void ShowAndActivate()
    {
        if (!window.IsVisible)
        {
            // The first appearance is centred on the monitor under the pointer and sized to fit it; later the
            // window keeps the place the user gave it, unless that place meets no work area any more (its monitor
            // is gone, or the work area shrank): then it is brought back.
            switch (WindowPlacement.GetShowPlacement(_placed, window.WindowState, IsOnAWorkArea))
            {
                case ShowPlacement.CenterAndFit:
                    PlaceInWorkArea(fitSize: true);
                    break;
                case ShowPlacement.Center:
                    PlaceInWorkArea(fitSize: false);
                    break;
            }

            _placed = true;
            window.Show();
        }

        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        window.Activate();
        IntPtr handle = new WindowInteropHelper(window).Handle;
        if (handle != IntPtr.Zero)
        {
            NativeMethods.SetForegroundWindow(handle);
        }
    }

    /// <inheritdoc />
    public void Hide() => window.Hide();

    /// <inheritdoc />
    public void AllowClose() => window.AllowClose();

    /// <summary>Moves the (hidden) window to the centre of the work area of the monitor under the mouse pointer (UIS-001).</summary>
    /// <param name="fitSize">Also shrinks the window to the work area when it is larger (never below the minimum size).</param>
    public void PlaceInWorkArea(bool fitSize = false)
    {
        IntPtr handle = new WindowInteropHelper(window).EnsureHandle();
        if (!NativeMethods.GetCursorPos(out NativeMethods.Point cursor))
        {
            return;
        }

        IntPtr monitor = NativeMethods.MonitorFromPoint(cursor, NativeMethods.MonitorDefaultToNearest);
        if (!TryGetWorkArea(monitor, out PixelRect workArea))
        {
            return;
        }

        double scale = 1.0;
        if (NativeMethods.GetDpiForMonitor(monitor, NativeMethods.MonitorDpiEffective, out uint dpiX, out _) == 0 && dpiX > 0)
        {
            scale = dpiX / 96.0;
        }

        double width = GetSize(window.Width, window.ActualWidth, ShellLayout.DefaultWidth);
        double height = GetSize(window.Height, window.ActualHeight, ShellLayout.DefaultHeight);
        if (fitSize && window.WindowState == WindowState.Normal)
        {
            (width, height) = WindowPlacement.FitInWorkArea(workArea, scale, width, height);
            window.Width = width;
            window.Height = height;
        }

        (int x, int y) = WindowPlacement.CenterInWorkArea(workArea, scale, width, height);
        NativeMethods.SetWindowPos(handle, IntPtr.Zero, x, y, 0, 0, NativeMethods.SwpNoSize | NativeMethods.SwpNoZOrder | NativeMethods.SwpNoActivate);
    }

    private bool IsOnAWorkArea()
    {
        IntPtr handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero || !ShellNativeMethods.GetWindowRect(handle, out NativeMethods.Rect rect))
        {
            return false;
        }

        var bounds = new PixelRect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
        IntPtr monitor = ShellNativeMethods.MonitorFromRect(rect, ShellNativeMethods.MonitorDefaultToNull);
        return monitor != IntPtr.Zero && TryGetWorkArea(monitor, out PixelRect workArea) && WindowPlacement.Intersects(bounds, workArea);
    }

    private static bool TryGetWorkArea(IntPtr monitor, out PixelRect workArea)
    {
        var info = new NativeMethods.MonitorInfo { Size = Marshal.SizeOf<NativeMethods.MonitorInfo>() };
        if (monitor == IntPtr.Zero || !NativeMethods.GetMonitorInfo(monitor, ref info))
        {
            workArea = default;
            return false;
        }

        workArea = new PixelRect(info.WorkArea.Left, info.WorkArea.Top, info.WorkArea.Right - info.WorkArea.Left, info.WorkArea.Bottom - info.WorkArea.Top);
        return true;
    }

    private static double GetSize(double set, double actual, double fallback) =>
        actual > 0 ? actual : double.IsNaN(set) || set <= 0 ? fallback : set;
}

/// <summary>The Win32 calls of the window placement that the shared declarations do not have.</summary>
internal static partial class ShellNativeMethods
{
    /// <summary>MonitorFromRect: no monitor when the rectangle meets none.</summary>
    public const uint MonitorDefaultToNull = 0;

    /// <summary>The window's rectangle in screen pixels.</summary>
    /// <param name="window">The window.</param>
    /// <param name="rect">The rectangle.</param>
    /// <returns><see langword="true"/> on success.</returns>
    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetWindowRect(IntPtr window, out NativeMethods.Rect rect);

    /// <summary>The monitor that a rectangle meets most.</summary>
    /// <param name="rect">The rectangle.</param>
    /// <param name="flags">What to return when it meets none.</param>
    /// <returns>The monitor; zero for none with <see cref="MonitorDefaultToNull"/>.</returns>
    [LibraryImport("user32.dll")]
    public static partial IntPtr MonitorFromRect(in NativeMethods.Rect rect, uint flags);
}
