using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;
using Drivio.Providers.Filen.Crypto;

namespace Drivio.Providers.Filen.Api;

/// <summary>
/// The wire protocol of the Filen API v3: JSON calls to the gateway, chunk uploads to an ingest host and chunk
/// downloads from an egest host. Thread-safe; every call is one exchange (plus a failover to the next host of
/// the role when a host cannot be connected to at all).
/// </summary>
/// <remarks>
/// <para>
/// JSON calls are <c>POST</c> with a JSON body or <c>GET</c>, authorised with <c>Authorization: Bearer
/// &lt;API key&gt;</c> (the service's SDK sends the word <c>anonymous</c> before sign-in, and so does this
/// client). A <c>POST</c> carries the <c>Checksum</c> header: SHA-512 of the body in hexadecimal, as the SDK
/// sends it. Answers are the envelope <c>{ status, message, code, data }</c>; <c>status: false</c> is a failure
/// whatever the HTTP status (<see cref="FilenErrors"/>).
/// </para>
/// <para>
/// A chunk upload is <c>POST /v3/upload?uuid=…&amp;index=…&amp;parent=…&amp;uploadKey=…&amp;hash=…</c> with the
/// encrypted chunk as body, <c>hash</c> being SHA-512 of that body in hexadecimal; the answer names the bucket
/// and region the file's chunks are kept in. A chunk download is <c>GET /&lt;region&gt;/&lt;bucket&gt;/&lt;uuid&gt;/&lt;index&gt;</c>
/// and answers the encrypted chunk.
/// </para>
/// </remarks>
internal sealed class FilenApi
{
    /// <summary>How many hosts of a role one request tries when hosts cannot be connected to.</summary>
    internal const int MaxHostAttempts = 3;

    private static readonly MediaTypeHeaderValue JsonType = new("application/json") { CharSet = "utf-8" };
    private static readonly MediaTypeHeaderValue BinaryType = new("application/octet-stream");

    private readonly HttpClient _http;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private string? _apiKey;

    /// <summary>Creates the client.</summary>
    /// <param name="http">The provider HTTP pipeline (proxy, time limits, Retry-After); not owned.</param>
    /// <param name="endpoints">The hosts.</param>
    /// <param name="logger">The provider's logger.</param>
    /// <param name="clock">The clock for <c>Retry-After</c> dates.</param>
    public FilenApi(HttpClient http, FilenEndpoints endpoints, ILogger logger, TimeProvider clock)
    {
        _http = http;
        Endpoints = endpoints;
        _logger = logger;
        _clock = clock;
    }

    /// <summary>The hosts.</summary>
    public FilenEndpoints Endpoints { get; }

    /// <summary>The API key of the session; <c>null</c> before sign-in. Confidential.</summary>
    public string? ApiKey
    {
        get => Volatile.Read(ref _apiKey);
        set => Volatile.Write(ref _apiKey, value);
    }

    // ------------------------------------------------------------------------------------------ JSON calls

    /// <summary>A <c>POST</c> with a JSON body whose answer carries data.</summary>
    public async Task<TResponse> PostAsync<TRequest, TResponse>(
        string path,
        TRequest body,
        JsonTypeInfo<TRequest> requestType,
        JsonTypeInfo<TResponse> responseType,
        CancellationToken cancellationToken,
        ItemId? item = null,
        bool anonymous = false)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(body, requestType);
        JsonElement data = await ExchangeJsonAsync(HttpMethod.Post, path, json, item, anonymous, cancellationToken).ConfigureAwait(false);
        return Read(data, responseType, path);
    }

    /// <summary>A <c>POST</c> with a JSON body whose answer carries no data of interest.</summary>
    public async Task PostAsync<TRequest>(string path, TRequest body, JsonTypeInfo<TRequest> requestType, CancellationToken cancellationToken, ItemId? item = null)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(body, requestType);
        await ExchangeJsonAsync(HttpMethod.Post, path, json, item, anonymous: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A <c>GET</c> whose answer carries data.</summary>
    public async Task<TResponse> GetAsync<TResponse>(string path, JsonTypeInfo<TResponse> responseType, CancellationToken cancellationToken)
    {
        JsonElement data = await ExchangeJsonAsync(HttpMethod.Get, path, null, null, anonymous: false, cancellationToken).ConfigureAwait(false);
        return Read(data, responseType, path);
    }

    // ------------------------------------------------------------------------------------------ chunks

    /// <summary>Uploads one encrypted chunk of a file.</summary>
    /// <param name="uuid">The new file's uuid.</param>
    /// <param name="index">The chunk index, from 0.</param>
    /// <param name="parent">The parent folder's uuid.</param>
    /// <param name="uploadKey">The upload's random key, the same for every chunk.</param>
    /// <param name="encrypted">The encrypted chunk.</param>
    /// <param name="cancellationToken">Cancels the upload of the chunk.</param>
    /// <returns>Where the service keeps the file's chunks.</returns>
    public async Task<UploadChunkResponse> UploadChunkAsync(
        string uuid,
        int index,
        string parent,
        string uploadKey,
        ReadOnlyMemory<byte> encrypted,
        CancellationToken cancellationToken)
    {
        string query = string.Create(
            CultureInfo.InvariantCulture,
            $"v3/upload?uuid={Uri.EscapeDataString(uuid)}&index={index}&parent={Uri.EscapeDataString(parent)}&uploadKey={Uri.EscapeDataString(uploadKey)}&hash={FilenCrypto.Sha512Hex(encrypted.Span)}");
        const string Operation = "POST /v3/upload";
        HttpResponseMessage response = await SendAsync(
            Endpoints.Ingest,
            host =>
            {
                var request = new HttpRequestMessage(HttpMethod.Post, new Uri(host, query))
                {
                    Content = new ReadOnlyMemoryContent(encrypted),
                };
                request.Content.Headers.ContentType = BinaryType;
                Authorize(request, anonymous: false);
                return request;
            },
            "/v3/upload",
            cancellationToken).ConfigureAwait(false);

        using (response)
        {
            byte[] payload = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            JsonElement data = ParseEnvelope(response, payload, Operation, null);
            UploadChunkResponse result = Read(data, FilenJsonContext.Default.UploadChunkResponse, "/v3/upload");
            if (string.IsNullOrEmpty(result.Bucket) || string.IsNullOrEmpty(result.Region))
            {
                throw new StorageException(StorageErrorKind.Unknown, "The Filen ingest answer named no bucket or region.") { ProviderCode = "no_bucket" };
            }

            return result;
        }
    }

    /// <summary>Downloads one encrypted chunk of a file.</summary>
    /// <param name="region">The file's region.</param>
    /// <param name="bucket">The file's bucket.</param>
    /// <param name="uuid">The file's uuid.</param>
    /// <param name="index">The chunk index, from 0.</param>
    /// <param name="item">The file's handle, for failures.</param>
    /// <param name="cancellationToken">Cancels the download.</param>
    /// <returns>The chunk as stored.</returns>
    public async Task<byte[]> DownloadChunkAsync(string region, string bucket, string uuid, int index, ItemId item, CancellationToken cancellationToken)
    {
        string path = string.Create(
            CultureInfo.InvariantCulture,
            $"{Uri.EscapeDataString(region)}/{Uri.EscapeDataString(bucket)}/{Uri.EscapeDataString(uuid)}/{index}");
        HttpResponseMessage response = await SendAsync(
            Endpoints.Egest,
            host =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, new Uri(host, path));
                Authorize(request, anonymous: false);
                return request;
            },
            "/<chunk>",
            cancellationToken).ConfigureAwait(false);

        using (response)
        {
            if (response.StatusCode != HttpStatusCode.OK)
            {
                byte[] body = await ReadBoundedAsync(response.Content, 64 * 1024, cancellationToken).ConfigureAwait(false) ?? [];
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    throw StorageException.NotFound(item);
                }

                ParseEnvelope(response, body, "GET <chunk>", item);
                throw FilenErrors.FromApi((int)response.StatusCode, null, null, "GET <chunk>", item, RetryAfter(response));
            }

            return await ReadBoundedAsync(response.Content, FilenCrypto.MaxEncryptedChunkSize, cancellationToken).ConfigureAwait(false)
                ?? throw StorageException.Integrity("a Filen chunk is larger than any chunk the service stores", item);
        }
    }

    // ------------------------------------------------------------------------------------------ exchange

    private async Task<JsonElement> ExchangeJsonAsync(HttpMethod method, string path, byte[]? body, ItemId? item, bool anonymous, CancellationToken cancellationToken)
    {
        string operation = method.Method + " " + path;
        string relative = path.TrimStart('/');
        string? checksum = body is null ? null : FilenCrypto.Sha512Hex(body);
        HttpResponseMessage response = await SendAsync(
            Endpoints.Gateway,
            host =>
            {
                var request = new HttpRequestMessage(method, new Uri(host, relative));
                if (body is not null)
                {
                    request.Content = new ByteArrayContent(body);
                    request.Content.Headers.ContentType = JsonType;
                    request.Headers.TryAddWithoutValidation("Checksum", checksum);
                }

                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                Authorize(request, anonymous);
                return request;
            },
            path,
            cancellationToken).ConfigureAwait(false);

        using (response)
        {
            byte[] payload = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            return ParseEnvelope(response, payload, operation, item);
        }
    }

    private void Authorize(HttpRequestMessage request, bool anonymous)
    {
        string? key = anonymous ? null : ApiKey;
        if (!anonymous && string.IsNullOrEmpty(key))
        {
            throw StorageException.AuthenticationRequired("The Filen session has no API key.");
        }

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key ?? "anonymous");
    }

    /// <summary>Sends a request to the pool's current host, moving on to the next host when nothing could be sent.</summary>
    private async Task<HttpResponseMessage> SendAsync(FilenHostPool pool, Func<Uri, HttpRequestMessage> build, string pathForLog, CancellationToken cancellationToken)
    {
        Uri[] hosts = pool.Order(MaxHostAttempts);
        for (int attempt = 0; ; attempt++)
        {
            Uri host = hosts[attempt];
            using HttpRequestMessage request = build(host);
            long started = Stopwatch.GetTimestamp();
            try
            {
                HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                FilenLog.Exchange(_logger, request.Method.Method, host.Host, pathForLog, (int)response.StatusCode, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                return response;
            }
            catch (StorageException exception) when (attempt + 1 < hosts.Length && NothingWasSent(exception) && !cancellationToken.IsCancellationRequested)
            {
                pool.MarkUnreachable(host);
                FilenLog.HostFailover(_logger, pool.Role, host.Host);
            }
            catch (HttpRequestException exception) when (!cancellationToken.IsCancellationRequested)
            {
                // The shared pipeline classifies transport failures; this is a fallback for a bare transport.
                StorageException mapped = StorageException.From(exception, request.Method.Method + " " + host.Host);
                if (attempt + 1 < hosts.Length && NothingWasSent(mapped))
                {
                    pool.MarkUnreachable(host);
                    FilenLog.HostFailover(_logger, pool.Role, host.Host);
                    continue;
                }

                throw mapped;
            }
        }
    }

    /// <summary>Whether a failure happened before anything reached the host (name resolution, connect, TLS).</summary>
    internal static bool NothingWasSent(StorageException exception)
    {
        if (exception.Kind is not (StorageErrorKind.Offline or StorageErrorKind.UntrustedServer))
        {
            return false;
        }

        for (Exception? inner = exception.InnerException; inner is not null; inner = inner.InnerException)
        {
            if (inner is HttpRequestException http)
            {
                return http.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError;
            }
        }

        return false;
    }

    /// <summary>Reads the envelope: the data on success, a <see cref="StorageException"/> otherwise.</summary>
    private JsonElement ParseEnvelope(HttpResponseMessage response, byte[] payload, string operation, ItemId? item)
    {
        int status = (int)response.StatusCode;
        TimeSpan? retryAfter = RetryAfter(response);
        JsonElement root;
        try
        {
            using JsonDocument document = JsonDocument.Parse(payload);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw FilenErrors.FromApi(status, null, null, operation, item, retryAfter);
            }

            throw new StorageException(StorageErrorKind.Transient, $"{operation} answered with something that is not JSON.") { ProviderCode = "200" };
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new StorageException(StorageErrorKind.Transient, $"{operation} answered with JSON that is not an envelope.") { ProviderCode = status.ToString(CultureInfo.InvariantCulture) };
        }

        bool ok = root.TryGetProperty("status", out JsonElement flag) && flag.ValueKind == JsonValueKind.True;
        if (!ok || response.StatusCode != HttpStatusCode.OK)
        {
            string? code = root.TryGetProperty("code", out JsonElement c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
            string? message = root.TryGetProperty("message", out JsonElement m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            throw FilenErrors.FromApi(status, code, message, operation, item, retryAfter);
        }

        return root.TryGetProperty("data", out JsonElement data) ? data : root;
    }

    private static T Read<T>(JsonElement data, JsonTypeInfo<T> type, string path)
    {
        try
        {
            return data.Deserialize(type) ?? throw new JsonException("null");
        }
        catch (JsonException exception)
        {
            throw new StorageException(StorageErrorKind.Unknown, $"The Filen answer of {path} has an unexpected shape.", exception);
        }
    }

    private TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        RetryConditionHeaderValue? header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta)
        {
            return delta;
        }

        if (header?.Date is { } date)
        {
            TimeSpan wait = date - (response.Headers.Date ?? _clock.GetUtcNow());
            return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }

        return null;
    }

    /// <summary>Reads a body of at most <paramref name="limit"/> bytes; <c>null</c> when it is longer.</summary>
    private static async Task<byte[]?> ReadBoundedAsync(HttpContent content, int limit, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is { } announced && announced > limit)
        {
            return null;
        }

        Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            byte[] buffer = new byte[Math.Min(limit + 1, (int)(content.Headers.ContentLength ?? 81920) + 1)];
            int filled = 0;
            while (true)
            {
                if (filled == buffer.Length)
                {
                    if (buffer.Length > limit)
                    {
                        return null;
                    }

                    Array.Resize(ref buffer, Math.Min(limit + 1, buffer.Length * 2));
                }

                int read = await stream.ReadAsync(buffer.AsMemory(filled), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                filled += read;
            }

            return filled == buffer.Length ? buffer : buffer[..filled];
        }
    }
}
