using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;
using Drivio.Providers.SasLsaf.Configuration;
using Drivio.Providers.WebDav;

namespace Drivio.Providers.SasLsaf.Api;

/// <summary>
/// The client of the server's REST interface for one address: session sign-in with the drive's account,
/// properties of items, version lists and version content, and the check-out actions (<see cref="LsafRoutes"/>).
/// </summary>
/// <remarks>
/// <para>
/// Sessions: the token of the sign-in goes with every request. A request the server refuses with 401 signs in
/// again once - single-flight, so that parallel requests that find the same token stale share one new sign-in -
/// and is repeated; a second refusal is <see cref="StorageErrorKind.AuthenticationRequired"/>.
/// </para>
/// <para>
/// Connections: one pooled handler with the drive's TLS versions, proxy and connect limit. A certificate that
/// the system does not trust is accepted only when the WebDAV side trusts it - its thumbprint pinned with the
/// drive or accepted by the user (<see cref="WebDavConnectionView.IsTrustedCertificate"/>). Every request runs
/// under the drive's inactivity limit.
/// Thread-safe; nothing blocks a thread on I/O.
/// </para>
/// </remarks>
internal sealed class LsafApiClient : IDisposable
{
    private const int MaxErrorBodyBytes = 8 * 1024;

    private readonly HttpClient _http;
    private readonly LsafSettings _settings;
    private readonly Func<NetworkCredential?> _credentials;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _logonGate = new(1, 1);
    private string? _token;
    private string? _signedInUser;
    private int _disposed;

    public LsafApiClient(
        LsafEndpoint endpoint,
        LsafSettings settings,
        Func<X509Certificate?, SslPolicyErrors, bool> isTrusted,
        Func<NetworkCredential?> credentials,
        IWebProxy? proxy,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(isTrusted);
        ArgumentNullException.ThrowIfNull(credentials);
        Endpoint = endpoint;
        _settings = settings;
        _credentials = credentials;
        _logger = logger;
        ApiBase = new Uri(endpoint.ServerUri, LsafSettings.EncodePath(settings.ApiRootPath));

        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = true,
            ConnectTimeout = settings.ConnectTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
            MaxConnectionsPerServer = 8,
            UseProxy = proxy is not null,
            Proxy = proxy,
        };

        if (endpoint.Secure)
        {
            handler.SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = settings.TlsProtocols,
                RemoteCertificateValidationCallback = (_, certificate, _, errors) => isTrusted(certificate, errors),
            };
        }

        _http = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };

        if (!_http.DefaultRequestHeaders.UserAgent.TryParseAdd(settings.UserAgent))
        {
            _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Drivio", null));
        }
    }

    /// <summary>The address this client talks to.</summary>
    public LsafEndpoint Endpoint { get; }

    /// <summary>The root of the REST interface, ending with '/'.</summary>
    public Uri ApiBase { get; }

    /// <summary>The account the service reported at sign-in (or the account name signed in with); <c>null</c> before the first sign-in.</summary>
    public string? SignedInUser => Volatile.Read(ref _signedInUser);

    /// <summary>Whether a session token is held.</summary>
    public bool HasSession => Volatile.Read(ref _token) is not null;

    /// <summary>The SHA-256 thumbprint of a certificate as upper-case hex, the form the drive pins.</summary>
    public static string Thumbprint(X509Certificate certificate) => Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));

    // ------------------------------------------------------------------------------------------ session

    /// <summary>Signs in and replaces the session token.</summary>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.AuthenticationRequired"/> (account refused), <see cref="StorageErrorKind.AccessDenied"/>,
    /// <see cref="StorageErrorKind.NotFound"/> or <see cref="StorageErrorKind.NotSupported"/> (no REST interface at the address),
    /// or a connection-level kind.
    /// </exception>
    public async Task LogOnAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        await _logonGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Volatile.Write(ref _token, await LogOnCoreAsync(cancellationToken).ConfigureAwait(false));
        }
        finally
        {
            _logonGate.Release();
        }
    }

    /// <summary>Ends the session; does nothing without one. A session the server already forgot counts as ended.</summary>
    public async Task LogOffAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        string? token = Interlocked.Exchange(ref _token, null);
        if (token is null)
        {
            return;
        }

        using HttpRequestMessage request = NewRequest(HttpMethod.Post, LsafRoutes.LogOff);
        request.Headers.TryAddWithoutValidation(LsafRoutes.TokenHeader, token);
        request.Content = new ByteArrayContent([]);
        using HttpResponseMessage response = await SendCoreAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.Unauthorized)
        {
            throw await FailureAsync(response, LsafOperation.LogOff, null, cancellationToken).ConfigureAwait(false);
        }

        SasLsafLog.SignedOut(_logger, Endpoint.Display);
    }

    private async Task<string> LogOnCoreAsync(CancellationToken cancellationToken)
    {
        NetworkCredential credential = _credentials()
            ?? throw new StorageException(StorageErrorKind.AuthenticationRequired, "No account is available for the repository interface.");
        using HttpRequestMessage request = NewRequest(HttpMethod.Post, LsafRoutes.LogOn);
        string pair = credential.UserName + ":" + credential.Password;
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(pair)));
        request.Content = new ByteArrayContent([]);
        using HttpResponseMessage response = await SendCoreAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw await FailureAsync(response, LsafOperation.LogOn, null, cancellationToken).ConfigureAwait(false);
        }

        string? token = response.Headers.TryGetValues(LsafRoutes.TokenHeader, out IEnumerable<string>? values) ? values.FirstOrDefault()?.Trim() : null;
        if (string.IsNullOrEmpty(token))
        {
            throw new StorageException(StorageErrorKind.NotSupported, "The server answered the sign-in without a session token; it does not offer the repository interface.")
            {
                ProviderCode = ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture),
            };
        }

        string? user = null;
        byte[] body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        if (body.Length > 0 && body[0] == (byte)'{')
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(body);
                user = LsafJson.GetText(document.RootElement, "userId") ?? LsafJson.GetText(document.RootElement, "userName");
            }
            catch (JsonException)
            {
                // The account in the answer is a courtesy; the token is what counts.
                user = null;
            }
        }

        Volatile.Write(ref _signedInUser, string.IsNullOrWhiteSpace(user) ? credential.UserName : user.Trim());
        SasLsafLog.SignedIn(_logger, Endpoint.Display);
        return token;
    }

    /// <summary>The current token, or a new one when there is none or the current one is <paramref name="stale"/>.</summary>
    private async Task<string> EnsureTokenAsync(string? stale, CancellationToken cancellationToken)
    {
        string? current = Volatile.Read(ref _token);
        if (current is not null && !string.Equals(current, stale, StringComparison.Ordinal))
        {
            return current;
        }

        await _logonGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            current = Volatile.Read(ref _token);
            if (current is not null && !string.Equals(current, stale, StringComparison.Ordinal))
            {
                return current;
            }

            current = await LogOnCoreAsync(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _token, current);
            return current;
        }
        finally
        {
            _logonGate.Release();
        }
    }

    // ------------------------------------------------------------------------------------------ resources

    /// <summary>The properties of an item; <c>null</c> when nothing exists at the path.</summary>
    public async Task<LsafItem?> GetItemAsync(LsafArea area, string path, ItemId? item, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendAsync(
            () => NewJsonRequest(HttpMethod.Get, LsafRoutes.Item(area, path)),
            HttpCompletionOption.ResponseContentRead,
            cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw await FailureAsync(response, LsafOperation.Properties, item, cancellationToken).ConfigureAwait(false);
        }

        using JsonDocument document = await ReadJsonAsync(response, LsafOperation.Properties, cancellationToken).ConfigureAwait(false);
        return LsafJson.ParseItem(document.RootElement, path);
    }

    /// <summary>The properties of every item of a folder, all pages; <c>null</c> when the folder does not exist.</summary>
    public async Task<IReadOnlyList<LsafItem>?> ListChildrenAsync(LsafArea area, string path, CancellationToken cancellationToken)
    {
        var items = new List<LsafItem>();
        long offset = 0;
        while (true)
        {
            long pageOffset = offset;
            using HttpResponseMessage response = await SendAsync(
                () => NewJsonRequest(HttpMethod.Get, LsafRoutes.Children(area, path, pageOffset, LsafRoutes.PageSize)),
                HttpCompletionOption.ResponseContentRead,
                cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw await FailureAsync(response, LsafOperation.Children, null, cancellationToken).ConfigureAwait(false);
            }

            using JsonDocument document = await ReadJsonAsync(response, LsafOperation.Children, cancellationToken).ConfigureAwait(false);
            int count = 0;
            foreach (JsonElement entry in LsafJson.Entries(document.RootElement))
            {
                LsafItem child = LsafJson.ParseItem(entry);
                count++;
                if (child.Name.Length > 0)
                {
                    items.Add(child);
                }
            }

            offset += count;
            long? total = LsafJson.TotalCount(document.RootElement);
            if (count == 0 || (total is { } known ? offset >= known : count < LsafRoutes.PageSize))
            {
                return items;
            }
        }
    }

    /// <summary>The versions of a repository file, in the order the service lists them.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.NotFound"/> when the file does not exist, or a connection-level kind.</exception>
    public async Task<IReadOnlyList<LsafVersion>> ListVersionsAsync(string path, ItemId item, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendAsync(
            () => NewJsonRequest(HttpMethod.Get, LsafRoutes.Versions(path)),
            HttpCompletionOption.ResponseContentRead,
            cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw await FailureAsync(response, LsafOperation.Versions, item, cancellationToken).ConfigureAwait(false);
        }

        using JsonDocument document = await ReadJsonAsync(response, LsafOperation.Versions, cancellationToken).ConfigureAwait(false);
        var versions = new List<LsafVersion>();
        foreach (JsonElement entry in LsafJson.Entries(document.RootElement))
        {
            if (LsafJson.ParseVersion(entry) is { } version)
            {
                versions.Add(version);
            }
        }

        return versions;
    }

    /// <summary>
    /// Opens the content of a repository file or of one of its versions from <paramref name="offset"/>, at
    /// most <paramref name="length"/> bytes. A server that ignores the range is read by skipping.
    /// </summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.NotFound"/> when the file or the version does not exist, or a connection-level kind.</exception>
    public async Task<Stream> OpenContentAsync(string path, string? version, long offset, long? length, ItemId item, CancellationToken cancellationToken)
    {
        if (length == 0)
        {
            return new MemoryStream([], writable: false);
        }

        HttpResponseMessage response = await SendAsync(
            () =>
            {
                HttpRequestMessage request = NewRequest(HttpMethod.Get, LsafRoutes.Contents(path, version));
                if (offset > 0 || length is not null)
                {
                    request.Headers.Range = new RangeHeaderValue(offset, length is { } count ? offset + count - 1 : null);
                }

                return request;
            },
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        try
        {
            switch (response.StatusCode)
            {
                case HttpStatusCode.PartialContent:
                case HttpStatusCode.OK:
                    {
                        long skip = response.StatusCode == HttpStatusCode.OK ? offset : 0;
                        Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                        return new LsafContentStream(response, body, _settings.RequestTimeout, skip, length);
                    }

                case HttpStatusCode.RequestedRangeNotSatisfiable:
                    response.Dispose();
                    return new MemoryStream([], writable: false);
                default:
                    throw await FailureAsync(response, LsafOperation.Content, item, cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    /// <summary>Runs a document-management action on a repository file and returns the service's answer.</summary>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.CheckedOut"/> for every refusal of the service, <see cref="StorageErrorKind.NotFound"/>,
    /// or a connection-level kind.
    /// </exception>
    public async Task<LsafActionResult> RunActionAsync(
        string path,
        string action,
        IReadOnlyList<KeyValuePair<string, string>> parameters,
        LsafOperation operation,
        ItemId item,
        CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendAsync(
            () =>
            {
                HttpRequestMessage request = NewJsonRequest(HttpMethod.Put, LsafRoutes.Action(path, action, parameters));
                request.Content = new ByteArrayContent([]);
                return request;
            },
            HttpCompletionOption.ResponseContentRead,
            cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw await FailureAsync(response, operation, item, cancellationToken).ConfigureAwait(false);
        }

        byte[] body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        if (body.Length == 0)
        {
            return new LsafActionResult(action, null, null);
        }

        using JsonDocument document = Parse(body, operation);
        LsafActionResult result = LsafJson.ParseAction(document.RootElement, path);
        if (result.Status is { } status && IsFailureStatus(status))
        {
            throw new StorageException(StorageErrorKind.CheckedOut, $"The repository interface reported {LsafErrors.Describe(operation)} as '{status}'.")
            {
                ItemId = item,
                ProviderCode = status,
            };
        }

        SasLsafLog.ActionDone(_logger, action, path, result.Status ?? "done");
        return result;
    }

    // ------------------------------------------------------------------------------------------ plumbing

    private static bool IsFailureStatus(string status) =>
        status.Equals("FAILURE", StringComparison.OrdinalIgnoreCase)
        || status.Equals("FAILED", StringComparison.OrdinalIgnoreCase)
        || status.Equals("ERROR", StringComparison.OrdinalIgnoreCase);

    private HttpRequestMessage NewRequest(HttpMethod method, string relative) =>
        new(method, new Uri(ApiBase, relative))
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };

    private HttpRequestMessage NewJsonRequest(HttpMethod method, string relative)
    {
        HttpRequestMessage request = NewRequest(method, relative);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    /// <summary>
    /// Sends a request built by <paramref name="build"/> with the session token. A 401 answer signs in again
    /// once and sends a fresh request; the caller disposes the response.
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> build, HttpCompletionOption completion, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        string token = await EnsureTokenAsync(null, cancellationToken).ConfigureAwait(false);
        for (int attempt = 0; ; attempt++)
        {
            HttpResponseMessage response;
            using (HttpRequestMessage request = build())
            {
                request.Headers.TryAddWithoutValidation(LsafRoutes.TokenHeader, token);
                response = await SendCoreAsync(request, completion, cancellationToken).ConfigureAwait(false);
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                response.Dispose();
                SasLsafLog.SessionRenewing(_logger, 401);
                token = await EnsureTokenAsync(token, cancellationToken).ConfigureAwait(false);
                continue;
            }

            return response;
        }
    }

    /// <summary>Sends one request under the inactivity limit and maps transport failures.</summary>
    private async Task<HttpResponseMessage> SendCoreAsync(HttpRequestMessage request, HttpCompletionOption completion, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_settings.RequestTimeout);
        long started = Stopwatch.GetTimestamp();
        try
        {
            HttpResponseMessage response = await _http.SendAsync(request, completion, timeout.Token).ConfigureAwait(false);
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                SasLsafLog.Exchange(
                    _logger,
                    request.Method.Method,
                    request.RequestUri?.AbsolutePath ?? string.Empty,
                    (int)response.StatusCode,
                    (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }

            return response;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            throw MapTransportFailure(exception, request.Method.Method);
        }
    }

    private static StorageException MapTransportFailure(Exception exception, string method)
    {
        if (exception is StorageException storage)
        {
            return storage;
        }

        if (exception is OperationCanceledException or TimeoutException)
        {
            return StorageException.Timeout($"{method} to the repository interface", exception);
        }

        bool tls = exception is AuthenticationException
            || exception.InnerException is AuthenticationException
            || exception is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError };
        if (tls)
        {
            return StorageException.UntrustedServer("the certificate of the repository interface was not accepted", exception);
        }

        if (exception is HttpRequestException http)
        {
            if (http.HttpRequestError == HttpRequestError.ProxyTunnelError)
            {
                return http.StatusCode == HttpStatusCode.ProxyAuthenticationRequired
                    ? new StorageException(StorageErrorKind.ProxyAuthenticationRequired, "The proxy refused the credentials.", exception) { ProviderCode = "407" }
                    : StorageException.Offline("the proxy could not open a tunnel", exception);
            }

            if (http.HttpRequestError == HttpRequestError.InvalidResponse)
            {
                return StorageException.Transient($"{method} to the repository interface got an invalid response.", exception);
            }

            return StorageException.Offline($"{method} to the repository interface could not be sent ({http.HttpRequestError})", exception);
        }

        if (exception is IOException or SocketException)
        {
            return StorageException.Offline($"{method} to the repository interface broke off", exception);
        }

        return StorageException.From(exception, method);
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, LsafOperation operation, CancellationToken cancellationToken)
    {
        byte[] body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        return Parse(body, operation);
    }

    private static JsonDocument Parse(byte[] body, LsafOperation operation)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException exception)
        {
            throw StorageException.Transient($"The repository interface answered {LsafErrors.Describe(operation)} with a malformed body.", exception);
        }
    }

    /// <summary>The failure for an unsuccessful response; reads the start of the body for the service's envelope.</summary>
    private static async Task<StorageException> FailureAsync(HttpResponseMessage response, LsafOperation operation, ItemId? item, CancellationToken cancellationToken)
    {
        string? text = null;
        try
        {
            Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                byte[] buffer = new byte[MaxErrorBodyBytes];
                int total = 0;
                int read;
                while (total < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false)) > 0)
                {
                    total += read;
                }

                text = Encoding.UTF8.GetString(buffer, 0, total);
            }
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException or ObjectDisposedException)
        {
            // The body is a courtesy; the status carries the meaning.
            text = null;
        }

        TimeSpan? retryAfter = null;
        if (response.Headers.RetryAfter is { } retry)
        {
            retryAfter = retry.Delta ?? (retry.Date is { } date ? date - DateTimeOffset.UtcNow : null);
        }

        return LsafErrors.Create((int)response.StatusCode, LsafJson.ParseError(text), operation, retryAfter, item);
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _http.Dispose();
        _logonGate.Dispose();
    }
}
