using System.Buffers.Text;
using System.Net;
using System.Text;
using System.Text.Json;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.MicrosoftGraph;

/// <summary>
/// The site list of the SharePoint form (<see cref="FieldKeys.Site"/>), by the search scope of
/// <see cref="FieldKeys.SiteScope"/>: the tenant's root site and its sub-sites, every site the account can
/// find (site search), or the site at a typed address and its sub-sites.
/// </summary>
internal static class GraphSiteChoices
{
    private const string SiteSelect = "$select=id,displayName,name,webUrl";
    private static readonly ItemId SearchTokenOwner = new("@sites");

    /// <summary>Loads one page of choices.</summary>
    public static async Task<RemoteChoiceList> ListAsync(GraphClient client, ProviderContext context, RemoteChoiceRequest? request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string scope = context.GetString(FieldKeys.SiteScope) ?? ChoiceValues.SiteScopeRoot;
        string? search = request?.SearchText is { Length: > 0 } text ? text.Trim() : null;
        switch (scope)
        {
            case ChoiceValues.SiteScopeAll:
                return await SearchAsync(client, search, request, cancellationToken).ConfigureAwait(false);

            case ChoiceValues.SiteScopeUrl:
                GraphSite site = await ResolveUrlAsync(client, context.GetString(FieldKeys.SiteUrl), cancellationToken).ConfigureAwait(false);
                return await WithSubsitesAsync(client, site, search, request, cancellationToken).ConfigureAwait(false);

            case ChoiceValues.SiteScopeRoot:
                JsonElement root = await client.GetJsonAsync(client.Resolve("sites/root?" + SiteSelect), "GET root site", null, GraphErrorContext.Connect, cancellationToken).ConfigureAwait(false);
                return await WithSubsitesAsync(client, GraphJson.ReadSite(root), search, request, cancellationToken).ConfigureAwait(false);

            default:
                throw StorageException.InvalidConfiguration(FieldKeys.SiteScope, "the search scope is not one of root, all or url");
        }
    }

    /// <summary>Finds the site at an address: <c>GET /sites/{host}:/{path}</c>, or <c>GET /sites/{host}</c> for the host's root site.</summary>
    public static async Task<GraphSite> ResolveUrlAsync(GraphClient client, string? address, CancellationToken cancellationToken)
    {
        if (address is null)
        {
            throw StorageException.MissingSetting(FieldKeys.SiteUrl);
        }

        if (!Uri.TryCreate(address, UriKind.Absolute, out Uri? url) || !string.Equals(url.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw StorageException.InvalidConfiguration(FieldKeys.SiteUrl, "the site address must be an https address");
        }

        string path = Uri.UnescapeDataString(url.AbsolutePath).TrimEnd('/');
        string relative = path.Length == 0
            ? "sites/" + GraphPaths.Segment(url.Host)
            : "sites/" + GraphPaths.Segment(url.Host) + ":" + string.Join('/', path.Split('/').Select(segment => segment.Length == 0 ? string.Empty : GraphPaths.Segment(segment)));
        using var request = new HttpRequestMessage(HttpMethod.Get, client.Resolve(relative + "?" + SiteSelect));
        using HttpResponseMessage response = await client.SendRawAsync(request, anonymous: false, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest)
        {
            throw StorageException.InvalidConfiguration(FieldKeys.SiteUrl, "no SharePoint site was found at this address");
        }

        await client.EnsureSuccessAsync(response, "GET site by address", null, GraphErrorContext.Connect, cancellationToken).ConfigureAwait(false);
        Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            using JsonDocument document = await JsonDocument.ParseAsync(stream, default, cancellationToken).ConfigureAwait(false);
            return GraphJson.ReadSite(document.RootElement);
        }
    }

    private static async Task<RemoteChoiceList> WithSubsitesAsync(GraphClient client, GraphSite site, string? search, RemoteChoiceRequest? request, CancellationToken cancellationToken)
    {
        var choices = new List<RemoteChoice> { Choice(site) };
        request?.Progress?.Report(choices.Count);
        await foreach ((IReadOnlyList<JsonElement> values, Uri? _) in client.GetPagesAsync(
            client.Resolve("sites/" + GraphPaths.Segment(site.Id) + "/sites?" + SiteSelect),
            "GET subsites",
            null,
            cancellationToken).ConfigureAwait(false))
        {
            choices.AddRange(values.Select(value => Choice(GraphJson.ReadSite(value))));
            request?.Progress?.Report(choices.Count);
        }

        if (search is not null)
        {
            choices = [.. choices.Where(choice => choice.Label.Contains(search, StringComparison.OrdinalIgnoreCase) || (choice.Detail?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false))];
        }

        return new RemoteChoiceList(choices);
    }

    private static async Task<RemoteChoiceList> SearchAsync(GraphClient client, string? search, RemoteChoiceRequest? request, CancellationToken cancellationToken)
    {
        Uri address;
        if (request?.ContinuationToken is { } token)
        {
            address = GraphPaths.UnpackToken(token, SearchTokenOwner) is { } link && client.IsApiAddress(link)
                ? link
                : throw new StorageException(StorageErrorKind.Conflict, "The site list cannot be continued from this token; load it again.");
        }
        else
        {
            address = client.Resolve("sites?search=" + Uri.EscapeDataString(search ?? "*") + "&" + SiteSelect);
        }

        JsonElement page = await client.GetJsonAsync(address, "GET site search", null, GraphErrorContext.Connect, cancellationToken).ConfigureAwait(false);
        List<RemoteChoice> choices = [.. page.GetArray("value").Select(value => Choice(GraphJson.ReadSite(value)))];
        request?.Progress?.Report(choices.Count);
        Uri? next = client.ReadNextLink(page);
        return new RemoteChoiceList(choices, next is null ? null : GraphPaths.PackToken(SearchTokenOwner, next));
    }

    private static RemoteChoice Choice(GraphSite site) => new()
    {
        Value = site.Id,
        Label = site.Label,
        Detail = site.WebUrl,
    };
}

/// <summary>The folder browser of the OneDrive form and the resolution of pasted sharing links.</summary>
internal static class GraphFolderBrowser
{
    private const string FolderSelect = "id,name,folder,package,file,remoteItem,parentReference,webUrl,lastModifiedDateTime,fileSystemInfo,createdBy,lastModifiedBy,shared";

    /// <summary>One page of sub-folders of a tab or a folder.</summary>
    public static async Task<RemoteFolderPage> BrowseAsync(GraphClient client, RemoteFolderRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string source = request.Source;
        if (source is not (SubKindKeys.MyFiles or SubKindKeys.Shared or SubKindKeys.SharedLink))
        {
            throw StorageException.NotSupported("the folder source " + source);
        }

        ItemId owner;
        Uri address;
        if (request.Folder is { } folder)
        {
            if (!GraphIds.TryParse(new ItemId(folder.Id), out GraphRef reference))
            {
                throw StorageException.InvalidConfiguration(request.FieldKey, "the folder reference is not one of this service");
            }

            owner = reference.ToItemId();
            address = client.Resolve(reference.Path + "/children?$top=" + GraphConstants.MaxPageSize.ToString(System.Globalization.CultureInfo.InvariantCulture) + "&$select=" + FolderSelect);
        }
        else if (source == SubKindKeys.SharedLink)
        {
            // Reached by pasting a link only.
            return RemoteFolderPage.Empty;
        }
        else if (source == SubKindKeys.Shared)
        {
            owner = GraphIds.SharedRoot;
            address = client.Resolve("me/drive/sharedWithMe?allowexternal=true");
        }
        else
        {
            owner = new ItemId("@my-files");
            address = client.Resolve("me/drive/root/children?$top=" + GraphConstants.MaxPageSize.ToString(System.Globalization.CultureInfo.InvariantCulture) + "&$select=" + FolderSelect);
        }

        if (request.ContinuationToken is { } token)
        {
            address = GraphPaths.UnpackToken(token, owner) is { } link && client.IsApiAddress(link)
                ? link
                : throw new StorageException(StorageErrorKind.Conflict, "The folder list cannot be continued from this token; load it again.");
        }

        JsonElement page = await client.GetJsonAsync(address, "GET folders", owner, GraphErrorContext.Item, cancellationToken).ConfigureAwait(false);
        var folders = new List<RemoteFolderEntry>();
        foreach (JsonElement value in page.GetArray("value"))
        {
            if (GraphJson.IsDeleted(value))
            {
                continue;
            }

            StorageItem item = GraphJson.ReadItem(value, string.Empty, null);
            if (!item.IsFolder || !GraphIds.TryParse(item.Id, out GraphRef reference))
            {
                continue;
            }

            folders.Add(new RemoteFolderEntry
            {
                Link = new RemoteFolderLink
                {
                    Id = item.Id.Value,
                    Name = item.Name,
                    Source = source,
                    ContainerId = reference.DriveId,
                    WebUrl = item.WebUrl?.AbsoluteUri,
                },
                Owner = item.Owner,
                ModifiedUtc = item.ModifiedUtc,
            });
        }

        Uri? next = client.ReadNextLink(page);
        return new RemoteFolderPage(folders, next is null ? null : GraphPaths.PackToken(owner, next));
    }

    /// <summary>
    /// Resolves a pasted sharing link or web address of a folder through the shares API
    /// (<c>GET /shares/u!{base64url}/driveItem</c>), asking the service to grant the account lasting access.
    /// </summary>
    public static async Task<RemoteFolderLink> ResolveLinkAsync(GraphClient client, string fieldKey, string link, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string text = link.Trim();
        if (!Uri.TryCreate(text, UriKind.Absolute, out Uri? url) || url.Scheme is not ("https" or "http"))
        {
            throw StorageException.InvalidConfiguration(fieldKey, "the text is not a link of the service");
        }

        string shareId = "u!" + Base64Url.EncodeToString(Encoding.UTF8.GetBytes(text));
        using var request = new HttpRequestMessage(HttpMethod.Get, client.Resolve("shares/" + GraphPaths.Segment(shareId) + "/driveItem?$select=" + FolderSelect));
        request.Headers.TryAddWithoutValidation("Prefer", "redeemSharingLink");
        using HttpResponseMessage response = await client.SendRawAsync(request, anonymous: false, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            throw StorageException.InvalidConfiguration(fieldKey, "the text is not a sharing link of the service");
        }

        await client.EnsureSuccessAsync(response, "GET shared item", null, GraphErrorContext.Item, cancellationToken).ConfigureAwait(false);
        JsonElement value;
        Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            using JsonDocument document = await JsonDocument.ParseAsync(stream, default, cancellationToken).ConfigureAwait(false);
            value = document.RootElement.Clone();
        }

        StorageItem item = GraphJson.ReadItem(value, string.Empty, null);
        if (!item.IsFolder || !GraphIds.TryParse(item.Id, out GraphRef reference) || reference.DriveId.Length == 0)
        {
            throw StorageException.InvalidConfiguration(fieldKey, "the link does not lead to a folder");
        }

        return new RemoteFolderLink
        {
            Id = item.Id.Value,
            Name = item.Name,
            Source = SubKindKeys.SharedLink,
            ContainerId = reference.DriveId,
            WebUrl = item.WebUrl?.AbsoluteUri ?? url.AbsoluteUri,
        };
    }
}
