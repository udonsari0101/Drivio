using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth;
using Drivio.Providers.OAuth.Http;

namespace Drivio.Providers.GoogleDrive;

/// <summary>A query string, built parameter by parameter and escaped.</summary>
internal sealed class DriveQueryString
{
    private readonly List<KeyValuePair<string, string>> _parameters = [];

    public DriveQueryString Add(string name, string? value)
    {
        if (value is not null)
        {
            _parameters.Add(new(name, value));
        }

        return this;
    }

    public DriveQueryString Add(string name, bool value) => Add(name, value ? "true" : "false");

    public DriveQueryString Add(string name, int value) => Add(name, value.ToString(CultureInfo.InvariantCulture));

    public override string ToString()
    {
        if (_parameters.Count == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        foreach ((string name, string value) in _parameters)
        {
            builder.Append(builder.Length == 0 ? '?' : '&').Append(Uri.EscapeDataString(name)).Append('=').Append(Uri.EscapeDataString(value));
        }

        return builder.ToString();
    }
}

/// <summary>The search language of files.list and drives.list.</summary>
internal static class DriveSearch
{
    /// <summary>A string literal: quotes and backslashes escaped with a backslash.</summary>
    public static string Literal(string value) =>
        "'" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal) + "'";

    public static string InParents(string folderId) => Literal(folderId) + " in parents";

    public static string NameIs(string name) => "name = " + Literal(name);

    public const string NotTrashed = "trashed = false";

    public const string Trashed = "trashed = true";

    public const string SharedWithMe = "sharedWithMe = true";

    public const string FoldersAndShortcuts = "(mimeType = '" + DriveMimeTypes.Folder + "' or mimeType = '" + DriveMimeTypes.Shortcut + "')";

    public static string And(params ReadOnlySpan<string?> terms)
    {
        var builder = new StringBuilder();
        foreach (string? term in terms)
        {
            if (!string.IsNullOrEmpty(term))
            {
                if (builder.Length > 0)
                {
                    builder.Append(" and ");
                }

                builder.Append(term);
            }
        }

        return builder.ToString();
    }
}

/// <summary>One request to the API, built again for every attempt.</summary>
internal sealed class DriveRequest
{
    public required HttpMethod Method { get; init; }

    public required Uri Uri { get; init; }

    /// <summary>What the request does, for messages: no names, no ids.</summary>
    public required string Operation { get; init; }

    /// <summary>Builds the body of one attempt; <c>null</c> for none.</summary>
    public Func<HttpContent?>? Content { get; init; }

    /// <summary>The files the request addresses, for the resource-key header.</summary>
    public IReadOnlyList<string> FileIds { get; init; } = [];

    /// <summary>The item named in failures.</summary>
    public ItemId? Item { get; init; }

    /// <summary>A server error may be answered by sending the request again (reads, idempotent updates).</summary>
    public bool Idempotent { get; init; }

    /// <summary>The request can be sent again at all (its body can be built once more).</summary>
    public bool Resendable { get; init; } = true;

    /// <summary>When the answer is handed back: after the headers (streams) or after the body.</summary>
    public HttpCompletionOption Completion { get; init; } = HttpCompletionOption.ResponseContentRead;

    /// <summary>Statuses outside 2xx that are handed back to the caller instead of failing.</summary>
    public IReadOnlyCollection<int> Accept { get; init; } = [];

    /// <summary>Further headers.</summary>
    public Action<HttpRequestMessage>? Configure { get; init; }

    /// <summary>Send without the access token (addresses of other hosts).</summary>
    public bool Anonymous { get; init; }
}

/// <summary>
/// The HTTP side of the provider: one OAuth session (tokens, proxy, time limits), the Drive API addresses,
/// the documented exponential back-off on rate limits and server errors, error mapping, and the
/// resource keys of link-shared items. Thread-safe; shared by the provider and its features.
/// </summary>
internal sealed class DriveApi : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, string> _resourceKeys = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _driveOf = new(StringComparer.Ordinal);

    private DriveApi(ProviderContext context, GoogleDriveEndpoints endpoints, OAuthSession session)
    {
        Context = context;
        Endpoints = endpoints;
        Session = session;
        Clock = context.Clock;
        Logger = context.CreateLogger(ProviderFamilies.GoogleDrive + ".api");
    }

    public ProviderContext Context { get; }

    public GoogleDriveEndpoints Endpoints { get; }

    public OAuthSession Session { get; }

    public TimeProvider Clock { get; }

    public ILogger Logger { get; }

    /// <summary>Creates the API client of a connection. Performs no I/O.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidConfiguration"/> for a proxy kind HTTP cannot use.</exception>
    public static DriveApi Create(ProviderContext context, GoogleDriveEndpoints endpoints)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(endpoints);

        // Rate limits are retried here with the back-off Drive documents; the pipeline reports them at once.
        var options = new OAuthSessionOptions
        {
            Http = ProviderHttpOptions.Default with { MaxRetryAfterAttempts = 0, MaxConnectionsPerServer = DriveLimits.MaxConcurrency * 2 },
        };
        OAuthSession session = OAuthSession.Create(context, endpoints.OAuth, options);
        return new DriveApi(context, endpoints, session);
    }

    public Uri Api(string relative, DriveQueryString? query = null) => new(Endpoints.ApiBase, relative + query);

    public Uri Upload(string relative, DriveQueryString? query = null) => new(Endpoints.UploadBase, relative + query);

    /// <summary>Remembers what a resource tells about addressing it later: its resource key and its shared drive.</summary>
    public void Remember(DriveFile file)
    {
        if (file.Id is not { } id)
        {
            return;
        }

        if (!string.IsNullOrEmpty(file.ResourceKey))
        {
            _resourceKeys[id] = file.ResourceKey;
        }

        if (file.ShortcutDetails is { TargetId: { } target, TargetResourceKey: { Length: > 0 } targetKey })
        {
            _resourceKeys[target] = targetKey;
        }

        _driveOf[id] = file.DriveId ?? string.Empty;
    }

    /// <summary>Remembers the shared drive a folder belongs to (empty for My Drive).</summary>
    public void RememberDrive(string fileId, string? driveId) => _driveOf[fileId] = driveId ?? string.Empty;

    /// <summary>Adds a resource key taken from a pasted link.</summary>
    public void AddResourceKey(string fileId, string key) => _resourceKeys[fileId] = key;

    /// <summary>
    /// The corpus to search the children of a folder in: the folder's shared drive, the user's corpus for My
    /// Drive, all drives when the folder's place is not known yet.
    /// </summary>
    public void AddCorpus(DriveQueryString query, string folderId)
    {
        if (_driveOf.TryGetValue(folderId, out string? drive))
        {
            if (drive.Length > 0)
            {
                query.Add("corpora", "drive").Add("driveId", drive);
            }
            else
            {
                query.Add("corpora", "user");
            }
        }
        else
        {
            query.Add("corpora", "allDrives");
        }

        query.Add("includeItemsFromAllDrives", true).Add("supportsAllDrives", true);
    }

    /// <summary>
    /// Sends a request and returns a successful (or accepted) answer; maps every other answer to a
    /// <see cref="StorageException"/>. Rate limits are retried with exponential back-off when the request can
    /// be sent again, server errors when it is also idempotent.
    /// </summary>
    public async Task<HttpResponseMessage> SendAsync(DriveRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        DriveBackoff backoff = Endpoints.Backoff;
        for (int attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using HttpRequestMessage message = Build(request);
            StorageException failure;
            try
            {
                HttpResponseMessage response = await Session.Http.SendAsync(message, request.Completion, cancellationToken).ConfigureAwait(false);
                int status = (int)response.StatusCode;
                if (response.IsSuccessStatusCode || request.Accept.Contains(status))
                {
                    return response;
                }

                failure = await DriveErrors.FromResponseAsync(response, request.Operation, request.Item, Clock, cancellationToken).ConfigureAwait(false);
            }
            catch (StorageException exception) when (exception.Kind == StorageErrorKind.Throttled)
            {
                failure = exception;
            }

            bool retry = request.Resendable && attempt + 1 < backoff.MaxAttempts
                && (DriveErrors.IsRateLimit(failure)
                    || (request.Idempotent && failure.Kind == StorageErrorKind.Transient && failure.ProviderCode is "500" or "502" or "503" or "504" or "backendError" or "internalError"));
            if (!retry)
            {
                throw failure;
            }

            TimeSpan delay = backoff.GetDelay(attempt, failure.RetryAfter);
            if (delay > backoff.MaxDelay + backoff.MaxJitter)
            {
                // The service asked for a longer pause than the provider waits out; the caller's policy waits.
                throw failure;
            }

            GoogleDriveLog.BackingOff(Logger, request.Operation, failure.ProviderCode ?? failure.Kind.ToString(), delay.TotalSeconds, attempt + 2, backoff.MaxAttempts);
            await Task.Delay(delay, Clock, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Sends a request and reads its JSON answer.</summary>
    public async Task<T> SendJsonAsync<T>(DriveRequest request, JsonTypeInfo<T> type, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        return await ReadJsonAsync(response, type, request.Operation, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends a request whose answer carries nothing of interest.</summary>
    public async Task SendAsync(DriveRequest request, bool notFoundIsSuccess, CancellationToken cancellationToken)
    {
        try
        {
            using HttpResponseMessage response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (notFoundIsSuccess && exception.Kind == StorageErrorKind.NotFound)
        {
            // Already gone: the operation's goal is reached.
        }
    }

    /// <summary>Reads a JSON answer.</summary>
    public static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response, JsonTypeInfo<T> type, string operation, CancellationToken cancellationToken)
    {
        try
        {
            Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                T? value = await JsonSerializer.DeserializeAsync(stream, type, cancellationToken).ConfigureAwait(false);
                return value ?? throw new StorageException(StorageErrorKind.Transient, $"{operation} returned an empty answer.");
            }
        }
        catch (JsonException exception)
        {
            throw new StorageException(StorageErrorKind.Transient, $"{operation} returned an answer that is not valid JSON.", exception);
        }
    }

    /// <summary>A JSON body for a request (replayable, so the pipeline may send it again).</summary>
    public static HttpContent Json<T>(T value, JsonTypeInfo<T> type)
    {
        var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(value, type));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "UTF-8" };
        return content;
    }

    // ------------------------------------------------------------------------------------------ typed calls

    /// <summary>files.get; <c>null</c> when the file does not exist or cannot be seen.</summary>
    public async Task<DriveFile?> TryGetFileAsync(string fileId, string fields, CancellationToken cancellationToken)
    {
        if (!DriveHandle.IsValidFileId(fileId))
        {
            return null;
        }

        var query = new DriveQueryString().Add("supportsAllDrives", true).Add("fields", fields);
        var request = new DriveRequest
        {
            Method = HttpMethod.Get,
            Uri = Api("files/" + fileId, query),
            Operation = "Reading item metadata",
            FileIds = [fileId],
            Item = DriveHandle.ForFile(fileId),
            Idempotent = true,
            Accept = [404],
        };

        using HttpResponseMessage response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        DriveFile file = await ReadJsonAsync(response, DriveJsonContext.Default.DriveFile, request.Operation, cancellationToken).ConfigureAwait(false);
        Remember(file);
        return file;
    }

    /// <summary>files.get that must find the file.</summary>
    public async Task<DriveFile> GetFileAsync(string fileId, string fields, CancellationToken cancellationToken) =>
        await TryGetFileAsync(fileId, fields, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(DriveHandle.ForFile(fileId));

    /// <summary>One page of files.list.</summary>
    public async Task<DriveFileList> ListFilesAsync(
        string query,
        string? folderId,
        string? corpusDriveId,
        int pageSize,
        string? pageToken,
        string fields,
        CancellationToken cancellationToken,
        bool allDrives = false)
    {
        var parameters = new DriveQueryString().Add("q", query).Add("pageSize", Math.Clamp(pageSize, 1, DriveLimits.MaxPageSize)).Add("pageToken", pageToken);
        if (corpusDriveId is not null)
        {
            parameters.Add("corpora", "drive").Add("driveId", corpusDriveId).Add("includeItemsFromAllDrives", true).Add("supportsAllDrives", true);
        }
        else if (folderId is not null)
        {
            AddCorpus(parameters, folderId);
        }
        else
        {
            parameters.Add("corpora", allDrives ? "allDrives" : "user").Add("includeItemsFromAllDrives", true).Add("supportsAllDrives", true);
        }

        parameters.Add("fields", fields);
        var request = new DriveRequest
        {
            Method = HttpMethod.Get,
            Uri = Api("files", parameters),
            Operation = "Listing a folder",
            FileIds = folderId is null ? [] : [folderId],
            Item = folderId is null ? null : DriveHandle.ForFile(folderId),
            Idempotent = true,
        };

        DriveFileList list = await SendJsonAsync(request, DriveJsonContext.Default.DriveFileList, cancellationToken).ConfigureAwait(false);
        if (list.IncompleteSearch == true)
        {
            GoogleDriveLog.IncompleteSearch(Logger);
        }

        foreach (DriveFile file in list.Files ?? [])
        {
            Remember(file);
        }

        return list;
    }

    /// <summary>about.get.</summary>
    public Task<DriveAbout> GetAboutAsync(CancellationToken cancellationToken) =>
        SendJsonAsync(
            new DriveRequest
            {
                Method = HttpMethod.Get,
                Uri = Api("about", new DriveQueryString().Add("fields", DriveFields.About)),
                Operation = "Reading the account",
                Idempotent = true,
            },
            DriveJsonContext.Default.DriveAbout,
            cancellationToken);

    /// <summary>One page of drives.list.</summary>
    public Task<SharedDriveList> ListDrivesAsync(string? query, int pageSize, string? pageToken, CancellationToken cancellationToken) =>
        SendJsonAsync(
            new DriveRequest
            {
                Method = HttpMethod.Get,
                Uri = Api(
                    "drives",
                    new DriveQueryString()
                        .Add("pageSize", Math.Clamp(pageSize, 1, DriveLimits.MaxDrivePageSize))
                        .Add("pageToken", pageToken)
                        .Add("q", query)
                        .Add("fields", DriveFields.SharedDriveList)),
                Operation = "Listing shared drives",
                Idempotent = true,
            },
            DriveJsonContext.Default.SharedDriveList,
            cancellationToken);

    /// <summary>drives.get; <c>null</c> when the drive does not exist or the account is no member.</summary>
    public async Task<SharedDrive?> TryGetDriveAsync(string driveId, CancellationToken cancellationToken)
    {
        if (!DriveHandle.IsValidFileId(driveId))
        {
            return null;
        }

        var request = new DriveRequest
        {
            Method = HttpMethod.Get,
            Uri = Api("drives/" + driveId, new DriveQueryString().Add("fields", DriveFields.SharedDrive)),
            Operation = "Reading a shared drive",
            Item = DriveHandle.ForFile(driveId),
            Idempotent = true,
            Accept = [404],
        };

        using HttpResponseMessage response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        return response.StatusCode == HttpStatusCode.NotFound
            ? null
            : await ReadJsonAsync(response, DriveJsonContext.Default.SharedDrive, request.Operation, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>files.update of metadata (and parents).</summary>
    public async Task<DriveFile> UpdateFileAsync(
        string fileId,
        DriveFileWrite body,
        string? addParents,
        string? removeParents,
        string operation,
        CancellationToken cancellationToken)
    {
        var query = new DriveQueryString()
            .Add("addParents", addParents)
            .Add("removeParents", removeParents)
            .Add("supportsAllDrives", true)
            .Add("fields", DriveFields.File);
        DriveFile file = await SendJsonAsync(
            new DriveRequest
            {
                Method = HttpMethod.Patch,
                Uri = Api("files/" + fileId, query),
                Operation = operation,
                Content = () => Json(body, DriveJsonContext.Default.DriveFileWrite),
                FileIds = [fileId],
                Item = DriveHandle.ForFile(fileId),
                Idempotent = addParents is null && removeParents is null,
            },
            DriveJsonContext.Default.DriveFile,
            cancellationToken).ConfigureAwait(false);
        Remember(file);
        return file;
    }

    /// <summary>files.delete (for good); succeeds when the file is already gone.</summary>
    public Task DeleteFileAsync(string fileId, CancellationToken cancellationToken) =>
        SendAsync(
            new DriveRequest
            {
                Method = HttpMethod.Delete,
                Uri = Api("files/" + fileId, new DriveQueryString().Add("supportsAllDrives", true)),
                Operation = "Deleting an item",
                FileIds = [fileId],
                Item = DriveHandle.ForFile(fileId),
                Idempotent = true,
            },
            notFoundIsSuccess: true,
            cancellationToken);

    /// <summary>Opens a GET for media (file content, revision content, export, thumbnail) with an optional range.</summary>
    public Task<HttpResponseMessage> OpenMediaAsync(Uri address, long offset, long? length, string operation, string? fileId, bool anonymous, CancellationToken cancellationToken) =>
        SendAsync(
            new DriveRequest
            {
                Method = HttpMethod.Get,
                Uri = address,
                Operation = operation,
                FileIds = fileId is null ? [] : [fileId],
                Item = fileId is null ? null : DriveHandle.ForFile(fileId),
                Idempotent = true,
                Completion = HttpCompletionOption.ResponseHeadersRead,
                Accept = [416],
                Anonymous = anonymous,
                Configure = offset > 0 || length is not null
                    ? message => message.Headers.Range = new RangeHeaderValue(offset, length is { } count ? offset + count - 1 : null)
                    : null,
            },
            cancellationToken);

    public async ValueTask DisposeAsync() => await Session.DisposeAsync().ConfigureAwait(false);

    private HttpRequestMessage Build(DriveRequest request)
    {
        var message = new HttpRequestMessage(request.Method, request.Uri) { Content = request.Content?.Invoke() };
        if (request.Anonymous)
        {
            message.Options.Set(ProviderHttpRequestOptions.Anonymous, true);
        }

        if (request.FileIds.Count > 0)
        {
            var keys = new List<string>();
            foreach (string id in request.FileIds)
            {
                if (_resourceKeys.TryGetValue(id, out string? key))
                {
                    keys.Add(id + "/" + key);
                }
            }

            if (keys.Count > 0)
            {
                message.Headers.TryAddWithoutValidation("X-Goog-Drive-Resource-Keys", string.Join(',', keys));
            }
        }

        request.Configure?.Invoke(message);
        if (Logger.IsEnabled(LogLevel.Debug))
        {
            GoogleDriveLog.Request(Logger, request.Method.Method, request.Operation, request.Item?.Value ?? string.Empty);
        }

        return message;
    }
}
