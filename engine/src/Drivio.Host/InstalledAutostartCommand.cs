using System.Security;
using System.Security.Principal;
using Drivio.Core.Hosting;
using Drivio.Engine.Platform;
using Drivio.Engine.Settings;

namespace Drivio.Host;

/// <summary>Maintains the current user's startup command after installation.</summary>
internal static class InstalledAutostartCommand
{
    internal const string Switch = "--initialize-installed-autostart";
    internal const string RefreshSwitch = "--refresh-installed-autostart";

    internal static int Run(HostConsole console, bool refresh)
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            if (identity.User is not { } user || user.IsWellKnown(WellKnownSidType.LocalSystemSid)
                || user.IsWellKnown(WellKnownSidType.LocalServiceSid) || user.IsWellKnown(WellKnownSidType.NetworkServiceSid))
            {
                return ExitCodes.Success;
            }

            var registration = RegistryAutostartRegistration.ForCurrentInstallation();
            bool? startupSelected = registration.InstalledDefault;
            if (startupSelected is null || (!refresh && startupSelected is not true))
            {
                console.WriteLine("The Drivio startup operation requires a matching Windows installation.");
                return ExitCodes.MaintenanceFailed;
            }

            if (refresh)
            {
                registration.RefreshInstalledCommand();
            }
            else
            {
                IAppPaths paths = HostProgram.ResolvePaths(CommonStartOptions.Default);
                Initialize(paths, registration);
            }

            return ExitCodes.Success;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            console.WriteLine("The Drivio startup entry could not be updated: " + exception.Message);
            return ExitCodes.MaintenanceFailed;
        }
    }

    internal static void Initialize(IAppPaths paths, IAutostartRegistration registration)
    {
        if (!Exists(paths.SettingsFile) && !Exists(paths.GetBackupFile(paths.SettingsFile)))
        {
            registration.SetEnabled(true);
        }
    }

    private static bool Exists(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }
}
