using System.Text.Json.Nodes;
using Drivio.Core.Storage;
using Drivio.Providers.Box.Api;

namespace Drivio.Providers.Box.Features;

/// <summary>
/// The web address of items and their shared link. The service keeps one shared link per item, addressed
/// through the item: creating sets it (or changes its settings - the address stays), revoking removes it.
/// </summary>
internal sealed class BoxShareLinks : IShareLinkOperations
{
    private readonly BoxStorageProvider _provider;

    public BoxShareLinks(BoxStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public ShareLinkSupport Support { get; } = new()
    {
        WebLinks = true,
        ReadLinks = true,
        CreateLinks = true,
        RevokeLinks = true,
        RevokeSingleLinkWithoutId = true,
        Audiences = [ShareLinkAudience.Anyone, ShareLinkAudience.Organization, ShareLinkAudience.ExistingAccess],
        Roles = [ShareLinkRole.View, ShareLinkRole.Edit],
        Expiration = true,
        Password = true,
    };

    /// <inheritdoc />
    public async Task<ItemLinks> GetLinksAsync(ItemId item, CancellationToken cancellationToken)
    {
        BoxRef reference = BoxIds.Parse(item, nameof(item));
        BoxStorageProvider.Connection connection = _provider.Require();
        cancellationToken.ThrowIfCancellationRequested();
        BoxItem current = await _provider.GetBoxItemAsync(connection, reference, "shared_link,url", "Reading the links of an item", cancellationToken).ConfigureAwait(false);
        StorageItem mapped = connection.Mapper.Map(current);
        return new ItemLinks
        {
            WebUrl = mapped.WebUrl,
            ShareLinks = ToShareLink(current.SharedLink) is { } link ? [link] : [],
        };
    }

    /// <inheritdoc />
    public async Task<ShareLink> CreateShareLinkAsync(ItemId item, ShareLinkRequest? request, CancellationToken cancellationToken)
    {
        BoxRef reference = BoxIds.Parse(item, nameof(item));
        request ??= new ShareLinkRequest();
        BoxStorageProvider.Connection connection = _provider.Require();
        cancellationToken.ThrowIfCancellationRequested();

        string? access = request.Audience switch
        {
            ShareLinkAudience.Default => null,
            ShareLinkAudience.Anyone => "open",
            ShareLinkAudience.Organization => "company",
            ShareLinkAudience.ExistingAccess => "collaborators",
            _ => throw StorageException.NotSupported("share link audience " + request.Audience),
        };

        if (request.Role == ShareLinkRole.Edit && reference.Type != BoxItemType.File)
        {
            throw StorageException.NotSupported("editable share links of folders");
        }

        if (request.Password is not null && request.Audience is not (ShareLinkAudience.Anyone or ShareLinkAudience.Default))
        {
            throw StorageException.NotSupported("a password on a share link that is not open to anyone");
        }

        if (request.ReuseExisting && request.Password is null && request.ExpiresUtc is null)
        {
            BoxItem current = await _provider.GetBoxItemAsync(connection, reference, "shared_link", "Reading the links of an item", cancellationToken).ConfigureAwait(false);
            if (ToShareLink(current.SharedLink) is { } existing
                && (request.Audience == ShareLinkAudience.Default || existing.Audience == request.Audience)
                && (request.Role == ShareLinkRole.Default || existing.Role == request.Role))
            {
                return existing;
            }
        }

        var link = new JsonObject();
        if (access is not null)
        {
            link["access"] = access;
        }

        if (request.Password is not null)
        {
            link["password"] = request.Password;
            link["access"] ??= "open";
        }

        if (request.ExpiresUtc is { } expires)
        {
            link["unshared_at"] = BoxMapper.FormatTime(expires);
        }

        if (request.Role != ShareLinkRole.Default)
        {
            var permissions = new JsonObject();
            if (request.Audience is ShareLinkAudience.Anyone or ShareLinkAudience.Organization or ShareLinkAudience.Default)
            {
                permissions["can_download"] = true;
            }

            if (reference.Type == BoxItemType.File)
            {
                permissions["can_edit"] = request.Role == ShareLinkRole.Edit;
            }

            if (permissions.Count > 0)
            {
                link["permissions"] = permissions;
            }
        }

        BoxItem updated = await connection.Http.SendAsync(
            HttpMethod.Put,
            _provider.Endpoints.ApiUri(reference.Path + "?fields=shared_link"),
            new JsonObject { ["shared_link"] = link },
            BoxJsonContext.Default.BoxItem,
            "Creating a share link",
            item,
            cancellationToken).ConfigureAwait(false);
        return ToShareLink(updated.SharedLink)
            ?? throw new StorageException(StorageErrorKind.Unknown, "The service answered without the shared link it was asked to create.") { ItemId = item };
    }

    /// <inheritdoc />
    public async Task RevokeShareLinkAsync(ItemId item, string? linkId, CancellationToken cancellationToken)
    {
        BoxRef reference = BoxIds.Parse(item, nameof(item));
        BoxStorageProvider.Connection connection = _provider.Require();
        cancellationToken.ThrowIfCancellationRequested();
        await connection.Http.SendAsync(
            HttpMethod.Put,
            _provider.Endpoints.ApiUri(reference.Path + "?fields=shared_link"),
            new JsonObject { ["shared_link"] = null },
            BoxJsonContext.Default.BoxItem,
            "Revoking a share link",
            item,
            cancellationToken).ConfigureAwait(false);
    }

    private static ShareLink? ToShareLink(BoxSharedLink? link)
    {
        if (link is null || !Uri.TryCreate(link.Url, UriKind.Absolute, out Uri? url))
        {
            return null;
        }

        return new ShareLink
        {
            Id = null,
            Url = url,
            Audience = (link.Access ?? link.EffectiveAccess) switch
            {
                "open" => ShareLinkAudience.Anyone,
                "company" => ShareLinkAudience.Organization,
                "collaborators" => ShareLinkAudience.ExistingAccess,
                _ => ShareLinkAudience.Default,
            },
            Role = link.Permissions?.CanEdit == true ? ShareLinkRole.Edit : ShareLinkRole.View,
            ExpiresUtc = link.UnsharedAt?.ToUniversalTime(),
            HasPassword = link.IsPasswordEnabled == true,
        };
    }
}
