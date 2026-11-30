using Drivio.Core.Providers;

namespace Drivio.Engine.Runtime;

internal interface IDriveTunnelLease : IAsyncDisposable
{
    ProviderProxy? Proxy { get; }
    Action<HttpRequestMessage>? AuthorizeHttpRequest => null;
    bool IsRunning { get; }
}
