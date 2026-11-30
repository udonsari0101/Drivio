using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using Drivio.Core.Storage;
using Drivio.Providers.WebDav.Configuration;

namespace Drivio.Providers.WebDav.Http;

/// <summary>
/// The HTTP machinery of one connection to one address: a pooled <see cref="HttpClient"/> with the
/// authentication handler, TLS settings, proxy and time limits of the drive.
/// </summary>
/// <remarks>
/// <para>
/// Pooling: one handler serves every request of the connection; up to <see cref="MaxConnectionsPerServer"/>
/// sockets are opened, enough for the file system's parallel range reads and part uploads while open read
/// streams pin a socket each. Redirects are never followed silently and nothing is decompressed, so a ranged
/// body is always the raw bytes asked for.
/// </para>
/// <para>
/// Lifetime: a transport is replaced when the provider connects again. The old one is retired and disposed
/// as soon as the last request or stream that leased it has finished.
/// </para>
/// </remarks>
internal sealed class WebDavTransport
{
    /// <summary>Most sockets to one server.</summary>
    public const int MaxConnectionsPerServer = 32;

    private const int DisposedState = -1;

    private int _leases;
    private int _retired;

    private WebDavTransport(HttpClient client, WebDavAuthenticationHandler authentication, WebDavAddress address)
    {
        Client = client;
        Authentication = authentication;
        Address = address;
    }

    public HttpClient Client { get; }

    public WebDavAuthenticationHandler Authentication { get; }

    public WebDavAddress Address { get; }

    /// <summary>Builds the transport for one address.</summary>
    public static WebDavTransport Create(
        WebDavAddress address,
        WebDavConnectionSettings settings,
        WebDavCredentials credentials,
        CertificateTrust trust,
        bool platformAuthentication,
        bool useCookies)
    {
        var sockets = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = useCookies,
            ConnectTimeout = settings.ConnectTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
            MaxConnectionsPerServer = MaxConnectionsPerServer,
            Expect100ContinueTimeout = TimeSpan.FromSeconds(1),
            PreAuthenticate = false,
            UseProxy = settings.Proxy is not null,
            Proxy = settings.Proxy,
        };

        if (address.Secure)
        {
            sockets.SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = settings.TlsProtocols,
                RemoteCertificateValidationCallback = settings.AuthorizeHttpRequest is null ? trust.CreateCallback(address.Host) : null,
            };
        }

        if (platformAuthentication && credentials.Current is { } credential)
        {
            sockets.Credentials = SplitDomain(credential);
        }

        HttpMessageHandler handler = settings.AuthorizeHttpRequest is { } authorize
            ? new AccessGatewayHandler(authorize, sockets) : sockets;
        var authentication = new WebDavAuthenticationHandler(credentials, platformAuthentication, handler);
        var client = new HttpClient(authentication, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };

        if (!client.DefaultRequestHeaders.UserAgent.TryParseAdd(settings.UserAgent))
        {
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Drivio", null));
        }

        return new WebDavTransport(client, authentication, address);
    }

    internal sealed class AccessGatewayHandler(Action<HttpRequestMessage> authorize, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            authorize(request);
            HttpResponseMessage response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400
                && response.Headers.Location is { } location && request.RequestUri is { } origin
                && Uri.TryCreate(origin, location, out Uri? target) && target.Scheme == Uri.UriSchemeHttps
                && target.AbsolutePath.StartsWith("/cdn-cgi/access/", StringComparison.Ordinal)
                && (string.Equals(origin.IdnHost, target.IdnHost, StringComparison.OrdinalIgnoreCase)
                    || target.IdnHost.EndsWith(".cloudflareaccess.com", StringComparison.OrdinalIgnoreCase)))
            {
                response.Dispose();
                throw StorageException.InteractionRequired("Cloudflare Access sign-in for the published WebDAV application");
            }
            return response;
        }
    }

    /// <summary>Takes a lease; <c>false</c> when the transport is already disposed.</summary>
    public bool TryAcquire()
    {
        while (true)
        {
            int current = Volatile.Read(ref _leases);
            if (current < 0)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _leases, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    /// <summary>Returns a lease taken with <see cref="TryAcquire"/>.</summary>
    public void Release()
    {
        if (Interlocked.Decrement(ref _leases) == 0 && Volatile.Read(ref _retired) == 1)
        {
            TryDispose();
        }
    }

    /// <summary>No new work is started on this transport; it is disposed once its leases are returned.</summary>
    public void Retire()
    {
        Volatile.Write(ref _retired, 1);
        TryDispose();
    }

    private void TryDispose()
    {
        if (Interlocked.CompareExchange(ref _leases, DisposedState, 0) == 0)
        {
            Client.Dispose();
        }
    }

    private static NetworkCredential SplitDomain(NetworkCredential credential)
    {
        string user = credential.UserName;
        int slash = user.IndexOf('\\', StringComparison.Ordinal);
        return slash > 0
            ? new NetworkCredential(user[(slash + 1)..], credential.Password, user[..slash])
            : new NetworkCredential(user, credential.Password);
    }
}
