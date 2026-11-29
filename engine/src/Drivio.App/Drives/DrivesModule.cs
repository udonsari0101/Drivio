using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Drivio.App.Engine;
using Drivio.App.Hosting;
using Drivio.App.Shell;
using Drivio.App.Shell.Dialogs;
using Drivio.App.Shell.Interactions;
using Drivio.App.Shell.Navigation;
using Drivio.App.Settings;
using Drivio.Localization;
using Drivio.Providers.WebDav.Discovery;

namespace Drivio.App.Drives;

/// <summary>Registers the drive screens: the drive list, the add / edit form, the cloud folder picker and the presenter of the engine's questions.</summary>
internal static class DrivesModule
{
    /// <summary>Adds the drive list and the drive flyouts (add, edit, folder picker).</summary>
    /// <param name="services">The services.</param>
    /// <returns>The services.</returns>
    /// <remarks>
    /// The screens need the engine session, the navigation and the texts. The dialogs, the clock, logging and the
    /// operating-system actions are taken from the container when it has them; a host without a window (tests of
    /// the shell) gets safe stand-ins: no dialog can be shown, so every question is answered "cancel".
    /// </remarks>
    public static IServiceCollection AddDriveScreens(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<IDriveShell, WindowsDriveShell>();
        services.TryAddSingleton<IItemBrowserLauncher, ItemBrowserLauncher>();
        services.TryAddSingleton<ISynologyLanDiscovery, SynologyLanDiscovery>();
        services.AddSingleton(provider => new DriveScreenServices(
            provider.GetRequiredService<IEngineSession>(),
            provider.GetRequiredService<INavigationService>(),
            provider.GetRequiredService<ILocalizer>(),
            provider.GetService<IDialogService>() ?? new NoDialogService(),
            provider.GetRequiredService<IDriveShell>(),
            provider.GetService<TimeProvider>() ?? TimeProvider.System,
            provider.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance,
            provider.GetRequiredService<ISynologyLanDiscovery>(),
            provider.GetService<IApplicationRegistrationFlow>(),
            provider.GetService<AppEnvironment>()));
        services.AddSingleton<DriveCommandRunner>();
        services.AddSingleton<DriveListViewModel>();
        services.AddSingleton<IDriveListContent>(provider => provider.GetRequiredService<DriveListViewModel>());
        services.AddSingleton<IFlyoutPageProvider, DriveFlyoutProvider>();

        // The richer presenter of the engine's questions replaces the shell's generic one (registered last, it wins).
        services.AddSingleton<IInteractionPresenter>(provider => new DriveInteractionPresenter(
            provider.GetService<IDialogService>() ?? new NoDialogService(),
            provider.GetRequiredService<ILocalizer>(),
            provider.GetService<ILoggerFactory>()?.CreateLogger<DriveInteractionPresenter>() ?? NullLogger<DriveInteractionPresenter>.Instance));
        return services;
    }
}

/// <summary>Everything the drive screens use, gathered once.</summary>
internal sealed class DriveScreenServices
{
    /// <summary>Creates the bundle.</summary>
    /// <param name="session">The engine as the screens see it.</param>
    /// <param name="navigation">The flyouts.</param>
    /// <param name="localizer">The texts.</param>
    /// <param name="dialogs">The dialogs.</param>
    /// <param name="shell">The operating-system actions (file manager, browser, properties sheet, key files).</param>
    /// <param name="time">The clock.</param>
    /// <param name="loggerFactory">Logging.</param>
    /// <param name="synologyDiscovery">Optional local NAS discovery; the default is used by direct form tests.</param>
    /// <param name="applicationRegistration">Opens one registration over the current form.</param>
    /// <param name="environment">Installed-app facts; absent in isolated screen tests.</param>
    public DriveScreenServices(
        IEngineSession session,
        INavigationService navigation,
        ILocalizer localizer,
        IDialogService dialogs,
        IDriveShell shell,
        TimeProvider time,
        ILoggerFactory loggerFactory,
        ISynologyLanDiscovery? synologyDiscovery = null,
        IApplicationRegistrationFlow? applicationRegistration = null,
        AppEnvironment? environment = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(navigation);
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(shell);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        Session = session;
        Navigation = navigation;
        Localizer = localizer;
        Dialogs = dialogs;
        Shell = shell;
        Time = time;
        LoggerFactory = loggerFactory;
        SynologyDiscovery = synologyDiscovery ?? new SynologyLanDiscovery();
        ApplicationRegistration = applicationRegistration;
        Environment = environment;
    }

    /// <summary>The engine as the screens see it (snapshots and events on the user-interface thread).</summary>
    public IEngineSession Session { get; }

    /// <summary>The running installation, when supplied by the application host.</summary>
    public AppEnvironment? Environment { get; }

    /// <summary>The flyouts.</summary>
    public INavigationService Navigation { get; }

    /// <summary>The texts.</summary>
    public ILocalizer Localizer { get; }

    /// <summary>The dialogs.</summary>
    public IDialogService Dialogs { get; }

    /// <summary>The operating-system actions.</summary>
    public IDriveShell Shell { get; }

    /// <summary>The clock.</summary>
    public TimeProvider Time { get; }

    /// <summary>Logging.</summary>
    public ILoggerFactory LoggerFactory { get; }

    /// <summary>One-shot local discovery, called only when the user presses Find.</summary>
    public ISynologyLanDiscovery SynologyDiscovery { get; }

    /// <summary>Application registration dialog, when the screen host provides it.</summary>
    public IApplicationRegistrationFlow? ApplicationRegistration { get; }

    /// <summary>The storage tile last selected in this application session, for the next add-drive form.</summary>
    public string? LastSelectedStorageKey { get; set; }
}

/// <summary>Creates the drive flyouts: the add form, the edit form and the cloud folder picker.</summary>
/// <remarks>
/// The screens' services are taken from the container when a flyout is created, not when the provider is: the
/// navigation service is built from the providers, and the screens' services need the navigation service.
/// </remarks>
/// <param name="provider">The container.</param>
internal sealed class DriveFlyoutProvider(IServiceProvider provider) : IFlyoutPageProvider
{
    /// <inheritdoc />
    public bool Supports(FlyoutKind kind) => kind is FlyoutKind.AddDrive or FlyoutKind.EditDrive or FlyoutKind.FolderPicker;

    /// <inheritdoc />
    public IFlyoutPage Create(FlyoutRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        DriveScreenServices services = provider.GetRequiredService<DriveScreenServices>();
        DriveCommandRunner runner = provider.GetRequiredService<DriveCommandRunner>();
        return request.Kind switch
        {
            FlyoutKind.FolderPicker => new FolderPickerViewModel(
                request.FolderPicker ?? throw new ArgumentException("The folder picker needs a request.", nameof(request)), services),
            FlyoutKind.EditDrive => DriveFormViewModel.ForEdit(
                request.DriveId ?? throw new ArgumentException("The edit form needs a drive.", nameof(request)), services, runner),
            FlyoutKind.AddDrive => DriveFormViewModel.ForAdd(request.StorageKey, services, runner),
            _ => throw new ArgumentException($"The drive screens do not provide the flyout {request.Kind}.", nameof(request)),
        };
    }
}

/// <summary>
/// The dialogs of a host that has no window: nothing can be shown, so every question is answered as if the user
/// cancelled it. Used only where no dialog service is registered.
/// </summary>
internal sealed class NoDialogService : IDialogService
{
    /// <inheritdoc />
    public Task<DialogButton> ShowMessageAsync(MessageRequest request) => Task.FromResult(DialogButton.None);

    /// <inheritdoc />
    public Task<bool> ConfirmAsync(string title, string message, string? confirmText = null, string? cancelText = null) => Task.FromResult(false);

    /// <inheritdoc />
    public Task<string?> ShowInputAsync(InputRequest request) => Task.FromResult<string?>(null);

    /// <inheritdoc />
    public Task<CredentialsResult?> ShowCredentialsAsync(CredentialsRequest request) => Task.FromResult<CredentialsResult?>(null);

    /// <inheritdoc />
    public Task<string?> ShowPinAsync(PinRequest request) => Task.FromResult<string?>(null);

    /// <inheritdoc />
    public Task<IProgressHandle> ShowProgressAsync(ProgressRequest request) => Task.FromResult<IProgressHandle>(new NoProgress());

    /// <inheritdoc />
    public string? PickOpenFile(FileDialogRequest request) => null;

    /// <inheritdoc />
    public string? PickSaveFile(FileDialogRequest request) => null;

    /// <inheritdoc />
    public string? PickFolder(FileDialogRequest request) => null;

    private sealed class NoProgress : IProgressHandle
    {
        public CancellationToken Cancelled => CancellationToken.None;

        public void SetProgress(double fraction)
        {
        }

        public void SetIndeterminate()
        {
        }

        public void SetMessage(string message)
        {
        }

        public Task CloseAsync() => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
