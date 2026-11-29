using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth.Http;

namespace Drivio.Providers.UlozTo;

/// <summary>One request to the API host.</summary>
/// <param name="Method">The HTTP method.</param>
/// <param name="Path">The path below the API base, without a leading '/', with escaped segments.</param>
/// <param name="Operation">A short description without secrets or names, for messages and logs ("GET file").</param>
internal sealed record UlozToRequest(HttpMethod Method, string Path, string Operation)
{
    /// <summary>The query parameters, in order.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Query { get; init; } = [];

    /// <summary>The JSON body; <c>null</c> for none.</summary>
    public byte[]? Json { get; init; }

    /// <summary>Whether the request needs the user session (<c>X-User-Token</c>).</summary>
    public bool User { get; init; } = true;

    /// <summary>The <c>X-Upload-Token</c> of a file of an uncommitted batch; <c>null</c> for none. Confidential.</summary>
    public string? UploadToken { get; init; }

    /// <summary>The item the request is about, for failures.</summary>
    public ItemId? Item { get; init; }

    /// <summary>How failures are read.</summary>
    public UlozToCall Call { get; init; } = UlozToCall.Item;
}

/// <summary>The account login and the application login token the session is opened with. Confidential.</summary>
internal sealed record UlozToCredentials(string Login, string Token)
{
    /// <summary>Hides the token.</summary>
    public override string ToString() => "UlozToCredentials";
}

/// <summary>
/// The service's REST API: builds addresses, adds the application's API key (<c>X-Auth-Token</c>) and the
/// user token (<c>X-User-Token</c>), keeps the user session alive (single-flight sign-in, renewal before the
/// announced expiry and once after a refused token), and turns answers into JSON or
/// <see cref="StorageException"/>s. Also sends the requests to the upload and download hosts the service names.
/// </summary>
/// <remarks>
/// Thread-safe. Tokens travel in headers only; no address this class builds for the API host is
/// confidential. Addresses the service hands out (upload links, download links) carry tokens and are never logged.
/// </remarks>
internal sealed class UlozToApi : IAsyncDisposable
{
    private static readonly MediaTypeHeaderValue JsonType = new("application/json");

    private readonly ProviderContext _context;
    private readonly ILogger _logger;
    private readonly string _apiKey;
    private readonly SemaphoreSlim _signInGate = new(1, 1);
    private readonly SocketsHttpHandler _transport;
    private UlozToCredentials _credentials;
    private UlozToUserSession? _session;
    private int _disposed;

    public UlozToApi(ProviderContext context, UlozToEndpoints endpoints, string apiKey, UlozToCredentials credentials, ILogger logger)
    {
        _context = context;
        Endpoints = endpoints;
        _apiKey = apiKey;
        _credentials = credentials;
        _logger = logger;
        Clock = context.Clock;
        RequestTimeout = context.Timeouts.Request;
        _transport = ProviderHttp.CreateTransport(context);
        try
        {
            Http = ProviderHttp.CreateClient(context, ProviderHttp.CreatePipeline(context, _transport));
            Transfer = ProviderHttp.CreateClient(
                context,
                ProviderHttp.CreatePipeline(context, _transport, null, ProviderHttpOptions.Default with { RequestTimeout = Timeout.InfiniteTimeSpan }));
        }
        catch
        {
            Http?.Dispose();
            _transport.Dispose();
            throw;
        }
    }

    /// <summary>The API host.</summary>
    public UlozToEndpoints Endpoints { get; }

    /// <summary>The client with the drive's request time limit (API calls, downloads).</summary>
    public HttpClient Http { get; }

    /// <summary>The client without a total time limit, for request bodies (their progress is watched instead).</summary>
    public HttpClient Transfer { get; }

    /// <summary>The clock.</summary>
    public TimeProvider Clock { get; }

    /// <summary>The longest time a request may make no progress.</summary>
    public TimeSpan RequestTimeout { get; }

    /// <summary>The session of the last sign-in; <c>null</c> before the first.</summary>
    public UlozToUserSession? Session => Volatile.Read(ref _session);

    /// <summary>The credentials the session is opened with.</summary>
    public UlozToCredentials Credentials => Volatile.Read(ref _credentials);

    /// <summary>The device id sent with download-link requests: stable per drive, says nothing about the machine.</summary>
    public string DeviceId => "drivio-" + _context.DriveId.ToString("N")[..12];

    /// <summary>Opens a new user session with the given credentials (connect, or a prompt answered again).</summary>
    public async Task<UlozToUserSession> SignInAsync(UlozToCredentials credentials, CancellationToken cancellationToken)
    {
        await _signInGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            UlozToUserSession session = await OpenSessionAsync(credentials, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _credentials, credentials);
            Volatile.Write(ref _session, session);
            return session;
        }
        finally
        {
            _signInGate.Release();
        }
    }

    /// <summary>
    /// Returns a session that is not about to expire: the current one, or a new one when its renewal time
    /// (<see cref="UlozToUserSession.RenewUtc"/>) has come, when <paramref name="force"/> is set, or when
    /// <paramref name="refused"/> is the current one (the service refused it). Concurrent callers share one sign-in.
    /// </summary>
    public async Task<UlozToUserSession> GetSessionAsync(bool force, UlozToUserSession? refused, CancellationToken cancellationToken)
    {
        UlozToUserSession? current = Session;
        if (current is not null && !force && refused is null && !IsExpiring(current))
        {
            return current;
        }

        await _signInGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            current = Session;
            bool stale = current is null
                || IsExpiring(current)
                || (refused is not null && ReferenceEquals(current, refused))
                || (force && refused is null);
            if (!stale)
            {
                return current!;
            }

            UlozToLog.SessionRenewed(_logger, current is null ? "none" : refused is not null ? "refused" : force ? "forced" : "expiring");
            UlozToUserSession session = await OpenSessionAsync(Credentials, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _session, session);
            return session;
        }
        finally
        {
            _signInGate.Release();
        }
    }

    private bool IsExpiring(UlozToUserSession session) => session.RenewUtc <= Clock.GetUtcNow();

    /// <summary><c>POST /v6/auth/token</c> with the login and the application login token.</summary>
    private async Task<UlozToUserSession> OpenSessionAsync(UlozToCredentials credentials, CancellationToken cancellationToken)
    {
        byte[] body = UlozToJson.Write(writer =>
        {
            writer.WriteString("login", credentials.Login);
            writer.WriteString("token", credentials.Token);
        });

        JsonElement answer = await SendAsync(
            new UlozToRequest(HttpMethod.Post, "v6/auth/token", "sign-in") { Json = body, User = false, Call = UlozToCall.SignIn },
            cancellationToken).ConfigureAwait(false) ?? throw UlozToErrors.InvalidResponse("sign-in", "is empty");

        string? token = UlozToJson.GetString(answer, "token_id");
        JsonElement? user = UlozToJson.GetObject(answer, "session") is { } sessionObject ? UlozToJson.GetObject(sessionObject, "user") : null;
        string? login = user is { } u ? UlozToJson.GetString(u, "login") : null;
        string? root = user is { } r ? UlozToJson.GetString(r, "root_folder_slug") : null;
        if (string.IsNullOrEmpty(token) || string.IsNullOrEmpty(login) || !UlozToIds.IsValidSlug(root))
        {
            throw UlozToErrors.InvalidResponse("sign-in", "lacks the user token, the login or the root folder");
        }

        long seconds = UlozToJson.GetInt64(answer, "token_validity_interval") is { } interval and > 0 ? interval : 3600;
        UlozToLog.SignedIn(_logger, seconds);
        string? favorites = UlozToJson.GetString(user!.Value, "favorites_folder_slug");
        DateTimeOffset now = Clock.GetUtcNow();
        TimeSpan validity = TimeSpan.FromSeconds(seconds);
        TimeSpan margin = validity / 2 < UlozToConstants.SessionRenewMargin ? validity / 2 : UlozToConstants.SessionRenewMargin;
        return new UlozToUserSession
        {
            Token = token,
            ExpiresUtc = now + validity,
            RenewUtc = now + validity - margin,
            Login = login,
            UserId = UlozToJson.GetString(user.Value, "user_id"),
            RootFolderSlug = root!,
            FavoritesFolderSlug = UlozToIds.IsValidSlug(favorites) ? favorites : null,
        };
    }

    /// <summary>
    /// Sends one API request and returns the JSON answer, or <c>null</c> for an answer without a body (204).
    /// A refused user token is renewed once and the request sent again.
    /// </summary>
    public async Task<JsonElement?> SendAsync(UlozToRequest request, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        UlozToUserSession? refused = null;
        for (int attempt = 0; ; attempt++)
        {
            UlozToUserSession? session = request.User
                ? await GetSessionAsync(force: false, refused, cancellationToken).ConfigureAwait(false)
                : null;
            using HttpRequestMessage message = Build(request, session);
            UlozToLog.Request(_logger, request.Operation, request.Item?.Value ?? string.Empty);
            using HttpResponseMessage response = await Http.SendAsync(message, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            byte[] bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return Parse(bytes, request.Operation);
            }

            int status = (int)response.StatusCode;
            UlozToErrors.ErrorBody error = UlozToErrors.ErrorBody.Parse(bytes);
            if (status == 401 && session is not null && attempt == 0 && error.Code is null or UlozToErrors.UserUnauthorized)
            {
                // The token expired earlier than announced: sign in again and repeat the request once.
                refused = session;
                continue;
            }

            StorageException failure = UlozToErrors.FromResponse(
                status,
                error,
                UlozToApi.GetRetryAfter(response, Clock),
                request.Operation,
                request.Item,
                request.Call);
            UlozToLog.RequestFailed(_logger, request.Operation, status, failure.ProviderCode, failure.Kind);
            throw failure;
        }
    }

    /// <summary>Like <see cref="SendAsync"/>, but an answer that fails with one of <paramref name="kinds"/> gives <c>null</c>.</summary>
    public async Task<(bool Ok, JsonElement? Answer)> TrySendAsync(UlozToRequest request, CancellationToken cancellationToken, params StorageErrorKind[] kinds)
    {
        try
        {
            return (true, await SendAsync(request, cancellationToken).ConfigureAwait(false));
        }
        catch (StorageException exception) when (kinds.Contains(exception.Kind))
        {
            return (false, null);
        }
    }

    private HttpRequestMessage Build(UlozToRequest request, UlozToUserSession? session)
    {
        var builder = new StringBuilder(request.Path);
        for (int index = 0; index < request.Query.Count; index++)
        {
            builder.Append(index == 0 ? '?' : '&')
                .Append(Uri.EscapeDataString(request.Query[index].Key))
                .Append('=')
                .Append(Uri.EscapeDataString(request.Query[index].Value));
        }

        var message = new HttpRequestMessage(request.Method, new Uri(Endpoints.ApiBase, builder.ToString()));
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        message.Headers.TryAddWithoutValidation("X-Auth-Token", _apiKey);
        if (session is not null)
        {
            message.Headers.TryAddWithoutValidation("X-User-Token", session.Token);
        }

        if (request.UploadToken is not null)
        {
            message.Headers.TryAddWithoutValidation("X-Upload-Token", request.UploadToken);
        }

        if (request.Json is not null)
        {
            message.Content = new ByteArrayContent(request.Json);
            message.Content.Headers.ContentType = JsonType;
        }

        return message;
    }

    /// <summary>Adds the API key and the user token of the current session to a request for the upload service (as the service's own upload client does for status queries).</summary>
    public void AddSessionHeaders(HttpRequestMessage message)
    {
        message.Headers.TryAddWithoutValidation("X-Auth-Token", _apiKey);
        if (Session is { } session)
        {
            message.Headers.TryAddWithoutValidation("X-User-Token", session.Token);
        }
    }

    /// <summary>
    /// Sends a request to a host the service named (upload service, content servers) and returns the answer
    /// unread. The request is disposed. With a watch, the watch's token bounds the request and a lapse of the
    /// watch is a time-out; with a body, a failure of the body's source is reported instead of the broken
    /// connection it caused.
    /// </summary>
    public async Task<HttpResponseMessage> SendExternalAsync(
        HttpClient client,
        HttpRequestMessage request,
        string operation,
        RequestWatch? watch,
        UploadBodyContent? body,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        using (request)
        {
            UlozToLog.Request(_logger, operation, string.Empty);
            try
            {
                HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, watch?.Token ?? cancellationToken).ConfigureAwait(false);
                watch?.Kick();
                return response;
            }
            catch (Exception exception) when (Translate(exception, operation, watch, body, cancellationToken) is { } failure)
            {
                throw failure;
            }
        }
    }

    /// <summary>Reads the whole answer of an external request under the watch's rules.</summary>
    public async Task<byte[]> ReadExternalAsync(HttpResponseMessage response, string operation, RequestWatch? watch, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadAsByteArrayAsync(watch?.Token ?? cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (Translate(exception, operation, watch, null, cancellationToken) is { } failure)
        {
            throw failure;
        }
    }

    /// <summary>
    /// Turns what a send threw into the failure to report; <c>null</c> lets the original propagate (the
    /// caller's own cancellation, or a storage failure of the pipeline).
    /// </summary>
    internal static Exception? Translate(Exception exception, string operation, RequestWatch? watch, UploadBodyContent? body, CancellationToken cancellationToken)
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
            return StorageException.Timeout("Uloz.to " + operation, exception);
        }

        return exception switch
        {
            StorageException => null,
            ObjectDisposedException => null,
            HttpRequestException { StatusCode: HttpStatusCode.ProxyAuthenticationRequired } =>
                new StorageException(StorageErrorKind.ProxyAuthenticationRequired, $"Uloz.to {operation} failed: the proxy asks for credentials.", exception)
                {
                    ProviderCode = "407",
                },
            HttpRequestException or IOException or OperationCanceledException or TimeoutException => StorageException.From(exception, "Uloz.to " + operation),
            _ => null,
        };
    }

    /// <summary>Parses a JSON answer; an empty body gives <c>null</c>.</summary>
    public static JsonElement? Parse(byte[] bytes, string operation)
    {
        if (bytes.Length == 0)
        {
            return null;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(bytes);
            return document.RootElement.Clone();
        }
        catch (JsonException exception)
        {
            throw new StorageException(StorageErrorKind.Transient, $"Uloz.to {operation}: the answer is not JSON.", exception)
            {
                ProviderCode = "invalid.response",
            };
        }
    }

    /// <summary>The path segment of a value, escaped.</summary>
    public static string Segment(string value) => Uri.EscapeDataString(value);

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

    /// <summary>A query pair.</summary>
    public static KeyValuePair<string, string> Q(string key, string value) => new(key, value);

    /// <summary>A query pair with an integer value.</summary>
    public static KeyValuePair<string, string> Q(string key, long value) => new(key, value.ToString(CultureInfo.InvariantCulture));

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // Wait for a sign-in in progress so that the gate is not disposed under it.
        await _signInGate.WaitAsync().ConfigureAwait(false);
        _signInGate.Release();
        Http.Dispose();
        Transfer.Dispose();
        _transport.Dispose();
        _signInGate.Dispose();
    }
}
