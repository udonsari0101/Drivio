using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Drivio.App.Interop;
using Drivio.App.Shell;
using WinForms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace Drivio.App.Tray;

/// <summary>
/// A Windows notification-area icon. Shell_NotifyIcon lets the balloon use Drivio's actual icon through
/// NIIF_USER; WinForms NotifyIcon exposes only the stock information, warning and error symbols.
/// </summary>
internal sealed class NativeNotifyIcon : IDisposable
{
    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint NifInfo = 0x00000010;
    private const uint NiifUser = 0x00000004;
    private const uint NiifLargeIcon = 0x00000020;
    private const int CallbackMessage = 0x8001;
    private const int WmLeftDoubleClick = 0x0203;
    private const int WmRightButtonUp = 0x0205;
    private const int WmContextMenu = 0x007B;
    private const int NinBalloonUserClick = 0x0405;
    private const int ErrorTimeout = 1460;
    private const uint IconFields = NifMessage | NifIcon | NifTip;
    private const int WsExToolWindow = 0x00000080;
    private static readonly IntPtr HwndTopMost = new(-1);
    private readonly IconWindow _window;
    private readonly Drawing.Icon _balloonIcon;
    private readonly WinForms.ContextMenuStrip _menu;
    private readonly ILogger _logger;
    private readonly WinForms.Timer _retry = new() { Interval = 3000 };
    private bool _visible;
    private bool _registered;
    private (string Title, string Text, long ExpiresAt)? _pendingBalloon;
    private bool _disposed;
    private string _text;

    public NativeNotifyIcon(Drawing.Icon icon, string text, WinForms.ContextMenuStrip menu, ILogger logger)
    {
        Icon = icon;
        _text = text;
        _menu = menu;
        _logger = logger;
        _balloonIcon = AppIcon.CreateTrayIcon(Math.Max(32, WinForms.SystemInformation.SmallIconSize.Width * 2));
        _window = new IconWindow(this);
        _retry.Tick += (_, _) => RetryRegistration();
    }

    public event EventHandler? DoubleClicked;

    public event EventHandler? BalloonClicked;

    public Drawing.Icon Icon { get; }

    internal IntPtr CallbackWindowHandle => _window.Handle;

    public string Text
    {
        get => _text;
        set
        {
            if (string.Equals(_text, value, StringComparison.Ordinal))
                return;

            _text = value;
            if (_registered && !_retry.Enabled)
            {
                NativeNotifyIconData data = BaseData(NifTip);
                if (!ShellNotifyIcon(NimModify, ref data))
                    ScheduleRetry("updating the icon", Marshal.GetLastWin32Error());
            }
        }
    }

    public bool Visible
    {
        get => _visible;
        set
        {
            if (_disposed || value == _visible)
                return;

            _visible = value;
            if (value)
            {
                if (!TryAdd(out int error))
                    ScheduleRetry("adding the icon", error);
            }
            else
            {
                _retry.Stop();
                _pendingBalloon = null;
                Remove();
            }
        }
    }

    public void ShowBalloonTip(string title, string message)
    {
        if (!_visible)
            return;

        int error = 0;
        if (_registered && !_retry.Enabled && TryShowBalloon(title, message, out error))
            return;

        _pendingBalloon = (title, message, Environment.TickCount64 + 30_000);
        if (!_retry.Enabled)
            ScheduleRetry("showing a notification", error);
    }

    private bool TryShowBalloon(string title, string message, out int error)
    {
        NativeNotifyIconData data = BaseData(NifInfo);
        data.InfoTitle = title;
        data.Info = message;
        data.InfoFlags = NiifUser | NiifLargeIcon;
        data.BalloonIcon = _balloonIcon.Handle;
        bool shown = ShellNotifyIcon(NimModify, ref data);
        error = shown ? 0 : Marshal.GetLastWin32Error();
        return shown;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        Visible = false;
        _disposed = true;
        _retry.Dispose();
        _window.DestroyHandle();
        _balloonIcon.Dispose();
    }

    private bool TryAdd(out int error)
    {
        NativeNotifyIconData data = BaseData(IconFields);
        _registered = ShellNotifyIcon(NimAdd, ref data);
        error = _registered ? 0 : Marshal.GetLastWin32Error();
        return _registered;
    }

    private void Remove()
    {
        NativeNotifyIconData data = BaseData(0);
        ShellNotifyIcon(NimDelete, ref data);
        _registered = false;
    }

    private void ScheduleRetry(string operation, int error)
    {
        _logger.LogWarning("The Windows notification area did not respond while {Operation} (error {Error}); retrying.",
            operation, error);
        _retry.Start();
    }

    private void RetryRegistration()
    {
        if (!_visible)
            return;

        NativeNotifyIconData data = BaseData(IconFields);
        // An earlier timed-out call may have reached Explorer. Update that icon if it exists.
        _registered = ShellNotifyIcon(NimModify, ref data);
        if (!_registered && (Marshal.GetLastWin32Error() == ErrorTimeout || !TryAdd(out _)))
            return;

        if (_pendingBalloon is { } pending && Environment.TickCount64 < pending.ExpiresAt
            && !TryShowBalloon(pending.Title, pending.Text, out _))
            return;

        _pendingBalloon = null;
        _retry.Stop();
    }

    private NativeNotifyIconData BaseData(uint flags) => new()
    {
        Size = (uint)Marshal.SizeOf<NativeNotifyIconData>(),
        Window = _window.Handle,
        Id = 1,
        Flags = flags,
        CallbackMessage = CallbackMessage,
        Icon = Icon.Handle,
        Tip = _text,
        Info = string.Empty,
        InfoTitle = string.Empty,
    };

    private void OnCallback(int message)
    {
        switch (message)
        {
            case WmLeftDoubleClick:
                DoubleClicked?.Invoke(this, EventArgs.Empty);
                break;
            case WmRightButtonUp:
            case WmContextMenu:
                ShowContextMenu();
                break;
            case NinBalloonUserClick:
                BalloonClicked?.Invoke(this, EventArgs.Empty);
                break;
        }
    }

    private void ShowContextMenu()
    {
        if (_disposed || _menu.Visible)
        {
            return;
        }

        // Match WinForms NotifyIcon's activation order: make the callback window foreground
        // before showing the menu so the popup receives input and dismisses normally.
        Drawing.Point anchor = WinForms.Cursor.Position;
        _ = NativeMethods.SetForegroundWindow(_window.Handle);
        _menu.Show(anchor, WinForms.ToolStripDropDownDirection.BelowRight);
        if (!_menu.Visible)
        {
            return;
        }

        // Opening may rebuild the items, so use the size of the laid-out menu.
        Drawing.Point location = GetMenuLocation(anchor, _menu.Size, WinForms.Screen.FromPoint(anchor).WorkingArea);
        if (!NativeMethods.SetWindowPos(_menu.Handle, HwndTopMost, location.X, location.Y, 0, 0,
                NativeMethods.SwpNoSize | NativeMethods.SwpNoActivate))
        {
            _logger.LogDebug("Windows could not place the Drivio tray menu (error {Error}).",
                Marshal.GetLastWin32Error());
        }
    }

    internal static Drawing.Point GetMenuLocation(Drawing.Point anchor, Drawing.Size menu, Drawing.Rectangle workArea)
    {
        int right = anchor.X + 1;
        int lastX = Math.Max(workArea.Left, workArea.Right - menu.Width);
        int lastY = Math.Max(workArea.Top, workArea.Bottom - menu.Height);
        int x = right <= lastX ? right : anchor.X - menu.Width - 1;
        return new Drawing.Point(Math.Clamp(x, workArea.Left, lastX), Math.Clamp(anchor.Y + 1, workArea.Top, lastY));
    }

    private sealed class IconWindow : WinForms.NativeWindow
    {
        private readonly NativeNotifyIcon _owner;
        private readonly int _taskbarCreated;

        public IconWindow(NativeNotifyIcon owner)
        {
            _owner = owner;
            _taskbarCreated = (int)RegisterWindowMessage("TaskbarCreated");
            // The callback HWND is an unowned top-level window. It must never acquire a taskbar button when
            // Windows activates the tray context menu; keep it top-level to receive TaskbarCreated broadcasts.
            CreateHandle(new WinForms.CreateParams { Caption = "Drivio notification icon", ExStyle = WsExToolWindow });
        }

        protected override void WndProc(ref WinForms.Message message)
        {
            if (message.Msg == CallbackMessage)
                _owner.OnCallback(unchecked((int)message.LParam));
            else if (message.Msg == _taskbarCreated && _owner._visible)
            {
                // Explorer discards notification icons when it restarts. Recreate this one in the new shell.
                _owner._registered = false;
                _owner._retry.Start();
            }

            base.WndProc(ref message);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeNotifyIconData
    {
        public uint Size;
        public IntPtr Window;
        public uint Id;
        public uint Flags;
        public uint CallbackMessage;
        public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State;
        public uint StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint TimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid Guid;
        public IntPtr BalloonIcon;
    }

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellNotifyIcon(uint message, ref NativeNotifyIconData data);

    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);
}
