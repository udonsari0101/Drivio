using Avalonia.Threading;
using Drivio.Core.Engine;
using Drivio.Core.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
#if WINDOWS_ENGINE
using Drivio.Ipc.Client;
#else
using Drivio.Engine;
using Drivio.Engine.Platform;
using Drivio.Platform.Posix;
#endif

namespace Drivio.Desktop;

internal static class Backend
{
    public static async ValueTask<IDrivioEngine> OpenAsync(DesktopOptions options, CancellationToken cancellationToken)
    {
#if WINDOWS_ENGINE
        if (!OperatingSystem.IsWindows())
        {
            throw new NotSupportedException("This Drivio build targets Windows.");
        }

        string executable = options.HostPath ?? Path.Combine(AppContext.BaseDirectory, "Drivio.Host.exe");
        if (options.HostPath is not null && !File.Exists(executable))
        {
            throw new InvalidOperationException("The specified Drivio engine executable was not found.");
        }
        if (options.DataRoot is not null && options.Instance is null)
        {
            throw new InvalidOperationException("A custom data root requires a separate instance name.");
        }

        return await EngineClient.ConnectAsync(new EngineClientOptions
        {
            Instance = options.Instance,
            EventContext = new AvaloniaSynchronizationContext(),
            AutoReconnect = true,
            HostLauncher = File.Exists(executable) ? new ProcessEngineHostLauncher(executable, new HostCommandLine
            {
                Common = new CommonStartOptions { Instance = options.Instance, DataRoot = options.DataRoot },
                NoAutoConnect = options.DataRoot is not null,
                ParentProcessId = Environment.ProcessId
            }, NullLoggerFactory.Instance) : null
        }, cancellationToken).ConfigureAwait(true);
#else
        if (!(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()))
        {
            throw new NotSupportedException("Use the Windows build to open the Windows engine.");
        }
        if (options.HostPath is not null || options.Instance is not null)
        {
            throw new NotSupportedException("Host and instance arguments apply to the Windows engine.");
        }

        string? dataRoot = options.DataRoot;
        if (dataRoot is null && AppPathLayout.IsPortableMode(
            Environment.GetEnvironmentVariable(AppPathLayout.PortableModeEnvironmentVariable)))
        {
            dataRoot = PortableStartup.Resolve(new CommonStartOptions(),
                Environment.GetEnvironmentVariable(AppPathLayout.DataRootEnvironmentVariable), AppContext.BaseDirectory).DataRoot;
        }

        string relativeHost = OperatingSystem.IsMacOS() ? "../Resources/cli/Drivio.Portable.Host" : "../cli/Drivio.Portable.Host";
        string host = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, relativeHost));
        if (!File.Exists(host))
        {
            // An unpackaged 'dotnet run' has no adjacent CLI bundle.
            return await EngineComposition.CreateAsync(new EngineCompositionOptions
            {
                Paths = PosixUserPaths.Create(dataRoot), InProcess = true, Mounter = new FuseVolumeMounter(), OwnMounter = true,
                NoAutoConnect = options.DataRoot is not null, LoggerFactory = NullLoggerFactory.Instance,
            }, cancellationToken).ConfigureAwait(true);
        }
        return await PosixEngineConnection.OpenAsync(dataRoot, host, options.DataRoot is null,
            new AvaloniaSynchronizationContext(), cancellationToken).ConfigureAwait(true);
#endif
    }
}
