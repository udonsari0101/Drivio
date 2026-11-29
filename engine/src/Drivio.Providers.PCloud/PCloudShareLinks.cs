using System.Globalization;
using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.PCloud;

/// <summary>
/// Public links: <c>getfilepublink</c> / <c>getfolderpublink</c> create one (optionally with an expiry and
/// a password), <c>listpublinks</c> reads the account's links, <c>deletepublink</c> revokes one. A public link
/// opens the item for anyone who has it, to view and download.
/// </summary>
internal sealed class PCloudShareLinks : IShareLinkOperations
{
    private static readonly ShareLinkSupport SupportValue = new()
    {
        WebLinks = false,
        ReadLinks = true,
        CreateLinks = true,
        RevokeLinks = true,
        Audiences = [ShareLinkAudience.Anyone],
        Roles = [ShareLinkRole.View],
        Expiration = true,
        Password = true,
    };

    private readonly PCloudStorageProvider _provider;

    public PCloudShareLinks(PCloudStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public ShareLinkSupport Support => SupportValue;

    /// <inheritdoc />
    public async Task<ItemLinks> GetLinksAsync(ItemId item, CancellationToken cancellationToken)
    {
        PCloudApi api = _provider.Api;
        cancellationToken.ThrowIfCancellationRequested();
        (bool isFolder, long id) = PCloudStorageProvider.ParseId(item);
        await EnsureExistsAsync(api, item, isFolder, id, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<PublicLink> links = await ListAsync(api, cancellationToken).ConfigureAwait(false);
        return new ItemLinks
        {
            ShareLinks = [.. links.Where(link => link.IsFolder == isFolder && link.ItemId == id).Select(link => link.Link)],
        };
    }

    /// <inheritdoc />
    public async Task<ShareLink> CreateShareLinkAsync(ItemId item, ShareLinkRequest? request, CancellationToken cancellationToken)
    {
        PCloudApi api = _provider.Api;
        cancellationToken.ThrowIfCancellationRequested();
        request ??= new ShareLinkRequest();
        if (request.Audience is not (ShareLinkAudience.Default or ShareLinkAudience.Anyone))
        {
            throw StorageException.NotSupported("share links for audience " + request.Audience);
        }

        if (request.Role is not (ShareLinkRole.Default or ShareLinkRole.View))
        {
            throw StorageException.NotSupported("share links with role " + request.Role);
        }

        (bool isFolder, long id) = PCloudStorageProvider.ParseId(item);
        if (request.ReuseExisting && request.Password is null && request.ExpiresUtc is null)
        {
            IReadOnlyList<PublicLink> existing = await ListAsync(api, cancellationToken).ConfigureAwait(false);
            if (existing.FirstOrDefault(link => link.IsFolder == isFolder && link.ItemId == id && link.Link.ExpiresUtc is null) is { } reuse)
            {
                return reuse.Link;
            }
        }

        var query = new PCloudQuery().Add(isFolder ? "folderid" : "fileid", id);
        if (request.ExpiresUtc is { } expires)
        {
            query.Add("expire", PCloudJson.ToUnix(expires));
        }

        if (request.Password is { Length: > 0 } password)
        {
            query.Add("linkpassword", password);
        }

        string method = isFolder ? "getfolderpublink" : "getfilepublink";
        JsonElement answer = await api.CallAsync(method, query, cancellationToken, item).ConfigureAwait(false);
        Uri url = ReadUrl(answer, method);
        return new ShareLink
        {
            Id = PCloudJson.GetInt64(answer, "linkid")?.ToString(CultureInfo.InvariantCulture),
            Url = url,
            Audience = ShareLinkAudience.Anyone,
            Role = ShareLinkRole.View,
            ExpiresUtc = request.ExpiresUtc,
            HasPassword = request.Password is { Length: > 0 },
        };
    }

    /// <inheritdoc />
    public async Task RevokeShareLinkAsync(ItemId item, string? linkId, CancellationToken cancellationToken)
    {
        PCloudApi api = _provider.Api;
        cancellationToken.ThrowIfCancellationRequested();
        (bool isFolder, long id) = PCloudStorageProvider.ParseId(item);
        IEnumerable<long> targets;
        if (linkId is null)
        {
            // Every link of the item.
            IReadOnlyList<PublicLink> links = await ListAsync(api, cancellationToken).ConfigureAwait(false);
            targets = [.. links.Where(link => link.IsFolder == isFolder && link.ItemId == id).Select(link => link.LinkId)];
        }
        else if (long.TryParse(linkId, NumberStyles.None, CultureInfo.InvariantCulture, out long number))
        {
            targets = [number];
        }
        else
        {
            return;
        }

        foreach (long target in targets)
        {
            try
            {
                await api.CallAsync("deletepublink", new PCloudQuery().Add("linkid", target), cancellationToken, item).ConfigureAwait(false);
            }
            catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
            {
                // "Invalid or already deleted link."
            }
        }
    }

    private static async Task EnsureExistsAsync(PCloudApi api, ItemId item, bool isFolder, long id, CancellationToken cancellationToken)
    {
        if (isFolder)
        {
            await PCloudStorageProvider.ListFolderAsync(api, id, foldersOnly: true, withContents: false, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await PCloudStorageProvider.StatAsync(api, id, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<IReadOnlyList<PublicLink>> ListAsync(PCloudApi api, CancellationToken cancellationToken)
    {
        JsonElement answer = await api.CallAsync("listpublinks", null, cancellationToken).ConfigureAwait(false);
        var links = new List<PublicLink>();
        if (PCloudJson.Get(answer, "publinks") is not { ValueKind: JsonValueKind.Array } list)
        {
            return links;
        }

        foreach (JsonElement element in list.EnumerateArray())
        {
            if (PCloudJson.GetInt64(element, "linkid") is not { } linkId
                || PCloudJson.Get(element, "metadata") is not { } metadata
                || PCloudEntry.Parse(metadata) is not { } target
                || PCloudJson.GetString(element, "link") is not { } text
                || !Uri.TryCreate(text, UriKind.Absolute, out Uri? url))
            {
                continue;
            }

            links.Add(new PublicLink(linkId, target.IsFolder, target.Id, new ShareLink
            {
                Id = linkId.ToString(CultureInfo.InvariantCulture),
                Url = url,
                Audience = ShareLinkAudience.Anyone,
                Role = ShareLinkRole.View,
                ExpiresUtc = PCloudJson.GetTime(element, "expires"),
            }));
        }

        return links;
    }

    private static Uri ReadUrl(JsonElement answer, string method) =>
        PCloudJson.GetString(answer, "link") is { } text && Uri.TryCreate(text, UriKind.Absolute, out Uri? url)
            ? url
            : throw new StorageException(StorageErrorKind.Transient, $"pCloud {method}: the answer has no link.") { ProviderCode = "invalid.response" };

    private sealed record PublicLink(long LinkId, bool IsFolder, long ItemId, ShareLink Link);
}
