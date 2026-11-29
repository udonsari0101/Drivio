using System.Globalization;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;
using Drivio.Providers.OpenDrive.Api;
using Drivio.Providers.OpenDrive.Http;

namespace Drivio.Providers.OpenDrive;

/// <summary>One call of the API, built for whatever session is current when it is sent.</summary>
internal sealed class OpenDriveRequest
{
    public required HttpMethod Method { get; init; }

    /// <summary>Path and query below the API base for a session id. Every part is escaped by the builder.</summary>
    public required Func<string, string> Address { get; init; }

    /// <summary>The JSON parameters for a session id; <c>null</c> for a call without a body.</summary>
    public Func<string, JsonBody>? Json { get; init; }

    /// <summary>Another body (an upload chunk); must be replayable. <c>null</c> for none.</summary>
    public Func<string, HttpContent>? Content { get; init; }

    /// <summary>What is being done, for messages and logs; never a secret, a path or a name.</summary>
    public required string Operation { get; init; }

    /// <summary>The item concerned, for the failure and the debug log.</summary>
    public ItemId? Item { get; init; }

    /// <summary>Statuses besides 2xx that are returned to the caller instead of failing.</summary>
    public IReadOnlyCollection<int> Accept { get; init; } = [];

    /// <summary>
    /// Whether the call may be sent again after the session was renewed. A 401 means the service did nothing,
    /// so every call whose body can be built again may; only a body that cannot be replayed would say no.
    /// </summary>
    public bool Repeatable { get; init; } = true;

    /// <summary>Further headers.</summary>
    public Action<HttpRequestMessage>? Configure { get; init; }

    /// <summary>Which call this is, for the error mapping.</summary>
    public OpenDriveErrorContext ErrorContext { get; init; }
}

/// <summary>
/// The request pipeline of a connection: attaches the session, applies the inactivity limit, signs in again
/// once when the service no longer knows the session and repeats the call, and turns failures into
/// <see cref="StorageException"/>s.
/// </summary>
internal sealed class OpenDriveClient
{
    private readonly OpenDriveTransport _transport;
    private readonly OpenDriveEndpoints _endpoints;
    private readonly OpenDriveAuthenticator _authenticator;
    private readonly ILogger _logger;

    public OpenDriveClient(OpenDriveTransport transport, OpenDriveEndpoints endpoints, OpenDriveAuthenticator authenticator, ILogger logger)
    {
        _transport = transport;
        _endpoints = endpoints;
        _authenticator = authenticator;
        _logger = logger;
    }

    public OpenDriveAuthenticator Authenticator => _authenticator;

    public OpenDriveEndpoints Endpoints => _endpoints;

    /// <summary>Longest time one request may stay without progress.</summary>
    public TimeSpan RequestTimeout => _transport.RequestTimeout;

    /// <summary>
    /// Sends a call. Returns the response of a success status or of a status in
    /// <see cref="OpenDriveRequest.Accept"/>, with its body not read yet; the caller disposes it.
    /// </summary>
    public async Task<HttpResponseMessage> SendAsync(OpenDriveRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            OpenDriveLog.Request(_logger, request.Operation, request.Item?.Value ?? "-");
        }

        for (int attempt = 0; ; attempt++)
        {
            OdSession session = await _authenticator.GetSessionAsync(cancellationToken).ConfigureAwait(false);
            using var message = new HttpRequestMessage(request.Method, _endpoints.ApiUri(request.Address(session.SessionId)));
            HttpContent? content = request.Json is { } json ? json(session.SessionId).ToContent() : request.Content?.Invoke(session.SessionId);
            if (content is not null)
            {
                message.Content = content;
            }

            message.Headers.Accept.ParseAdd("application/json");
            request.Configure?.Invoke(message);

            using var watchdog = new InactivityWatchdog(_transport.RequestTimeout, cancellationToken);
            (content as ChunkContent)?.Attach(watchdog);
            AttachInner(content, watchdog);
            HttpResponseMessage response;
            try
            {
                response = await _transport.Client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, watchdog.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException exception) when (watchdog.Expired)
            {
                throw new StorageException(StorageErrorKind.Timeout, $"'{request.Operation}' timed out.", exception) { ItemId = request.Item };
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or SocketException or AuthenticationException or InvalidOperationException)
            {
                throw OpenDriveErrors.FromTransport(exception, request.Operation, request.Item);
            }
            finally
            {
                AttachInner(content, null);
            }

            int status = (int)response.StatusCode;
            if (status == 401)
            {
                OdError error;
                using (response)
                {
                    error = await OpenDriveErrors.ReadAsync(response, cancellationToken).ConfigureAwait(false);
                }

                if (attempt == 0 && request.Repeatable && IsSessionFailure(error))
                {
                    Rewind(content);
                    await _authenticator.RenewAsync(session, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                throw OpenDriveErrors.ToException(error, null, request.Operation, request.Item, request.ErrorContext);
            }

            if ((status >= 200 && status < 300) || request.Accept.Contains(status))
            {
                _authenticator.MarkActive();
                return response;
            }

            using (response)
            {
                throw await OpenDriveErrors.FromResponseAsync(response, request.Operation, request.Item, request.ErrorContext, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Sends a call and reads its JSON answer.</summary>
    public async Task<JsonElement> SendJsonAsync(OpenDriveRequest request, CancellationToken cancellationToken)
    {
        HttpResponseMessage response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        return await ReadJsonAsync(response, request.Operation, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends a call and discards its answer.</summary>
    public async Task<int> SendAndCloseAsync(OpenDriveRequest request, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        return (int)response.StatusCode;
    }

    /// <summary>Reads a JSON body under the inactivity limit; an empty body reads as <c>null</c> JSON. Disposes the response.</summary>
    public async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, string operation, CancellationToken cancellationToken)
    {
        using (response)
        {
            if (response.Content.Headers.ContentLength == 0 || (int)response.StatusCode == 204)
            {
                return default;
            }

            try
            {
                Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var stream = new TimedReadStream(response, body, _transport.RequestTimeout, 0, null);
                using JsonDocument document = await JsonDocument.ParseAsync(stream, default, cancellationToken).ConfigureAwait(false);
                return document.RootElement.Clone();
            }
            catch (JsonException exception)
            {
                throw new StorageException(StorageErrorKind.Unknown, $"{operation}: the service answered with unreadable JSON.", exception);
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException && !cancellationToken.IsCancellationRequested)
            {
                throw OpenDriveErrors.FromTransport(exception, operation, null);
            }
        }
    }

    /// <summary>Escapes one path segment of an address.</summary>
    public static string Segment(string value) => Uri.EscapeDataString(value);

    /// <summary>Builds a query string from pairs; values are escaped.</summary>
    public static string Query(params (string Name, string? Value)[] pairs)
    {
        var builder = new StringBuilder();
        foreach ((string name, string? value) in pairs)
        {
            if (value is null)
            {
                continue;
            }

            builder.Append(builder.Length == 0 ? '?' : '&').Append(name).Append('=').Append(Uri.EscapeDataString(value));
        }

        return builder.ToString();
    }

    /// <summary>An integer for a query string.</summary>
    public static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static bool IsSessionFailure(OdError error) =>
        error.Message is null || error.Says("session");

    private static void AttachInner(HttpContent? content, InactivityWatchdog? watchdog)
    {
        if (content is MultipartContent multipart)
        {
            foreach (HttpContent part in multipart)
            {
                (part as ChunkContent)?.Attach(watchdog);
            }
        }
    }

    private static void Rewind(HttpContent? content)
    {
        (content as ChunkContent)?.Rewind();
        if (content is MultipartContent multipart)
        {
            foreach (HttpContent part in multipart)
            {
                (part as ChunkContent)?.Rewind();
            }
        }
    }
}
