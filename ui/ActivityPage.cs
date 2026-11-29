using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Localization;

namespace Drivio.Desktop;

/// <summary>
/// The four activity tables share one subscription while this page is visible.
/// </summary>
internal sealed partial class ActivityPage
{
    private const double TimeWidth = 150;
    private const double DriveWidth = 180;

    private readonly MainWindow _owner;
    private readonly NavigationStrip _tabs = new() { Margin = new Thickness(8, 0), Height = 32 };
    private readonly ContentControl _content = new()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        VerticalContentAlignment = VerticalAlignment.Stretch,
    };
    private readonly Control _noticeTable;
    private readonly TextBlock _timeHeader = new() { Classes = { "column" } };
    private readonly TextBlock _driveHeader = new() { Classes = { "column" } };
    private readonly TextBlock _textHeader = new() { Classes = { "column" } };
    private readonly ListBox _list = new() { Classes = { "table" }, SelectionMode = SelectionMode.Single };
    private readonly TextBlock _empty = Ui.Text(string.Empty, "secondary");
    private IReadOnlyList<EngineNotice>? _shown;

    public ActivityPage(MainWindow owner)
    {
        _owner = owner;
        AutomationProperties.SetAutomationId(_tabs, "Monitor_Tabs");

        var header = new Grid { ColumnDefinitions = Columns(), Height = 28, Children = { _timeHeader, _driveHeader, _textHeader } };
        Grid.SetColumn(_driveHeader, 1);
        Grid.SetColumn(_textHeader, 2);
        AutomationProperties.SetAutomationId(_list, "Monitor_Notices");
        _empty.Margin = new Thickness(12);
        _empty.VerticalAlignment = VerticalAlignment.Top;
        AutomationProperties.SetAutomationId(_empty, "Monitor_NoticesEmpty");

        var headerBand = new Border { Classes = { "chrome" }, Child = header };
        var headerLine = Ui.HLine();
        var body = new Grid { Children = { _list, _empty } };
        var notices = new Grid { RowDefinitions = RowDefinitions.Parse("Auto,Auto,*"), Children = { headerBand, headerLine, body } };
        Grid.SetRow(headerLine, 1);
        Grid.SetRow(body, 2);
        _noticeTable = notices;
        InitializeTables();
        var tabLine = Ui.HLine();
        var root = new Grid { RowDefinitions = RowDefinitions.Parse("Auto,Auto,*"), Children = { _tabs, tabLine, _content } };
        Grid.SetRow(tabLine, 1);
        Grid.SetRow(_content, 2);
        AutomationProperties.SetAutomationId(root, "Monitor_Page");
        Root = new Border { Child = root };
        AutomationProperties.SetAutomationId(Root, "Page_Monitor");
    }

    public Control Root { get; }

    public int NoticeCount => _list.Items.Count;

    public void Update(IReadOnlyList<EngineNotice> notices, IReadOnlyList<DriveSnapshot> drives, bool idle)
    {
        _drives = drives;
        _idle = idle;
        UpdateTables();
        string title = _owner.T("ui.monitor.tab.notices", _owner.U("Notices", "알림"));
        _timeHeader.Text = _owner.T("ui.monitor.column.time", _owner.U("Time", "시간"));
        _driveHeader.Text = _owner.T("ui.monitor.column.drive", _owner.U("Drive", "드라이브"));
        _textHeader.Text = _owner.U("Notice", "알림 내용");
        AutomationProperties.SetName(_list, title);
        _empty.Text = _owner.T("ui.monitor.notices.empty", _owner.U("No recent notices.", "최근 알림이 없습니다."));
        _empty.IsVisible = notices.Count == 0;
        _list.IsVisible = notices.Count > 0;
        string language = _owner.Localizer.Culture.Name;
        if (ReferenceEquals(_shown, notices) && _noticeLanguage == language) return;
        _shown = notices;
        _noticeLanguage = language;
        _list.Items.Clear();
        foreach (EngineNotice notice in notices.Where(item => _owner.IsDemo || item.Presentation != NoticePresentation.Silent)
                     .OrderByDescending(item => item.TimestampUtc))
            _list.Items.Add(Row(notice));
        _empty.IsVisible = _list.Items.Count == 0;
        _list.IsVisible = _list.Items.Count > 0;
    }

    private string? _noticeLanguage;

    private static ColumnDefinitions Columns() =>
    [
        new ColumnDefinition(new GridLength(TimeWidth)),
        new ColumnDefinition(new GridLength(DriveWidth)),
        new ColumnDefinition(new GridLength(1, GridUnitType.Star)) { MinWidth = 160 },
    ];

    private ListBoxItem Row(EngineNotice notice)
    {
        ILocalizer text = _owner.Localizer;
        (StatusTone tone, string severity) = notice.Severity switch
        {
            NotificationSeverity.Error => (StatusTone.Danger, _owner.T("ui.dialog.error.title", _owner.U("Error", "오류"))),
            NotificationSeverity.Warning => (StatusTone.Warning, _owner.T("ui.dialog.warning.title", _owner.U("Warning", "경고"))),
            _ => (StatusTone.Info, _owner.T("ui.dialog.information.title", _owner.U("Information", "알림"))),
        };
        string title = text.GetTitle(notice);
        string body = text.GetText(notice);
        string time = notice.TimestampUtc.ToLocalTime().ToString("g", text.Culture);
        string drive = notice.Arguments.TryGetValue("drive.name", out string? name) ? name : string.Empty;

        var timeText = Ui.Text(time, "secondary", wrap: false);
        var driveText = Ui.Text(drive, null, wrap: false);
        ToolTip.SetTip(driveText, drive.Length > 0 ? drive : null);
        var mark = new StatusMark(12) { Tone = tone, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) };
        // The severity is the mark's shape on screen, its tool-tip, and the first word of the row's accessible name.
        mark.Background = Brushes.Transparent;
        ToolTip.SetTip(mark, severity);
        string messageText = string.Equals(body, title, StringComparison.Ordinal) ? body : $"{title}. {body}";
        var message = Ui.Text(messageText);
        var textCell = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("Auto,*"), ColumnSpacing = 6, Children = { mark, message } };
        Grid.SetColumn(message, 1);
        foreach (Control cell in new Control[] { timeText, driveText, textCell })
        {
            cell.Margin = new Thickness(10, 7);
            cell.VerticalAlignment = VerticalAlignment.Top;
        }
        var grid = new Grid { ColumnDefinitions = Columns(), MinHeight = 32, Children = { timeText, driveText, textCell } };
        Grid.SetColumn(driveText, 1);
        Grid.SetColumn(textCell, 2);
        var item = new ListBoxItem { Content = grid };
        AutomationProperties.SetAutomationId(item, "Monitor_Notice_" + notice.Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture));
        AutomationProperties.SetName(item, $"{severity}: {messageText} {drive} {time}".Trim());
        return item;
    }
}
