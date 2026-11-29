using System.Xml.Linq;
using Drivio.Core.Storage;
using Drivio.Providers.SugarSync.Http;
using Drivio.Providers.SugarSync.Xml;

namespace Drivio.Providers.SugarSync.Features;

/// <summary>
/// Public links of files: one link per file that anyone can open, switched on and off through the file
/// resource (<c>publicLink enabled</c>). Folders have no public link. The service names the largest file a link
/// may be made for in the user resource; larger files are refused before anything is sent.
/// </summary>
internal sealed class SugarSyncShareLinks : IShareLinkOperations
{
    private readonly SugarSyncStorageProvider _provider;

    public SugarSyncShareLinks(SugarSyncStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public ShareLinkSupport Support { get; } = new()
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

    /// <inheritdoc />
    public async Task<ItemLinks> GetLinksAsync(ItemId item, CancellationToken cancellationToken)
    {
        SugarSyncStorageProvider.Connection connection = _provider.Require();
        SugarSyncHandle handle = SugarSyncHandle.Parse(item);
        cancellationToken.ThrowIfCancellationRequested();
        if (handle.IsFolder)
        {
            return new ItemLinks();
        }

        SsFile file = await ReadFileAsync(connection, handle, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        return new ItemLinks { ShareLinks = ToLink(file) is { } link ? [link] : [] };
    }

    /// <inheritdoc />
    public async Task<ShareLink> CreateShareLinkAsync(ItemId item, ShareLinkRequest? request, CancellationToken cancellationToken)
    {
        SugarSyncStorageProvider.Connection connection = _provider.Require();
        SugarSyncHandle handle = SugarSyncHandle.Parse(item);
        request ??= new ShareLinkRequest();
        cancellationToken.ThrowIfCancellationRequested();
        if (handle.IsFolder)
        {
            throw StorageException.NotSupported("a public link of a folder");
        }

        if (request.Audience is not (ShareLinkAudience.Default or ShareLinkAudience.Anyone)
            || request.Role is not (ShareLinkRole.Default or ShareLinkRole.View)
            || request.ExpiresUtc is not null
            || request.Password is not null)
        {
            throw StorageException.NotSupported("a public link other than one anyone with the link can view");
        }

        SsFile file = await ReadFileAsync(connection, handle, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        if (ToLink(file) is { } existing && request.ReuseExisting)
        {
            return existing;
        }

        if (connection.User.MaximumPublicLinkSize is > 0 and long limit && file.Size is { } size && size > limit)
        {
            throw StorageException.TooLarge(size, limit);
        }

        await SetAsync(connection, handle, enabled: true, cancellationToken).ConfigureAwait(false);
        SsFile updated = await ReadFileAsync(connection, handle, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        return ToLink(updated) ?? throw new StorageException(StorageErrorKind.Unknown, "The service switched the public link on but names no address for it.") { ItemId = item };
    }

    /// <inheritdoc />
    public async Task RevokeShareLinkAsync(ItemId item, string? linkId, CancellationToken cancellationToken)
    {
        SugarSyncStorageProvider.Connection connection = _provider.Require();
        SugarSyncHandle handle = SugarSyncHandle.Parse(item);
        cancellationToken.ThrowIfCancellationRequested();
        if (handle.IsFolder)
        {
            return;
        }

        SsFile? file = await ReadFileAsync(connection, handle, cancellationToken).ConfigureAwait(false);
        if (file is null || !file.PublicLinkEnabled)
        {
            return;
        }

        await SetAsync(connection, handle, enabled: false, cancellationToken).ConfigureAwait(false);
    }

    private static ShareLink? ToLink(SsFile file) =>
        file.PublicLinkEnabled && Uri.TryCreate(file.PublicLinkUrl, UriKind.Absolute, out Uri? url) && (url.Scheme == Uri.UriSchemeHttps || url.Scheme == Uri.UriSchemeHttp)
            ? new ShareLink { Id = null, Url = url, Audience = ShareLinkAudience.Anyone, Role = ShareLinkRole.View }
            : null;

    private static async Task SetAsync(SugarSyncStorageProvider.Connection connection, SugarSyncHandle handle, bool enabled, CancellationToken cancellationToken)
    {
        await connection.Client.SendAndCloseAsync(
            new SugarSyncRequest
            {
                Method = HttpMethod.Put,
                Uri = connection.Endpoints.Resolve(handle.Path),
                Operation = enabled ? "Switching a public link on" : "Switching a public link off",
                Item = handle.ToItemId(),
                Accept = enabled ? [] : [404],
                Content = SugarSyncClient.Xml(SugarSyncXml.PublicLink(enabled)),
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads the file resource; <c>null</c> when the file does not exist.</summary>
    private static async Task<SsFile?> ReadFileAsync(SugarSyncStorageProvider.Connection connection, SugarSyncHandle handle, CancellationToken cancellationToken)
    {
        const string Operation = "Reading a file";
        using HttpResponseMessage response = await connection.Client.SendAsync(
            new SugarSyncRequest
            {
                Method = HttpMethod.Get,
                Uri = connection.Endpoints.Resolve(handle.Path),
                Operation = Operation,
                Item = handle.ToItemId(),
                Accept = [404],
            },
            cancellationToken).ConfigureAwait(false);
        if ((int)response.StatusCode == 404)
        {
            return null;
        }

        XDocument document = await SugarSyncClient.ReadXmlAsync(response, Operation, cancellationToken).ConfigureAwait(false);
        return SugarSyncXml.ReadFile(document, Operation);
    }
}
