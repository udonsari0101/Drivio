using System.Windows;
using System.Windows.Input;

namespace Drivio.App.Shell;

/// <summary>The geometry of the main window (docs/UI.md, "Window"), in device-independent units.</summary>
internal static class ShellLayout
{
    /// <summary>Width of the main window when it first appears: 1040.</summary>
    public const double DefaultWidth = 1040;

    /// <summary>Height of the main window when it first appears: 680.</summary>
    public const double DefaultHeight = 680;

    /// <summary>The smallest width the window can be resized to: 640.</summary>
    public const double MinWidth = 640;

    /// <summary>The smallest height the window can be resized to: 480.</summary>
    public const double MinHeight = 480;

    /// <summary>Height of the title bar: 32.</summary>
    public const double TitleBarHeight = 32;

    /// <summary>Height of the tab strip under the title bar: 38.</summary>
    public const double TabStripHeight = 38;

    /// <summary>Height of the command bar of the Drives content (Add drive, filter, search): 44.</summary>
    public const double CommandBarHeight = 44;

    /// <summary>Height of the status bar at the foot of the window: 24.</summary>
    public const double StatusBarHeight = 24;

    /// <summary>
    /// The window width below which the Drives page uses its compact layout: the list fills the page and the
    /// detail panel opens as a page of its own (<see cref="MainWindowViewModel.IsCompact"/>): 860.
    /// </summary>
    public const double CompactWidth = 860;
}

/// <summary>A rectangle in physical screen pixels.</summary>
/// <param name="Left">Left edge.</param>
/// <param name="Top">Top edge.</param>
/// <param name="Width">Width.</param>
/// <param name="Height">Height.</param>
internal readonly record struct PixelRect(int Left, int Top, int Width, int Height);

/// <summary>What showing the hidden main window does to its position (<see cref="WindowPlacement.GetShowPlacement"/>).</summary>
internal enum ShowPlacement
{
    /// <summary>The window keeps the place and size it had.</summary>
    Keep = 0,

    /// <summary>The first appearance: centred on the monitor under the pointer and fitted to its work area.</summary>
    CenterAndFit = 1,

    /// <summary>The window lies on no work area any more: centred on the monitor under the pointer, its size kept.</summary>
    Center = 2,
}

/// <summary>Where the main window appears. Pure.</summary>
/// <remarks>
/// The first time the window is shown it appears centred in the work area (the screen without the task bar)
/// of the monitor under the mouse pointer, and never extends beyond it when the work area is large enough.
/// Later it keeps the place the user gave it while that place still meets a work area (UIS-001).
/// </remarks>
internal static class WindowPlacement
{
    /// <summary>Computes the top-left corner of the window.</summary>
    /// <param name="workArea">The work area of the monitor, in pixels.</param>
    /// <param name="dpiScale">The scale of that monitor (1.0 at 96 DPI, 1.5 at 144 DPI).</param>
    /// <param name="widthDip">The window's width in device-independent units.</param>
    /// <param name="heightDip">The window's height in device-independent units.</param>
    /// <returns>The top-left corner in pixels.</returns>
    public static (int X, int Y) CenterInWorkArea(PixelRect workArea, double dpiScale, double widthDip, double heightDip)
    {
        double scale = dpiScale > 0 ? dpiScale : 1.0;
        int width = (int)Math.Round(widthDip * scale);
        int height = (int)Math.Round(heightDip * scale);
        int x = workArea.Left + ((workArea.Width - width) / 2);
        int y = workArea.Top + ((workArea.Height - height) / 2);

        // Keep the title bar reachable: never above or left of the work area.
        x = Math.Max(workArea.Left, Math.Min(x, workArea.Left + Math.Max(0, workArea.Width - width)));
        y = Math.Max(workArea.Top, Math.Min(y, workArea.Top + Math.Max(0, workArea.Height - height)));
        return (x, y);
    }

    /// <summary>Tells whether a window still shows enough of itself in a work area to keep its place there.</summary>
    /// <param name="window">The window's rectangle, in pixels.</param>
    /// <param name="workArea">The work area of a monitor, in pixels.</param>
    /// <param name="minimumVisible">How many pixels of the window must overlap the work area in both directions.</param>
    /// <returns><see langword="true"/> when the window meets the work area by at least <paramref name="minimumVisible"/> pixels each way.</returns>
    public static bool Intersects(PixelRect window, PixelRect workArea, int minimumVisible = 48)
    {
        int overlapX = Math.Min(window.Left + window.Width, workArea.Left + workArea.Width) - Math.Max(window.Left, workArea.Left);
        int overlapY = Math.Min(window.Top + window.Height, workArea.Top + workArea.Height) - Math.Max(window.Top, workArea.Top);
        int needed = Math.Max(1, minimumVisible);
        return overlapX >= Math.Min(needed, window.Width) && overlapY >= Math.Min(needed, window.Height);
    }

    /// <summary>
    /// Where the hidden window goes when it is shown again (the tray, a notice, a second launch). The window is
    /// resizable and the user may move it, so it keeps the place it had: only its first appearance is centred on the
    /// monitor under the pointer (and fitted to it), and a window that no longer meets any work area (its monitor is
    /// gone, the work area shrank) is centred again.
    /// </summary>
    /// <param name="placedBefore">True once the window was placed by its first appearance.</param>
    /// <param name="state">The window's state; a maximised or minimised window is left to the system.</param>
    /// <param name="isOnAWorkArea">Tells whether the window's rectangle still meets a work area (asked only when it matters).</param>
    /// <returns>What to do before the window is shown.</returns>
    public static ShowPlacement GetShowPlacement(bool placedBefore, WindowState state, Func<bool> isOnAWorkArea)
    {
        ArgumentNullException.ThrowIfNull(isOnAWorkArea);
        if (!placedBefore)
        {
            return ShowPlacement.CenterAndFit;
        }

        return state == WindowState.Normal && !isOnAWorkArea() ? ShowPlacement.Center : ShowPlacement.Keep;
    }

    /// <summary>The window size that fits a work area: the wanted size, shrunk to the work area but never below the minimum.</summary>
    /// <param name="workArea">The work area of the monitor, in pixels.</param>
    /// <param name="dpiScale">The scale of that monitor.</param>
    /// <param name="widthDip">The wanted width.</param>
    /// <param name="heightDip">The wanted height.</param>
    /// <returns>The size in device-independent units.</returns>
    public static (double Width, double Height) FitInWorkArea(PixelRect workArea, double dpiScale, double widthDip, double heightDip)
    {
        double scale = dpiScale > 0 ? dpiScale : 1.0;
        double availableWidth = workArea.Width / scale;
        double availableHeight = workArea.Height / scale;
        return (Math.Max(ShellLayout.MinWidth, Math.Min(widthDip, availableWidth)), Math.Max(ShellLayout.MinHeight, Math.Min(heightDip, availableHeight)));
    }
}

/// <summary>The keyboard commands of the main window (decision D-15; docs/UI.md, "Keyboard map").</summary>
public enum ShellKeyCommand
{
    /// <summary>No command.</summary>
    None = 0,

    /// <summary>Ctrl+N: open the add-drive form.</summary>
    AddDrive = 1,

    /// <summary>Ctrl+comma or Ctrl+3: open the settings.</summary>
    OpenSettings = 2,

    /// <summary>Escape: close the visible page (a picker returns to its form); a focused search box is cleared first.</summary>
    CloseFlyout = 3,

    /// <summary>Enter: run the visible page's primary button.</summary>
    Primary = 4,

    /// <summary>Ctrl+1: show the Drives page (closes the visible page).</summary>
    ShowDrives = 5,

    /// <summary>Ctrl+2: open Activity (transfers, pending uploads, notices, programs).</summary>
    ShowActivity = 6,

    /// <summary>Ctrl+F: move the focus into the drive search box (handled by the window).</summary>
    FocusSearch = 7,

    /// <summary>F1: open the help of what the window shows.</summary>
    Help = 8,

    /// <summary>Ctrl+4: open Tools (configuration, maintenance, about, exit).</summary>
    ShowTools = 9,
}

/// <summary>Maps key presses to the main window's commands. Pure.</summary>
internal static class ShellKeyMap
{
    /// <summary>Finds the command of a key press.</summary>
    /// <param name="key">The key.</param>
    /// <param name="modifiers">The modifier keys held.</param>
    /// <returns>The command; <see cref="ShellKeyCommand.None"/> for keys without one.</returns>
    public static ShellKeyCommand Map(Key key, ModifierKeys modifiers) => (key, modifiers) switch
    {
        (Key.N, ModifierKeys.Control) => ShellKeyCommand.AddDrive,
        (Key.OemComma, ModifierKeys.Control) => ShellKeyCommand.OpenSettings,
        (Key.D1 or Key.NumPad1, ModifierKeys.Control) => ShellKeyCommand.ShowDrives,
        (Key.D2 or Key.NumPad2, ModifierKeys.Control) => ShellKeyCommand.ShowActivity,
        (Key.D3 or Key.NumPad3, ModifierKeys.Control) => ShellKeyCommand.OpenSettings,
        (Key.D4 or Key.NumPad4, ModifierKeys.Control) => ShellKeyCommand.ShowTools,
        (Key.F, ModifierKeys.Control) => ShellKeyCommand.FocusSearch,
        (Key.Escape, ModifierKeys.None) => ShellKeyCommand.CloseFlyout,
        (Key.Enter, ModifierKeys.None) => ShellKeyCommand.Primary,
        (Key.F1, ModifierKeys.None) => ShellKeyCommand.Help,
        _ => ShellKeyCommand.None,
    };
}
