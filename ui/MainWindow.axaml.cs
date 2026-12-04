using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Drivio.Core.Capabilities;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Policy;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Core.Storage;
using Drivio.Localization;

namespace Drivio.Desktop;

/// <summary>
/// The shell window (docs/UI.md "Window"): the platform's own title bar, a tab strip (Drives, Activity, Settings,
/// Tools), one page, and a status bar with the drive counts, operation messages and the engine state. Refresh is F5 and
/// a command of the Tools page. Engine wiring, the operation gate and the close sequence are unchanged from before the
/// redesign (docs/UI-INVENTORY.md 11.x).
/// </summary>
internal sealed partial class MainWindow : Window
{
    private enum Page { Drives, Activity, Settings, Tools }

    [Flags]
    private enum RefreshParts { None = 0, Drives = 1, Notices = 2, All = Drives | Notices }

    /// <summary>Below this window width the details panel is hidden (docs/UI.md "Drives", Compact).</summary>
    private const double CompactWidth = 860;

    private readonly DesktopOptions _options;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ILocalizer _text = new Localizer();
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private RefreshParts _pendingRefresh;
    private readonly DrivesView _drivesView;
    private readonly ActivityPage _activityPage;
    private readonly ToolsPage _toolsPage;
    private readonly LockPage _lockPage;
    private readonly StatusMark _messageMark = new(12);
    private readonly StatusMark _engineMark = new(12);
    private IDrivioEngine? _engine;
    private IAsyncDisposable? _interactionRegistration;
    private CancellationTokenSource? _operation;
    private string? _operationLabel;
    private CancellationTokenSource _lockScope = new();
    private IReadOnlyList<DriveSnapshot> _drives = [];
    private IReadOnlyList<EngineNotice> _notices = [];
    private AppSettings _settings = AppSettings.Default;
    /// <summary>The smoke run's lock state (the demo has no engine); <see langword="null"/> otherwise.</summary>
    private AppLockStatus? _previewLock;
    private DriveEditorPage? _editor;
    private Control? _engineCard;
    private Control? _engineCardCache;
    private string? _engineCardKey;
    private string? _startError;
    private Page _page;
    private bool _loaded;
    private bool _closing;
    private bool _readyToClose;
    private bool _renderedLocked;
    private bool _compact;

    public MainWindow(DesktopOptions options)
    {
        _options = options;
        InitializeComponent();
        if (options.Language is { } language)
        {
            _text.SelectLanguage(language);
            FlowDirection = _text.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        }
        ApplyTextRules();
        if (options.Theme is { } theme) RequestedThemeVariant = theme == AppTheme.Dark ? ThemeVariant.Dark : ThemeVariant.Light;

        var iconUri = new Uri("avares://Drivio.Desktop/Assets/drivio.png");
        if (AssetLoader.Exists(iconUri))
        {
            using Stream icon = AssetLoader.Open(iconUri);
            Icon = new WindowIcon(icon);
        }

        foreach (Button tab in new[] { DrivesNavigation, ActivityNavigation, SettingsNavigation, ToolsNavigation })
        {
            tab.Content = new Panel { Children = { new TextBlock { VerticalAlignment = VerticalAlignment.Center }, new Border { Classes = { "tab-line" } } } };
        }
        AutomationProperties.SetName(Tabs, "Main navigation");
        AutomationProperties.SetLandmarkType(Tabs, Avalonia.Automation.Peers.AutomationLandmarkType.Navigation);
        _messageMark.Margin = _engineMark.Margin = new Thickness(0, 0, 6, 0);
        MessageMark.Content = _messageMark;
        EngineMark.Content = _engineMark;

        _drivesView = new DrivesView(this);
        _activityPage = new ActivityPage(this);
        _toolsPage = new ToolsPage(this);
        _lockPage = new LockPage(this);

        DrivesNavigation.Click += (_, _) => ShowPage(Page.Drives);
        ActivityNavigation.Click += (_, _) => ShowPage(Page.Activity);
        SettingsNavigation.Click += (_, _) => ShowPage(Page.Settings);
        ToolsNavigation.Click += (_, _) => ShowPage(Page.Tools);
        StatusUploads.Click += (_, _) => ShowPendingUploads();
        WorkspaceLock.Click += async (_, _) => await LockWorkspaceAsync();
        WorkspaceHelp.Click += async (_, _) => await OpenWorkspaceHelpAsync();
        CancelAction.Click += (_, _) => _operation?.Cancel();
        _refreshTimer.Tick += HandleRefreshTick;
        Opened += HandleOpened;
        Closing += HandleClosing;
        AddHandler(KeyDownEvent, HandleShortcut, RoutingStrategies.Tunnel);
        Render();
    }

    internal string U(string english, string korean) =>
        _text.Culture.TwoLetterISOLanguageName == "ko" ? korean : english;

    internal string T(string? key, string fallback) =>
        key is not null && _text.TryGetText(key, out string? value) ? value : fallback;

    /// <summary>A catalogue text with its placeholders filled; the fallback is formatted the same way.</summary>
    internal string TF(string key, string fallback, params object?[] arguments) =>
        _text.TryGetText(key, out _) ? _text.Format(key, arguments) : string.Format(_text.Culture, fallback, arguments);

    internal ILocalizer Localizer => _text;

    /// <summary>No visible (labelled) operation is running. Background refresh ticks do not count.</summary>
    internal bool Idle => _operation is null || _operationLabel is null;

    internal bool CanAddDrive => Idle && _editor is null && (_engine is not null || _options.Demo) && !IsLocked;

    /// <summary>Cancelled when the workspace locks: closes confirmation dialogs (as before).</summary>
    internal CancellationToken LockToken => _lockScope.Token;

    private AppLockStatus? LockStatus => _previewLock ?? _engine?.Lock.Status;

    private bool IsLocked => LockStatus?.IsLocked == true;

    /// <summary>The engine (null in the demo and before it attaches), for pages that read its facts.</summary>
    internal IDrivioEngine? Engine => _engine;

    internal bool IsDemo => _options.Demo;

    /// <summary>The demo's answer to a command that would change something: a status line, no engine call.</summary>
    internal void ShowDemoMessage() =>
        SetMessage(U("Demo preview: nothing was changed.", "데모 미리보기이므로 아무것도 바뀌지 않았습니다."));

    /// <summary>A short message in the status bar (for example "Copied").</summary>
    internal void ShowStatus(string message) => SetMessage(message);

    /// <summary>Refresh (F5, and the Tools page): reads drives, notices and settings again, or attaches the engine.</summary>
    internal Task RefreshWorkspaceAsync() => Idle && !_closing ? RunAsync(RefreshAsync, U("Refreshing", "새로 고치는 중")) : Task.CompletedTask;

    /// <summary>Exit Drivio (Tools): the same close sequence as the window's close button.</summary>
    internal void ExitApplication()
    {
        if (!_closing) Close();
    }

    /// <summary>
    /// Rules that follow the interface language: Korean lines break at spaces (<see cref="WordWrap"/>), and the
    /// emphasis weight is Bold where the language's script falls back to a face without a 600 weight (a SemiBold
    /// request would render Regular there, and "Drivio가 잠겨 있습니다" would mix two weights).
    /// </summary>
    private void ApplyTextRules()
    {
        WordWrap.KeepWords = _text.Culture.TwoLetterISOLanguageName == "ko";
        if (Application.Current is { } application)
            application.Resources["HeadingWeight"] = HasSemiBold() ? FontWeight.SemiBold : FontWeight.Bold;

        bool HasSemiBold()
        {
            // Hangul and Chinese: Malgun Gothic and Microsoft YaHei / JhengHei have Regular and Bold only, and the
            // matcher may answer a 600 request with a face that is then drawn Regular. Bold reads the same everywhere.
            if (_text.Culture.TwoLetterISOLanguageName is "ko" or "zh") return false;
            // Other scripts: ask the font manager for the face that would draw a letter of the language.
            string sample = T("ui.nav.drives", string.Empty) + T("ui.nav.settings", string.Empty) + T("ui.lock.title", string.Empty);
            int codepoint = sample.EnumerateRunes().Where(rune => Rune.IsLetter(rune) && rune.Value > 0x024F)
                .Select(rune => rune.Value).FirstOrDefault();
            if (codepoint == 0) return true;
            try
            {
                FontFamily family = FontFamily;
                var primary = new Typeface(family, FontStyle.Normal, FontWeight.SemiBold);
                if (FontManager.Current.TryGetGlyphTypeface(primary, out GlyphTypeface? face) && face.CharacterToGlyphMap.GetGlyph(codepoint) != 0)
                    return face.Weight >= FontWeight.SemiBold;
                if (FontManager.Current.TryMatchCharacter(codepoint, FontStyle.Normal, FontWeight.SemiBold, FontStretch.Normal, family,
                        _text.Culture, out Typeface fallback) && FontManager.Current.TryGetGlyphTypeface(fallback, out GlyphTypeface? fallbackFace))
                {
                    return fallbackFace.Weight >= FontWeight.SemiBold;
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
            }
            // Unknown: the scripts whose usual Windows fallback faces have no 600 weight.
            return _text.Culture.TwoLetterISOLanguageName is not ("th" or "hi" or "bn");
        }
    }

    /// <summary>For the smoke run: the emphasis weight in force.</summary>
    internal static FontWeight HeadingWeight =>
        Application.Current?.Resources.TryGetValue("HeadingWeight", out object? value) == true && value is FontWeight weight ? weight : FontWeight.SemiBold;

    /// <summary>Connect, Disconnect or Sign in again: the label of a drive's toggle in its state.</summary>
    internal string ToggleLabel(DriveState state) => state switch
    {
        DriveState.Connected => T(DriveStringKeys.Commands.Disconnect, U("Disconnect", "연결 해제")),
        DriveState.SignInRequired => T("drive.command.sign.in", U("Sign in again", "다시 로그인")),
        _ => T(DriveStringKeys.Commands.Connect, U("Connect", "연결")),
    };

    /// <summary>"Open in File Explorer" on Windows, "Open in file manager" elsewhere.</summary>
    internal string OpenLabel() => OperatingSystem.IsWindows()
        ? T(DriveStringKeys.Commands.Open, U("Open in File Explorer", "파일 탐색기에서 열기"))
        : U("Open in file manager", "파일 관리자에서 열기");

    private async void HandleOpened(object? sender, EventArgs args)
    {
        if (_loaded) return;
        _loaded = true;
        await RunAsync(RefreshAsync, U("Opening workspace", "작업 공간 여는 중"));
        if (_options.Smoke)
        {
            int code = await RunSmokeAsync();
            _readyToClose = true;
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                desktop.Shutdown(code);
            }
        }
    }

    private async void HandleClosing(object? sender, WindowClosingEventArgs args)
    {
        if (_readyToClose) return;
        args.Cancel = true;
        if (_closing) return;
        _closing = true;
        IsEnabled = false;
        _refreshTimer.Stop();
        try
        {
#if !WINDOWS_ENGINE
            if (_engine is not null)
            {
                SetMessage(U("Finishing active uploads and unmounting drives…", "업로드를 마무리하고 드라이브를 해제하는 중…"), canCancel: false, busy: true);
                ShutdownResult result = await _engine.Lifetime.ShutdownAsync(new ShutdownRequest { Force = false }, null,
                    CancellationToken.None);
                if (result.Outcome is ShutdownOutcome.Refused or ShutdownOutcome.Cancelled)
                {
                    _closing = false;
                    IsEnabled = true;
                    SetMessage(U("Close files open on mounted drives before exiting.", "종료하기 전에 마운트된 드라이브에서 열린 파일을 닫으십시오."), error: true);
                    return;
                }
            }
#endif
            _editor?.CloseForLock();
            await _activityPage.CloseAsync();
            DetachEvents();
            _lifetime.Cancel();
            if (_interactionRegistration is not null) await _interactionRegistration.DisposeAsync();
            if (_engine is not null) await _engine.DisposeAsync();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _closing = false;
            IsEnabled = true;
            SetMessage(U("The workspace could not close cleanly. Close the window again to retry.",
                "작업 공간을 정상적으로 닫지 못했습니다. 다시 시도하려면 창을 한 번 더 닫으십시오."), error: true);
            return;
        }
        _readyToClose = true;
        _lifetime.Dispose();
        Close();
    }

    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        if (_options.Demo)
        {
            _drives = DemoDrives();
            _notices = DemoNotices();
            return;
        }

        if (_engine is null)
        {
            IDrivioEngine engine = await Backend.OpenAsync(_options, cancellationToken);
            try
            {
                _interactionRegistration = await engine.Interactions.RegisterHandlerAsync(
                    new DesktopInteractions(this), cancellationToken);
            }
            catch
            {
                await engine.DisposeAsync();
                throw;
            }

            _engine = engine;
            _startError = null;
            _engine.Drives.DriveChanged += OnDriveChanged;
            _engine.Notifications.NoticeRaised += OnNoticeRaised;
            _engine.Lifetime.StatusChanged += OnStatusChanged;
            _engine.Lock.Changed += OnLockChanged;
        }

        _drives = await _engine.Drives.GetDrivesAsync(cancellationToken);
        _notices = await _engine.Notifications.GetRecentAsync(0, 40, cancellationToken);
        _settings = await _engine.Settings.GetAsync(cancellationToken);
        ApplyAppearance();
    }

    private void DetachEvents()
    {
        if (_engine is null) return;
        _engine.Drives.DriveChanged -= OnDriveChanged;
        _engine.Notifications.NoticeRaised -= OnNoticeRaised;
        _engine.Lifetime.StatusChanged -= OnStatusChanged;
        _engine.Lock.Changed -= OnLockChanged;
    }

    private void OnDriveChanged(object? sender, EngineEventArgs<DriveChange> args) => QueueRefresh(RefreshParts.Drives);
    private void OnNoticeRaised(object? sender, EngineEventArgs<EngineNotice> args) => QueueRefresh(RefreshParts.Notices);
    private void OnStatusChanged(object? sender, EngineEventArgs<EngineStatus> args) => QueueRefresh(RefreshParts.All);
    private void OnLockChanged(object? sender, AppLockChangedEventArgs args)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_closing && IsLocked && !_renderedLocked)
            {
                _operation?.Cancel();
                Render();
            }
        });
        QueueRefresh(RefreshParts.All);
    }

    private void QueueRefresh(RefreshParts parts) => Dispatcher.UIThread.Post(() =>
    {
        if (_closing) return;
        _pendingRefresh |= parts;
        if (_operation is null && !_refreshTimer.IsEnabled)
            _refreshTimer.Start();
    });

    private async void HandleRefreshTick(object? sender, EventArgs args)
    {
        _refreshTimer.Stop();
        if (_closing || _operation is not null || _engine is null) return;
        RefreshParts parts = _pendingRefresh;
        if (parts == RefreshParts.None) return;
        _pendingRefresh = RefreshParts.None;
        await RunAsync(async token =>
        {
            // Assign both snapshots together when the engine status changes. A second event arriving during
            // these reads stays pending and is fetched in the next tick after RunAsync releases the gate.
            IReadOnlyList<DriveSnapshot> drives = (parts & RefreshParts.Drives) != 0
                ? await _engine.Drives.GetDrivesAsync(token) : _drives;
            IReadOnlyList<EngineNotice> notices = (parts & RefreshParts.Notices) != 0
                ? await _engine.Notifications.GetRecentAsync(0, 40, token) : _notices;
            _drives = drives;
            _notices = notices;
        }, null, renderPage: false);
        if (_closing) return;
        // The page is updated in place (rows, details, notices); the wizard and the settings page keep their input.
        if (_renderedLocked != IsLocked || _page != Page.Settings) Render();
    }

    private void ApplyAppearance()
    {
        _text.SelectLanguage(_settings.Language.Language);
        FlowDirection = _text.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        RequestedThemeVariant = _settings.Appearance.Theme switch
        {
            AppTheme.Dark => ThemeVariant.Dark,
            AppTheme.Light => ThemeVariant.Light,
            _ => ThemeVariant.Default
        };
        if (!string.IsNullOrWhiteSpace(_settings.Appearance.FontFamily)) FontFamily = new FontFamily(_settings.Appearance.FontFamily);
        else ClearValue(FontFamilyProperty);
        ApplyTextRules();
    }

    private async Task RunAsync(Func<CancellationToken, Task> action, string? actionLabel, bool renderPage = true)
    {
        if (_operation is not null || _closing) return;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _operation = cts;
        _operationLabel = actionLabel;
        if (actionLabel is not null)
        {
            SetMessage(actionLabel, canCancel: true, busy: true);
            RefreshInteractivity();
        }
        try
        {
            await action(cts.Token);
            if (actionLabel is not null && MessageText.Text == actionLabel) SetMessage(null);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            SetMessage(T("status.cancelled", U("The operation was cancelled.", "작업이 취소되었습니다.")));
        }
        catch (EngineException ex)
        {
            SetMessage(_text.GetText(ex.Error), error: true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            string message = _engine is null
                ? U("The engine could not start or attach. Check the platform build and use Refresh to retry.",
                    "엔진을 시작하거나 연결하지 못했습니다. 플랫폼 빌드를 확인한 뒤 새로 고침으로 다시 시도하십시오.")
                : U("The operation could not finish. Refresh the workspace and try again.",
                    "작업을 완료하지 못했습니다. 새로 고친 뒤 다시 시도하십시오.");
            if (_engine is null) _startError = message;
            SetMessage(message, error: true);
        }
        finally
        {
            bool visible = _operationLabel is not null;
            _operation = null;
            _operationLabel = null;
            if (!_closing)
            {
                if (renderPage) Render();
                else if (visible) RefreshInteractivity();
                else RenderChrome();
                if (_pendingRefresh != RefreshParts.None && !_refreshTimer.IsEnabled)
                    _refreshTimer.Start();
            }
        }
    }

    /// <summary>
    /// The operation message in the status bar: a turning ring and the operation with a Cancel link while it runs, a
    /// cross and the error text when something went wrong, plain text otherwise (docs/UI.md: no banners).
    /// </summary>
    private void SetMessage(string? message, bool error = false, bool canCancel = false, bool busy = false)
    {
        MessageText.Text = message;
        ToolTip.SetTip(MessagePanel, string.IsNullOrEmpty(message) ? null : message);
        AutomationProperties.SetName(MessagePanel, message ?? string.Empty);
        _messageMark.Tone = busy ? StatusTone.Busy : error ? StatusTone.Danger : StatusTone.Neutral;
        Ui.SetTone(MessageText, error ? StatusTone.Danger : StatusTone.Neutral);
        CancelAction.IsVisible = canCancel;
        if (_settingsMessage is not null)
        {
            _settingsMessage.Text = message;
            Ui.SetTone(_settingsMessage, error ? StatusTone.Danger : StatusTone.Neutral);
        }
        UpdateMessageVisibility();
    }

    /// <summary>The status-bar message stays hidden while the engine state page already says the same.</summary>
    private void UpdateMessageVisibility()
    {
        string? message = MessageText.Text;
        bool covered = _page is Page.Drives && !IsLocked && _engineCard is not null && _engine is null &&
            (_operation is not null || message == _startError);
        MessagePanel.IsVisible = !string.IsNullOrWhiteSpace(message) && !covered;
    }

    private void ShowPage(Page page)
    {
        if (_closing || !Idle) return;
        if (page != Page.Drives && IsLocked) return;
        if (_page == page && page != Page.Settings) return;
        _page = page;
        SetMessage(null);
        Render();
    }

    private void Render()
    {
        bool locked = IsLocked;
        if (locked != _renderedLocked)
        {
            _renderedLocked = locked;
            if (locked) OnLocked();
        }
        if (_page != Page.Settings) _settingsMessage = null;

        _engineCard = null;
        Control content;
        if (locked)
        {
            _lockPage.Update(LockStatus, _operation is null, _options.Demo ? "demo" : null);
            content = _lockPage.Root;
        }
        else
        {
            switch (_page)
            {
                case Page.Activity:
                    _activityPage.Update(_notices, _drives, Idle);
                    content = _activityPage.Root;
                    break;
                case Page.Settings:
                    content = SettingsPage();
                    break;
                case Page.Tools:
                    _toolsPage.Update(Idle);
                    content = _toolsPage.Root;
                    break;
                default:
                    if (_editor is not null)
                    {
                        content = _editor.Root;
                        break;
                    }
                    _engineCard = EngineCard();
                    if (_engineCard is null) _drivesView.Update(_drives, Idle);
                    content = _engineCard ?? _drivesView.Root;
                    break;
            }
        }
        if (!ReferenceEquals(PageContent.Content, content)) PageContent.Content = content;
        _activityPage.SetActive(ReferenceEquals(content, _activityPage.Root));
        RenderChrome();
    }

    /// <summary>Updates what depends on the operation gate without rebuilding any page (the settings page keeps its input).</summary>
    private void RefreshInteractivity()
    {
        RenderChrome();
        if (IsLocked) _lockPage.Update(LockStatus, _operation is null, _options.Demo ? "demo" : null);
        else if (_page == Page.Drives && _editor is null && _engineCard is null) _drivesView.Update(_drives, Idle);
        else if (_page == Page.Drives && _editor is null && _engineCard is not null) Render();
        else if (_page == Page.Activity) _activityPage.Update(_notices, _drives, Idle);
        else if (_page == Page.Settings) RefreshSettingsUpdateStatus();
        else if (_page == Page.Tools) _toolsPage.Update(Idle);
    }

    /// <summary>
    /// Tab strip and status bar. While locked the strip stays in place with every tab disabled and none current (the
    /// lock page replaces the content, docs/UI.md "Lock and engine states"), as in the Windows client.
    /// </summary>
    private void RenderChrome()
    {
        bool locked = IsLocked;
        bool idle = Idle;
        SetTab(DrivesNavigation, T("ui.nav.drives", U("Drives", "드라이브")), T("ui.nav.drives.tooltip", U("Drives (Ctrl+1)", "드라이브 (Ctrl+1)")));
        SetTab(ActivityNavigation, T("ui.nav.activity", U("Activity", "활동")), T("ui.nav.activity.tooltip", U("Activity (Ctrl+2)", "활동 (Ctrl+2)")));
        SetTab(SettingsNavigation, T("ui.nav.settings", U("Settings", "설정")), T("ui.nav.settings.tooltip", U("Settings (Ctrl+3)", "설정 (Ctrl+3)")));
        SetTab(ToolsNavigation, T("ui.nav.tools", U("Tools", "도구")), T("ui.nav.tools.tooltip", U("Tools (Ctrl+4)", "도구 (Ctrl+4)")));
        AutomationProperties.SetName(Tabs, T("ui.nav.label", U("Main navigation", "주 탐색")));
        // The current tab: its style, the strip's only tab stop, and the selected tab item for assistive technology.
        DrivesNavigation.IsCurrent = _page is Page.Drives && !locked;
        ActivityNavigation.IsCurrent = _page == Page.Activity && !locked;
        SettingsNavigation.IsCurrent = _page == Page.Settings && !locked;
        ToolsNavigation.IsCurrent = _page == Page.Tools && !locked;
        foreach (Button tab in new[] { DrivesNavigation, ActivityNavigation, SettingsNavigation, ToolsNavigation })
            tab.IsEnabled = idle && !locked;
        RenderWorkspaceCommands();
        string cancel = T("ui.common.cancel", U("Cancel", "취소"));
        if (!Equals(CancelAction.Content, cancel)) CancelAction.Content = cancel;
        AutomationProperties.SetName(CancelAction, cancel);

        bool counts = _options.Demo || _engine is not null;
        StatusDrives.IsVisible = counts;
        StatusDrives.Text = TF("ui.nav.status.drives", U("{0} drives · {1} connected", "드라이브 {0}개 · 연결됨 {1}개"),
            _drives.Count, _drives.Count(drive => drive.Status.State == DriveState.Connected));
        AutomationProperties.SetName(StatusDrives, StatusDrives.Text);
        RenderPendingUploads(locked, idle);
        RenderEngineStatus();
        UpdateMessageVisibility();
    }

    private void RenderEngineStatus()
    {
        (StatusTone tone, string text) = _options.Demo
            ? (StatusTone.Neutral, U("Demo · sample drives", "데모 · 예시 드라이브"))
            : _engine is null
                ? _operation is not null
                    ? (StatusTone.Busy, T("ui.nav.engine.busy", U("Drivio engine is starting", "Drivio 엔진 시작 중")))
                    : (StatusTone.Danger, T("ui.nav.engine.unavailable", U("Drivio engine is not available", "Drivio 엔진을 사용할 수 없음")))
                : _engine.Lifetime.Status.State switch
                {
                    EngineReadyState.Ready => (StatusTone.Success, T("ui.nav.engine.ready", U("Drivio engine is running", "Drivio 엔진 실행 중"))),
                    EngineReadyState.Starting => (StatusTone.Busy, T("ui.nav.engine.busy", U("Drivio engine is starting", "Drivio 엔진 시작 중"))),
                    EngineReadyState.Blocked => (StatusTone.Warning, T("engine.state.blocked", U("Started, but drives cannot be mounted", "시작했지만 드라이브를 마운트할 수 없음"))),
                    _ => (StatusTone.Danger, T("ui.nav.engine.unavailable", U("Drivio engine is not available", "Drivio 엔진을 사용할 수 없음"))),
                };
        _engineMark.Tone = tone;
        EngineText.Text = text;
        string tooltip = _engine is null ? text : $"{text}\n{U("Mount driver", "마운트 드라이버")} · {_engine.Lifetime.Status.Facts.Driver}";
        ToolTip.SetTip(EngineStatus, tooltip);
        AutomationProperties.SetName(EngineStatus, text);
    }

    /// <summary>
    /// The centred state column that replaces the Drives page while the engine is opening, not available, starting,
    /// stopped, blocked or saving pending uploads (docs/UI.md "Lock and engine states"). Rebuilt only when it changes.
    /// </summary>
    private Control? EngineCard()
    {
        if (_options.Demo) return Cached(null, () => null);
        if (_engine is null)
        {
            if (_operation is not null || !_loaded)
            {
                return Cached("opening", () =>
                {
                    var cancel = Ui.Button("State_Opening_Cancel", T("ui.common.cancel", U("Cancel", "취소")), "dialog");
                    cancel.Click += (_, _) => _operation?.Cancel();
                    return Ui.StateColumn(T("ui.nav.engine.busy", U("Drivio engine is starting", "Drivio 엔진 시작 중")),
                        T("ui.shell.engine.connecting", U("Connecting to the background engine…", "백그라운드 엔진에 연결하는 중…")), true, cancel);
                });
            }
            return Cached("unavailable" + _startError, () => UnavailableCard(_startError));
        }

        EngineStatus status = _engine.Lifetime.Status;
        if (status.IsSaving)
        {
            return Cached("saving", () => Ui.StateColumn(
                T("engine.shutdown.saving", U("Saving pending uploads…", "대기 중인 업로드 저장 중…")),
                T("engine.shutdown.block.reason", U("Drivio is saving pending uploads.", "Drivio가 대기 중인 업로드를 저장하고 있습니다.")), true));
        }
        switch (status.State)
        {
            case EngineReadyState.Starting:
                string stage = StageText(status.Stage);
                return Cached("starting" + stage, () => Ui.StateColumn(
                    T("ui.nav.engine.busy", U("Drivio engine is starting", "Drivio 엔진 시작 중")), stage, true));
            case EngineReadyState.ShuttingDown:
                return Cached("shutting", () => Ui.StateColumn(T("engine.state.shutting.down", U("Shutting down", "종료 중")), null, true));
            case EngineReadyState.Stopped:
                return Cached("stopped", () => UnavailableCard(T("engine.unavailable", U("The background engine could not be started.", "백그라운드 엔진을 시작하지 못했습니다."))));
            case EngineReadyState.Blocked:
                string problems = string.Join("\n", status.Problems.Select(problem => _text.GetText(problem)));
                return Cached("blocked" + problems, () =>
                {
                    var refresh = Ui.Button("State_Blocked_Refresh", T("ui.common.refresh", U("Refresh", "새로 고침")), "primary dialog");
                    refresh.Click += async (_, _) => await RunAsync(RefreshAsync, U("Refreshing", "새로 고치는 중"));
                    return Ui.StateColumn(T("engine.state.blocked", U("Started, but drives cannot be mounted", "시작했지만 드라이브를 마운트할 수 없음")), problems, false, refresh);
                });
            default:
                return Cached(null, () => null);
        }

        Control? Cached(string? key, Func<Control?> build)
        {
            if (key is not null && key == _engineCardKey && _engineCardCache is { } current) return current;
            _engineCardKey = key;
            _engineCardCache = build();
            return _engineCardCache;
        }
    }

    private Control UnavailableCard(string? detail)
    {
        var retry = Ui.Button("State_Unavailable_Retry", T("ui.common.retry", U("Retry", "다시 시도")), "primary dialog");
        retry.Click += async (_, _) => await RunAsync(RefreshAsync, U("Opening workspace", "작업 공간 여는 중"));
        return Ui.StateColumn(T("ui.nav.engine.unavailable", U("Drivio engine is not available", "Drivio 엔진을 사용할 수 없음")), detail, false, retry);
    }

    private string StageText(EngineStartStage stage) => stage switch
    {
        EngineStartStage.CheckingDriver => T("engine.stage.checking.driver", U("Checking the file-system driver…", "파일 시스템 드라이버 확인 중…")),
        EngineStartStage.LoadingConfiguration => T("engine.stage.loading.configuration", U("Reading the configuration…", "구성을 읽는 중…")),
        EngineStartStage.PreparingCache => T("engine.stage.preparing.cache", U("Preparing the cache…", "캐시 준비 중…")),
        EngineStartStage.OpeningSecretStore => T("engine.stage.opening.secret.store", U("Opening the sign-in data store…", "로그인 데이터 저장소 여는 중…")),
        EngineStartStage.CleaningStaleMounts => T("engine.stage.cleaning.stale.mounts", U("Cleaning up after the previous run…", "이전 실행 정리 중…")),
        EngineStartStage.ConnectingDrives => T("engine.stage.connecting.drives", U("Connecting drives…", "드라이브 연결 중…")),
        _ => T("engine.stage.completed", U("Done", "완료")),
    };

    /// <summary>Lock: the wizard and confirmation dialogs close, the lock page replaces every page.</summary>
    private void OnLocked()
    {
        _lockScope.Cancel();
        _lockScope.Dispose();
        _lockScope = new CancellationTokenSource();
        _drivesView.CloseCompactDetail();
        _editor?.CloseForLock();
    }

    internal async Task<(string? Message, bool Warning)> UnlockAsync(string pin)
    {
        (string? Message, bool Warning) outcome = (null, false);
        await RunAsync(async token =>
        {
            if (_engine is null || string.IsNullOrEmpty(pin)) return;
            UnlockResult result = await _engine.Lock.UnlockAsync(pin, token);
            if (_engine.Lock.Status.IsLocked)
            {
                outcome = (result.Outcome switch
                {
                    UnlockOutcome.WrongPin => TF("lock.screen.wrong.pin", U("Wrong PIN. Attempts left: {0}", "PIN이 틀렸습니다. 남은 시도: {0}"), result.RemainingFreeAttempts),
                    UnlockOutcome.LockedOut when result.RetryAfter is { } wait => TF("lock.screen.locked.out",
                        U("Too many wrong PINs. Try again in {0}.", "PIN을 너무 많이 틀렸습니다. {0} 후에 다시 시도하십시오."), _text.FormatDuration(wait)),
                    _ => U($"Could not unlock ({result.Outcome}).", $"잠금을 해제하지 못했습니다 ({result.Outcome})."),
                }, true);
            }
            else await RefreshAsync(token);
        }, null);
        return outcome;
    }

    private void HandleShortcut(object? sender, KeyEventArgs args)
    {
        if (_closing || args.Handled) return;
        KeyModifiers command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (args.KeyModifiers == command)
        {
            switch (args.Key)
            {
                case Key.D1 or Key.NumPad1 when DrivesNavigation.IsEffectivelyEnabled:
                    ShowPage(Page.Drives);
                    args.Handled = true;
                    break;
                case Key.D2 or Key.NumPad2 when ActivityNavigation.IsEffectivelyEnabled:
                    ShowPage(Page.Activity);
                    args.Handled = true;
                    break;
                case Key.D3 or Key.NumPad3 or Key.OemComma when SettingsNavigation.IsEffectivelyEnabled:
                    ShowPage(Page.Settings);
                    args.Handled = true;
                    break;
                case Key.D4 or Key.NumPad4 when ToolsNavigation.IsEffectivelyEnabled:
                    ShowPage(Page.Tools);
                    args.Handled = true;
                    break;
                case Key.N when CanAddDrive:
                    args.Handled = true;
                    _ = EditDriveAsync(null);
                    break;
                case Key.F when !IsLocked && Idle && _editor is null:
                    args.Handled = true;
                    ShowPage(Page.Drives);
                    if (_page == Page.Drives && _engineCard is null && _drives.Count > 0)
                    {
                        _drivesView.CloseCompactDetail();
                        _drivesView.FocusSearch();
                    }
                    break;
            }
        }
        else if (args.KeyModifiers == KeyModifiers.None)
        {
            switch (args.Key)
            {
                case Key.F5 when Idle && IsEnabled:
                    args.Handled = true;
                    _ = RefreshWorkspaceAsync();
                    break;
                case Key.Escape when _page == Page.Drives && _editor is null && !IsLocked && _drivesView.SearchHasFocus && _drivesView.ClearSearch():
                    args.Handled = true;
                    break;
                case Key.Escape when _page == Page.Drives && _editor is null && !IsLocked && _drivesView.IsCompactDetail:
                    args.Handled = true;
                    _drivesView.CloseCompactDetail();
                    break;
                case Key.F1:
                    args.Handled = true;
                    _ = OpenWorkspaceHelpAsync();
                    break;
            }
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ClientSizeProperty) UpdateCompact();
    }

    private void UpdateCompact()
    {
        if (_drivesView is null) return;
        SetCompact(ClientSize.Width < CompactWidth);
    }

    private void SetCompact(bool compact)
    {
        if (_compact == compact) return;
        _compact = compact;
        _drivesView.SetCompact(compact);
    }

    private static void SetTab(Button tab, string label, string tooltip)
    {
        if (tab.Content is Panel { Children: [TextBlock text, ..] }) text.Text = label;
        AutomationProperties.SetName(tab, label);
        ToolTip.SetTip(tab, tooltip);
    }

    // ----- Drive commands: the engine calls are the same as before the redesign (docs/UI-INVENTORY.md 11.1, 11.3). -----

    private DriveSnapshot Current(DriveSnapshot drive) =>
        _drives.FirstOrDefault(item => item.Definition.Id == drive.Definition.Id) ?? drive;

    /// <summary>The details panel's main button: disconnect a connected drive, otherwise connect or sign in.</summary>
    internal Task ToggleDriveAsync(DriveSnapshot drive)
    {
        drive = Current(drive);
        if (drive.Status.State == DriveState.Connected) return RunDriveAsync(drive, "disconnect");
        return DriveFacts.IsStable(drive.Status.State) ? RunDriveAsync(drive, "connect") : Task.CompletedTask;
    }

    /// <summary>Enter opens a connected drive or connects according to the general settings.</summary>
    internal Task DefaultActionAsync(DriveSnapshot drive)
    {
        drive = Current(drive);
        if (drive.Status.State == DriveState.Connected) return RunDriveAsync(drive, "open");
        return DriveFacts.IsStable(drive.Status.State) ? RunDriveAsync(drive, "connect") : Task.CompletedTask;
    }

    internal Task OpenDriveAsync(DriveSnapshot drive)
    {
        drive = Current(drive);
        return drive.Status.State == DriveState.Connected ? RunDriveAsync(drive, "open") : Task.CompletedTask;
    }

    internal Task OpenDriveRowAsync(DriveSnapshot drive)
    {
        drive = Current(drive);
        if (drive.Status.IsMounted) return RunDriveAsync(drive, "open");
        return DriveFacts.IsStable(drive.Status.State) ? RunDriveAsync(drive, "connect", openFileManager: true) : Task.CompletedTask;
    }

    /// <summary>
    /// The demo keeps the drive commands enabled, so its screens show the real enabled styling; a command answers with
    /// <see cref="ShowDemoMessage"/> and calls no engine.
    /// </summary>
    private bool AnswerDemo()
    {
        if (!_options.Demo) return false;
        if (Idle && !_closing) ShowDemoMessage();
        return true;
    }

    private Task RunDriveAsync(DriveSnapshot drive, string verb, bool? openFileManager = null) => AnswerDemo() ? Task.CompletedTask : RunAsync(async token =>
    {
        if (_engine is null) return;
        Guid id = drive.Definition.Id;
        EngineError? error = verb switch
        {
            "connect" => (await _engine.Drives.ConnectAsync(id, DriveConnectOptions.Default with { OpenFileManager = openFileManager }, token)).Error,
            "disconnect" => (await _engine.Drives.DisconnectAsync(id, null, token)).Error,
            "open" => (await _engine.Drives.OpenInFileManagerAsync(id, null, token)).Error,
            _ => throw new ArgumentOutOfRangeException(nameof(verb))
        };
        if (error is not null) SetMessage(_text.GetText(error), error: true);
        if (verb != "open") _drives = await _engine.Drives.GetDrivesAsync(token);
    }, U("Working on drive…", "드라이브 작업 중…"), renderPage: verb != "open");

    /// <summary>Bulk connect: one engine call per selected drive that can connect, one after another.</summary>
    internal Task ConnectDrivesAsync(IReadOnlyList<DriveSnapshot> drives) => AnswerDemo() ? Task.CompletedTask : RunAsync(async token =>
    {
        if (_engine is null) return;
        EngineError? first = null;
        foreach (DriveSnapshot drive in drives.Select(Current).Where(drive => DriveFacts.IsStable(drive.Status.State)))
        {
            EngineError? error = (await _engine.Drives.ConnectAsync(drive.Definition.Id, new DriveConnectOptions { Interactive = true }, token)).Error;
            first ??= error;
        }
        if (first is not null) SetMessage(_text.GetText(first), error: true);
        _drives = await _engine.Drives.GetDrivesAsync(token);
    }, U("Working on drives…", "드라이브 작업 중…"));

    /// <summary>Bulk disconnect: one engine call per selected connected drive, one after another.</summary>
    internal Task DisconnectDrivesAsync(IReadOnlyList<DriveSnapshot> drives) => AnswerDemo() ? Task.CompletedTask : RunAsync(async token =>
    {
        if (_engine is null) return;
        EngineError? first = null;
        foreach (DriveSnapshot drive in drives.Select(Current).Where(drive => drive.Status.State == DriveState.Connected))
        {
            EngineError? error = (await _engine.Drives.DisconnectAsync(drive.Definition.Id, null, token)).Error;
            first ??= error;
        }
        if (first is not null) SetMessage(_text.GetText(first), error: true);
        _drives = await _engine.Drives.GetDrivesAsync(token);
    }, U("Working on drives…", "드라이브 작업 중…"));

    /// <summary>Bulk remove: each drive asks for its own confirmation, as a single remove does.</summary>
    internal async Task RemoveDrivesAsync(IReadOnlyList<DriveSnapshot> drives)
    {
        if (AnswerDemo()) return;
        foreach (DriveSnapshot drive in drives.Select(Current).Where(drive => DriveFacts.IsStable(drive.Status.State)).ToList())
        {
            if (_closing || IsLocked) return;
            await RemoveDriveAsync(drive);
        }
    }

    internal async Task RemoveDriveAsync(DriveSnapshot drive)
    {
        drive = Current(drive);
        if (!DriveFacts.IsStable(drive.Status.State) || AnswerDemo()) return;
        if (_engine is null || _operation is not null) return;
        bool confirmed;
        try
        {
            confirmed = await ConfirmRemoveAsync(drive.Definition.Name);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (!confirmed || IsLocked) return;
        await RunAsync(async token =>
        {
            var result = await _engine.Drives.RemoveAsync(drive.Definition.Id, null, token);
            if (result.Error is { } error) SetMessage(_text.GetText(error), error: true);
            _drives = await _engine.Drives.GetDrivesAsync(token);
        }, T("drive.activity.deleting", U("Removing…", "제거하는 중…")));
    }

    /// <summary>The remove confirmation: a warning dialog whose default and focus are Cancel.</summary>
    private Task<bool> ConfirmRemoveAsync(string name) =>
        BasicDialog.ConfirmAsync(this, T("ui.drives.remove.confirm.title", U("Remove drive", "드라이브 삭제")),
            TF("ui.drives.remove.confirm.text", U("Remove the saved configuration and local cache for {0}?", "{0}의 저장된 설정 및 로컬 캐시를 삭제하시겠습니까?"), name),
            T(DriveStringKeys.Commands.Remove, U("Remove", "삭제")), _lockScope.Token, StatusTone.Warning, safeDefault: true);

    /// <summary>Opens the add or edit wizard in place of the Drives content (docs/UI.md "Add and edit drive").</summary>
    internal Task EditDriveAsync(DriveDefinition? definition) => EditDriveAsync(definition, _engine?.Lifetime.Status.Facts);

    /// <param name="facts">The machine facts whose policy shapes the storage list; the smoke run passes its own.</param>
    /// <remarks>
    /// A connected drive opens read-only, as in the Windows client: its settings can be seen but are saved only from
    /// a stable state, because <c>Drives.UpdateAsync</c> is called without update options (docs/UI-INVENTORY.md 13, 48).
    /// Busy drives (connecting, disconnecting) do not open.
    /// </remarks>
    private Task EditDriveAsync(DriveDefinition? definition, MachineFacts? facts)
    {
        if (!Idle || _editor is not null || IsLocked || (_engine is null && !_options.Demo)) return Task.CompletedTask;
        DriveState? state = definition is null ? null
            : _drives.FirstOrDefault(drive => drive.Definition.Id == definition.Id)?.Status.State;
        if (state is { } current && !DriveFacts.CanEdit(current)) return Task.CompletedTask;
        _drivesView.CloseCompactDetail();
        _editor = new DriveEditorPage(this, _engine, definition, facts, readOnly: state == DriveState.Connected);
        _page = Page.Drives;
        SetMessage(null);
        Render();
        _editor.FocusFirst();
        return Task.CompletedTask;
    }

    /// <summary>The wizard closed (saved, cancelled or locked): back to the drives, then the list is read again as before.</summary>
    internal async void OnEditorClosed(DriveEditorPage editor, bool saved)
    {
        if (!ReferenceEquals(_editor, editor)) return;
        _editor = null;
        if (_closing) return;
        Render();
        Dispatcher.UIThread.Post(_drivesView.FocusSelectedRow, DispatcherPriority.Background);
        if (_engine is not null)
            await RunAsync(async token => { _drives = await _engine.Drives.GetDrivesAsync(token); }, null);
    }

    // ----- Demo data and the smoke run (--demo, --smoke). -----

    private IReadOnlyList<DriveSnapshot> DemoDrives()
    {
        bool windows = OperatingSystem.IsWindows();
        string root = windows ? @"C:\Users\Public\Drivio Mounts" : "/home/demo/Drivio Mounts";
        char separator = windows ? '\\' : '/';
        const long gigabyte = 1024L * 1024 * 1024;
        DriveMountOptions Mount(char letter, string folder) => windows
            ? new DriveMountOptions { Target = MountTargetKind.DriveLetter, Letter = letter }
            : new DriveMountOptions { Target = MountTargetKind.Folder, FolderPath = string.Join(separator, root, folder) };

        DriveDefinition team = Demo(StorageKeys.WebDav, U("Team share", "팀 공유"), Mount('R', "Team share"),
            new() { [FieldKeys.Host] = "files.example.com", [FieldKeys.UserName] = "team", [FieldKeys.Path] = "/shared/documents" });
        team = team with { Behavior = team.Behavior with { ConnectAtStart = true, ReadOnly = true } };
        DriveDefinition build = Demo(StorageKeys.Sftp, U("Build server", "빌드 서버"), Mount('S', "Build server"),
            new() { [FieldKeys.Host] = "build.example.net", [FieldKeys.Port] = "2222", [FieldKeys.UserName] = "deploy", [FieldKeys.Path] = "/srv/builds" });
        DriveDefinition archive = Demo(StorageKeys.GoogleDrive, U("Personal archive", "개인 보관함"), Mount('T', "Personal archive"), []);
        string longPath = string.Join(separator, root, "Marketing and Communications", "Product launch 2026", "Shared asset library (final approved versions only)");
        DriveDefinition marketing = Demo(StorageKeys.AmazonS3, U("Marketing and communications shared asset library for the 2026 product launch campaign",
                "2026년 제품 출시 캠페인을 위한 마케팅 및 커뮤니케이션 공유 자산 라이브러리"),
            new DriveMountOptions { Target = MountTargetKind.Folder, FolderPath = longPath },
            new() { [FieldKeys.Bucket] = "launch-2026-shared-assets" });
        marketing = marketing with { Behavior = marketing.Behavior with { ConnectAtStart = true, ReadOnly = true } };
        DriveDefinition photos = Demo(StorageKeys.Dropbox, U("Photos", "사진"), Mount('V', "Photos"), []);
        DriveDefinition contracts = Demo(StorageKeys.WebDav, U("Client contracts", "고객 계약서"), Mount('U', "Client contracts"),
            new() { [FieldKeys.Host] = "dav.example.org", [FieldKeys.UserName] = "legal", [FieldKeys.Path] = "/contracts" });

        return
        [
            Connected(team, 'R', 50 * gigabyte, (long)(12.4 * gigabyte), "team@files.example.com"),
            new DriveSnapshot(build, new DriveStatus { DriveId = build.Id, State = DriveState.Disconnected }),
            new DriveSnapshot(archive, new DriveStatus { DriveId = archive.Id, State = DriveState.SignInRequired }),
            Connected(marketing, null, 1024 * gigabyte, 862 * gigabyte, "launch-team@example.com"),
            new DriveSnapshot(photos, new DriveStatus { DriveId = photos.Id, State = DriveState.Connecting, Stage = DriveConnectStage.Authenticating }),
            new DriveSnapshot(contracts, new DriveStatus
            {
                DriveId = contracts.Id,
                State = DriveState.Error,
                Error = new EngineError { Kind = EngineErrorKind.NetworkUnavailable, DriveId = contracts.Id, OccurredUtc = DateTimeOffset.UtcNow.AddMinutes(-12) },
            }),
        ];

        DriveSnapshot Connected(DriveDefinition drive, char? letter, long total, long used, string account)
        {
            string rootPath = letter is { } value ? $"{value}:\\" : drive.Mount.FolderPath ?? string.Empty;
            return new DriveSnapshot(drive, new DriveStatus
            {
                DriveId = drive.Id,
                State = DriveState.Connected,
                Mount = new DriveMountInfo { Kind = drive.Mount.Kind, Letter = letter, FolderPath = letter is null ? drive.Mount.FolderPath : null, RootPath = rootPath, MountedUtc = DateTimeOffset.UtcNow },
                Space = new SpaceInfo(total, used, total - used),
                Account = new AccountInfo { DisplayName = account },
                ConnectedSinceUtc = DateTimeOffset.UtcNow.AddHours(-3),
            });
        }
    }

    private static DriveDefinition Demo(string provider, string name, DriveMountOptions mount, Dictionary<string, string?> settings)
    {
        DriveDefinition drive = DriveDefinition.CreateNew(StorageCatalog.All.Single(item => item.Key == provider), name, DateTimeOffset.UtcNow)
            with { Mount = mount };
        return settings.Count > 0 ? drive.WithSettings(settings) : drive;
    }

    private IReadOnlyList<EngineNotice> DemoNotices()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return
        [
            new EngineNotice
            {
                Sequence = 1, Kind = EngineNoticeKind.DriveConnected, TimestampUtc = now.AddHours(-3), Severity = NotificationSeverity.Information,
                MessageKey = EngineNotice.GetMessageKey(EngineNoticeKind.DriveConnected),
                Arguments = new Dictionary<string, string> { ["drive.name"] = U("Team share", "팀 공유"), ["mount.point"] = "R:\\" },
            },
            new EngineNotice
            {
                Sequence = 2, Kind = EngineNoticeKind.ConnectivityLost, TimestampUtc = now.AddMinutes(-20), Severity = NotificationSeverity.Warning,
                MessageKey = EngineNotice.GetMessageKey(EngineNoticeKind.ConnectivityLost),
            },
            new EngineNotice
            {
                Sequence = 3, Kind = EngineNoticeKind.DriveConnectFailed, TimestampUtc = now.AddMinutes(-12), Severity = NotificationSeverity.Error,
                MessageKey = EngineNotice.GetMessageKey(EngineNoticeKind.DriveConnectFailed),
                Arguments = new Dictionary<string, string> { ["drive.name"] = U("Client contracts", "고객 계약서") },
            },
        ];
    }

    /// <summary>
    /// --demo --smoke: visits Drives (wide, compact, details in place), the wizard's steps for WebDAV and for a storage
    /// with a choice field, edit (also read-only for a connected drive), Settings, Activity, Tools and the lock page,
    /// and checks search, filter, sorting, selection, the wizard's save rules and rows, the language's text rules and
    /// keyboard entry into a settings category, then exits 0 or 1.
    /// </summary>
    private async Task<int> RunSmokeAsync()
    {
        var failures = new List<string>();
        void Check(bool ok, string what)
        {
            if (!ok) failures.Add(what);
        }
        async Task Settle() => await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        Control? Find(string automationId) => this.GetVisualDescendants().OfType<Control>()
            .FirstOrDefault(control => AutomationProperties.GetAutomationId(control) == automationId);
        bool Has(params string[] automationIds) => automationIds.All(id => Find(id) is not null);
        string? PeerName(string automationId) => Find(automationId) is { } found ? ControlAutomationPeer.CreatePeerForElement(found).GetName() : null;
        KeyModifiers command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        void Press(Key key, KeyModifiers modifiers = KeyModifiers.None) =>
            RaiseEvent(new KeyEventArgs { RoutedEvent = KeyDownEvent, Key = key, KeyModifiers = modifiers, Source = this });
        string suffix = $"{(_options.Theme?.ToString() ?? "system").ToLowerInvariant()}-{_options.Language ?? "system"}";

        // --capture: a PNG of the window (or of a dialog) as it is now, rendered in process at the window's scale.
        async Task Capture(string name, Window? window = null)
        {
            if (_options.Capture is not { } folder) return;
            window ??= this;
            await Settle();
            await Task.Delay(300);
            await Settle();
            Directory.CreateDirectory(folder);
            double scale = window.RenderScaling;
            var size = new PixelSize(Math.Max(1, (int)Math.Ceiling(window.ClientSize.Width * scale)), Math.Max(1, (int)Math.Ceiling(window.ClientSize.Height * scale)));
            using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(size, new Vector(96 * scale, 96 * scale));
            bitmap.Render(window);
            bitmap.Save(Path.Combine(folder, $"{name}-{suffix}.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        }

        try
        {
            // Text rules of the language: Korean words stay whole at line ends; the emphasis weight is Bold where the
            // script has no 600 weight.
            bool korean = _text.Culture.TwoLetterISOLanguageName == "ko";
            Check(WordWrap.KeepWords == korean, "keep-all follows the language");
            Check(WordWrap.Apply("보안 연결") == (korean ? "보\u2060안 연\u2060결" : "보안 연결") && WordWrap.Strip(WordWrap.Apply("보안 연결")) == "보안 연결",
                "Korean words break at spaces only");
            if (korean) Check(HeadingWeight == FontWeight.Bold, "Korean emphasis is Bold");
            else if (_text.Culture.TwoLetterISOLanguageName == "en") Check(HeadingWeight == FontWeight.SemiBold, "Latin emphasis is SemiBold");

            // Drives, wide.
            Check(_options.Demo && _drives.Count == 6, "six demo drives");
            SetCompact(false);
            ShowPage(Page.Drives);
            await Settle();
            Check(PageContent.Content == _drivesView.Root, "drives page");
            Check(StatusDrives.Text?.Contains('6') == true, "status bar counts");
            Check(Has("Nav_Drives", "Nav_Tools", "Status_Drives", "Status_Engine", "Status_Engine_Text", "Status_Message_Cancel", "Drive_Filter",
                "Drive_Search", "Drive_NoMatch", "Drive_NoMatch_Text", "State_Empty_Add", "DriveDetail_Subtitle", "DriveDetail_MountPoint",
                "DriveDetail_Account", "DriveDetail_Options"), "automation ids as in the Windows client");

            // Placeholders are the only label of the search boxes: TextSecondary, not TextDisabled (WCAG 1.4.3).
            Check(this.TryFindResource("TextControlPlaceholderForeground", ActualThemeVariant, out object? placeholder)
                && this.TryFindResource("TextSecondaryBrush", ActualThemeVariant, out object? secondary)
                && placeholder is ISolidColorBrush placeholderBrush && secondary is ISolidColorBrush secondaryBrush
                && placeholderBrush.Color == secondaryBrush.Color, "placeholders in the secondary text colour");

            DriveSnapshot longDrive = _drives.First(drive => drive.Definition.StorageKey == StorageKeys.AmazonS3);
            _drivesView.Select(longDrive.Definition.Id);
            Check(_drivesView.SelectedDrive?.Definition.Id == longDrive.Definition.Id, "selection of the long drive");
            Render();
            Check(_drivesView.SelectedDrive?.Definition.Id == longDrive.Definition.Id, "selection survives a refresh");
            _drivesView.SearchText = longDrive.Definition.Name[..12];
            Check(_drivesView.VisibleCount == 1, "search by name");
            _drivesView.SearchText = "build.example.net";
            Check(_drivesView.VisibleCount == 1, "search by remote address");
            _drivesView.SearchText = string.Empty;
            _drivesView.Filter = DriveFilter.Attention;
            Check(_drivesView.VisibleCount == 2, "filter: needs attention");
            _drivesView.Filter = DriveFilter.Connected;
            Check(_drivesView.VisibleCount == 2, "filter: connected");
            _drivesView.Filter = DriveFilter.NotConnected;
            Check(_drivesView.VisibleCount == 2, "filter: not connected");
            _drivesView.Filter = DriveFilter.All;
            Check(_drivesView.VisibleCount == 6, "filter: all");
            IReadOnlyList<Guid> manual = _drivesView.VisibleOrder;
            _drivesView.SortBy(DriveSortColumn.Name);
            IReadOnlyList<Guid> byName = _drivesView.VisibleOrder;
            Check(byName.SequenceEqual(_drives.OrderBy(drive => drive.Definition.Name, StringComparer.Create(_text.Culture, true)).Select(drive => drive.Definition.Id)), "sort by name");
            _drivesView.SortBy(DriveSortColumn.Name);
            Check(_drivesView.VisibleOrder.SequenceEqual(byName.Reverse()), "sort by name, reversed");
            _drivesView.SortBy(DriveSortColumn.Name);
            Check(_drivesView.VisibleOrder.SequenceEqual(manual), "third click returns to the engine order");
            await Settle();
            await Task.Delay(100);
            Check(_drivesView.RealizedCount == 6, $"rows laid out after search, filter and sort ({_drivesView.RealizedCount})");
            _drivesView.SelectAll();
            Check(_drivesView.SelectedDrive is null, "several selected");
            await Capture("drives-several");
            _drivesView.Select(_drives[^1].Definition.Id);
            await Capture("drives-details-error");
            _drivesView.Select(_drives[0].Definition.Id);
            await Capture("drives-wide");
            // Details: a focused value is announced with its label; from 80 % the used line gives the percentage, so the
            // amber or red bar is not the only sign of a nearly full drive.
            string mountLabel = T("ui.drives.detail.mount.point", U("Mount point", "마운트 위치"));
            Check(PeerName("DriveDetail_MountPoint") is { } mountName && mountName.StartsWith(mountLabel + ": ", StringComparison.Ordinal)
                && mountName.Contains("R:", StringComparison.Ordinal), "details: a value carries its label");
            _drivesView.Select(longDrive.Definition.Id);
            await Settle();
            await Capture("drives-details-full");
            string percent = 0.84.ToString("P0", _text.Culture);
            Check(PeerName("DriveDetail_Used")?.Contains(percent, StringComparison.Ordinal) == true
                && (Find("DriveDetail_Used") as TextBlock)?.Text?.Contains(percent, StringComparison.Ordinal) == true,
                "details: a nearly full drive shows its percentage");
            _drivesView.Select(_drives[0].Definition.Id);

            // Drives, compact, and the details in place. A capture run narrows the real window.
            double wideWidth = Width;
            if (_options.Capture is not null)
            {
                Width = 720;
                await Task.Delay(300);
                await Settle();
            }
            SetCompact(true);
            Render();
            await Settle();
            await Capture("drives-compact");
            _drivesView.Select(_drives[^1].Definition.Id);
            _drivesView.ShowCompactDetail();
            Check(_drivesView.IsCompactDetail, "compact details");
            await Capture("drives-compact-details");
            Check(_drivesView.CloseCompactDetail() && !_drivesView.IsCompactDetail, "back from compact details");
            if (_options.Capture is not null)
            {
                Width = wideWidth;
                await Task.Delay(300);
                await Settle();
            }
            SetCompact(false);

            // Wizard: the storage list grouped by what the user needs, WebDAV through every step, then a storage with a
            // choice field.
            await EditDriveAsync(null);
            Check(_editor is not null && PageContent.Content == _editor.Root, "wizard opens in place");
            if (_editor is { } wizard)
            {
                Check(wizard.PreviewInitialized, "wizard preview");
                bool rtl = FlowDirection == FlowDirection.RightToLeft;
                Check(wizard.ArrowsForTest.Back?.StartsWith('‹') == true && wizard.ArrowsForTest.Next?.EndsWith('›') == true
                    && wizard.ArrowsForTest.Crumb == (rtl ? "ChevronLeft" : "ChevronRight"), "logical arrows, mirrored by the bidi algorithm only");
                Check(wizard.Steps.SequenceEqual([EditorStep.Storage, EditorStep.Connection, EditorStep.Mount, EditorStep.Options]), "four steps when adding");
                Check(wizard.CurrentStep == EditorStep.Storage && wizard.IsStepShown(EditorStep.Storage), "wizard starts at Storage");
                Check(!wizard.GoToForTest(EditorStep.Connection), "steps locked until a storage is chosen");
                Check(wizard.VisibleGroupCountForTest == 4, "four storage groups");
                Check(wizard.GroupHeadingsForTest, "storage groups are headings, not unavailable options");
                await Settle();
                Check(Has("DriveForm_Step_Storage", "DriveForm_Step_Options", "Page_DriveForm_Title", "Page_DriveForm_Back"), "wizard ids as in the Windows client");
                Check(wizard.GroupForTest(StorageNeed.Browser).Contains(StorageKeys.GoogleDrive), "Google Drive under browser sign-in");
                Check(wizard.GroupForTest(StorageNeed.Account).Contains("mega"), "MEGA under account and password");
                Check(wizard.GroupForTest(StorageNeed.Server).Contains(StorageKeys.WebDav) && wizard.GroupForTest(StorageNeed.Server).Contains(StorageKeys.Sftp), "WebDAV and SFTP under server address");
                Check(wizard.GroupForTest(StorageNeed.Keys).Contains(StorageKeys.AmazonS3), "Amazon S3 under access keys");
                await Capture("wizard-1-storage");
                wizard.SetGallerySearchForTest("dav");
                Check(wizard.GroupForTest(StorageNeed.Server).Contains(StorageKeys.WebDav) && wizard.GroupForTest(StorageNeed.Keys).Count == 0, "search filters across groups");
                Check(wizard.EscapeClearsSearchForTest() && ReferenceEquals(_editor, wizard), "Esc in the storage search clears it, the wizard stays");
                wizard.SetGallerySearchForTest(string.Empty);
                await Settle();
                await Task.Delay(100);
                Check(wizard.GalleryRealizedForTest, "storage list laid out again after a search");
                Check(wizard.ChooseStorageForTest(StorageKeys.Sftp) && wizard.GoToForTest(EditorStep.Connection), "SFTP connection step");
                Check(wizard.FieldStateForTest(FieldKeys.SftpPathFromHome) == (true, true, false), "SFTP login-folder option is available");
                wizard.SetFieldForTest(FieldKeys.Host, "files.example.com");
                wizard.SetFieldForTest(FieldKeys.Path, "EXAMPLE");
                Check(wizard.AddressPreviewForTest == "sftp://files.example.com/EXAMPLE", "SFTP starts with existing path semantics");
                wizard.SetFieldForTest(FieldKeys.SftpPathFromHome, "true");
                Check(wizard.AddressPreviewForTest == "sftp://files.example.com/~/EXAMPLE", "SFTP previews the login-relative path");
                Check(wizard.GoToForTest(EditorStep.Storage), "return to storage selection");
                Check(wizard.ChooseStorageForTest(StorageKeys.WebDav), "choose WebDAV");
                Check(wizard.CurrentStep == EditorStep.Storage, "choosing a storage does not leave the Storage step");
                await Capture("wizard-1-storage-chosen");
                Check(wizard.GoToForTest(EditorStep.Connection) && wizard.IsStepShown(EditorStep.Connection), "WebDAV: Connection step");
                Check(wizard.StepNameForTest(EditorStep.Storage).Contains(T("transfer.import.step.completed", U("Done", "완료")), StringComparison.Ordinal),
                    "a finished step says so in its name");
                Check(wizard.SetFieldForTest(FieldKeys.Host, "files.example.com"), "WebDAV: host field");
                wizard.SetFieldForTest(FieldKeys.UserName, "team");
                Check(wizard.AddressPreviewForTest?.Contains("files.example.com", StringComparison.Ordinal) == true,
                    "WebDAV: connection fields update the address preview");
                int secureRow = wizard.RowOfFieldForTest(FieldKeys.Secure);
                Check(secureRow >= 0 && secureRow == wizard.RowOfFieldForTest(FieldKeys.Host) && secureRow == wizard.RowOfFieldForTest(FieldKeys.Port),
                    "WebDAV: scheme, host and port on one row");
                Check(wizard.RowOfFieldForTest(FieldKeys.UserName) >= 0 && wizard.RowOfFieldForTest(FieldKeys.UserName) == wizard.RowOfFieldForTest(FieldKeys.Password),
                    "WebDAV: user name and password on one row");
                await Capture("wizard-2-connection");
                Check(wizard.GoToForTest(EditorStep.Mount) && wizard.IsStepShown(EditorStep.Mount), "WebDAV: Mount step");
                await Capture("wizard-3-mount");
                Check(wizard.GoToForTest(EditorStep.Options) && wizard.IsStepShown(EditorStep.Options), "WebDAV: Options step");
                await Capture("wizard-4-options");
                if (_options.Capture is not null)
                {
                    // The discard confirmation: captured, then closed without discarding.
                    Task closing = wizard.RequestCloseAsync();
                    await Task.Delay(500);
                    if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime
                        && lifetime.Windows.FirstOrDefault(window => !ReferenceEquals(window, this) && window.IsVisible) is { } dialog)
                    {
                        await Capture("dialog-discard", dialog);
                        dialog.Close();
                    }
                    await closing;
                    Check(_editor is not null, "the wizard stays open when the discard question is declined");
                }
                Check(wizard.GoToForTest(EditorStep.Storage) && wizard.ChooseStorageForTest(StorageKeys.WebDav), "back to Storage keeps the storage");
                Check(wizard.GoToForTest(EditorStep.Mount), "back to Mount");
                wizard.SetFolderForTest(OperatingSystem.IsWindows() ? @"C:\Mounts\Team" : "/home/demo/Mounts/Team");
                wizard.SetAdvancedDownloadForTest(12);
                DriveDraft? draft = wizard.ReadDraftForTest();
                Check(draft?.Definition.Settings.GetValueOrDefault(FieldKeys.Host) == "files.example.com", "a value from a step not shown is saved");
                Check(draft?.Definition.Advanced.Bandwidth is { LimitDownload: true, DownloadMegabytesPerSecond: 12 },
                    "a download limit is saved while the Options step is hidden");

                // Rule state, not layout, decides what is saved (inventory hazard 43).
                string? advanced = wizard.FieldKeys.FirstOrDefault(key => wizard.FieldStateForTest(key) is { Advanced: true, Visible: true, Enabled: true }
                    && StorageCatalog.All.Single(item => item.Key == StorageKeys.WebDav).GetField(key) is { Kind: ProviderFieldKind.Text or ProviderFieldKind.Number, IsSecret: false });
                if (advanced is not null)
                {
                    wizard.SetFieldForTest(advanced, "7");
                    Check(wizard.ReadDraftForTest()?.Definition.Settings.GetValueOrDefault(advanced) == "7", "a value of the Options step is saved from another step");
                    Check(wizard.OptionsShowFieldsForTest, "Options step shows the advanced fields");
                }
                string? hidden = wizard.FieldKeys.FirstOrDefault(key => wizard.FieldStateForTest(key) is { Visible: false }
                    && StorageCatalog.All.Single(item => item.Key == StorageKeys.WebDav).GetField(key) is { Kind: ProviderFieldKind.Text, IsSecret: false });
                if (hidden is not null)
                {
                    wizard.SetFieldForTest(hidden, "rule-hidden");
                    if (wizard.FieldStateForTest(hidden) is { Visible: false })
                        Check(wizard.ReadDraftForTest()?.Definition.Settings.GetValueOrDefault(hidden) != "rule-hidden", "a value hidden by the provider rules is not saved");
                }
                if (OperatingSystem.IsWindows())
                {
                    wizard.SetScopeForTest(everyone: false, share: true, "team");
                    draft = wizard.ReadDraftForTest();
                    Check(draft?.Definition.Mount.LanShare is null && draft?.Definition.Behavior.ConnectAtBoot == false, "LAN share and boot are not saved for Only me");
                    wizard.SetScopeForTest(everyone: true, share: true, "team");
                    Check(wizard.ReadDraftForTest()?.Definition.Mount.LanShare?.ShareName == "team", "LAN share is saved for Everyone with a folder");
                    wizard.SetScopeForTest(everyone: false, share: false, null);
                }

                ProviderDescriptor? withChoice = StorageCatalog.All.FirstOrDefault(item => item.IsInGallery && item.Key != StorageKeys.WebDav
                    && item.Fields.Any(field => field.IsPersisted && field.Kind == ProviderFieldKind.Choice && !field.IsAdvanced && field.Group != ProviderFieldGroup.Advanced));
                Check(withChoice is not null && wizard.GoToForTest(EditorStep.Storage) && wizard.ChooseStorageForTest(withChoice.Key), "choose a storage with a choice field");
                Check(wizard.GoToForTest(EditorStep.Connection) && wizard.FieldKeys.Any(), "choice storage: Connection step");
                await Capture("wizard-2-connection-choice");
                Check(wizard.GoToForTest(EditorStep.Mount), "choice storage: Mount step");
                Check(wizard.GoToForTest(EditorStep.Options), "choice storage: Options step");
                Check(wizard.GoToForTest(EditorStep.Storage) && wizard.ChooseStorageForTest(StorageKeys.GoogleDrive) &&
                    wizard.GoToForTest(EditorStep.Connection) && wizard.SetFieldForTest(FieldKeys.Location, ChoiceValues.LocationFolder),
                    "Google Drive: connection shows the remote folder choice");
                Check(await wizard.OpenRemoteFolderForTestAsync(FieldKeys.Folder), "remote folder picker opens in place");
                await Capture("wizard-remote-folder");
                Check(wizard.SelectFirstRemoteFolderForTest() && RemoteFolderLink.TryParse(
                    wizard.ReadDraftForTest()?.Definition.Settings.GetValueOrDefault(FieldKeys.Folder), out _),
                    "choosing a folder returns a remote folder link to the draft");
                wizard.DisposePreview();
                wizard.CloseForLock();
            }
            Check(_editor is null && PageContent.Content == _drivesView.Root, "wizard closes back to the drives");

            await EditDriveAsync(_drives[1].Definition);
            if (_editor is { } edit)
            {
                Check(edit.Steps.SequenceEqual([EditorStep.Connection, EditorStep.Mount, EditorStep.Options]) && edit.CurrentStep == EditorStep.Connection,
                    "edit opens at Connection without a Storage step");
                Check(edit.PreviewInitialized, "edit preview");
                Check(edit.FooterForTest == (false, false, true, false) && edit.EditActionsForTest,
                    "edit: OK, Apply, Connect and Cancel, no step counter");
                await Settle();
                Check(edit.EditActionsForTest, "initializing editor inputs leaves Apply disabled");
                await Capture("wizard-edit");
                Check(edit.EditActionsForTest, "opening the editor without changes keeps Apply disabled");
                edit.CloseForLock();
            }
            Check(_editor is null, "edit closes");
            await EditDriveAsync(_drives[0].Definition);
            if (_editor is { } connected)
            {
                Check(connected.IsReadOnly && connected.PreviewInitialized && connected.EditActionsForTest,
                    "a connected drive opens read-only with Disconnect available");
                await Capture("wizard-edit-connected");
                connected.CloseForLock();
            }
            Check(_editor is null, "read-only edit closes");

            // Machine policy, applied to the storage list as the WPF gallery applies it.
            string[] everyKind = [.. StorageCatalog.All.Select(item => item.Key)];
            MachineFacts Managed(MachinePolicy? policy, IReadOnlyList<string>? kinds = null) =>
                new() { ImplementedStorageKeys = kinds ?? everyKind, GatheredUtc = DateTimeOffset.UtcNow, Policy = policy };
            IReadOnlyList<string> Keys(IReadOnlyList<StorageChoice> choices) => [.. choices.Select(choice => choice.Descriptor.Key)];
            IReadOnlyList<StorageChoice> unmanaged = DriveFacts.StorageChoices(null);
            Check(unmanaged.Count == StorageCatalog.All.Count(item => item.IsInGallery) && unmanaged.All(choice => choice.IsAvailable),
                "without facts every gallery kind is offered");
            Check(Keys(DriveFacts.StorageChoices(Managed(null))).SequenceEqual(Keys(unmanaged)), "no policy hides nothing");
            Check(Keys(DriveFacts.StorageChoices(Managed(null, [StorageKeys.WebDav]))).SequenceEqual([StorageKeys.WebDav]),
                "a kind the engine cannot serve is left out");
            var policy = new MachinePolicy
            {
                ShowBusinessTab = false,
                ShowRetiredKinds = true,
                StorageKinds = new Dictionary<string, StorageKindPolicy>
                {
                    [StorageKeys.Sftp] = new() { Disabled = true },
                    [StorageKeys.AmazonS3] = new() { Hidden = true },
                },
            };
            IReadOnlyList<StorageChoice> managed = DriveFacts.StorageChoices(Managed(policy));
            Check(managed.Count > 0 && managed.All(choice => choice.Descriptor.Category != ProviderCategory.Business), "policy hides a category");
            Check(!Keys(managed).Contains(StorageKeys.AmazonS3), "policy hides a kind");
            Check(managed.SingleOrDefault(choice => choice.Descriptor.Key == StorageKeys.Sftp) is { IsAvailable: false }, "policy disables a kind");
            Check(StorageCatalog.All.Where(item => item.IsImplementable && item.Category != ProviderCategory.Business
                    && item.Visibility is ProviderVisibility.Hidden or ProviderVisibility.Legacy && item.Key != StorageKeys.AmazonS3)
                .All(item => Keys(managed).Contains(item.Key)), "policy shows the retired kinds");
            Check(!Keys(DriveFacts.StorageChoices(Managed(policy with { ShowRetiredKinds = false }))).Any(key => StorageCatalog.Find(key) is { IsInGallery: false }),
                "retired kinds stay hidden by default");
            Check(DriveFacts.StorageChoices(Managed(new MachinePolicy { HideAllStorageTabs = true })).Count == 0, "policy hides the whole gallery");
            await EditDriveAsync(null, Managed(policy));
            if (_editor is { } governed)
            {
                governed.SetGallerySearchForTest("ftp");
                await Capture("wizard-1-storage-policy");
                Check(!governed.ChooseStorageForTest(StorageKeys.Sftp) && governed.GroupForTest(StorageNeed.Server).Contains(StorageKeys.Sftp),
                    "a disabled storage is listed but cannot be chosen");
                governed.CloseForLock();
            }
            await EditDriveAsync(null, Managed(new MachinePolicy { HideAllStorageTabs = true }));
            if (_editor is { } closed)
            {
                Check(closed.VisibleGroupCountForTest == 0, "no storage list when the policy hides the gallery");
                await Capture("wizard-1-storage-policy-none");
                closed.CloseForLock();
            }
            Check(_editor is null, "policy wizards close");

            ShowPage(Page.Settings);
            await Settle();
            Check(_page == Page.Settings && PageContent.Content is Control, "settings page");
            Check(Has("Settings_Status", "Settings_Index_Language", "Settings_Section_Language",
                "Settings_Index_Update", "Settings_Section_Update", "Settings_Update_Check"), "settings and update ids");
            await Capture("settings");
            // Keyboard: choosing a category in the list and pressing Tab enters that category (not General again).
            if (_settingsIndex is { ItemCount: 4 } index && index.Items[2] is ListBoxItem { Tag: Control cache })
            {
                index.SelectedIndex = 2;
                index.Focus(NavigationMethod.Tab);
                await Settle();
                index.RaiseEvent(new KeyEventArgs { RoutedEvent = KeyDownEvent, Key = Key.Tab, KeyModifiers = KeyModifiers.None, Source = index });
                await Settle();
                Check(FocusManager?.GetFocusedElement() is Visual focused && cache.IsVisualAncestorOf(focused), "Tab from the category list enters the category");
            }
            else Check(false, "settings category list");
            ShowPage(Page.Activity);
            await Settle();
            Check(Has("Page_Monitor", "Monitor_Transfers", "Monitor_Tab_Transfers", "Monitor_Tab_PendingUploads", "Monitor_Tab_Notices", "Monitor_Tab_Activity"),
                "activity tabs and transfers table");
            await Capture("activity-transfers");
            _activityPage.SelectForSmoke("PendingUploads");
            await Settle();
            Check(Has("Monitor_RetryAll", "Monitor_PendingUploads", "Monitor_UploadsSummary"), "activity pending upload commands");
            Check(_activityPage.AddUploadForSmoke(PendingUploadState.Queued) == 2, "live pending upload row is inserted");
            await Settle();
            Check(_activityPage.AddUploadForSmoke(PendingUploadState.Uploading) == 2, "live pending upload row is updated");
            await Settle();
            Check(_activityPage.AddUploadForSmoke(PendingUploadState.Completed) == 1, "finished upload row is removed");
            await Settle();
            await Capture("activity-pending-uploads");
            _activityPage.SelectForSmoke("Programs");
            await Settle();
            Check(Has("Monitor_Switch", "Monitor_FilterDrive", "Monitor_FilterProcess", "Monitor_OpenFiles", "Monitor_Activity", "Monitor_Log"),
                "activity program monitor and filters");
            await Capture("activity-programs");
            _activityPage.SelectForSmoke("Notices");
            await Settle();
            Check(_notices.Count == 3 && _activityPage.NoticeCount == 3, "notices");
            Check(Has("Page_Monitor", "Monitor_Notices", "Monitor_NoticesEmpty", "Monitor_Tab_Notices"), "activity ids as in the Windows client");
            await Capture("activity");
            ShowPage(Page.Tools);
            await Settle();
            Check(PageContent.Content == _toolsPage.Root && ToolsNavigation.Classes.Contains("current"), "tools page");
            Check(Has("Tools_Export", "Tools_Import", "Tools_CacheUsage", "Tools_Lock"), "tools configuration and maintenance commands");
            await Capture("tools");

            // Run after the captures: the focus the arrow keys leave on a tab would show in the screenshots.
            Press(Key.D1, command);
            // The tab strip: a tab list for assistive technology with the current tab selected and one tab stop; the
            // arrow keys move the focus between the tabs without switching the page. Ctrl+4 shows Tools.
            Check(ControlAutomationPeer.CreatePeerForElement(DrivesNavigation) is ISelectionItemProvider { IsSelected: true } drivesTab
                && ((AutomationPeer)drivesTab).GetAutomationControlType() == AutomationControlType.TabItem
                && ControlAutomationPeer.CreatePeerForElement(ActivityNavigation) is ISelectionItemProvider { IsSelected: false }
                && ControlAutomationPeer.CreatePeerForElement(Tabs).GetAutomationControlType() == AutomationControlType.Tab,
                "tabs are tab items, the current one selected");
            Check(KeyboardNavigation.GetIsTabStop(DrivesNavigation) && !KeyboardNavigation.GetIsTabStop(ActivityNavigation)
                && !KeyboardNavigation.GetIsTabStop(ToolsNavigation), "the tab strip is one tab stop");
            DrivesNavigation.Focus(NavigationMethod.Tab);
            DrivesNavigation.RaiseEvent(new KeyEventArgs { RoutedEvent = KeyDownEvent, Key = Key.Right, KeyModifiers = KeyModifiers.None, Source = DrivesNavigation });
            bool rtlTabs = FlowDirection == FlowDirection.RightToLeft;
            Check(ReferenceEquals(FocusManager?.GetFocusedElement(), rtlTabs ? ToolsNavigation : ActivityNavigation) && _page == Page.Drives,
                "arrow keys move between the tabs without switching the page");
            Press(Key.D4, command);
            Check(_page == Page.Tools && ToolsNavigation.IsCurrent && KeyboardNavigation.GetIsTabStop(ToolsNavigation)
                && ControlAutomationPeer.CreatePeerForElement(ToolsNavigation) is ISelectionItemProvider { IsSelected: true }, "Ctrl+4 shows Tools");
            Press(Key.F1);
            Check(_page == Page.Tools && PageContent.Content == _toolsPage.Root, "F1 preserves the current page");
            Uri? toolsHelp = WorkspaceHelpAddress(AppContext.BaseDirectory);
            Check(WorkspaceHelp.IsVisible == (toolsHelp is not null)
                && (toolsHelp is null || toolsHelp.IsFile && toolsHelp.Fragment == "#tools")
                && WorkspaceHelpAddress(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"))) is null,
                "help follows the current route and the availability of the local pages");
            Press(Key.D1, command);
            Check(_page == Page.Drives && PageContent.Content == _drivesView.Root, "Ctrl+1 shows Drives");
            ShowPage(Page.Drives);

            Check(!WorkspaceLock.IsVisible, "lock is hidden before a PIN is configured");
            _previewLock = new AppLockStatus { State = AppLockState.Unlocked };
            Render();
            Check(WorkspaceLock.IsVisible && !WorkspaceLock.IsEnabled, "PIN-configured preview shows the lock command");

            // Locked: the lock page replaces the content; the tab strip stays with every tab disabled and none current.
            _previewLock = new AppLockStatus { State = AppLockState.Locked, Reason = LockReason.Idle };
            Render();
            await Settle();
            Check(TopLevel.GetTopLevel(_lockPage.Root) is not null && PageContent.Content == _lockPage.Root, "lock page");
            Check(Has("Lock_Screen", "Lock_Title", "Lock_User", "Lock_Reason", "Lock_Pin", "Lock_Unlock"), "lock ids as in the Windows client");
            Check(!DrivesNavigation.IsEnabled && !ToolsNavigation.IsEnabled && !DrivesNavigation.Classes.Contains("current"),
                "locked: tabs disabled, none current");
            Check(!WorkspaceLock.IsVisible, "lock command is hidden while the workspace is locked");
            await Capture("lock");
            _previewLock = null;
            Render();
            Check(PageContent.Content == _drivesView.Root, "unlocked: the drives again");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            failures.Add("exception: " + exception);
        }

        foreach (string failure in failures) Console.Error.WriteLine($"smoke: failed: {failure}");
        if (failures.Count == 0) Console.WriteLine("smoke: ok");
        return failures.Count == 0 ? 0 : 1;
    }
}
