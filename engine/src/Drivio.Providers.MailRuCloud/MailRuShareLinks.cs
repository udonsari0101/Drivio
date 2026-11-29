using System.Text;
using Drivio.Core.Storage;
using Drivio.Providers.MailRuCloud.Api;

namespace Drivio.Providers.MailRuCloud;

/// <summary>
/// Links of Mail.ru Cloud items: the address in the web interface (<c>{cloud}home/{path}</c>) and the item's
/// public link (<c>{cloud}public/{link id}</c>).
/// </summary>
/// <remarks>
/// That files and folders can be shared through a public link, and the public-link address form, are public
/// (the service's help pages; rclone's <c>PublicLinkURL</c>). An item has at most one public link: anyone who
/// has it can view and download, without expiry or password. The requests are <i>inferred</i> from the web
/// client: <c>POST file/publish</c> (<c>home</c>) answers the link id, <c>POST file/unpublish</c>
/// (<c>weblink</c>) withdraws it, and item documents carry the id as <c>weblink</c>. The web-interface address
/// form is the one the service's own pages use (inferred).
/// </remarks>
internal sealed class MailRuShareLinks : IShareLinkOperations
{
    private readonly MailRuStorageProvider _provider;

    public MailRuShareLinks(MailRuStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public ShareLinkSupport Support { get; } = new()
    {
        WebLinks = true,
        ReadLinks = true,
        CreateLinks = true,
        RevokeLinks = true,
        Audiences = [ShareLinkAudience.Anyone],
        Roles = [ShareLinkRole.View],
    };

    /// <inheritdoc />
    public async Task<ItemLinks> GetLinksAsync(ItemId item, CancellationToken cancellationToken)
    {
        (MailRuApi api, _) = _provider.Enter(cancellationToken);
        string path = MailRuPath.FromId(item, nameof(item));
        if (path == MailRuPath.Root)
        {
            return new ItemLinks { WebUrl = api.Endpoints.WebAddress(path) };
        }

        MailRuItem document = await api.GetItemAsync(path, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        return new ItemLinks
        {
            WebUrl = api.Endpoints.WebAddress(path),
            ShareLinks = string.IsNullOrEmpty(document.Weblink) ? [] : [ToLink(api, document.Weblink)],
        };
    }

    /// <inheritdoc />
    public async Task<ShareLink> CreateShareLinkAsync(ItemId item, ShareLinkRequest? request, CancellationToken cancellationToken)
    {
        (MailRuApi api, _) = _provider.Enter(cancellationToken);
        string path = MailRuPath.FromId(item, nameof(item));
        request ??= new ShareLinkRequest();
        if (request.Audience is not (ShareLinkAudience.Default or ShareLinkAudience.Anyone))
        {
            throw StorageException.NotSupported("a Mail.ru Cloud link for another audience than anyone with the link");
        }

        if (request.Role is not (ShareLinkRole.Default or ShareLinkRole.View))
        {
            throw StorageException.NotSupported("a Mail.ru Cloud link that allows changes");
        }

        if (request.ExpiresUtc is not null || request.Password is not null)
        {
            throw StorageException.NotSupported("an expiry or a password on a Mail.ru Cloud link");
        }

        if (path == MailRuPath.Root)
        {
            throw StorageException.NotSupported("a public link of the whole Mail.ru Cloud account");
        }

        MailRuItem document = await api.GetItemAsync(path, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        if (request.ReuseExisting && !string.IsNullOrEmpty(document.Weblink))
        {
            return ToLink(api, document.Weblink);
        }

        using MailRuResult result = await api.PublishAsync(path, cancellationToken).ConfigureAwait(false);
        if (!result.Ok)
        {
            throw result.IsNotFound ? StorageException.NotFound(item) : result.ToException("file/publish", item);
        }

        string? weblink = await MailRuApi.ReadBodyTextAsync(result.Response!, "file/publish", cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(weblink)
            ? throw StorageException.Transient("Mail.ru Cloud file/publish answered without a link.")
            : ToLink(api, weblink.Trim());
    }

    /// <inheritdoc />
    public async Task RevokeShareLinkAsync(ItemId item, string? linkId, CancellationToken cancellationToken)
    {
        (MailRuApi api, _) = _provider.Enter(cancellationToken);
        string path = MailRuPath.FromId(item, nameof(item));
        string? weblink = linkId;
        if (string.IsNullOrEmpty(weblink))
        {
            if (path == MailRuPath.Root)
            {
                return;
            }

            MailRuItem? document = await api.GetItemAsync(path, cancellationToken).ConfigureAwait(false);
            weblink = document?.Weblink;
            if (string.IsNullOrEmpty(weblink))
            {
                return;
            }
        }

        using MailRuResult result = await api.UnpublishAsync(weblink, cancellationToken).ConfigureAwait(false);
        if (!result.Ok && !result.IsNotFound)
        {
            throw result.ToException("file/unpublish", item);
        }
    }

    private static ShareLink ToLink(MailRuApi api, string weblink)
    {
        var escaped = new StringBuilder();
        foreach (string segment in weblink.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (escaped.Length > 0)
            {
                escaped.Append('/');
            }

            escaped.Append(Uri.EscapeDataString(segment));
        }

        return new ShareLink
        {
            Id = weblink,
            Url = new Uri(api.Endpoints.PublicLinks, escaped.ToString()),
            Audience = ShareLinkAudience.Anyone,
            Role = ShareLinkRole.View,
        };
    }
}
