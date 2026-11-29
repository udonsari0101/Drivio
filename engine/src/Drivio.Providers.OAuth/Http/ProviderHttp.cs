using System.Net;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Settings;
using Drivio.Core.Storage;

namespace Drivio.Providers.OAuth.Http;

/// <summary>Tunables of the provider HTTP pipeline.</summary>
public sealed record ProviderHttpOptions
{
    /// <summary>The defaults.</summary>
    public static ProviderHttpOptions Default { get; } = new();

    /// <summary>Follow redirects (the transport drops the <c>Authorization</c> header when a redirect leaves the host).</summary>
    public bool AllowAutoRedirect { get; init; } = true;

    /// <summary>How often a request is sent again after a short <c>Retry-After</c> (<see cref="RetryAfterHandler"/>).</summary>
    public int MaxRetryAfterAttempts { get; init; } = 2;

    /// <summary>The longest <c>Retry-After</c> waited out inside the pipeline; longer ones are reported as <see cref="StorageErrorKind.Throttled"/>.</summary>
    public TimeSpan MaxRetryAfterDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a pooled connection is reused, so that DNS changes are noticed.</summary>
    public TimeSpan PooledConnectionLifetime { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>The longest time without progress of one request; <c>null</c> for <see cref="ProviderTimeouts.Request"/> of the context.</summary>
    public TimeSpan? RequestTimeout { get; init; }

    /// <summary>Most connections to one server; <c>null</c> for the transport's default.</summary>
    public int? MaxConnectionsPerServer { get; init; }

    /// <summary>
    /// The scheme of the <c>Authorization</c> header that carries the access token
    /// (<see cref="OAuthServiceDescription.AuthorizationScheme"/>); <c>null</c> for the scheme of the token's type.
    /// Only used by pipelines with a token manager.
    /// </summary>
    public string? AuthorizationScheme { get; init; }
}

/// <summary>
/// Builds the HTTP stack of a provider from its <see cref="ProviderContext"/>: the proxy the engine resolved
/// for the drive, the connect and request time limits, the user agent, and - for OAuth services - the
/// access token.
/// </summary>
/// <remarks>
/// The pipeline, from the caller down: <see cref="RetryAfterHandler"/> (rate limits),
/// <see cref="OAuthBearerHandler"/> (when a token manager is given), <see cref="RequestTimeoutHandler"/> (time
/// limits and transport failures as <see cref="StorageException"/>), the transport. The returned
/// <see cref="HttpClient"/> has no time-out of its own; the pipeline applies the drive's.
/// </remarks>
public static class ProviderHttp
{
    /// <summary>
    /// Creates the transport: connection pool, proxy, connect time limit, decompression. A <c>null</c>
    /// <see cref="ProviderContext.Proxy"/> means a direct connection - the system proxy is not consulted,
    /// because the engine already decided.
    /// </summary>
    /// <param name="context">The drive's context.</param>
    /// <param name="options">Tunables; <c>null</c> for the defaults.</param>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidConfiguration"/> (<see cref="SettingKeys.ProxyType"/>) for a proxy kind HTTP cannot use.</exception>
    public static SocketsHttpHandler CreateTransport(ProviderContext context, ProviderHttpOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        options ??= ProviderHttpOptions.Default;

        IWebProxy? proxy = null;
        if (context.Proxy is { } configured)
        {
            proxy = configured.ToWebProxy() ?? throw new StorageException(
                StorageErrorKind.InvalidConfiguration,
                $"A {configured.Kind} proxy cannot carry HTTP traffic; choose an HTTP or SOCKS proxy for this drive.")
            {
                SettingKey = SettingKeys.ProxyType,
            };
        }

        var transport = new SocketsHttpHandler
        {
            UseProxy = proxy is not null,
            Proxy = proxy,
            ConnectTimeout = context.Timeouts.Connect > TimeSpan.Zero ? context.Timeouts.Connect : Timeout.InfiniteTimeSpan,
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = options.AllowAutoRedirect,
            PooledConnectionLifetime = options.PooledConnectionLifetime,
            UseCookies = false,
            EnableMultipleHttp2Connections = true,
        };

        if (context.Timeouts.KeepAlive > TimeSpan.Zero)
        {
            transport.KeepAlivePingDelay = context.Timeouts.KeepAlive;
            transport.KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests;
        }

        if (options.MaxConnectionsPerServer is { } max)
        {
            transport.MaxConnectionsPerServer = max;
        }

        return transport;
    }

    /// <summary>
    /// Builds the pipeline on top of a transport that the caller keeps owning (it is not disposed with the pipeline).
    /// </summary>
    /// <param name="context">The drive's context.</param>
    /// <param name="transport">The transport, normally from <see cref="CreateTransport"/>.</param>
    /// <param name="tokens">The token manager for authorised requests; <c>null</c> for an anonymous pipeline.</param>
    /// <param name="options">Tunables; <c>null</c> for the defaults.</param>
    /// <returns>The outermost handler.</returns>
    public static HttpMessageHandler CreatePipeline(
        ProviderContext context,
        HttpMessageHandler transport,
        OAuthTokenManager? tokens = null,
        ProviderHttpOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(transport);
        options ??= ProviderHttpOptions.Default;
        ILogger logger = context.CreateLogger(context.Family + ".http");

        TimeSpan requestTimeout = options.RequestTimeout ?? context.Timeouts.Request;
        HttpMessageHandler inner = new RequestTimeoutHandler(
            requestTimeout > TimeSpan.Zero ? requestTimeout : Timeout.InfiniteTimeSpan,
            context.Clock,
            logger)
        {
            InnerHandler = new SharedTransport(transport),
        };

        if (tokens is not null)
        {
            inner = new OAuthBearerHandler(tokens, logger, options.AuthorizationScheme) { InnerHandler = inner };
        }

        return new RetryAfterHandler(options.MaxRetryAfterAttempts, options.MaxRetryAfterDelay, context.Clock, logger) { InnerHandler = inner };
    }

    /// <summary>Creates a client with its own transport, disposed with the client.</summary>
    /// <param name="context">The drive's context.</param>
    /// <param name="tokens">The token manager for authorised requests; <c>null</c> for an anonymous client.</param>
    /// <param name="options">Tunables; <c>null</c> for the defaults.</param>
    /// <exception cref="StorageException">As <see cref="CreateTransport"/>.</exception>
    public static HttpClient CreateClient(ProviderContext context, OAuthTokenManager? tokens = null, ProviderHttpOptions? options = null)
    {
        SocketsHttpHandler transport = CreateTransport(context, options);
        return CreateClient(context, new OwnedTransport(CreatePipeline(context, transport, tokens, options), transport));
    }

    /// <summary>Wraps a pipeline in a client with the context's user agent and no time-out of its own.</summary>
    /// <param name="context">The drive's context.</param>
    /// <param name="pipeline">The pipeline; disposed with the client.</param>
    public static HttpClient CreateClient(ProviderContext context, HttpMessageHandler pipeline)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(pipeline);
        var client = new HttpClient(pipeline, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.TryParseAdd(context.UserAgent);
        return client;
    }

    /// <summary>Forwards to a transport without owning it.</summary>
    private sealed class SharedTransport : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _invoker;

        public SharedTransport(HttpMessageHandler transport) => _invoker = new HttpMessageInvoker(transport, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            _invoker.SendAsync(request, cancellationToken);

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) =>
            _invoker.Send(request, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _invoker.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>A pipeline that also owns the transport beneath it.</summary>
    private sealed class OwnedTransport : DelegatingHandler
    {
        private readonly HttpMessageHandler _transport;

        public OwnedTransport(HttpMessageHandler pipeline, HttpMessageHandler transport)
            : base(pipeline)
        {
            _transport = transport;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                _transport.Dispose();
            }
        }
    }
}
