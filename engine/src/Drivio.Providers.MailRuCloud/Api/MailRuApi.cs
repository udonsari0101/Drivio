using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.MailRuCloud.Auth;
using Drivio.Providers.OAuth.Http;

namespace Drivio.Providers.MailRuCloud.Api;

/// <summary>The outcome of one API request: the successful answer, or the error the service answered with.</summary>
internal sealed class MailRuResult : IDisposable
{
    private MailRuResult(HttpResponseMessage? response, MailRuError error, TimeSpan? retryAfter)
    {
        Response = response;
        Error = error;
        RetryAfter = retryAfter;
    }

    /// <summary>The successful answer (body read); <c>null</c> on failure.</summary>
    public HttpResponseMessage? Response { get; }

    /// <summary>The error of a failed answer.</summary>
    public MailRuError Error { get; }

    /// <summary>The <c>Retry-After</c> of a failed answer.</summary>
    public TimeSpan? RetryAfter { get; }

    /// <summary>Whether the request succeeded.</summary>
    public bool Ok => Response is not null;

    /// <summary>Whether the service said that the addressed item does not exist.</summary>
    public bool IsNotFound => !Ok && (Error.Code == "not_exists" || (Error.Code is null && Error.Status == 404));

    public static MailRuResult Success(HttpResponseMessage response) => new(response, default, null);

    public static MailRuResult Failure(MailRuError error, TimeSpan? retryAfter) => new(null, error, retryAfter);

    /// <summary>The failure for a failed request.</summary>
    public StorageException ToException(string operation, ItemId? item) => MailRuErrors.ToException(Error, operation, item, RetryAfter);

    /// <inheritdoc />
    public void Dispose() => Response?.Dispose();
}

/// <summary>
/// The requests of the Mail.ru Cloud web API that the provider uses, authorised by the connection's
/// <see cref="MailRuSession"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Sources.</b> The service has no published API reference. Host names come from report 11 §4.8; the method
/// names and parameters are those of the service's web client as used by open-source clients, the envelope and
/// item shapes are confirmed by the rclone client's <c>api</c> package. All of it is therefore <i>inferred</i>:
/// </para>
/// <list type="bullet">
/// <item><description>Metadata: <c>GET file?home=</c> (one item), <c>GET folder?home=&amp;offset=&amp;limit=</c> (a page of
/// a listing with the folder's <c>count</c>), <c>POST folder/add</c> (<c>home</c>, <c>conflict</c>),
/// <c>POST file/add</c> (<c>home</c>, <c>hash</c>, <c>size</c>, <c>conflict</c>: add a file by its content digest),
/// <c>POST file/move</c> (<c>home</c>, <c>folder</c>, <c>conflict</c>), <c>POST file/rename</c> (<c>home</c>,
/// <c>name</c>, <c>conflict</c>), <c>POST file/copy</c> (<c>home</c>, <c>folder</c>, <c>conflict</c>),
/// <c>POST file/remove</c> (<c>home</c>: into the trash), <c>POST file/publish</c> (<c>home</c>, answers the link id),
/// <c>POST file/unpublish</c> (<c>weblink</c>). Mutations answer the resulting path as the envelope's body.
/// Conflict rules: <c>strict</c> (fail with <c>exists</c>), <c>rename</c> (the service picks a free name),
/// <c>rewrite</c> (<c>file/add</c> only: replace).</description></item>
/// <item><description>Account: <c>GET user</c> (account, <c>cloud.space</c>, <c>cloud.file_size_limit</c>),
/// <c>GET user/space</c>.</description></item>
/// <item><description>Trash: <c>GET trashbin</c>, <c>POST trashbin/restore</c> (<c>path</c>,
/// <c>restore_revision</c>, <c>conflict</c>), <c>POST trashbin/empty</c>.</description></item>
/// <item><description>Content servers: <c>GET dispatcher</c> names the servers per role (<c>get</c>,
/// <c>upload</c>, <c>thumbnails</c>, ...). A download is <c>GET {get}{path}</c> with an optional <c>Range</c>; an
/// upload is <c>PUT {upload}</c> with the raw content, answered with the content digest; a thumbnail is
/// <c>GET {thumbnails}{preset}/{path}</c>. The servers named are kept for <see cref="ShardLifetime"/> and asked
/// for again when one cannot be reached.</description></item>
/// </list>
/// <para>Thread-safe. A request refused because of the session is repeated once after the session was renewed.</para>
/// </remarks>
internal sealed class MailRuApi
{
    /// <summary>Conflict rule: fail with <c>exists</c>.</summary>
    public const string ConflictStrict = "strict";

    /// <summary>Conflict rule: the service picks a free name.</summary>
    public const string ConflictRename = "rename";

    /// <summary>Conflict rule of <c>file/add</c>: replace the existing file.</summary>
    public const string ConflictRewrite = "rewrite";

    /// <summary>How long the content servers the dispatcher named are used (inferred; the service states no lifetime).</summary>
    public static readonly TimeSpan ShardLifetime = TimeSpan.FromMinutes(10);

    private const int MaxAnswerSize = 64 * 1024 * 1024;

    private readonly HttpClient _http;
    private readonly HttpClient _uploadHttp;
    private readonly MailRuSession _session;
    private readonly MailRuEndpoints _endpoints;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _requestTimeout;
    private readonly IUserPrompt? _prompt;
    private readonly SemaphoreSlim _dispatchGate = new(1, 1);
    private Shards? _shards;

    /// <summary>Creates the client.</summary>
    /// <param name="http">The pipeline with the drive's request time limit (cookies attached, no redirects followed).</param>
    /// <param name="uploadHttp">The same for uploads, without a request time limit of its own (uploads are limited by their time without progress).</param>
    /// <param name="session">The connection's session.</param>
    /// <param name="endpoints">The service addresses.</param>
    /// <param name="logger">The provider's logger.</param>
    /// <param name="clock">The clock.</param>
    /// <param name="requestTimeout">The longest time an upload may make no progress.</param>
    /// <param name="prompt">The prompt channel for a second step during a renewal; <c>null</c> for none.</param>
    public MailRuApi(HttpClient http, HttpClient uploadHttp, MailRuSession session, MailRuEndpoints endpoints, ILogger logger, TimeProvider clock, TimeSpan requestTimeout, IUserPrompt? prompt)
    {
        _http = http;
        _uploadHttp = uploadHttp;
        _session = session;
        _endpoints = endpoints;
        _logger = logger;
        _clock = clock;
        _requestTimeout = requestTimeout;
        _prompt = prompt;
    }

    /// <summary>The service addresses.</summary>
    public MailRuEndpoints Endpoints => _endpoints;

    /// <summary>The connection's session.</summary>
    public MailRuSession Session => _session;

    /// <summary>The content servers named by the dispatcher, and when.</summary>
    private sealed record Shards(IReadOnlyDictionary<string, Uri> Roles, DateTimeOffset Fetched);

    // ------------------------------------------------------------------------------------------ account

    /// <summary><c>GET user</c>.</summary>
    public async Task<MailRuUser> GetUserAsync(CancellationToken cancellationToken)
    {
        using MailRuResult result = await SendAsync(HttpMethod.Get, "user", [], "user", null, cancellationToken).ConfigureAwait(false);
        return result.Ok
            ? await ReadBodyAsync(result.Response!, MailRuJson.Default.MailRuUser, "user", cancellationToken).ConfigureAwait(false) ?? new MailRuUser()
            : throw result.ToException("user", null);
    }

    /// <summary><c>GET user/space</c>.</summary>
    public async Task<MailRuSpace> GetSpaceAsync(CancellationToken cancellationToken)
    {
        using MailRuResult result = await SendAsync(HttpMethod.Get, "user/space", [], "user/space", null, cancellationToken).ConfigureAwait(false);
        return result.Ok
            ? await ReadBodyAsync(result.Response!, MailRuJson.Default.MailRuSpace, "user/space", cancellationToken).ConfigureAwait(false) ?? new MailRuSpace()
            : throw result.ToException("user/space", null);
    }

    // ------------------------------------------------------------------------------------------ metadata

    /// <summary><c>GET file?home=</c>: the item at a path; <c>null</c> when nothing lives there.</summary>
    public async Task<MailRuItem?> GetItemAsync(string path, CancellationToken cancellationToken)
    {
        using MailRuResult result = await SendAsync(HttpMethod.Get, "file", [new("home", path)], "file", path, cancellationToken).ConfigureAwait(false);
        if (result.IsNotFound)
        {
            return null;
        }

        return result.Ok
            ? await ReadBodyAsync(result.Response!, MailRuJson.Default.MailRuItem, "file", cancellationToken).ConfigureAwait(false)
            : throw result.ToException("file", MailRuPath.ToId(path));
    }

    /// <summary><c>GET folder?home=&amp;offset=&amp;limit=</c>: a page of a folder; <c>null</c> when the folder does not exist.</summary>
    public async Task<MailRuItem?> ListAsync(string path, long offset, int limit, CancellationToken cancellationToken)
    {
        using MailRuResult result = await SendAsync(
            HttpMethod.Get,
            "folder",
            [new("home", path), new("offset", offset.ToString(CultureInfo.InvariantCulture)), new("limit", limit.ToString(CultureInfo.InvariantCulture))],
            "folder",
            path,
            cancellationToken).ConfigureAwait(false);
        if (result.IsNotFound)
        {
            return null;
        }

        return result.Ok
            ? await ReadBodyAsync(result.Response!, MailRuJson.Default.MailRuItem, "folder", cancellationToken).ConfigureAwait(false) ?? new MailRuItem()
            : throw result.ToException("folder", MailRuPath.ToId(path));
    }

    /// <summary><c>POST folder/add</c>. The outcome; the body of a success is the path created.</summary>
    public Task<MailRuResult> AddFolderAsync(string path, string conflict, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Post, "folder/add", [new("home", path), new("conflict", conflict)], "folder/add", path, cancellationToken);

    /// <summary><c>POST file/add</c>: adds a file by the digest of content the service already has. The outcome; the body of a success is the path used.</summary>
    public Task<MailRuResult> AddFileAsync(string path, string hash, long size, string conflict, CancellationToken cancellationToken) =>
        SendAsync(
            HttpMethod.Post,
            "file/add",
            [new("home", path), new("hash", hash), new("size", size.ToString(CultureInfo.InvariantCulture)), new("conflict", conflict)],
            "file/add",
            path,
            cancellationToken);

    /// <summary><c>POST file/move</c>: moves an item into another folder, keeping its name. The outcome; the body of a success is the new path.</summary>
    public Task<MailRuResult> MoveAsync(string path, string folder, string conflict, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Post, "file/move", [new("home", path), new("folder", folder), new("conflict", conflict)], "file/move", path, cancellationToken);

    /// <summary><c>POST file/rename</c>: renames an item in place. The outcome; the body of a success is the new path.</summary>
    public Task<MailRuResult> RenameAsync(string path, string name, string conflict, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Post, "file/rename", [new("home", path), new("name", name), new("conflict", conflict)], "file/rename", path, cancellationToken);

    /// <summary><c>POST file/copy</c>: copies an item into a folder, keeping its name. The outcome; the body of a success is the path of the copy.</summary>
    public Task<MailRuResult> CopyAsync(string path, string folder, string conflict, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Post, "file/copy", [new("home", path), new("folder", folder), new("conflict", conflict)], "file/copy", path, cancellationToken);

    /// <summary><c>POST file/remove</c>: moves an item into the trash. The outcome.</summary>
    public Task<MailRuResult> RemoveAsync(string path, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Post, "file/remove", [new("home", path)], "file/remove", path, cancellationToken);

    /// <summary><c>POST file/publish</c>: makes a public link; the body of a success is the link id.</summary>
    public Task<MailRuResult> PublishAsync(string path, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Post, "file/publish", [new("home", path)], "file/publish", path, cancellationToken);

    /// <summary><c>POST file/unpublish</c>: withdraws a public link. The outcome.</summary>
    public Task<MailRuResult> UnpublishAsync(string weblink, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Post, "file/unpublish", [new("weblink", weblink)], "file/unpublish", null, cancellationToken);

    // ------------------------------------------------------------------------------------------ trash

    /// <summary><c>GET trashbin</c>: every entry of the trash.</summary>
    public async Task<List<MailRuItem>> GetTrashAsync(CancellationToken cancellationToken)
    {
        using MailRuResult result = await SendAsync(HttpMethod.Get, "trashbin", [], "trashbin", null, cancellationToken).ConfigureAwait(false);
        if (!result.Ok)
        {
            throw result.ToException("trashbin", null);
        }

        MailRuItem? body = await ReadBodyAsync(result.Response!, MailRuJson.Default.MailRuItem, "trashbin", cancellationToken).ConfigureAwait(false);
        return body?.List ?? [];
    }

    /// <summary><c>POST trashbin/restore</c>. The outcome; the body of a success is the restored path.</summary>
    public Task<MailRuResult> RestoreAsync(string path, long revision, string conflict, CancellationToken cancellationToken) =>
        SendAsync(
            HttpMethod.Post,
            "trashbin/restore",
            [new("path", path), new("restore_revision", revision.ToString(CultureInfo.InvariantCulture)), new("conflict", conflict)],
            "trashbin/restore",
            path,
            cancellationToken);

    /// <summary><c>POST trashbin/empty</c>.</summary>
    public async Task EmptyTrashAsync(CancellationToken cancellationToken)
    {
        using MailRuResult result = await SendAsync(HttpMethod.Post, "trashbin/empty", [], "trashbin/empty", null, cancellationToken).ConfigureAwait(false);
        if (!result.Ok)
        {
            throw result.ToException("trashbin/empty", null);
        }
    }

    // ------------------------------------------------------------------------------------------ content servers

    /// <summary>
    /// <c>GET {get}{path}</c> with an optional range. The raw answer, headers read; the caller owns it and
    /// interprets its status. A server that cannot be reached is replaced once by the dispatcher's next choice;
    /// a server that refuses the session is asked again once after the session was renewed.
    /// </summary>
    public async Task<HttpResponseMessage> DownloadAsync(string path, RangeHeaderValue? range, CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            Uri shard = await GetShardAsync("get", cancellationToken).ConfigureAwait(false);
            int generation = _session.Generation;
            var request = new HttpRequestMessage(HttpMethod.Get, _session.AuthorizeContent(new Uri(shard, MailRuPath.ToUrlPath(path))));
            request.Headers.Range = range;
            HttpResponseMessage response;
            try
            {
                response = await SendRawAsync(_http, request, HttpCompletionOption.ResponseHeadersRead, "get", path, cancellationToken).ConfigureAwait(false);
            }
            catch (StorageException exception) when (exception.Kind is StorageErrorKind.Offline && attempt == 0)
            {
                ForgetShard("get", shard, exception.Kind);
                continue;
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden && attempt == 0 && await IsSessionRefusalAsync(response, cancellationToken).ConfigureAwait(false))
            {
                response.Dispose();
                await _session.RecoverAsync(generation, new MailRuError(401, null, null), _prompt, cancellationToken).ConfigureAwait(false);
                continue;
            }

            return response;
        }
    }

    /// <summary>
    /// <c>PUT {upload}</c> with the content; returns the digest the server computed (40 hexadecimal digits).
    /// The body is sent under an inactivity limit instead of a total time limit.
    /// </summary>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.Integrity"/> (the content ended early), <see cref="StorageErrorKind.Transient"/>
    /// (the session was renewed after the server refused it: send again), or the kind of the server's answer.
    /// </exception>
    public async Task<string> UploadAsync(MailRuUploadContent content, string path, CancellationToken cancellationToken)
    {
        Uri shard = await GetShardAsync("upload", cancellationToken).ConfigureAwait(false);
        int generation = _session.Generation;
        using var watchdog = new InactivityWatchdog(_requestTimeout, _clock, cancellationToken);
        content.Attach(watchdog);
        using var request = new HttpRequestMessage(HttpMethod.Put, _session.AuthorizeContent(shard)) { Content = content };
        request.Headers.Accept.ParseAdd("*/*");
        if (content.CanResend)
        {
            request.Options.Set(ProviderHttpRequestOptions.Resendable, true);
        }

        HttpResponseMessage response;
        long started = Stopwatch.GetTimestamp();
        try
        {
            response = await _uploadHttp.SendAsync(request, HttpCompletionOption.ResponseContentRead, watchdog.Token).ConfigureAwait(false);
            LogExchange("PUT", "upload", path, (int)response.StatusCode, started);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            if (content.Failure is { } failure)
            {
                throw failure;
            }

            if (exception is OperationCanceledException or StorageException { Kind: StorageErrorKind.Timeout } && watchdog.Expired)
            {
                throw StorageException.Timeout("Mail.ru Cloud upload", exception);
            }

            StorageException mapped = MailRuErrors.MapTransport(exception, "Mail.ru Cloud upload");
            if (mapped.Kind is StorageErrorKind.Offline)
            {
                ForgetShard("upload", shard, mapped.Kind);
            }

            throw mapped;
        }

        using (response)
        {
            if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created)
            {
                string text = await ReadTextAsync(response, 4096, cancellationToken).ConfigureAwait(false);
                string first = text.Trim().Split([' ', '\t', '\r', '\n', ';'], 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
                return MailRuHash.IsValid(first)
                    ? first.ToUpperInvariant()
                    : throw StorageException.Transient("The Mail.ru Cloud upload server answered without a content digest.");
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden && await IsSessionRefusalAsync(response, cancellationToken).ConfigureAwait(false))
            {
                await _session.RecoverAsync(generation, new MailRuError(401, null, null), _prompt, cancellationToken).ConfigureAwait(false);
                throw new StorageException(StorageErrorKind.Transient, "The Mail.ru Cloud upload server refused a session that has since been renewed; the upload has to be repeated.")
                {
                    ProviderCode = ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture),
                };
            }

            throw await MailRuErrors.FromResponseAsync(response, "upload", null, _clock, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary><c>GET {thumbnails}{preset}/{path}</c>. The raw answer, headers read; the caller owns it.</summary>
    public async Task<HttpResponseMessage> ThumbnailAsync(string path, string preset, CancellationToken cancellationToken)
    {
        Uri shard = await GetShardAsync("thumbnails", cancellationToken).ConfigureAwait(false);
        var request = new HttpRequestMessage(HttpMethod.Get, _session.AuthorizeContent(new Uri(shard, preset + "/" + MailRuPath.ToUrlPath(path))));
        try
        {
            return await SendRawAsync(_http, request, HttpCompletionOption.ResponseHeadersRead, "thumbnail", path, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind is StorageErrorKind.Offline)
        {
            ForgetShard("thumbnails", shard, exception.Kind);
            throw;
        }
    }

    /// <summary>The content server of a role (<c>get</c>, <c>upload</c>, <c>thumbnails</c>), from the dispatcher.</summary>
    public async Task<Uri> GetShardAsync(string role, CancellationToken cancellationToken)
    {
        if (Current(role) is { } known)
        {
            return known;
        }

        await _dispatchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Current(role) is { } fetched)
            {
                return fetched;
            }

            using MailRuResult result = await SendAsync(HttpMethod.Get, "dispatcher", [], "dispatcher", null, cancellationToken).ConfigureAwait(false);
            if (!result.Ok)
            {
                throw result.ToException("dispatcher", null);
            }

            Dictionary<string, Uri> roles = await ReadShardsAsync(result.Response!, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _shards, new Shards(roles, _clock.GetUtcNow()));
            return roles.TryGetValue(role, out Uri? shard)
                ? shard
                : throw StorageException.Transient($"The Mail.ru Cloud dispatcher named no '{role}' server.");
        }
        finally
        {
            _dispatchGate.Release();
        }
    }

    private Uri? Current(string role)
    {
        Shards? shards = Volatile.Read(ref _shards);
        return shards is not null && _clock.GetUtcNow() - shards.Fetched < ShardLifetime && shards.Roles.TryGetValue(role, out Uri? shard) ? shard : null;
    }

    private void ForgetShard(string role, Uri shard, StorageErrorKind kind)
    {
        Shards? shards = Volatile.Read(ref _shards);
        if (shards is not null && shards.Roles.TryGetValue(role, out Uri? current) && current == shard)
        {
            Interlocked.CompareExchange(ref _shards, null, shards);
        }

        MailRuLog.ShardFailed(_logger, role, kind);
    }

    private static async Task<Dictionary<string, Uri>> ReadShardsAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        byte[] bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var roles = new Dictionary<string, Uri>(StringComparer.Ordinal);
        try
        {
            using JsonDocument document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("body", out JsonElement body)
                || body.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("No body object.");
            }

            foreach (JsonProperty role in body.EnumerateObject())
            {
                if (role.Value.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (JsonElement server in role.Value.EnumerateArray())
                {
                    if (server.ValueKind == JsonValueKind.Object
                        && server.TryGetProperty("url", out JsonElement url)
                        && url.ValueKind == JsonValueKind.String
                        && Uri.TryCreate(url.GetString(), UriKind.Absolute, out Uri? address)
                        && (address.Scheme == Uri.UriSchemeHttps || address.Scheme == Uri.UriSchemeHttp))
                    {
                        roles[role.Name] = address.AbsoluteUri.EndsWith('/') ? address : new Uri(address.AbsoluteUri + "/");
                        break;
                    }
                }
            }
        }
        catch (JsonException exception)
        {
            throw StorageException.Transient("The Mail.ru Cloud dispatcher sent an answer that is not the expected JSON document.", exception);
        }

        return roles;
    }

    // ------------------------------------------------------------------------------------------ plumbing

    /// <summary>
    /// Sends one API request with the session's authorisation; repeats it once after renewing the session when the
    /// service refused the session. The answer's body is read.
    /// </summary>
    public async Task<MailRuResult> SendAsync(
        HttpMethod method,
        string endpoint,
        List<KeyValuePair<string, string>> parameters,
        string operation,
        string? path,
        CancellationToken cancellationToken)
    {
        bool post = method == HttpMethod.Post;
        for (int attempt = 0; ; attempt++)
        {
            int generation = _session.Generation;
            var query = new List<KeyValuePair<string, string>>();
            var form = new List<KeyValuePair<string, string>>();
            (post ? form : query).AddRange(parameters);
            _session.AddApiAuthorization(post, query, form);
            var request = new HttpRequestMessage(method, Build(new Uri(_endpoints.Cloud, _session.ApiPrefix + endpoint), query));
            if (post)
            {
                request.Content = new FormUrlEncodedContent(form);
            }

            HttpResponseMessage response = await SendRawAsync(_http, request, HttpCompletionOption.ResponseContentRead, operation, path, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return MailRuResult.Success(response);
            }

            MailRuError error;
            TimeSpan? retryAfter;
            using (response)
            {
                error = await MailRuErrors.ReadAsync(response, cancellationToken).ConfigureAwait(false);
                retryAfter = MailRuErrors.RetryAfter(response, _clock);
                if ((int)response.StatusCode is >= 300 and < 400)
                {
                    // The API never redirects a signed-in client; a redirect is the way to a sign-in page.
                    error = new MailRuError(401, null, "redirect");
                }
            }

            if (error.IsSessionRejected && attempt == 0)
            {
                await _session.RecoverAsync(generation, error, _prompt, cancellationToken).ConfigureAwait(false);
                continue;
            }

            return MailRuResult.Failure(error, retryAfter);
        }
    }

    /// <summary>Reads the envelope's body as a document; <c>null</c> when the body is <c>null</c>.</summary>
    public static async Task<T?> ReadBodyAsync<T>(HttpResponseMessage response, JsonTypeInfo<T> type, string operation, CancellationToken cancellationToken)
        where T : class
    {
        byte[] bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using JsonDocument document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("body", out JsonElement body))
            {
                throw new JsonException("The answer has no body.");
            }

            return body.ValueKind == JsonValueKind.Null ? null : body.Deserialize(type);
        }
        catch (JsonException exception)
        {
            throw StorageException.Transient($"Mail.ru Cloud {operation} sent an answer that is not the expected JSON document.", exception);
        }
    }

    /// <summary>Reads the envelope's body as text (the path or link id mutations answer); <c>null</c> when it is not text.</summary>
    public static async Task<string?> ReadBodyTextAsync(HttpResponseMessage response, string operation, CancellationToken cancellationToken)
    {
        byte[] bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using JsonDocument document = JsonDocument.Parse(bytes);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("body", out JsonElement body)
                && body.ValueKind == JsonValueKind.String
                    ? body.GetString()
                    : null;
        }
        catch (JsonException exception)
        {
            throw StorageException.Transient($"Mail.ru Cloud {operation} sent an answer that is not the expected JSON document.", exception);
        }
    }

    private async Task<HttpResponseMessage> SendRawAsync(HttpClient client, HttpRequestMessage request, HttpCompletionOption completion, string operation, string? path, CancellationToken cancellationToken)
    {
        long started = Stopwatch.GetTimestamp();
        try
        {
            HttpResponseMessage response = await client.SendAsync(request, completion, cancellationToken).ConfigureAwait(false);
            LogExchange(request.Method.Method, operation, path ?? string.Empty, (int)response.StatusCode, started);
            if (completion == HttpCompletionOption.ResponseContentRead && response.Content.Headers.ContentLength > MaxAnswerSize)
            {
                response.Dispose();
                throw StorageException.Transient($"Mail.ru Cloud {operation} sent an answer that is too large.");
            }

            return response;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            throw MailRuErrors.MapTransport(exception, "Mail.ru Cloud " + operation);
        }
        finally
        {
            // Headers-read responses keep their content; the request (and a form body) can go.
            request.Content?.Dispose();
        }
    }

    /// <summary>Whether a 401 / 403 of a content server is about the session (rather than about the item).</summary>
    private static async Task<bool> IsSessionRefusalAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            return true;
        }

        // A content server answers a refused session with a bare 403; a 403 that names an error is about the item.
        MailRuError error = await MailRuErrors.ReadAsync(response, cancellationToken).ConfigureAwait(false);
        return error.Code is null || error.IsSessionRejected;
    }

    private static async Task<string> ReadTextAsync(HttpResponseMessage response, int limit, CancellationToken cancellationToken)
    {
        byte[] bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        return Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, limit));
    }

    private void LogExchange(string method, string operation, string path, int status, long started)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            MailRuLog.Exchange(_logger, method, operation, path, status, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    private static Uri Build(Uri address, List<KeyValuePair<string, string>> query)
    {
        if (query.Count == 0)
        {
            return address;
        }

        var builder = new StringBuilder(address.AbsoluteUri);
        char separator = '?';
        foreach ((string key, string value) in query)
        {
            builder.Append(separator).Append(Uri.EscapeDataString(key)).Append('=').Append(Uri.EscapeDataString(value));
            separator = '&';
        }

        return new Uri(builder.ToString());
    }
}
