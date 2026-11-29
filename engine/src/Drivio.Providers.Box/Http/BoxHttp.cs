using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.Box.Api;
using Drivio.Providers.OAuth;
using Drivio.Providers.OAuth.Http;

namespace Drivio.Providers.Box.Http;

/// <summary>Which HTTP client a request goes through.</summary>
internal enum BoxChannel
{
    /// <summary>Content API calls: access token, the drive's request time limit, rate-limit handling.</summary>
    Api = 0,

    /// <summary>Uploads and the long poll: access token and rate-limit handling, time limit by progress (<see cref="TransferWatchdog"/>).</summary>
    Transfer = 1,

    /// <summary>Pre-signed download addresses on the content hosts: no token.</summary>
    Anonymous = 2,
}

/// <summary>The outcome of a request whose failure the caller wants to look at before mapping it.</summary>
/// <typeparam name="T">The type of the answer.</typeparam>
internal sealed class BoxResult<T>
    where T : class
{
    private BoxResult(T? value, BoxError? error)
    {
        Value = value;
        Error = error;
    }

    /// <summary>The answer; <c>null</c> on failure (or for an empty success).</summary>
    public T? Value { get; }

    /// <summary>The failure; <c>null</c> on success.</summary>
    public BoxError? Error { get; }

    /// <summary>Whether the request succeeded.</summary>
    public bool Ok => Error is null;

    public static BoxResult<T> Success(T? value) => new(value, null);

    public static BoxResult<T> Failure(BoxError error) => new(null, error);
}

/// <summary>
/// The HTTP side of one connection: the OAuth session of the drive (token kept valid, proxy, time limits)
/// with its token-carrying and anonymous clients, a third client for transfers whose time limit counts from
/// the last progress, JSON request and answer handling, and the error body of failed answers.
/// </summary>
/// <remarks>
/// Redirects are never followed automatically: a download answers with the address of the content host,
/// which is fetched without the token, and a thumbnail that cannot be rendered answers with a placeholder
/// that must not be shown as a thumbnail. Thread-safe.
/// </remarks>
internal sealed class BoxHttp : IAsyncDisposable
{
    private static readonly ProviderHttpOptions HttpOptions = ProviderHttpOptions.Default with { AllowAutoRedirect = false };

    private readonly SocketsHttpHandler _transferTransport;
    private readonly HttpClient _transfer;
    private readonly ILogger _logger;
    private int _disposed;

    private BoxHttp(OAuthSession session, SocketsHttpHandler transferTransport, HttpClient transfer, BoxEndpoints endpoints, ProviderContext context, ILogger logger)
    {
        Session = session;
        _transferTransport = transferTransport;
        _transfer = transfer;
        Endpoints = endpoints;
        Clock = context.Clock;
        RequestTimeout = context.Timeouts.Request;
        _logger = logger;
    }

    /// <summary>The OAuth session of the drive.</summary>
    public OAuthSession Session { get; }

    /// <summary>The service's addresses.</summary>
    public BoxEndpoints Endpoints { get; }

    /// <summary>The drive's clock.</summary>
    public TimeProvider Clock { get; }

    /// <summary>The drive's request time limit (longest time without progress).</summary>
    public TimeSpan RequestTimeout { get; }

    /// <summary>Creates the HTTP side of a connection. No I/O.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidConfiguration"/> for a proxy kind HTTP cannot use.</exception>
    public static BoxHttp Create(ProviderContext context, BoxEndpoints endpoints, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(endpoints);
        OAuthSession session = OAuthSession.Create(context, endpoints.OAuth, new OAuthSessionOptions { Http = HttpOptions });
        SocketsHttpHandler? transport = null;
        try
        {
            transport = ProviderHttp.CreateTransport(context, HttpOptions);
            HttpMessageHandler pipeline = ProviderHttp.CreatePipeline(
                context,
                transport,
                session.Tokens,
                HttpOptions with { RequestTimeout = Timeout.InfiniteTimeSpan });
            HttpClient transfer = ProviderHttp.CreateClient(context, pipeline);
            return new BoxHttp(session, transport, transfer, endpoints, context, logger);
        }
        catch
        {
            transport?.Dispose();
            session.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
    }

    /// <summary>Sends a request and returns the answer whatever its status. Transport failures are <see cref="StorageException"/>s.</summary>
    public async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        BoxChannel channel,
        CancellationToken cancellationToken,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Uri uri = request.RequestUri ?? throw new ArgumentException("The request has no address.", nameof(request));
        HttpClient client;
        switch (channel)
        {
            case BoxChannel.Anonymous:
                request.Options.Set(ProviderHttpRequestOptions.Anonymous, true);
                client = Session.AnonymousHttp;
                break;
            default:
                if (!Endpoints.MayCarryToken(uri))
                {
                    BoxLog.UntrustedServiceAddress(_logger);
                    throw new StorageException(
                        StorageErrorKind.Unknown,
                        $"The service handed out an address on '{uri.Host}', which is not one of its hosts; the request was not sent.");
                }

                client = channel == BoxChannel.Transfer ? _transfer : Session.Http;
                break;
        }

        long started = Stopwatch.GetTimestamp();
        HttpResponseMessage response = await client.SendAsync(request, completion, cancellationToken).ConfigureAwait(false);
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            string resource = channel == BoxChannel.Anonymous ? uri.Host : uri.AbsolutePath;
            BoxLog.Exchange(_logger, request.Method.Method, resource, (int)response.StatusCode, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }

        return response;
    }

    /// <summary>Sends a JSON request and reads a JSON answer; failures come back as <see cref="BoxResult{T}.Error"/>.</summary>
    public async Task<BoxResult<T>> TrySendAsync<T>(
        HttpMethod method,
        Uri uri,
        JsonNode? body,
        JsonTypeInfo<T>? answer,
        CancellationToken cancellationToken,
        Action<HttpRequestMessage>? configure = null,
        BoxChannel channel = BoxChannel.Api)
        where T : class
    {
        using var request = new HttpRequestMessage(method, uri);
        if (body is not null)
        {
            request.Content = Json(body);
        }

        configure?.Invoke(request);
        using HttpResponseMessage response = await SendAsync(request, channel, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return BoxResult<T>.Failure(await BoxErrors.ReadAsync(response, Clock, cancellationToken).ConfigureAwait(false));
        }

        if (answer is null)
        {
            return BoxResult<T>.Success(null);
        }

        return BoxResult<T>.Success(await ReadAsync(response, answer, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Sends a JSON request and reads a JSON answer; failures are thrown, mapped by <see cref="BoxErrors"/>.</summary>
    public async Task<T> SendAsync<T>(
        HttpMethod method,
        Uri uri,
        JsonNode? body,
        JsonTypeInfo<T> answer,
        string operation,
        ItemId? item,
        CancellationToken cancellationToken,
        Action<HttpRequestMessage>? configure = null)
        where T : class
    {
        BoxResult<T> result = await TrySendAsync(method, uri, body, answer, cancellationToken, configure).ConfigureAwait(false);
        if (result.Error is { } error)
        {
            throw BoxErrors.ToException(error, operation, item);
        }

        return result.Value ?? throw new StorageException(StorageErrorKind.Unknown, $"{operation}: the service sent an empty answer.");
    }

    /// <summary>Reads a JSON answer.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.Unknown"/> when the answer is not the expected document.</exception>
    public static async Task<T> ReadAsync<T>(HttpResponseMessage response, JsonTypeInfo<T> answer, CancellationToken cancellationToken)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(response);
        try
        {
            Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                return await JsonSerializer.DeserializeAsync(stream, answer, cancellationToken).ConfigureAwait(false)
                    ?? throw new StorageException(StorageErrorKind.Unknown, "The service sent an empty document.");
            }
        }
        catch (JsonException exception)
        {
            throw new StorageException(StorageErrorKind.Unknown, "The service sent an answer that is not the expected document.", exception);
        }
    }

    /// <summary>A JSON body that the pipeline may send again.</summary>
    public static HttpContent Json(JsonNode body)
    {
        ArgumentNullException.ThrowIfNull(body);
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(body.ToJsonString()));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return content;
    }

    /// <summary>Releases the clients, the transport and the OAuth session.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _transfer.Dispose();
        _transferTransport.Dispose();
        await Session.DisposeAsync().ConfigureAwait(false);
    }
}
