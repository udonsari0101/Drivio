using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Providers;
using ProviderKeys = Drivio.Core.Providers.FieldKeys;

namespace Drivio.Desktop;

internal sealed partial class DriveEditorPage
{
    private readonly ContentControl _folderHost = new() { IsVisible = false };
    private Grid _wizard = null!;
    private RemoteFolderPicker? _folderPicker;
    private Control? _pickerReturnFocus;
    private bool _folderSignedIn;
    private readonly Dictionary<string, string> _learnedSettings = new(StringComparer.Ordinal);
    private readonly TextBlock _addressText = Ui.Text(string.Empty, "mono");
    private readonly StackPanel _addressPreview = new() { Spacing = 4, IsVisible = false };
    private readonly TextBlock _sharedItemsWarning = Ui.Text(string.Empty, "caption");
    private Button _openAddress = null!;
    private Uri? _addressUri;

    internal string? AddressPreviewForTest => _addressPreview.IsVisible ? _addressText.Text : null;

    internal async Task<bool> OpenRemoteFolderForTestAsync(string key)
    {
        if (_engine is not null || !_fields.TryGetValue(key, out FieldInput? field)
            || field.Control is not RemoteFolderInput input || !field.Saves) return false;
        await OpenFolderPickerAsync(field.Field, input, input);
        return _folderPicker is not null;
    }

    internal bool SelectFirstRemoteFolderForTest() => _folderPicker?.AcceptFirstForTest() == true && _folderPicker is null;

    private Control BuildAddressPreview()
    {
        _addressText.FlowDirection = FlowDirection.LeftToRight;
        AutomationProperties.SetAutomationId(_addressText, "DriveForm_AddressPreview");
        _openAddress = Ui.Button("DriveForm_AddressOpen", _owner.T("ui.common.open", _owner.U("Open", "열기")), "link");
        _openAddress.HorizontalAlignment = HorizontalAlignment.Left;
        ToolTip.SetTip(_openAddress, _owner.T("ui.driveform.address.open.tooltip",
            _owner.U("Open this address in the browser", "브라우저에서 이 주소 열기")));
        _openAddress.Click += async (_, _) =>
        {
            if (UsesIsolatedTunnel || _addressUri is not { } address) return;
            if (!await LaunchWebAsync(_owner, address))
                ShowStatus(_owner.U("The browser could not open the address.", "브라우저에서 주소를 열지 못했습니다."), StatusTone.Danger);
        };
        _addressPreview.Children.Add(Ui.Text(_owner.T("ui.driveform.address.preview",
            _owner.U("Address preview", "주소 미리보기")), "caption"));
        _addressPreview.Children.Add(_addressText);
        _addressPreview.Children.Add(_openAddress);
        return _addressPreview;
    }

    private void UpdateAddressPreview(IReadOnlyDictionary<string, string> values)
    {
        _addressUri = null;
        _addressPreview.IsVisible = false;
        if (_descriptor is not { ShowsAddressPreview: true } descriptor
            || !values.TryGetValue(ProviderKeys.Host, out string? rawHost)) return;
        string host = rawHost.Trim();
        if (host.Length == 0 || host.StartsWith('.') || host.Any(c => char.IsWhiteSpace(c) || c is '@' or '/' or '\\' or '?' or '#'))
            return;

        bool secure = bool.TryParse(values.GetValueOrDefault(ProviderKeys.Secure), out bool enabled) && enabled;
        string scheme = DriveFacts.Scheme(descriptor.Family, secure) ?? (secure ? "https://" : "http://");
        string? defaultPort = scheme switch
        {
            "http://" => "80", "https://" => "443", "ftp://" => "21", "ftps://" => "990", "sftp://" => "22", _ => null,
        };
        string? port = values.GetValueOrDefault(ProviderKeys.Port)?.Trim();
        string path = values.GetValueOrDefault(ProviderKeys.Path)?.Trim() ?? string.Empty;
        if (descriptor.Family == ProviderFamilies.Sftp)
        {
            path = SftpMountPath.FromLoginFolder(values) ?? path;
        }
        string hostPart = host.Contains(':') && !host.StartsWith('[') ? "[" + host + "]" : host;
        string preview = scheme + hostPart + (string.IsNullOrEmpty(port) || port == defaultPort ? string.Empty : ":" + port)
            + (path.StartsWith('/') ? path : "/" + path);
        _addressText.Text = preview;
        _addressUri = WebAddress(preview);
        _openAddress.IsVisible = _addressUri is not null;
        _addressPreview.IsVisible = true;
    }

    private static Uri? WebAddress(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out Uri? uri) && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0
            ? uri : null;

    private static async Task<bool> LaunchWebAsync(MainWindow owner, Uri address)
    {
        try
        {
            return await owner.Launcher.LaunchUriAsync(address);
        }
        catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task OpenFolderPickerAsync(ProviderField field, RemoteFolderInput input, Control returnFocus)
    {
        if (_closed || _operation is not null || ViewOnly || _folderPicker is not null
            || ReadDraft(out _, out _, connectionOnly: true) is not { } draft) return;
        if (_engine is not null)
        {
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(_owner.LockToken);
            _operation = operation;
            ShowStep();
            try
            {
                draft = await AddKeyFileSecretsAsync(draft, operation.Token);
            }
            catch (OperationCanceledException) when (operation.IsCancellationRequested)
            {
                return;
            }
            catch (KeyFileException)
            {
                ShowStatus(_owner.U("Choose a readable local private-key file up to 64 KiB.", "읽을 수 있는 64 KiB 이하의 로컬 개인 키 파일을 선택하십시오."), StatusTone.Danger);
                return;
            }
            finally
            {
                _operation = null;
                if (!_closed) ShowStep();
            }
        }
        if (_closed || ViewOnly) return;
        _folderPicker = new RemoteFolderPicker(_owner, _engine?.Drives, draft, field, input.Link,
            accept: link =>
            {
                input.Write(link.ToSettingValue());
                OnFieldEdited(field.Key);
                ReturnFromFolderPicker();
            },
            cancel: ReturnFromFolderPicker,
            signingIn: () => _folderSignedIn = true,
            learned: definition =>
            {
                foreach ((string key, string value) in definition.Settings)
                    if (draft.Definition.Settings.GetValueOrDefault(key) != value) _learnedSettings[key] = value;
            },
            openWeb: value => WebAddress(value) is { } address ? LaunchWebAsync(_owner, address) : Task.FromResult(false));
        _pickerReturnFocus = returnFocus;
        _folderHost.Content = _folderPicker.Root;
        _wizard.IsVisible = false;
        _folderHost.IsVisible = true;
        _folderPicker.Open();
    }

    private void ReturnFromFolderPicker()
    {
        if (_folderPicker is null) return;
        _folderPicker.Dispose();
        _folderPicker = null;
        _folderHost.Content = null;
        _folderHost.IsVisible = false;
        _wizard.IsVisible = true;
        Control? focus = _pickerReturnFocus;
        _pickerReturnFocus = null;
        if (!_closed) Dispatcher.UIThread.Post(() =>
        {
            if (!_closed && focus?.Focus(NavigationMethod.Tab) != true) FocusStep();
        }, DispatcherPriority.Background);
    }

    private async Task DiscardFolderDraftAsync()
    {
        if (_engine is null) return;
        try { await _engine.Drives.DiscardDraftAsync(_draftId, CancellationToken.None); }
        catch (EngineException) { }
        catch (OperationCanceledException) { }
    }

    private sealed class RemoteFolderInput : TextBox
    {
        public RemoteFolderInput(string? value)
        {
            IsReadOnly = true;
            Write(value);
        }

        public RemoteFolderLink? Link { get; private set; }
        public string Encoded { get; private set; } = string.Empty;

        public void Write(string? value)
        {
            Encoded = value ?? string.Empty;
            Link = RemoteFolderLink.TryParse(value, out RemoteFolderLink? link) ? link : null;
            Text = Link?.Name ?? Encoded;
            ToolTip.SetTip(this, Link?.WebUrl);
        }
    }

    private sealed class AlternateAddressInput : StackPanel
    {
        private readonly MainWindow _owner;
        private readonly ProviderField _field;
        private readonly Action _changed;
        private readonly Button _add;
        private readonly StackPanel _entries = new() { Spacing = 4 };
        private readonly List<Row> _rows = [];
        private int _nextId;

        public AlternateAddressInput(MainWindow owner, ProviderField field, string? value, Action changed)
        {
            _owner = owner;
            _field = field;
            _changed = changed;
            Spacing = 4;
            _add = Ui.Button("Field_" + field.Key + "_Add", _owner.T("ui.driveform.alternate.add.tooltip",
                _owner.U("Add an alternate address", "대체 주소 추가")), "link");
            _add.HorizontalAlignment = HorizontalAlignment.Left;
            _add.Click += (_, _) =>
            {
                if (_rows.Count >= _field.MaxEntries) return;
                Row row = Add(string.Empty, string.Empty, null);
                row.Host.Focus(NavigationMethod.Tab);
                _changed();
            };
            Children.Add(_entries);
            Children.Add(_add);
            Write(value);
        }

        public string Read() => string.Join("\n", _rows.Select(row =>
        {
            string host = row.Host.Text?.Trim() ?? string.Empty;
            string port = row.Port.Text?.Trim() ?? string.Empty;
            if (host.Length == 0 && port.Length == 0) return string.Empty;
            if (host.Contains(':') && !host.StartsWith('[')) host = "[" + host + "]";
            string prefix = row.Secure switch { true => "secure://", false => "plain://", _ => string.Empty };
            return prefix + host + (port.Length > 0 ? ":" + port : string.Empty);
        }).Where(line => line.Length > 0));

        public void Write(string? value)
        {
            if (Read() == (value ?? string.Empty))
            {
                UpdateAdd();
                return;
            }
            _rows.Clear();
            _entries.Children.Clear();
            foreach (string line in (value ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (AddressList.TryParse(line, out IReadOnlyList<AddressEntry>? entries) && entries.Count == 1)
                    Add(entries[0].Host, entries[0].Port?.ToString(CultureInfo.InvariantCulture) ?? string.Empty, entries[0].Secure);
                else
                    Add(line, string.Empty, null);
            }
            UpdateAdd();
        }

        private Row Add(string host, string port, bool? secure)
        {
            string id = "Field_" + _field.Key + "_" + (_nextId++).ToString(CultureInfo.InvariantCulture);
            string hostLabel = _owner.T("field.host", _owner.U("Server address", "서버 주소"));
            string portLabel = _owner.T("field.port", _owner.U("Port", "포트"));
            var hostBox = new TextBox { Text = host, PlaceholderText = hostLabel, FlowDirection = FlowDirection.LeftToRight };
            var portBox = new TextBox { Text = port, PlaceholderText = portLabel, Width = 72, FlowDirection = FlowDirection.LeftToRight };
            AutomationProperties.SetAutomationId(hostBox, id + "_Host");
            AutomationProperties.SetAutomationId(portBox, id + "_Port");
            AutomationProperties.SetName(hostBox, hostLabel);
            AutomationProperties.SetName(portBox, portLabel);
            var remove = Ui.Button(id + "_Remove", _owner.T("ui.common.remove", _owner.U("Remove", "제거")), "link");
            ToolTip.SetTip(remove, _owner.T("ui.driveform.alternate.remove.tooltip", _owner.U("Remove the alternate address", "대체 주소 제거")));
            var grid = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("*,Auto,Auto"), ColumnSpacing = 6, Children = { hostBox, portBox, remove } };
            Grid.SetColumn(portBox, 1);
            Grid.SetColumn(remove, 2);
            var row = new Row(hostBox, portBox, secure);
            _rows.Add(row);
            _entries.Children.Add(grid);
            TrackTextInput(hostBox, _changed);
            TrackTextInput(portBox, _changed);
            remove.Click += (_, _) =>
            {
                _rows.Remove(row);
                _entries.Children.Remove(grid);
                UpdateAdd();
                _add.Focus(NavigationMethod.Tab);
                _changed();
            };
            UpdateAdd();
            return row;
        }

        private void UpdateAdd() => _add.IsEnabled = _rows.Count < _field.MaxEntries;

        private sealed record Row(TextBox Host, TextBox Port, bool? Secure);
    }
}
