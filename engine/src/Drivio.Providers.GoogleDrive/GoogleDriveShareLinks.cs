using Drivio.Core.Storage;

namespace Drivio.Providers.GoogleDrive;

/// <summary>
/// Links of Drive items. The web address is the item's <c>webViewLink</c>; a share link is that same address
/// opened up by a permission of type <c>anyone</c> (anyone with the link) or <c>domain</c> (the account's
/// organisation, Google Workspace only) that is not discoverable. Revoking a link deletes its permission.
/// "Existing access" hands out the web address without changing any permission.
/// </summary>
internal sealed class GoogleDriveShareLinks : IShareLinkOperations
{
    private readonly GoogleDriveStorageProvider _owner;

    public GoogleDriveShareLinks(GoogleDriveStorageProvider owner) => _owner = owner;

    /// <inheritdoc />
    public ShareLinkSupport Support
    {
        get
        {
            DriveConnection? connection = _owner.ConnectionOrNull;
            bool write = _owner.Info.Can(ProviderCapabilities.Write);
            return new ShareLinkSupport
            {
                WebLinks = true,
                ReadLinks = true,
                CreateLinks = write,
                RevokeLinks = write,
                Audiences = connection?.Business == true
                    ? [ShareLinkAudience.Anyone, ShareLinkAudience.Organization, ShareLinkAudience.ExistingAccess]
                    : [ShareLinkAudience.Anyone, ShareLinkAudience.ExistingAccess],
                Roles = [ShareLinkRole.View, ShareLinkRole.Edit],
                Expiration = false,
                Password = false,
            };
        }
    }

    /// <inheritdoc />
    public async Task<ItemLinks> GetLinksAsync(ItemId item, CancellationToken cancellationToken)
    {
        _ = _owner.Root;
        cancellationToken.ThrowIfCancellationRequested();
        (DriveFile file, Uri web) = await GetFileAsync(item, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<DrivePermission> permissions = await ListPermissionsAsync(file.Id!, item, cancellationToken).ConfigureAwait(false);
        return new ItemLinks
        {
            WebUrl = web,
            ShareLinks = [.. permissions.Where(IsLinkPermission).Select(permission => ToLink(permission, web))],
        };
    }

    /// <inheritdoc />
    public async Task<ShareLink> CreateShareLinkAsync(ItemId item, ShareLinkRequest? request, CancellationToken cancellationToken)
    {
        DriveConnection connection = _owner.Connection;
        cancellationToken.ThrowIfCancellationRequested();
        request ??= new ShareLinkRequest();
        if (request.Password is not null)
        {
            throw StorageException.NotSupported("password-protected share links");
        }

        if (request.ExpiresUtc is not null)
        {
            throw StorageException.NotSupported("share links with an expiry time");
        }

        (DriveFile file, Uri web) = await GetFileAsync(item, cancellationToken).ConfigureAwait(false);
        ShareLinkRole role = request.Role == ShareLinkRole.Default ? ShareLinkRole.View : request.Role;
        ShareLinkAudience audience = request.Audience == ShareLinkAudience.Default ? ShareLinkAudience.Anyone : request.Audience;
        if (audience == ShareLinkAudience.ExistingAccess)
        {
            return new ShareLink { Url = web, Audience = ShareLinkAudience.ExistingAccess, Role = role };
        }

        string? domain = null;
        if (audience == ShareLinkAudience.Organization)
        {
            int at = connection.AccountEmail?.IndexOf('@', StringComparison.Ordinal) ?? -1;
            if (!connection.Business || at <= 0)
            {
                throw StorageException.NotSupported("share links for an organisation (Google Workspace accounts only)");
            }

            domain = connection.AccountEmail![(at + 1)..];
        }

        if (!_owner.Info.Can(ProviderCapabilities.Write))
        {
            throw StorageException.ReadOnly("the drive's permissions only allow reading");
        }

        string type = audience == ShareLinkAudience.Organization ? "domain" : "anyone";
        string driveRole = role == ShareLinkRole.Edit ? "writer" : "reader";
        if (request.ReuseExisting)
        {
            foreach (DrivePermission existing in await ListPermissionsAsync(file.Id!, item, cancellationToken).ConfigureAwait(false))
            {
                if (string.Equals(existing.Type, type, StringComparison.Ordinal)
                    && string.Equals(existing.Role, driveRole, StringComparison.Ordinal)
                    && (domain is null || string.Equals(existing.Domain, domain, StringComparison.OrdinalIgnoreCase)))
                {
                    return ToLink(existing, web);
                }
            }
        }

        var body = new DrivePermissionWrite { Type = type, Role = driveRole, Domain = domain, AllowFileDiscovery = false };
        DrivePermission created = await _owner.Api.SendJsonAsync(
            new DriveRequest
            {
                Method = HttpMethod.Post,
                Uri = _owner.Api.Api(
                    "files/" + file.Id + "/permissions",
                    new DriveQueryString().Add("supportsAllDrives", true).Add("sendNotificationEmail", false).Add("fields", DriveFields.Permission)),
                Operation = "Creating a share link",
                Content = () => DriveApi.Json(body, DriveJsonContext.Default.DrivePermissionWrite),
                FileIds = [file.Id!],
                Item = item,
            },
            DriveJsonContext.Default.DrivePermission,
            cancellationToken).ConfigureAwait(false);
        return ToLink(created, web);
    }

    /// <inheritdoc />
    public async Task RevokeShareLinkAsync(ItemId item, string? linkId, CancellationToken cancellationToken)
    {
        _ = _owner.Root;
        cancellationToken.ThrowIfCancellationRequested();
        if (!_owner.Info.Can(ProviderCapabilities.Write))
        {
            throw StorageException.ReadOnly("the drive's permissions only allow reading");
        }

        (DriveFile file, _) = await GetFileAsync(item, cancellationToken).ConfigureAwait(false);
        IEnumerable<string> ids = linkId is not null
            ? [linkId]
            : (await ListPermissionsAsync(file.Id!, item, cancellationToken).ConfigureAwait(false)).Where(IsLinkPermission).Select(permission => permission.Id!);
        foreach (string id in ids)
        {
            if (!DriveHandle.IsValidFileId(id))
            {
                continue;
            }

            await _owner.Api.SendAsync(
                new DriveRequest
                {
                    Method = HttpMethod.Delete,
                    Uri = _owner.Api.Api("files/" + file.Id + "/permissions/" + id, new DriveQueryString().Add("supportsAllDrives", true)),
                    Operation = "Revoking a share link",
                    FileIds = [file.Id!],
                    Item = item,
                    Idempotent = true,
                },
                notFoundIsSuccess: true,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool IsLinkPermission(DrivePermission permission) =>
        permission.Id is not null && permission.Type is "anyone" or "domain" && permission.AllowFileDiscovery != true;

    private static ShareLink ToLink(DrivePermission permission, Uri web) => new()
    {
        Id = permission.Id,
        Url = web,
        Audience = permission.Type == "domain" ? ShareLinkAudience.Organization : ShareLinkAudience.Anyone,
        Role = permission.Role is "writer" or "fileOrganizer" or "organizer" ? ShareLinkRole.Edit : ShareLinkRole.View,
        ExpiresUtc = permission.ExpirationTime?.ToUniversalTime(),
        IsRevocable = permission.PermissionDetails?.Any(detail => detail.Inherited == false) == true,
    };

    private async Task<(DriveFile File, Uri Web)> GetFileAsync(ItemId item, CancellationToken cancellationToken)
    {
        DriveHandle handle = DriveHandle.Parse(item);
        if (handle.IsVirtual)
        {
            throw StorageException.NotSupported("links of this view");
        }

        DriveFile? file = await _owner.Api.TryGetFileAsync(handle.ContentId, DriveFields.File, cancellationToken).ConfigureAwait(false);
        if (file is null || file.IsTrashed || _owner.IsDeleted(handle.FileId))
        {
            throw StorageException.NotFound(item);
        }

        Uri web = Uri.TryCreate(file.WebViewLink, UriKind.Absolute, out Uri? link)
            ? link
            : new Uri(_owner.Endpoints.WebBase, (file.IsFolder ? "drive/folders/" : "file/d/") + file.Id + (file.IsFolder ? string.Empty : "/view"));
        return (file, web);
    }

    private async Task<IReadOnlyList<DrivePermission>> ListPermissionsAsync(string fileId, ItemId item, CancellationToken cancellationToken)
    {
        var permissions = new List<DrivePermission>();
        string? token = null;
        do
        {
            DrivePermissionList page = await _owner.Api.SendJsonAsync(
                new DriveRequest
                {
                    Method = HttpMethod.Get,
                    Uri = _owner.Api.Api(
                        "files/" + fileId + "/permissions",
                        new DriveQueryString().Add("supportsAllDrives", true).Add("pageSize", 100).Add("pageToken", token).Add("fields", DriveFields.PermissionList)),
                    Operation = "Reading the sharing of an item",
                    FileIds = [fileId],
                    Item = item,
                    Idempotent = true,
                },
                DriveJsonContext.Default.DrivePermissionList,
                cancellationToken).ConfigureAwait(false);
            permissions.AddRange(page.Permissions ?? []);
            token = page.NextPageToken;
        }
        while (token is not null);

        return permissions;
    }
}
