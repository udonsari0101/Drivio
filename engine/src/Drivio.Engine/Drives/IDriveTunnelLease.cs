using Drivio.Core.Providers;

namespace Drivio.Engine.Runtime;

internal interface IDriveTunnelLease : IAsyncDisposable
{
    ProviderProxy Proxy { get; }
    bool IsRunning { get; }
}
