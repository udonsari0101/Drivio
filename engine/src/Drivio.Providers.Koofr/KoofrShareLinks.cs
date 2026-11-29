using Drivio.Core.Storage;
using Drivio.Providers.Koofr.Api;

namespace Drivio.Providers.Koofr;

/// <summary>
/// Share links of Koofr items: the links of a place (<c>/api/v2/mounts/{id}/links</c>), filtered by the item's
/// path; a new link is created for a path and can carry a password (<c>password/set</c>) and an expiry
/// (<c>validity</c>); a link is revoked by deleting it.
/// </summary>
/// <remarks>
/// Koofr links open for anyone who has the address and allow viewing and downloading; other audiences and
/// roles are refused as not supported. The service's web interface has no documented per-item address, so
/// <see cref="ShareLinkSupport.WebLinks"/> is not offered.
/// </remarks>
internal sealed class KoofrShareLinks : IShareLinkOperations
{
    private readonly KoofrStorageProvider _provider;

    public KoofrShareLinks(KoofrStorageProvider provider)
    {
        _provider = provider;
    }

    /// <inheritdoc />
    public ShareLinkSupport Support { get; } = new()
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

    /// <inheritdoc />
    public async Task<ItemLinks> GetLinksAsync(ItemId item, CancellationToken cancellationToken)
    {
        (KoofrApi api, KoofrStorageProvider.Connection connection) = _provider.Enter(cancellationToken);
        KoofrHandle handle = await ExistingAsync(api, connection, item, cancellationToken).ConfigureAwait(false);
        if (handle.IsVirtualRoot)
        {
            return new ItemLinks();
        }

        List<KoofrLink> links = await api.GetLinksAsync(handle.MountId!, cancellationToken).ConfigureAwait(false);
        return new ItemLinks { ShareLinks = links.Where(link => Matches(link, handle)).Select(Map).OfType<ShareLink>().ToList() };
    }

    /// <inheritdoc />
    public async Task<ShareLink> CreateShareLinkAsync(ItemId item, ShareLinkRequest? request, CancellationToken cancellationToken)
    {
        request ??= new ShareLinkRequest();
        if (request.Audience is not (ShareLinkAudience.Default or ShareLinkAudience.Anyone))
        {
            throw StorageException.NotSupported("Koofr links for the audience " + request.Audience);
        }

        if (request.Role is not (ShareLinkRole.Default or ShareLinkRole.View))
        {
            throw StorageException.NotSupported("Koofr links with the role " + request.Role);
        }

        (KoofrApi api, KoofrStorageProvider.Connection connection) = _provider.Enter(cancellationToken);
        KoofrHandle handle = await ExistingAsync(api, connection, item, cancellationToken).ConfigureAwait(false);
        if (handle.IsVirtualRoot)
        {
            throw StorageException.AccessDenied("share the list of Koofr places", item);
        }

        bool plain = request.Password is null && request.ExpiresUtc is null;
        if (request.ReuseExisting && plain)
        {
            List<KoofrLink> existing = await api.GetLinksAsync(handle.MountId!, cancellationToken).ConfigureAwait(false);
            foreach (KoofrLink candidate in existing)
            {
                if (Matches(candidate, handle) && candidate.HasPassword != true && KoofrStorageProvider.FromMilliseconds(candidate.ValidTo) is null && Map(candidate) is { } reused)
                {
                    return reused;
                }
            }
        }

        KoofrLink link = await api.CreateLinkAsync(handle.MountId!, handle.Path, item, cancellationToken).ConfigureAwait(false);
        string linkId = link.Id ?? throw new StorageException(StorageErrorKind.Transient, "Koofr created a link without an id.") { ItemId = item };
        if (request.Password is { Length: > 0 } password)
        {
            link = await api.SetLinkPasswordAsync(handle.MountId!, linkId, password, item, cancellationToken).ConfigureAwait(false);
        }

        if (request.ExpiresUtc is { } expires)
        {
            link = await api.SetLinkValidityAsync(handle.MountId!, linkId, null, expires.ToUnixTimeMilliseconds(), item, cancellationToken).ConfigureAwait(false);
        }

        link.Id ??= linkId;
        return Map(link) ?? throw new StorageException(StorageErrorKind.Transient, "Koofr created a link without an address.") { ItemId = item };
    }

    /// <inheritdoc />
    public async Task RevokeShareLinkAsync(ItemId item, string? linkId, CancellationToken cancellationToken)
    {
        (KoofrApi api, KoofrStorageProvider.Connection connection) = _provider.Enter(cancellationToken);
        KoofrHandle handle = KoofrStorageProvider.Resolve(item, connection, nameof(item));
        if (handle.IsVirtualRoot)
        {
            return;
        }

        if (linkId is not null)
        {
            await api.DeleteLinkAsync(handle.MountId!, linkId, item, cancellationToken).ConfigureAwait(false);
            return;
        }

        List<KoofrLink> links = await api.GetLinksAsync(handle.MountId!, cancellationToken).ConfigureAwait(false);
        foreach (KoofrLink link in links)
        {
            if (Matches(link, handle) && link.Id is { Length: > 0 } id)
            {
                await api.DeleteLinkAsync(handle.MountId!, id, item, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<KoofrHandle> ExistingAsync(KoofrApi api, KoofrStorageProvider.Connection connection, ItemId item, CancellationToken cancellationToken)
    {
        KoofrHandle handle = KoofrStorageProvider.Resolve(item, connection, nameof(item));
        StorageItem current = await _provider.StatAsync(api, connection, handle, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        return KoofrHandle.TryParse(current.Id, out KoofrHandle stored) ? stored : handle;
    }

    private static bool Matches(KoofrLink link, KoofrHandle handle) =>
        link.Path is { } path
        && (link.MountId is null || string.Equals(link.MountId, handle.MountId, StringComparison.Ordinal))
        && string.Equals(StoragePath.Parse(path).Value, handle.Path, StringComparison.OrdinalIgnoreCase);

    private static ShareLink? Map(KoofrLink link)
    {
        string? address = !string.IsNullOrWhiteSpace(link.Url) ? link.Url : link.ShortUrl;
        if (!Uri.TryCreate(address, UriKind.Absolute, out Uri? url) || (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp))
        {
            return null;
        }

        return new ShareLink
        {
            Id = link.Id,
            Url = url,
            Audience = ShareLinkAudience.Anyone,
            Role = ShareLinkRole.View,
            ExpiresUtc = KoofrStorageProvider.FromMilliseconds(link.ValidTo),
            HasPassword = link.HasPassword ?? false,
        };
    }
}
