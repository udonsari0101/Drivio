using System.ComponentModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Drivio.App.Engine;
using Drivio.App.Hosting;
using Drivio.App.Localization;
using Drivio.App.Shell.Help;
using Drivio.App.Shell.Navigation;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Security;
using Drivio.Localization;

namespace Drivio.App.Shell;

/// <summary>The destinations of the tab strip (docs/UI.md, "Window").</summary>
public enum ShellDestination
{
    /// <summary>The Drives page, and the pages opened from it (add, edit, folder picker).</summary>
    Drives = 0,

    /// <summary>Activity: transfers, pending uploads, notices, programs (the monitor page).</summary>
    Activity = 1,

    /// <summary>Settings.</summary>
    Settings = 2,

    /// <summary>Tools: configuration, maintenance, about and exit (the tools page).</summary>
    Tools = 3,
}

/// <summary>The engine's state as the status bar shows it: a status mark and the key of its words.</summary>
/// <param name="Tone">The tone of the mark.</param>
/// <param name="TextKey">The string key of the words (the engine is running, starting or not available).</param>
public sealed record EngineIndicator(StatusTone Tone, string TextKey)
{
    /// <summary>The key of "the engine is running".</summary>
    public const string ReadyKey = "ui.nav.engine.ready";

    /// <summary>The key of "the engine is starting".</summary>
    public const string BusyKey = "ui.nav.engine.busy";

    /// <summary>The key of "the engine is not available".</summary>
    public const string UnavailableKey = "ui.nav.engine.unavailable";

    /// <summary>The indicator of a session state.</summary>
    /// <param name="connection">Where the session stands with its engine.</param>
    /// <param name="state">The engine's own state.</param>
    /// <returns>The indicator.</returns>
    public static EngineIndicator From(EngineConnectionState connection, EngineReadyState state) => connection switch
    {
        EngineConnectionState.Unavailable or EngineConnectionState.Refused => new(StatusTone.Danger, UnavailableKey),
        EngineConnectionState.Connected => state switch
        {
            EngineReadyState.Ready => new(StatusTone.Success, ReadyKey),
            EngineReadyState.Blocked => new(StatusTone.Warning, ReadyKey),
            _ => new(StatusTone.Busy, BusyKey),
        },
        _ => new(StatusTone.Busy, BusyKey),
    };
}

/// <summary>
/// The main window: the tab strip's destinations and commands, the status bar, the one visible content state, and
/// the pages. View-model first: everything the window shows is decided here and can be tested without a window.
/// </summary>
internal sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    /// <summary>The official installer of the WinFsp release included with Drivio setup.</summary>
    public const string DriverDownloadPage = "https://github.com/winfsp/winfsp/releases/download/v2.2/winfsp-2.2.26323.msi";

    private readonly IEngineSession _session;
    private readonly INavigationService _navigation;
    private readonly IShellHost _host;
    private readonly ILocalizer _localizer;
    private readonly LocalizationSource? _texts;
    private readonly ILogger _logger;
    private readonly IHelpService _help;
    private readonly bool _savingScreenOnly;
    private ShellContentState? _forcedState;
    private IFlyoutPage? _lastForm;

    /// <summary>Creates the view model.</summary>
    /// <param name="session">The engine session.</param>
    /// <param name="navigation">The pages.</param>
    /// <param name="host">Window and application actions.</param>
    /// <param name="localizer">The texts.</param>
    /// <param name="driveList">The drive list of the drives package.</param>
    /// <param name="lockScreen">The lock screen of the lock package.</param>
    /// <param name="saving">The saving screen.</param>
    /// <param name="plan">The start plan.</param>
    /// <param name="productVersion">The product version, for the title-bar mark's accessible name.</param>
    /// <param name="logger">Logging.</param>
    /// <param name="texts">The binding source of the texts, whose changes re-render computed texts; <see langword="null"/> in tests.</param>
    /// <param name="help">The help of this build; <see langword="null"/> for the navigation's (or none).</param>
    public MainWindowViewModel(
        IEngineSession session,
        INavigationService navigation,
        IShellHost host,
        ILocalizer localizer,
        IDriveListContent driveList,
        ILockScreenContent lockScreen,
        SavingViewModel saving,
        StartupPlan plan,
        string productVersion,
        ILogger logger,
        LocalizationSource? texts = null,
        IHelpService? help = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(navigation);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(driveList);
        ArgumentNullException.ThrowIfNull(lockScreen);
        ArgumentNullException.ThrowIfNull(saving);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(logger);
        _session = session;
        _navigation = navigation;
        _host = host;
        _localizer = localizer;
        _texts = texts;
        _logger = logger;
        _help = help ?? (navigation as NavigationService)?.Help ?? NoHelpService.Instance;
        _savingScreenOnly = plan.SavingScreenOnly;
        DriveList = driveList;
        LockScreen = lockScreen;
        Saving = saving;
        ProductVersion = productVersion;
        AnimationsEnabled = !plan.NoAnimations;

        _session.ConnectionChanged += OnSessionChanged;
        _session.StatusChanged += OnStatusChanged;
        _session.DriveChanged += OnDriveChanged;
        _session.DrivesReloaded += OnSessionChanged;
        _session.LockChanged += OnLockChanged;
        _session.SaveStatusChanged += OnSaveStatusChanged;
        _navigation.CurrentChanged += OnNavigationChanged;
        if (_texts is not null)
        {
            _texts.Changed += OnSessionChanged;
        }

        Refresh();
    }

    /// <summary>The product name shown in the title bar. Not translated.</summary>
    public string Title => AppEnvironment.ProductName;

    /// <summary>The product version (accessible name of the mark).</summary>
    public string ProductVersion { get; }

    /// <summary>False for automation and self-test runs: pages and dialogs appear without animation.</summary>
    public bool AnimationsEnabled { get; }

    /// <summary>The pages.</summary>
    public INavigationService Navigation => _navigation;

    /// <summary>The drive list (drives package).</summary>
    public IDriveListContent DriveList { get; }

    /// <summary>The lock screen (lock package).</summary>
    public ILockScreenContent LockScreen { get; }

    /// <summary>The saving screen.</summary>
    public SavingViewModel Saving { get; }

    /// <summary>The visible content state.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ArePagesVisible), nameof(IsDrivesContentVisible), nameof(IsCommandBarSlotVisible), nameof(IsNavigationEnabled))]
    public partial ShellContentState ContentState { get; private set; } = ShellContentState.EngineConnecting;

    /// <summary>
    /// True while pages can be seen: over the Drives content (list or empty). The engine, lock and saving states
    /// replace the pages as they replace the list.
    /// </summary>
    public bool ArePagesVisible => ContentState is ShellContentState.DriveList or ShellContentState.Empty;

    /// <summary>True while the Drives content (command bar and the list or the empty line) is the state shown.</summary>
    public bool IsDrivesContentVisible => ArePagesVisible;

    /// <summary>True while the command bar shows the drive list's own part (filter and search): only with drives.</summary>
    public bool IsCommandBarSlotVisible => ContentState == ShellContentState.DriveList;

    /// <summary>
    /// False while the application is locked: the tabs stay where they are but are disabled (the lock screen
    /// replaces the content, the same composition as the cross-platform shell), the Lock command is hidden, and the
    /// drive count of the status bar is hidden.
    /// </summary>
    public bool IsNavigationEnabled => ContentState != ShellContentState.Locked;

    /// <summary>The tab strip's current destination, from the visible page.</summary>
    [ObservableProperty]
    public partial ShellDestination CurrentDestination { get; private set; } = ShellDestination.Drives;

    /// <summary>The engine's state for the status bar.</summary>
    [ObservableProperty]
    public partial EngineIndicator EngineIndicator { get; private set; } = new(StatusTone.Busy, EngineIndicator.BusyKey);

    /// <summary>The number of drives.</summary>
    [ObservableProperty]
    public partial int DriveCount { get; private set; }

    /// <summary>The number of connected drives.</summary>
    [ObservableProperty]
    public partial int ConnectedCount { get; private set; }

    /// <summary>The number of files waiting to be uploaded, over every drive.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingUploads))]
    public partial int PendingUploadCount { get; private set; }

    /// <summary>True while files wait to be uploaded: the status bar offers them (opens Activity at the pending uploads).</summary>
    public bool HasPendingUploads => PendingUploadCount > 0;

    /// <summary>The status bar's leading words, for example "5 drives, 1 connected" in the catalogue's form.</summary>
    [ObservableProperty]
    public partial string DriveStatusText { get; private set; } = string.Empty;

    /// <summary>The status bar's link while files wait, for example "2 uploads pending".</summary>
    [ObservableProperty]
    public partial string UploadsText { get; private set; } = string.Empty;

    /// <summary>The add or edit form under the visible folder picker (the picker's breadcrumb); otherwise <see langword="null"/>.</summary>
    [ObservableProperty]
    public partial IFlyoutPage? PickerParent { get; private set; }

    /// <summary>True when the help of this build has a page for what the window shows (the tab strip's Help button).</summary>
    [ObservableProperty]
    public partial bool IsHelpAvailable { get; private set; }

    /// <summary>
    /// True while the window is narrower than <see cref="ShellLayout.CompactWidth"/>: the Drives page shows the list
    /// alone and opens the detail as a page of its own. Set by the window.
    /// </summary>
    [ObservableProperty]
    public partial bool IsCompact { get; set; }

    /// <summary>The text of the busy indicator (connecting, starting stage, restarting).</summary>
    [ObservableProperty]
    public partial string BusyText { get; private set; } = string.Empty;

    /// <summary>The text of the unavailable state.</summary>
    [ObservableProperty]
    public partial string UnavailableText { get; private set; } = string.Empty;

    /// <summary>True when the unavailable state offers "restart engine" (the engine speaks another version).</summary>
    [ObservableProperty]
    public partial bool CanRestartEngine { get; private set; }

    /// <summary>The title of the blocker.</summary>
    [ObservableProperty]
    public partial string BlockerTitle { get; private set; } = string.Empty;

    /// <summary>The text of the blocker.</summary>
    [ObservableProperty]
    public partial string BlockerText { get; private set; } = string.Empty;

    /// <summary>True when the blocker is about the driver and offers its download.</summary>
    [ObservableProperty]
    public partial bool IsDriverBlocker { get; private set; }

    /// <summary>True when the Lock command is shown: a PIN is set.</summary>
    [ObservableProperty]
    public partial bool IsLockVisible { get; private set; }

    /// <summary>True while a page is open (the Drives page underneath is inert).</summary>
    [ObservableProperty]
    public partial bool IsFlyoutOpen { get; private set; }

    /// <summary>The add or edit form, while it is the visible flyout.</summary>
    [ObservableProperty]
    public partial IFlyoutPage? DriveFormPage { get; private set; }

    /// <summary>The folder picker, while it is the visible flyout.</summary>
    [ObservableProperty]
    public partial IFlyoutPage? FolderPickerPage { get; private set; }

    /// <summary>The settings, while they are the visible flyout.</summary>
    [ObservableProperty]
    public partial IFlyoutPage? SettingsPage { get; private set; }

    /// <summary>The tools panel, while it is the visible flyout.</summary>
    [ObservableProperty]
    public partial IFlyoutPage? ToolsPage { get; private set; }

    /// <summary>The process monitor, while it is the visible flyout.</summary>
    [ObservableProperty]
    public partial IFlyoutPage? MonitorPage { get; private set; }

    /// <summary>The number of times the content state changed (for the self-test's waits).</summary>
    public int StateRevision { get; private set; }

    /// <summary>Recomputes everything from the session. Called on the user-interface thread.</summary>
    public void Refresh()
    {
        ShellContentState previous = ContentState;
        ContentState = _forcedState ?? ContentStateSelector.Select(new ShellSnapshot
        {
            Connection = _session.ConnectionState,
            Status = _session.Status,
            Lock = _session.LockStatus,
            Save = _session.SaveStatus,
            DriveCount = _session.Drives.Count,
            SavingScreenOnly = _savingScreenOnly,
        });

        IsLockVisible = _session.LockStatus.IsEnabled && ContentState != ShellContentState.Locked;
        IReadOnlyList<DriveSnapshot> drives = _session.Drives;
        DriveCount = drives.Count;
        ConnectedCount = drives.Count(drive => drive.Status.IsConnected);
        PendingUploadCount = drives.Sum(drive => drive.Status.Transfers.PendingUploads);
        DriveStatusText = _localizer.Format(UiStringKeys.Navigation.StatusDrives, DriveCount, ConnectedCount);
        UploadsText = _localizer.Format(UiStringKeys.Navigation.StatusUploads, PendingUploadCount);
        IsHelpAvailable = _help.TryGetTopic(HelpTopics.ForPage(_navigation.CurrentKind), out _);
        EngineIndicator = EngineIndicator.From(_session.ConnectionState, _session.Status.State);
        BusyText = GetBusyText();
        (UnavailableText, CanRestartEngine) = GetUnavailable();
        UpdateBlocker();
        Saving.Refresh();

        if (ContentState != previous)
        {
            StateRevision++;
            _logger.LogDebug("Content state {Previous} -> {Current}", previous, ContentState);
            if (ContentState == ShellContentState.Locked)
            {
                _navigation.CloseAll();
                LockScreen.OnShown();
            }
        }

        NotifyCommands();
    }

    /// <summary>Shows a content state regardless of the engine (the self-test photographs every state); <see langword="null"/> returns to the computed state.</summary>
    /// <param name="state">The state to show.</param>
    internal void ForceContentState(ShellContentState? state)
    {
        _forcedState = state;
        Refresh();
    }

    /// <summary>Runs a keyboard command (D-15).</summary>
    /// <param name="command">The command.</param>
    /// <returns><see langword="true"/> when the key was used.</returns>
    public bool HandleKey(ShellKeyCommand command)
    {
        if (!ArePagesVisible && command != ShellKeyCommand.Help)
        {
            // The engine, lock and saving states replace the pages: a page they hide takes no key (Enter would run
            // its primary button, Esc would close it, Ctrl+1 to Ctrl+4 and Ctrl+N would open or close pages nobody
            // can see). Keys act only on what is on screen.
            return false;
        }

        switch (command)
        {
            case ShellKeyCommand.AddDrive when AddCommand.CanExecute(null):
                AddCommand.Execute(null);
                return true;
            case ShellKeyCommand.OpenSettings when SettingsCommand.CanExecute(null):
                SettingsCommand.Execute(null);
                return true;
            case ShellKeyCommand.ShowDrives:
                ShowDrivesCommand.Execute(null);
                return true;
            case ShellKeyCommand.ShowActivity when ActivityCommand.CanExecute(null):
                ActivityCommand.Execute(null);
                return true;
            case ShellKeyCommand.ShowTools when ToolsCommand.CanExecute(null):
                ToolsCommand.Execute(null);
                return true;
            case ShellKeyCommand.CloseFlyout when _navigation.IsFlyoutOpen:
                CloseFlyoutCommand.Execute(null);
                return true;
            case ShellKeyCommand.Primary when _navigation.Current?.PrimaryCommand is { } primary && primary.CanExecute(null):
                primary.Execute(null);
                return true;
            case ShellKeyCommand.Help when HelpCommand.CanExecute(null):
                HelpCommand.Execute(null);
                return true;
            default:
                return false;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _session.ConnectionChanged -= OnSessionChanged;
        _session.StatusChanged -= OnStatusChanged;
        _session.DriveChanged -= OnDriveChanged;
        _session.DrivesReloaded -= OnSessionChanged;
        _session.LockChanged -= OnLockChanged;
        _session.SaveStatusChanged -= OnSaveStatusChanged;
        _navigation.CurrentChanged -= OnNavigationChanged;
        if (_texts is not null)
        {
            _texts.Changed -= OnSessionChanged;
        }
    }

    private bool IsUsable => _session.ConnectionState == EngineConnectionState.Connected && _session.Status.IsStarted
        && !_session.SaveStatus.IsSaving && !_savingScreenOnly;

    private bool IsAllowed(GuardedOperation operation) => AppLockPolicy.IsAllowed(_session.LockStatus.State, operation);

    // A page opens only where it can be seen: not behind the engine, lock and saving states (ArePagesVisible).
    private bool CanAdd() => IsUsable && ArePagesVisible && IsAllowed(GuardedOperation.AddDrive);

    private bool CanOpenSettings() => IsUsable && ArePagesVisible && IsAllowed(GuardedOperation.ViewSettings);

    private bool CanOpenTools() => IsUsable && ArePagesVisible && !_session.LockStatus.IsLocked;

    private bool CanOpenActivity() => IsUsable && ArePagesVisible && IsAllowed(GuardedOperation.ViewProcessMonitor);

    private bool CanLock() => IsUsable && _session.LockStatus.State == AppLockState.Unlocked;

    /// <summary>
    /// Shows the drive list (Drives tab, Ctrl+1, the picker's Drives crumb): closes the visible page, which may ask
    /// first; a folder picker returns to its form, which then closes too. Nothing to do when no page is open.
    /// </summary>
    /// <returns>A task.</returns>
    [RelayCommand]
    private async Task ShowDrivesAsync()
    {
        for (int layer = 0; layer < 2 && _navigation.IsFlyoutOpen; layer++)
        {
            if (!await _navigation.CloseAsync().ConfigureAwait(true))
            {
                return;
            }
        }
    }

    /// <summary>Opens Activity at the pending uploads (the status bar's link).</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanOpenActivity))]
    private Task StatusUploadsAsync() => _navigation.OpenMonitorAsync(MonitorView.PendingUploads);

    /// <summary>
    /// Opens the help of what the window shows (the tab strip's Help, F1): the visible page's own help (the drive
    /// form opens its storage's page), otherwise the topic of the page, or the drive list's.
    /// </summary>
    [RelayCommand(CanExecute = nameof(IsHelpAvailable))]
    private void Help()
    {
        // A page hidden by the engine, lock or saving state is not what the window shows: the drive list's help.
        IFlyoutPage? visible = ArePagesVisible ? _navigation.Current : null;
        if (visible?.HelpCommand is { } pageHelp && pageHelp.CanExecute(null))
        {
            pageHelp.Execute(null);
            return;
        }

        _help.Open(HelpTopics.ForPage(visible?.Kind));
    }

    /// <summary>Opens Activity at the transfers (Activity tab, Ctrl+2).</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanOpenActivity))]
    private Task ActivityAsync() => _navigation.OpenMonitorAsync(MonitorView.Transfers);

    /// <summary>Opens the add-drive form (Drives page, Ctrl+N).</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanAdd))]
    private Task AddAsync() => _navigation.OpenAddDriveAsync();

    /// <summary>Opens the settings (Settings tab, Ctrl+comma, Ctrl+3).</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanOpenSettings))]
    private Task SettingsAsync() => _navigation.OpenSettingsAsync();

    /// <summary>Opens the tools page (Tools tab, Ctrl+4).</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanOpenTools))]
    private Task ToolsAsync() => _navigation.OpenToolsAsync();

    /// <summary>Locks the application (the tab strip's Lock; only while a PIN is set).</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanLock))]
    private Task LockAsync() => _host.LockAsync();

    /// <summary>Closes the visible page (Back, Escape).</summary>
    /// <returns>A task.</returns>
    [RelayCommand]
    private Task CloseFlyoutAsync() => _navigation.CloseAsync();

    /// <summary>Hides the window to the notification area (closing the window does the same).</summary>
    [RelayCommand]
    private void HideWindow() => _host.HideMainWindow();

    /// <summary>Connects to the engine again (the unavailable state's retry).</summary>
    /// <returns>A task.</returns>
    [RelayCommand]
    private Task RetryEngineAsync() => _session.RetryAsync();

    /// <summary>Replaces an engine of another version by one of this version.</summary>
    /// <returns>A task.</returns>
    [RelayCommand]
    private async Task RestartEngineAsync()
    {
        if (_session is EngineSession session)
        {
            await session.RestartEngineAsync().ConfigureAwait(true);
        }
    }

    /// <summary>Looks for the driver again (the blocker's "check again").</summary>
    /// <returns>A task.</returns>
    [RelayCommand]
    private async Task CheckDriverAgainAsync()
    {
        if (_session.Engine is not { } engine)
        {
            return;
        }

        try
        {
            await engine.Lifetime.RefreshMachineFactsAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (EngineException exception)
        {
            _session.ReportUnreachable(exception);
        }
    }

    /// <summary>Opens the driver's download page in the browser (the blocker's "download").</summary>
    [RelayCommand]
    private void OpenDriverDownload()
    {
        try
        {
            Process.Start(new ProcessStartInfo(DriverDownloadPage) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _logger.LogWarning(exception, "The driver download page could not be opened.");
        }
    }

    private string GetBusyText()
    {
        if (_session.ConnectionState == EngineConnectionState.Reconnecting)
        {
            return _localizer[EngineStringKeys.Lifetime.Restarting];
        }

        if (_session.ConnectionState != EngineConnectionState.Connected)
        {
            return _localizer[UiStringKeys.Shell.EngineConnecting];
        }

        return _session.Status.State == EngineReadyState.ShuttingDown
            ? _localizer[EngineStringKeys.Lifetime.StateShuttingDown]
            : _localizer[GetStageKey(_session.Status.Stage)];
    }

    private (string Text, bool CanRestart) GetUnavailable()
    {
        EngineError? error = _session.ConnectionError;
        if (_session.ConnectionState is not (EngineConnectionState.Unavailable or EngineConnectionState.Refused))
        {
            return (string.Empty, false);
        }

        string text = error is null ? _localizer[EngineStringKeys.Lifetime.Unavailable] : _localizer.GetText(error);
        return (text, error?.Kind == EngineErrorKind.ProtocolVersionMismatch);
    }

    private void UpdateBlocker()
    {
        EngineError? problem = ContentStateSelector.GetBlockingProblem(_session.Status);
        DriverState driver = ContentStateSelector.GetDriverState(problem, _session.Status.Facts);
        IsDriverBlocker = driver != DriverState.Ready;
        (BlockerTitle, BlockerText) = driver switch
        {
            DriverState.NotInstalled => (_localizer[UiStringKeys.Driver.MissingTitle], _localizer[UiStringKeys.Driver.MissingText]),
            DriverState.VersionUnsupported => (_localizer[UiStringKeys.Driver.OutdatedTitle],
                _localizer.Format(UiStringKeys.Driver.OutdatedText, _session.Status.Facts?.DriverVersion?.ToString() ?? "–", "2.2")),
            DriverState.RebootRequired => (_localizer[UiStringKeys.Driver.RebootTitle], _localizer[UiStringKeys.Driver.RebootText]),
            DriverState.Unusable => (_localizer[UiStringKeys.Driver.UnusableTitle], _localizer[UiStringKeys.Driver.UnusableText]),
            _ => (_localizer[EngineStringKeys.Lifetime.StateBlocked], problem is null ? string.Empty : _localizer.GetText(problem)),
        };
    }

    private static string GetStageKey(EngineStartStage stage) => stage switch
    {
        EngineStartStage.CheckingDriver => EngineStringKeys.Lifetime.StageCheckingDriver,
        EngineStartStage.LoadingConfiguration => EngineStringKeys.Lifetime.StageLoadingConfiguration,
        EngineStartStage.PreparingCache => EngineStringKeys.Lifetime.StagePreparingCache,
        EngineStartStage.OpeningSecretStore => EngineStringKeys.Lifetime.StageOpeningSecretStore,
        EngineStartStage.CleaningStaleMounts => EngineStringKeys.Lifetime.StageCleaningStaleMounts,
        EngineStartStage.ConnectingDrives => EngineStringKeys.Lifetime.StageConnectingDrives,
        _ => EngineStringKeys.Lifetime.StageCompleted,
    };

    private void NotifyCommands()
    {
        AddCommand.NotifyCanExecuteChanged();
        ActivityCommand.NotifyCanExecuteChanged();
        StatusUploadsCommand.NotifyCanExecuteChanged();
        HelpCommand.NotifyCanExecuteChanged();
        SettingsCommand.NotifyCanExecuteChanged();
        ToolsCommand.NotifyCanExecuteChanged();
        LockCommand.NotifyCanExecuteChanged();
    }

    private void OnSessionChanged(object? sender, EventArgs e) => Refresh();

    private void OnStatusChanged(object? sender, EngineStatus e) => Refresh();

    private void OnDriveChanged(object? sender, DriveChange e) => Refresh();

    private void OnLockChanged(object? sender, AppLockChangedEventArgs e) => Refresh();

    private void OnSaveStatusChanged(object? sender, SaveStatus e) => Refresh();

    private void OnNavigationChanged(object? sender, EventArgs e)
    {
        IFlyoutPage? current = _navigation.Current;
        IsFlyoutOpen = current is not null;
        DriveFormPage = current is { Kind: FlyoutKind.AddDrive or FlyoutKind.EditDrive } ? current : null;
        FolderPickerPage = current is { Kind: FlyoutKind.FolderPicker } ? current : null;
        SettingsPage = current is { Kind: FlyoutKind.Settings } ? current : null;
        ToolsPage = current is { Kind: FlyoutKind.Tools } ? current : null;
        MonitorPage = current is { Kind: FlyoutKind.Monitor } ? current : null;
        if (current is { Kind: FlyoutKind.AddDrive or FlyoutKind.EditDrive })
        {
            _lastForm = current;
        }
        else if (current is not { Kind: FlyoutKind.FolderPicker })
        {
            _lastForm = null;
        }

        PickerParent = current is { Kind: FlyoutKind.FolderPicker } ? _lastForm : null;
        CurrentDestination = GetDestination(current?.Kind);
        IsHelpAvailable = _help.TryGetTopic(HelpTopics.ForPage(current?.Kind), out _);
        HelpCommand.NotifyCanExecuteChanged();
    }

    /// <summary>The tab strip destination a page belongs to.</summary>
    /// <param name="kind">The visible page's kind; <see langword="null"/> when none is open.</param>
    /// <returns>The destination.</returns>
    internal static ShellDestination GetDestination(FlyoutKind? kind) => kind switch
    {
        FlyoutKind.Monitor => ShellDestination.Activity,
        FlyoutKind.Settings => ShellDestination.Settings,
        FlyoutKind.Tools => ShellDestination.Tools,
        _ => ShellDestination.Drives,
    };
}
