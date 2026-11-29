using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;
using Drivio.Core.Hosting;
using Drivio.Core.Providers;
#if WINDOWS
using Drivio.Mount.WinFsp;
#endif
using Drivio.Providers;
using Drivio.Vfs;

namespace Drivio.Engine;

public static partial class EngineComposition
{
    // The mount journal lies in the instance-record folder of the engine's own data root. Left to the mounter's
    // default, the journal of an engine started with another data root (--data-root: development, tests) went to
    // the user's real data root.
    internal static partial IVolumeMounter CreateDefaultMounter(ILoggerFactory loggerFactory, IAppPaths paths) =>
#if WINDOWS
        new WinFspVolumeMounter(loggerFactory, new WinFspMounterOptions { JournalDirectory = paths.RuntimeDirectory });
#else
        throw new PlatformNotSupportedException("Supply the platform's native volume mounter when composing the engine.");
#endif

    private static partial IVirtualVolumeFactory CreateDefaultVolumeFactory(ILoggerFactory loggerFactory, TimeProvider timeProvider) =>
        new VfsVolumeFactory(loggerFactory, timeProvider);

    private static partial IProviderRegistry CreateDefaultProviders() => AllProviders.CreateRegistry();
}
