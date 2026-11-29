using System.Xml.Linq;
using Drivio.Core.Storage;
using Drivio.Providers.SugarSync.Auth;
using Drivio.Providers.SugarSync.Xml;

namespace Drivio.Providers.SugarSync.Http;

/// <summary>The streamed body of a data upload, described so that a second attempt can send it again.</summary>
internal sealed class UploadSource
{
    private readonly long _start;

    /// <summary>Describes the body.</summary>
    /// <param name="stream">The bytes, read from the current position.</param>
    /// <param name="length">The number of bytes; <c>null</c> for everything to the end (sent chunked).</param>
    /// <param name="progress">The progress of the whole upload; <c>null</c> for none.</param>
    public UploadSource(Stream stream, long? length, ProgressThrottle? progress)
    {
        ArgumentNullException.ThrowIfNull(stream);
        Stream = stream;
        Length = length;
        Progress = progress;
        _start = stream.CanSeek ? stream.Position : 0;
    }

    public Stream Stream { get; }

    public long? Length { get; }

    public ProgressThrottle? Progress { get; }

    /// <summary>Whether the body can be sent again (the stream can seek back to where it started).</summary>
    public bool CanResend => Stream.CanSeek;

    /// <summary>The body of the next attempt; puts the stream back to the start for every attempt but the first.</summary>
    public UploadContent CreateContent(int attempt)
    {
        if (attempt > 0)
        {
            Stream.Position = _start;
        }

        return new UploadContent(Stream, Length, Progress);
    }
}

/// <summary>One request to the API host, described so that it can be built again for a second attempt.</summary>
internal sealed class SugarSyncRequest
{
    public required HttpMethod Method { get; init; }

    /// <summary>The absolute address; it must lie on the API host.</summary>
    public required Uri Uri { get; init; }

    /// <summary>Short description for messages and logs; no name, no secret.</summary>
    public required string Operation { get; init; }

    /// <summary>The item the request is about, for failures.</summary>
    public ItemId? Item { get; init; }

    /// <summary>What the request is about, for the error mapping.</summary>
    public SugarSyncErrorContext ErrorContext { get; init; }

    /// <summary>The request changes something inside a read-only received share: a refusal is <see cref="StorageErrorKind.ReadOnly"/>.</summary>
    public bool ReadOnlyShare { get; init; }

    /// <summary>Creates a small, repeatable body for an attempt; <c>null</c> for none.</summary>
    public Func<HttpContent>? Content { get; init; }

    /// <summary>The streamed body of a data upload; takes precedence over <see cref="Content"/>.</summary>
    public UploadSource? Upload { get; init; }

    /// <summary>Sets headers on each attempt's message.</summary>
    public Action<HttpRequestMessage>? Configure { get; init; }

    /// <summary>Statuses returned to the caller instead of being turned into a failure.</summary>
    public IReadOnlyCollection<int> Accept { get; init; } = [];

    /// <summary>When the call returns: after the whole answer (the default) or after its headers (downloads).</summary>
    public HttpCompletionOption Completion { get; init; } = HttpCompletionOption.ResponseContentRead;
}

/// <summary>
/// The authorised side of one connection: attaches the access token to every request (renewing it when it is
/// about to expire), renews a token the service rejected and repeats the request once, applies the upload time
/// limit, and turns failed answers into <see cref="StorageException"/>s. Thread-safe.
/// </summary>
internal sealed class SugarSyncClient
{
    private readonly SugarSyncHttp _http;

    public SugarSyncClient(SugarSyncHttp http, SugarSyncAuthenticator authenticator)
    {
        _http = http;
        Authenticator = authenticator;
    }

    public SugarSyncAuthenticator Authenticator { get; }

    public SugarSyncEndpoints Endpoints => _http.Endpoints;

    public TimeProvider Clock => _http.Clock;

    /// <summary>
    /// Sends a request. Returns the answer of a success status or of a status in
    /// <see cref="SugarSyncRequest.Accept"/>; the caller disposes it.
    /// </summary>
    public async Task<HttpResponseMessage> SendAsync(SugarSyncRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        for (int attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SugarSyncAccessToken token = await Authenticator.GetTokenAsync(cancellationToken).ConfigureAwait(false);
            using var message = new HttpRequestMessage(request.Method, request.Uri);
            message.Headers.TryAddWithoutValidation("Authorization", token.Value);
            UploadContent? upload = request.Upload?.CreateContent(attempt);
            HttpContent? content = (HttpContent?)upload ?? request.Content?.Invoke();
            if (content is not null)
            {
                message.Content = content;
            }

            request.Configure?.Invoke(message);

            using TransferWatchdog? watchdog = upload is null ? null : new TransferWatchdog(_http.RequestTimeout, _http.Clock);
            using CancellationTokenSource? linked = watchdog is null ? null : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, watchdog.Token);
            upload?.Attach(watchdog);
            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(message, upload is not null, request.Completion, linked?.Token ?? cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested && watchdog is { Fired: true })
            {
                throw new StorageException(StorageErrorKind.Timeout, $"'{request.Operation}' made no progress within the time limit.", exception) { ItemId = request.Item };
            }
            catch (StorageException exception) when (exception.ItemId is null && request.Item is not null)
            {
                throw new StorageException(exception.Kind, exception.Message, exception)
                {
                    IsTransient = exception.IsTransient,
                    RetryAfter = exception.RetryAfter,
                    ItemId = request.Item,
                    ProviderCode = exception.ProviderCode,
                    ProviderMessage = exception.ProviderMessage,
                    SettingKey = exception.SettingKey,
                };
            }
            finally
            {
                upload?.Attach(null);
            }

            int status = (int)response.StatusCode;
            if (status == 401 && attempt == 0)
            {
                response.Dispose();
                await Authenticator.RenewAfterRejectionAsync(token, cancellationToken).ConfigureAwait(false);
                if (request.Upload is { CanResend: false })
                {
                    throw StorageException.Transient($"'{request.Operation}': the access token expired while the content was sent; the upload has to be repeated.");
                }

                continue;
            }

            if (response.IsSuccessStatusCode || request.Accept.Contains(status))
            {
                return response;
            }

            using (response)
            {
                throw await SugarSyncErrors.FromResponseAsync(
                    response, request.Operation, request.Item, request.ErrorContext, request.ReadOnlyShare, _http.Clock, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Sends a request and reads its XML answer.</summary>
    public async Task<XDocument> GetXmlAsync(SugarSyncRequest request, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        return await ReadXmlAsync(response, request.Operation, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads the XML body of an answer.</summary>
    public static async Task<XDocument> ReadXmlAsync(HttpResponseMessage response, string operation, CancellationToken cancellationToken)
    {
        Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (body.ConfigureAwait(false))
        {
            return await SugarSyncXml.LoadAsync(body, operation, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Sends a request and discards the answer.</summary>
    public async Task<int> SendAndCloseAsync(SugarSyncRequest request, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        return (int)response.StatusCode;
    }

    /// <summary>
    /// The path of the resource a create request made: its <c>Location</c>, which must lie on the API host.
    /// </summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.Unknown"/> when the answer names no such address.</exception>
    public string CreatedPath(HttpResponseMessage response, string operation)
    {
        ArgumentNullException.ThrowIfNull(response);
        Uri? location = response.Headers.Location;
        string? address = location is null ? null : location.IsAbsoluteUri ? location.AbsoluteUri : new Uri(Endpoints.Api, location).AbsoluteUri;
        return Endpoints.ToPath(address)
            ?? throw new StorageException(StorageErrorKind.Unknown, $"{operation}: the answer does not name the new resource on the API host.");
    }

    /// <summary>The XML body of a request.</summary>
    public static Func<HttpContent> Xml(byte[] body) => () => SugarSyncHttp.Xml(body);
}
