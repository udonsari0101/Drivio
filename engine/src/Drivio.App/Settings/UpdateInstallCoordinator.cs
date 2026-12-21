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
    private readonly UpdateExitHandoff _handoff = new();
    internal AutomaticUpdate Automatic { get; } = new(environment.ProductVersion, logger);

    internal void OnUserExit(UpdateSettings settings, ShutdownResult shutdown)
    {
        if (IsInstalledApp) _handoff.Confirm(settings, shutdown, Automatic);
    }

    /// <summary>Only a normal per-machine installation at its registered executable may use the in-app installer.</summary>
    internal bool IsInstalledApp => IsRegisteredInstallation(environment);

    /// <summary>Transfers ownership of the staged download to the exit hook and starts the ordinary safe exit.</summary>
    internal async Task<bool> ExitForInstallAsync(StagedUpdateInstaller installer)
    {
        ArgumentNullException.ThrowIfNull(installer);
        if (!IsInstalledApp || !_handoff.Request(installer))
        {
            installer.Delete();
            return false;
        }

        try
        {
            bool exiting = await shellHost().ExitAsync(ask: true).ConfigureAwait(true);
            if (!exiting)
            {
                _handoff.Cancel();
            }

            return exiting;
        }
        catch
        {
            _handoff.Cancel();
            throw;
        }
    }

    /// <summary>Called only after the app has disposed its engine session and service provider.</summary>
    internal void LaunchAfterExit(bool cleanAppExit)
    {
        if (_handoff.Take(cleanAppExit) is not { } pending)
        {
            return;
        }

        if (!IsInstalledApp || !pending.Installer.LaunchVerified(pending.Automatic))
        {
            logger.LogError("The verified update installer could not be started after shutdown.");
            pending.Installer.Delete();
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

// A manual download is a request, not permission to run Setup. ShellHost only raises UserExited
// after an explicit, unlocked exit with Wait selected. Windows shutdown can bypass that event.
internal sealed class UpdateExitHandoff
{
    private StagedUpdateInstaller? _requested;
    private (StagedUpdateInstaller Installer, bool Automatic)? _confirmed;

    internal bool Request(StagedUpdateInstaller installer)
    {
        if (_requested is not null || _confirmed is not null || !File.Exists(installer.FilePath)) return false;
        _requested = installer;
        return true;
    }

    internal void Confirm(UpdateSettings settings, ShutdownResult shutdown, AutomaticUpdate automatic)
    {
        if (_confirmed is not null || !AutomaticUpdate.CleanExit(shutdown)) return;
        if (_requested is { } manual)
        {
            _requested = null;
            _confirmed = (manual, false);
        }
        else if (automatic.Finish(settings, shutdown) is { } prepared)
        {
            _confirmed = (prepared, true);
        }
    }

    internal void Cancel()
    {
        _requested?.Delete();
        _requested = null;
        _confirmed?.Installer.Delete();
        _confirmed = null;
    }

    internal (StagedUpdateInstaller Installer, bool Automatic)? Take(bool cleanAppExit)
    {
        var pending = cleanAppExit ? _confirmed : null;
        if (cleanAppExit) _confirmed = null;
        Cancel();
        return pending;
    }
}
