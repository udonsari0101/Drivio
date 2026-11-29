using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth;
using Drivio.Providers.OAuth.Http;

namespace Drivio.Providers.MicrosoftGraph;

/// <summary>
/// The SharePoint REST actions that Microsoft Graph v1.0 does not expose for ordinary document libraries.
/// Its access token has a SharePoint audience and is never attached to a Graph request.
/// </summary>
internal sealed partial class SharePointRestClient(GraphStorageProvider provider) : IDisposable
{
    private readonly HttpClient _http = ProviderHttp.CreateClient(provider.Context, tokens: null,
        ProviderHttpOptions.Default with { AllowAutoRedirect = false, MaxRetryAfterAttempts = 0 });
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly Dictionary<string, OAuthToken> _tokens = new(StringComparer.OrdinalIgnoreCase);
    private long _cacheIdentityGeneration = -1;

    internal static Uri ValidateSite(Uri site, GraphNationalCloud cloud)
    {
        string suffix = cloud.Key == GraphNationalClouds.China.Key ? ".sharepoint.cn" : ".sharepoint.com";
        if (site.Scheme != Uri.UriSchemeHttps || !site.IsDefaultPort || site.UserInfo.Length != 0
            || site.Query.Length != 0 || site.Fragment.Length != 0
            || !site.Host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            || site.Host.Length <= suffix.Length)
        {
            throw StorageException.UntrustedServer("The SharePoint site URL does not belong to the selected Microsoft cloud.");
        }

        return site;
    }

    internal static Uri ValidateItemUrl(Uri item, GraphNationalCloud cloud) =>
        ValidateSite(new Uri(item.GetLeftPart(UriPartial.Path)), cloud);

    internal async Task<Uri> GetMountedSiteAsync(CancellationToken cancellationToken)
    {
        GraphConnection connection = provider.RequireConnection();
        if (connection.Site?.WebUrl is { } siteAddress)
        {
            return ValidateMountedSite(siteAddress, null);
        }

        if (connection.Personal || connection.Root is not { } root)
        {
            throw StorageException.NotSupported("a SharePoint site for this drive");
        }

        JsonElement metadata = await provider.Client.GetJsonAsync(
            provider.Client.Resolve(root.Path + "?$select=id,webUrl,sharepointIds,parentReference"),
            "GET mounted SharePoint root", root.ToItemId(), GraphErrorContext.Item,
            cancellationToken).ConfigureAwait(false);
        if (!Uri.TryCreate(metadata.GetString("webUrl"), UriKind.Absolute, out Uri? rootUrl))
        {
            throw StorageException.NotSupported("the mounted folder's SharePoint URL");
        }

        string? address = metadata.GetObject("sharepointIds")?.GetString("siteUrl");
        if (address is null && metadata.GetObject("parentReference")?.GetString("siteId") is { } siteId)
        {
            JsonElement site = await provider.Client.GetJsonAsync(
                provider.Client.Resolve("sites/" + GraphPaths.Segment(siteId) + "?$select=webUrl"),
                "GET mounted folder site", root.ToItemId(), GraphErrorContext.Item,
                cancellationToken).ConfigureAwait(false);
            address = site.GetString("webUrl");
        }

        if (address is null && string.Equals(root.DriveId, connection.AccountDrive?.Id, StringComparison.Ordinal))
        {
            JsonElement profile = await provider.Client.GetJsonAsync(
                provider.Client.Resolve("me?$select=mySite"), "GET mySite", null,
                GraphErrorContext.Item, cancellationToken).ConfigureAwait(false);
            address = profile.GetString("mySite");
        }

        if (address is null)
        {
            throw StorageException.NotSupported("the mounted folder's SharePoint site identity");
        }

        return ValidateMountedSite(address, rootUrl);
    }

    private Uri ValidateMountedSite(string address, Uri? rootUrl)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out Uri? site))
        {
            throw StorageException.UntrustedServer("The mounted SharePoint site URL is invalid.");
        }

        site = ValidateSite(site, provider.Endpoints.Cloud);
        if (rootUrl is not null)
        {
            Uri root = ValidateItemUrl(rootUrl, provider.Endpoints.Cloud);
            if (!string.Equals(root.Host, site.Host, StringComparison.OrdinalIgnoreCase)
                || !SameOrChild(DecodeUrlPath(root), DecodeUrlPath(site)))
            {
                throw StorageException.UntrustedServer("The mounted folder differs from its SharePoint site.");
            }
        }

        return site;
    }

    internal async Task<(Uri Site, Guid ListId, int ListItemId)> ResolveFileAsync(ItemId item, CancellationToken cancellationToken)
    {
        GraphConnection connection = provider.RequireConnection();
        if (connection.Personal || GraphIds.IsVirtual(item))
        {
            throw StorageException.NotSupported("SharePoint file versions for this item");
        }

        GraphRef reference = GraphIds.Parse(item);
        JsonElement? metadata = await provider.Client.TryGetJsonAsync(
            provider.Client.Resolve(reference.Path + "?$select=id,file,sharepointIds,webUrl"),
            "GET SharePoint identifiers", item, cancellationToken).ConfigureAwait(false);
        if (metadata is null)
        {
            throw StorageException.NotFound(item);
        }

        JsonElement? ids = metadata.Value.GetObject("sharepointIds");
        if (metadata.Value.GetObject("file") is null
            || !Uri.TryCreate(ids?.GetString("siteUrl"), UriKind.Absolute, out Uri? site)
            || !Uri.TryCreate(metadata.Value.GetString("webUrl"), UriKind.Absolute, out Uri? itemUrl)
            || !Guid.TryParse(ids?.GetString("listId"), out Guid listId)
            || !int.TryParse(ids?.GetString("listItemId"), NumberStyles.None, CultureInfo.InvariantCulture, out int listItemId)
            || listItemId <= 0)
        {
            throw StorageException.NotSupported("SharePoint identifiers for this file");
        }

        site = ValidateSite(site, provider.Endpoints.Cloud);
        itemUrl = ValidateItemUrl(itemUrl, provider.Endpoints.Cloud);
        Uri mounted = await GetMountedSiteAsync(cancellationToken).ConfigureAwait(false);
        string mountedPath = mounted.AbsolutePath.TrimEnd('/');
        string itemPath = site.AbsolutePath.TrimEnd('/');
        if (!string.Equals(site.Host, mounted.Host, StringComparison.OrdinalIgnoreCase)
            || !(string.Equals(itemPath, mountedPath, StringComparison.OrdinalIgnoreCase)
                || itemPath.StartsWith(mountedPath + "/", StringComparison.OrdinalIgnoreCase)))
        {
            throw StorageException.UntrustedServer("The file's SharePoint site differs from the mounted site.");
        }

        IReadOnlyList<TrashRoot> allowedRoots = await GetTrashRootsAsync(mounted, cancellationToken).ConfigureAwait(false);
        if (!allowedRoots.Any(root => string.Equals(reference.DriveId, root.Reference.DriveId, StringComparison.Ordinal)
            && string.Equals(itemUrl.Host, mounted.Host, StringComparison.OrdinalIgnoreCase)
            && SameOrChild(DecodeUrlPath(itemUrl), root.Path)))
        {
            throw StorageException.NotSupported("deleting versions outside the mounted library or folder");
        }

        return (site, listId, listItemId);
    }

    internal async Task DeleteVersionAsync(ItemId item, string revisionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(revisionId);
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            (Uri site, Guid listId, int listItemId) = await ResolveFileAsync(item, cancellationToken).ConfigureAwait(false);
            string basePath = FileVersionsPath(listId, listItemId);
            await foreach (JsonElement version in ListValuesAsync(site, basePath + "?$select=VersionLabel,IsCurrentVersion", cancellationToken).ConfigureAwait(false))
            {
                if (!string.Equals(version.GetString("VersionLabel"), revisionId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!version.TryGetProperty("IsCurrentVersion", out JsonElement current) || current.ValueKind != JsonValueKind.False)
                {
                    throw StorageException.NotSupported("deleting a version that SharePoint has not identified as an earlier version");
                }

                string escaped = Uri.EscapeDataString(revisionId.Replace("'", "''", StringComparison.Ordinal));
                using JsonDocument ignored = await SendJsonAsync(site, HttpMethod.Post,
                    basePath + "/DeleteByLabel('" + escaped + "')", cancellationToken).ConfigureAwait(false);
                return;
            }

            throw StorageException.NotFound(item);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    internal async Task DeleteAllVersionsAsync(ItemId item, CancellationToken cancellationToken)
    {
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            (Uri site, Guid listId, int listItemId) = await ResolveFileAsync(item, cancellationToken).ConfigureAwait(false);
            using JsonDocument ignored = await SendJsonAsync(site, HttpMethod.Post,
                FileVersionsPath(listId, listItemId) + "/DeleteAll()", cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    /// <summary>Prevents a reconnected Graph identity from inheriting another identity's SharePoint token.</summary>
    internal async Task ResetTokensAsync(CancellationToken cancellationToken)
    {
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _tokenGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                _tokens.Clear();
                _cacheIdentityGeneration = provider.Session.Tokens.IdentityGeneration;
            }
            finally { _tokenGate.Release(); }
        }
        finally
        {
            _operationGate.Release();
        }
    }

    internal async Task<JsonDocument> SendJsonAsync(Uri site, HttpMethod method, string path, CancellationToken cancellationToken)
    {
        site = ValidateSite(site, provider.Endpoints.Cloud);
        Uri target = new(site.AbsoluteUri.TrimEnd('/') + "/_api/" + path.TrimStart('/'));
        return await SendJsonAtAsync(site, method, target, cancellationToken).ConfigureAwait(false);
    }

    internal async IAsyncEnumerable<JsonElement> ListValuesAsync(Uri site, string path, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Uri? next = new(site.AbsoluteUri.TrimEnd('/') + "/_api/" + path.TrimStart('/'));
        int pages = 0;
        while (next is not null)
        {
            if (++pages > 100)
            {
                throw StorageException.Transient("SharePoint returned too many collection pages.");
            }

            using JsonDocument answer = await SendJsonAtAsync(site, HttpMethod.Get, next, cancellationToken).ConfigureAwait(false);
            foreach (JsonElement value in ReadValues(answer.RootElement))
            {
                yield return value.Clone();
            }

            string? nextText = answer.RootElement.GetString("@odata.nextLink");
            if (nextText is null && answer.RootElement.TryGetProperty("d", out JsonElement d))
            {
                nextText = d.GetString("__next");
            }

            if (nextText is null)
            {
                next = null;
            }
            else if (!Uri.TryCreate(next, nextText, out Uri? continuation))
            {
                throw StorageException.UntrustedServer("SharePoint returned an invalid collection link.");
            }
            else
            {
                next = continuation;
            }
        }
    }

    private async Task<JsonDocument> SendJsonAtAsync(Uri site, HttpMethod method, Uri canonical, CancellationToken cancellationToken)
    {
        site = ValidateSite(site, provider.Endpoints.Cloud);
        string apiPrefix = site.AbsolutePath.TrimEnd('/') + "/_api/";
        if (canonical.Scheme != site.Scheme || canonical.Host != site.Host || canonical.Port != site.Port
            || !canonical.AbsolutePath.StartsWith(apiPrefix, StringComparison.OrdinalIgnoreCase)
            || canonical.UserInfo.Length != 0 || canonical.Fragment.Length != 0)
        {
            throw StorageException.UntrustedServer("SharePoint returned a collection link outside the mounted site.");
        }

        Uri target = canonical;
        if (provider.Hooks?.SharePointRestBase is { } fake)
        {
            target = new Uri(fake, canonical.AbsolutePath.TrimStart('/') + canonical.Query);
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            OAuthToken token = await GetTokenAsync(site, cancellationToken).ConfigureAwait(false);
            using var request = new HttpRequestMessage(method, target);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
            request.Headers.Accept.ParseAdd("application/json;odata=nometadata");
            if (method == HttpMethod.Post)
            {
                request.Content = new ByteArrayContent([]);
            }

            using HttpResponseMessage response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                throw StorageException.UntrustedServer("SharePoint REST redirected to another address.");
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                await ExpireTokenAsync(site, token, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw StorageException.FromHttpStatus((int)response.StatusCode, "SharePoint REST " + method);
            }

            if (response.StatusCode == HttpStatusCode.NoContent || response.Content.Headers.ContentLength == 0)
            {
                return JsonDocument.Parse("{}");
            }

            await response.Content.LoadIntoBufferAsync(4 * 1024 * 1024, cancellationToken).ConfigureAwait(false);
            byte[] body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            return JsonDocument.Parse(body.Length == 0 ? "{}"u8.ToArray() : body);
        }

        throw StorageException.AuthenticationRequired("SharePoint rejected its access token.");
    }

    private async Task ExpireTokenAsync(Uri site, OAuthToken rejected, CancellationToken cancellationToken)
    {
        string audience = site.GetLeftPart(UriPartial.Authority);
        await _tokenGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_tokens.TryGetValue(audience, out OAuthToken? current)
                && string.Equals(current.AccessToken, rejected.AccessToken, StringComparison.Ordinal))
            {
                _tokens[audience] = current with { ExpiresUtc = DateTimeOffset.MinValue };
            }
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    internal static IEnumerable<JsonElement> ReadValues(JsonElement answer)
    {
        if (answer.TryGetProperty("value", out JsonElement array) && array.ValueKind == JsonValueKind.Array)
        {
            return array.EnumerateArray().ToArray();
        }

        if (answer.TryGetProperty("d", out JsonElement d)
            && d.TryGetProperty("results", out array) && array.ValueKind == JsonValueKind.Array)
        {
            return array.EnumerateArray().ToArray();
        }

        throw StorageException.Transient("SharePoint returned an invalid collection.");
    }

    private async Task<OAuthToken> GetTokenAsync(Uri site, CancellationToken cancellationToken)
    {
        string audience = site.GetLeftPart(UriPartial.Authority);
        await _tokenGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            long identityGeneration = provider.Session.Tokens.IdentityGeneration;
            if (_cacheIdentityGeneration != identityGeneration)
            {
                _tokens.Clear();
                _cacheIdentityGeneration = identityGeneration;
            }

            if (_tokens.TryGetValue(audience, out OAuthToken? existing)
                && !existing.IsExpired(provider.Clock.GetUtcNow(), TimeSpan.FromMinutes(5)))
            {
                return existing;
            }

            OAuthSession session = provider.Session;
            OAuthToken graph = await session.Tokens.GetTokenAsync(cancellationToken).ConfigureAwait(false);
            if (graph.RefreshToken is null || session.TokenClient is null)
            {
                throw StorageException.InteractionRequired("SharePoint REST permission; sign in again with a registered Microsoft application");
            }

            try
            {
                OAuthTokenResponse answer = await session.Tokens.RefreshForOtherAudienceAsync(
                    session.TokenClient, [audience + (provider.Context.ReadOnly ? "/AllSites.Read" : "/AllSites.Write")],
                    cancellationToken).ConfigureAwait(false);
                if (session.Tokens.IdentityGeneration != identityGeneration)
                {
                    throw StorageException.AuthenticationRequired("Microsoft credentials changed; reconnect this drive.");
                }

                _tokens[audience] = answer.Token;
                return answer.Token;
            }
            catch (StorageException exception) when (exception.Kind is StorageErrorKind.InteractionRequired or StorageErrorKind.AccessDenied or StorageErrorKind.InvalidConfiguration)
            {
                throw StorageException.InteractionRequired("SharePoint REST permission; add SharePoint delegated AllSites.Read or AllSites.Write to the Microsoft application and sign in again");
            }
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    private static string FileVersionsPath(Guid listId, int itemId) =>
        "web/lists(guid'" + listId.ToString("D", CultureInfo.InvariantCulture) + "')/items("
        + itemId.ToString(CultureInfo.InvariantCulture) + ")/File/Versions";

    public void Dispose()
    {
        _http.Dispose();
        _tokenGate.Dispose();
        _operationGate.Dispose();
    }
}
