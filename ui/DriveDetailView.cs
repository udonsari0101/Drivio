using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Drivio.Core.Drives;

namespace Drivio.Desktop;

/// <summary>
/// The details of one drive (docs/UI.md "Drives", Details): name, "storage · account", the status line, the error
/// text with its actions, the main buttons, text links, and below a line the property list (Mount point, Address,
/// Account, Used with a 4 DIP bar, Options) with a 112 DIP label column. Copy is the context menu of a value (as in the
/// Windows client), not an extra column. Built once and updated in place, so focus survives the refresh ticks. The
/// automation ids are the Windows client's (DriveDetail_*).
/// </summary>
internal sealed class DriveDetailView
{
    private readonly MainWindow _owner;
    private readonly TextBlock _name = Ui.Text(string.Empty, "title");
    private readonly StorageIconBadge _storageIcon = new(20);
    private readonly TextBlock _subtitle = Ui.Text(string.Empty, "caption");
    private readonly StatusMark _mark = new(12);
    private readonly TextBlock _state = Ui.Text(string.Empty);
    private readonly Grid _statusLine;
    private readonly SelectableTextBlock _error = new WrappingSelectableText { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _errorActions = new() { Orientation = Orientation.Horizontal, Spacing = 16 };
    private readonly Button _retry;
    private readonly Button _errorEdit;
    private readonly Button _toggle;
    private readonly Button _open;
    private readonly Button _edit;
    private readonly Button _remove;
    private readonly Grid _properties = new() { ColumnDefinitions = ColumnDefinitions.Parse("112,*"), ColumnSpacing = 10 };
    private readonly Property _mountPoint;
    private readonly Property _address;
    private readonly Property _account;
    private readonly Property _used;
    private readonly Property _options;
    private readonly TextBlock _usedText = Ui.Text(string.Empty);
    private readonly Border _meter = new() { Classes = { "meter" }, Margin = new Thickness(0, 6, 0, 0) };
    private readonly Border _meterFill = new() { Classes = { "meter-fill" } };
    private DriveSnapshot? _drive;
    private double _fraction;

    public DriveDetailView(MainWindow owner)
    {
        _owner = owner;
        AutomationProperties.SetAutomationId(_name, "DriveDetail_Name");
        AutomationProperties.SetHeadingLevel(_name, 2);
        _name.Margin = new Thickness(0, 0, 0, 2);

        AutomationProperties.SetAutomationId(_subtitle, "DriveDetail_Subtitle");
        _mark.Margin = new Thickness(0, 0, 6, 0);
        _statusLine = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("Auto,*"), Margin = new Thickness(0, 12, 0, 0), Children = { _mark, _state } };
        Grid.SetColumn(_state, 1);
        AutomationProperties.SetAutomationId(_state, "DriveDetail_Status");
        AutomationProperties.SetLiveSetting(_state, AutomationLiveSetting.Polite);
        _error.Margin = new Thickness(0, 4, 0, 0);
        AutomationProperties.SetAutomationId(_error, "DriveDetail_Error");

        _retry = Ui.Button("DriveDetail_Error_Retry", string.Empty, "link");
        _errorEdit = Ui.Button("DriveDetail_Error_Edit", string.Empty, "link");
        _retry.Click += (_, _) => { if (_drive is { } drive) _ = _owner.ToggleDriveAsync(drive); };
        _errorEdit.Click += (_, _) => { if (_drive is { } drive) _ = _owner.EditDriveAsync(drive.Definition); };
        _errorActions.Children.Add(_retry);
        _errorActions.Children.Add(_errorEdit);
        _errorActions.Margin = new Thickness(0, 6, 0, 0);

        _toggle = Ui.Button("DriveDetail_Toggle", string.Empty);
        _open = Ui.Button("DriveDetail_Open", string.Empty);
        _edit = Ui.Button("DriveDetail_Edit", string.Empty, "link");
        _remove = Ui.Button("DriveDetail_Remove", string.Empty, "link danger");
        foreach (Button button in new[] { _toggle, _open, _edit, _remove }) ToolTip.SetShowOnDisabled(button, true);
        _toggle.Click += (_, _) => { if (_drive is { } drive) _ = _owner.ToggleDriveAsync(drive); };
        _open.Click += (_, _) => { if (_drive is { } drive) _ = _owner.OpenDriveAsync(drive); };
        _edit.Click += (_, _) => { if (_drive is { } drive) _ = _owner.EditDriveAsync(drive.Definition); };
        _remove.Click += (_, _) => { if (_drive is { } drive) _ = _owner.RemoveDriveAsync(drive); };

        _mountPoint = new Property(owner, _properties, 0, "DriveDetail_MountPoint", "DriveDetail_CopyMountPoint", mono: true);
        _address = new Property(owner, _properties, 1, "DriveDetail_Address", "DriveDetail_CopyAddress");
        _account = new Property(owner, _properties, 2, "DriveDetail_Account", null);
        _used = new Property(owner, _properties, 3, "DriveDetail_Used", null, content: new StackPanel { Children = { _usedText, _meter } }, named: _usedText);
        _options = new Property(owner, _properties, 4, "DriveDetail_Options", null);
        AutomationProperties.SetAutomationId(_meter, "DriveDetail_UsedBar");
        _meter.Child = _meterFill;
        _meter.SizeChanged += (_, _) => UpdateMeterWidth();

        var buttons = new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Margin = new Thickness(0, 12, 0, 0), Children = { _toggle, _open } };
        var links = new StackPanel { Spacing = 6, Margin = new Thickness(0, 10, 0, 0), Children = { _edit, _remove } };
        var title = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("Auto,*"), ColumnSpacing = 8, Children = { _storageIcon, _name } };
        Grid.SetColumn(_name, 1);
        Root = new StackPanel
        {
            Children =
            {
                title,
                _subtitle,
                _statusLine,
                _error,
                _errorActions,
                buttons,
                links,
                new Border { Classes = { "hline" }, Margin = new Thickness(0, 16, 0, 14) },
                _properties,
            },
        };
    }

    /// <summary>The panel content (without scrolling; the host scrolls).</summary>
    public StackPanel Root { get; }

    public void Update(DriveSnapshot drive, bool idle)
    {
        _drive = drive;
        DriveDefinition definition = drive.Definition;
        DriveStatus status = drive.Status;
        DriveState state = status.State;

        _name.Text = definition.Name;
        _storageIcon.Update(definition.StorageKey, definition.Advanced.Icon);
        string storage = DriveFacts.ProviderName(definition.StorageKey);
        string account = DriveFacts.Account(definition, status);
        _subtitle.Text = account.Length > 0 ? $"{storage} · {account}" : storage;

        // Status line: mark and state (or the stage of a busy drive); the error text under it for a failed drive.
        _mark.Tone = DriveFacts.Tone(state);
        bool failed = state is DriveState.Error or DriveState.SignInRequired;
        _state.Text = failed ? DriveFacts.StateWord(_owner, status) : DriveFacts.StatusText(_owner, status);
        Ui.SetTone(_state, state == DriveState.Connected ? null : DriveFacts.TextTone(state));
        string? error = failed ? DriveFacts.StatusLine(_owner, status) : null;
        _error.Text = error;
        _error.IsVisible = !string.IsNullOrEmpty(error);

        // Actions: the same rules and engine calls as before the redesign (connected: open and disconnect; idle
        // states: connect or sign in, edit, remove; busy states: none). Edit also opens a connected drive, read-only.
        // The demo keeps them enabled and answers each with a status line (MainWindow.ShowDemoMessage).
        bool connected = state == DriveState.Connected;
        bool stable = DriveFacts.IsStable(state);
        Ui.SetButton(_toggle, _owner.ToggleLabel(state));
        _toggle.IsVisible = connected || stable;
        _toggle.IsEnabled = idle;
        Ui.SetButton(_open, _owner.OpenLabel());
        _open.IsEnabled = idle && connected;
        ToolTip.SetTip(_open, connected ? null : _owner.T("ui.drives.row.open.disabled.tooltip", _owner.U("Connect the drive to open it.", "드라이브를 연결해야 열 수 있습니다.")));

        // The failure's own suggested actions (EngineError.GetSuggestedActions), as the WPF details panel offers them:
        // Retry and Edit… only where the error suggests them, so Edit… is not repeated under a network failure.
        ErrorActions suggested = state == DriveState.Error ? status.Error?.GetSuggestedActions() ?? ErrorActions.Retry : ErrorActions.None;
        _retry.IsVisible = (suggested & (ErrorActions.Retry | ErrorActions.SignIn)) != 0;
        _errorEdit.IsVisible = (suggested & ErrorActions.EditDrive) != 0;
        _errorActions.IsVisible = _retry.IsVisible || _errorEdit.IsVisible;
        Ui.SetButton(_retry, _owner.T("ui.common.retry", _owner.U("Retry", "다시 시도")));
        _retry.IsEnabled = idle;
        Ui.SetButton(_errorEdit, _owner.T(DriveStringKeys.Commands.Edit, _owner.U("Edit", "편집")) + "…");
        _errorEdit.IsEnabled = idle;

        Ui.SetButton(_edit, _owner.T(DriveStringKeys.Commands.Edit, _owner.U("Edit", "편집")) + "…");
        bool editable = DriveFacts.CanEdit(state);
        _edit.IsEnabled = idle && editable;
        ToolTip.SetTip(_edit, editable ? null : _owner.U("Wait until the drive has finished connecting or disconnecting.",
            "드라이브 연결이나 연결 해제가 끝날 때까지 기다리십시오."));
        Ui.SetButton(_remove, _owner.T(DriveStringKeys.Commands.Remove, _owner.U("Remove", "삭제")) + "…");
        _remove.IsEnabled = idle && stable;
        ToolTip.SetTip(_remove, stable ? null : _owner.T("ui.drives.row.remove.disabled.tooltip", _owner.U("Disconnect the drive before you remove it.", "삭제하려면 먼저 드라이브 연결을 해제하십시오.")));

        // Property list.
        _mountPoint.Update(_owner.T("ui.drives.detail.mount.point", _owner.U("Mount point", "마운트 위치")), DriveFacts.MountPoint(_owner, drive));
        _address.Update(_owner.T("ui.drives.detail.remote", _owner.U("Address", "주소")), DriveFacts.RemoteLocation(definition, status));
        _account.Update(_owner.T("ui.drives.detail.account", _owner.U("Account", "계정")), account);
        (double? fraction, string brief, string sentence) = DriveFacts.Capacity(_owner, definition, status);
        string used = connected ? (brief.Length > 0 ? brief : sentence) : string.Empty;
        // The bar turns amber at 80 % and red at 95 %; colour is not the only sign: from 80 % the line also gives the
        // percentage ("862 GB of 1 TB (84 %)"), and so does its accessible name.
        if (connected && brief.Length > 0 && fraction is { } full && full >= DriveFacts.WarningFraction)
            used = $"{brief} ({(Math.Floor(full * 100) / 100).ToString("P0", _owner.Localizer.Culture)})";
        _usedText.Text = used;
        ToolTip.SetTip(_usedText, sentence);
        AutomationProperties.SetHelpText(_usedText, connected ? sentence : null);
        _used.Update(_owner.T("ui.drives.detail.usage", _owner.U("Used", "사용량")), used);
        _meter.IsVisible = connected && fraction is not null;
        _fraction = fraction ?? 0;
        _meterFill.Classes.Set("warning", _fraction >= DriveFacts.WarningFraction && _fraction < DriveFacts.DangerFraction);
        _meterFill.Classes.Set("danger", _fraction >= DriveFacts.DangerFraction);
        AutomationProperties.SetName(_meter, sentence);
        UpdateMeterWidth();
        _options.Update(_owner.T("ui.drives.detail.options", _owner.U("Options", "옵션")), DriveFacts.OptionsSentence(_owner, definition, status));
    }

    private void UpdateMeterWidth() => _meterFill.Width = Math.Max(0, _meter.Bounds.Width * _fraction);

    /// <summary>
    /// One row of the property list: label and wrapping value. Where copying helps, the value's context menu (right
    /// click, Shift+F10 or the menu key) has Copy: the selected part, or the whole value, and only such a value is a
    /// tab stop (the others stay selectable with the pointer). The value carries its label for assistive technology
    /// ("Mount point: R:\"), so a focused value is announced with what it is; the label itself is left out of the tree.
    /// </summary>
    private sealed class Property
    {
        private readonly MainWindow _owner;
        private readonly TextBlock _label = Ui.Text(string.Empty, "caption");
        private readonly SelectableTextBlock? _value;
        private readonly TextBlock? _named;
        private readonly Control _content;
        private readonly MenuItem? _copy;
        private string _text = string.Empty;

        /// <param name="valueId">The automation id of the value (the Windows client's DriveDetail_* id).</param>
        /// <param name="named">The text block that is the value when <paramref name="content"/> is given.</param>
        public Property(MainWindow owner, Grid grid, int row, string valueId, string? copyId, bool mono = false, Control? content = null,
            TextBlock? named = null)
        {
            _owner = owner;
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            if (content is null)
            {
                _value = new WrappingSelectableText { TextWrapping = TextWrapping.Wrap };
                if (mono) _value.Classes.Add("mono");
                if (copyId is null) KeyboardNavigation.SetIsTabStop(_value, false);
                content = _value;
                named = _value;
            }
            _named = named;
            AutomationProperties.SetAutomationId(named ?? content, valueId);
            AutomationProperties.SetAccessibilityView(_label, AccessibilityView.Raw);
            _content = content;
            // Row gaps as margins, so a hidden row (Used while not connected) leaves no gap.
            _label.Margin = new Thickness(0, 1, 0, 9);
            content.Margin = new Thickness(0, 0, 0, 9);
            grid.Children.Add(_label);
            grid.Children.Add(content);
            Grid.SetRow(_label, row);
            Grid.SetRow(content, row);
            Grid.SetColumn(content, 1);
            if (copyId is not null && _value is not null)
            {
                _copy = new MenuItem();
                AutomationProperties.SetAutomationId(_copy, copyId);
                _copy.Click += async (_, _) => await CopyAsync();
                _value.ContextFlyout = new MenuFlyout { Items = { _copy } };
            }
        }

        public void Update(string label, string value)
        {
            _label.Text = label;
            _text = value;
            if (_value is not null) _value.Text = value;
            if (_named is not null) AutomationProperties.SetName(_named, value.Length > 0 ? $"{label}: {value}" : label);
            bool visible = !string.IsNullOrWhiteSpace(value);
            _label.IsVisible = _content.IsVisible = visible;
            if (_copy is not null)
            {
                string copy = _owner.T("ui.drives.detail.copy", _owner.U("Copy", "복사"));
                if (!Equals(_copy.Header, copy)) _copy.Header = copy;
                AutomationProperties.SetName(_copy, copy + ": " + label);
            }
        }

        private async Task CopyAsync()
        {
            if (_value is null || TopLevel.GetTopLevel(_value)?.Clipboard is not { } clipboard) return;
            string text = WordWrap.Strip(string.IsNullOrEmpty(_value.SelectedText) ? _text : _value.SelectedText);
            if (text.Length == 0) return;
            try
            {
                await clipboard.SetTextAsync(text);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                return;
            }
            _owner.ShowStatus(_owner.T("ui.drives.detail.copied", _owner.U("Copied", "복사됨")));
        }
    }
}
