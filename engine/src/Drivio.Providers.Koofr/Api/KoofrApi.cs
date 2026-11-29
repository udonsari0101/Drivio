using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth.Http;

namespace Drivio.Providers.Koofr.Api;

/// <summary>
/// The requests of the Koofr REST API v2 that the provider uses, over an authorised HTTP pipeline.
/// </summary>
/// <remarks>
/// <para>
/// Every file operation is addressed by a mount id and a path inside the mount (query parameter
/// <c>path</c>). Metadata calls go to <c>/api/v2</c>, transfers to <c>/content/api/v2</c>:
/// <c>GET files/get</c> with an optional <c>Range</c> header, <c>POST files/put</c> with a
/// <c>multipart/form-data</c> body whose part <c>file</c> carries the content and the query parameters
/// <c>path</c>, <c>filename</c>, <c>info=true</c>, <c>overwrite</c>, <c>autorename</c> and <c>modified</c>.
/// </para>
/// <para>
/// Methods return parsed documents; a failure the caller cannot do anything special about is thrown as a
/// <see cref="StorageException"/> (<see cref="KoofrErrors"/>). Methods that return the raw response leave the
/// status to the caller, which knows what a 404 or a 409 means for its operation. Thread-safe.
/// </para>
/// </remarks>
internal sealed class KoofrApi
{
    private readonly HttpClient _http;
    private readonly HttpClient _uploadHttp;
    private readonly KoofrEndpoints _endpoints;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _requestTimeout;

    /// <summary>Creates the client.</summary>
    /// <param name="http">The authorised pipeline with the drive's request time limit.</param>
    /// <param name="uploadHttp">The authorised pipeline for uploads, without a request time limit of its own (uploads are limited by their time without progress).</param>
    /// <param name="endpoints">The service addresses.</param>
    /// <param name="logger">The provider's logger.</param>
    /// <param name="clock">The clock.</param>
    /// <param name="requestTimeout">The longest time an upload may make no progress.</param>
    public KoofrApi(HttpClient http, HttpClient uploadHttp, KoofrEndpoints endpoints, ILogger logger, TimeProvider clock, TimeSpan requestTimeout)
    {
        _http = http;
        _uploadHttp = uploadHttp;
        _endpoints = endpoints;
        _logger = logger;
        _clock = clock;
        _requestTimeout = requestTimeout;
    }

    /// <summary>The service addresses.</summary>
    public KoofrEndpoints Endpoints => _endpoints;

    // ------------------------------------------------------------------------------------------ account and places

    /// <summary><c>GET /api/v2/user</c>.</summary>
    public async Task<KoofrUser> GetUserAsync(CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendAsync(HttpMethod.Get, Api("user"), null, "user", null, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "user", null, cancellationToken).ConfigureAwait(false);
        return await ReadJsonAsync(response, KoofrJson.Default.KoofrUser, "user", cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>GET /api/v2/mounts</c>: every place of the account with a usable id.</summary>
    public async Task<IReadOnlyList<KoofrMount>> GetMountsAsync(CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendAsync(HttpMethod.Get, Api("mounts"), null, "mounts", null, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "mounts", null, cancellationToken).ConfigureAwait(false);
        KoofrMountList list = await ReadJsonAsync(response, KoofrJson.Default.KoofrMountList, "mounts", cancellationToken).ConfigureAwait(false);
        return (list.Mounts ?? []).Where(mount => KoofrHandle.IsValidMountId(mount.Id)).ToList();
    }

    /// <summary><c>GET /api/v2/mounts/{id}</c>; <c>null</c> when the place is gone.</summary>
    public async Task<KoofrMount?> GetMountAsync(string mountId, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendAsync(HttpMethod.Get, Api(MountPath(mountId)), null, "mounts/{id}", null, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return null;
        }

        await EnsureSuccessAsync(response, "mounts/{id}", null, cancellationToken).ConfigureAwait(false);
        KoofrMount mount = await ReadJsonAsync(response, KoofrJson.Default.KoofrMount, "mounts/{id}", cancellationToken).ConfigureAwait(false);
        mount.Id ??= mountId;
        return mount;
    }

    // ------------------------------------------------------------------------------------------ metadata

    /// <summary><c>GET files/info</c>; <c>null</c> when nothing lives at the path (or a segment above it is a file).</summary>
    public async Task<KoofrFile?> GetInfoAsync(string mountId, string path, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendAsync(
            HttpMethod.Get, Api(MountPath(mountId, "files/info"), ("path", path)), null, "files/info", path, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return null;
        }

        await EnsureSuccessAsync(response, "files/info", null, cancellationToken).ConfigureAwait(false);
        return await ReadJsonAsync(response, KoofrJson.Default.KoofrFile, "files/info", cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>GET files/list</c>. The raw response; the caller classifies failures.</summary>
    public Task<HttpResponseMessage> ListAsync(string mountId, string path, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Get, Api(MountPath(mountId, "files/list"), ("path", path)), null, "files/list", path, cancellationToken);

    /// <summary>Reads the entries of a successful <c>files/list</c> answer.</summary>
    public async Task<List<KoofrFile>> ReadListAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        KoofrFileList list = await ReadJsonAsync(response, KoofrJson.Default.KoofrFileList, "files/list", cancellationToken).ConfigureAwait(false);
        return list.Files ?? [];
    }

    /// <summary><c>POST files/folder</c> with <c>{"name"}</c>. The raw response.</summary>
    public Task<HttpResponseMessage> CreateFolderAsync(string mountId, string parentPath, string name, CancellationToken cancellationToken) =>
        SendAsync(
            HttpMethod.Post,
            Api(MountPath(mountId, "files/folder"), ("path", parentPath)),
            JsonContent.Create(new KoofrNameBody { Name = name }, KoofrJson.Default.KoofrNameBody),
            "files/folder",
            parentPath,
            cancellationToken);

    /// <summary><c>PUT files/rename</c> with <c>{"name"}</c>. The raw response.</summary>
    public Task<HttpResponseMessage> RenameAsync(string mountId, string path, string newName, CancellationToken cancellationToken) =>
        SendAsync(
            HttpMethod.Put,
            Api(MountPath(mountId, "files/rename"), ("path", path)),
            JsonContent.Create(new KoofrNameBody { Name = newName }, KoofrJson.Default.KoofrNameBody),
            "files/rename",
            path,
            cancellationToken);

    /// <summary><c>PUT files/copy</c> or <c>PUT files/move</c> with <c>{"toMountId","toPath"}</c>. The raw response.</summary>
    /// <param name="move">Move instead of copy.</param>
    /// <param name="mountId">The source place.</param>
    /// <param name="path">The source path.</param>
    /// <param name="toMountId">The destination place.</param>
    /// <param name="toPath">The destination path, name included.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    public Task<HttpResponseMessage> CopyOrMoveAsync(bool move, string mountId, string path, string toMountId, string toPath, CancellationToken cancellationToken)
    {
        string operation = move ? "files/move" : "files/copy";
        return SendAsync(
            HttpMethod.Put,
            Api(MountPath(mountId, operation), ("path", path)),
            JsonContent.Create(new KoofrCopyMoveBody { ToMountId = toMountId, ToPath = toPath }, KoofrJson.Default.KoofrCopyMoveBody),
            operation,
            path,
            cancellationToken);
    }

    /// <summary>Reads the name an item got at the destination of a copy or move; <c>null</c> when the answer has no body.</summary>
    public async Task<string?> ReadNameResultAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is 0)
        {
            return null;
        }

        byte[] body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        if (body.Length == 0)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(body, KoofrJson.Default.KoofrNameResult)?.Name;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary><c>DELETE files/remove</c>, with <c>removeIfEmpty</c> for a folder that must be empty. The raw response.</summary>
    public Task<HttpResponseMessage> RemoveAsync(string mountId, string path, bool onlyIfEmpty, CancellationToken cancellationToken) =>
        SendAsync(
            HttpMethod.Delete,
            onlyIfEmpty ? Api(MountPath(mountId, "files/remove"), ("path", path), ("removeIfEmpty", string.Empty)) : Api(MountPath(mountId, "files/remove"), ("path", path)),
            null,
            "files/remove",
            path,
            cancellationToken);

    // ------------------------------------------------------------------------------------------ transfers

    /// <summary><c>GET /content/api/v2/.../files/get</c> with an optional range. The raw response, headers read; the caller owns it.</summary>
    public Task<HttpResponseMessage> DownloadAsync(string mountId, string path, RangeHeaderValue? range, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, Content(MountPath(mountId, "files/get"), ("path", path)));
        request.Headers.Range = range;
        return SendAsync(request, HttpCompletionOption.ResponseHeadersRead, "files/get", path, cancellationToken);
    }

    /// <summary>
    /// <c>POST /content/api/v2/.../files/put</c>: sends the body under an inactivity limit instead of a total
    /// time limit. The raw response, read completely.
    /// </summary>
    /// <param name="mountId">The place.</param>
    /// <param name="folderPath">The folder that receives the file.</param>
    /// <param name="name">The file name.</param>
    /// <param name="options">Further query parameters (<c>overwrite</c>, <c>autorename</c>, <c>modified</c>).</param>
    /// <param name="content">The multipart body.</param>
    /// <param name="cancellationToken">Cancels the upload.</param>
    public async Task<HttpResponseMessage> UploadAsync(
        string mountId,
        string folderPath,
        string name,
        IReadOnlyList<(string Key, string? Value)> options,
        KoofrUploadContent content,
        CancellationToken cancellationToken)
    {
        var query = new List<(string Key, string? Value)> { ("path", folderPath), ("filename", name), ("info", "true") };
        query.AddRange(options);
        using var watchdog = new InactivityWatchdog(_requestTimeout, _clock, cancellationToken);
        content.Attach(watchdog);
        using var request = new HttpRequestMessage(HttpMethod.Post, Content(MountPath(mountId, "files/put"), [.. query])) { Content = content };
        if (content.CanResend)
        {
            request.Options.Set(ProviderHttpRequestOptions.Resendable, true);
        }

        long started = Stopwatch.GetTimestamp();
        try
        {
            HttpResponseMessage response = await _uploadHttp.SendAsync(request, HttpCompletionOption.ResponseContentRead, watchdog.Token).ConfigureAwait(false);
            LogExchange("POST", "files/put", KoofrHandle.CombinePath(folderPath, name), (int)response.StatusCode, started);
            return response;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            if (content.Failure is { } failure)
            {
                throw failure;
            }

            if (exception is OperationCanceledException or StorageException { Kind: StorageErrorKind.Timeout } && watchdog.Expired)
            {
                throw StorageException.Timeout("Koofr files/put", exception);
            }

            throw MapTransport(exception, "Koofr files/put");
        }
    }

    // ------------------------------------------------------------------------------------------ versions

    /// <summary><c>GET /api/v2/trash</c>: the account's deleted files. Koofr's public Java SDK exposes this read-only endpoint.</summary>
    public async Task<KoofrTrashList> GetTrashAsync(CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendAsync(HttpMethod.Get, Api("trash"), null, "trash", null, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "trash", null, cancellationToken).ConfigureAwait(false);
        return await ReadJsonAsync(response, KoofrJson.Default.KoofrTrashList, "trash", cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>GET files/versions</c>: the earlier versions of a file. The raw response.</summary>
    public Task<HttpResponseMessage> ListVersionsAsync(string mountId, string path, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Get, Api(MountPath(mountId, "files/versions"), ("path", path)), null, "files/versions", path, cancellationToken);

    /// <summary>Reads a successful <c>files/versions</c> answer.</summary>
    public async Task<List<KoofrVersion>> ReadVersionsAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        KoofrVersionList list = await ReadJsonAsync(response, KoofrJson.Default.KoofrVersionList, "files/versions", cancellationToken).ConfigureAwait(false);
        return list.Versions ?? [];
    }

    /// <summary><c>POST files/versions/recover</c>: writes an earlier version back; returns the path it was written to.</summary>
    public async Task<string?> RecoverVersionAsync(string mountId, string path, string versionId, ItemId item, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendAsync(
            HttpMethod.Post,
            Api(MountPath(mountId, "files/versions/recover"), ("path", path), ("version", versionId)),
            null,
            "files/versions/recover",
            path,
            cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "files/versions/recover", item, cancellationToken).ConfigureAwait(false);
        KoofrVersionRecover result = await ReadJsonAsync(response, KoofrJson.Default.KoofrVersionRecover, "files/versions/recover", cancellationToken).ConfigureAwait(false);
        return result.NewPath;
    }

    // ------------------------------------------------------------------------------------------ share links

    /// <summary><c>GET /api/v2/mounts/{id}/links</c>: every share link of a place.</summary>
    public async Task<List<KoofrLink>> GetLinksAsync(string mountId, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendAsync(HttpMethod.Get, Api(MountPath(mountId, "links")), null, "links", null, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "links", null, cancellationToken).ConfigureAwait(false);
        KoofrLinkList list = await ReadJsonAsync(response, KoofrJson.Default.KoofrLinkList, "links", cancellationToken).ConfigureAwait(false);
        return list.Links ?? [];
    }

    /// <summary><c>POST /api/v2/mounts/{id}/links</c> with <c>{"path"}</c>.</summary>
    public async Task<KoofrLink> CreateLinkAsync(string mountId, string path, ItemId item, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendAsync(
            HttpMethod.Post,
            Api(MountPath(mountId, "links")),
            JsonContent.Create(new KoofrLinkCreate { Path = path }, KoofrJson.Default.KoofrLinkCreate),
            "links",
            path,
            cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "links", item, cancellationToken).ConfigureAwait(false);
        return await ReadJsonAsync(response, KoofrJson.Default.KoofrLink, "links", cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>PUT links/{id}/password/set</c> with <c>{"password"}</c>.</summary>
    public async Task<KoofrLink> SetLinkPasswordAsync(string mountId, string linkId, string password, ItemId item, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendAsync(
            HttpMethod.Put,
            Api(MountPath(mountId, "links/" + Uri.EscapeDataString(linkId) + "/password/set")),
            JsonContent.Create(new KoofrLinkPassword { Password = password }, KoofrJson.Default.KoofrLinkPassword),
            "links/{id}/password/set",
            null,
            cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "links/{id}/password/set", item, cancellationToken).ConfigureAwait(false);
        return await ReadJsonAsync(response, KoofrJson.Default.KoofrLink, "links/{id}/password/set", cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>PUT links/{id}/validity</c> with <c>{"validFrom","validTo"}</c>.</summary>
    public async Task<KoofrLink> SetLinkValidityAsync(string mountId, string linkId, long? validFrom, long? validTo, ItemId item, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendAsync(
            HttpMethod.Put,
            Api(MountPath(mountId, "links/" + Uri.EscapeDataString(linkId) + "/validity")),
            JsonContent.Create(new KoofrLinkValidity { ValidFrom = validFrom, ValidTo = validTo }, KoofrJson.Default.KoofrLinkValidity),
            "links/{id}/validity",
            null,
            cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "links/{id}/validity", item, cancellationToken).ConfigureAwait(false);
        return await ReadJsonAsync(response, KoofrJson.Default.KoofrLink, "links/{id}/validity", cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>DELETE links/{id}</c>; a link that is already gone counts as deleted.</summary>
    public async Task DeleteLinkAsync(string mountId, string linkId, ItemId item, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendAsync(
            HttpMethod.Delete, Api(MountPath(mountId, "links/" + Uri.EscapeDataString(linkId))), null, "links/{id}", null, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return;
        }

        await EnsureSuccessAsync(response, "links/{id}", item, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------------------------------ plumbing

    /// <summary>Throws the mapped failure unless the response succeeded.</summary>
    public async Task EnsureSuccessAsync(HttpResponseMessage response, string operation, ItemId? item, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw await FailureAsync(response, operation, item, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The mapped failure of a response.</summary>
    public Task<StorageException> FailureAsync(HttpResponseMessage response, string operation, ItemId? item, CancellationToken cancellationToken) =>
        KoofrErrors.FromResponseAsync(response, operation, item, _clock, cancellationToken);

    /// <summary>Reads a JSON document; a malformed answer is a transient failure.</summary>
    public static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response, JsonTypeInfo<T> type, string operation, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            T? value = await response.Content.ReadFromJsonAsync(type, cancellationToken).ConfigureAwait(false);
            return value ?? throw new JsonException("The answer is empty.");
        }
        catch (JsonException exception)
        {
            throw StorageException.Transient($"Koofr {operation} sent an answer that is not the expected JSON document.", exception);
        }
        catch (NotSupportedException exception)
        {
            // Wrong content type.
            throw StorageException.Transient($"Koofr {operation} sent an answer that is not JSON.", exception);
        }
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, Uri uri, HttpContent? content, string operation, string? path, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(method, uri) { Content = content };
        return SendAsync(request, HttpCompletionOption.ResponseContentRead, operation, path, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        HttpCompletionOption completion,
        string operation,
        string? path,
        CancellationToken cancellationToken)
    {
        long started = Stopwatch.GetTimestamp();
        try
        {
            HttpResponseMessage response = await _http.SendAsync(request, completion, cancellationToken).ConfigureAwait(false);
            LogExchange(request.Method.Method, operation, path ?? string.Empty, (int)response.StatusCode, started);
            return response;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            throw MapTransport(exception, "Koofr " + operation);
        }
        finally
        {
            // Headers-read responses keep their content; the request (and a JSON body) can go.
            request.Dispose();
        }
    }

    private static StorageException MapTransport(Exception exception, string operation)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is StorageException storage)
            {
                return storage;
            }
        }

        return exception is OperationCanceledException
            ? StorageException.Timeout(operation, exception)
            : StorageException.From(exception, operation);
    }

    private void LogExchange(string method, string operation, string path, int status, long started)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            KoofrLog.Exchange(_logger, method, operation, path, status, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    private static string MountPath(string mountId, string? suffix = null) =>
        suffix is null ? "mounts/" + Uri.EscapeDataString(mountId) : "mounts/" + Uri.EscapeDataString(mountId) + "/" + suffix;

    private Uri Api(string relative, params (string Key, string? Value)[] query) => Build(_endpoints.Api, relative, query);

    private Uri Content(string relative, params (string Key, string? Value)[] query) => Build(_endpoints.Content, relative, query);

    private static Uri Build(Uri root, string relative, (string Key, string? Value)[] query)
    {
        var builder = new StringBuilder(root.AbsoluteUri).Append(relative);
        char separator = '?';
        foreach ((string key, string? value) in query)
        {
            builder.Append(separator).Append(Uri.EscapeDataString(key));
            if (value is not null)
            {
                builder.Append('=').Append(Uri.EscapeDataString(value));
            }

            separator = '&';
        }

        return new Uri(builder.ToString());
    }

    /// <summary>Formats a time as the Unix milliseconds the API uses.</summary>
    public static string Milliseconds(DateTimeOffset time) => time.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
}
