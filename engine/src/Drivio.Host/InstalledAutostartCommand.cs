using System.Security;
using System.Security.Principal;
using Drivio.Core.Hosting;
using Drivio.Engine.Platform;
using Drivio.Engine.Settings;

namespace Drivio.Host;

/// <summary>Applies the installer-selected Windows startup option to a new user profile.</summary>
internal static class InstalledAutostartCommand
{
    internal const string Switch = "--initialize-installed-autostart";

    internal static int Run(HostConsole console)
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
            if (registration.InstalledDefault is not true || !File.Exists(registration.ApplicationPath))
            {
                console.WriteLine("The Drivio startup entry requires a matching Windows installation with startup selected.");
                return ExitCodes.MaintenanceFailed;
            }

            IAppPaths paths = HostProgram.ResolvePaths(CommonStartOptions.Default);
            Initialize(paths, registration);
            return ExitCodes.Success;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            console.WriteLine("The Drivio startup entry could not be initialized: " + exception.Message);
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
