using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using ControlzEx.Theming;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using Drivio.App.Engine;
using Drivio.App.Hosting;
using Drivio.App.Localization;
using Drivio.App.Shell;
using Drivio.App.Shell.Dialogs;
using Drivio.App.Shell.Interactions;
using Drivio.App.Shell.SelfTest;
using Drivio.App.Settings;
using Drivio.App.Themes;
using Drivio.App.Tray;
using Drivio.Core.Engine;
using Drivio.Core.Hosting;
using Drivio.Core.Settings;

namespace Drivio.App;

/// <summary>
/// The application object: builds the window, the notification-area icon and the engine session, applies
/// the presentation, connects to the engine, answers second launches, and runs the self-test when asked.
/// The window may stay hidden (background start); the application ends only on an explicit exit.
/// </summary>
internal partial class App : Application
{
    private static readonly TimeSpan SessionCloseAllowance = TimeSpan.FromSeconds(5);

    private readonly AppStartupContext _context;
    private readonly ILogger _logger;
    private ServiceProvider? _services;
    private readonly CancellationTokenSource _stopping = new();
    private Theme? _darkTheme;
    private Theme? _lightTheme;
    private AppTheme _selectedTheme = AppTheme.System;
    private AutomaticUpdate? _autoUpdate;
    private bool _sessionEnding;

    /// <summary>Creates the application.</summary>
    /// <param name="context">What the process started with.</param>
    public App(AppStartupContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _logger = context.LoggerFactory.CreateLogger<App>();
    }

    /// <summary>The services of the running application; <see langword="null"/> before start-up.</summary>
    internal IServiceProvider? Services => _services;

    /// <inheritdoc />
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _context.Crash.Attach(Dispatcher);
        if (WpfRendering.UseSoftwareAtStartup(
            _context.Environment.Paths.DataRoot,
            Environment.GetEnvironmentVariable(WpfRendering.EnvironmentVariable),
            SystemParameters.IsRemoteSession || SystemParameters.IsRemotelyControlled))
        {
            EnableSoftwareRendering("startup");
        }
        ApplyTheme(AppTheme.System);
        SystemEvents.UserPreferenceChanged += OnWindowsPreferenceChanged;
        SystemEvents.SessionSwitch += OnWindowsSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        // Check Explorer integration while WPF builds the window. The engine reads it during startup.
        CancellationToken stopping = _stopping.Token;
        Task shellReady = Task.Run(() => AppShellRegistration.RegisterIfInstalledAsync(
            _context.Plan, _context.Environment.BaseDirectory, _logger, stopping));
        var presentationLanguage = _context.Plan.Culture;
        var window = new MainWindow();
        window.PreviewKeyDown += OnRenderingRecoveryKeyDown;
        MainWindow = window;
        _services = AppComposition.Build(this, _context, window);

        PresentationApplier presentation = _services.GetRequiredService<PresentationApplier>();
        presentation.ApplyInitialLanguage(presentationLanguage);
        presentation.ApplyAll();

        EngineSession session = _services.GetRequiredService<EngineSession>();
        session.SettingsChanged += OnAppSettingsChanged;
        session.ConnectionChanged += OnConnectionChanged;
        session.SetInteractionHandler(_services.GetRequiredService<ShellInteractionHandler>());
        session.PresentationChanged += (_, value) => _ = presentation.ApplyAsync(value, _stopping.Token);

        window.DataContext = _services.GetRequiredService<MainWindowViewModel>();
        ShellHost host = _services.GetRequiredService<ShellHost>();
        _context.Crash.Notifier = new WindowCrashNotifier(_services.GetRequiredService<IDialogService>(), _context.Localizer, _logger);

        NotifyIconTrayHost tray = _services.GetRequiredService<NotifyIconTrayHost>();
        tray.Show();

        _context.SingleInstance.Activated += OnActivated;

        if (_context.Plan.ShowWindow)
        {
            host.ShowMainWindow();
        }

        UpdateInstallCoordinator installer = _services.GetRequiredService<UpdateInstallCoordinator>();
        host.UserExited += installer.OnUserExit;
        if (installer.IsInstalledApp
            && Version.TryParse(_context.Environment.ProductVersion, out var installedVersion))
        {
            // Only offer crash/hang recovery. Reboots and installer launches have their own user choices.
            if (!_context.Plan.CommandLine.Automation && _context.Plan.Engine == EngineSourceKind.Host)
            {
                _autoUpdate = installer.Automatic;
                const uint noPatchOrReboot = 0x4 | 0x8;
                int result = Interop.NativeMethods.RegisterApplicationRestart(
                    _context.Plan.ShowWindow ? string.Empty : "--background", noPatchOrReboot);
                if (result < 0)
                    _logger.LogWarning("Windows restart registration failed (HRESULT {Result}).", result);
            }
            _ = Task.Run(() => UpdateStageCleanup.Reclaim(System.IO.Path.GetTempPath(), installedVersion, DateTime.UtcNow));
        }
        _ = StartAsync(session, host, shellReady);
#if DEBUG
        DebugFaultInjector.Arm(window);
#endif

        if (_context.Plan.SelfTest is { } selfTest)
        {
            var runner = new SelfTestRunner(this, _services, selfTest, _context.Environment, _context.LoggerFactory.CreateLogger<SelfTestRunner>());
            _context.Crash.SelfTestFailed += (_, exception) => runner.RecordError(exception);
            _ = runner.RunAsync();
        }
    }

    /// <inheritdoc />
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        if (e.Cancel) return;
        _sessionEnding = true;
        _autoUpdate?.Stop();
        _logger.LogInformation("Windows session ends ({Reason}).", e.ReasonSessionEnding);
        if (_services?.GetService<EngineSession>()?.Engine is { } engine)
        {
            try
            {
                // An engine in this process stops with the window; a background engine handles the end of the
                // session by itself and keeps its journals.
                if (_context.Plan.Engine != EngineSourceKind.Host)
                {
                    engine.Lifetime.ShutdownAsync(
                            new ShutdownRequest { Reason = ShutdownReason.SessionEnding, PendingUploads = PendingUploadHandling.LeaveForLater },
                            null,
                            CancellationToken.None)
                        .AsTask().Wait(SessionCloseAllowance);
                }
            }
            catch (AggregateException exception)
            {
                _logger.LogWarning(exception, "The engine did not stop cleanly at the end of the session.");
            }
        }

        _services?.GetService<IMainWindowController>()?.AllowClose();
        Shutdown(ExitCodes.Success);
    }

    /// <inheritdoc />
    protected override void OnExit(ExitEventArgs e)
    {
        UpdateInstallCoordinator? updateInstaller = _services?.GetService<UpdateInstallCoordinator>();
        _autoUpdate?.Stop();
        _stopping.Cancel();
        SystemEvents.UserPreferenceChanged -= OnWindowsPreferenceChanged;
        SystemEvents.SessionSwitch -= OnWindowsSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _context.SingleInstance.Activated -= OnActivated;
        if (_services?.GetService<EngineSession>() is { } session)
        {
            session.SettingsChanged -= OnAppSettingsChanged;
            session.ConnectionChanged -= OnConnectionChanged;
        }
        bool disposed = _services is not null && AppComposition.DisposeAtExit(_services, SessionCloseAllowance, _logger);

        _stopping.Dispose();
        base.OnExit(e);
        updateInstaller?.LaunchAfterExit(disposed && !_sessionEnding && e.ApplicationExitCode == ExitCodes.Success);
    }

    private void OnConnectionChanged(object? sender, EventArgs e)
    {
        if (sender is EngineSession { ConnectionState: EngineConnectionState.Connected, Engine: { } engine })
        {
            ApplyLoggingSettings(engine.Settings.Current.Logging);
            ApplyTheme(engine.Settings.Current.Appearance.Theme);
            if (_autoUpdate is not null)
                _ = _autoUpdate.ObserveAsync(engine.Settings.Current.Update);
        }
    }

    private async Task StartAsync(EngineSession session, ShellHost host, Task shellReady)
    {
        await shellReady.ConfigureAwait(true);
        if (_stopping.IsCancellationRequested)
            return;
        await session.StartAsync(_stopping.Token).ConfigureAwait(true);
        AppCommand command = _context.Plan.InitialCommand;
        if (command.Kind is not AppCommandKind.None and not AppCommandKind.Show && session.ConnectionState == EngineConnectionState.Connected)
        {
            ActivationResponse response = await host.ExecuteAsync(command, _context.Plan.CommandLine.Background).ConfigureAwait(true);
            _logger.LogInformation("Start command {Command}: {Outcome}.", command.Kind, response.Outcome);
        }
    }

    private void OnAppSettingsChanged(object? sender, AppSettingsChangedEventArgs e)
    {
        if (_autoUpdate is not null && (e.ChangedSections & SettingsSections.Update) != 0)
            _ = _autoUpdate.ObserveAsync(e.Current.Update);
        if ((e.ChangedSections & SettingsSections.Logging) != 0)
            ApplyLoggingSettings(e.Current.Logging);
        if ((e.ChangedSections & SettingsSections.Appearance) != 0)
            ApplyTheme(e.Current.Appearance.Theme);
    }

    private void ApplyLoggingSettings(LoggingSettings settings) =>
        _context.LogControls.Apply(settings, levelFixed: _context.Plan.CommandLine.Common.LogLevel is not null);

    private void OnActivated(object? sender, ActivationEventArgs e)
    {
        // Raised on a pipe thread; the command runs on the user-interface thread, and the second launch gets
        // its answer as soon as the command was started (or refused).
        ActivationRequest request = e.Request;
        _logger.LogInformation("Second launch {ProcessId} asks for {Command}.", request.ProcessId, request.Command.Kind);
        Task<ActivationResponse> answer = Dispatcher.InvokeAsync(() =>
        {
            _services!.GetRequiredService<EngineSession>().RetryIfPending();
            ShellHost host = _services!.GetRequiredService<ShellHost>();
            return host.ExecuteAsync(request.Command, request.Background);
        }).Task.Unwrap();

        e.Response = answer.Wait(TimeSpan.FromSeconds(3))
            ? answer.Result
            : new ActivationResponse { Outcome = ActivationOutcome.Accepted, ExitCode = ExitCodes.Success };
    }

    private void OnWindowsPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (_selectedTheme == AppTheme.System && Dispatcher is { HasShutdownStarted: false })
            _ = Dispatcher.BeginInvoke(() => ApplyTheme(AppTheme.System));
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
            WakePendingConnection();
    }

    private void WakePendingConnection()
    {
        if (!Dispatcher.HasShutdownStarted)
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (!_stopping.IsCancellationRequested)
                    _services?.GetService<EngineSession>()?.RetryIfPending();
            });
    }

    private void OnWindowsSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.RemoteConnect or SessionSwitchReason.ConsoleConnect)
            WakePendingConnection();

        if (e.Reason is not (SessionSwitchReason.RemoteConnect or SessionSwitchReason.SessionRemoteControl)
            || Dispatcher.HasShutdownStarted)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(() =>
        {
            if (e.Reason == SessionSwitchReason.RemoteConnect || SystemParameters.IsRemotelyControlled)
            {
                EnableSoftwareRendering("Windows remote session");
            }
        });
    }

    private void OnRenderingRecoveryKeyDown(object sender, KeyEventArgs e)
    {
        if (!WpfRendering.IsRecoveryShortcut(e.Key, Keyboard.Modifiers))
        {
            return;
        }

        e.Handled = true;
        if (e.IsRepeat)
        {
            return;
        }

        EnableSoftwareRendering("recovery shortcut");
        try
        {
            WpfRendering.SaveSoftwarePreference(_context.Environment.Paths.DataRoot);
            _logger.LogInformation("Saved WPF software rendering for this Drivio profile.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Could not save the WPF rendering preference ({ErrorType}).", exception.GetType().Name);
        }
    }

    private void EnableSoftwareRendering(string reason)
    {
        if (RenderOptions.ProcessRenderMode != RenderMode.SoftwareOnly)
        {
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        }

        _logger.LogInformation("WPF rendering preference is {RenderMode} ({Reason}).", RenderOptions.ProcessRenderMode, reason);
    }

    /// <summary>The theme the user chose; <see cref="AppTheme.System"/> follows the Windows app theme.</summary>
    internal AppTheme SelectedTheme => _selectedTheme;

    /// <summary>True while the light palette is in force.</summary>
    internal bool IsLightTheme { get; private set; }

    /// <summary>
    /// Applies a theme: every design token (Themes/Palette.xaml) and every older brush key switches to the theme's
    /// colour, the control kit's theme is generated from the theme's Accent, and the tray menu follows. System
    /// follows the Windows app theme (and its later changes). Also used by the self-test.
    /// </summary>
    /// <param name="preference">The theme.</param>
    internal void ApplyTheme(AppTheme preference)
    {
        _selectedTheme = preference;
        bool light = preference == AppTheme.Light || preference == AppTheme.System && WindowsUsesLightApps();
        ThemePalette.Apply(Resources, TryFindResource, light);
        IsLightTheme = light;
        Resources[Drives.StorageIconBadge.DarkResourceKey] = !light;
        if (GetControlKitTheme(light) is { } theme)
        {
            ThemeManager.Current.ChangeTheme(this, theme);
        }

        // The notification-area menu is drawn by Windows Forms: it takes the new tokens when it is rebuilt.
        _services?.GetService<NotifyIconTrayHost>()?.RefreshTheme();
    }

    private Theme? GetControlKitTheme(bool light)
    {
        if (_darkTheme is null || _lightTheme is null)
        {
            Color darkAccent = ThemePalette.GetColor(TryFindResource, "Accent", light: false);
            Color lightAccent = ThemePalette.GetColor(TryFindResource, "Accent", light: true);
            _darkTheme = RuntimeThemeGenerator.Current.GenerateRuntimeTheme(ThemeManager.BaseColorDark, darkAccent);
            _lightTheme = RuntimeThemeGenerator.Current.GenerateRuntimeTheme(ThemeManager.BaseColorLight, lightAccent);
            if (_darkTheme is null || _lightTheme is null)
            {
                _darkTheme = null;
                _lightTheme = null;
                _logger.LogWarning("The accent theme could not be generated; the stock theme of the control kit stays in force.");
                return null;
            }

            ThemeManager.Current.AddTheme(_darkTheme);
            ThemeManager.Current.AddTheme(_lightTheme);
        }

        return light ? _lightTheme : _darkTheme;
    }

    private static bool WindowsUsesLightApps()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("AppsUseLightTheme") is int value && value != 0;
    }
}
