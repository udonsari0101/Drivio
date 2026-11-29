using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Ui;

namespace Drivio.Desktop;

/// <summary>
/// The Drives page (docs/UI.md "Drives"): command bar (Add drive…, status filter, search), the drive table with
/// sortable columns, and the details panel on the trailing side. Rows are kept per drive id and updated in place on
/// every refresh, so selection, focus and scroll position survive the 150 ms refresh ticks. Below 860 DIP the details
/// panel is hidden and Alt+Enter (or the row menu's Details) shows it in place of the table.
/// </summary>
internal sealed class DrivesView
{
    private const double NameMin = 140;
    /// <summary>Wide enough for a folder name ("Shared asse…"); the full path is the cell's tool-tip.</summary>
    private const double DriveWidth = 96;
    private const double StorageWidth = 120;
    private const double StatusWidth = 168;
    private const double UsedWidth = 132;

    private readonly MainWindow _owner;
    private readonly Grid _root = new() { RowDefinitions = RowDefinitions.Parse("44,Auto,*") };
    private readonly Button _add;
    private readonly ComboBox _filter = new() { Width = 150 };
    private readonly ComboBoxItem[] _filterItems = new ComboBoxItem[4];
    private readonly TextBox _search = new() { Classes = { "search" }, Width = 220 };
    private readonly Grid _body = new() { ColumnDefinitions = new ColumnDefinitions("*,Auto,320") };
    private readonly Grid _table = new() { RowDefinitions = RowDefinitions.Parse("28,Auto,*") };
    private readonly Grid _header = new();
    private readonly List<(DriveSortColumn Column, Button Button, TextBlock Label, Glyph Arrow)> _headerCells = [];
    private readonly TextBlock _usedHeader = new() { Classes = { "column" } };
    private readonly ListBox _list = new() { Classes = { "table" }, SelectionMode = SelectionMode.Multiple };
    private readonly StackPanel _emptyLine = new() { Spacing = 4, Margin = new Thickness(12, 12), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    private readonly TextBlock _emptyText = Ui.Text(string.Empty, "secondary");
    private readonly Button _emptyAdd;
    private readonly StackPanel _noMatch = new() { Spacing = 4, Margin = new Thickness(12, 12), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    private readonly TextBlock _noMatchText = Ui.Text(string.Empty, "secondary");
    private readonly Button _clearFilter;
    private readonly Border _detailsLine = Ui.VLine();
    private readonly Border _details = new() { Classes = { "pane" } };
    private readonly Button _back;
    private readonly ScrollViewer _detailScroll = new() { HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
    private readonly ContentControl _detailContent = new() { Margin = new Thickness(18, 16), HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly DriveDetailView _detail;
    private readonly StackPanel _bulk = new() { Spacing = 12 };
    private readonly TextBlock _bulkTitle = Ui.Text(string.Empty, "title");
    private readonly Button _bulkConnect;
    private readonly Button _bulkDisconnect;
    private readonly Button _bulkRemove;
    private readonly TextBlock _none = Ui.Text(string.Empty, "secondary");
    private readonly Dictionary<Guid, DriveRow> _rows = new();
    private IReadOnlyList<DriveSnapshot> _drives = [];
    private DriveFilter _activeFilter = DriveFilter.All;
    private DriveSortColumn _sort = DriveSortColumn.Manual;
    private bool _descending;
    private string _searchText = string.Empty;
    private bool _idle = true;
    private bool _compact;
    private bool _compactDetail;
    private bool _syncing;
    private bool _selectedOnce;

    public DrivesView(MainWindow owner)
    {
        _owner = owner;
        _detail = new DriveDetailView(owner);

        // Command bar: the screen's only filled button, then the filter and the search box on the trailing side.
        _add = new Button
        {
            Classes = { "primary" },
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children = { new Glyph("Plus", 14), new TextBlock { VerticalAlignment = VerticalAlignment.Center } },
            },
        };
        AutomationProperties.SetAutomationId(_add, "Nav_Add");
        _add.Click += (_, _) => _ = _owner.EditDriveAsync(null);

        AutomationProperties.SetAutomationId(_filter, "Drive_Filter");
        // The Windows client's ids (docs/UI-INVENTORY.md and its UI tests pin them).
        string[] filterIds = ["Drive_Filter_All", "Drive_Filter_Connected", "Drive_Filter_NotConnected", "Drive_Filter_NeedsAttention"];
        for (int i = 0; i < _filterItems.Length; i++)
        {
            _filterItems[i] = new ComboBoxItem { Tag = (DriveFilter)i };
            AutomationProperties.SetAutomationId(_filterItems[i], filterIds[i]);
            _filter.Items.Add(_filterItems[i]);
        }
        _filter.SelectedIndex = 0;
        _filter.SelectionChanged += (_, _) =>
        {
            if (_filter.SelectedItem is ComboBoxItem { Tag: DriveFilter filter } && filter != _activeFilter)
            {
                _activeFilter = filter;
                Refilter();
            }
        };

        AutomationProperties.SetAutomationId(_search, "Drive_Search");
        _search.InnerLeftContent = new Glyph("Magnify", 14) { Classes = { "secondary" }, Margin = new Thickness(6, 0, 2, 0) };
        _search.TextChanged += (_, _) =>
        {
            _searchText = _search.Text?.Trim() ?? string.Empty;
            Refilter();
        };

        var commands = new Grid
        {
            ColumnDefinitions = ColumnDefinitions.Parse("Auto,*,Auto,Auto"),
            ColumnSpacing = 8,
            Margin = new Thickness(12, 0),
        };
        _add.VerticalAlignment = _filter.VerticalAlignment = _search.VerticalAlignment = VerticalAlignment.Center;
        commands.Children.Add(_add);
        commands.Children.Add(_filter);
        commands.Children.Add(_search);
        Grid.SetColumn(_filter, 2);
        Grid.SetColumn(_search, 3);

        // Table: header cells sort the rows (Name, Drive, Storage, Status); Used does not sort.
        _header.ColumnDefinitions = NewColumns();
        AddHeader(DriveSortColumn.Name, "Drive_Column_Name", 0);
        AddHeader(DriveSortColumn.Drive, "Drive_Column_Drive", 1);
        AddHeader(DriveSortColumn.Storage, "Drive_Column_Storage", 2);
        AddHeader(DriveSortColumn.Status, "Drive_Column_Status", 3);
        _header.Children.Add(_usedHeader);
        Grid.SetColumn(_usedHeader, 4);
        var headerBand = new Border { Classes = { "chrome" }, Child = _header };

        AutomationProperties.SetAutomationId(_list, "Drive_List");
        // The rows are their own containers and are moved in place by search, filter and sort (SyncItems); a plain
        // StackPanel keeps every row realized, as the WPF list does (IsVirtualizing=False). Drive lists are short.
        _list.ItemsPanel = new Avalonia.Controls.Templates.FuncTemplate<Panel?>(() => new StackPanel());
        _list.SelectionChanged += (_, _) => { if (!_syncing) UpdateDetail(); };
        _list.AddHandler(InputElement.KeyDownEvent, HandleListKey, RoutingStrategies.Tunnel);

        _emptyAdd = Ui.Button("State_Empty_Add", string.Empty, "link");
        AutomationProperties.SetAutomationId(_emptyLine, "State_Empty");
        AutomationProperties.SetAutomationId(_emptyText, "State_Empty_Title");
        _emptyAdd.Click += (_, _) => _ = _owner.EditDriveAsync(null);
        _emptyLine.Children.Add(_emptyText);
        _emptyLine.Children.Add(_emptyAdd);
        _clearFilter = Ui.Button("Drive_ClearFilter", string.Empty, "link");
        AutomationProperties.SetAutomationId(_noMatch, "Drive_NoMatch");
        AutomationProperties.SetAutomationId(_noMatchText, "Drive_NoMatch_Text");
        _clearFilter.Click += (_, _) => ClearFilter();
        _noMatch.Children.Add(_noMatchText);
        _noMatch.Children.Add(_clearFilter);

        var listArea = new Grid { Children = { _list, _emptyLine, _noMatch } };
        _table.Children.Add(headerBand);
        var headerLine = Ui.HLine();
        _table.Children.Add(headerLine);
        _table.Children.Add(listArea);
        Grid.SetRow(headerLine, 1);
        Grid.SetRow(listArea, 2);

        // Details panel: pane tone, separated by a line; in the compact layout it replaces the table.
        _back = Ui.Button("DriveDetail_Back", string.Empty, "link");
        _back.Margin = new Thickness(18, 12, 18, 0);
        _back.IsVisible = false;
        _back.Click += (_, _) => CloseCompactDetail();
        _detailScroll.Content = _detailContent;
        var detailGrid = new Grid { RowDefinitions = RowDefinitions.Parse("Auto,*"), Children = { _back, _detailScroll } };
        Grid.SetRow(_detailScroll, 1);
        _details.Child = detailGrid;
        AutomationProperties.SetAutomationId(_details, "DriveDetail");

        _bulkConnect = Ui.Button("Drive_Selected_Connect", string.Empty);
        _bulkDisconnect = Ui.Button("Drive_Selected_Disconnect", string.Empty);
        _bulkRemove = Ui.Button("Drive_Selected_Remove", string.Empty, "link danger");
        _bulkConnect.Click += (_, _) => _ = _owner.ConnectDrivesAsync(SelectedDrives());
        _bulkDisconnect.Click += (_, _) => _ = _owner.DisconnectDrivesAsync(SelectedDrives());
        _bulkRemove.Click += (_, _) => _ = _owner.RemoveDrivesAsync(SelectedDrives());
        AutomationProperties.SetHeadingLevel(_bulkTitle, 2);
        AutomationProperties.SetAutomationId(_bulkTitle, "DriveDetail_SelectedCount");
        AutomationProperties.SetAutomationId(_none, "DriveDetail_None");
        _bulk.Children.Add(_bulkTitle);
        _bulk.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _bulkConnect, _bulkDisconnect } });
        _bulk.Children.Add(_bulkRemove);

        _body.Children.Add(_table);
        _body.Children.Add(_detailsLine);
        _body.Children.Add(_details);
        Grid.SetColumn(_detailsLine, 1);
        Grid.SetColumn(_details, 2);

        _root.Children.Add(commands);
        var commandLine = Ui.HLine();
        _root.Children.Add(commandLine);
        _root.Children.Add(_body);
        Grid.SetRow(commandLine, 1);
        Grid.SetRow(_body, 2);
    }

    public Control Root => _root;

    public bool IsCompactDetail => _compactDetail;

    /// <summary>The single selected drive, or null with none or several selected.</summary>
    public DriveSnapshot? SelectedDrive => SelectedIds() is [var id] ? _drives.FirstOrDefault(drive => drive.Definition.Id == id) : null;

    public int VisibleCount => _list.Items.Count;

    /// <summary>Rows that are in the list and also laid out in it (attached and measured), for the smoke run.</summary>
    public int RealizedCount => _list.Items.OfType<ListBoxItem>().Count(item => item.GetVisualParent() is not null && item.IsVisible && item.Bounds.Height > 0);

    public IReadOnlyList<Guid> VisibleOrder => _list.Items.OfType<ListBoxItem>().Select(item => item.Tag).OfType<Guid>().ToList();

    public bool SearchHasFocus => _search.IsFocused || _search.IsKeyboardFocusWithin;

    public string SearchText
    {
        get => _search.Text ?? string.Empty;
        set
        {
            _search.Text = value;
            _searchText = value.Trim();
            Refilter();
        }
    }

    public DriveFilter Filter
    {
        get => _activeFilter;
        set => _filter.SelectedIndex = (int)value;
    }

    public void FocusSearch()
    {
        _search.Focus(NavigationMethod.Tab);
        _search.SelectAll();
    }

    /// <summary>Esc in the search box: clears it. Returns false when there was nothing to clear.</summary>
    public bool ClearSearch()
    {
        if (string.IsNullOrEmpty(_search.Text)) return false;
        SearchText = string.Empty;
        return true;
    }

    public void Select(Guid id)
    {
        if (!_rows.TryGetValue(id, out DriveRow? row) || !_list.Items.Contains(row.Item)) return;
        _list.SelectedItems?.Clear();
        _list.SelectedItem = row.Item;
        _list.ScrollIntoView(row.Item);
    }

    public void SelectAll() => _list.SelectAll();

    public void FocusSelectedRow()
    {
        if (_list.SelectedItem is ListBoxItem item) item.Focus(NavigationMethod.Tab);
        else _list.Focus(NavigationMethod.Tab);
    }

    /// <summary>Header click: sort by the column, again to reverse, a third time to return to the engine's order.</summary>
    public void SortBy(DriveSortColumn column)
    {
        if (_sort != column)
        {
            _sort = column;
            _descending = false;
        }
        else if (!_descending) _descending = true;
        else
        {
            _sort = DriveSortColumn.Manual;
            _descending = false;
        }
        UpdateHeader();
        Refilter();
    }

    public void SetCompact(bool compact)
    {
        if (_compact == compact) return;
        _compact = compact;
        if (!compact) _compactDetail = false;
        ApplyLayout();
    }

    /// <summary>Alt+Enter or the row menu's Details in the compact layout: the details in place of the table.</summary>
    public void ShowCompactDetail()
    {
        if (!_compact || SelectedDrive is null) return;
        _compactDetail = true;
        ApplyLayout();
        Dispatcher.UIThread.Post(() => _back.Focus(NavigationMethod.Tab), DispatcherPriority.Background);
    }

    public bool CloseCompactDetail()
    {
        if (!_compactDetail) return false;
        _compactDetail = false;
        ApplyLayout();
        Dispatcher.UIThread.Post(FocusSelectedRow, DispatcherPriority.Background);
        return true;
    }

    private void ApplyLayout()
    {
        bool side = !_compact;
        _table.IsVisible = !_compactDetail;
        _details.IsVisible = side || _compactDetail;
        _detailsLine.IsVisible = side;
        _back.IsVisible = _compactDetail;
        Grid.SetColumn(_details, _compactDetail ? 0 : 2);
        Grid.SetColumnSpan(_details, _compactDetail ? 3 : 1);
        _body.ColumnDefinitions[2].Width = side ? new GridLength(320) : new GridLength(0);
        bool used = side;
        SetColumnWidths(_header.ColumnDefinitions, used);
        foreach (DriveRow row in _rows.Values) SetColumnWidths(row.ColumnDefs, used);
        _usedHeader.IsVisible = used;
        foreach (DriveRow row in _rows.Values) row.SetUsedVisible(used);
    }

    public void Update(IReadOnlyList<DriveSnapshot> drives, bool idle)
    {
        _drives = drives;
        _idle = idle;

        if (_add.Content is StackPanel { Children: [_, TextBlock addText] })
            addText.Text = _owner.T("ui.drives.add", _owner.U("Add drive", "드라이브 추가")) + "…";
        AutomationProperties.SetName(_add, _owner.T("ui.drives.add", _owner.U("Add drive", "드라이브 추가")));
        ToolTip.SetTip(_add, _owner.T("ui.titlebar.add.tooltip", _owner.U("Add a drive (Ctrl+N)", "드라이브 추가 (Ctrl+N)")));
        _add.IsEnabled = _owner.CanAddDrive;

        _search.PlaceholderText = _owner.T("ui.drives.search.placeholder", _owner.U("Search drives", "드라이브 검색"));
        AutomationProperties.SetName(_search, _search.PlaceholderText);
        AutomationProperties.SetName(_filter, _owner.T("ui.drives.filter.label", _owner.U("Show", "표시")));
        AutomationProperties.SetName(_list, _owner.T("ui.a11y.drive.list", _owner.U("Drives", "드라이브")));
        string[] filterLabels =
        [
            _owner.T("ui.monitor.filter.all.drives", _owner.U("All drives", "모든 드라이브")),
            _owner.T("ui.drives.filter.connected", _owner.U("Connected", "연결됨")),
            _owner.T("ui.drives.filter.disconnected", _owner.U("Not connected", "연결 안 됨")),
            _owner.T("ui.drives.filter.attention", _owner.U("Needs attention", "확인 필요")),
        ];
        for (int i = 0; i < _filterItems.Length; i++)
        {
            if (!Equals(_filterItems[i].Content, filterLabels[i])) _filterItems[i].Content = filterLabels[i];
            AutomationProperties.SetName(_filterItems[i], filterLabels[i]);
        }
        bool empty = drives.Count == 0;
        _filter.IsEnabled = _search.IsEnabled = !empty;

        UpdateHeader();
        _emptyText.Text = _owner.T("ui.shell.empty.title", _owner.U("No drives yet", "아직 드라이브가 없습니다")) + ".";
        Ui.SetButton(_emptyAdd, _owner.T("ui.drives.add", _owner.U("Add drive", "드라이브 추가")) + "…");
        _emptyAdd.IsEnabled = _owner.CanAddDrive;
        _noMatchText.Text = _owner.T("ui.drives.no.match", _owner.U("No drive matches.", "일치하는 드라이브가 없습니다."));
        Ui.SetButton(_clearFilter, _owner.T("ui.drives.clear.filter", _owner.U("Clear search and filter", "검색과 필터 지우기")));
        _none.Text = _owner.T("ui.drives.detail.none", _owner.U("Select a drive to see its details.", "드라이브를 선택하면 세부 정보가 표시됩니다."));
        // The logical "‹": the bidirectional algorithm mirrors it in a right-to-left layout.
        Ui.SetButton(_back, "‹ " + _owner.T("ui.nav.drives", _owner.U("Drives", "드라이브")));
        ToolTip.SetTip(_back, _owner.T("ui.common.back.tooltip", _owner.U("Back (Esc)", "뒤로 (Esc)")));

        var ids = new HashSet<Guid>();
        foreach (DriveSnapshot drive in drives)
        {
            Guid id = drive.Definition.Id;
            ids.Add(id);
            if (!_rows.TryGetValue(id, out DriveRow? row))
            {
                row = new DriveRow(this, drive);
                SetColumnWidths(row.ColumnDefs, !_compact);
                row.SetUsedVisible(!_compact);
                _rows.Add(id, row);
            }
            row.Update(drive);
        }
        foreach (Guid stale in _rows.Keys.Where(id => !ids.Contains(id)).ToList())
        {
            _list.Items.Remove(_rows[stale].Item);
            _rows.Remove(stale);
        }
        Refilter();
        if (!_selectedOnce && !_compact && _list.Items.Count > 0 && _list.SelectedItems?.Count == 0)
        {
            _selectedOnce = true;
            _list.SelectedIndex = 0;
        }
        else if (_list.Items.Count > 0) _selectedOnce = true;
        if (_compactDetail && SelectedDrive is null) CloseCompactDetail();
    }

    private void Refilter()
    {
        var matching = _drives
            .Where(drive => DriveFacts.Matches(_activeFilter, drive.Status.State) && DriveFacts.MatchesSearch(_owner, drive, _searchText))
            .ToList();
        var visible = DriveFacts.Sort(_owner, matching, _sort, _descending)
            .Select(drive => _rows[drive.Definition.Id].Item)
            .ToList();
        SyncItems(visible);
        _emptyLine.IsVisible = _drives.Count == 0;
        _noMatch.IsVisible = visible.Count == 0 && _drives.Count > 0;
        UpdateDetail();
    }

    /// <summary>Brings the list items into the wanted order without recreating them, keeping the selection by drive id.</summary>
    private void SyncItems(List<ListBoxItem> visible)
    {
        if (_list.Items.Count == visible.Count && _list.Items.Cast<object>().SequenceEqual(visible)) return;
        _syncing = true;
        try
        {
            HashSet<Guid> selected = SelectedIds().ToHashSet();
            var wanted = visible.ToHashSet();
            foreach (ListBoxItem item in _list.Items.Cast<ListBoxItem>().Where(item => !wanted.Contains(item)).ToList())
                _list.Items.Remove(item);
            for (int i = 0; i < visible.Count; i++)
            {
                if (i < _list.Items.Count && ReferenceEquals(_list.Items[i], visible[i])) continue;
                _list.Items.Remove(visible[i]);
                _list.Items.Insert(i, visible[i]);
            }
            foreach (ListBoxItem item in visible)
            {
                if (item.Tag is Guid id && selected.Contains(id) && _list.SelectedItems?.Contains(item) == false)
                    _list.SelectedItems.Add(item);
            }
        }
        finally
        {
            _syncing = false;
        }
    }

    private List<Guid> SelectedIds() =>
        _list.SelectedItems?.OfType<ListBoxItem>().Select(item => item.Tag).OfType<Guid>().ToList() ?? [];

    private List<DriveSnapshot> SelectedDrives()
    {
        HashSet<Guid> ids = SelectedIds().ToHashSet();
        return _drives.Where(drive => ids.Contains(drive.Definition.Id)).ToList();
    }

    private void UpdateDetail()
    {
        List<DriveSnapshot> selected = SelectedDrives();
        if (selected.Count == 1)
        {
            _detail.Update(selected[0], _idle);
            if (!ReferenceEquals(_detailContent.Content, _detail.Root)) _detailContent.Content = _detail.Root;
        }
        else if (selected.Count > 1)
        {
            _bulkTitle.Text = _owner.TF("ui.drives.selected.count", _owner.U("{0} drives selected", "드라이브 {0}개 선택됨"), selected.Count);
            Ui.SetButton(_bulkConnect, _owner.T(DriveStringKeys.Commands.Connect, _owner.U("Connect", "연결")));
            Ui.SetButton(_bulkDisconnect, _owner.T(DriveStringKeys.Commands.Disconnect, _owner.U("Disconnect", "연결 해제")));
            Ui.SetButton(_bulkRemove, _owner.T(DriveStringKeys.Commands.Remove, _owner.U("Remove", "삭제")) + "…");
            _bulkConnect.IsEnabled = _idle && selected.Any(drive => DriveFacts.IsStable(drive.Status.State));
            _bulkDisconnect.IsEnabled = _idle && selected.Any(drive => drive.Status.State == DriveState.Connected);
            _bulkRemove.IsEnabled = _idle && selected.Any(drive => DriveFacts.IsStable(drive.Status.State));
            if (!ReferenceEquals(_detailContent.Content, _bulk)) _detailContent.Content = _bulk;
        }
        else if (!ReferenceEquals(_detailContent.Content, _none))
        {
            _detailContent.Content = _none;
        }
        if (_compactDetail && selected.Count != 1) Dispatcher.UIThread.Post(() => CloseCompactDetail());
    }

    private void ClearFilter()
    {
        SearchText = string.Empty;
        _filter.SelectedIndex = 0;
        _search.Focus(NavigationMethod.Tab);
    }

    private static ColumnDefinitions NewColumns() =>
    [
        new ColumnDefinition(new GridLength(1, GridUnitType.Star)) { MinWidth = NameMin },
        new ColumnDefinition(new GridLength(DriveWidth)),
        new ColumnDefinition(new GridLength(StorageWidth)),
        new ColumnDefinition(new GridLength(StatusWidth)),
        new ColumnDefinition(new GridLength(UsedWidth)),
    ];

    private static void SetColumnWidths(ColumnDefinitions columns, bool used) =>
        columns[4].Width = new GridLength(used ? UsedWidth : 0);

    private void AddHeader(DriveSortColumn column, string id, int index)
    {
        var label = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var arrow = new Glyph("MenuUp", 14) { IsVisible = false, Margin = new Thickness(2, 0, 0, 0) };
        var button = new Button
        {
            Classes = { "column" },
            Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { label, arrow } },
        };
        AutomationProperties.SetAutomationId(button, id);
        button.Click += (_, _) => SortBy(column);
        _header.Children.Add(button);
        Grid.SetColumn(button, index);
        _headerCells.Add((column, button, label, arrow));
    }

    private void UpdateHeader()
    {
        foreach ((DriveSortColumn column, Button button, TextBlock label, Glyph arrow) in _headerCells)
        {
            label.Text = column switch
            {
                DriveSortColumn.Name => _owner.T("settings.sort.field.name", _owner.U("Name", "이름")),
                DriveSortColumn.Drive => _owner.T("group.mount", _owner.U("Drive", "드라이브")),
                DriveSortColumn.Storage => _owner.T("ui.driveform.step.storage", _owner.U("Storage", "저장소")),
                _ => _owner.T("ui.items.revisions.column.state", _owner.U("Status", "상태")),
            };
            bool sorted = _sort == column;
            arrow.IsVisible = sorted;
            arrow.Icon = _descending ? "MenuDown" : "MenuUp";
            string state = !sorted ? string.Empty
                : _descending ? ", " + _owner.T("settings.sort.direction.descending", _owner.U("descending", "내림차순"))
                : ", " + _owner.T("settings.sort.direction.ascending", _owner.U("ascending", "오름차순"));
            AutomationProperties.SetName(button, label.Text + state);
        }
        _usedHeader.Text = _owner.T("ui.drives.detail.usage", _owner.U("Used", "사용량"));
    }

    private void HandleListKey(object? sender, KeyEventArgs args)
    {
        if (_list.SelectedItem is not ListBoxItem { Tag: Guid id } || _drives.FirstOrDefault(drive => drive.Definition.Id == id) is not { } drive)
            return;
        bool several = (_list.SelectedItems?.Count ?? 0) > 1;
        switch (args.Key)
        {
            case Key.Enter when args.KeyModifiers == KeyModifiers.Alt:
                args.Handled = true;
                if (_compact) ShowCompactDetail();
                break;
            case Key.Enter when args.KeyModifiers == KeyModifiers.None && !several:
                args.Handled = true;
                _ = _owner.DefaultActionAsync(drive);
                break;
            case Key.F2 when args.KeyModifiers == KeyModifiers.None && !several:
                args.Handled = true;
                if (DriveFacts.CanEdit(drive.Status.State)) _ = _owner.EditDriveAsync(drive.Definition);
                break;
            case Key.Delete when args.KeyModifiers == KeyModifiers.None:
                args.Handled = true;
                if (several) _ = _owner.RemoveDrivesAsync(SelectedDrives());
                else _ = _owner.RemoveDriveAsync(drive);
                break;
            case Key.Apps:
            case Key.F10 when args.KeyModifiers == KeyModifiers.Shift:
                args.Handled = true;
                if (_rows.TryGetValue(id, out DriveRow? row)) row.OpenMenu();
                break;
        }
    }

    /// <summary>
    /// One table row: glyph and name, drive (a letter in the monospace face, or the folder's name in the text face,
    /// trimmed at the end, with the full path as tool-tip), storage, state mark and text, used space.
    /// </summary>
    private sealed class DriveRow
    {
        private readonly DrivesView _view;
        private readonly Glyph _glyph = new("CloudOutline", 16) { Classes = { "secondary" } };
        private readonly TextBlock _name = Ui.Text(string.Empty, null, wrap: false);
        private readonly TextBlock _drive = Ui.Text(string.Empty, "mono", wrap: false);
        private readonly TextBlock _storage = Ui.Text(string.Empty, null, wrap: false);
        private readonly StatusMark _mark = new(12);
        private readonly TextBlock _state = Ui.Text(string.Empty, null, wrap: false);
        private readonly TextBlock _used = Ui.Text(string.Empty, null, wrap: false);
        private DriveSnapshot _drive0;

        public DriveRow(DrivesView view, DriveSnapshot drive)
        {
            _view = view;
            _drive0 = drive;
            string prefix = "Drive_" + drive.Definition.Id.ToString("N", CultureInfo.InvariantCulture);
            var grid = new Grid { ColumnDefinitions = NewColumns(), Height = 32, Background = Brushes.Transparent };
            ColumnDefs = grid.ColumnDefinitions;
            var name = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("Auto,*"), ColumnSpacing = 8, Margin = new Thickness(10, 0), Children = { _glyph, _name } };
            Grid.SetColumn(_name, 1);
            _mark.Margin = new Thickness(0, 0, 6, 0);
            var state = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("Auto,*"), Margin = new Thickness(10, 0), Children = { _mark, _state } };
            Grid.SetColumn(_state, 1);
            foreach (TextBlock cell in new[] { _name, _drive, _storage, _state, _used }) cell.VerticalAlignment = VerticalAlignment.Center;
            _drive.Margin = _storage.Margin = _used.Margin = new Thickness(10, 0);
            grid.Children.Add(name);
            grid.Children.Add(_drive);
            grid.Children.Add(_storage);
            grid.Children.Add(state);
            grid.Children.Add(_used);
            Grid.SetColumn(_drive, 1);
            Grid.SetColumn(_storage, 2);
            Grid.SetColumn(state, 3);
            Grid.SetColumn(_used, 4);

            Item = new ListBoxItem { Tag = drive.Definition.Id, Content = grid, ContextMenu = new ContextMenu() };
            AutomationProperties.SetAutomationId(Item, prefix);
            // The row menu and its entries carry the Windows client's ids (Drive_Menu_*); the row says which drive.
            AutomationProperties.SetAutomationId(Item.ContextMenu, "Drive_Menu");
            Item.ContextMenu.Opening += (_, _) => FillMenu();
            Item.DoubleTapped += (_, args) =>
            {
                args.Handled = true;
                _ = _view._owner.OpenDriveRowAsync(_drive0);
            };
        }

        public ListBoxItem Item { get; }

        public ColumnDefinitions ColumnDefs { get; }

        public void SetUsedVisible(bool visible) => _used.IsVisible = visible;

        public void Update(DriveSnapshot drive)
        {
            _drive0 = drive;
            MainWindow owner = _view._owner;
            DriveState state = drive.Status.State;
            _glyph.Icon = DriveFacts.StorageGlyph(drive.Definition.StorageKey);
            _name.Text = drive.Definition.Name;
            ToolTip.SetTip(_name, drive.Definition.Name);
            _drive.Text = DriveFacts.DriveColumn(owner, drive);
            _drive.Classes.Set("mono", !DriveFacts.IsFolderMount(drive));
            string mount = DriveFacts.MountPoint(owner, drive);
            ToolTip.SetTip(_drive, mount);
            string storage = DriveFacts.ProviderName(drive.Definition.StorageKey);
            _storage.Text = storage;
            _mark.Tone = DriveFacts.Tone(state);
            _state.Text = DriveFacts.StatusText(owner, drive.Status);
            ToolTip.SetTip(_state, DriveFacts.StatusLine(owner, drive.Status) is { Length: > 0 } line && line != _state.Text ? line : _state.Text);
            Ui.SetTone(_state, DriveFacts.TextTone(state));
            (_, string used, string sentence) = DriveFacts.Capacity(owner, drive.Definition, drive.Status);
            bool showUsed = state == DriveState.Connected && used.Length > 0;
            _used.Text = showUsed ? used : "—";
            Ui.SetTone(_used, showUsed ? null : StatusTone.Neutral);
            ToolTip.SetTip(_used, showUsed ? sentence : null);
            AutomationProperties.SetName(Item, string.Join(", ", new[] { drive.Definition.Name, mount, storage, _state.Text, showUsed ? used : null }
                .Where(part => !string.IsNullOrEmpty(part))));
        }

        public void OpenMenu()
        {
            if (Item.ContextMenu is { } menu)
            {
                FillMenu();
                menu.Open(Item);
            }
        }

        private void FillMenu()
        {
            if (Item.ContextMenu is not { } menu) return;
            MainWindow owner = _view._owner;
            DriveState state = _drive0.Status.State;
            bool connected = state == DriveState.Connected;
            bool stable = DriveFacts.IsStable(state);
            bool live = _view._idle;
            const string prefix = "Drive_Menu_";
            menu.Items.Clear();
            menu.Items.Add(Entry(prefix + "Toggle", owner.ToggleLabel(state), live && (connected || stable), () => owner.ToggleDriveAsync(_drive0)));
            menu.Items.Add(Entry(prefix + "Open", owner.OpenLabel(), live && connected, () => owner.OpenDriveAsync(_drive0)));
            menu.Items.Add(Entry(prefix + "Edit", owner.T(DriveStringKeys.Commands.Edit, owner.U("Edit", "편집")) + "…",
                live && DriveFacts.CanEdit(state), () => owner.EditDriveAsync(_drive0.Definition), "F2"));
            menu.Items.Add(Entry(prefix + "SpeedTest", DriveSpeedTestModel.Title(owner.Localizer) + "…",
                live && owner.Engine is not null && DriveSpeedTestRequest.CanRun(_drive0),
                () => DriveSpeedTestDialog.ShowAsync(owner, _drive0)));
            if (_view._compact)
            {
                menu.Items.Add(Entry(prefix + "Details", owner.T("ui.common.details", owner.U("Details", "세부 정보")), true, () =>
                {
                    _view.Select(_drive0.Definition.Id);
                    _view.ShowCompactDetail();
                    return Task.CompletedTask;
                }, "Alt+Enter"));
            }
            menu.Items.Add(new Separator());
            menu.Items.Add(Entry(prefix + "Remove", owner.T(DriveStringKeys.Commands.Remove, owner.U("Remove", "삭제")) + "…",
                live && stable, () => owner.RemoveDriveAsync(_drive0), "Delete"));
        }

        private static MenuItem Entry(string id, string header, bool enabled, Func<Task> execute, string? gesture = null)
        {
            var item = new MenuItem { Header = header, IsEnabled = enabled, InputGesture = gesture is null ? null : KeyGesture.Parse(gesture) };
            AutomationProperties.SetAutomationId(item, id);
            item.Click += (_, _) => _ = execute();
            return item;
        }
    }
}
