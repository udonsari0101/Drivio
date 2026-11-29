using System.Net;
using System.Net.Http.Headers;

namespace Drivio.Providers.OpenDrive.Http;

/// <summary>
/// The HTTP machinery of one provider instance: a pooled <see cref="HttpClient"/> with the proxy and the time
/// limits of the drive, shared by the sign-in and every other request.
/// </summary>
/// <remarks>
/// One handler serves every request; up to <see cref="OpenDriveConstants.MaxConnectionsPerServer"/> sockets
/// are opened per host, enough for the parallel range reads of the file system while open read streams pin
/// a socket each. Redirects are never followed (the session id travels in the address) and nothing is
/// decompressed, so a ranged body is always the raw bytes asked for. The client lives as long as the
/// provider: a reconnect renews the session, not the sockets.
/// </remarks>
internal sealed class OpenDriveTransport : IDisposable
{
    private OpenDriveTransport(HttpClient client, TimeSpan requestTimeout)
    {
        Client = client;
        RequestTimeout = requestTimeout;
    }

    public HttpClient Client { get; }

    /// <summary>Longest time one request may stay without progress.</summary>
    public TimeSpan RequestTimeout { get; }

    /// <summary>Builds the transport for a drive's settings.</summary>
    public static OpenDriveTransport Create(OpenDriveSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            ConnectTimeout = settings.ConnectTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
            MaxConnectionsPerServer = OpenDriveConstants.MaxConnectionsPerServer,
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

        return new OpenDriveTransport(client, settings.RequestTimeout);
    }

    public void Dispose() => Client.Dispose();
}
