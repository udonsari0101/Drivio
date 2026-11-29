using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Providers.OAuth.Http;

namespace Drivio.Providers.Mega.Api;

/// <summary>
/// The HTTP clients of one connection, over one transport with the drive's proxy and connect limit:
/// one for commands and downloads (the drive's request time limit applies to the wait for an answer and
/// between two pieces of a body), one without a time limit for the server-held change wait and the upload
/// bodies (both watch their own time).
/// </summary>
/// <remarks>
/// The service's storage servers answer an exhausted transfer quota with HTTP 509; that status must reach
/// the provider as it is, so the shared pipeline's rate-limit handler (which reads 509 as "slow down") is
/// deliberately not part of these clients.
/// </remarks>
internal sealed class MegaHttp : IDisposable
{
    private readonly SocketsHttpHandler _transport;

    private MegaHttp(SocketsHttpHandler transport, HttpClient requests, HttpClient unbounded)
    {
        _transport = transport;
        Requests = requests;
        Unbounded = unbounded;
    }

    /// <summary>Commands, the change stream and downloads.</summary>
    public HttpClient Requests { get; }

    /// <summary>The change wait and upload bodies, which apply their own limits.</summary>
    public HttpClient Unbounded { get; }

    /// <summary>Builds the clients of a drive.</summary>
    /// <exception cref="Drivio.Core.Storage.StorageException">The drive's proxy cannot carry HTTP.</exception>
    public static MegaHttp Create(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        SocketsHttpHandler transport = ProviderHttp.CreateTransport(context, ProviderHttpOptions.Default with { AllowAutoRedirect = false });
        ILogger logger = context.CreateLogger(context.Family + ".http");
        TimeSpan request = context.Timeouts.Request > TimeSpan.Zero ? context.Timeouts.Request : Timeout.InfiniteTimeSpan;
        HttpClient requests = CreateClient(context, new RequestTimeoutHandler(request, context.Clock, logger) { InnerHandler = new SharedTransport(transport) });
        HttpClient unbounded = CreateClient(context, new RequestTimeoutHandler(Timeout.InfiniteTimeSpan, context.Clock, logger) { InnerHandler = new SharedTransport(transport) });
        return new MegaHttp(transport, requests, unbounded);
    }

    public void Dispose()
    {
        Requests.Dispose();
        Unbounded.Dispose();
        _transport.Dispose();
    }

    private static HttpClient CreateClient(ProviderContext context, HttpMessageHandler pipeline)
    {
        var client = new HttpClient(pipeline, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.TryParseAdd(context.UserAgent);
        return client;
    }

    /// <summary>Forwards to the shared transport without owning it.</summary>
    private sealed class SharedTransport : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _invoker;

        public SharedTransport(HttpMessageHandler transport) => _invoker = new HttpMessageInvoker(transport, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            _invoker.SendAsync(request, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _invoker.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
