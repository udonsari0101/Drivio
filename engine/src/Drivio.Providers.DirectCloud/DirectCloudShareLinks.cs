using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.DirectCloud;

/// <summary>
/// Share links through the documented link call (<c>POST /openapp/v1/links/create</c>): a link to a file or a
/// folder that anyone with the address can open, optionally with an expiry date and a password; a folder link
/// may also accept uploads. The interface can create links only - it cannot list or revoke them - so
/// <see cref="ShareLinkRequest.ReuseExisting"/> reuses the links this connection created itself. Folders
/// carry their address in the service's web interface (<see cref="ItemLinks.WebUrl"/>); files have none.
/// </summary>
/// <remarks>Thread-safe. Passwords are only kept as SHA-256 digests (to recognise a matching request) and never logged.</remarks>
internal sealed class DirectCloudShareLinks : IShareLinkOperations
{
    private readonly DirectCloudStorageProvider _provider;
    private readonly ConcurrentDictionary<string, ShareLink> _created = new(StringComparer.Ordinal);

    public DirectCloudShareLinks(DirectCloudStorageProvider provider)
    {
        _provider = provider;
    }

    /// <inheritdoc />
    public ShareLinkSupport Support { get; } = new()
    {
        WebLinks = false,
        ReadLinks = false,
        CreateLinks = true,
        RevokeLinks = false,
        Audiences = [ShareLinkAudience.Anyone],
        Roles = [ShareLinkRole.View, ShareLinkRole.Edit],
        Expiration = true,
        ExpirationByDate = true,
        Password = true,
    };

    /// <inheritdoc />
    public async Task<ItemLinks> GetLinksAsync(ItemId item, CancellationToken cancellationToken)
    {
        DirectCloudApi api = _provider.Api;
        cancellationToken.ThrowIfCancellationRequested();
        DirectCloudRef parsed = DirectCloudIds.Parse(item);
        switch (parsed.Type)
        {
            case DirectCloudItemType.Root:
                return new ItemLinks();
            case DirectCloudItemType.Folder:
                DirectCloudFolder folder = await _provider.StatFolderAsync(api, parsed, checkName: true, cancellationToken).ConfigureAwait(false);
                return new ItemLinks { WebUrl = folder.WebUrl };
            default:
                _ = await DirectCloudStorageProvider.StatFileAsync(api, parsed.Node, parsed.Seq, parsed.Name, cancellationToken).ConfigureAwait(false);
                return new ItemLinks();
        }
    }

    /// <inheritdoc />
    public async Task<ShareLink> CreateShareLinkAsync(ItemId item, ShareLinkRequest? request, CancellationToken cancellationToken)
    {
        DirectCloudApi api = _provider.Api;
        cancellationToken.ThrowIfCancellationRequested();
        request ??= new ShareLinkRequest();
        DirectCloudRef parsed = DirectCloudIds.Parse(item);
        if (parsed.Type == DirectCloudItemType.Root)
        {
            throw StorageException.AccessDenied("sharing the account's top level", item);
        }

        if (request.Audience is not (ShareLinkAudience.Default or ShareLinkAudience.Anyone))
        {
            throw StorageException.NotSupported("share links for the audience " + request.Audience);
        }

        bool folder = parsed.Type == DirectCloudItemType.Folder;
        if (request.Role == ShareLinkRole.Edit && !folder)
        {
            throw StorageException.NotSupported("share links that allow changing a file");
        }

        ShareLinkRole role = request.Role == ShareLinkRole.Edit ? ShareLinkRole.Edit : ShareLinkRole.View;
        DateOnly? expires = request.ExpiresUtc is { } until ? DateOnly.FromDateTime(until.UtcDateTime) : null;
        string key = CacheKey(item, role, expires, request.Password);
        if (request.ReuseExisting && _created.TryGetValue(key, out ShareLink? known))
        {
            return known;
        }

        var form = new List<KeyValuePair<string, string>>
        {
            new("target_type", folder ? "folder" : "file"),
            new("target_seq", parsed.Seq.ToString(CultureInfo.InvariantCulture)),
            new("view_option", "both"),
            new("flag_readable", "Y"),
            new("flag_writable", role == ShareLinkRole.Edit ? "Y" : "N"),
        };
        if (expires is { } date)
        {
            form.Add(new("expiration_date", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
        }

        if (!string.IsNullOrEmpty(request.Password))
        {
            form.Add(new("password", request.Password));
        }

        JsonElement answer = await api.PostAsync(DirectCloudConstants.LinksCreatePath, form, "link creation", DirectCloudCallKind.Change, item, cancellationToken)
            .ConfigureAwait(false);
        string? text = DirectCloudJson.Find(answer, "url") is { } value ? DirectCloudJson.AsString(value) : null;
        if (string.IsNullOrEmpty(text) || !Uri.TryCreate(text, UriKind.Absolute, out Uri? url))
        {
            throw new StorageException(StorageErrorKind.Transient, "DirectCloud link creation: the answer names no link.")
            {
                ProviderCode = "invalid.response",
                ItemId = item,
            };
        }

        var link = new ShareLink
        {
            Id = null,
            Url = url,
            Audience = ShareLinkAudience.Anyone,
            Role = role,
            ExpiresUtc = expires is { } day ? new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddDays(1) : null,
            HasPassword = !string.IsNullOrEmpty(request.Password),
        };
        _created[key] = link;
        return link;
    }

    /// <inheritdoc />
    /// <exception cref="StorageException"><see cref="StorageErrorKind.NotSupported"/>: the interface cannot revoke links.</exception>
    public Task RevokeShareLinkAsync(ItemId item, string? linkId, CancellationToken cancellationToken)
    {
        _ = _provider.Api;
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromException(StorageException.NotSupported(nameof(RevokeShareLinkAsync)));
    }

    private static string CacheKey(ItemId item, ShareLinkRole role, DateOnly? expires, string? password)
    {
        string secret = string.IsNullOrEmpty(password) ? "-" : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(password)));
        return string.Create(CultureInfo.InvariantCulture, $"{item.Value}\n{role}\n{expires?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "-"}\n{secret}");
    }
}
