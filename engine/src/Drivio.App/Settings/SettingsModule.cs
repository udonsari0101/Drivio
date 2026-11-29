using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Drivio.App.Engine;
using Drivio.App.Lock;
using Drivio.App.Shell;
using Drivio.App.Shell.Navigation;
using Drivio.Localization;

namespace Drivio.App.Settings;

/// <summary>Registers the settings page and the services the settings, tools and lock screens share.</summary>
/// <remarks>
/// The screens need the engine session and the texts. The dialogs, the clock, the user-interface thread, the
/// process environment and logging are taken from the container when it has them; a host without a window
/// gets the stand-ins of <see cref="ScreenServiceDefaults"/>.
/// </remarks>
internal static class SettingsModule
{
    /// <summary>Adds the settings flyout.</summary>
    /// <param name="services">The services.</param>
    /// <returns>The services.</returns>
    public static IServiceCollection AddSettingsScreens(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSharedScreenServices();
        services.TryAddSingleton<IFontCatalog, SystemFontCatalog>();
        services.TryAddSingleton<IApplicationDialogs>(provider => new MetroApplicationDialogs(
            provider.GetRequiredService<IScreenDialogHost>(), provider.GetRequiredService<ILocalizer>(),
            ScreenServiceDefaults.Dialogs(provider), provider.GetRequiredService<ISystemLauncher>()));
        services.TryAddSingleton<IApplicationRegistrationFlow, ApplicationRegistrationFlow>();
        services.TryAddSingleton(provider => new UpdateInstallCoordinator(
            ScreenServiceDefaults.Environment(provider),
            () => provider.GetRequiredService<IShellHost>(),
            provider.GetRequiredService<ILogger<UpdateInstallCoordinator>>()));
        services.TryAddSingleton(provider => new SettingsServices(
            provider.GetRequiredService<IEngineSession>(),
            provider.GetRequiredService<ILocalizer>(),
            ScreenServiceDefaults.Dialogs(provider),
            provider.GetRequiredService<IApplicationDialogs>(),
            provider.GetRequiredService<PinFlows>(),
            provider.GetRequiredService<ISystemLauncher>(),
            provider.GetRequiredService<IFontCatalog>(),
            ScreenServiceDefaults.Environment(provider),
            ScreenServiceDefaults.Ui(provider),
            ScreenServiceDefaults.Time(provider),
            ScreenServiceDefaults.Logging(provider))
        {
            UpdateInstaller = provider.GetRequiredService<UpdateInstallCoordinator>(),
        });
        services.AddSingleton<IFlyoutPageProvider>(provider => new SettingsFlyoutProvider(provider.GetRequiredService<SettingsServices>()));
        return services;
    }

    /// <summary>Adds, once, what the settings, tools and lock screens share: the dialog host, the launcher, the PIN dialogs and flows.</summary>
    /// <param name="services">The services.</param>
    /// <returns>The services.</returns>
    public static IServiceCollection AddSharedScreenServices(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(ScreenServiceDefaults.DialogHost);
        services.TryAddSingleton<ISystemLauncher>(provider => new ShellSystemLauncher(ScreenServiceDefaults.Logging(provider).CreateLogger<ShellSystemLauncher>()));
        services.TryAddSingleton<IPinDialogs>(provider => new MetroPinDialogs(provider.GetRequiredService<IScreenDialogHost>(), provider.GetRequiredService<ILocalizer>()));
        services.TryAddSingleton(provider => new PinFlows(
            provider.GetRequiredService<IEngineSession>(),
            provider.GetRequiredService<IPinDialogs>(),
            provider.GetRequiredService<ILocalizer>(),
            ScreenServiceDefaults.Logging(provider).CreateLogger<PinFlows>()));
        return services;
    }
}

/// <summary>Creates the settings flyout.</summary>
/// <param name="services">The settings services.</param>
internal sealed class SettingsFlyoutProvider(SettingsServices services) : IFlyoutPageProvider
{
    /// <inheritdoc />
    public bool Supports(FlyoutKind kind) => kind == FlyoutKind.Settings;

    /// <inheritdoc />
    public IFlyoutPage Create(FlyoutRequest request) => new SettingsViewModel(request, services);
}
