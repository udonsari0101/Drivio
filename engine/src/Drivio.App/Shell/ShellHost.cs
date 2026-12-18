using System.Text;
using Microsoft.Extensions.Logging;
using Drivio.App.Engine;
using Drivio.App.Shell.Dialogs;
using Drivio.App.Shell.Navigation;
using Drivio.App.Tray;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Hosting;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Localization;

namespace Drivio.App.Shell;

/// <summary>Shows and hides the main window. Implemented over the real window; replaced in tests.</summary>
internal interface IMainWindowController
{
    /// <summary>True while the window is on screen.</summary>
    bool IsVisible { get; }

    /// <summary>Shows the window (placed from the work area under the mouse pointer) and brings it to the foreground.</summary>
    void ShowAndActivate();

    /// <summary>Hides the window; the process keeps running.</summary>
    void Hide();

    /// <summary>Lets the window really close (exit), instead of hiding.</summary>
    void AllowClose();
}

/// <summary>Ends the process. Implemented over the WPF application; replaced in tests.</summary>
internal interface IApplicationLifetime
{
    /// <summary>Ends the application with an exit code.</summary>
    /// <param name="exitCode">The exit code.</param>
    void Shutdown(int exitCode);
}

/// <summary>
/// The application controller: ties the engine session, the main window, the notification-area icon, the
/// flyouts and the dialogs together for the actions that span them - show and hide, exit with the saving
/// flush, lock, commands of a second launch, the tray menu and the engine's notices.
/// </summary>
internal sealed class ShellHost : IShellHost, IDisposable
{
    private readonly IEngineSession _session;
    private readonly IMainWindowController _window;
    private readonly ITrayHost _tray;
    private readonly INavigationService _navigation;
    private readonly IDialogService _dialogs;
    private readonly ILocalizer _localizer;
    private readonly NotificationRouter _router;
    private readonly IApplicationLifetime _application;
    private readonly ILogger _logger;
    private readonly string _productVersion;
    private bool _exiting;

    /// <summary>Creates the controller and connects it to the session and the tray.</summary>
    /// <param name="session">The engine session.</param>
    /// <param name="window">The main window.</param>
    /// <param name="tray">The notification-area icon.</param>
    /// <param name="navigation">The flyouts.</param>
    /// <param name="dialogs">The dialogs.</param>
    /// <param name="localizer">The texts.</param>
    /// <param name="router">The notice routing.</param>
    /// <param name="application">Ends the process.</param>
    /// <param name="productVersion">The product version.</param>
    /// <param name="logger">Logging.</param>
    public ShellHost(
        IEngineSession session,
        IMainWindowController window,
        ITrayHost tray,
        INavigationService navigation,
        IDialogService dialogs,
        ILocalizer localizer,
        NotificationRouter router,
        IApplicationLifetime application,
        string productVersion,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(tray);
        ArgumentNullException.ThrowIfNull(navigation);
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(router);
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(logger);
        _session = session;
        _window = window;
        _tray = tray;
        _navigation = navigation;
        _dialogs = dialogs;
        _localizer = localizer;
        _router = router;
        _application = application;
        _productVersion = productVersion;
        _logger = logger;

        _session.ConnectionChanged += OnStateChanged;
        _session.StatusChanged += OnStatusChanged;
        _session.DriveChanged += OnDriveChanged;
        _session.DrivesReloaded += OnStateChanged;
        _session.LockChanged += OnLockChanged;
        _session.NoticeRaised += OnNoticeRaised;
        _tray.CommandInvoked += OnTrayCommand;
        _tray.OpenRequested += OnTrayOpen;
        _tray.NotificationClicked += OnNotificationClicked;
        UpdateTray();
    }

    /// <summary>True once an exit has started.</summary>
    public bool IsExiting => _exiting;

    internal event Action<UpdateSettings, ShutdownResult>? UserExited;

    /// <summary>The plans of the notices that were presented, newest last (for tests and the self-test).</summary>
    public List<NoticePlan> PresentedNotices { get; } = [];

    /// <inheritdoc />
    public void ShowMainWindow() => _window.ShowAndActivate();

    /// <inheritdoc />
    public void HideMainWindow() => _window.Hide();

    /// <inheritdoc />
    public Task<bool> ExitAsync(bool ask = true) => ExitCoreAsync(ask, userExit: ask);

    private async Task<bool> ExitCoreAsync(bool ask, bool userExit)
    {
        if (_exiting)
        {
            return false;
        }

        _exiting = true;
        UpdateTray();
        try
        {
            if (_session.Engine is { } engine && _session.ConnectionState == EngineConnectionState.Connected)
            {
                PendingUploadHandling? handling = await ConfirmExitAsync(engine, ask).ConfigureAwait(true);
                if (handling is null)
                {
                    _logger.LogInformation("Exit called off by the user.");
                    _exiting = false;
                    UpdateTray();
                    return false;
                }

                UpdateSettings? updates = userExit && handling == PendingUploadHandling.Wait && !_session.LockStatus.IsLocked
                    ? engine.Settings.Current.Update : null;
                ShutdownResult result = await engine.Lifetime.ShutdownAsync(
                    new ShutdownRequest { Reason = ShutdownReason.UserExit, PendingUploads = handling.Value, Force = true },
                    null,
                    CancellationToken.None).ConfigureAwait(true);
                _logger.LogInformation("Engine shutdown: {Outcome}, uploads left {Left}.", result.Outcome, result.PendingUploadsLeft);
                if (!result.HasStopped)
                {
                    _exiting = false;
                    UpdateTray();
                    return false;
                }

                if (updates is not null)
                    UserExited?.Invoke(updates, result);
            }
        }
        catch (EngineException exception)
        {
            // The engine is gone already; nothing is left to stop.
            _logger.LogWarning(exception, "The engine could not be asked to stop ({Kind}).", exception.Kind);
        }

        _logger.LogInformation("The application exits.");
        _window.AllowClose();
        _application.Shutdown(ExitCodes.Success);
        return true;
    }

    /// <inheritdoc />
    public async Task LockAsync()
    {
        if (_session.Engine is not { } engine)
        {
            return;
        }

        try
        {
            AppLockResult result = await engine.Lock.LockAsync(null, CancellationToken.None).ConfigureAwait(true);
            _logger.LogInformation("Lock requested: {Outcome}.", result.Outcome);
        }
        catch (EngineException exception)
        {
            _session.ReportUnreachable(exception);
        }
    }

    /// <inheritdoc />
    public async Task<ActivationResponse> ExecuteAsync(AppCommand command, bool background)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (_exiting)
        {
            return new ActivationResponse { Outcome = ActivationOutcome.ShuttingDown, ExitCode = ExitCodes.InstanceNotResponding };
        }

        bool locked = _session.LockStatus.IsLocked;
        switch (command.Kind)
        {
            case AppCommandKind.None:
                if (!background)
                {
                    ShowMainWindow();
                }

                return Accepted();

            case AppCommandKind.Show:
                ShowMainWindow();
                return Accepted();

            case AppCommandKind.AddDrive:
                ShowMainWindow();
                return await _navigation.OpenAddDriveAsync(command.StorageKey).ConfigureAwait(true) ? Accepted() : Refused(locked);

            case AppCommandKind.OpenSettings:
                ShowMainWindow();
                return await _navigation.OpenSettingsAsync().ConfigureAwait(true) ? Accepted() : Refused(locked);

            case AppCommandKind.Lock:
                if (!_session.LockStatus.IsEnabled)
                {
                    return Refused(false);
                }

                await LockAsync().ConfigureAwait(true);
                return Accepted();

            case AppCommandKind.CheckForUpdate:
                ShowMainWindow();
                await CheckForUpdateAsync().ConfigureAwait(true);
                return Accepted();

            case AppCommandKind.Exit:
                _ = ExitCoreAsync(ask: true, userExit: false);
                return Accepted();

            case AppCommandKind.DisconnectAll:
                return await RunEngineCommandAsync(engine => engine.Drives.DisconnectAllAsync(
                    new DriveDisconnectOptions { Origin = DriveCommandOrigin.CommandLine }, CancellationToken.None).AsTask(),
                    result => result.Error is null).ConfigureAwait(true);

            case AppCommandKind.EditDrive:
            case AppCommandKind.ConnectDrive:
            case AppCommandKind.DisconnectDrive:
            case AppCommandKind.OpenDrive:
                return await ExecuteDriveCommandAsync(command).ConfigureAwait(true);

            default:
                return Refused(false);
        }
    }

    /// <summary>Carries out a choice of the tray menu.</summary>
    /// <param name="command">The command.</param>
    /// <param name="driveId">The drive of a drive command.</param>
    /// <returns>A task.</returns>
    public async Task HandleTrayCommandAsync(TrayCommand command, Guid? driveId)
    {
        _logger.LogDebug("Tray command {Command}", command);
        switch (command)
        {
            case TrayCommand.Open:
                ShowMainWindow();
                break;
            case TrayCommand.CheckForUpdate:
                ShowMainWindow();
                await CheckForUpdateAsync().ConfigureAwait(true);
                break;
            case TrayCommand.AddDrive:
                ShowMainWindow();
                await _navigation.OpenAddDriveAsync().ConfigureAwait(true);
                break;
            case TrayCommand.Settings:
                ShowMainWindow();
                await _navigation.OpenSettingsAsync().ConfigureAwait(true);
                break;
            case TrayCommand.Lock:
                await LockAsync().ConfigureAwait(true);
                break;
            case TrayCommand.Unlock:
                ShowMainWindow();
                break;
            case TrayCommand.Exit:
                await ExitAsync().ConfigureAwait(true);
                break;
            case TrayCommand.Edit when driveId is { } editId:
                ShowMainWindow();
                await _navigation.OpenEditDriveAsync(editId).ConfigureAwait(true);
                break;
            case TrayCommand.Connect when driveId is { } connectId:
                await RunDriveOperationAsync(connectId, (engine, id) => engine.Drives.ConnectAsync(
                    id, new DriveConnectOptions { Origin = DriveCommandOrigin.Tray }, CancellationToken.None)).ConfigureAwait(true);
                break;
            case TrayCommand.Disconnect when driveId is { } disconnectId:
                await RunDriveOperationAsync(disconnectId, (engine, id) => engine.Drives.DisconnectAsync(
                    id, new DriveDisconnectOptions { Origin = DriveCommandOrigin.Tray }, CancellationToken.None)).ConfigureAwait(true);
                break;
            case TrayCommand.OpenDrive when driveId is { } openId:
                await OpenDriveAsync(openId).ConfigureAwait(true);
                break;
        }
    }

    /// <summary>Presents a notice of the engine (TRY-004, TRY-005).</summary>
    /// <param name="notice">The notice.</param>
    /// <returns>A task that completes when the notice was shown (a dialog: when it was answered).</returns>
    public async Task PresentNoticeAsync(EngineNotice notice)
    {
        ArgumentNullException.ThrowIfNull(notice);
        NoticePlan plan = _router.Route(notice, _session.LockStatus.IsLocked, _localizer);
        PresentedNotices.Add(plan);
        switch (plan.Route)
        {
            case NoticeRoute.Tray:
                _tray.ShowNotification(plan);
                break;

            case NoticeRoute.Dialog:
            {
                ShowMainWindow();
                DialogButton choice = await _dialogs.ShowMessageAsync(new MessageRequest
                {
                    Title = plan.Title,
                    Message = plan.Text,
                    Severity = plan.Icon switch
                    {
                        NoticeIcon.Error => DialogSeverity.Error,
                        NoticeIcon.Warning => DialogSeverity.Warning,
                        _ => DialogSeverity.Information,
                    },
                    PrimaryText = plan.ActionButtonKey is { } key ? _localizer[key] : _localizer[UiStringKeys.Common.Close],
                    SecondaryText = plan.ActionButtonKey is null ? null : _localizer[UiStringKeys.Common.Close],
                }).ConfigureAwait(true);
                await AcknowledgeAsync(plan).ConfigureAwait(true);
                if (choice == DialogButton.Primary && plan.ActionButtonKey is not null)
                {
                    await ExecuteNoticeActionAsync(plan).ConfigureAwait(true);
                }

                break;
            }
        }
    }

    /// <summary>Carries out the action of a notice (a click on its tray notification, or its dialog's action button).</summary>
    /// <param name="plan">The notice's plan.</param>
    /// <returns>A task.</returns>
    public async Task ExecuteNoticeActionAsync(NoticePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ShowMainWindow();
        Guid? driveId = plan.Notice.DriveId;
        switch (plan.Action)
        {
            case NoticeAction.OpenPendingUploads:
                await _navigation.OpenMonitorAsync(MonitorView.PendingUploads).ConfigureAwait(true);
                break;
            case NoticeAction.OpenCacheSettings:
                await _navigation.OpenSettingsAsync(SettingsSections.Cache).ConfigureAwait(true);
                break;
            case NoticeAction.EditDrive when driveId is { } editId:
                await _navigation.OpenEditDriveAsync(editId).ConfigureAwait(true);
                break;
            case NoticeAction.OpenFolder when driveId is { } folderDrive:
            {
                string? path = plan.Notice.Volume?.Path ?? plan.Notice.Path;
                await RunEngineAsync(engine => engine.Drives.OpenInFileManagerAsync(
                    folderDrive, new OpenInFileManagerRequest { Path = path, Select = path is not null }, CancellationToken.None).AsTask()).ConfigureAwait(true);
                break;
            }

            case NoticeAction.SignIn when driveId is { } signInId:
                await RunDriveOperationAsync(signInId, (engine, id) => engine.Drives.SignInAsync(id, null, CancellationToken.None)).ConfigureAwait(true);
                break;
            case NoticeAction.Reconnect when driveId is { } reconnectId:
                await RunDriveOperationAsync(reconnectId, (engine, id) => engine.Drives.ConnectAsync(id, null, CancellationToken.None)).ConfigureAwait(true);
                break;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _session.ConnectionChanged -= OnStateChanged;
        _session.StatusChanged -= OnStatusChanged;
        _session.DriveChanged -= OnDriveChanged;
        _session.DrivesReloaded -= OnStateChanged;
        _session.LockChanged -= OnLockChanged;
        _session.NoticeRaised -= OnNoticeRaised;
        _tray.CommandInvoked -= OnTrayCommand;
        _tray.OpenRequested -= OnTrayOpen;
        _tray.NotificationClicked -= OnNotificationClicked;
    }

    /// <summary>Builds the tray menu and tool-tip from the session and hands them to the tray.</summary>
    public void UpdateTray()
    {
        var input = new TrayMenuInput
        {
            ProductVersion = _productVersion,
            Drives = _session.Drives,
            Lock = _session.LockStatus,
            EngineReady = _session.ConnectionState == EngineConnectionState.Connected && _session.Status.IsStarted,
            Exiting = _exiting,
        };
        _tray.Update(TrayMenuBuilder.Build(input, _localizer), BuildTooltip());
    }

    private string BuildTooltip()
    {
        if (_session.LockStatus.IsLocked)
        {
            return _localizer.Format(UiStringKeys.Tray.TooltipLocked, _productVersion);
        }

        int connected = _session.Drives.Count(drive => drive.Status.IsConnected);
        return connected > 0
            ? _localizer.Format(UiStringKeys.Tray.TooltipConnected, _productVersion, connected)
            : _localizer.Format(UiStringKeys.Tray.Tooltip, _productVersion);
    }

    private async Task<PendingUploadHandling?> ConfirmExitAsync(IDrivioEngine engine, bool ask)
    {
        DisconnectCheck check;
        try
        {
            check = await engine.Drives.CanDisconnectAsync(null, CancellationToken.None).ConfigureAwait(true);
        }
        catch (EngineException exception)
        {
            _logger.LogWarning(exception, "The disconnect check failed; exiting without asking.");
            return PendingUploadHandling.LeaveForLater;
        }

        int pending = check.Drives.Sum(drive => drive.PendingUploads);
        if (!ask || check.Drives.Count == 0)
        {
            return PendingUploadHandling.Wait;
        }

        int openFiles = check.Drives.Sum(drive => drive.Processes.Sum(process => process.Files.Count));
        int programs = check.Drives.SelectMany(drive => drive.Processes).Select(process => process.ProcessId).Distinct().Count();
        var message = new StringBuilder(_localizer.Format(EngineStringKeys.Saving.ExitConfirmConnected, check.Drives.Count));
        if (openFiles > 0)
        {
            message.AppendLine().Append(_localizer.Format(EngineStringKeys.Saving.ExitConfirmOpenFiles, openFiles, programs));
        }

        if (pending > 0)
        {
            message.AppendLine().Append(_localizer.Format(EngineStringKeys.Saving.ExitConfirmPendingUploads, pending));
        }

        ShowMainWindow();
        DialogButton choice = await _dialogs.ShowMessageAsync(new MessageRequest
        {
            Title = _localizer[EngineStringKeys.Saving.ExitConfirmTitle],
            Message = message.ToString(),
            Severity = DialogSeverity.Question,
            PrimaryText = pending > 0 ? _localizer[EngineStringKeys.Saving.ExitAfterSaving] : _localizer[UiStringKeys.Tray.Exit],
            SecondaryText = _localizer[UiStringKeys.Common.Cancel],
            Auxiliary1Text = pending > 0 ? _localizer[EngineStringKeys.Saving.ExitNow] : null,
            DefaultButton = DialogButton.Secondary,
        }).ConfigureAwait(true);

        return choice switch
        {
            DialogButton.Primary => PendingUploadHandling.Wait,
            DialogButton.Auxiliary1 => PendingUploadHandling.LeaveForLater,
            _ => null,
        };
    }

    private async Task CheckForUpdateAsync()
    {
        if (_session.Engine is not { } engine)
        {
            return;
        }

        try
        {
            UpdateCheckResult result = await engine.Settings.CheckForUpdateAsync(CancellationToken.None).ConfigureAwait(true);
            string text = result.FailureKey is { } failure
                ? _localizer[failure]
                : !result.IsUpToDate && result.LatestVersion is { } latest
                    ? _localizer.Format(SettingsStringKeys.Update.Available, latest, result.ReleaseDate?.LocalDateTime.ToShortDateString() ?? string.Empty)
                    : _localizer[SettingsStringKeys.Update.UpToDate];
            await _dialogs.ShowMessageAsync(new MessageRequest
            {
                Title = _localizer[SettingsStringKeys.Update.Check],
                Message = text,
                Severity = result.FailureKey is null ? DialogSeverity.Information : DialogSeverity.Warning,
            }).ConfigureAwait(true);
        }
        catch (EngineException exception)
        {
            _session.ReportUnreachable(exception);
        }
    }

    private async Task<ActivationResponse> ExecuteDriveCommandAsync(AppCommand command)
    {
        if (command.Drive is null)
        {
            return Refused(false);
        }

        (DriveSnapshot? drive, string? refusal) = DriveReferenceResolver.Resolve(command.Drive, _session.Drives);
        if (drive is null)
        {
            return new ActivationResponse { Outcome = ActivationOutcome.Refused, ExitCode = ExitCodes.CommandFailed, MessageKey = refusal };
        }

        Guid id = drive.Definition.Id;
        switch (command.Kind)
        {
            case AppCommandKind.EditDrive:
                ShowMainWindow();
                return await _navigation.OpenEditDriveAsync(id).ConfigureAwait(true) ? Accepted() : Refused(_session.LockStatus.IsLocked);
            case AppCommandKind.ConnectDrive:
                return await RunEngineCommandAsync(
                    engine => engine.Drives.ConnectAsync(id, new DriveConnectOptions { Origin = DriveCommandOrigin.CommandLine, WaitForCompletion = false }, CancellationToken.None).AsTask(),
                    result => result.Succeeded).ConfigureAwait(true);
            case AppCommandKind.DisconnectDrive:
                return await RunEngineCommandAsync(
                    engine => engine.Drives.DisconnectAsync(id, new DriveDisconnectOptions { Origin = DriveCommandOrigin.CommandLine }, CancellationToken.None).AsTask(),
                    result => result.Succeeded).ConfigureAwait(true);
            default:
                return await RunEngineCommandAsync(
                    engine => engine.Drives.OpenInFileManagerAsync(id, null, CancellationToken.None).AsTask(),
                    result => result.Succeeded).ConfigureAwait(true);
        }
    }

    private async Task<ActivationResponse> RunEngineCommandAsync<T>(Func<IDrivioEngine, Task<T>> call, Func<T, bool> succeeded)
    {
        if (_session.Engine is not { } engine || _session.ConnectionState != EngineConnectionState.Connected)
        {
            return new ActivationResponse { Outcome = ActivationOutcome.Refused, ExitCode = ExitCodes.EngineUnavailable, MessageKey = HostingStringKeys.Activation.RefusedNotPossible };
        }

        try
        {
            T result = await call(engine).ConfigureAwait(true);
            return succeeded(result) ? Accepted() : Refused(_session.LockStatus.IsLocked);
        }
        catch (EngineException exception)
        {
            _session.ReportUnreachable(exception);
            return new ActivationResponse { Outcome = ActivationOutcome.Refused, ExitCode = ExitCodes.EngineUnavailable, MessageKey = HostingStringKeys.Activation.RefusedNotPossible };
        }
    }

    private async Task RunDriveOperationAsync(Guid driveId, Func<IDrivioEngine, Guid, ValueTask<DriveOperationResult>> operation)
    {
        if (_session.Engine is not { } engine)
        {
            return;
        }

        try
        {
            DriveOperationResult result = await operation(engine, driveId).ConfigureAwait(true);
            if (result.Error is { IsSilent: false } error)
            {
                _logger.LogInformation("Drive operation failed: {Kind}", error.Kind);
                await _dialogs.ShowMessageAsync(new MessageRequest
                {
                    Title = _localizer[UiStringKeys.Drives.ConnectErrorTitle],
                    Message = _localizer.GetText(error),
                    Severity = DialogSeverity.Error,
                }).ConfigureAwait(true);
            }
        }
        catch (EngineException exception)
        {
            _session.ReportUnreachable(exception);
        }
    }

    private async Task OpenDriveAsync(Guid driveId)
    {
        await RunEngineAsync(async engine =>
        {
            EngineResult result = await engine.Drives.OpenInFileManagerAsync(driveId, null, CancellationToken.None).ConfigureAwait(true);
            if (result.Error?.Kind == EngineErrorKind.NotSupported
                && _session.Drives.FirstOrDefault(drive => drive.Definition.Id == driveId)?.Status.Mount is { } mount)
            {
                // The engine cannot open windows in this session; open the root ourselves.
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(mount.RootPath) { UseShellExecute = true })?.Dispose();
            }
        }).ConfigureAwait(true);
    }

    private async Task RunEngineAsync(Func<IDrivioEngine, Task> call)
    {
        if (_session.Engine is not { } engine)
        {
            return;
        }

        try
        {
            await call(engine).ConfigureAwait(true);
        }
        catch (EngineException exception)
        {
            _session.ReportUnreachable(exception);
        }
    }

    private async Task AcknowledgeAsync(NoticePlan plan)
    {
        if (plan.Notice.RepeatKey is not { } repeatKey)
        {
            return;
        }

        _router.Acknowledge(repeatKey);
        await RunEngineAsync(engine => engine.Notifications.AcknowledgeAsync(repeatKey, CancellationToken.None).AsTask()).ConfigureAwait(true);
    }

    private static ActivationResponse Accepted() => new() { Outcome = ActivationOutcome.Accepted, ExitCode = ExitCodes.Success };

    private static ActivationResponse Refused(bool locked) => new()
    {
        Outcome = ActivationOutcome.Refused,
        ExitCode = ExitCodes.CommandFailed,
        MessageKey = locked ? HostingStringKeys.Activation.RefusedLocked : HostingStringKeys.Activation.RefusedNotPossible,
    };

    private void OnStateChanged(object? sender, EventArgs e) => UpdateTray();

    private void OnStatusChanged(object? sender, EngineStatus e) => UpdateTray();

    private void OnDriveChanged(object? sender, DriveChange e) => UpdateTray();

    private void OnLockChanged(object? sender, AppLockChangedEventArgs e) => UpdateTray();

    private void OnNoticeRaised(object? sender, EngineNotice notice) => _ = PresentNoticeAsync(notice);

    private void OnTrayCommand(object? sender, TrayCommandEventArgs e) => _ = HandleTrayCommandAsync(e.Command, e.DriveId);

    private void OnTrayOpen(object? sender, EventArgs e) => ShowMainWindow();

    private void OnNotificationClicked(object? sender, NoticePlan plan) => _ = AcknowledgeAndExecuteAsync(plan);

    private async Task AcknowledgeAndExecuteAsync(NoticePlan plan)
    {
        await AcknowledgeAsync(plan).ConfigureAwait(true);
        await ExecuteNoticeActionAsync(plan).ConfigureAwait(true);
    }
}
