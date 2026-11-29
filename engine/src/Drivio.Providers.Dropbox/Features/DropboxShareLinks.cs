using System.Text.Json;
using Drivio.Core.Storage;
using Drivio.Providers.Dropbox.Api;

namespace Drivio.Providers.Dropbox.Features;

/// <summary>
/// Shared links of files and folders (<c>sharing/create_shared_link_with_settings</c>,
/// <c>sharing/list_shared_links</c>, <c>sharing/modify_shared_link_settings</c>,
/// <c>sharing/revoke_shared_link</c>). The service keeps one link per item and settings; asking again for a
/// link with the same settings returns it. A link is revoked by its address, which is therefore the link's id.
/// Expiry and passwords are features of paid accounts. The service has no documented address of an item in
/// its web interface, so no web link is offered.
/// </summary>
internal sealed class DropboxShareLinks : IShareLinkOperations
{
    private readonly DropboxStorageProvider _provider;

    public DropboxShareLinks(DropboxStorageProvider provider, bool canChange, bool paidAccount)
    {
        _provider = provider;
        Support = new ShareLinkSupport
        {
            WebLinks = false,
            ReadLinks = true,
            CreateLinks = canChange,
            RevokeLinks = canChange,
            Audiences = canChange ? [ShareLinkAudience.Anyone, ShareLinkAudience.Organization, ShareLinkAudience.ExistingAccess] : [],
            Roles = canChange ? [ShareLinkRole.View, ShareLinkRole.Edit] : [],
            Expiration = canChange && paidAccount,
            Password = canChange && paidAccount,
        };
    }

    /// <inheritdoc />
    public ShareLinkSupport Support { get; }

    /// <inheritdoc />
    public async Task<ItemLinks> GetLinksAsync(ItemId item, CancellationToken cancellationToken)
    {
        _provider.RequireConnected();
        cancellationToken.ThrowIfCancellationRequested();
        return new ItemLinks { ShareLinks = await ListAsync(item, cancellationToken).ConfigureAwait(false) };
    }

    /// <inheritdoc />
    public async Task<ShareLink> CreateShareLinkAsync(ItemId item, ShareLinkRequest? request, CancellationToken cancellationToken)
    {
        _provider.RequireConnected();
        cancellationToken.ThrowIfCancellationRequested();
        if (!Support.CreateLinks)
        {
            throw StorageException.NotSupported("creating share links");
        }

        request ??= new ShareLinkRequest();
        if ((request.ExpiresUtc is not null && !Support.Expiration) || (request.Password is not null && !Support.Password))
        {
            throw StorageException.NotSupported("share links with expiry or password on this account");
        }

        string path = DropboxPaths.ToApi(item);
        if (path.Length == 0)
        {
            throw StorageException.AccessDenied("sharing the root folder", item);
        }

        bool customised = request.Audience != ShareLinkAudience.Default || request.Role != ShareLinkRole.Default
            || request.ExpiresUtc is not null || request.Password is not null;
        byte[] args = DropboxJson.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("path", path);
            if (customised)
            {
                writer.WriteStartObject("settings");
                WriteSettings(writer, request);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        });

        try
        {
            JsonElement created = await _provider.Api.CallAsync("sharing/create_shared_link_with_settings", args, "Creating a share link", item, cancellationToken).ConfigureAwait(false);
            return Read(created) ?? throw new StorageException(StorageErrorKind.Transient, "Creating a share link: the service answered without a link.");
        }
        catch (DropboxApiException exception) when (exception.Error.Has("shared_link_already_exists"))
        {
            ShareLink? existing = exception.Error.FindPayload("metadata") is { } metadata ? Read(metadata) : null;
            existing ??= (await ListAsync(item, cancellationToken).ConfigureAwait(false)).FirstOrDefault();
            if (existing is null)
            {
                throw exception.WithKind(StorageErrorKind.Transient);
            }

            if (!customised || Matches(existing, request))
            {
                return existing;
            }

            // One link per item: change its settings to what was asked for.
            byte[] modify = DropboxJson.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("url", existing.Id ?? existing.Url.OriginalString);
                writer.WriteStartObject("settings");
                WriteSettings(writer, request);
                writer.WriteEndObject();
                writer.WriteBoolean("remove_expiration", request.ExpiresUtc is null && existing.ExpiresUtc is not null);
                writer.WriteEndObject();
            });
            JsonElement modified = await _provider.Api.CallAsync("sharing/modify_shared_link_settings", modify, "Changing a share link", item, cancellationToken).ConfigureAwait(false);
            return Read(modified) ?? existing;
        }
    }

    /// <inheritdoc />
    public async Task RevokeShareLinkAsync(ItemId item, string? linkId, CancellationToken cancellationToken)
    {
        _provider.RequireConnected();
        cancellationToken.ThrowIfCancellationRequested();
        if (!Support.RevokeLinks)
        {
            throw StorageException.NotSupported("revoking share links");
        }

        IReadOnlyList<string> urls = linkId is { Length: > 0 }
            ? [linkId]
            : [.. (await ListAsync(item, cancellationToken).ConfigureAwait(false)).Select(link => link.Id ?? link.Url.OriginalString)];
        foreach (string url in urls)
        {
            try
            {
                await _provider.Api.CallAsync("sharing/revoke_shared_link", DropboxJson.Object("url", url), "Revoking a share link", item, cancellationToken).ConfigureAwait(false);
            }
            catch (DropboxApiException exception) when (exception.Kind == StorageErrorKind.NotFound)
            {
                // Already revoked.
            }
        }
    }

    private async Task<IReadOnlyList<ShareLink>> ListAsync(ItemId item, CancellationToken cancellationToken)
    {
        string path = DropboxPaths.ToApi(item);
        var links = new List<ShareLink>();
        string? cursor = null;
        do
        {
            string? current = cursor;
            byte[] args = DropboxJson.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("path", path);
                writer.WriteBoolean("direct_only", true);
                if (current is not null)
                {
                    writer.WriteString("cursor", current);
                }

                writer.WriteEndObject();
            });

            JsonElement result = await _provider.Api.CallAsync("sharing/list_shared_links", args, "Reading share links", item, cancellationToken).ConfigureAwait(false);
            foreach (JsonElement entry in DropboxJson.Array(result, "links"))
            {
                if (Read(entry) is { } link)
                {
                    links.Add(link);
                }
            }

            cursor = DropboxJson.Boolean(result, "has_more") ? DropboxJson.String(result, "cursor") : null;
        }
        while (cursor is not null);

        return links;
    }

    private static void WriteSettings(Utf8JsonWriter writer, ShareLinkRequest request)
    {
        switch (request.Audience)
        {
            case ShareLinkAudience.Anyone:
                DropboxJson.WriteTag(writer, "audience", "public");
                break;
            case ShareLinkAudience.Organization:
                DropboxJson.WriteTag(writer, "audience", "team");
                break;
            case ShareLinkAudience.ExistingAccess:
                DropboxJson.WriteTag(writer, "audience", "no_one");
                break;
        }

        switch (request.Role)
        {
            case ShareLinkRole.View:
                DropboxJson.WriteTag(writer, "access", "viewer");
                break;
            case ShareLinkRole.Edit:
                DropboxJson.WriteTag(writer, "access", "editor");
                break;
        }

        if (request.ExpiresUtc is { } expires)
        {
            DropboxJson.WriteTime(writer, "expires", expires);
        }

        if (request.Password is { } password)
        {
            writer.WriteBoolean("require_password", true);
            writer.WriteString("link_password", password);
        }
    }

    private static bool Matches(ShareLink link, ShareLinkRequest request) =>
        (request.Audience == ShareLinkAudience.Default || request.Audience == link.Audience)
        && (request.Role == ShareLinkRole.Default || request.Role == link.Role)
        && request.ExpiresUtc is null
        && request.Password is null;

    private static ShareLink? Read(JsonElement metadata)
    {
        if (DropboxJson.String(metadata, "url") is not { Length: > 0 } text || !Uri.TryCreate(text, UriKind.Absolute, out Uri? url))
        {
            return null;
        }

        JsonElement? permissions = DropboxJson.Child(metadata, "link_permissions");
        string? audience = permissions is { } p
            ? (DropboxJson.Child(p, "effective_audience") is { } effective ? DropboxJson.Tag(effective) : null)
              ?? (DropboxJson.Child(p, "resolved_visibility") is { } resolved ? DropboxJson.Tag(resolved) : null)
            : null;
        string? access = permissions is { } q && DropboxJson.Child(q, "link_access_level") is { } level ? DropboxJson.Tag(level) : null;
        return new ShareLink
        {
            // The service revokes a link by its address exactly as it handed it out.
            Id = text,
            Url = url,
            Audience = audience switch
            {
                "public" or "password" => ShareLinkAudience.Anyone,
                "team" or "team_only" or "team_and_password" => ShareLinkAudience.Organization,
                "no_one" or "members" or "shared_folder_only" or "only_you" => ShareLinkAudience.ExistingAccess,
                _ => ShareLinkAudience.Default,
            },
            Role = access switch
            {
                "viewer" => ShareLinkRole.View,
                "editor" => ShareLinkRole.Edit,
                _ => ShareLinkRole.Default,
            },
            ExpiresUtc = DropboxJson.Time(metadata, "expires"),
            HasPassword = audience is "password" or "team_and_password",
        };
    }
}
