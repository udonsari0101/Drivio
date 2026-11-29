using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Drivio.Service.Drives;
using Drivio.Service.Hosting;
using Drivio.Service.Installation;

namespace Drivio.Service;

/// <summary>The entry point: runs the service, or one of the management modes (see <see cref="ServiceCommandLine"/>).</summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        ServiceCommandLine commandLine = ServiceCommandLine.Parse(args);
        if (!commandLine.IsValid)
        {
            foreach (string error in commandLine.Errors)
            {
                Console.Error.WriteLine(error);
            }

            Console.Error.WriteLine();
            Console.Error.WriteLine(ServiceCommandLine.Usage);
            return 2;
        }

        switch (commandLine.Mode)
        {
            case ServiceCommandMode.Help:
                Console.Out.WriteLine(ServiceCommandLine.Usage);
                return 0;

            case ServiceCommandMode.Install or ServiceCommandMode.Uninstall or ServiceCommandMode.Start or ServiceCommandMode.Stop or ServiceCommandMode.Status:
                var installer = new ServiceInstaller(new Win32ServiceControlManager(), Console.Out);
                return installer.Execute(commandLine, ServiceInstallPlan.Create(Environment.ProcessPath!, ServiceDataLayout.DefaultRoot()));

            case ServiceCommandMode.Run when !WindowsServiceHelpers.IsWindowsService():
                Console.Error.WriteLine("This program runs as a Windows service. To run it in this window, use --console.");
                Console.Error.WriteLine();
                Console.Error.WriteLine(ServiceCommandLine.Usage);
                return 2;

            default:
                IHost host;
                try
                {
                    host = ServiceHost.Build(commandLine);
                }
                catch (UnauthorizedAccessException)
                {
                    Console.Error.WriteLine("The data folder cannot be prepared: run elevated, or give a folder of your own with --data-root.");
                    return ServiceInstaller.AccessDenied;
                }
                catch (IOException exception)
                {
                    Console.Error.WriteLine("The data folder cannot be prepared: " + exception.Message);
                    return ServiceInstaller.Failure;
                }

                using (host)
                {
                    host.Run();
                }

                return Environment.ExitCode;
        }
    }
}
