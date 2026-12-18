using System.IO;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using Drivio.App.Hosting;
using Drivio.App.Shell;
using Drivio.Core.Engine;
using Drivio.Core.Settings;

namespace Drivio.App.Settings;

/// <summary>Holds one verified installer through the normal app and engine shutdown, then starts it at exit.</summary>
internal sealed class UpdateInstallCoordinator(
    AppEnvironment environment, Func<IShellHost> shellHost, ILogger<UpdateInstallCoordinator> logger)
{
    private StagedUpdateInstaller? _pending;
    private bool _automatic;
    internal AutomaticUpdate Automatic { get; } = new(environment.ProductVersion, logger);

    internal void OnUserExit(UpdateSettings settings, ShutdownResult shutdown)
    {
        if (_pending is not null || !IsInstalledApp) return;
        _pending = Automatic.Finish(settings, shutdown);
        _automatic = _pending is not null;
    }

    /// <summary>Only a normal per-machine installation at its registered executable may use the in-app installer.</summary>
    internal bool IsInstalledApp => IsRegisteredInstallation(environment);

    /// <summary>Transfers ownership of the staged download to the exit hook and starts the ordinary safe exit.</summary>
    internal async Task<bool> ExitForInstallAsync(StagedUpdateInstaller installer)
    {
        ArgumentNullException.ThrowIfNull(installer);
        if (!IsInstalledApp || _pending is not null)
        {
            installer.Delete();
            return false;
        }

        _pending = installer;
        try
        {
            bool exiting = await shellHost().ExitAsync(ask: true).ConfigureAwait(true);
            if (!exiting)
            {
                _pending = null;
                installer.Delete();
            }

            return exiting;
        }
        catch
        {
            _pending = null;
            installer.Delete();
            throw;
        }
    }

    /// <summary>Called only after the app has disposed its engine session and service provider.</summary>
    internal void LaunchAfterExit()
    {
        StagedUpdateInstaller? installer = _pending;
        _pending = null;
        if (installer is null)
        {
            return;
        }

        if (!IsInstalledApp || !installer.LaunchVerified(_automatic))
        {
            logger.LogError("The verified update installer could not be started after shutdown.");
            installer.Delete();
        }
    }

    private static bool IsRegisteredInstallation(AppEnvironment environment)
    {
        if (!OperatingSystem.IsWindows() || environment.IsPortable || environment.Instance is not null || environment.HasCustomDataRoot)
        {
            return false;
        }

        string? running = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(running))
        {
            return false;
        }

        try
        {
            string expected = Path.GetFullPath(Path.Combine(environment.BaseDirectory, "Drivio.App.exe"));
            if (!string.Equals(Path.GetFullPath(running), expected, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // Registry.LocalMachine uses the same architecture-specific view as the MSI that installed this app.
            using RegistryKey? installation = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Drivio\Installation");
            return installation?.GetValue("ApplicationPath", null, RegistryValueOptions.DoNotExpandEnvironmentNames)
                is string registered && string.Equals(Path.GetFullPath(registered), expected, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }
}
