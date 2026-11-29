using System.Net;
using System.Net.Http.Headers;

namespace Drivio.Providers.Swift.Http;

/// <summary>
/// The HTTP machinery of one provider instance: a pooled <see cref="HttpClient"/> with the proxy and the time
/// limits of the drive, shared by the identity requests and every storage request.
/// </summary>
/// <remarks>
/// Pooling: one handler serves every request; up to <see cref="SwiftConstants.MaxConnectionsPerServer"/>
/// sockets are opened per host, enough for the parallel range reads and segment uploads of the file system
/// while open read streams pin a socket each. Redirects are never followed (a followed redirect would carry the
/// token to another host) and nothing is decompressed, so a ranged body is always the raw bytes asked for.
/// The client lives as long as the provider: a reconnect renews the token and the endpoint, not the sockets.
/// </remarks>
internal sealed class SwiftTransport : IDisposable
{
    private SwiftTransport(HttpClient client, TimeSpan requestTimeout)
    {
        Client = client;
        RequestTimeout = requestTimeout;
    }

    public HttpClient Client { get; }

    /// <summary>Longest time one request may stay without progress.</summary>
    public TimeSpan RequestTimeout { get; }

    /// <summary>Builds the transport for a drive's settings.</summary>
    public static SwiftTransport Create(SwiftSettings settings)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            ConnectTimeout = settings.ConnectTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
            MaxConnectionsPerServer = SwiftConstants.MaxConnectionsPerServer,
            Expect100ContinueTimeout = TimeSpan.FromSeconds(1),
            PreAuthenticate = false,
            UseProxy = settings.Proxy is not null,
            Proxy = settings.Proxy,
        };

        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };

        if (!client.DefaultRequestHeaders.UserAgent.TryParseAdd(settings.UserAgent))
        {
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Drivio", null));
        }

        return new SwiftTransport(client, settings.RequestTimeout);
    }

    public void Dispose() => Client.Dispose();
}
