using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Drivio.App.Engine;
using Drivio.App.Settings;
using Drivio.App.Shell;
using Drivio.Localization;

namespace Drivio.App.Lock;

/// <summary>Registers the lock screen, the PIN dialogs and the PIN flows.</summary>
internal static class LockModule
{
    /// <summary>Adds the lock screen (<see cref="ILockScreenContent"/>), the PIN dialogs and the PIN flows of the settings.</summary>
    /// <param name="services">The services.</param>
    /// <returns>The services.</returns>
    public static IServiceCollection AddLockScreens(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSharedScreenServices();
        services.AddSingleton(provider => new LockScreenViewModel(
            provider.GetRequiredService<IEngineSession>(),
            provider.GetRequiredService<ILocalizer>(),
            ScreenServiceDefaults.Ui(provider),
            ScreenServiceDefaults.Time(provider),
            ScreenServiceDefaults.Logging(provider).CreateLogger<LockScreenViewModel>(),
            provider.GetService<IScreenDialogHost>()));
        services.AddSingleton<ILockScreenContent>(provider => provider.GetRequiredService<LockScreenViewModel>());
        return services;
    }
}
