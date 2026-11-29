using System.Globalization;
using Drivio.Core.Storage;
using Drivio.Providers.OpenDrive.Api;

namespace Drivio.Providers.OpenDrive.Features;

/// <summary>
/// Share links of files and folders. An item has two kinds of link at the service: its own address, which
/// works for anyone while the item's access is public or hidden (API guide 4.8, 5.17), and one expiring link
/// with an expiry date and an optional use counter (API guide 4.1-4.2, 5.2-5.3).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><description>A link without an expiry is the item's address: the access is set to "hidden" (reachable
/// through the link, not listed publicly) unless it is public or hidden already. Its id is
/// <see cref="AccessLinkId"/>; revoking it makes the item private again.</description></item>
/// <item><description>A link with an expiry is the expiring link, valid to the end of the given day (the service
/// keeps a date). Its id is <see cref="ExpiringLinkId"/>. The service has no call to remove an expiring link;
/// revoking it resets it to a use counter of zero that is enforced, so it cannot be opened any more, and such
/// a link is no longer reported.</description></item>
/// </list>
/// Links are for anyone who has them and allow viewing and downloading; other audiences, edit links and
/// passwords are not offered.
/// </remarks>
internal sealed class OpenDriveShareLinks : IShareLinkOperations
{
    /// <summary>The id of the link that is the item's own address.</summary>
    public const string AccessLinkId = "access";

    /// <summary>The id of the item's expiring link.</summary>
    public const string ExpiringLinkId = "expiring";

    private const int Private = 0;
    private const int Hidden = 2;

    private static readonly ShareLinkSupport Supported = new()
    {
        WebLinks = false,
        ReadLinks = true,
        CreateLinks = true,
        RevokeLinks = true,
        Audiences = [ShareLinkAudience.Anyone],
        Roles = [ShareLinkRole.View],
        Expiration = true,
        ExpirationByDate = true,
        Password = false,
    };

    private readonly OpenDriveStorageProvider _provider;

    public OpenDriveShareLinks(OpenDriveStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public ShareLinkSupport Support => Supported;

    /// <inheritdoc />
    public async Task<ItemLinks> GetLinksAsync(ItemId item, CancellationToken cancellationToken)
    {
        OpenDriveApi api = _provider.Api;
        cancellationToken.ThrowIfCancellationRequested();
        var links = new List<ShareLink>();
        (OpenDriveItemType type, string id) = Require(item);
        if (type == OpenDriveItemType.File)
        {
            OdFile file = await api.FileInfoAsync(id, item, cancellationToken).ConfigureAwait(false) is { Trashed: not > 0 } live
                ? live
                : throw StorageException.NotFound(item);
            if (file.Access != Private && ToUri(file.Link) is { } address)
            {
                links.Add(AccessLink(address));
            }

            if (Usable(await api.FileExpiringLinkInfoAsync(id, item, cancellationToken).ConfigureAwait(false)) is { } expiring)
            {
                links.Add(expiring);
            }
        }
        else
        {
            OdFolder folder = await api.FolderInfoAsync(id, item, cancellationToken).ConfigureAwait(false) is { Trashed: not > 0 } live
                ? live
                : throw StorageException.NotFound(item);
            if (folder.Access != Private && ToUri(folder.Link) is { } address)
            {
                links.Add(AccessLink(address));
            }

            if (Usable(await api.FolderExpiringLinkInfoAsync(id, item, cancellationToken).ConfigureAwait(false)) is { } expiring)
            {
                links.Add(expiring);
            }
        }

        return new ItemLinks { WebUrl = null, ShareLinks = links };
    }

    /// <inheritdoc />
    public async Task<ShareLink> CreateShareLinkAsync(ItemId item, ShareLinkRequest? request, CancellationToken cancellationToken)
    {
        OpenDriveApi api = _provider.Api;
        cancellationToken.ThrowIfCancellationRequested();
        request ??= new ShareLinkRequest();
        if (request.Audience is not (ShareLinkAudience.Default or ShareLinkAudience.Anyone))
        {
            throw StorageException.NotSupported("share links for an audience other than anyone with the link");
        }

        if (request.Role is not (ShareLinkRole.Default or ShareLinkRole.View))
        {
            throw StorageException.NotSupported("share links that allow changes");
        }

        if (request.Password is not null)
        {
            throw StorageException.NotSupported("password-protected share links");
        }

        (OpenDriveItemType type, string id) = Require(item);
        if (request.ExpiresUtc is { } expires)
        {
            string date = expires.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (request.ReuseExisting)
            {
                OdExpiringLink? existing = type == OpenDriveItemType.File
                    ? await api.FileExpiringLinkInfoAsync(id, item, cancellationToken).ConfigureAwait(false)
                    : await api.FolderExpiringLinkInfoAsync(id, item, cancellationToken).ConfigureAwait(false);
                if (Usable(existing) is { } usable && string.Equals(existing!.Date, date, StringComparison.Ordinal))
                {
                    return usable;
                }
            }

            OdExpiringLink created = type == OpenDriveItemType.File
                ? await api.FileExpiringLinkAsync(id, date, 0, enforce: false, item, cancellationToken).ConfigureAwait(false)
                : await api.FolderExpiringLinkAsync(id, date, 0, enforce: false, item, cancellationToken).ConfigureAwait(false);
            return Usable(created) ?? throw new StorageException(StorageErrorKind.Unknown, "Creating an expiring link: the service answered no usable address.") { ItemId = item };
        }

        if (type == OpenDriveItemType.File)
        {
            OdFile file = await api.FileInfoAsync(id, item, cancellationToken).ConfigureAwait(false) is { Trashed: not > 0 } live
                ? live
                : throw StorageException.NotFound(item);
            if (!(request.ReuseExisting && file.Access != Private))
            {
                file = await api.SetFileAccessAsync(id, file.Access == Private ? Hidden : file.Access, item, cancellationToken).ConfigureAwait(false);
            }

            return AccessLink(ToUri(file.Link) ?? throw NoAddress(item));
        }
        else
        {
            OdFolder folder = await api.FolderInfoAsync(id, item, cancellationToken).ConfigureAwait(false) is { Trashed: not > 0 } live
                ? live
                : throw StorageException.NotFound(item);
            if (!(request.ReuseExisting && folder.Access != Private))
            {
                folder = await api.SetFolderAccessAsync(id, folder.Access == Private ? Hidden : folder.Access, item, cancellationToken).ConfigureAwait(false);
            }

            return AccessLink(ToUri(folder.Link) ?? throw NoAddress(item));
        }
    }

    /// <inheritdoc />
    public async Task RevokeShareLinkAsync(ItemId item, string? linkId, CancellationToken cancellationToken)
    {
        OpenDriveApi api = _provider.Api;
        cancellationToken.ThrowIfCancellationRequested();
        (OpenDriveItemType type, string id) = Require(item);
        try
        {
            if (string.Equals(linkId, ExpiringLinkId, StringComparison.Ordinal))
            {
                OdExpiringLink? existing = type == OpenDriveItemType.File
                    ? await api.FileExpiringLinkInfoAsync(id, item, cancellationToken).ConfigureAwait(false)
                    : await api.FolderExpiringLinkInfoAsync(id, item, cancellationToken).ConfigureAwait(false);
                if (Usable(existing) is null)
                {
                    return;
                }

                string today = _provider.Clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                _ = type == OpenDriveItemType.File
                    ? await api.FileExpiringLinkAsync(id, today, 0, enforce: true, item, cancellationToken).ConfigureAwait(false)
                    : await api.FolderExpiringLinkAsync(id, today, 0, enforce: true, item, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (linkId is not null && !string.Equals(linkId, AccessLinkId, StringComparison.Ordinal))
            {
                // Not a link of this provider: there is nothing to revoke.
                return;
            }

            if (type == OpenDriveItemType.File)
            {
                if (await api.FileInfoAsync(id, item, cancellationToken).ConfigureAwait(false) is { Access: not Private, Trashed: not > 0 })
                {
                    await api.SetFileAccessAsync(id, Private, item, cancellationToken).ConfigureAwait(false);
                }
            }
            else if (await api.FolderInfoAsync(id, item, cancellationToken).ConfigureAwait(false) is { Access: not Private, Trashed: not > 0 })
            {
                await api.SetFolderAccessAsync(id, Private, item, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            // The item is gone, and its links with it.
        }
    }

    private static ShareLink AccessLink(Uri address) => new()
    {
        Id = AccessLinkId,
        Url = address,
        Audience = ShareLinkAudience.Anyone,
        Role = ShareLinkRole.View,
    };

    /// <summary>The expiring link as a share link; <c>null</c> when there is none or it can no longer be opened.</summary>
    private ShareLink? Usable(OdExpiringLink? link)
    {
        if (link is null || ToUri(link.Url) is not { } address)
        {
            return null;
        }

        if (link.CounterEnforced && link.Counter >= link.CounterMax)
        {
            return null;
        }

        DateTimeOffset? expires = null;
        if (link.Date is { } date
            && DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime day))
        {
            expires = new DateTimeOffset(day.AddDays(1), TimeSpan.Zero);
            if (expires <= _provider.Clock.GetUtcNow())
            {
                return null;
            }
        }

        return new ShareLink
        {
            Id = ExpiringLinkId,
            Url = address,
            Audience = ShareLinkAudience.Anyone,
            Role = ShareLinkRole.View,
            ExpiresUtc = expires,
        };
    }

    private static Uri? ToUri(string? text) =>
        Uri.TryCreate(text, UriKind.Absolute, out Uri? uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) ? uri : null;

    private static (OpenDriveItemType Type, string Id) Require(ItemId item) =>
        OpenDriveIds.Parse(item) switch
        {
            (OpenDriveItemType.File, string id) => (OpenDriveItemType.File, id),
            (OpenDriveItemType.Folder, string id) when !OpenDriveIds.IsRoot(item) => (OpenDriveItemType.Folder, id),
            (OpenDriveItemType.Folder, _) => throw StorageException.NotSupported("sharing the root folder"),
            _ => throw StorageException.NotFound(item),
        };

    private static StorageException NoAddress(ItemId item) =>
        new(StorageErrorKind.Unknown, "Sharing an item: the service answered no address for it.") { ItemId = item };
}
