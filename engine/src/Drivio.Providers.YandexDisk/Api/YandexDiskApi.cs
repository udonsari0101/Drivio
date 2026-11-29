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
using Drivio.Providers.OAuth;
using Drivio.Providers.OAuth.Http;
using Drivio.Providers.YandexDisk.Http;

namespace Drivio.Providers.YandexDisk.Api;

/// <summary>
/// The HTTP side of the REST API for one connection: the requests themselves, the error mapping and the
/// waiting for asynchronous operations, over the clients of the connection's sign-in session. Thread-safe;
/// every request runs on the pooled connections of the session's transport (proxy, connect limit and pool of
/// the drive). Owns nothing: the session owns the clients.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><description>The authorised client (<see cref="OAuthSession.Http"/>) attaches the access token
/// (refreshed by the session's token manager, once more after a 401) in the documented <c>OAuth</c> scheme of
/// the service description, honours <c>Retry-After</c> and limits the time without progress. It is used for
/// the API and for download addresses on the service's own hosts.</description></item>
/// <item><description>The anonymous client (<see cref="OAuthSession.AnonymousHttp"/>) is the same without the
/// token, for download addresses anywhere else and for uploads (upload addresses are pre-authorised). Its time
/// limit restarts with every chunk of an upload body that leaves and measures the wait for the answer after
/// the body, so a slow upload that keeps moving is never cut off and a stalled one fails within the limit.</description></item>
/// </list>
/// </remarks>
internal sealed class YandexDiskApi
{
    private static readonly MediaTypeWithQualityHeaderValue Json = new("application/json");

    private readonly HttpClient _api;
    private readonly HttpClient _plain;
    private readonly YandexDiskOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private int _foreignHostLogged;

    /// <summary>Creates the API over the clients of a sign-in session. Performs no I/O.</summary>
    /// <param name="context">The drive's context: clock.</param>
    /// <param name="session">The connection's sign-in session; it owns the clients and outlives this object.</param>
    /// <param name="options">The service addresses and tunables.</param>
    /// <param name="logger">The provider's logger.</param>
    public YandexDiskApi(ProviderContext context, OAuthSession session, YandexDiskOptions options, ILogger logger)
    {
        _options = options;
        _clock = context.Clock;
        _logger = logger;
        _api = session.Http;
        _plain = session.AnonymousHttp;
    }

    /// <summary>The service's base address.</summary>
    public Uri ApiBase => _options.ApiBase;

    // ------------------------------------------------------------------------------------------ addresses

    /// <summary>An address of the API: the base, a relative endpoint, and the query parameters (<c>null</c> values are left out).</summary>
    public Uri Endpoint(string relative, params ReadOnlySpan<(string Name, string? Value)> query) =>
        Build(_options.ApiBase.AbsoluteUri + relative, query);

    /// <summary>The disk information, <c>/v1/disk</c> exactly as documented (without a trailing '/'), with query parameters.</summary>
    public Uri DiskEndpoint(params ReadOnlySpan<(string Name, string? Value)> query) =>
        Build(_options.ApiBase.AbsoluteUri.TrimEnd('/'), query);

    private static Uri Build(string address, ReadOnlySpan<(string Name, string? Value)> query)
    {
        var builder = new StringBuilder(address);
        char separator = '?';
        foreach ((string name, string? value) in query)
        {
            if (value is null)
            {
                continue;
            }

            builder.Append(separator).Append(Uri.EscapeDataString(name)).Append('=').Append(Uri.EscapeDataString(value));
            separator = '&';
        }

        return new Uri(builder.ToString());
    }

    /// <summary>The status address of an operation by its id.</summary>
    public Uri OperationEndpoint(string operationId) => Endpoint("operations/" + Uri.EscapeDataString(operationId));

    /// <summary>Whether an address is on the API's own host (the only place the token goes without question).</summary>
    public bool IsApiHost(Uri address) =>
        address.IsAbsoluteUri
        && string.Equals(address.Host, _options.ApiBase.Host, StringComparison.OrdinalIgnoreCase)
        && address.Port == _options.ApiBase.Port
        && string.Equals(address.Scheme, _options.ApiBase.Scheme, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a download address may receive the access token: the API host, or an HTTPS address on one of the service's download hosts.</summary>
    public bool MayCarryToken(Uri address)
    {
        if (IsApiHost(address))
        {
            return true;
        }

        if (!address.IsAbsoluteUri || !string.Equals(address.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string host = address.IdnHost;
        foreach (string suffix in _options.TokenHostSuffixes)
        {
            if (string.Equals(host, suffix, StringComparison.OrdinalIgnoreCase)
                || host.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Takes an address out of a link the service returned; it must be absolute HTTP(S) and not a template.</summary>
    public static Uri LinkAddress(YandexLink? link, YandexOperationKind operation, string? expectedMethod)
    {
        if (link?.Href is not { Length: > 0 } href
            || link.Templated == true
            || !Uri.TryCreate(href, UriKind.Absolute, out Uri? address)
            || (address.Scheme != Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttp)
            || (expectedMethod is not null && link.Method is { Length: > 0 } method && !string.Equals(method, expectedMethod, StringComparison.OrdinalIgnoreCase)))
        {
            throw YandexErrors.Malformed(operation);
        }

        return address;
    }

    // ------------------------------------------------------------------------------------------ requests

    /// <summary>A request to the API with the JSON accept header.</summary>
    public static HttpRequestMessage NewRequest(HttpMethod method, Uri address)
    {
        var request = new HttpRequestMessage(method, address);
        request.Headers.Accept.Add(Json);
        return request;
    }

    /// <summary>Sends a request through the API pipeline (with the token) and returns the response with its headers read.</summary>
    public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, HttpCompletionOption completion, CancellationToken cancellationToken) =>
        SendCoreAsync(_api, request, completion, cancellationToken);

    /// <summary>Sends a download request: with the token on the service's hosts, without it anywhere else.</summary>
    public Task<HttpResponseMessage> SendDownloadAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Uri address = request.RequestUri!;
        if (MayCarryToken(address))
        {
            return SendCoreAsync(_api, request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }

        if (Interlocked.Exchange(ref _foreignHostLogged, 1) == 0)
        {
            YandexDiskLog.ForeignDownloadHost(_logger);
        }

        request.Options.Set(ProviderHttpRequestOptions.Anonymous, true);
        return SendCoreAsync(_plain, request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    /// <summary>
    /// Sends an upload body to a pre-authorised address, without the token. The time limit restarts with every
    /// chunk of the body that leaves; a body is never sent twice (its stream is read once), so a rate limit is
    /// reported at once.
    /// </summary>
    public Task<HttpResponseMessage> SendUploadAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Options.Set(ProviderHttpRequestOptions.Anonymous, true);
        return SendCoreAsync(_plain, request, HttpCompletionOption.ResponseContentRead, cancellationToken);
    }

    /// <summary>
    /// Sends a request without a body to the API and reads a JSON answer of a successful status. Any other
    /// status is mapped to a <see cref="StorageException"/>.
    /// </summary>
    public async Task<T> GetJsonAsync<T>(HttpMethod method, Uri address, JsonTypeInfo<T> type, YandexOperationKind operation, ItemId? item, CancellationToken cancellationToken)
        where T : class
    {
        using HttpRequestMessage request = NewRequest(method, address);
        using HttpResponseMessage response = await SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw await FailureAsync(response, operation, item, cancellationToken).ConfigureAwait(false);
        }

        return await ReadJsonAsync(response, type, operation, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads a JSON body; a body that is not the documented JSON is a transient failure.</summary>
    public static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response, JsonTypeInfo<T> type, YandexOperationKind operation, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                return await JsonSerializer.DeserializeAsync(stream, type, cancellationToken).ConfigureAwait(false)
                    ?? throw YandexErrors.Malformed(operation);
            }
        }
        catch (JsonException exception)
        {
            throw YandexErrors.Malformed(operation, exception);
        }
    }

    /// <summary>The failure of an unsuccessful response.</summary>
    public Task<StorageException> FailureAsync(HttpResponseMessage response, YandexOperationKind operation, ItemId? item, CancellationToken cancellationToken) =>
        YandexErrors.FromResponseAsync(response, operation, item, _clock.GetUtcNow(), cancellationToken);

    // ------------------------------------------------------------------------------------------ asynchronous operations

    /// <summary>
    /// Waits until an asynchronous operation of the service finished: asks for its state with growing pauses,
    /// rides out passing failures of the status requests (the operation runs on the server either way) and
    /// returns when the state is <c>success</c>.
    /// </summary>
    /// <param name="status">The status address the service returned (or one built from the operation's id).</param>
    /// <param name="operation">What runs, for messages.</param>
    /// <param name="item">The item concerned.</param>
    /// <param name="whenUnknown">
    /// Asked when the service no longer knows the operation (404): <c>true</c> when the intended result is
    /// visible, which then counts as success.
    /// </param>
    /// <param name="cancellationToken">Stops waiting; the operation may still finish on the server.</param>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.Transient"/> when the operation failed (the request may be repeated),
    /// or the failure of the status requests when they kept failing.
    /// </exception>
    public async Task WaitForOperationAsync(
        Uri status,
        YandexOperationKind operation,
        ItemId? item,
        Func<CancellationToken, Task<bool>>? whenUnknown,
        CancellationToken cancellationToken)
    {
        if (!IsApiHost(status))
        {
            // The token goes to the API host only; a status address elsewhere is not something the service documents.
            throw YandexErrors.Malformed(operation);
        }

        string label = YandexErrors.Describe(operation);
        TimeSpan delay = _options.OperationPollInitialDelay;
        int failures = 0;
        for (int polls = 1; ; polls++)
        {
            YandexOperation? state = null;
            try
            {
                using HttpRequestMessage request = NewRequest(HttpMethod.Get, status);
                using HttpResponseMessage response = await SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.NotFound && whenUnknown is not null)
                {
                    if (await whenUnknown(cancellationToken).ConfigureAwait(false))
                    {
                        YandexDiskLog.OperationFinished(_logger, label, "unknown, result present", polls);
                        return;
                    }

                    throw new StorageException(StorageErrorKind.Transient, $"{label} ended without a known result; the request may be repeated.")
                    {
                        ProviderCode = "operation.unknown",
                        ItemId = item,
                    };
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw await FailureAsync(response, YandexOperationKind.OperationStatus, item, cancellationToken).ConfigureAwait(false);
                }

                state = await ReadJsonAsync(response, YandexJsonContext.Default.YandexOperation, YandexOperationKind.OperationStatus, cancellationToken).ConfigureAwait(false);
                failures = 0;
            }
            catch (StorageException exception) when (exception.IsTransient && exception.Kind != StorageErrorKind.Integrity
                && failures < _options.OperationPollMaxFailures && !cancellationToken.IsCancellationRequested)
            {
                failures++;
                TimeSpan wait = exception.RetryAfter is { } asked && asked > delay ? asked : Grow(delay, failures);
                YandexDiskLog.OperationPollRetry(_logger, label, exception.Kind, wait.TotalSeconds);
                await Task.Delay(wait, _clock, cancellationToken).ConfigureAwait(false);
                continue;
            }

            switch (state.Status)
            {
                case "success":
                    YandexDiskLog.OperationFinished(_logger, label, "success", polls);
                    return;
                case "failed":
                    YandexDiskLog.OperationFinished(_logger, label, "failed", polls);
                    throw new StorageException(StorageErrorKind.Transient, $"{label} failed on the server; the request may be repeated.")
                    {
                        ProviderCode = "operation.failed",
                        ItemId = item,
                    };
                case "in-progress":
                    break;
                default:
                    YandexDiskLog.OperationUnknownStatus(_logger, label, state.Status ?? "(none)");
                    break;
            }

            await Task.Delay(delay, _clock, cancellationToken).ConfigureAwait(false);
            delay = Grow(delay, 1);
        }
    }

    private TimeSpan Grow(TimeSpan delay, int steps)
    {
        double factor = Math.Pow(1.5, steps);
        TimeSpan next = TimeSpan.FromTicks((long)Math.Min(delay.Ticks * factor, _options.OperationPollMaxDelay.Ticks));
        return next < _options.OperationPollInitialDelay ? _options.OperationPollInitialDelay : next;
    }

    private async Task<HttpResponseMessage> SendCoreAsync(HttpClient client, HttpRequestMessage request, HttpCompletionOption completion, CancellationToken cancellationToken)
    {
        long started = Stopwatch.GetTimestamp();
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, completion, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The pipeline maps transport failures already; this catches what escapes it (a request it refused).
            throw StorageException.From(exception, request.Method.Method + " " + (request.RequestUri?.Host ?? string.Empty));
        }

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            // Only the API's own endpoints are named; upload and download addresses are pre-authorised and stay out of the log.
            Uri? address = request.RequestUri;
            string endpoint = address is null ? string.Empty
                : IsApiHost(address) && address.AbsolutePath.StartsWith(_options.ApiBase.AbsolutePath, StringComparison.Ordinal) ? address.AbsolutePath
                : address.Host;
            YandexDiskLog.Exchange(_logger, request.Method.Method, endpoint, (int)response.StatusCode, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }

        return response;
    }
}

/// <summary>Formatting helpers for the API's query values.</summary>
internal static class YandexQuery
{
    /// <summary>A boolean as the API spells it.</summary>
    public static string Bool(bool value) => value ? "true" : "false";

    /// <summary>A number in invariant notation.</summary>
    public static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
}
