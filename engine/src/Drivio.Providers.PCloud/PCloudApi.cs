using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;

namespace Drivio.Providers.PCloud;

/// <summary>The parameters of one API call, in the order they are sent.</summary>
internal sealed class PCloudQuery
{
    private readonly List<KeyValuePair<string, string>> _pairs = [];

    /// <summary>The parameters.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Pairs => _pairs;

    public PCloudQuery Add(string key, string value)
    {
        _pairs.Add(new(key, value));
        return this;
    }

    public PCloudQuery Add(string key, long value) => Add(key, value.ToString(CultureInfo.InvariantCulture));

    /// <summary>Adds an integer switch set to 1 (the service's way of saying "yes").</summary>
    public PCloudQuery Flag(string key) => Add(key, "1");

    /// <summary>The parameters as a URL query (without '?'), every value percent-encoded as UTF-8.</summary>
    public string ToQueryString()
    {
        var builder = new StringBuilder();
        foreach (KeyValuePair<string, string> pair in _pairs)
        {
            if (builder.Length > 0)
            {
                builder.Append('&');
            }

            builder.Append(Uri.EscapeDataString(pair.Key)).Append('=').Append(Uri.EscapeDataString(pair.Value));
        }

        return builder.ToString();
    }
}

/// <summary>
/// The HTTP JSON interface of one data centre: builds the method addresses, sends the requests through the
/// authorised pipeline of the shared sign-in library, and turns the answers into JSON or into
/// <see cref="StorageException"/>s. The service answers failures with HTTP 200 and a non-zero <c>result</c>;
/// HTTP failures (proxies, overload) are mapped through the shared HTTP table.
/// </summary>
/// <remarks>
/// Every call asks for times as Unix timestamps (the documented global parameter <c>timeformat</c>). The
/// access token travels in the <c>Authorization</c> header added by the pipeline, never in an address, so no
/// address this class builds is confidential. Thread-safe.
/// </remarks>
internal sealed class PCloudApi
{
    private readonly ILogger _logger;

    public PCloudApi(PCloudRegion region, HttpClient http, HttpClient upload, HttpClient anonymous, TimeSpan requestTimeout, TimeProvider clock, ILogger logger)
    {
        Region = region;
        Http = http;
        Upload = upload;
        Anonymous = anonymous;
        RequestTimeout = requestTimeout;
        Clock = clock;
        _logger = logger;
    }

    /// <summary>The data centre.</summary>
    public PCloudRegion Region { get; }

    /// <summary>The authorised client with the drive's request time limit.</summary>
    public HttpClient Http { get; }

    /// <summary>The authorised client without a total time limit, for request bodies (their progress is watched instead).</summary>
    public HttpClient Upload { get; }

    /// <summary>The client for content servers, which must not see the token.</summary>
    public HttpClient Anonymous { get; }

    /// <summary>The longest time a request may make no progress.</summary>
    public TimeSpan RequestTimeout { get; }

    /// <summary>The clock.</summary>
    public TimeProvider Clock { get; }

    /// <summary>The address of an API method with its parameters.</summary>
    public Uri MethodUri(string method, PCloudQuery? query)
    {
        string text = query is null || query.Pairs.Count == 0 ? string.Empty : query.ToQueryString() + "&";
        return new Uri(Region.BaseUri, method + "?" + text + "timeformat=timestamp");
    }

    /// <summary>Calls a method without a body and returns its answer.</summary>
    /// <param name="method">The method name.</param>
    /// <param name="query">The parameters; <c>null</c> for none.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <param name="item">The item the call is about, for failures.</param>
    /// <param name="context">How result codes are read.</param>
    public Task<JsonElement> CallAsync(
        string method,
        PCloudQuery? query,
        CancellationToken cancellationToken,
        ItemId? item = null,
        PCloudErrorContext context = PCloudErrorContext.Item)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, MethodUri(method, query));
        return SendAsync(Http, request, method, item, context, null, null, cancellationToken);
    }

    /// <summary>
    /// Sends a prepared request and returns the answer. The request is disposed. With a watch, the watch's
    /// token bounds the request and a lapse of the watch is a time-out; with a body, a failure of the body's
    /// source is reported instead of the broken connection it caused.
    /// </summary>
    public async Task<JsonElement> SendAsync(
        HttpClient client,
        HttpRequestMessage request,
        string method,
        ItemId? item,
        PCloudErrorContext context,
        RequestWatch? watch,
        UploadBodyContent? body,
        CancellationToken cancellationToken)
    {
        using (request)
        {
            PCloudLog.Request(_logger, method, item?.Value ?? string.Empty);
            CancellationToken token = watch?.Token ?? cancellationToken;
            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            }
            catch (Exception exception) when (Translate(exception, method, watch, body, cancellationToken) is { } failure)
            {
                throw failure;
            }

            using (response)
            {
                watch?.Kick();
                if (!response.IsSuccessStatusCode)
                {
                    throw StorageException.FromHttpStatus(
                        (int)response.StatusCode,
                        "pCloud " + method,
                        GetRetryAfter(response, Clock),
                        item);
                }

                JsonElement root;
                try
                {
                    root = await ReadJsonAsync(response.Content, method, token).ConfigureAwait(false);
                }
                catch (Exception exception) when (Translate(exception, method, watch, null, cancellationToken) is { } failure)
                {
                    throw failure;
                }

                if (PCloudJson.GetInt64(root, "result") is not { } result || result is < int.MinValue or > int.MaxValue)
                {
                    throw new StorageException(StorageErrorKind.Transient, $"pCloud {method}: the answer has no result code.")
                    {
                        ProviderCode = "invalid.response",
                    };
                }

                if (!PCloudErrors.IsSuccess((int)result))
                {
                    StorageException failure = PCloudErrors.FromResult((int)result, PCloudJson.GetString(root, "error"), method, context, item);
                    PCloudLog.RequestFailed(_logger, method, (int)result, failure.Kind);
                    throw failure;
                }

                return root;
            }
        }
    }

    /// <summary>The wait a <c>Retry-After</c> header asks for, measured against the answer's own date.</summary>
    public static TimeSpan? GetRetryAfter(HttpResponseMessage response, TimeProvider clock)
    {
        if (response.Headers.RetryAfter is not { } header)
        {
            return null;
        }

        if (header.Delta is { } delta)
        {
            return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        }

        if (header.Date is { } date)
        {
            TimeSpan wait = date - (response.Headers.Date ?? clock.GetUtcNow());
            return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }

        return null;
    }

    /// <summary>
    /// Turns what a send threw into the failure to report; <c>null</c> lets the original propagate (the
    /// caller's own cancellation).
    /// </summary>
    internal static Exception? Translate(Exception exception, string method, RequestWatch? watch, UploadBodyContent? body, CancellationToken cancellationToken)
    {
        if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        if (body?.Failure is { } bodyFailure)
        {
            return bodyFailure;
        }

        if (watch?.TimedOut == true)
        {
            return StorageException.Timeout("pCloud " + method, exception);
        }

        return exception switch
        {
            StorageException => null,
            ObjectDisposedException => null,
            HttpRequestException { StatusCode: HttpStatusCode.ProxyAuthenticationRequired } =>
                new StorageException(StorageErrorKind.ProxyAuthenticationRequired, $"pCloud {method} failed: the proxy asks for credentials.", exception)
                {
                    ProviderCode = "407",
                },
            HttpRequestException or IOException or OperationCanceledException or TimeoutException => StorageException.From(exception, "pCloud " + method),
            _ => null,
        };
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpContent content, string method, CancellationToken cancellationToken)
    {
        Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            try
            {
                using JsonDocument document = await JsonDocument.ParseAsync(stream, default, cancellationToken).ConfigureAwait(false);
                return document.RootElement.Clone();
            }
            catch (JsonException exception)
            {
                throw new StorageException(StorageErrorKind.Transient, $"pCloud {method}: the answer is not JSON.", exception)
                {
                    ProviderCode = "invalid.response",
                };
            }
        }
    }
}
