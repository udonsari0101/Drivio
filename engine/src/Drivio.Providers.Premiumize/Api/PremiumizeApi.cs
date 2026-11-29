using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth;
using Drivio.Providers.OAuth.Http;

namespace Drivio.Providers.Premiumize.Api;

/// <summary>
/// The REST API of the service (<c>{site}api/</c>): builds the method addresses and form bodies, sends the
/// requests through the authorised pipeline of the shared sign-in library, and turns the answers into JSON or
/// into <see cref="StorageException"/>s.
/// </summary>
/// <remarks>
/// <para>
/// The access token travels in the <c>Authorization</c> header added by the pipeline, never in an address or a
/// body, so no address this class builds is confidential. Download links and upload addresses are: they are
/// requested without the token (they carry their own grant) and never logged.
/// </para>
/// <para>
/// The service reports business failures with HTTP 200 and an error envelope (<see cref="PremiumizeErrors"/>).
/// A token the service calls invalid (<c>authentication_failed</c>) is refreshed once when a refresh token is
/// stored; the documented interface issues none, so normally it means "sign in again". Thread-safe.
/// </para>
/// </remarks>
internal sealed class PremiumizeApi
{
    private static readonly MediaTypeHeaderValue OctetStream = new("application/octet-stream");

    private readonly HttpClient _http;
    private readonly OAuthTokenManager? _tokens;
    private readonly ILogger _logger;

    public PremiumizeApi(
        PremiumizeEndpoints endpoints,
        HttpClient http,
        HttpClient anonymous,
        HttpClient upload,
        OAuthTokenManager? tokens,
        TimeSpan requestTimeout,
        TimeProvider clock,
        ILogger logger)
    {
        Endpoints = endpoints;
        _http = http;
        Anonymous = anonymous;
        Upload = upload;
        _tokens = tokens;
        RequestTimeout = requestTimeout;
        Clock = clock;
        _logger = logger;
    }

    /// <summary>The addresses of the service.</summary>
    public PremiumizeEndpoints Endpoints { get; }

    /// <summary>The client for content servers, which must not see the token, with the drive's request time limit.</summary>
    public HttpClient Anonymous { get; }

    /// <summary>The client for upload servers: no token, no total time limit (the progress of the body is watched instead).</summary>
    public HttpClient Upload { get; }

    /// <summary>The longest time a request may make no progress.</summary>
    public TimeSpan RequestTimeout { get; }

    /// <summary>The clock.</summary>
    public TimeProvider Clock { get; }

    // ------------------------------------------------------------------ typed methods

    /// <summary><c>GET account/info</c>.</summary>
    public async Task<PremiumizeAccount> GetAccountAsync(CancellationToken cancellationToken)
    {
        JsonElement answer = await GetAsync("account/info", [], null, cancellationToken).ConfigureAwait(false);
        return PremiumizeAccount.Parse(answer);
    }

    /// <summary><c>GET folder/list</c> of a folder (the root for an empty id).</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.NotFound"/> when the folder does not exist.</exception>
    public async Task<PremiumizeFolder> ListFolderAsync(string folderId, bool breadcrumbs, CancellationToken cancellationToken)
    {
        var query = new List<KeyValuePair<string, string>>(2);
        if (folderId.Length > 0)
        {
            query.Add(new("id", folderId));
        }

        if (breadcrumbs)
        {
            query.Add(new("includebreadcrumbs", "true"));
        }

        JsonElement answer = await GetAsync("folder/list", query, PremiumizeIds.Folder(folderId), cancellationToken).ConfigureAwait(false);
        return PremiumizeFolder.Parse(answer);
    }

    /// <summary><c>GET item/details</c> of a file.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.NotFound"/> when the file does not exist.</exception>
    public async Task<PremiumizeEntry> GetItemAsync(string fileId, CancellationToken cancellationToken)
    {
        ItemId item = PremiumizeIds.File(fileId);
        JsonElement answer = await GetAsync("item/details", [new("id", fileId)], item, cancellationToken).ConfigureAwait(false);
        PremiumizeEntry? entry = PremiumizeEntry.Parse(answer);
        if (entry is null || entry.IsFolder)
        {
            throw InvalidResponse("item/details", "the answer describes no file");
        }

        return entry;
    }

    /// <summary><c>POST folder/create</c>; returns the new folder's id.</summary>
    public async Task<string> CreateFolderAsync(string parentId, string name, CancellationToken cancellationToken)
    {
        var form = new List<KeyValuePair<string, string>>(2) { new("name", name) };
        if (parentId.Length > 0)
        {
            form.Add(new("parent_id", parentId));
        }

        JsonElement answer = await PostAsync("folder/create", form, PremiumizeIds.Folder(parentId), cancellationToken).ConfigureAwait(false);
        string? id = PremiumizeJson.GetString(answer, "id");
        return PremiumizeIds.IsValidId(id) ? id! : throw InvalidResponse("folder/create", "the answer names no folder id");
    }

    /// <summary><c>POST item/rename</c> or <c>POST folder/rename</c>.</summary>
    public Task RenameAsync(bool isFolder, string id, string name, CancellationToken cancellationToken) =>
        PostAsync(isFolder ? "folder/rename" : "item/rename", [new("id", id), new("name", name)], PremiumizeIds.For(isFolder, id), cancellationToken);

    /// <summary><c>POST folder/paste</c>: moves one file or folder into a folder.</summary>
    public Task PasteAsync(string targetFolderId, bool isFolder, string id, CancellationToken cancellationToken) =>
        PostAsync(
            "folder/paste",
            [new("id", targetFolderId), new(isFolder ? "folders[]" : "files[]", id)],
            PremiumizeIds.For(isFolder, id),
            cancellationToken);

    /// <summary><c>POST item/delete</c> or <c>POST folder/delete</c> (which takes the folder's content with it).</summary>
    public Task DeleteAsync(bool isFolder, string id, CancellationToken cancellationToken) =>
        PostAsync(isFolder ? "folder/delete" : "item/delete", [new("id", id)], PremiumizeIds.For(isFolder, id), cancellationToken);

    /// <summary><c>GET folder/uploadinfo</c>: a single-use token and the address that takes one file into the folder.</summary>
    public async Task<PremiumizeUploadInfo> GetUploadInfoAsync(string folderId, CancellationToken cancellationToken)
    {
        List<KeyValuePair<string, string>> query = folderId.Length > 0 ? [new("id", folderId)] : [];
        JsonElement answer = await GetAsync("folder/uploadinfo", query, PremiumizeIds.Folder(folderId), cancellationToken).ConfigureAwait(false);
        string? token = PremiumizeJson.GetString(answer, "token");
        string? url = PremiumizeJson.GetString(answer, "url");
        if (string.IsNullOrEmpty(token)
            || !Uri.TryCreate(url, UriKind.Absolute, out Uri? address)
            || (address.Scheme != Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttp)
            || !string.IsNullOrEmpty(address.UserInfo))
        {
            throw InvalidResponse("folder/uploadinfo", "the answer names no usable upload address");
        }

        return new PremiumizeUploadInfo(token, address);
    }

    /// <summary>
    /// Posts one file to an upload address (<c>multipart/form-data</c> with the fields <c>token</c> and
    /// <c>file</c>, the length known up front), without the access token. Returns the new file's id when the
    /// answer names one (the documentation does not say that it does).
    /// </summary>
    public async Task<string?> UploadFileAsync(
        PremiumizeUploadInfo info,
        string name,
        string? contentType,
        Stream content,
        long length,
        IProgress<long>? progress,
        ItemId folder,
        CancellationToken cancellationToken)
    {
        const string Method = "upload";
        var form = new MultipartContent("form-data", "drivio-" + Guid.NewGuid().ToString("N"))
        {
            HeaderEncodingSelector = static (_, _) => Encoding.UTF8,
        };

        var tokenField = new ByteArrayContent(Encoding.UTF8.GetBytes(info.Token));
        tokenField.Headers.TryAddWithoutValidation("Content-Disposition", "form-data; name=\"token\"");
        form.Add(tokenField);

        var body = new UploadBodyContent(content, length, new ProgressThrottle(progress, Clock));
        body.Headers.ContentType = MediaTypeHeaderValue.TryParse(contentType, out MediaTypeHeaderValue? type) ? type : OctetStream;
        body.Headers.TryAddWithoutValidation("Content-Disposition", "form-data; name=\"file\"; filename=\"" + QuoteName(name) + "\"");
        form.Add(body);

        using var watch = new RequestWatch(RequestTimeout, Clock, cancellationToken);
        body.Attach(watch);
        using var request = new HttpRequestMessage(HttpMethod.Post, info.Url) { Content = form };
        request.Options.Set(ProviderHttpRequestOptions.Anonymous, true);
        PremiumizeLog.Request(_logger, Method, folder.Value);

        HttpResponseMessage response;
        try
        {
            response = await Upload.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, watch.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (Translate(exception, Method, watch, body, cancellationToken) is { } failure)
        {
            throw failure;
        }

        using (response)
        {
            watch.Kick();
            JsonElement? answer;
            try
            {
                answer = await ReadJsonAsync(response.Content, watch.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (Translate(exception, Method, watch, null, cancellationToken) is { } failure)
            {
                throw failure;
            }

            if (answer is { } envelope && IsError(envelope))
            {
                throw Failure(envelope, Method, folder, (int)response.StatusCode);
            }

            if (!response.IsSuccessStatusCode)
            {
                throw HttpFailure(response, Method, folder);
            }

            return answer is { } success && PremiumizeJson.GetString(success, "id") is { } id && PremiumizeIds.IsValidId(id) ? id : null;
        }
    }

    // ------------------------------------------------------------------ plumbing

    /// <summary>Calls a method with <c>GET</c> and its parameters in the query.</summary>
    public Task<JsonElement> GetAsync(string method, IReadOnlyList<KeyValuePair<string, string>> query, ItemId? item, CancellationToken cancellationToken) =>
        CallAsync(HttpMethod.Get, method, query, item, cancellationToken);

    /// <summary>Calls a method with <c>POST</c> and its parameters in a form body.</summary>
    public Task<JsonElement> PostAsync(string method, IReadOnlyList<KeyValuePair<string, string>> form, ItemId? item, CancellationToken cancellationToken) =>
        CallAsync(HttpMethod.Post, method, form, item, cancellationToken);

    private async Task<JsonElement> CallAsync(HttpMethod verb, string method, IReadOnlyList<KeyValuePair<string, string>> parameters, ItemId? item, CancellationToken cancellationToken)
    {
        string? used = _tokens?.Current?.AccessToken;
        try
        {
            return await SendOnceAsync(verb, method, parameters, item, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.AuthenticationRequired
            && string.Equals(exception.ProviderCode, PremiumizeErrors.AuthenticationFailed, StringComparison.Ordinal)
            && _tokens is { CanRefresh: true }
            && !string.IsNullOrEmpty(used))
        {
            PremiumizeLog.TokenRejected(_logger, method);
            await _tokens.RefreshAfterRejectionAsync(used, cancellationToken).ConfigureAwait(false);
        }

        return await SendOnceAsync(verb, method, parameters, item, cancellationToken).ConfigureAwait(false);
    }

    private async Task<JsonElement> SendOnceAsync(HttpMethod verb, string method, IReadOnlyList<KeyValuePair<string, string>> parameters, ItemId? item, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using HttpRequestMessage request = verb == HttpMethod.Get
            ? new HttpRequestMessage(HttpMethod.Get, MethodUri(method, parameters))
            : new HttpRequestMessage(HttpMethod.Post, MethodUri(method, [])) { Content = new FormUrlEncodedContent(parameters) };

        PremiumizeLog.Request(_logger, method, item?.Value ?? string.Empty);
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (Translate(exception, method, null, null, cancellationToken) is { } failure)
        {
            throw failure;
        }

        using (response)
        {
            JsonElement? answer;
            try
            {
                answer = await ReadJsonAsync(response.Content, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (Translate(exception, method, null, null, cancellationToken) is { } failure)
            {
                throw failure;
            }

            if (answer is { } envelope && IsError(envelope))
            {
                throw Failure(envelope, method, item, (int)response.StatusCode);
            }

            if (!response.IsSuccessStatusCode)
            {
                throw HttpFailure(response, method, item);
            }

            return answer ?? throw InvalidResponse(method, "the answer is not JSON");
        }
    }

    /// <summary>The address of a method with its query.</summary>
    internal Uri MethodUri(string method, IReadOnlyList<KeyValuePair<string, string>> query)
    {
        if (query.Count == 0)
        {
            return new Uri(Endpoints.Api, method);
        }

        var builder = new StringBuilder(method).Append('?');
        for (int index = 0; index < query.Count; index++)
        {
            if (index > 0)
            {
                builder.Append('&');
            }

            builder.Append(Uri.EscapeDataString(query[index].Key)).Append('=').Append(Uri.EscapeDataString(query[index].Value));
        }

        return new Uri(Endpoints.Api, builder.ToString());
    }

    private StorageException Failure(JsonElement envelope, string method, ItemId? item, int status)
    {
        StorageException failure = PremiumizeErrors.FromEnvelope(
            PremiumizeJson.GetString(envelope, "code"),
            PremiumizeJson.GetString(envelope, "message"),
            method,
            item,
            status);
        PremiumizeLog.RequestFailed(_logger, method, failure.ProviderCode ?? string.Empty, failure.Kind);
        return failure;
    }

    private StorageException HttpFailure(HttpResponseMessage response, string method, ItemId? item)
    {
        StorageException failure = FromHttpStatus(response, "Premiumize.me " + method, item, Clock);
        PremiumizeLog.RequestFailed(_logger, method, failure.ProviderCode ?? string.Empty, failure.Kind);
        return failure;
    }

    /// <summary>
    /// The shared HTTP table, refined for a service behind gateways: 502 (a gateway that lost the service for a
    /// moment) is transient rather than "access denied".
    /// </summary>
    internal static StorageException FromHttpStatus(HttpResponseMessage response, string operation, ItemId? item, TimeProvider clock)
    {
        int status = (int)response.StatusCode;
        TimeSpan? retryAfter = GetRetryAfter(response, clock);
        if (status == 502)
        {
            return new StorageException(StorageErrorKind.Transient, $"{operation} failed with HTTP 502.")
            {
                ProviderCode = "502",
                RetryAfter = retryAfter,
                ItemId = item,
            };
        }

        return StorageException.FromHttpStatus(status, operation, retryAfter, item);
    }

    /// <summary>Whether an answer is the service's error envelope.</summary>
    internal static bool IsError(JsonElement answer) =>
        string.Equals(PremiumizeJson.GetString(answer, "status"), "error", StringComparison.OrdinalIgnoreCase);

    /// <summary>The failure of an answer that does not have the documented shape.</summary>
    internal static StorageException InvalidResponse(string method, string detail) =>
        new(StorageErrorKind.Transient, $"Premiumize.me {method}: {detail}.") { ProviderCode = "invalid.response" };

    /// <summary>The wait a <c>Retry-After</c> header asks for, measured against the answer's own date.</summary>
    internal static TimeSpan? GetRetryAfter(HttpResponseMessage response, TimeProvider clock)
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
    /// Turns what a send threw into the failure to report; <c>null</c> lets the original propagate (the caller's
    /// own cancellation, and failures the pipeline already classified).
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
            return StorageException.Timeout("Premiumize.me " + method, exception);
        }

        return exception switch
        {
            StorageException => null,
            ObjectDisposedException => null,
            HttpRequestException { StatusCode: HttpStatusCode.ProxyAuthenticationRequired } =>
                new StorageException(StorageErrorKind.ProxyAuthenticationRequired, $"Premiumize.me {method} failed: the proxy asks for credentials.", exception)
                {
                    ProviderCode = "407",
                },
            HttpRequestException or IOException or OperationCanceledException or TimeoutException => StorageException.From(exception, "Premiumize.me " + method),
            _ => null,
        };
    }

    /// <summary>The name inside the quoted <c>filename</c> of the part header, escaped as browsers and common clients do.</summary>
    internal static string QuoteName(string name) =>
        name.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    /// <summary>Reads the body as JSON; <c>null</c> when it is empty or not JSON.</summary>
    private static async Task<JsonElement?> ReadJsonAsync(HttpContent content, CancellationToken cancellationToken)
    {
        byte[] bytes = await content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        int start = 0;
        while (start < bytes.Length && bytes[start] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or 0xEF or 0xBB or 0xBF)
        {
            start++;
        }

        if (start >= bytes.Length || bytes[start] is not ((byte)'{' or (byte)'['))
        {
            return null;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(bytes.AsMemory(start));
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
