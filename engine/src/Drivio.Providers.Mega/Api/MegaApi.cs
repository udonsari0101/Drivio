using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;

namespace Drivio.Providers.Mega.Api;

/// <summary>
/// The service's command interface: every command is a JSON object with its name in <c>a</c>, posted in a
/// JSON array to <c>cs?id=&lt;sequence&gt;[&amp;sid=&lt;session&gt;]</c>; the answer is an array with one result per
/// command - an object, a value, or a negative error number - or a bare error number for the whole request.
/// Also the action-packet stream (<c>sc</c>), its server-held wait, and the content requests to storage servers.
/// </summary>
/// <remarks>
/// Thread-safe. A request answered with "try again" (EAGAIN) is sent again unchanged, with the same
/// sequence number and growing pauses, as the service's documentation asks; every other failure is reported
/// as a <see cref="StorageException"/> (<see cref="MegaErrors"/>). Nothing secret is logged: commands by name,
/// never the session, a key, a name or an address with a token.
/// </remarks>
internal sealed class MegaApi
{
    private readonly MegaHttp _http;
    private readonly Uri _base;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private long _sequence = RandomNumberGenerator.GetInt32(1, int.MaxValue / 2);
    private string? _sessionId;

    public MegaApi(MegaHttp http, Uri baseUri, TimeProvider clock, ILogger logger)
    {
        _http = http;
        _base = baseUri.AbsoluteUri.EndsWith('/') ? baseUri : new Uri(baseUri.AbsoluteUri + "/");
        _clock = clock;
        _logger = logger;
    }

    /// <summary>The session the requests carry; <c>null</c> before sign-in.</summary>
    public string? SessionId
    {
        get => Volatile.Read(ref _sessionId);
        set => Volatile.Write(ref _sessionId, value);
    }

    /// <summary>The host of the command interface, for messages.</summary>
    public string Host => _base.Authority;

    /// <summary>The clock of the connection.</summary>
    public TimeProvider Clock => _clock;

    /// <summary>The HTTP clients.</summary>
    public MegaHttp Http => _http;

    /// <summary>Runs one command and reads its result inside the answer's lifetime.</summary>
    /// <param name="command">The command object (with <c>a</c>).</param>
    /// <param name="context">What the command does, for the error mapping.</param>
    /// <param name="read">Reads the result; called once with the command's result element.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <param name="item">The item concerned, for failures.</param>
    public async Task<T> CommandAsync<T>(JsonObject command, MegaErrorContext context, Func<JsonElement, T> read, CancellationToken cancellationToken, string? item = null)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(read);
        string name = command["a"]?.GetValue<string>() ?? "?";
        string body = "[" + command.ToJsonString() + "]";
        long id = Interlocked.Increment(ref _sequence);
        TimeSpan delay = MegaConstants.FirstAgainDelay;
        for (int attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            MegaLog.Command(_logger, name, item ?? string.Empty);
            using var request = new HttpRequestMessage(HttpMethod.Post, CommandUri(id))
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };

            using HttpResponseMessage response = await _http.Requests.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw HttpFailure(response, "cs " + name, item);
            }

            byte[] bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            int code;
            using (JsonDocument document = ParseAnswer(bytes, name))
            {
                JsonElement root = document.RootElement;
                if (!MegaJson.IsError(root, out code))
                {
                    if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() < 1)
                    {
                        throw InvalidAnswer(name);
                    }

                    JsonElement result = root[0];
                    if (!MegaJson.IsError(result, out code))
                    {
                        if (result.ValueKind == JsonValueKind.Object && MegaJson.GetInt32(result, "e") is < 0 and int embedded)
                        {
                            TimeSpan? wait = MegaJson.GetInt64(result, "tl") is > 0 and long seconds ? TimeSpan.FromSeconds(seconds) : null;
                            MegaLog.CommandFailed(_logger, name, MegaErrors.Name(embedded));
                            throw MegaErrors.Create(embedded, name, context, item, wait);
                        }

                        return read(result);
                    }
                }
            }

            if (code == MegaErrors.Again && attempt < MegaConstants.MaxAgainAttempts)
            {
                MegaLog.Again(_logger, name, attempt, delay.TotalMilliseconds);
                await Task.Delay(delay, _clock, cancellationToken).ConfigureAwait(false);
                delay += delay;
                continue;
            }

            MegaLog.CommandFailed(_logger, name, MegaErrors.Name(code));
            throw MegaErrors.Create(code, name, context, item);
        }
    }

    /// <summary>Runs a command whose result is <c>0</c> on success.</summary>
    public Task CommandAsync(JsonObject command, MegaErrorContext context, CancellationToken cancellationToken, string? item = null) =>
        CommandAsync(command, context, static _ => true, cancellationToken, item);

    /// <summary>
    /// Asks the action-packet stream for what happened after <paramref name="sequence"/>: packets with the
    /// position after them, or the address of a server-held wait when nothing is pending.
    /// </summary>
    public async Task<T> PollChangesAsync<T>(string sequence, Func<JsonElement, T> read, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sequence);
        TimeSpan delay = MegaConstants.FirstAgainDelay;
        for (int attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string query = "sc?sn=" + Uri.EscapeDataString(sequence) + SessionQuery();
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_base, query)) { Content = new ByteArrayContent([]) };
            using HttpResponseMessage response = await _http.Requests.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw HttpFailure(response, "sc", null);
            }

            byte[] bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            int code;
            using (JsonDocument document = ParseAnswer(bytes, "sc"))
            {
                JsonElement root = document.RootElement;
                if (!MegaJson.IsError(root, out code))
                {
                    if (root.ValueKind != JsonValueKind.Object)
                    {
                        throw InvalidAnswer("sc");
                    }

                    return read(root);
                }
            }

            if (code == MegaErrors.Again && attempt < MegaConstants.MaxAgainAttempts)
            {
                MegaLog.Again(_logger, "sc", attempt, delay.TotalMilliseconds);
                await Task.Delay(delay, _clock, cancellationToken).ConfigureAwait(false);
                delay += delay;
                continue;
            }

            MegaLog.CommandFailed(_logger, "sc", MegaErrors.Name(code));
            throw MegaErrors.Create(code, "sc", MegaErrorContext.Changes);
        }
    }

    /// <summary>
    /// Waits at the address the stream named until the server says something happened, or until
    /// <paramref name="timeout"/> passed. Returns <c>true</c> when the server answered.
    /// </summary>
    public async Task<bool> WaitAsync(Uri waitUri, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(waitUri);
        if (timeout <= TimeSpan.Zero)
        {
            return false;
        }

        using var limit = new CancellationTokenSource(timeout, _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, waitUri) { Content = new ByteArrayContent([]) };
            using HttpResponseMessage response = await _http.Unbounded.SendAsync(request, HttpCompletionOption.ResponseContentRead, linked.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw HttpFailure(response, "wsc", null);
            }

            return true;
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>
    /// Opens the encrypted bytes <c>[start, end]</c> (inclusive) at a download address. Returns <c>null</c> when
    /// the address is no longer valid (the caller asks for a new one).
    /// </summary>
    public async Task<HttpResponseMessage?> OpenContentAsync(Uri address, long start, long end, string item, CancellationToken cancellationToken)
    {
        var target = new Uri(address.AbsoluteUri.TrimEnd('/') + "/" + start.ToString(CultureInfo.InvariantCulture) + "-" + end.ToString(CultureInfo.InvariantCulture));
        using var request = new HttpRequestMessage(HttpMethod.Get, target);
        HttpResponseMessage response = await _http.Requests.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        using (response)
        {
            int status = (int)response.StatusCode;
            if (status is 403 or 404 or 410)
            {
                MegaLog.StaleDownloadAddress(_logger, item, status);
                return null;
            }

            throw ContentFailure(response, "download", item);
        }
    }

    /// <summary>Sends one piece of encrypted content to an upload address and returns the server's text answer.</summary>
    public async Task<string> SendContentAsync(Uri address, long offset, HttpContent content, string item, CancellationToken cancellationToken)
    {
        var target = new Uri(address.AbsoluteUri.TrimEnd('/') + "/" + offset.ToString(CultureInfo.InvariantCulture));
        using var request = new HttpRequestMessage(HttpMethod.Post, target) { Content = content };
        using HttpResponseMessage response = await _http.Unbounded.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw ContentFailure(response, "upload", item);
        }

        return (await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)).Trim();
    }

    /// <summary>The failure of a storage-server answer: 509 is the exhausted transfer quota with the time it returns.</summary>
    internal StorageException ContentFailure(HttpResponseMessage response, string operation, string? item)
    {
        int status = (int)response.StatusCode;
        if (status == 509)
        {
            TimeSpan? wait = TimeLeft(response);
            MegaLog.TransferQuota(_logger, wait?.TotalSeconds ?? -1);
            return MegaErrors.Create(MegaErrors.OverQuota, operation, MegaErrorContext.Download, item, wait);
        }

        return HttpFailure(response, operation, item);
    }

    private StorageException HttpFailure(HttpResponseMessage response, string operation, string? item)
    {
        int status = (int)response.StatusCode;
        TimeSpan? retryAfter = RetryAfter(response);
        MegaLog.HttpFailed(_logger, operation, status);
        StorageException failure = StorageException.FromHttpStatus(status, "MEGA " + operation, retryAfter, item is null ? null : new ItemId(item));
        if (status is 400 or 502)
        {
            // The service has no specific meaning for these: a broken request on its side or a gateway in between.
            return new StorageException(status == 502 ? StorageErrorKind.Transient : StorageErrorKind.Unknown, failure.Message)
            {
                ProviderCode = failure.ProviderCode,
                ItemId = failure.ItemId,
            };
        }

        return failure;
    }

    private static TimeSpan? TimeLeft(HttpResponseMessage response) =>
        response.Headers.TryGetValues("X-MEGA-Time-Left", out IEnumerable<string>? values)
        && long.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long seconds)
        && seconds >= 0
            ? TimeSpan.FromSeconds(seconds)
            : null;

    private TimeSpan? RetryAfter(HttpResponseMessage response)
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
            TimeSpan wait = date - (response.Headers.Date ?? _clock.GetUtcNow());
            return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }

        return null;
    }

    private Uri CommandUri(long id) => new(_base, "cs?id=" + id.ToString(CultureInfo.InvariantCulture) + SessionQuery());

    private string SessionQuery() => SessionId is { } sid ? "&sid=" + Uri.EscapeDataString(sid) : string.Empty;

    private static JsonDocument ParseAnswer(byte[] bytes, string name)
    {
        try
        {
            return JsonDocument.Parse(bytes);
        }
        catch (JsonException exception)
        {
            throw new StorageException(StorageErrorKind.Transient, $"MEGA {name}: the answer is not JSON.", exception) { ProviderCode = "invalid.response" };
        }
    }

    internal static StorageException InvalidAnswer(string name) =>
        new(StorageErrorKind.Transient, $"MEGA {name}: the answer does not have the documented shape.") { ProviderCode = "invalid.response" };

}
