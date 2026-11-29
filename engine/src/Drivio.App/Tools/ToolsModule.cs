using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Drivio.App.Engine;
using Drivio.App.Settings;
using Drivio.App.Shell;
using Drivio.App.Shell.Navigation;
using Drivio.Localization;

namespace Drivio.App.Tools;

/// <summary>Registers the tools panel, the process monitor, and the export and import flows.</summary>
internal static class ToolsModule
{
    /// <summary>Adds the tools panel and the process monitor.</summary>
    /// <param name="services">The services.</param>
    /// <returns>The services.</returns>
    public static IServiceCollection AddToolsScreens(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSharedScreenServices();
        services.TryAddSingleton<IConfigurationDialogs>(provider => new MetroConfigurationDialogs(
            provider.GetRequiredService<IScreenDialogHost>(), provider.GetRequiredService<ILocalizer>()));
        services.TryAddSingleton(provider => new ConfigurationTransferFlows(
            provider.GetRequiredService<IEngineSession>(),
            ScreenServiceDefaults.Dialogs(provider),
            provider.GetRequiredService<IConfigurationDialogs>(),
            provider.GetRequiredService<ISystemLauncher>(),
            provider.GetRequiredService<ILocalizer>(),
            ScreenServiceDefaults.Environment(provider),
            ScreenServiceDefaults.Time(provider),
            ScreenServiceDefaults.Logging(provider).CreateLogger<ConfigurationTransferFlows>()));
        services.AddSingleton<IFlyoutPageProvider>(provider => new ToolsFlyoutProvider(provider));
        return services;
    }
}

/// <summary>Creates the tools panel and the process monitor.</summary>
/// <param name="services">The container.</param>
internal sealed class ToolsFlyoutProvider(IServiceProvider services) : IFlyoutPageProvider
{
    /// <inheritdoc />
    public bool Supports(FlyoutKind kind) => kind is FlyoutKind.Tools or FlyoutKind.Monitor;

    /// <inheritdoc />
    public IFlyoutPage Create(FlyoutRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ILoggerFactory logging = ScreenServiceDefaults.Logging(services);
        if (request.Kind == FlyoutKind.Monitor)
        {
            return new MonitorViewModel(
                request,
                services.GetRequiredService<IEngineSession>(),
                services.GetRequiredService<ILocalizer>(),
                ScreenServiceDefaults.Dialogs(services),
                services.GetRequiredService<ISystemLauncher>(),
                ScreenServiceDefaults.Ui(services),
                ScreenServiceDefaults.Time(services),
                logging.CreateLogger<MonitorViewModel>());
        }

        return new ToolsViewModel(
            services.GetRequiredService<INavigationService>(),
            services.GetRequiredService<IShellHost>(),
            services.GetRequiredService<IEngineSession>(),
            services.GetRequiredService<ILocalizer>(),
            ScreenServiceDefaults.Dialogs(services),
            services.GetRequiredService<ISystemLauncher>(),
            services.GetRequiredService<ConfigurationTransferFlows>(),
            ScreenServiceDefaults.Environment(services),
            logging.CreateLogger<ToolsViewModel>());
    }
}
