using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Drivio.App.Engine;
using Drivio.App.Hosting;
using Drivio.App.Settings;
using Drivio.App.Shell;
using Drivio.App.Shell.Dialogs;
using Drivio.App.Shell.Navigation;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Localization;

namespace Drivio.App.Tools;

/// <summary>
/// The Tools tab (docs/UI.md, "Tools"): a plain page of commands in three groups - Configuration (export and
/// import, with the policy reasons), Maintenance (the log folder, cache usage, lock now) and Drivio (about, exit).
/// Each command is a link with one secondary line under it. Activity (transfers, pending uploads, notices and
/// programs) is a tab of its own.
/// </summary>
internal sealed partial class ToolsViewModel : FlyoutPageBase
{
    private readonly INavigationService _navigation;
    private readonly IShellHost _host;
    private readonly IEngineSession _session;
    private readonly ILocalizer _localizer;
    private readonly IDialogService _dialogs;
    private readonly ISystemLauncher _launcher;
    private readonly ConfigurationTransferFlows _transfers;
    private readonly AppEnvironment _environment;
    private readonly ILogger _logger;

    /// <summary>Creates the panel.</summary>
    /// <param name="navigation">The flyouts.</param>
    /// <param name="host">Application actions (lock).</param>
    /// <param name="session">The engine session.</param>
    /// <param name="localizer">The texts.</param>
    /// <param name="dialogs">The shell's dialogs.</param>
    /// <param name="launcher">Opens folders.</param>
    /// <param name="transfers">Export and import.</param>
    /// <param name="environment">Version and paths of this process.</param>
    /// <param name="logger">Logging.</param>
    public ToolsViewModel(
        INavigationService navigation,
        IShellHost host,
        IEngineSession session,
        ILocalizer localizer,
        IDialogService dialogs,
        ISystemLauncher launcher,
        ConfigurationTransferFlows transfers,
        AppEnvironment environment,
        ILogger<ToolsViewModel> logger)
        : base(FlyoutKind.Tools, SettingsStringKeys.Tools.Title)
    {
        ArgumentNullException.ThrowIfNull(navigation);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(transfers);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(logger);
        _navigation = navigation;
        _host = host;
        _session = session;
        _localizer = localizer;
        _dialogs = dialogs;
        _launcher = launcher;
        _transfers = transfers;
        _environment = environment;
        _logger = logger;
    }

    /// <summary>True while a PIN is set and the application is unlocked ("lock now" can be used).</summary>
    public bool CanLockNow => _session.LockStatus.State == AppLockState.Unlocked;

    /// <summary>The tool-tip of "lock now": why it is disabled; empty when it can be used.</summary>
    public string LockTooltip => CanLockNow ? _localizer[SettingsStringKeys.Tools.LockNow] : _localizer[UiStringKeys.More.LockDisabledTooltip];

    /// <summary>The line under "lock now": why it is disabled; <see langword="null"/> when it can be used.</summary>
    public string? LockDisabledReason => CanLockNow ? null : _localizer[UiStringKeys.More.LockDisabledTooltip];

    /// <summary>The folder of the log files (the line under "open log folder").</summary>
    public string LogFolder => _environment.Paths.LogsDirectory;

    /// <summary>This program's version (the line under "about").</summary>
    public string ProductVersion => _environment.ProductVersion;

    /// <summary>The cache usage line (used space, free space).</summary>
    [ObservableProperty]
    public partial string CacheUsageText { get; private set; } = string.Empty;

    /// <summary>True while an export or import runs.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExportCommand), nameof(ImportCommand))]
    public partial bool IsBusy { get; private set; }

    /// <summary>Completes when the panel has read the cache usage after it opened (for tests).</summary>
    public Task Initialization { get; private set; } = Task.CompletedTask;

    /// <inheritdoc />
    protected override void Opened()
    {
        _session.LockChanged += OnLockChanged;
        _session.StatusChanged += OnStatusChanged;
        Initialization = RefreshUsageAsync();
    }

    /// <inheritdoc />
    protected override void Closed()
    {
        _session.LockChanged -= OnLockChanged;
        _session.StatusChanged -= OnStatusChanged;
    }

    /// <summary>True when the administrator policy allows exporting the configuration.</summary>
    public bool ExportAllowed => _session.Status.Facts.Policy is not { ForbidExport: true };

    /// <summary>True when the administrator policy allows importing a configuration.</summary>
    public bool ImportAllowed => _session.Status.Facts.Policy is not { ForbidImport: true };

    /// <summary>The reason shown next to a disabled Export button; <see langword="null"/> when export is allowed.</summary>
    public string? ExportDisabledReason => ExportAllowed ? null : _localizer[UiStringKeys.Transfer.DisabledByPolicy];

    /// <summary>The reason shown next to a disabled Import button; <see langword="null"/> when import is allowed.</summary>
    public string? ImportDisabledReason => ImportAllowed ? null : _localizer[UiStringKeys.Transfer.DisabledByPolicy];

    private bool CanExport() => !IsBusy && ExportAllowed;

    private bool CanImport() => !IsBusy && ImportAllowed;

    private void OnStatusChanged(object? sender, EngineStatus status)
    {
        ExportCommand.NotifyCanExecuteChanged();
        ImportCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ExportAllowed));
        OnPropertyChanged(nameof(ImportAllowed));
        OnPropertyChanged(nameof(ExportDisabledReason));
        OnPropertyChanged(nameof(ImportDisabledReason));
    }

    /// <summary>Exports the configuration.</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanExport))]
    private async Task ExportAsync()
    {
        IsBusy = true;
        try
        {
            await _transfers.ExportAsync().ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Imports a configuration.</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanImport))]
    private async Task ImportAsync()
    {
        IsBusy = true;
        try
        {
            await _transfers.ImportAsync().ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
        }

        await RefreshUsageAsync().ConfigureAwait(true);
    }

    /// <summary>Opens the cache section of the settings (usage per drive, cached files, clear).</summary>
    /// <returns>A task.</returns>
    [RelayCommand]
    private Task OpenCacheUsageAsync() => _navigation.OpenSettingsAsync(SettingsSections.Cache);

    /// <summary>Opens the log folder.</summary>
    [RelayCommand]
    private void OpenLogs() => _launcher.OpenFolder(_environment.Paths.LogsDirectory);

    /// <summary>Locks the application.</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanLockNow))]
    private Task LockAsync() => _host.LockAsync();

    /// <summary>Exits Drivio: asks first when drives are connected or uploads are pending, then stops the engine and the drives.</summary>
    /// <returns>A task.</returns>
    [RelayCommand]
    private Task ExitAsync() => _host.ExitAsync(ask: true);

    /// <summary>Shows what the product is, its versions, the driver, the data folder and the open-source components.</summary>
    /// <returns>A task.</returns>
    [RelayCommand]
    private async Task AboutAsync()
    {
        DialogButton button = await _dialogs.ShowMessageAsync(new MessageRequest
        {
            Title = _localizer[SettingsStringKeys.Tools.About],
            Message = BuildAboutText(),
            Severity = DialogSeverity.Information,
            PrimaryText = _localizer[UiStringKeys.Common.Close],
            SecondaryText = _localizer[UiStringKeys.About.OpenDataFolder],
        }).ConfigureAwait(true);
        if (button == DialogButton.Secondary)
        {
            _launcher.OpenFolder(_environment.Paths.DataRoot);
        }
    }

    /// <summary>The text of the about message.</summary>
    /// <returns>The text.</returns>
    public string BuildAboutText()
    {
        var text = new StringBuilder();
        text.AppendLine(AppEnvironment.ProductName + " - " + _localizer.Format(SettingsStringKeys.About.Version, _environment.ProductVersion));
        if (_session.Info is { } info)
        {
            text.AppendLine(_localizer.Format(UiStringKeys.About.EngineVersion, info.ProductVersion));
        }

        text.AppendLine(AboutSection.DescribeDriver(_localizer, _session.Status.Facts));
        text.AppendLine(_localizer[UiStringKeys.About.Description]);
        text.AppendLine();
        text.AppendLine(_localizer[UiStringKeys.About.DataFolder] + ": " + _environment.Paths.DataRoot);
        text.AppendLine();
        foreach (string line in DrivioLicense.Lines(_localizer, _environment.ProductVersion))
        {
            text.AppendLine(line);
        }

        text.AppendLine();
        text.AppendLine(_localizer[UiStringKeys.About.Components]);
        foreach (OpenSourceComponent component in OpenSourceComponents.All)
        {
            text.AppendLine("• " + component.FullText);
        }

        return text.ToString().TrimEnd();
    }

    private async Task RefreshUsageAsync()
    {
        if (_session.Engine is not { } engine || _session.LockStatus.IsLocked)
        {
            return;
        }

        try
        {
            CacheStatistics statistics = await engine.Cache.GetStatisticsAsync(CancellationToken.None).ConfigureAwait(true);
            CacheUsageText = _localizer.Format(
                SettingsStringKeys.Cache.Usage,
                _localizer.FormatSize(statistics.TotalBytes),
                statistics.DiskFreeBytes is { } free ? _localizer.FormatSize(free) : _localizer[UiStringKeys.Common.Unknown]);
        }
        catch (EngineException exception)
        {
            _logger.LogWarning(exception, "The cache usage could not be read.");
            _session.ReportUnreachable(exception);
        }
    }

    private void OnLockChanged(object? sender, AppLockChangedEventArgs e)
    {
        OnPropertyChanged(nameof(CanLockNow));
        OnPropertyChanged(nameof(LockTooltip));
        OnPropertyChanged(nameof(LockDisabledReason));
        LockCommand.NotifyCanExecuteChanged();
    }
}
