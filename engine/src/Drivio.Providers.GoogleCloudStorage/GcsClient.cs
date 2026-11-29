using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;

namespace Drivio.Providers.GoogleCloudStorage;

/// <summary>How one request is sent and how its failures are read.</summary>
internal readonly record struct GcsRequest
{
    /// <summary>What is being done, for messages and logs; never contains a name, a token or an address.</summary>
    public required string Operation { get; init; }

    /// <summary>What the request is about.</summary>
    public GcsErrorContext Context { get; init; }

    /// <summary>The item concerned, for failures.</summary>
    public ItemId? Item { get; init; }

    /// <summary>
    /// Whether the request may be sent again after the service answered 408, 429 or 5xx: reads, requests
    /// with a generation precondition, requests that only create a session or ask about one.
    /// </summary>
    public bool Idempotent { get; init; }

    /// <summary>Statuses besides 2xx that the caller handles itself (404 for lookups, 308 for upload sessions, ...).</summary>
    public int[]? Accept { get; init; }

    /// <summary>Hand the answer over as soon as its headers arrived (downloads).</summary>
    public bool Streaming { get; init; }
}

/// <summary>
/// Sends the requests of the provider through the drive's authorised pipeline (<see cref="Drivio.Providers.OAuth.OAuthSession.Http"/>:
/// access token, refresh on 401, short <c>Retry-After</c> waits, time limits and transport failures as storage
/// failures), adds the service's retry guidance - truncated exponential back-off after 408, 429 and 5xx for
/// requests that may be repeated - and turns error answers into <see cref="StorageException"/>s.
/// </summary>
/// <remarks>Thread-safe; one instance per connection.</remarks>
internal sealed class GcsClient
{
    private static readonly MediaTypeHeaderValue JsonType = new("application/json") { CharSet = "UTF-8" };

    private readonly HttpClient _http;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly IReadOnlyList<TimeSpan>? _retryDelays;

    public GcsClient(HttpClient http, GcsEndpoints endpoints, string? userProject, ILogger logger, TimeProvider clock, IReadOnlyList<TimeSpan>? retryDelays)
    {
        _http = http;
        Endpoints = endpoints;
        UserProject = userProject;
        _logger = logger;
        _clock = clock;
        _retryDelays = retryDelays;
    }

    /// <summary>The service addresses.</summary>
    public GcsEndpoints Endpoints { get; }

    /// <summary>The project billed for requests to a requester-pays bucket; <c>null</c> otherwise.</summary>
    public string? UserProject { get; }

    // ------------------------------------------------------------------------------------------------------
    // Addresses

    /// <summary>An address of the JSON API: the path below <c>storage/v1/</c> (segments already escaped) and the query.</summary>
    public Uri Api(string path, GcsQuery? query = null) => Build(Endpoints.Api, path, query, storage: true);

    /// <summary>An address of the upload API: the path below <c>upload/storage/v1/</c> and the query.</summary>
    public Uri Upload(string path, GcsQuery? query = null) => Build(Endpoints.Upload, path, query, storage: true);

    /// <summary>An address of another Google service (no billing project is added).</summary>
    public static Uri Service(Uri baseUri, string path, GcsQuery? query = null) => Build(baseUri, path, query, storage: false, userProject: null);

    private Uri Build(Uri baseUri, string path, GcsQuery? query, bool storage) => Build(baseUri, path, query, storage, UserProject);

    private static Uri Build(Uri baseUri, string path, GcsQuery? query, bool storage, string? userProject)
    {
        var builder = new StringBuilder(baseUri.AbsoluteUri);
        builder.Append(path);
        GcsQuery effective = query ?? new GcsQuery();
        if (storage && userProject is not null)
        {
            effective.Add("userProject", userProject);
        }

        effective.AppendTo(builder);
        return new Uri(builder.ToString());
    }

    // ------------------------------------------------------------------------------------------------------
    // Sending

    /// <summary>Sends a request and returns an answer with a success status or one of <see cref="GcsRequest.Accept"/>.</summary>
    /// <param name="create">Creates the request; called once per attempt.</param>
    /// <param name="request">How to send it.</param>
    /// <param name="cancellationToken">Cancels the request and the pauses between attempts.</param>
    /// <exception cref="StorageException">The mapped failure.</exception>
    public async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> create, GcsRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(create);
        for (int attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            HttpResponseMessage response;
            using (HttpRequestMessage message = create())
            {
                try
                {
                    response = await _http.SendAsync(
                        message,
                        request.Streaming ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (StorageException exception) when (request.Idempotent && attempt < MaxRetries && GcsErrors.IsRetryableFailure(exception)
                    && (exception.RetryAfter is null || exception.RetryAfter <= GcsConstants.MaxRetryDelay))
                {
                    TimeSpan wait = exception.RetryAfter ?? Delay(attempt);
                    GcsLog.Retrying(_logger, request.Operation, GcsErrors.GetStatus(exception), wait.TotalSeconds, attempt + 1);
                    await Task.Delay(wait, _clock, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                catch (StorageException exception) when (exception.ItemId is null && request.Item is not null)
                {
                    throw WithItem(exception, request.Item.Value);
                }
                catch (HttpRequestException exception) when (!cancellationToken.IsCancellationRequested)
                {
                    throw StorageException.From(exception, request.Operation);
                }
            }

            int status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode || (request.Accept is { } accept && Array.IndexOf(accept, status) >= 0))
            {
                return response;
            }

            GcsFailure failure;
            try
            {
                failure = await ReadFailureAsync(response, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                response.Dispose();
            }

            // A longer wait than the back-off's longest pause is the caller's to schedule: it is reported with the failure.
            if (request.Idempotent && attempt < MaxRetries && GcsErrors.IsRetryableStatus(status)
                && (failure.RetryAfter is null || failure.RetryAfter <= GcsConstants.MaxRetryDelay))
            {
                TimeSpan wait = failure.RetryAfter ?? Delay(attempt);
                GcsLog.Retrying(_logger, request.Operation, status, wait.TotalSeconds, attempt + 1);
                await Task.Delay(wait, _clock, cancellationToken).ConfigureAwait(false);
                continue;
            }

            throw GcsErrors.Map(failure, request.Operation, request.Context, request.Item);
        }
    }

    /// <summary>Sends a request and reads its JSON answer.</summary>
    public async Task<T> SendJsonAsync<T>(Func<HttpRequestMessage> create, JsonTypeInfo<T> type, GcsRequest request, CancellationToken cancellationToken)
        where T : class
    {
        using HttpResponseMessage response = await SendAsync(create, request with { Streaming = false }, cancellationToken).ConfigureAwait(false);
        return await ReadJsonAsync(response, type, request.Operation, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends a lookup and reads its JSON answer; <c>null</c> when the service answers 404.</summary>
    public async Task<T?> TryGetJsonAsync<T>(Func<HttpRequestMessage> create, JsonTypeInfo<T> type, GcsRequest request, CancellationToken cancellationToken)
        where T : class
    {
        using HttpResponseMessage response = await SendAsync(create, request with { Accept = [404], Streaming = false, Idempotent = true }, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        return await ReadJsonAsync(response, type, request.Operation, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads a JSON answer.</summary>
    public static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response, JsonTypeInfo<T> type, string operation, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (body.ConfigureAwait(false))
            {
                return await JsonSerializer.DeserializeAsync(body, type, cancellationToken).ConfigureAwait(false)
                    ?? throw Malformed(operation, null);
            }
        }
        catch (JsonException exception)
        {
            throw Malformed(operation, exception);
        }
    }

    /// <summary>A JSON request body.</summary>
    public static HttpContent Json<T>(T value, JsonTypeInfo<T> type)
    {
        var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(value, type));
        content.Headers.ContentType = JsonType;
        return content;
    }

    /// <summary>Reads the error answer of the service.</summary>
    public async Task<GcsFailure> ReadFailureAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        int status = (int)response.StatusCode;
        TimeSpan? retryAfter = GetRetryAfter(response);
        string? reason = null;
        string? message = null;
        try
        {
            byte[] body = await ReadLimitedAsync(response.Content, GcsConstants.MaxErrorBodyBytes, cancellationToken).ConfigureAwait(false);
            if (body.Length > 0)
            {
                GcsErrorEnvelope? envelope = JsonSerializer.Deserialize(body, GcsJsonContext.Default.GcsErrorEnvelope);
                if (envelope?.Error is { } error)
                {
                    reason = error.Errors is [{ Reason: { Length: > 0 } first }, ..] ? first : error.Status;
                    message = error.Message ?? (error.Errors is [{ Message: { } itemMessage }, ..] ? itemMessage : null);
                }
            }
        }
        catch (JsonException)
        {
            // Not the error envelope (a proxy's page, an empty answer): the status decides.
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException or StorageException && !cancellationToken.IsCancellationRequested)
        {
            // The error body could not be read; the status still decides.
        }

        return new GcsFailure(status, reason, message, retryAfter);
    }

    /// <summary>The <c>Retry-After</c> header as a wait: seconds, or a date measured against the answer's own <c>Date</c>.</summary>
    public TimeSpan? GetRetryAfter(HttpResponseMessage response)
    {
        RetryConditionHeaderValue? header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta)
        {
            return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        }

        if (header?.Date is { } date)
        {
            TimeSpan wait = date - (response.Headers.Date ?? _clock.GetUtcNow());
            return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }

        return null;
    }

    private int MaxRetries => _retryDelays?.Count ?? GcsConstants.MaxServiceRetries;

    /// <summary>The pause before retry number <paramref name="attempt"/> + 1: doubling from one second, at most 16 seconds, with random jitter.</summary>
    private TimeSpan Delay(int attempt)
    {
        if (_retryDelays is { } fixedDelays)
        {
            return fixedDelays[Math.Min(attempt, fixedDelays.Count - 1)];
        }

        double seconds = Math.Min(GcsConstants.MaxRetryDelay.TotalSeconds, GcsConstants.FirstRetryDelay.TotalSeconds * Math.Pow(2, attempt));
        return TimeSpan.FromSeconds(seconds * (0.5 + (Random.Shared.NextDouble() * 0.5)));
    }

    private static StorageException WithItem(StorageException exception, ItemId item) =>
        new(exception.Kind, exception.Message, exception.InnerException)
        {
            IsTransient = exception.IsTransient,
            RetryAfter = exception.RetryAfter,
            ItemId = item,
            Path = exception.Path,
            ProviderCode = exception.ProviderCode,
            ProviderMessage = exception.ProviderMessage,
            SettingKey = exception.SettingKey,
        };

    private static StorageException Malformed(string operation, Exception? inner) =>
        new(StorageErrorKind.Transient, $"{operation}: the service's answer is not the expected JSON.", inner)
        {
            ProviderCode = "invalid.response",
        };

    private static async Task<byte[]> ReadLimitedAsync(HttpContent content, int limit, CancellationToken cancellationToken)
    {
        Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            using var buffer = new MemoryStream();
            byte[] chunk = new byte[8192];
            while (buffer.Length < limit)
            {
                int read = await stream.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, limit - buffer.Length)), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                buffer.Write(chunk, 0, read);
            }

            return buffer.ToArray();
        }
    }
}

/// <summary>The query of a request, built in order and escaped.</summary>
internal sealed class GcsQuery
{
    private readonly List<KeyValuePair<string, string>> _values = [];

    /// <summary>Adds a parameter; a <c>null</c> value is left out.</summary>
    public GcsQuery Add(string name, string? value)
    {
        if (value is not null)
        {
            _values.Add(new(name, value));
        }

        return this;
    }

    /// <summary>Adds a numeric parameter; a <c>null</c> value is left out.</summary>
    public GcsQuery Add(string name, long? value) =>
        value is { } number ? Add(name, number.ToString(CultureInfo.InvariantCulture)) : this;

    /// <summary>Adds a boolean parameter when it is true.</summary>
    public GcsQuery AddFlag(string name, bool value) => value ? Add(name, "true") : this;

    /// <summary>Appends <c>?a=b&amp;c=d</c> (nothing when empty).</summary>
    public void AppendTo(StringBuilder builder)
    {
        for (int index = 0; index < _values.Count; index++)
        {
            builder.Append(index == 0 ? '?' : '&');
            builder.Append(Uri.EscapeDataString(_values[index].Key)).Append('=').Append(Uri.EscapeDataString(_values[index].Value));
        }
    }
}
