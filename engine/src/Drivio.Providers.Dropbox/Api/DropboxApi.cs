using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth;
using Drivio.Providers.OAuth.Http;

namespace Drivio.Providers.Dropbox.Api;

/// <summary>
/// The HTTP layer of the Dropbox HTTP API v2: remote procedure calls (JSON in, JSON out), content downloads
/// and uploads (argument in the <c>Dropbox-API-Arg</c> header, result in <c>Dropbox-API-Result</c>), and the
/// long poll of the change notification host. Every request carries the drive's root namespace in
/// <c>Dropbox-API-Path-Root</c> once one is set; failed answers become <see cref="DropboxApiException"/>s.
/// </summary>
/// <remarks>
/// <para>
/// Three clients share the sign-in of one <see cref="OAuthSession"/>: the session's own client for calls and
/// downloads (time limit per request and between body chunks), a client for uploads whose time limit is a
/// stall watchdog instead (a 150 MiB body may take longer than a request time-out to send, but it must keep
/// moving), and an anonymous client with a long time limit for the long poll, which the service does not
/// authorise and may hold for up to eight minutes plus jitter.
/// </para>
/// <para>Thread-safe; every member may be called concurrently.</para>
/// </remarks>
internal sealed class DropboxApi : IAsyncDisposable
{
    private const int MaxErrorBodyBytes = 64 * 1024;
    private const int MaxResultBytes = 64 * 1024 * 1024;
    private const string ArgHeader = "Dropbox-API-Arg";
    private const string ResultHeader = "Dropbox-API-Result";
    private const string PathRootHeader = "Dropbox-API-Path-Root";

    private readonly DropboxEndpoints _endpoints;
    private readonly OAuthSession _session;
    private readonly HttpClient _transfer;
    private readonly HttpClient _notify;
    private readonly TimeSpan _idleTimeout;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private string? _pathRoot;
    private int _disposed;

    /// <summary>Creates the clients. Performs no I/O.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidConfiguration"/> for a proxy HTTP cannot use.</exception>
    public DropboxApi(ProviderContext context, DropboxEndpoints endpoints, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(endpoints);
        _endpoints = endpoints;
        _logger = logger;
        _clock = context.Clock;
        _idleTimeout = context.Timeouts.Request > TimeSpan.Zero ? context.Timeouts.Request : Timeout.InfiniteTimeSpan;
        _session = OAuthSession.Create(context, endpoints.OAuth);
        HttpClient? transfer = null;
        try
        {
            transfer = ProviderHttp.CreateClient(context, _session.Tokens, ProviderHttpOptions.Default with { RequestTimeout = TimeSpan.Zero });
            TimeSpan longpollLimit = DropboxConstants.LongpollMaximum + DropboxConstants.LongpollJitter + context.Timeouts.Connect + TimeSpan.FromSeconds(30);
            _notify = ProviderHttp.CreateClient(context, null, ProviderHttpOptions.Default with { RequestTimeout = longpollLimit });
            _transfer = transfer;
        }
        catch
        {
            transfer?.Dispose();
            _session.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
    }

    /// <summary>The sign-in of the connection.</summary>
    public OAuthSession Session => _session;

    /// <summary>
    /// Called when the service rejects the root namespace (HTTP 422, <c>invalid_root</c>) with the root it
    /// reports now; returns whether the request should be sent again with the updated <see cref="PathRoot"/>.
    /// </summary>
    public Func<JsonElement?, CancellationToken, Task<bool>>? RootRejected { get; set; }

    /// <summary>The value of the <c>Dropbox-API-Path-Root</c> header, or <c>null</c> to address the home namespace.</summary>
    public string? PathRoot
    {
        get => Volatile.Read(ref _pathRoot);
        set => Volatile.Write(ref _pathRoot, value);
    }

    /// <summary>Sends a remote procedure call.</summary>
    /// <param name="route">The route, for example <c>files/get_metadata</c>.</param>
    /// <param name="args">The argument document; <c>null</c> for routes without arguments (no body is sent).</param>
    /// <param name="operation">Short description for messages, without paths.</param>
    /// <param name="item">The item concerned, for the failure.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The result document; <see cref="JsonValueKind.Undefined"/> for routes without result.</returns>
    public async Task<JsonElement> CallAsync(string route, byte[]? args, string operation, ItemId? item, CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            ThrowIfDisposed();
            using var request = new HttpRequestMessage(HttpMethod.Post, _endpoints.ApiRoute(route));
            if (args is not null)
            {
                request.Content = new ByteArrayContent(args);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            }

            AddPathRoot(request, route);
            using HttpResponseMessage response = await _session.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return await ReadResultAsync(response, operation, cancellationToken).ConfigureAwait(false);
            }

            DropboxError error = await ReadErrorAsync(response, route, cancellationToken).ConfigureAwait(false);
            if (await ShouldRetryWithNewRootAsync(error, attempt, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            throw DropboxErrors.ToException(error, operation, item);
        }
    }

    /// <summary>Opens a content download (<c>files/download</c>, <c>files/export</c>, <c>files/get_thumbnail_v2</c>).</summary>
    /// <param name="route">The route.</param>
    /// <param name="args">The argument document, sent in the <c>Dropbox-API-Arg</c> header.</param>
    /// <param name="offset">First byte wanted.</param>
    /// <param name="length">Number of bytes wanted; <c>null</c> to the end.</param>
    /// <param name="operation">Short description for messages, without paths.</param>
    /// <param name="item">The item concerned, for the failure.</param>
    /// <param name="cancellationToken">Cancels opening the download.</param>
    /// <returns>The download; the caller disposes it.</returns>
    public async Task<DropboxDownload> DownloadAsync(
        string route,
        byte[] args,
        long offset,
        long? length,
        string operation,
        ItemId? item,
        CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            ThrowIfDisposed();
            using var request = new HttpRequestMessage(HttpMethod.Post, _endpoints.ContentRoute(route));
            request.Headers.TryAddWithoutValidation(ArgHeader, DropboxJson.ToHeader(args));
            bool ranged = offset > 0 || length is not null;
            if (ranged)
            {
                request.Headers.Range = length is { } count
                    ? new RangeHeaderValue(offset, offset + count - 1)
                    : new RangeHeaderValue(offset, null);
            }

            AddPathRoot(request, route);
            HttpResponseMessage response = await _session.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            try
            {
                if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && ranged)
                {
                    response.Dispose();
                    return DropboxDownload.Empty;
                }

                if (!response.IsSuccessStatusCode)
                {
                    DropboxError error = await ReadErrorAsync(response, route, cancellationToken).ConfigureAwait(false);
                    response.Dispose();
                    if (await ShouldRetryWithNewRootAsync(error, attempt, cancellationToken).ConfigureAwait(false))
                    {
                        continue;
                    }

                    throw DropboxErrors.ToException(error, operation, item);
                }

                JsonElement? result = null;
                if (response.Headers.TryGetValues(ResultHeader, out IEnumerable<string>? values) && values.FirstOrDefault() is { Length: > 0 } text)
                {
                    try
                    {
                        result = DropboxJson.ParseHeader(text);
                    }
                    catch (JsonException exception)
                    {
                        throw new StorageException(StorageErrorKind.Transient, $"{operation}: the service sent an unreadable result header.", exception);
                    }
                }

                bool partial = response.StatusCode == HttpStatusCode.PartialContent;
                return new DropboxDownload(response, result, partial);
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }
    }

    /// <summary>
    /// Sends a content upload (<c>files/upload</c>, <c>files/upload_session/*</c>). The time limit of the
    /// request is a stall watchdog: the body must keep moving, and the answer must come within the request
    /// time limit after the last byte.
    /// </summary>
    /// <param name="route">The route.</param>
    /// <param name="args">The argument document, sent in the <c>Dropbox-API-Arg</c> header.</param>
    /// <param name="content">The bytes, read from the current position; <c>null</c> with <paramref name="length"/> 0.</param>
    /// <param name="length">Number of bytes to send.</param>
    /// <param name="progress">Receives the cumulative number of bytes sent; may be <c>null</c>.</param>
    /// <param name="computeHash">Whether to compute the content hash of the bytes sent.</param>
    /// <param name="operation">Short description for messages, without paths.</param>
    /// <param name="item">The item concerned, for the failure.</param>
    /// <param name="cancellationToken">Cancels the upload.</param>
    /// <returns>The result document and the hash of the bytes sent (when asked for).</returns>
    public async Task<(JsonElement Result, string? SentHash)> UploadAsync(
        string route,
        byte[] args,
        Stream? content,
        long length,
        IProgress<long>? progress,
        bool computeHash,
        string operation,
        ItemId? item,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        using var watchdog = _idleTimeout == Timeout.InfiniteTimeSpan ? new CancellationTokenSource() : new CancellationTokenSource(_idleTimeout, _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, watchdog.Token);
        void Kick()
        {
            if (_idleTimeout != Timeout.InfiniteTimeSpan)
            {
                try
                {
                    watchdog.CancelAfter(_idleTimeout);
                }
                catch (ObjectDisposedException)
                {
                    // The request is over.
                }
            }
        }

        var body = new UploadBody(content, length, progress, computeHash, Kick, _clock);
        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoints.ContentRoute(route)) { Content = body };
        request.Headers.TryAddWithoutValidation(ArgHeader, DropboxJson.ToHeader(args));
        request.Options.Set(ProviderHttpRequestOptions.Resendable, body.CanResend);
        AddPathRoot(request, route);

        try
        {
            using HttpResponseMessage response = await _transfer.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            Kick();
            if (response.IsSuccessStatusCode)
            {
                JsonElement result = await ReadResultAsync(response, operation, linked.Token).ConfigureAwait(false);
                return (result, body.ContentHash);
            }

            DropboxError error = await ReadErrorAsync(response, route, linked.Token).ConfigureAwait(false);
            if (error.Status == 401 && error.Has("expired_access_token")
                && request.Headers.Authorization?.Parameter is { Length: > 0 } rejected)
            {
                // The body could not be sent again; renew the token so that the caller's retry succeeds.
                await _session.Tokens.RefreshAfterRejectionAsync(rejected, cancellationToken).ConfigureAwait(false);
                throw new StorageException(StorageErrorKind.Transient, $"{operation}: the access token expired during the upload; it was renewed.")
                {
                    ItemId = item,
                    ProviderCode = error.Code,
                };
            }

            if (error.Status == 422)
            {
                // The root moved; the next attempt uses the new one.
                await ShouldRetryWithNewRootAsync(error, 0, cancellationToken).ConfigureAwait(false);
                throw new StorageException(StorageErrorKind.Transient, $"{operation}: the root namespace of the account changed.") { ItemId = item, ProviderCode = error.Code };
            }

            throw DropboxErrors.ToException(error, operation, item);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested && watchdog.IsCancellationRequested)
        {
            throw StorageException.Timeout(operation, exception);
        }
        catch (StorageException exception) when (UploadSourceException.Find(exception) is { } source)
        {
            throw SourceFailure(source, operation, item);
        }
        catch (HttpRequestException exception) when (UploadSourceException.Find(exception) is { } source)
        {
            throw SourceFailure(source, operation, item);
        }
        catch (UploadSourceException source)
        {
            throw SourceFailure(source, operation, item);
        }
    }

    /// <summary>Waits on the change notification host (<c>files/list_folder/longpoll</c>), unauthorised.</summary>
    /// <param name="args">The argument document.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The result document.</returns>
    public async Task<JsonElement> LongpollAsync(byte[] args, CancellationToken cancellationToken)
    {
        const string Route = "files/list_folder/longpoll";
        ThrowIfDisposed();
        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoints.NotifyRoute(Route));
        request.Content = new ByteArrayContent(args);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Options.Set(ProviderHttpRequestOptions.Anonymous, true);
        using HttpResponseMessage response = await _notify.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
        {
            return await ReadResultAsync(response, "Waiting for changes", cancellationToken).ConfigureAwait(false);
        }

        DropboxError error = await ReadErrorAsync(response, Route, cancellationToken).ConfigureAwait(false);
        throw DropboxErrors.ToException(error, "Waiting for changes");
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _transfer.Dispose();
        _notify.Dispose();
        await _session.DisposeAsync().ConfigureAwait(false);
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    private void AddPathRoot(HttpRequestMessage request, string route)
    {
        // Account routes describe the account, not a namespace; they never carry the root.
        if (PathRoot is { } root && !route.StartsWith("users/", StringComparison.Ordinal))
        {
            request.Headers.TryAddWithoutValidation(PathRootHeader, root);
        }
    }

    private async Task<bool> ShouldRetryWithNewRootAsync(DropboxError error, int attempt, CancellationToken cancellationToken)
    {
        if (error.Status != 422 || attempt > 0 || !error.Has("invalid_root") || RootRejected is not { } handler)
        {
            return false;
        }

        DropboxLog.RootChanged(_logger);
        return await handler(error.FindPayload("invalid_root"), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<JsonElement> ReadResultAsync(HttpResponseMessage response, string operation, CancellationToken cancellationToken)
    {
        byte[] body = await ReadBoundedAsync(response.Content, MaxResultBytes, cancellationToken).ConfigureAwait(false);
        if (body.Length == 0)
        {
            return default;
        }

        try
        {
            return DropboxJson.Parse(body);
        }
        catch (JsonException exception)
        {
            throw new StorageException(StorageErrorKind.Transient, $"{operation}: the service sent an unreadable answer.", exception);
        }
    }

    private async Task<DropboxError> ReadErrorAsync(HttpResponseMessage response, string route, CancellationToken cancellationToken)
    {
        byte[] body;
        try
        {
            body = await ReadBoundedAsync(response.Content, MaxErrorBodyBytes, cancellationToken, truncate: true).ConfigureAwait(false);
        }
        catch (StorageException)
        {
            // The status alone still says what happened.
            body = [];
        }

        bool json = string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase);
        TimeSpan? retryAfter = GetRetryAfter(response);
        return DropboxErrors.Read((int)response.StatusCode, route, body, json, retryAfter);
    }

    private TimeSpan? GetRetryAfter(HttpResponseMessage response)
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

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, int limit, CancellationToken cancellationToken, bool truncate = false)
    {
        Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            using var buffer = new MemoryStream();
            byte[] chunk = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > limit)
                {
                    if (truncate)
                    {
                        buffer.Write(chunk, 0, (int)(limit - buffer.Length));
                        break;
                    }

                    throw new StorageException(StorageErrorKind.Transient, "The service sent an answer that is larger than expected.");
                }

                buffer.Write(chunk, 0, read);
            }

            return buffer.ToArray();
        }
    }

    private static StorageException SourceFailure(UploadSourceException source, string operation, ItemId? item) =>
        source.EndedEarly
            ? new StorageException(StorageErrorKind.Conflict, $"{operation}: {source.Message} The content changed while it was sent.", source) { ItemId = item }
            : new StorageException(StorageErrorKind.Unknown, $"{operation}: {source.Message}", source) { ItemId = item };
}

/// <summary>An open content download. Disposing it releases the connection.</summary>
internal sealed class DropboxDownload : IDisposable
{
    private DropboxDownload()
    {
    }

    public DropboxDownload(HttpResponseMessage response, JsonElement? result, bool partial)
    {
        Response = response;
        Result = result;
        Partial = partial;
    }

    /// <summary>A download of nothing: the requested range starts at or after the end.</summary>
    public static DropboxDownload Empty { get; } = new();

    /// <summary>The response; <c>null</c> for <see cref="Empty"/>.</summary>
    public HttpResponseMessage? Response { get; }

    /// <summary>The <c>Dropbox-API-Result</c> document, when the service sent one.</summary>
    public JsonElement? Result { get; }

    /// <summary>Whether the service answered the range (206); <c>false</c> when it sent the whole content.</summary>
    public bool Partial { get; }

    /// <summary>The content type of the body, when declared.</summary>
    public string? ContentType => Response?.Content.Headers.ContentType?.MediaType;

    /// <summary>The length of the body, when declared.</summary>
    public long? ContentLength => Response?.Content.Headers.ContentLength;

    /// <inheritdoc />
    public void Dispose() => Response?.Dispose();
}
