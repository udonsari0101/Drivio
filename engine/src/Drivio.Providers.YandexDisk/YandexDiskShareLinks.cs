using Drivio.Core.Storage;
using Drivio.Providers.YandexDisk.Api;

namespace Drivio.Providers.YandexDisk;

/// <summary>
/// Share links through publishing: a published item has one public address (<c>public_url</c>) that anyone
/// with it can open to view and download. Publishing creates it, unpublishing revokes it; publishing again after
/// unpublishing gives a new address.
/// </summary>
/// <remarks>
/// Expiry, password and per-person access exist only for organisation accounts and are not offered here; a
/// request for them fails with <see cref="StorageErrorKind.NotSupported"/>. Thread-safe; follows the provider's
/// failure rules.
/// </remarks>
internal sealed class YandexDiskShareLinks : IShareLinkOperations
{
    private const string LinkFields = "path,type,public_url,public_key";

    private static readonly ShareLinkSupport Supported = new()
    {
        WebLinks = false,
        ReadLinks = true,
        CreateLinks = true,
        RevokeLinks = true,
        RevokeSingleLinkWithoutId = true,
        Audiences = [ShareLinkAudience.Anyone],
        Roles = [ShareLinkRole.View],
        Expiration = false,
        Password = false,
    };

    private readonly YandexDiskStorageProvider _provider;

    public YandexDiskShareLinks(YandexDiskStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public ShareLinkSupport Support => Supported;

    /// <inheritdoc />
    public async Task<ItemLinks> GetLinksAsync(ItemId item, CancellationToken cancellationToken)
    {
        _provider.Enter(cancellationToken);
        string path = YandexPath.FromId(item, nameof(item));
        YandexResource resource = await _provider.StatResourceAsync(path, LinkFields, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(item);
        return new ItemLinks { ShareLinks = ToLink(resource) is { } link ? [link] : [] };
    }

    /// <inheritdoc />
    public async Task<ShareLink> CreateShareLinkAsync(ItemId item, ShareLinkRequest? request, CancellationToken cancellationToken)
    {
        _provider.Enter(cancellationToken);
        string path = YandexPath.FromId(item, nameof(item));
        request ??= new ShareLinkRequest();
        if (request.Audience is not (ShareLinkAudience.Default or ShareLinkAudience.Anyone))
        {
            throw StorageException.NotSupported("a share link for an audience other than anyone with the link");
        }

        if (request.Role is not (ShareLinkRole.Default or ShareLinkRole.View))
        {
            throw StorageException.NotSupported("a share link that allows changes");
        }

        if (request.ExpiresUtc is not null)
        {
            throw StorageException.NotSupported("a share link with an expiry time");
        }

        if (request.Password is not null)
        {
            throw StorageException.NotSupported("a share link with a password");
        }

        if (path == YandexPath.DiskRoot)
        {
            throw StorageException.AccessDenied("publishing the root of the drive", item);
        }

        YandexResource current = await _provider.StatResourceAsync(path, LinkFields, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(item);
        if (ToLink(current) is { } existing)
        {
            if (request.ReuseExisting)
            {
                return existing;
            }

            // One address per item: a new one needs the old one withdrawn first.
            await SendAsync("resources/unpublish", path, YandexOperationKind.Unpublish, item, cancellationToken).ConfigureAwait(false);
        }

        await SendAsync("resources/publish", path, YandexOperationKind.Publish, item, cancellationToken).ConfigureAwait(false);
        YandexResource published = await _provider.StatResourceAsync(path, LinkFields, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(item);
        return ToLink(published)
            ?? throw new StorageException(StorageErrorKind.Transient, "The item was published, but its public address cannot be read yet.") { ItemId = item };
    }

    /// <inheritdoc />
    public async Task RevokeShareLinkAsync(ItemId item, string? linkId, CancellationToken cancellationToken)
    {
        _provider.Enter(cancellationToken);
        string path = YandexPath.FromId(item, nameof(item));
        if (linkId is not null)
        {
            // Links are addressed through their item; the only id ever handed out is none.
            throw new ArgumentException("Yandex Disk links are addressed through their item; the link id must be null.", nameof(linkId));
        }

        await SendAsync("resources/unpublish", path, YandexOperationKind.Unpublish, item, cancellationToken).ConfigureAwait(false);
    }

    private static ShareLink? ToLink(YandexResource resource) =>
        resource.PublicUrl is { Length: > 0 } text && Uri.TryCreate(text, UriKind.Absolute, out Uri? url)
            ? new ShareLink { Url = url, Audience = ShareLinkAudience.Anyone, Role = ShareLinkRole.View }
            : null;

    private async Task SendAsync(string endpoint, string path, YandexOperationKind operation, ItemId item, CancellationToken cancellationToken)
    {
        YandexDiskApi api = _provider.Api;
        using HttpRequestMessage request = YandexDiskApi.NewRequest(HttpMethod.Put, api.Endpoint(endpoint, ("path", path)));
        using HttpResponseMessage response = await api.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw await api.FailureAsync(response, operation, item, cancellationToken).ConfigureAwait(false);
        }
    }
}
