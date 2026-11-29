using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth.Http;

namespace Drivio.Providers.SugarSync.Http;

/// <summary>
/// The HTTP side of one provider instance: one connection pool with the drive's proxy, shared by a client with
/// the drive's request time limit (resource requests, downloads) and a client without one for uploads, whose
/// time limit counts from the last progress (<see cref="TransferWatchdog"/>).
/// </summary>
/// <remarks>
/// Redirects are never followed, so the access token never travels to another host; every address is checked
/// against the API host before a request is sent (<see cref="SugarSyncEndpoints.MayCarryToken"/>). Rate limits
/// (429, 509, 503 with <c>Retry-After</c>) and transport failures are turned into <see cref="StorageException"/>s
/// by the shared provider pipeline. Thread-safe.
/// </remarks>
internal sealed class SugarSyncHttp : IAsyncDisposable
{
    private static readonly ProviderHttpOptions Options = ProviderHttpOptions.Default with
    {
        AllowAutoRedirect = false,
        MaxConnectionsPerServer = SugarSyncConstants.MaxConnectionsPerServer,
    };

    private readonly SocketsHttpHandler _transport;
    private readonly HttpClient _api;
    private readonly HttpClient _transfer;
    private readonly ILogger _logger;
    private int _disposed;

    private SugarSyncHttp(SocketsHttpHandler transport, HttpClient api, HttpClient transfer, SugarSyncEndpoints endpoints, ProviderContext context, ILogger logger)
    {
        _transport = transport;
        _api = api;
        _transfer = transfer;
        Endpoints = endpoints;
        Clock = context.Clock;
        RequestTimeout = context.Timeouts.Request > TimeSpan.Zero ? context.Timeouts.Request : Timeout.InfiniteTimeSpan;
        _logger = logger;
    }

    /// <summary>The service's addresses.</summary>
    public SugarSyncEndpoints Endpoints { get; }

    /// <summary>The drive's clock.</summary>
    public TimeProvider Clock { get; }

    /// <summary>The drive's request time limit (longest time without progress).</summary>
    public TimeSpan RequestTimeout { get; }

    /// <summary>Creates the HTTP side of a provider. No I/O.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidConfiguration"/> for a proxy kind HTTP cannot use.</exception>
    public static SugarSyncHttp Create(ProviderContext context, SugarSyncEndpoints endpoints, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(endpoints);
        SocketsHttpHandler transport = ProviderHttp.CreateTransport(context, Options);
        HttpClient? api = null;
        try
        {
            api = ProviderHttp.CreateClient(context, ProviderHttp.CreatePipeline(context, transport, null, Options));
            HttpClient transfer = ProviderHttp.CreateClient(
                context,
                ProviderHttp.CreatePipeline(context, transport, null, Options with { RequestTimeout = Timeout.InfiniteTimeSpan }));
            return new SugarSyncHttp(transport, api, transfer, endpoints, context, logger);
        }
        catch
        {
            api?.Dispose();
            transport.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Sends a request and returns the answer whatever its status. Transport failures, time-outs and rate
    /// limits are <see cref="StorageException"/>s; the caller's cancellation is an <see cref="OperationCanceledException"/>.
    /// </summary>
    /// <param name="request">The request; its address must lie on the API host.</param>
    /// <param name="transfer">Send through the upload client (no time limit of its own).</param>
    /// <param name="completion">When the call returns.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    public async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        bool transfer,
        HttpCompletionOption completion,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Uri uri = request.RequestUri ?? throw new ArgumentException("The request has no address.", nameof(request));
        if (!Endpoints.MayCarryToken(uri))
        {
            SugarSyncLog.UntrustedServiceAddress(_logger);
            throw new StorageException(
                StorageErrorKind.Unknown,
                $"The address '{uri.Host}' is not the service's API host; the request was not sent.");
        }

        long started = Stopwatch.GetTimestamp();
        HttpResponseMessage response = await (transfer ? _transfer : _api).SendAsync(request, completion, cancellationToken).ConfigureAwait(false);
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            SugarSyncLog.Exchange(_logger, request.Method.Method, uri.AbsolutePath, (int)response.StatusCode, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }

        return response;
    }

    /// <summary>An XML request body; the pipeline may send it again.</summary>
    public static HttpContent Xml(byte[] body)
    {
        ArgumentNullException.ThrowIfNull(body);
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(SugarSyncConstants.XmlMediaType) { CharSet = "UTF-8" };
        return content;
    }

    /// <summary>Releases the clients and the connection pool.</summary>
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _api.Dispose();
            _transfer.Dispose();
            _transport.Dispose();
        }

        return ValueTask.CompletedTask;
    }
}
