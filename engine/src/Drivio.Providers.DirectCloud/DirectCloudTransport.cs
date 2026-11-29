using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth.Http;

namespace Drivio.Providers.DirectCloud;

/// <summary>The answer of one call: the parsed JSON, or the fact that the service refused the access token.</summary>
/// <param name="Root">The JSON answer; default when <paramref name="Rejected"/>.</param>
/// <param name="Rejected">The answer was HTTP 401 or a failure that says the token is no longer accepted.</param>
/// <param name="ServerDate">The answer's <c>Date</c> header: the service's clock, for times it states in absolute terms.</param>
internal readonly record struct DirectCloudAnswer(JsonElement Root, bool Rejected, DateTimeOffset? ServerDate = null);

/// <summary>
/// The HTTP side of the service: the pipelines with the drive's proxy and time limits (from the shared
/// provider HTTP library), the address of every call with the <c>lang</c> parameter, the device headers the
/// reference requires from applications, and the reading of JSON answers. Knows nothing about tokens beyond
/// putting a given one into the <c>access_token</c> header.
/// </summary>
/// <remarks>
/// Two clients share nothing but configuration: <see cref="Http"/> limits every request to the drive's request
/// time without progress; <see cref="Upload"/> has no limit of its own, because an upload's body is watched
/// by <see cref="RequestWatch"/> instead. Content (download addresses) goes through <see cref="Http"/> without
/// the token. Thread-safe.
/// </remarks>
internal sealed class DirectCloudTransport : IDisposable
{
    private static readonly ProviderHttpOptions UploadOptions = ProviderHttpOptions.Default with { RequestTimeout = Timeout.InfiniteTimeSpan };

    private readonly DirectCloudSettings _settings;
    private readonly ILogger _logger;
    private readonly string _base;
    private int _disposed;

    private DirectCloudTransport(DirectCloudSettings settings, HttpClient http, HttpClient upload, TimeSpan requestTimeout, TimeProvider clock, ILogger logger)
    {
        _settings = settings;
        Http = http;
        Upload = upload;
        RequestTimeout = requestTimeout;
        Clock = clock;
        _logger = logger;
        _base = settings.ApiBase.AbsoluteUri.TrimEnd('/');
    }

    /// <summary>The client of ordinary calls and downloads.</summary>
    public HttpClient Http { get; }

    /// <summary>The client of uploads (no total time limit; see <see cref="RequestWatch"/>).</summary>
    public HttpClient Upload { get; }

    /// <summary>The longest time a request may make no progress.</summary>
    public TimeSpan RequestTimeout { get; }

    /// <summary>The clock.</summary>
    public TimeProvider Clock { get; }

    /// <summary>The API server, as <c>host[:port]</c>, for messages.</summary>
    public string Host => _settings.ApiBase.Authority;

    /// <summary>The settings the transport was made for.</summary>
    public DirectCloudSettings Settings => _settings;

    /// <summary>Creates the clients for a drive.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidConfiguration"/> for a proxy HTTP cannot use.</exception>
    public static DirectCloudTransport Create(ProviderContext context, DirectCloudSettings settings, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(settings);
        HttpClient http = ProviderHttp.CreateClient(context);
        try
        {
            HttpClient upload = ProviderHttp.CreateClient(context, null, UploadOptions);
            return new DirectCloudTransport(settings, http, upload, context.Timeouts.Request, context.Clock, logger);
        }
        catch
        {
            http.Dispose();
            throw;
        }
    }

    /// <summary>Percent-encodes a node (or any value) for a path segment.</summary>
    public static string Segment(string value) => Uri.EscapeDataString(value);

    /// <summary>The address of a call: the API server, the path, the query and <c>lang</c>.</summary>
    public Uri Address(string path, IEnumerable<KeyValuePair<string, string>>? query = null)
    {
        var builder = new StringBuilder(_base).Append(path).Append('?');
        if (query is not null)
        {
            foreach (KeyValuePair<string, string> pair in query)
            {
                builder.Append(Uri.EscapeDataString(pair.Key)).Append('=').Append(Uri.EscapeDataString(pair.Value)).Append('&');
            }
        }

        builder.Append("lang=").Append(DirectCloudConstants.Language);
        return new Uri(builder.ToString());
    }

    /// <summary>A request with the device headers and, when given, the access token.</summary>
    public HttpRequestMessage CreateRequest(HttpMethod method, Uri address, string? token)
    {
        var request = new HttpRequestMessage(method, address);
        request.Headers.TryAddWithoutValidation(DirectCloudConstants.DeviceIdHeader, _settings.DeviceId);
        request.Headers.TryAddWithoutValidation(DirectCloudConstants.DeviceNameHeader, DirectCloudConstants.DeviceName);
        request.Headers.TryAddWithoutValidation(DirectCloudConstants.OsVersionHeader, DirectCloudConstants.OsVersion);
        request.Headers.TryAddWithoutValidation(DirectCloudConstants.AppVersionHeader, _settings.AppVersion);
        request.Headers.Accept.ParseAdd("application/json");
        if (token is not null)
        {
            request.Headers.TryAddWithoutValidation(DirectCloudConstants.AccessTokenHeader, token);
        }

        return request;
    }

    /// <summary>A <c>multipart/form-data</c> body of text fields, the documented form of every POST call.</summary>
    public static MultipartFormDataContent Form(IEnumerable<KeyValuePair<string, string>> fields)
    {
        var form = new MultipartFormDataContent("drivio-" + Guid.NewGuid().ToString("N"));
        foreach (KeyValuePair<string, string> field in fields)
        {
            var content = new StringContent(field.Value, Encoding.UTF8);
            content.Headers.ContentType = null;
            form.Add(content, field.Key);
        }

        return form;
    }

    /// <summary>
    /// Sends a request and reads its JSON answer. The request is disposed. HTTP 401 and failure answers
    /// that say the token is no longer accepted come back as <see cref="DirectCloudAnswer.Rejected"/>; other
    /// HTTP failures are thrown through the shared HTTP table; a body that is not JSON is a transient failure.
    /// </summary>
    /// <param name="client">The client to use.</param>
    /// <param name="request">The request.</param>
    /// <param name="operation">What is being done, for messages (no secrets, no names).</param>
    /// <param name="item">The item the call is about, for failures and debug logging.</param>
    /// <param name="watch">The time limit of a request with a body; <c>null</c> for the client's own limit.</param>
    /// <param name="body">The upload body, whose own failure is reported instead of the broken connection.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    public async Task<DirectCloudAnswer> SendAsync(
        HttpClient client,
        HttpRequestMessage request,
        string operation,
        ItemId? item,
        RequestWatch? watch,
        MultipartUploadContent? body,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        using (request)
        {
            DirectCloudLog.Request(_logger, operation, item?.Value ?? string.Empty);
            CancellationToken token = watch?.Token ?? cancellationToken;
            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            }
            catch (Exception exception) when (Translate(exception, operation, watch, body, cancellationToken) is { } failure)
            {
                throw failure;
            }

            using (response)
            {
                watch?.Kick();
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    return new DirectCloudAnswer(default, true, response.Headers.Date);
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw StorageException.FromHttpStatus(
                        (int)response.StatusCode,
                        "DirectCloud " + operation,
                        GetRetryAfter(response, Clock),
                        item);
                }

                JsonElement root;
                try
                {
                    root = await ReadJsonAsync(response.Content, operation, token).ConfigureAwait(false);
                }
                catch (Exception exception) when (Translate(exception, operation, watch, null, cancellationToken) is { } failure)
                {
                    throw failure;
                }

                if (!DirectCloudErrors.IsSuccess(root) && DirectCloudErrors.IsSessionFailure(DirectCloudErrors.MessageOf(root), DirectCloudErrors.CodeOf(root)))
                {
                    return new DirectCloudAnswer(root, true, response.Headers.Date);
                }

                return new DirectCloudAnswer(root, false, response.Headers.Date);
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
    /// caller's own cancellation, failures already classified).
    /// </summary>
    internal static Exception? Translate(Exception exception, string operation, RequestWatch? watch, MultipartUploadContent? body, CancellationToken cancellationToken)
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
            return StorageException.Timeout("DirectCloud " + operation, exception);
        }

        return exception switch
        {
            StorageException => null,
            ObjectDisposedException => null,
            HttpRequestException { StatusCode: HttpStatusCode.ProxyAuthenticationRequired } =>
                new StorageException(StorageErrorKind.ProxyAuthenticationRequired, $"DirectCloud {operation} failed: the proxy asks for credentials.", exception)
                {
                    ProviderCode = "407",
                },
            HttpRequestException or IOException or OperationCanceledException or TimeoutException => StorageException.From(exception, "DirectCloud " + operation),
            _ => null,
        };
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Http.Dispose();
        Upload.Dispose();
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpContent content, string operation, CancellationToken cancellationToken)
    {
        Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            try
            {
                using JsonDocument document = await JsonDocument.ParseAsync(stream, default, cancellationToken).ConfigureAwait(false);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    throw new JsonException("The answer is not a JSON object.");
                }

                return document.RootElement.Clone();
            }
            catch (JsonException exception)
            {
                throw new StorageException(StorageErrorKind.Transient, $"DirectCloud {operation}: the answer is not the documented JSON.", exception)
                {
                    ProviderCode = "invalid.response",
                };
            }
        }
    }
}
