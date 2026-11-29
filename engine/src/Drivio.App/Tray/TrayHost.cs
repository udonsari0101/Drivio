using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging;
using Drivio.App.Localization;
using Drivio.App.Shell;
using WinForms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace Drivio.App.Tray;

/// <summary>Data of a tray menu choice.</summary>
/// <param name="command">The command.</param>
/// <param name="driveId">The drive of a drive command.</param>
internal sealed class TrayCommandEventArgs(TrayCommand command, Guid? driveId) : EventArgs
{
    /// <summary>The command.</summary>
    public TrayCommand Command { get; } = command;

    /// <summary>The drive of a drive command; otherwise <see langword="null"/>.</summary>
    public Guid? DriveId { get; } = driveId;
}

/// <summary>The notification-area icon: menu, tool-tip, notifications. Replaced in tests.</summary>
internal interface ITrayHost : IDisposable
{
    /// <summary>Raised on the user-interface thread when a menu entry was chosen.</summary>
    event EventHandler<TrayCommandEventArgs>? CommandInvoked;

    /// <summary>Raised on the user-interface thread when the icon was double-clicked.</summary>
    event EventHandler? OpenRequested;

    /// <summary>Raised on the user-interface thread when a notification was clicked; carries its plan.</summary>
    event EventHandler<NoticePlan>? NotificationClicked;

    /// <summary>Replaces the menu and the tool-tip.</summary>
    /// <param name="items">The menu entries.</param>
    /// <param name="tooltip">The tool-tip.</param>
    void Update(IReadOnlyList<TrayMenuItem> items, string tooltip);

    /// <summary>Shows a notification.</summary>
    /// <param name="plan">What to show and what a click does.</param>
    void ShowNotification(NoticePlan plan);
}

/// <summary>
/// The notification-area icon over the Windows Forms notify icon: our own drawn icon, a context menu built from
/// <see cref="TrayMenuBuilder"/>'s model in the colours of the current theme (light or dark: Canvas, Text, Hover,
/// Line, TextDisabled), a tool-tip, notifications with a click action, and a double-click that opens the window.
/// The default entry (Open Drivio) is bold; drive entries carry their state mark. The menu's font and reading
/// direction follow the presentation.
/// </summary>
internal sealed class NotifyIconTrayHost : ITrayHost
{
    /// <summary>The longest tool-tip the notify icon accepts.</summary>
    public const int MaxTooltipLength = 127;

    private const int NotificationTimeoutMilliseconds = 6000;

    private readonly PresentationApplier _presentation;
    private readonly ILogger _logger;
    private readonly WinForms.NotifyIcon _icon;
    private readonly WinForms.ContextMenuStrip _menu;
    private readonly Dictionary<string, Drawing.Image> _glyphs = new(StringComparer.Ordinal);
    private IReadOnlyList<TrayMenuItem> _items = [];
    private NoticePlan? _lastNotification;
    private bool _menuDirty = true;
    private bool _disposed;

    /// <summary>Creates the icon (not visible yet).</summary>
    /// <param name="presentation">The presentation (font and direction of the menu).</param>
    /// <param name="logger">Logging.</param>
    public NotifyIconTrayHost(PresentationApplier presentation, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(presentation);
        ArgumentNullException.ThrowIfNull(logger);
        _presentation = presentation;
        _logger = logger;

        _menu = new WinForms.ContextMenuStrip
        {
            Renderer = new TrayRenderer(),
            ShowImageMargin = true,
            Name = "Tray_Menu",
            AccessibleName = Hosting.AppEnvironment.ProductName,
        };
        _menu.Opening += (_, _) =>
        {
            if (_menuDirty)
            {
                RebuildMenu();
            }
        };
        _menu.Closed += (_, _) =>
        {
            if (_menuDirty)
            {
                RebuildMenu();
            }
        };

        _icon = new WinForms.NotifyIcon
        {
            Icon = AppIcon.CreateTrayIcon(WinForms.SystemInformation.SmallIconSize.Width),
            Text = AppText(Hosting.AppEnvironment.ProductName),
            ContextMenuStrip = _menu,
        };
        _icon.MouseDoubleClick += (_, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Left)
            {
                OpenRequested?.Invoke(this, EventArgs.Empty);
            }
        };
        _icon.BalloonTipClicked += (_, _) =>
        {
            if (_lastNotification is { } plan)
            {
                NotificationClicked?.Invoke(this, plan);
            }
        };
        _presentation.Applied += OnPresentationApplied;
    }

    /// <inheritdoc />
    public event EventHandler<TrayCommandEventArgs>? CommandInvoked;

    /// <inheritdoc />
    public event EventHandler? OpenRequested;

    /// <inheritdoc />
    public event EventHandler<NoticePlan>? NotificationClicked;

    /// <summary>The menu entries in force (for tests and the self-test).</summary>
    public IReadOnlyList<TrayMenuItem> Items => _items;

    /// <summary>The tool-tip in force.</summary>
    public string Tooltip => _icon.Text;

    /// <summary>The menu control (the self-test opens and photographs it).</summary>
    internal WinForms.ContextMenuStrip Menu => _menu;

    /// <summary>The icon shown in the notification area (from <see cref="AppIcon"/>).</summary>
    internal Drawing.Icon? Icon => _icon.Icon;

    /// <summary>Redraws the menu in the colours of the theme now in force (the application switched its theme).</summary>
    public void RefreshTheme()
    {
        if (_disposed)
        {
            return;
        }

        _menuDirty = true;
        if (!_menu.Visible)
        {
            RebuildMenu();
        }
    }

    /// <summary>Puts the icon into the notification area.</summary>
    public void Show()
    {
        if (!_disposed)
        {
            _icon.Visible = true;
        }
    }

    /// <inheritdoc />
    public void Update(IReadOnlyList<TrayMenuItem> items, string tooltip)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(tooltip);
        if (_disposed)
        {
            return;
        }

        _items = items;
        _icon.Text = AppText(tooltip);
        _menuDirty = true;
        if (!_menu.Visible)
        {
            RebuildMenu();
        }
    }

    /// <inheritdoc />
    public void ShowNotification(NoticePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (_disposed || !_icon.Visible)
        {
            return;
        }

        _lastNotification = plan;
        WinForms.ToolTipIcon icon = plan.Icon switch
        {
            NoticeIcon.Error => WinForms.ToolTipIcon.Error,
            NoticeIcon.Warning => WinForms.ToolTipIcon.Warning,
            _ => WinForms.ToolTipIcon.Info,
        };
        _icon.ShowBalloonTip(NotificationTimeoutMilliseconds, Truncate(plan.Title, 63), Truncate(plan.Text, 255), icon);
        _logger.LogInformation("Notification shown: {Key}", plan.Notice.MessageKey);
    }

    /// <summary>Raises the click of a menu entry (for tests and the self-test).</summary>
    /// <param name="id">The entry's id.</param>
    /// <returns><see langword="true"/> when an enabled entry with that id exists.</returns>
    internal bool Invoke(string id)
    {
        TrayMenuItem? item = Flatten(_items).FirstOrDefault(candidate => candidate.Id == id);
        if (item is null || !item.Enabled || item.Command == TrayCommand.None)
        {
            return false;
        }

        CommandInvoked?.Invoke(this, new TrayCommandEventArgs(item.Command, item.DriveId));
        return true;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _presentation.Applied -= OnPresentationApplied;
        _icon.Visible = false;
        _icon.Icon?.Dispose();
        _icon.Dispose();
        _menu.Dispose();
        foreach (Drawing.Image glyph in _glyphs.Values)
        {
            glyph.Dispose();
        }

        _glyphs.Clear();
    }

    private static IEnumerable<TrayMenuItem> Flatten(IEnumerable<TrayMenuItem> items) =>
        items.SelectMany(item => new[] { item }.Concat(Flatten(item.Children)));

    private void OnPresentationApplied(object? sender, EventArgs e)
    {
        _menuDirty = true;
        if (!_menu.Visible)
        {
            RebuildMenu();
        }
    }

    private void RebuildMenu()
    {
        _menuDirty = false;
        _menu.SuspendLayout();
        try
        {
            var font = new Drawing.Font(_presentation.FontFamilyName, 9f, Drawing.FontStyle.Regular, Drawing.GraphicsUnit.Point);
            _menu.Font = font;
            _menu.BackColor = TrayColorTable.Background;
            _menu.ForeColor = TrayColorTable.Foreground;
            _menu.RightToLeft = _presentation.FlowDirection == FlowDirection.RightToLeft ? WinForms.RightToLeft.Yes : WinForms.RightToLeft.No;
            _menu.MinimumSize = new Drawing.Size(Scale(207), 0);
            _menu.Items.Clear();
            foreach (TrayMenuItem item in _items)
            {
                _menu.Items.Add(CreateItem(item, font));
            }
        }
        finally
        {
            _menu.ResumeLayout();
        }
    }

    private WinForms.ToolStripItem CreateItem(TrayMenuItem item, Drawing.Font font)
    {
        switch (item.Kind)
        {
            case TrayItemKind.Separator:
                return new WinForms.ToolStripSeparator { Name = item.Id };

            default:
            {
                var menuItem = new WinForms.ToolStripMenuItem(item.Text)
                {
                    Name = item.Id,
                    Enabled = item.Enabled,
                    Image = GetGlyph(item.Glyph),
                    Padding = new WinForms.Padding(0, Scale(3), 0, Scale(3)),
                };
                if (item.IsDefault)
                {
                    // The default entry (what a double-click on the icon does) is bold, as in a native menu.
                    menuItem.Font = new Drawing.Font(font, Drawing.FontStyle.Bold);
                }

                if (item.Kind == TrayItemKind.Note)
                {
                    menuItem.Enabled = false;
                }
                else if (item.Children.Count > 0)
                {
                    menuItem.DropDown.BackColor = TrayColorTable.Background;
                    menuItem.DropDown.ForeColor = TrayColorTable.Foreground;
                    foreach (TrayMenuItem child in item.Children)
                    {
                        menuItem.DropDownItems.Add(CreateItem(child, font));
                    }
                }
                else if (item.Command != TrayCommand.None)
                {
                    TrayCommand command = item.Command;
                    Guid? driveId = item.DriveId;
                    menuItem.Click += (_, _) => CommandInvoked?.Invoke(this, new TrayCommandEventArgs(command, driveId));
                }

                return menuItem;
            }
        }
    }

    private Drawing.Image? GetGlyph(string? name)
    {
        if (string.IsNullOrEmpty(name) || GetMarkTone(name) is not { } tone)
        {
            return null;
        }

        // Marks are drawn in the colours of the theme in force: the colour and the size are part of the cache key.
        Color ink = TrayColorTable.Ink(tone);
        int size = Scale(16);
        string key = name + "|" + ink.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + size.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (_glyphs.TryGetValue(key, out Drawing.Image? cached))
        {
            return cached;
        }

        try
        {
            BitmapSource source = RenderMark(tone, size, ink);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            stream.Position = 0;
            using var loaded = new Drawing.Bitmap(stream);
            var image = new Drawing.Bitmap(loaded);
            _glyphs[key] = image;
            return image;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or IOException)
        {
            _logger.LogDebug(exception, "The tray glyph {Glyph} could not be drawn.", name);
            return null;
        }
    }

    /// <summary>The tone of a mark's glyph name (<see cref="TrayMenuBuilder.GetMark"/>).</summary>
    /// <param name="name">The glyph name.</param>
    /// <returns>The tone; <see langword="null"/> for an unknown name.</returns>
    internal static StatusTone? GetMarkTone(string name) => name switch
    {
        "Mark.Success" => StatusTone.Success,
        "Mark.Busy" => StatusTone.Busy,
        "Mark.Warning" => StatusTone.Warning,
        "Mark.Danger" => StatusTone.Danger,
        _ => null,
    };

    private static BitmapSource RenderMark(StatusTone tone, int size, Color ink)
    {
        // The shapes of the window's status marks (Themes/Shell.xaml, Drivio.StatusMark) on their 12 x 12 grid,
        // centred in the 16 x 16 image margin.
        var brush = new SolidColorBrush(ink);
        var pen = new Pen(brush, tone == StatusTone.Warning ? 1.2 : 1.5) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        var visual = new DrawingVisual();
        using (DrawingContext context = visual.RenderOpen())
        {
            double scale = size / 16.0;
            context.PushTransform(new ScaleTransform(scale, scale));
            context.PushTransform(new TranslateTransform(2, 2));
            switch (tone)
            {
                case StatusTone.Success:
                    context.DrawEllipse(brush, null, new Point(6, 6), 4, 4);
                    break;
                case StatusTone.Busy:
                    context.DrawGeometry(null, pen, Geometry.Parse("M 6,1.75 A 4.25,4.25 0 1 1 1.75,6"));
                    break;
                case StatusTone.Warning:
                    context.DrawGeometry(null, pen, Geometry.Parse("M 6,1.2 L 11.2,10.6 L 0.8,10.6 Z M 6,4.6 L 6,7.2 M 6,8.8 L 6,8.9"));
                    break;
                default:
                    context.DrawGeometry(null, pen, Geometry.Parse("M 2.5,2.5 L 9.5,9.5 M 9.5,2.5 L 2.5,9.5"));
                    break;
            }

            context.Pop();
            context.Pop();
        }

        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private int Scale(int value) => (int)Math.Round(value * (_menu.DeviceDpi / 96.0));

    private static string AppText(string text) => Truncate(text, MaxTooltipLength);

    private static string Truncate(string text, int length) => text.Length <= length ? text : text[..(length - 1)] + "…";

    /// <summary>
    /// The menu's renderer: the professional renderer on <see cref="TrayColorTable"/>, with disabled text in the
    /// TextDisabled token and the sub-menu arrows in the text colour, so that both themes read well.
    /// </summary>
    private sealed class TrayRenderer : WinForms.ToolStripProfessionalRenderer
    {
        public TrayRenderer()
            : base(new TrayColorTable())
        {
            RoundedEdges = false;
        }

        protected override void OnRenderItemText(WinForms.ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? TrayColorTable.Foreground : TrayColorTable.DisabledForeground;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderArrow(WinForms.ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = e.Item is { Enabled: false } ? TrayColorTable.DisabledForeground : TrayColorTable.Foreground;
            base.OnRenderArrow(e);
        }
    }

    /// <summary>
    /// The colours of the tray menu: the current theme's Canvas (background), Text, TextDisabled, Hover (the item
    /// under the pointer) and Line (border and separators) tokens of Themes/Palette.xaml, read from the live palette
    /// each time the menu is drawn, so that the menu is light or dark with the window. Without the palette (another
    /// thread, no application) the system's menu colours are used.
    /// </summary>
    private sealed class TrayColorTable : WinForms.ProfessionalColorTable
    {
        public static Drawing.Color Background => Read("Canvas", Drawing.SystemColors.Menu);

        public static Drawing.Color Foreground => ToDrawing(Find("Text") ?? System.Windows.SystemColors.MenuTextColor);

        public static Drawing.Color DisabledForeground => Read("TextDisabled", Drawing.SystemColors.GrayText);

        private static Drawing.Color Hover => Read("Hover", Drawing.SystemColors.MenuHighlight);

        private static Drawing.Color Border => Read("Line", Drawing.SystemColors.ControlDark);

        /// <summary>The colour of a state mark: Success, TextSecondary (busy), Warning or Danger of the theme in force.</summary>
        /// <param name="tone">The tone.</param>
        /// <returns>The colour.</returns>
        public static Color Ink(StatusTone tone) => tone switch
        {
            StatusTone.Success => Find("Success") ?? System.Windows.SystemColors.MenuTextColor,
            StatusTone.Warning => Find("Warning") ?? System.Windows.SystemColors.MenuTextColor,
            StatusTone.Danger => Find("Danger") ?? System.Windows.SystemColors.MenuTextColor,
            _ => Find("TextSecondary") ?? System.Windows.SystemColors.GrayTextColor,
        };

        public override Drawing.Color ToolStripDropDownBackground => Background;

        public override Drawing.Color ImageMarginGradientBegin => Background;

        public override Drawing.Color ImageMarginGradientMiddle => Background;

        public override Drawing.Color ImageMarginGradientEnd => Background;

        public override Drawing.Color MenuBorder => Border;

        public override Drawing.Color MenuItemBorder => Hover;

        public override Drawing.Color MenuItemSelected => Hover;

        public override Drawing.Color MenuItemSelectedGradientBegin => Hover;

        public override Drawing.Color MenuItemSelectedGradientEnd => Hover;

        public override Drawing.Color SeparatorDark => Border;

        public override Drawing.Color SeparatorLight => Border;

        private static Color? Find(string token) =>
            Application.Current is { } application && application.Dispatcher.CheckAccess()
                && application.TryFindResource(Drivio.App.Themes.ThemePalette.ColorPrefix + token) is Color color
                ? color
                : null;

        private static Drawing.Color Read(string token, Drawing.Color fallback) => Find(token) is { } color ? ToDrawing(color) : fallback;

        private static Drawing.Color ToDrawing(Color color) => Drawing.Color.FromArgb(color.A, color.R, color.G, color.B);
    }
}
