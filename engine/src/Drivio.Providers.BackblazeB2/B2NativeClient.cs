using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.BackblazeB2;

/// <summary>A pooled HTTP client for the version 4 B2 Native API. Tokens and upload addresses stay in memory.</summary>
internal sealed class B2NativeClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
    private readonly HttpClient _http;
    private readonly Uri _authorizationEndpoint;
    private readonly string _keyId;
    private readonly string _applicationKey;
    private readonly TimeSpan _timeout;
    private readonly SemaphoreSlim _authorizationGate = new(1, 1);
    private B2Session? _session;

    public B2NativeClient(ProviderContext context, Uri? authorizationEndpoint = null)
    {
        _keyId = context.GetRequired(FieldKeys.AccessKeyId);
        _applicationKey = context.Secrets.Get(FieldKeys.SecretKey) ?? throw StorageException.MissingSetting(FieldKeys.SecretKey);
        _authorizationEndpoint = authorizationEndpoint ?? new Uri("https://api.backblazeb2.com/b2api/v4/b2_authorize_account");
        _timeout = context.Timeouts.Request;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            UseProxy = context.Proxy is not null,
            Proxy = context.Proxy?.ToWebProxy(),
            ConnectTimeout = context.Timeouts.Connect,
            MaxConnectionsPerServer = 16,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        if (!_http.DefaultRequestHeaders.UserAgent.TryParseAdd(context.UserAgent))
        {
            _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Drivio", null));
        }
    }

    public B2Session Session => Volatile.Read(ref _session)
        ?? throw new InvalidOperationException("The B2 Native API is not authorised.");

    public async Task<B2Session> AuthorizeAsync(bool force, CancellationToken cancellationToken)
    {
        if (!force && Volatile.Read(ref _session) is { } existing)
        {
            return existing;
        }

        await _authorizationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!force && _session is { } current)
            {
                return current;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, _authorizationEndpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(_keyId + ":" + _applicationKey)));
            using HttpResponseMessage response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
            JsonElement body = await ReadJsonAsync(response, "Authorising the application key", cancellationToken).ConfigureAwait(false);
            JsonElement storage = body.GetProperty("apiInfo").GetProperty("storageApi");
            JsonElement allowed = storage.GetProperty("allowed");
            List<B2Bucket>? buckets = null;
            if (allowed.TryGetProperty("buckets", out JsonElement list) && list.ValueKind == JsonValueKind.Array)
            {
                buckets = [];
                foreach (JsonElement bucket in list.EnumerateArray())
                {
                    if (bucket.TryGetProperty("id", out JsonElement id) && id.GetString() is { Length: > 0 } bucketId)
                    {
                        string? bucketName = bucket.TryGetProperty("name", out JsonElement name)
                            && name.ValueKind == JsonValueKind.String ? name.GetString() : null;
                        buckets.Add(new B2Bucket(bucketId, bucketName));
                    }
                }
            }

            var capabilities = new HashSet<string>(StringComparer.Ordinal);
            if (allowed.TryGetProperty("capabilities", out JsonElement capabilityList)
                && capabilityList.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement capability in capabilityList.EnumerateArray())
                {
                    if (capability.ValueKind == JsonValueKind.String && capability.GetString() is { } value)
                    {
                        capabilities.Add(value);
                    }
                }
            }

            var session = new B2Session(
                body.GetProperty("accountId").GetString() ?? throw InvalidAnswer(),
                body.GetProperty("authorizationToken").GetString() ?? throw InvalidAnswer(),
                SafeAddress(storage.GetProperty("apiUrl").GetString()),
                SafeAddress(storage.GetProperty("downloadUrl").GetString()),
                storage.TryGetProperty("s3ApiUrl", out JsonElement s3Address)
                    && s3Address.ValueKind == JsonValueKind.String ? SafeAddress(s3Address.GetString()) : null,
                buckets,
                capabilities,
                allowed.TryGetProperty("namePrefix", out JsonElement prefix) && prefix.ValueKind == JsonValueKind.String ? prefix.GetString() : null,
                storage.TryGetProperty("absoluteMinimumPartSize", out JsonElement minimum) && minimum.TryGetInt64(out long min)
                    ? min : 5_000_000,
                storage.TryGetProperty("recommendedPartSize", out JsonElement recommended) && recommended.TryGetInt64(out long part)
                    ? part : 100_000_000);
            Volatile.Write(ref _session, session);
            return session;
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new StorageException(StorageErrorKind.NotSupported, "The B2 authorisation answer could not be read.", exception);
        }
        finally
        {
            _authorizationGate.Release();
        }
    }

    public async Task<T> CallAsync<T>(string action, object arguments, CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            B2Session session = await AuthorizeAsync(force: false, cancellationToken).ConfigureAwait(false);
            Uri address = new(session.ApiUrl.AbsoluteUri.TrimEnd('/') + "/b2api/v4/" + action);
            using var request = new HttpRequestMessage(HttpMethod.Post, address);
            request.Headers.TryAddWithoutValidation("Authorization", session.AuthorizationToken);
            request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(arguments, JsonOptions));
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using HttpResponseMessage response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                await AuthorizeAsync(force: true, cancellationToken).ConfigureAwait(false);
                continue;
            }

            JsonElement answer = await ReadJsonAsync(response, action, cancellationToken).ConfigureAwait(false);
            try
            {
                return answer.Deserialize<T>(JsonOptions) ?? throw InvalidAnswer();
            }
            catch (JsonException exception)
            {
                throw new StorageException(StorageErrorKind.NotSupported, "The B2 answer could not be read.", exception);
            }
        }
    }

    public async Task<HttpResponseMessage> DownloadAsync(Uri address, long offset, long? length, CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            B2Session session = await AuthorizeAsync(force: false, cancellationToken).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.TryAddWithoutValidation("Authorization", session.AuthorizationToken);
            if (offset > 0 || length is not null)
            {
                request.Headers.Range = new RangeHeaderValue(offset, length is { } count ? checked(offset + count - 1) : null);
            }

            HttpResponseMessage response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                response.Dispose();
                await AuthorizeAsync(force: true, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                using (response)
                {
                    throw await ErrorAsync(response, "Downloading a file", cancellationToken).ConfigureAwait(false);
                }
            }

            return response;
        }
    }

    public async Task<T> UploadAsync<T>(B2UploadAddress address, Stream content, long length, string fileName,
        string contentType, DateTimeOffset? modifiedUtc, int? partNumber, string? expectedSha1,
        IProgress<long>? progress, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, SafeAddress(address.UploadUrl));
        request.Headers.TryAddWithoutValidation("Authorization", address.AuthorizationToken);
        request.Headers.TryAddWithoutValidation("X-Bz-Content-Sha1", "hex_digits_at_end");
        if (partNumber is { } number)
        {
            request.Headers.TryAddWithoutValidation("X-Bz-Part-Number", number.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        else
        {
            request.Headers.TryAddWithoutValidation("X-Bz-File-Name", Uri.EscapeDataString(fileName));
            if (modifiedUtc is { } modified)
            {
                request.Headers.TryAddWithoutValidation("X-Bz-Info-src_last_modified_millis",
                    modified.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        var source = new B2Sha1TrailerStream(content, length, expectedSha1, progress);
        request.Content = new StreamContent(source);
        request.Content.Headers.ContentLength = checked(length + 40);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        using HttpResponseMessage response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (expectedSha1 is not null && source.CalculatedSha1 is { } calculated
            && !string.Equals(expectedSha1, calculated, StringComparison.OrdinalIgnoreCase))
        {
            // The provided trailer was rejected by B2, so no mismatching object can be committed.
            throw StorageException.Integrity("the uploaded content differs from the expected SHA1");
        }

        JsonElement answer = await ReadJsonAsync(response, "Uploading a file", cancellationToken).ConfigureAwait(false);
        try
        {
            return answer.Deserialize<T>(JsonOptions) ?? throw InvalidAnswer();
        }
        catch (JsonException exception)
        {
            throw new StorageException(StorageErrorKind.NotSupported, "The B2 upload answer could not be read.", exception);
        }
    }

    public static Uri SafeAddress(string? text)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out Uri? address)
            || !(address.Scheme == Uri.UriSchemeHttps || (address.Scheme == Uri.UriSchemeHttp && address.IsLoopback))
            || !string.IsNullOrEmpty(address.UserInfo))
        {
            throw new StorageException(StorageErrorKind.NotSupported, "The B2 answer supplied an unsafe address.");
        }

        return address;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(_timeout);
        try
        {
            return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException exception)
        {
            throw StorageException.Timeout("Calling the B2 Native API", exception);
        }
        catch (HttpRequestException exception)
        {
            throw new StorageException(StorageErrorKind.Offline, "The B2 endpoint could not be reached.", exception);
        }
    }

    private async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, string operation, CancellationToken cancellationToken)
    {
        string body = await ReadBodyAsync(response, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw Error(response.StatusCode, body, operation);
        }

        try
        {
            using JsonDocument json = JsonDocument.Parse(body);
            return json.RootElement.Clone();
        }
        catch (JsonException exception)
        {
            throw new StorageException(StorageErrorKind.NotSupported, "The B2 answer could not be read.", exception);
        }
    }

    private async Task<StorageException> ErrorAsync(HttpResponseMessage response, string operation, CancellationToken cancellationToken) =>
        Error(response.StatusCode, await ReadBodyAsync(response, cancellationToken).ConfigureAwait(false), operation);

    private async Task<string> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(_timeout);
        try
        {
            return await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException exception)
        {
            throw StorageException.Timeout("Reading the B2 Native API response", exception);
        }
    }

    private static StorageException Error(HttpStatusCode status, string body, string operation)
    {
        string? code = null;
        try
        {
            using JsonDocument json = JsonDocument.Parse(body);
            code = json.RootElement.TryGetProperty("code", out JsonElement value) ? value.GetString() : null;
        }
        catch (JsonException)
        {
            // The HTTP status remains authoritative if the error body is malformed.
        }

        StorageException mapped = StorageException.FromHttpStatus((int)status, operation);
        return new StorageException(mapped.Kind, operation, mapped) { ProviderCode = code };
    }

    private static InvalidOperationException InvalidAnswer() => new("A required B2 response field is missing.");

    public void Dispose()
    {
        _http.Dispose();
        _authorizationGate.Dispose();
    }
}
