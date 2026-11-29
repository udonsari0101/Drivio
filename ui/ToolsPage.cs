using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Drivio.Core.FileSystem;
using Drivio.Localization;

namespace Drivio.Desktop;

/// <summary>
/// The Tools tab (docs/UI.md "Tools"): a plain page of commands, each a link with one secondary line under it, in
/// groups under headings. Configuration and maintenance commands use the attached engine.
/// </summary>
internal sealed partial class ToolsPage
{
    private readonly MainWindow _owner;
    private readonly TextBlock _configuration = Ui.Text(string.Empty, "heading");
    private readonly Button _export = Ui.Button("Tools_Export", string.Empty, "link");
    private readonly TextBlock _exportReason = Ui.Text(string.Empty, "secondary");
    private readonly Button _import = Ui.Button("Tools_Import", string.Empty, "link");
    private readonly TextBlock _importReason = Ui.Text(string.Empty, "secondary");
    private readonly TextBlock _maintenance = Ui.Text(string.Empty, "heading");
    private readonly TextBlock _product = Ui.Text("Drivio", "heading");
    private readonly Button _logs;
    private readonly TextBlock _logsLine = Ui.Text(string.Empty, "secondary", wrap: false);
    private readonly Button _refresh;
    private readonly TextBlock _refreshLine = Ui.Text(string.Empty, "secondary");
    private readonly Button _cache = Ui.Button("Tools_CacheUsage", string.Empty, "link");
    private readonly TextBlock _cacheLine = Ui.Text(string.Empty, "secondary");
    private readonly Button _lock = Ui.Button("Tools_Lock", string.Empty, "link");
    private readonly TextBlock _lockReason = Ui.Text(string.Empty, "secondary");
    private readonly Button _about;
    private readonly TextBlock _aboutLine = Ui.Text(string.Empty, "secondary");
    private readonly Button _exit;
    private readonly TextBlock _exitLine = Ui.Text(string.Empty, "secondary");

    public ToolsPage(MainWindow owner)
    {
        _owner = owner;
        _logs = Ui.Button("Tools_Logs", string.Empty, "link");
        _refresh = Ui.Button("Tools_Refresh", string.Empty, "link");
        _about = Ui.Button("Tools_About", string.Empty, "link");
        _exit = Ui.Button("Tools_Exit", string.Empty, "link");
        foreach (Button button in new[] { _export, _import, _logs, _refresh, _cache, _lock, _about, _exit })
            ToolTip.SetShowOnDisabled(button, true);
        _export.Click += async (_, _) => await ExportAsync();
        _import.Click += async (_, _) => await ImportAsync();
        _logs.Click += async (_, _) => await OpenLogsAsync();
        _refresh.Click += async (_, _) => await _owner.RefreshWorkspaceAsync();
        _cache.Click += async (_, _) => await ShowCacheAsync();
        _lock.Click += async (_, _) => await _owner.LockWorkspaceAsync();
        _about.Click += async (_, _) => await ShowAboutAsync();
        _exit.Click += (_, _) => _owner.ExitApplication();
        AutomationProperties.SetHeadingLevel(_configuration, 2);
        AutomationProperties.SetHeadingLevel(_maintenance, 2);
        AutomationProperties.SetHeadingLevel(_product, 2);

        var column = new StackPanel
        {
            Margin = new Thickness(24, 16, 24, 24),
            Children =
            {
                Group(_configuration, first: true),
                Command(_export, _exportReason),
                Command(_import, _importReason),
                Group(_maintenance, first: false),
                Command(_logs, _logsLine),
                Command(_cache, _cacheLine),
                Command(_lock, _lockReason),
                Command(_refresh, _refreshLine),
                Group(_product, first: false),
                Command(_about, _aboutLine),
                Command(_exit, _exitLine),
            },
        };
        var scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = new FormColumn(560 + 48) { Child = column },
        };
        AutomationProperties.SetAutomationId(scroll, "Tools_Scroll");
        Root = scroll;
        AutomationProperties.SetAutomationId(Root, "Page_Tools");
        AutomationProperties.SetAutomationId(_exportReason, "Tools_ExportDisabledReason");
        AutomationProperties.SetAutomationId(_importReason, "Tools_ImportDisabledReason");
        AutomationProperties.SetAutomationId(_lockReason, "Tools_LockDisabledReason");
        AutomationProperties.SetAutomationId(_cacheLine, "Tools_CacheUsageText");
    }

    public Control Root { get; }

    /// <summary>The log folder of the engine in use; the engine says where it keeps its files.</summary>
    private string? LogFolder => _owner.Engine?.Lifetime.Info?.Paths?.LogsDirectory;

    public void Update(bool idle)
    {
        _configuration.Text = _owner.T(UiStringKeys.More.GroupConfiguration, _owner.U("Configuration", "구성"));
        _maintenance.Text = _owner.T("ui.more.group.maintenance", _owner.U("Maintenance", "유지 관리"));
        var policy = _owner.Engine?.Lifetime.Status.Facts.Policy;
        bool attached = _owner.Engine is not null;
        string notReady = _owner.IsDemo
            ? _owner.U("Available with an engine.", "엔진을 연결하면 사용할 수 있습니다.")
            : _owner.U("Available while the engine is running.", "엔진이 실행 중일 때 사용할 수 있습니다.");
        string forbidden = _owner.T(UiStringKeys.Transfer.DisabledByPolicy,
            _owner.U("Your administrator has disabled this action.", "관리자가 이 작업을 제한했습니다."));
        Ui.SetButton(_export, _owner.T("tools.export", _owner.U("Export configuration…", "구성 내보내기…")));
        Ui.SetButton(_import, _owner.T("tools.import", _owner.U("Import configuration…", "구성 가져오기…")));
        SetAvailability(_export, _exportReason, policy?.ForbidExport == true ? forbidden : !attached ? notReady : null);
        SetAvailability(_import, _importReason, policy?.ForbidImport == true ? forbidden : !attached ? notReady : null);
        Ui.SetButton(_cache, _owner.T(UiStringKeys.More.CacheUsage, _owner.U("Cache usage…", "캐시 사용량…")));
        _cache.IsEnabled = idle && attached;
        _cacheLine.IsVisible = _cacheLine.Text?.Length > 0;
        Ui.SetButton(_lock, _owner.T("tools.lock.now", _owner.U("Lock now", "지금 잠금")));
        SetAvailability(_lock, _lockReason, !attached ? notReady
            : _owner.Engine!.Lock.Status.IsEnabled ? null : _owner.T(UiStringKeys.More.LockDisabledTooltip,
                _owner.U("Set a PIN to lock Drivio.", "Drivio를 잠그려면 PIN을 설정하십시오.")));
        _lock.IsEnabled = _owner.CanLockWorkspace;

        Ui.SetButton(_logs, _owner.T("settings.log.open.folder", _owner.U("Open log folder", "로그 폴더 열기")));
        string? logs = LogFolder;
        _logs.IsEnabled = logs is not null || _owner.IsDemo;
        _logsLine.Text = logs ?? (_owner.IsDemo ? string.Empty
            : _owner.U("Available while the engine is running.", "엔진이 실행 중일 때 사용할 수 있습니다."));
        _logsLine.IsVisible = _logsLine.Text.Length > 0;
        ToolTip.SetTip(_logsLine, logs);

        string refresh = _owner.T("ui.common.refresh", _owner.U("Refresh", "새로 고침"));
        Ui.SetButton(_refresh, refresh);
        ToolTip.SetTip(_refresh, $"{refresh} (F5)");
        _refresh.IsEnabled = idle;
        _refreshLine.Text = _owner.U("Reads the drives, notices and settings again (F5).", "드라이브, 알림, 설정을 다시 읽습니다(F5).");

        Ui.SetButton(_about, _owner.T("tools.about", _owner.U("About Drivio", "Drivio 정보")));
        _aboutLine.Text = _owner.TF("about.version", _owner.U("Version {0}", "버전 {0}"), ProductVersion);

        Ui.SetButton(_exit, _owner.T("ui.more.exit", _owner.U("Exit Drivio", "Drivio 종료")));
#if WINDOWS_ENGINE
        // The Windows engine runs in its own background process and keeps the drives after this window closes.
        _exitLine.Text = _owner.U("Closes this window. The background engine keeps the drives connected.",
            "이 창을 닫습니다. 백그라운드 엔진이 드라이브 연결을 유지합니다.");
#else
        _exitLine.Text = _owner.T("ui.more.exit.text", _owner.U("Stops Drivio and disconnects its drives. Pending uploads are handled first.",
            "Drivio를 종료하고 드라이브 연결을 끊습니다. 대기 중인 업로드를 먼저 처리합니다."));
#endif
        _exit.IsEnabled = idle;

        void SetAvailability(Button button, TextBlock line, string? reason)
        {
            button.IsEnabled = idle && reason is null;
            line.Text = reason;
            line.IsVisible = reason is not null;
            ToolTip.SetTip(button, reason);
        }
    }

    private Task ShowCacheAsync() => _owner.RunPageOperationAsync(async token =>
    {
        if (_owner.Engine is not { } engine) return;
        CacheStatistics statistics = await engine.Cache.GetStatisticsAsync(token);
        string used = _owner.Localizer.FormatSize(statistics.TotalBytes);
        string free = statistics.DiskFreeBytes is long bytes ? _owner.Localizer.FormatSize(bytes)
            : _owner.T(UiStringKeys.Common.Unknown, _owner.U("Unknown", "알 수 없음"));
        _cacheLine.Text = _owner.TF("settings.cache.usage", _owner.U("{0} used · {1} free", "{0} 사용 중 · {1} 남음"), used, free);
        _cacheLine.IsVisible = true;
        var body = new StackPanel
        {
            Spacing = 8,
            Children = { Ui.Text(_cacheLine.Text), Ui.Text(statistics.RootDirectory, "mono") },
        };
        if (statistics.Drives.Count > 0) body.Children.Add(Ui.HLine());
        foreach (DriveCacheUsage drive in statistics.Drives)
            body.Children.Add(Ui.Text(_owner.TF(UiStringKeys.Common.NameWithDetail, "{0} ({1})",
                _owner.GetDriveDisplayName(drive.DriveId), _owner.Localizer.FormatSize(drive.TotalBytes))));
        await ShowMessageAsync(_owner.T(UiStringKeys.More.CacheUsage, _owner.U("Cache usage", "캐시 사용량")), body, token);
    }, _owner.T(UiStringKeys.More.CacheUsage, _owner.U("Cache usage", "캐시 사용량")));

    /// <summary>This program's version, without the source revision suffix.</summary>
    private static string ProductVersion
    {
        get
        {
            string? version = typeof(ToolsPage).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? typeof(ToolsPage).Assembly.GetName().Version?.ToString();
            if (string.IsNullOrEmpty(version)) return "?";
            int plus = version.IndexOf('+', StringComparison.Ordinal);
            return plus > 0 ? version[..plus] : version;
        }
    }

    private async Task OpenLogsAsync()
    {
        if (_owner.IsDemo)
        {
            _owner.ShowDemoMessage();
            return;
        }
        if (LogFolder is not { } folder) return;
        try
        {
            Directory.CreateDirectory(folder);
            if (!await _owner.Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(folder)))
                _owner.ShowStatus(_owner.U("The log folder could not be opened.", "로그 폴더를 열지 못했습니다."));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _owner.ShowStatus(_owner.U("The log folder could not be opened.", "로그 폴더를 열지 못했습니다."));
        }
    }

    /// <summary>About Drivio: product and engine version, what it does, the data folder and the licence.</summary>
    private async Task ShowAboutAsync()
    {
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(Ui.Text("Drivio · " + _owner.TF("about.version", _owner.U("Version {0}", "버전 {0}"), ProductVersion)));
        if (_owner.Engine?.Lifetime.Info is { } info)
            body.Children.Add(Ui.Text(_owner.TF("ui.about.engine.version", _owner.U("Engine version {0}", "엔진 버전 {0}"), info.ProductVersion), "secondary"));
        body.Children.Add(Ui.Text(OperatingSystem.IsWindows()
            ? _owner.T("ui.about.description", _owner.U("Drivio shows cloud storage, NAS and object storage as Windows drives.", "Drivio는 클라우드 저장소, NAS, 오브젝트 스토리지를 Windows 드라이브로 연결합니다."))
            : _owner.U("Drivio shows cloud storage, NAS and object storage as folders on this computer.", "Drivio는 클라우드 저장소, NAS, 오브젝트 스토리지를 이 컴퓨터의 폴더로 연결합니다.")));
        if (_owner.Engine?.Lifetime.Info?.Paths?.DataRoot is { } dataRoot)
        {
            var data = new SelectableTextBlock { Text = dataRoot, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Classes = { "mono" } };
            body.Children.Add(new StackPanel { Spacing = 2, Children = { Ui.Text(_owner.T("ui.about.data.folder", _owner.U("Data folder", "데이터 폴더")), "secondary"), data } });
        }
        body.Children.Add(Ui.Text(_owner.T("ui.about.license.notice", _owner.U("Licensed under the GNU General Public License, version 3 (GPL-3.0-only)",
            "GNU 일반 공중 사용 허가서 버전 3(GPL-3.0-only)에 따라 사용이 허가됩니다")), "secondary"));
        body.Children.Add(Ui.Text(_owner.T("ui.about.no.warranty", _owner.U("This program comes with ABSOLUTELY NO WARRANTY.",
            "이 프로그램은 어떠한 보증도 제공하지 않습니다.")), "secondary"));

        var close = Ui.Button("Dialog_Close", _owner.T("ui.common.close", _owner.U("Close", "닫기")), "primary dialog");
        close.IsDefault = true;
        close.IsCancel = true;
        Window dialog = BasicDialog.Create(_owner, _owner.T("tools.about", _owner.U("About Drivio", "Drivio 정보")), StatusTone.Info, body, close);
        close.Click += (_, _) => dialog.Close();
        dialog.Opened += (_, _) => close.Focus(Avalonia.Input.NavigationMethod.Tab);
        await dialog.ShowDialog(_owner);
    }

    /// <summary>A group heading with a line under it.</summary>
    private static Control Group(TextBlock heading, bool first) =>
        new StackPanel { Spacing = 6, Margin = new Thickness(0, first ? 0 : 24, 0, 4), Children = { heading, Ui.HLine() } };

    /// <summary>A command: the link, then its secondary line.</summary>
    private static Control Command(Button link, TextBlock line)
    {
        line.Margin = new Thickness(2, 2, 0, 0);
        line.TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis;
        return new StackPanel { Margin = new Thickness(0, 8, 0, 4), HorizontalAlignment = HorizontalAlignment.Stretch, Children = { link, line } };
    }
}
