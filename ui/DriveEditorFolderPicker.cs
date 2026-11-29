using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Providers;
using Drivio.Localization;

namespace Drivio.Desktop;

/// <summary>Browses a provider folder inside the wizard without changing its draft until the user accepts.</summary>
internal sealed class RemoteFolderPicker : IDisposable
{
    private readonly MainWindow _owner;
    private readonly IDriveManager? _drives;
    private readonly ProviderField _field;
    private readonly Action<RemoteFolderLink> _accept;
    private readonly Action _cancel;
    private readonly Action _signingIn;
    private readonly Action<DriveDefinition> _learned;
    private readonly Func<string?, Task<bool>> _openWeb;
    private readonly IReadOnlyList<RemoteFolderSource> _sources;
    private readonly NavigationStrip _tabs = new();
    private readonly List<NavigationTab> _sourceButtons = [];
    private readonly StackPanel _crumbs = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly List<RemoteFolderLink> _path = [];
    private readonly Grid _browse = new() { RowDefinitions = RowDefinitions.Parse("Auto,Auto,*") };
    private readonly StackPanel _linkMode = new() { Spacing = 8, MaxWidth = 480, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBox _link = new();
    private readonly ListBox _list = new() { Classes = { "table" }, SelectionMode = SelectionMode.Single, MinHeight = 110 };
    private readonly TextBlock _status = Ui.Text(string.Empty, "secondary");
    private readonly TextBlock _selection = Ui.Text(string.Empty, "secondary");
    private readonly TextBlock _sharedItemsWarning = Ui.Text(string.Empty, "caption");
    private readonly Button _up;
    private readonly Button _reload;
    private readonly Button _more;
    private readonly Button _resolve;
    private readonly Button _signin;
    private readonly Button _web;
    private readonly Button _ok;
    private DriveDraft _draft;
    private RemoteFolderSource _source;
    private RemoteFolderLink? _selected;
    private string? _continuation;
    private CancellationTokenSource? _loading;
    private bool _disposed;
    private bool _needsSignIn;

    public RemoteFolderPicker(MainWindow owner, IDriveManager? drives, DriveDraft draft, ProviderField field,
        RemoteFolderLink? current, Action<RemoteFolderLink> accept, Action cancel, Action signingIn,
        Action<DriveDefinition> learned, Func<string?, Task<bool>> openWeb)
    {
        _owner = owner;
        _drives = drives;
        _draft = draft;
        _field = field;
        _accept = accept;
        _cancel = cancel;
        _signingIn = signingIn;
        _learned = learned;
        _openWeb = openWeb;
        _selected = current;
        _sources = field.FolderSources.Count > 0 ? field.FolderSources : [new(string.Empty, "ui.folderpicker.root")];
        _source = _sources.FirstOrDefault(source => source.Key == current?.Source)
            ?? _sources.FirstOrDefault(source => !source.AcceptsLink) ?? _sources[0];

        string title = T("ui.folderpicker.title", "Choose a folder", "폴더 선택");
        var back = Ui.Button("Flyout_FolderPicker_Back", T("ui.nav.drives", "Drives", "드라이브"), "link");
        back.Click += (_, _) => _cancel();
        var titleText = Ui.Text(title, "title");
        AutomationProperties.SetHeadingLevel(titleText, 1);
        var heading = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(20, 12),
            Children = { back, new Glyph(owner.FlowDirection == FlowDirection.RightToLeft ? "ChevronLeft" : "ChevronRight"), titleText },
        };
        AutomationProperties.SetAutomationId(_tabs, "FolderPicker_Tabs");
        _tabs.Margin = new Thickness(8, 0);
        _tabs.IsVisible = field.FolderSources.Count > 0;
        foreach (RemoteFolderSource source in _sources)
        {
            var button = new NavigationTab { Classes = { "nav" } };
            AutomationProperties.SetAutomationId(button, "FolderPicker_Tab_" + (source.Key.Length == 0 ? "Default" : source.Key));
            Ui.SetButton(button, _owner.T(source.LabelKey, source.Key.Length == 0 ? title : source.Key));
            button.Click += async (_, _) => await ChangeSourceAsync(source);
            _sourceButtons.Add(button);
            _tabs.Children.Add(button);
        }

        _up = Ui.Button("FolderPicker_Up", T("ui.folderpicker.up", "Up one level", "한 단계 위로"), "link");
        ToolTip.SetTip(_up, T("ui.folderpicker.up.tooltip", "Up one level (Backspace)", "한 단계 위로 (Backspace)"));
        _up.Click += async (_, _) => await NavigateAsync(_path.Count - 1);
        _reload = Ui.Button("FolderPicker_Reload", T("ui.folderpicker.reload", "Reload", "새로 고침"), "link");
        _reload.Click += async (_, _) => await LoadAsync();
        var commands = new WrapPanel { ItemSpacing = 12, Children = { _up, _reload, _crumbs } };
        var headings = FolderColumns(
            Ui.Text(T("ui.folderpicker.column.folder", "Folder", "폴더"), "column"),
            Ui.Text(T("ui.folderpicker.column.owner", "Owner", "소유자"), "column"),
            Ui.Text(T("ui.folderpicker.column.modified", "Modified", "수정 시각"), "column"));
        var band = new Border { Classes = { "chrome", "topline" }, Child = headings };
        AutomationProperties.SetAutomationId(_list, "FolderPicker_List");
        AutomationProperties.SetName(_list, T("ui.folderpicker.column.folder", "Folder", "폴더"));
        _list.SelectionChanged += (_, _) =>
        {
            if (_list.SelectedItem is ListBoxItem { Tag: RemoteFolderEntry entry })
            {
                _selected = entry.CanSelect ? entry.Link : null;
                UpdateControls();
            }
        };
        _list.DoubleTapped += async (_, _) => await OpenSelectedAsync();
        Grid.SetRow(band, 1);
        Grid.SetRow(_list, 2);
        _browse.Children.Add(commands);
        _browse.Children.Add(band);
        _browse.Children.Add(_list);

        string linkLabel = T("ui.folderpicker.link.label", "Folder link", "폴더 링크");
        AutomationProperties.SetAutomationId(_link, "FolderPicker_Link");
        AutomationProperties.SetName(_link, linkLabel);
        _link.PlaceholderText = T("ui.folderpicker.link.placeholder", "Paste the link of a shared folder", "공유 폴더 링크를 붙여 넣으십시오.");
        _link.TextChanged += (_, _) => { _selected = null; UpdateControls(); };
        _resolve = Ui.Button("FolderPicker_ResolveLink", T("ui.folderpicker.link.resolve", "Open link", "링크 열기"), "link");
        _resolve.HorizontalAlignment = HorizontalAlignment.Left;
        _resolve.Click += async (_, _) => await ResolveAsync();
        _linkMode.Children.Add(Ui.Text(linkLabel));
        _linkMode.Children.Add(_link);
        _linkMode.Children.Add(_resolve);

        _more = Ui.Button("FolderPicker_LoadMore", T("ui.folderpicker.load.more", "Load more", "더 불러오기"), "link");
        _more.Click += async (_, _) => await LoadAsync(append: true);
        _signin = Ui.Button("FolderPicker_SignIn", T("drive.command.sign.in", "Sign in", "로그인"), "link");
        _signin.Click += async (_, _) => await SignInAsync();
        _web = Ui.Button("FolderPicker_OpenWeb", T("ui.folderpicker.web.open.tooltip", "Open in the browser", "브라우저에서 열기"), "link");
        _web.Click += async (_, _) =>
        {
            if (!await _openWeb(_selected?.WebUrl))
                ShowStatus(T("ui.folderpicker.link.invalid", "This link cannot be opened.", "이 링크를 열 수 없습니다."), error: true);
        };
        _ok = Ui.Button("FolderPicker_Ok", T("ui.common.ok", "OK", "확인"), "primary dialog");
        _ok.Click += (_, _) => Accept();
        var cancelButton = Ui.Button("FolderPicker_Cancel", T("ui.common.cancel", "Cancel", "취소"), "dialog");
        cancelButton.Click += (_, _) => _cancel();
        AutomationProperties.SetAutomationId(_selection, "FolderPicker_Selected");
        AutomationProperties.SetAutomationId(_status, "FolderPicker_Status");
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        AutomationProperties.SetAutomationId(_sharedItemsWarning, "FolderPicker_SharedItemsWarning");
        _sharedItemsWarning.Text = T("ui.driveform.shared.items.warning", "Some Microsoft shared items may be missing.",
            "일부 Microsoft 공유 항목이 표시되지 않을 수 있습니다.");
        Ui.SetTone(_sharedItemsWarning, StatusTone.Warning);
        var tableActions = new WrapPanel { ItemSpacing = 12, Children = { _more, _signin, _web } };
        var body = new Grid
        {
            Margin = new Thickness(24, 12), RowDefinitions = RowDefinitions.Parse("Auto,*,Auto,Auto,Auto"), RowSpacing = 6,
            Children = { _sharedItemsWarning, _browse, _linkMode, tableActions, _selection, _status },
        };
        Grid.SetRow(_browse, 1);
        Grid.SetRow(_linkMode, 1);
        Grid.SetRow(tableActions, 2);
        Grid.SetRow(_selection, 3);
        Grid.SetRow(_status, 4);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { _ok, cancelButton } };
        var footer = new Border { Classes = { "topline" }, Padding = new Thickness(16, 8), Child = buttons };
        var root = new Grid { RowDefinitions = RowDefinitions.Parse("Auto,Auto,*,Auto"), Children = { heading, _tabs, body, footer } };
        Grid.SetRow(_tabs, 1);
        Grid.SetRow(body, 2);
        Grid.SetRow(footer, 3);
        root.AddHandler(InputElement.KeyDownEvent, HandleKey, RoutingStrategies.Bubble);
        AutomationProperties.SetAutomationId(root, "Page_FolderPicker");
        Root = root;
        UpdateCrumbs();
        UpdateControls();
    }

    public Control Root { get; }

    internal bool AcceptFirstForTest()
    {
        if (_drives is not null || _list.Items.Count == 0) return false;
        _list.SelectedIndex = 0;
        if (_selected is null) return false;
        Accept();
        return true;
    }

    public void Open()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed) (_source.AcceptsLink ? (Control)_link : _list).Focus(NavigationMethod.Tab);
        }, DispatcherPriority.Background);
        if (!_source.AcceptsLink) _ = LoadAsync();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _loading?.Cancel();
        _draft = _draft with { Secrets = DriveSecrets.None };
    }

    private string T(string key, string english, string korean) => _owner.T(key, _owner.U(english, korean));

    private async void HandleKey(object? sender, KeyEventArgs args)
    {
        if (args.Handled || args.KeyModifiers != KeyModifiers.None) return;
        if (args.Key == Key.Escape)
        {
            args.Handled = true;
            _cancel();
        }
        else if (args.Key == Key.Back && _list.IsKeyboardFocusWithin)
        {
            args.Handled = true;
            await NavigateAsync(_path.Count - 1);
        }
        else if (args.Key == Key.Enter && args.Source is not Button)
        {
            args.Handled = true;
            if (_link.IsKeyboardFocusWithin && _resolve.IsEnabled) await ResolveAsync();
            else if (_list.IsKeyboardFocusWithin && _list.SelectedItem is ListBoxItem) await OpenSelectedAsync();
            else Accept();
        }
    }

    private void Accept()
    {
        if (!_disposed && _loading is null && _selected is { } link) _accept(link);
    }

    private async Task ChangeSourceAsync(RemoteFolderSource source)
    {
        if (_loading is not null || source == _source) return;
        _source = source;
        _path.Clear();
        _list.Items.Clear();
        _continuation = null;
        _selected = null;
        _needsSignIn = false;
        ShowStatus(null);
        UpdateCrumbs();
        UpdateControls();
        if (source.AcceptsLink) _link.Focus(NavigationMethod.Tab);
        else await LoadAsync();
    }

    private async Task NavigateAsync(int depth)
    {
        if (_loading is not null || depth < 0 || depth >= _path.Count) return;
        _path.RemoveRange(depth, _path.Count - depth);
        _selected = _path.LastOrDefault();
        UpdateCrumbs();
        await LoadAsync();
    }

    private async Task OpenSelectedAsync()
    {
        if (_loading is not null || _list.SelectedItem is not ListBoxItem { Tag: RemoteFolderEntry entry }) return;
        if (!entry.CanEnter)
        {
            if (entry.CanSelect) Accept();
            return;
        }
        _path.Add(entry.Link);
        _selected = entry.CanSelect ? entry.Link : null;
        UpdateCrumbs();
        await LoadAsync();
    }

    private void UpdateCrumbs()
    {
        _crumbs.Children.Clear();
        for (int index = 0; index <= _path.Count; index++)
        {
            int depth = index;
            string text = depth == 0 ? T("ui.folderpicker.root", "Top level", "최상위") : _path[depth - 1].Name;
            var link = Ui.Button("FolderPicker_Crumb_" + depth.ToString(CultureInfo.InvariantCulture), text, "link");
            link.IsEnabled = depth < _path.Count;
            link.Click += async (_, _) => await NavigateAsync(depth);
            _crumbs.Children.Add(link);
        }
    }

    private async Task LoadAsync(bool append = false)
    {
        if (_disposed || _loading is not null || _source.AcceptsLink || (append && _continuation is null)) return;
        if (!append)
        {
            _list.Items.Clear();
            _continuation = null;
        }
        if (_drives is null)
        {
            if (_path.Count == 0)
                foreach (string name in new[] { _owner.U("Documents", "문서"), _owner.U("Projects", "프로젝트") })
                    AddRow(new() { Link = new() { Id = name, Name = name, Source = _source.Key } });
            ShowStatus(_owner.U("Demo folders", "데모 폴더"));
            UpdateControls();
            return;
        }
        await RunAsync(async token =>
        {
            var result = await _drives.BrowseFoldersAsync(_draft, new RemoteFolderRequest
            {
                FieldKey = _field.Key, Source = _source.Key, Folder = _path.LastOrDefault(), ContinuationToken = _continuation,
            }, token);
            if (_disposed) return;
            if (result.Succeeded && result.Value is { } page)
            {
                foreach (RemoteFolderEntry folder in page.Folders) AddRow(folder);
                _continuation = page.ContinuationToken;
                _needsSignIn = false;
                ShowStatus(_list.Items.Count == 0 ? T("ui.folderpicker.empty", "This folder has no subfolders.", "하위 폴더가 없습니다.") : null);
            }
            else PresentError(result.Error);
        });
    }

    private Task ResolveAsync()
    {
        if (_drives is null || _link.Text?.Trim() is not { Length: > 0 } value || _loading is not null) return Task.CompletedTask;
        return RunAsync(async token =>
        {
            var result = await _drives.ResolveFolderLinkAsync(_draft, _field.Key, value, token);
            if (_disposed) return;
            if (result.Succeeded && result.Value is { } folder)
            {
                _selected = folder;
                _needsSignIn = false;
                ShowStatus(null);
            }
            else PresentError(result.Error);
        });
    }

    private async Task SignInAsync()
    {
        if (_drives is null || _loading is not null || !_needsSignIn) return;
        bool authorized = false;
        await RunAsync(async token =>
        {
            _signingIn();
            DriveAuthorizationResult result = await _drives.AuthorizeAsync(_draft, token);
            if (_disposed) return;
            if (!result.Succeeded)
            {
                PresentError(result.Error);
                return;
            }
            if (result.Definition is { } definition)
            {
                _draft = _draft with { Definition = definition };
                _learned(definition);
            }
            _needsSignIn = false;
            authorized = true;
        });
        if (!authorized || _disposed) return;
        if (_source.AcceptsLink) await ResolveAsync();
        else await LoadAsync();
    }

    private async Task RunAsync(Func<CancellationToken, Task> run)
    {
        if (_disposed || _loading is not null) return;
        using var loading = CancellationTokenSource.CreateLinkedTokenSource(_owner.LockToken);
        _loading = loading;
        ShowStatus(T("ui.folderpicker.loading", "Loading folders…", "폴더를 불러오는 중…"));
        UpdateControls();
        try
        {
            await run(loading.Token);
        }
        catch (OperationCanceledException) when (loading.IsCancellationRequested) { }
        catch (EngineException exception)
        {
            if (!_disposed) PresentError(exception.Error);
        }
        finally
        {
            _loading = null;
            if (!_disposed) UpdateControls();
        }
    }

    private void PresentError(EngineError? error)
    {
        _needsSignIn = error?.RequiresSignIn == true;
        if (error is { IsSilent: false })
        {
            ShowStatus(_owner.TF("ui.folderpicker.failed", _owner.U("The folders could not be loaded: {0}", "폴더를 불러오지 못했습니다. {0}"),
                _owner.Localizer.GetText(error)), error: true);
        }
        else ShowStatus(null);
    }

    private void ShowStatus(string? text, bool error = false)
    {
        _status.Text = text;
        _status.IsVisible = text is not null;
        Ui.SetTone(_status, error ? StatusTone.Danger : StatusTone.Neutral);
    }

    private void UpdateControls()
    {
        bool busy = _loading is not null;
        bool link = _source.AcceptsLink;
        for (int index = 0; index < _sources.Count; index++)
        {
            _sourceButtons[index].IsEnabled = !busy;
            _sourceButtons[index].IsCurrent = _sources[index] == _source;
        }
        _linkMode.IsVisible = link;
        _browse.IsVisible = !link;
        _browse.IsEnabled = !busy;
        _sharedItemsWarning.IsVisible = _source.Key == SubKindKeys.Shared
            && _draft.Definition.FindDescriptor()?.Family == ProviderFamilies.MicrosoftGraph;
        _link.IsEnabled = !busy;
        _up.IsEnabled = !busy && _path.Count > 0;
        _more.IsVisible = !link && _continuation is not null;
        _more.IsEnabled = !busy;
        _resolve.IsEnabled = !busy && _drives is not null && !string.IsNullOrWhiteSpace(_link.Text);
        _signin.IsVisible = _needsSignIn;
        _signin.IsEnabled = !busy;
        _web.IsVisible = _selected?.WebUrl is { Length: > 0 };
        _web.IsEnabled = !busy;
        _ok.IsEnabled = !busy && _selected is not null;
        _selection.IsVisible = _selected is not null;
        _selection.Text = _selected is { } folder
            ? _owner.TF("ui.folderpicker.selected", _owner.U("Selected: {0}", "선택한 폴더: {0}"), folder.Name) : null;
    }

    private void AddRow(RemoteFolderEntry entry)
    {
        var row = new ListBoxItem
        {
            Tag = entry,
            Content = FolderColumns(Ui.Text(entry.Link.Name),
                Ui.Text(entry.Owner ?? string.Empty, "secondary"),
                Ui.Text(entry.ModifiedUtc?.ToLocalTime().ToString("g", _owner.Localizer.Culture) ?? string.Empty, "secondary")),
        };
        AutomationProperties.SetAutomationId(row, "FolderPicker_Row_" + _list.Items.Count.ToString(CultureInfo.InvariantCulture));
        AutomationProperties.SetName(row, entry.Link.Name);
        _list.Items.Add(row);
    }

    private static Grid FolderColumns(params TextBlock[] texts)
    {
        var grid = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("2*,*,*"), ColumnSpacing = 10, Margin = new Thickness(8, 4) };
        for (int index = 0; index < texts.Length; index++)
        {
            Grid.SetColumn(texts[index], index);
            grid.Children.Add(texts[index]);
        }
        return grid;
    }
}
