using System.Diagnostics;
using System.Globalization;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Drivio.App.Drives;
using Drivio.App.Engine;
using Drivio.App.Localization;
using Drivio.App.Lock;
using Drivio.App.Settings;
using Drivio.App.Shell;
using Drivio.App.Shell.Dialogs;
using Drivio.App.Shell.Help;
using Drivio.App.Shell.Interactions;
using Drivio.App.Shell.Navigation;
using Drivio.App.Tools;
using Drivio.App.Tray;
using Drivio.Core.Engine;
using Drivio.Core.Security;
using Drivio.Localization;

namespace Drivio.App.Hosting;

/// <summary>Ends the WPF application.</summary>
/// <param name="application">The application.</param>
internal sealed class WpfApplicationLifetime(Application application) : IApplicationLifetime
{
    /// <inheritdoc />
    public void Shutdown(int exitCode) => application.Shutdown(exitCode);
}

/// <summary>
/// Tells the user about recoverable errors in the window and about fatal ones in a message box. One notice at a time:
/// an error that repeats (a layout pass that keeps failing) does not stack a dialog per occurrence, which left the
/// window covered by notices that no longer had the keyboard focus. Before the notice appears the window's pointer
/// state is repaired (<see cref="InputStateRecovery"/>).
/// </summary>
/// <param name="dialogs">The dialogs of the window.</param>
/// <param name="localizer">The texts.</param>
/// <param name="logger">Where the repaired input state is recorded; <see langword="null"/> for none.</param>
/// <param name="recoverInput">Repairs the pointer state; <see langword="null"/> uses <see cref="InputStateRecovery"/> (tests pass a stub).</param>
internal sealed class WindowCrashNotifier(
    IDialogService dialogs,
    ILocalizer localizer,
    ILogger? logger = null,
    Action? recoverInput = null) : ICrashNotifier
{
    private Task? _open;

    /// <summary>How many errors arrived while a notice was already open (they are only logged).</summary>
    internal int Coalesced { get; private set; }

    /// <inheritdoc />
    public void ShowRecoverable(Exception exception)
    {
        if (_open is { IsCompleted: false })
        {
            Coalesced++;
            return;
        }

        if (recoverInput is not null)
        {
            recoverInput();
        }
        else
        {
            InputStateRecovery.Recover(logger);
        }

        _open = ShowAsync();
    }

    private async Task ShowAsync()
    {
        await dialogs.ShowMessageAsync(new MessageRequest
        {
            Message = localizer[UiStringKeys.Dialog.UnexpectedText],
            Severity = DialogSeverity.Error,
        }).ConfigureAwait(true);
        if (recoverInput is null)
        {
            InputStateRecovery.Refresh();
        }
    }

    /// <inheritdoc />
    public void ShowFatal(Exception exception) => MessageBox.Show(
        localizer[UiStringKeys.Dialog.UnexpectedFatalText], AppEnvironment.ProductName, MessageBoxButton.OK, MessageBoxImage.Error);
}

/// <summary>The composition root of the user interface: every service of the window, the tray and the screens.</summary>
internal static class AppComposition
{
    /// <summary>Builds the services.</summary>
    /// <param name="application">The application.</param>
    /// <param name="context">What the application started with.</param>
    /// <param name="window">The main window (created on the user-interface thread).</param>
    /// <returns>The service provider; dispose it at exit.</returns>
    public static ServiceProvider Build(Application application, AppStartupContext context, MainWindow window)
    {
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(window);

        var services = new ServiceCollection();
        services.AddSingleton(context);
        services.AddSingleton(context.Plan);
        services.AddSingleton(context.Environment);
        services.AddSingleton(context.LoggerFactory);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddSingleton(context.Localizer);
        services.AddSingleton(LocalizationSource.Current);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IUiDispatcher>(new WpfUiDispatcher(application.Dispatcher));
        services.AddSingleton<IApplicationLifetime>(new WpfApplicationLifetime(application));

        services.AddSingleton(provider => new PresentationApplier(
            context.Localizer, context.Plan.Culture, provider.GetRequiredService<ILogger<PresentationApplier>>()));

        services.AddSingleton(window);
        services.AddSingleton<MainWindowController>();
        services.AddSingleton<IMainWindowController>(provider => provider.GetRequiredService<MainWindowController>());
        services.AddSingleton<MetroDialogService>(provider => new MetroDialogService(
            window,
            provider.GetRequiredService<IMainWindowController>(),
            context.Localizer,
            !context.Plan.NoAnimations,
            provider.GetRequiredService<ILogger<MetroDialogService>>()));
        services.AddSingleton<IDialogService>(provider => provider.GetRequiredService<MetroDialogService>());

        services.AddSingleton(_ => EngineConnectorFactory.Create(context.Plan.Engine, context.Environment, context.Plan.CommandLine, context.LoggerFactory, CreateClientInfo(context)));
        services.AddSingleton(provider => new EngineSession(
            provider.GetRequiredService<IEngineConnector>(),
            provider.GetRequiredService<IUiDispatcher>(),
            CreateClientInfo(context),
            provider.GetRequiredService<ILogger<EngineSession>>(),
            TimeProvider.System));
        services.AddSingleton<IEngineSession>(provider => provider.GetRequiredService<EngineSession>());

        services.AddSingleton<IHelpService>(provider => LocalHelpService.ForInstallation(
            context.Environment.BaseDirectory, provider.GetRequiredService<ILogger<LocalHelpService>>(),
            () => context.Localizer.Culture, context.Localizer));
        services.AddSingleton(provider =>
        {
            IEngineSession session = provider.GetRequiredService<IEngineSession>();
            return new NavigationService(
                provider.GetServices<IFlyoutPageProvider>(),
                operation => AppLockPolicy.IsAllowed(session.LockStatus.State, operation),
                provider.GetRequiredService<ILogger<NavigationService>>(),
                provider.GetRequiredService<IHelpService>());
        });
        services.AddSingleton<INavigationService>(provider => provider.GetRequiredService<NavigationService>());

        services.AddSingleton<NotificationRouter>();
        services.AddSingleton(provider => new NotifyIconTrayHost(
            provider.GetRequiredService<PresentationApplier>(), provider.GetRequiredService<ILogger<NotifyIconTrayHost>>()));
        services.AddSingleton<ITrayHost>(provider => provider.GetRequiredService<NotifyIconTrayHost>());
        services.AddSingleton(provider => new ShellHost(
            provider.GetRequiredService<IEngineSession>(),
            provider.GetRequiredService<IMainWindowController>(),
            provider.GetRequiredService<ITrayHost>(),
            provider.GetRequiredService<INavigationService>(),
            provider.GetRequiredService<IDialogService>(),
            context.Localizer,
            provider.GetRequiredService<NotificationRouter>(),
            provider.GetRequiredService<IApplicationLifetime>(),
            context.Environment.ProductVersion,
            provider.GetRequiredService<ILogger<ShellHost>>()));
        services.AddSingleton<IShellHost>(provider => provider.GetRequiredService<ShellHost>());

        services.AddSingleton<IInteractionPresenter, DialogInteractionPresenter>();
        services.AddSingleton(provider => new ShellInteractionHandler(
            provider.GetRequiredService<IUiDispatcher>(),
            provider.GetRequiredService<IInteractionPresenter>,
            () => provider.GetRequiredService<IEngineSession>().Engine?.Settings,
            provider.GetRequiredService<ILogger<ShellInteractionHandler>>()));

        services.AddSingleton(provider => new SavingViewModel(
            provider.GetRequiredService<IEngineSession>(), context.Localizer, provider.GetRequiredService<ILogger<SavingViewModel>>()));
        services.AddSingleton(provider => new MainWindowViewModel(
            provider.GetRequiredService<IEngineSession>(),
            provider.GetRequiredService<INavigationService>(),
            provider.GetRequiredService<IShellHost>(),
            context.Localizer,
            provider.GetRequiredService<IDriveListContent>(),
            provider.GetRequiredService<ILockScreenContent>(),
            provider.GetRequiredService<SavingViewModel>(),
            context.Plan,
            context.Environment.ProductVersion,
            provider.GetRequiredService<ILogger<MainWindowViewModel>>(),
            LocalizationSource.Current));

        // The screens: each package registers its views' models and its flyouts.
        services.AddDriveScreens();
        services.AddSettingsScreens();
        services.AddToolsScreens();
        services.AddLockScreens();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
    }

    /// <summary>
    /// Disposes the services at exit: the notification-area icon first (it must not outlive the process), then
    /// the engine session within the allowance, then the container. The container holds services that can only
    /// be disposed asynchronously (the engine session), so it is disposed asynchronously too: its synchronous
    /// disposal throws for them, which at every exit raised an unexpected error after the engine had stopped.
    /// </summary>
    /// <param name="services">The services of the application.</param>
    /// <param name="allowance">The longest wait for the engine session and for the container.</param>
    /// <param name="logger">Logging.</param>
    /// <returns>Whether shutdown finished without an error or timeout, so Setup can safely run.</returns>
    public static bool DisposeAtExit(ServiceProvider services, TimeSpan allowance, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(logger);
        services.GetService<NotifyIconTrayHost>()?.Dispose();
        bool clean = true;
        try
        {
            if (services.GetService<EngineSession>()?.DisposeAsync().AsTask().Wait(allowance) == false)
            {
                clean = false;
                logger.LogWarning("The engine session did not close within {Allowance}.", allowance);
            }
        }
        catch (AggregateException exception)
        {
            clean = false;
            logger.LogWarning(exception, "The engine session did not close cleanly.");
        }

        try
        {
            if (!services.DisposeAsync().AsTask().Wait(allowance))
            {
                clean = false;
                logger.LogWarning("The services were not disposed within {Allowance}.", allowance);
            }
        }
        catch (AggregateException exception)
        {
            clean = false;
            logger.LogWarning(exception, "The services were not disposed cleanly.");
        }
        return clean;
    }

    /// <summary>What this window tells the engine about itself.</summary>
    /// <param name="context">The start context.</param>
    /// <returns>The client description.</returns>
    public static EngineClientInfo CreateClientInfo(AppStartupContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return new EngineClientInfo
        {
            Kind = context.Plan.IsSelfTest ? EngineClientKind.Test : EngineClientKind.Application,
            ProductVersion = context.Environment.ProductVersion,
            ProcessId = context.Environment.ProcessId,
            SessionId = context.Environment.SessionId,
            Name = "Drivio.App",
            DisplayLanguage = string.IsNullOrEmpty(context.WindowsLanguage) ? null : context.WindowsLanguage,
            HandlesInteractions = true,
            ShowsNotices = true,
        };
    }
}
