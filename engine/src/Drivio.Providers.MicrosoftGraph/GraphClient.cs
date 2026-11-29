using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth;
using Drivio.Providers.OAuth.Http;

namespace Drivio.Providers.MicrosoftGraph;

/// <summary>
/// The requests of the provider: JSON over the authorised pipeline of the drive's <see cref="OAuthSession"/>
/// (token, refresh on 401, <c>Retry-After</c>, time limits), pre-authenticated transfer addresses over the
/// anonymous pipeline, and every failure mapped through <see cref="GraphErrors"/>. Thread-safe.
/// </summary>
internal sealed class GraphClient
{
    private readonly OAuthSession _session;
    private readonly ILogger _logger;

    public GraphClient(OAuthSession session, Uri apiBase, TimeProvider clock, ILogger logger)
    {
        _session = session;
        ApiBase = apiBase;
        Clock = clock;
        _logger = logger;
    }

    /// <summary>The base address of Graph v1.0, ending with '/'.</summary>
    public Uri ApiBase { get; }

    /// <summary>The clock.</summary>
    public TimeProvider Clock { get; }

    /// <summary>The session (tokens and pipelines).</summary>
    public OAuthSession Session => _session;

    /// <summary>The absolute address of an API path relative to <see cref="ApiBase"/>.</summary>
    public Uri Resolve(string path) => new(ApiBase, path);

    /// <summary>
    /// Whether an address returned by the service (a next-page link, a delta link) belongs to the API, so that
    /// the access token may be sent to it.
    /// </summary>
    public bool IsApiAddress(Uri address) =>
        address.IsAbsoluteUri
        && string.Equals(address.Scheme, ApiBase.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(address.Host, ApiBase.Host, StringComparison.OrdinalIgnoreCase)
        && address.Port == ApiBase.Port
        && address.AbsolutePath.StartsWith(ApiBase.AbsolutePath, StringComparison.OrdinalIgnoreCase);

    /// <summary>Sends a GET to an API path or address and returns the JSON answer.</summary>
    public async Task<JsonElement> GetJsonAsync(Uri address, string operation, ItemId? item, GraphErrorContext context, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        return await SendForJsonAsync(request, operation, item, context, anonymous: false, cancellationToken).ConfigureAwait(false)
            ?? throw GraphJson.Malformed(operation);
    }

    /// <summary>Like <see cref="GetJsonAsync"/>, but returns <c>null</c> when the service answers 404.</summary>
    public async Task<JsonElement?> TryGetJsonAsync(Uri address, string operation, ItemId? item, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        using HttpResponseMessage response = await SendRawAsync(request, anonymous: false, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, operation, item, GraphErrorContext.Item, cancellationToken).ConfigureAwait(false);
        return await ReadJsonAsync(response, operation, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends a request with an optional JSON body and returns the JSON answer, or <c>null</c> for an answer without body.</summary>
    public async Task<JsonElement?> SendJsonAsync(
        HttpMethod method,
        Uri address,
        JsonNode? body,
        string operation,
        ItemId? item,
        CancellationToken cancellationToken,
        string? ifMatch = null,
        GraphErrorContext context = GraphErrorContext.Item)
    {
        using var request = new HttpRequestMessage(method, address);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        return await SendForJsonAsync(request, operation, item, context, anonymous: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends a prepared request and returns the JSON answer, or <c>null</c> for an answer without body.</summary>
    public async Task<JsonElement?> SendForJsonAsync(
        HttpRequestMessage request,
        string operation,
        ItemId? item,
        GraphErrorContext context,
        bool anonymous,
        CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendRawAsync(request, anonymous, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, operation, item, context, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NoContent || response.Content.Headers.ContentLength == 0)
        {
            return null;
        }

        return await ReadJsonAsync(response, operation, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends a request through the authorised or the anonymous pipeline and returns the answer without looking
    /// at its status. The caller disposes it.
    /// </summary>
    public async Task<HttpResponseMessage> SendRawAsync(
        HttpRequestMessage request,
        bool anonymous,
        HttpCompletionOption completion,
        CancellationToken cancellationToken,
        bool acceptJson = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (acceptJson && request.Headers.Accept.Count == 0)
        {
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        }

        HttpClient client = anonymous ? _session.AnonymousHttp : _session.Http;
        if (anonymous)
        {
            request.Options.Set(ProviderHttpRequestOptions.Anonymous, true);
        }

        return await client.SendAsync(request, completion, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Throws the mapped failure when the answer is not a success.</summary>
    public async Task EnsureSuccessAsync(HttpResponseMessage response, string operation, ItemId? item, GraphErrorContext context, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        (StorageException exception, GraphError error) = await GraphErrors.FromResponseAsync(response, operation, item, context, Clock, cancellationToken).ConfigureAwait(false);
        GraphLog.RequestFailed(_logger, response.RequestMessage?.Method.Method ?? "?", operation, error.Status, error.DiagnosticCode);
        throw exception;
    }

    /// <summary>Reads the failure of an answer that is not a success, for callers that act on the error code.</summary>
    public async Task<(StorageException Exception, GraphError Error)> ReadFailureAsync(HttpResponseMessage response, string operation, ItemId? item, GraphErrorContext context, CancellationToken cancellationToken)
    {
        (StorageException exception, GraphError error) result = await GraphErrors.FromResponseAsync(response, operation, item, context, Clock, cancellationToken).ConfigureAwait(false);
        GraphLog.RequestFailed(_logger, response.RequestMessage?.Method.Method ?? "?", operation, result.error.Status, result.error.DiagnosticCode);
        return result;
    }

    /// <summary>
    /// Follows the pages of a collection (<c>value</c> + <c>@odata.nextLink</c>) from a first address. Each
    /// page is yielded with the link to the page after it (<c>null</c> on the last page).
    /// </summary>
    public async IAsyncEnumerable<(IReadOnlyList<JsonElement> Values, Uri? NextLink)> GetPagesAsync(
        Uri first,
        string operation,
        ItemId? item,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Uri? address = first;
        while (address is not null)
        {
            JsonElement page = await GetJsonAsync(address, operation, item, GraphErrorContext.Item, cancellationToken).ConfigureAwait(false);
            Uri? next = ReadNextLink(page);
            yield return ([.. page.GetArray("value")], next);
            address = next;
        }
    }

    /// <summary>The validated <c>@odata.nextLink</c> of a page, or <c>null</c>.</summary>
    /// <exception cref="StorageException">The link leads away from the API (the token is never sent elsewhere).</exception>
    public Uri? ReadNextLink(JsonElement page)
    {
        if (page.GetString("@odata.nextLink") is not { Length: > 0 } text)
        {
            return null;
        }

        Uri link = GraphJson.TryUri(text) ?? throw GraphJson.Malformed("next-page link");
        if (!IsApiAddress(link))
        {
            throw new StorageException(StorageErrorKind.Transient, "The service named a next page outside its API; the listing was stopped.") { ProviderCode = "foreign.link" };
        }

        return link;
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, string operation, CancellationToken cancellationToken)
    {
        try
        {
            Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                using JsonDocument document = await JsonDocument.ParseAsync(stream, default, cancellationToken).ConfigureAwait(false);
                return document.RootElement.Clone();
            }
        }
        catch (JsonException exception)
        {
            throw new StorageException(StorageErrorKind.Transient, $"{operation}: the answer could not be read.", exception) { ProviderCode = "malformed.response" };
        }
    }
}
