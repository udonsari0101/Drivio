using System.Globalization;
using Drivio.Core.Storage;
using Drivio.Providers.Box.Api;

namespace Drivio.Providers.Box;

/// <summary>Turns the service's item documents into <see cref="StorageItem"/>s, and times into the service's notation.</summary>
internal sealed class BoxMapper
{
    private readonly BoxEndpoints _endpoints;
    private readonly TimeProvider _clock;

    public BoxMapper(BoxEndpoints endpoints, TimeProvider clock, string? currentUserId)
    {
        _endpoints = endpoints;
        _clock = clock;
        CurrentUserId = currentUserId;
    }

    /// <summary>The id of the signed-in user; <c>null</c> when unknown.</summary>
    public string? CurrentUserId { get; }

    /// <summary>
    /// A time as the service expects it: RFC 3339 in UTC with whole seconds (the service keeps seconds), for
    /// example <c>2021-03-04T05:06:07+00:00</c>.
    /// </summary>
    public static string FormatTime(DateTimeOffset value)
    {
        DateTimeOffset utc = value.ToUniversalTime();
        utc = new DateTimeOffset(utc.Ticks - (utc.Ticks % TimeSpan.TicksPerSecond), TimeSpan.Zero);
        return utc.ToString("yyyy-MM-dd'T'HH:mm:ss'+00:00'", CultureInfo.InvariantCulture);
    }

    /// <summary>Whether a time the service reports equals a requested one at the service's resolution of one second.</summary>
    public static bool SameSecond(DateTimeOffset? reported, DateTimeOffset requested) =>
        reported is { } value && Math.Abs((value.ToUniversalTime() - requested.ToUniversalTime()).TotalSeconds) < 1;

    /// <summary>The type of an item document; <c>null</c> for documents that are not files, folders or web links.</summary>
    public static BoxItemType? TypeOf(BoxItem item) => BoxIds.ParseType(item.Type);

    /// <summary>The reference of an item document.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.Unknown"/> for a document without type or id.</exception>
    public static BoxRef RefOf(BoxItem item)
    {
        if (TypeOf(item) is not { } type || string.IsNullOrEmpty(item.Id))
        {
            throw new StorageException(StorageErrorKind.Unknown, "The service sent an item without type or id.");
        }

        return new BoxRef(type, item.Id);
    }

    /// <summary>Whether the document describes a live item (not trashed, not deleted).</summary>
    public static bool IsActive(BoxItem item) =>
        item.ItemStatus is null || string.Equals(item.ItemStatus, "active", StringComparison.Ordinal);

    /// <summary>Maps an item document.</summary>
    /// <param name="item">The document.</param>
    /// <param name="trashed">Whether the item is in the trash (its handle becomes a trash handle).</param>
    public StorageItem Map(BoxItem item, bool trashed = false)
    {
        ArgumentNullException.ThrowIfNull(item);
        BoxRef reference = RefOf(item);
        bool root = reference.IsRoot && !trashed;
        ItemKind kind = reference.Type switch
        {
            BoxItemType.File => ItemKind.File,
            BoxItemType.Folder => ItemKind.Folder,
            _ => ItemKind.NativeDocument,
        };

        ItemFlags flags = ItemFlags.None;
        DateTimeOffset now = _clock.GetUtcNow();
        if (item.Lock is { } fileLock && (fileLock.ExpiredAt is null || fileLock.ExpiredAt > now))
        {
            flags |= ItemFlags.Locked;
        }

        if (item.SharedLink is not null || item.HasCollaborations == true)
        {
            flags |= ItemFlags.Shared;
        }

        if (item.OwnedBy?.Id is { Length: > 0 } owner && CurrentUserId is { Length: > 0 } me && !string.Equals(owner, me, StringComparison.Ordinal))
        {
            flags |= ItemFlags.SharedWithMe;
        }

        if (int.TryParse(item.VersionNumber, NumberStyles.None, CultureInfo.InvariantCulture, out int versions) && versions > 1)
        {
            flags |= ItemFlags.Versioned;
        }

        if (trashed || string.Equals(item.ItemStatus, "trashed", StringComparison.Ordinal))
        {
            flags |= ItemFlags.Trashed;
        }

        if (reference.Type == BoxItemType.File && item.Permissions?.CanDownload == false)
        {
            flags |= ItemFlags.NotDownloadable;
        }

        Uri? webUrl = reference.Type switch
        {
            BoxItemType.File => _endpoints.WebUri("file", reference.Id),
            BoxItemType.Folder => _endpoints.WebUri("folder", reference.Id),
            _ => Uri.TryCreate(item.Url, UriKind.Absolute, out Uri? bookmark) ? bookmark : null,
        };

        var hashes = new List<ContentHash>(1);
        if (reference.Type == BoxItemType.File && NormalizeSha1(item.Sha1) is { } sha1)
        {
            hashes.Add(new ContentHash(HashAlgorithms.Sha1, sha1));
        }

        ItemId? parent = root ? null : item.Parent is { Id: { Length: > 0 } parentId } ? BoxIds.ToItemId(BoxItemType.Folder, parentId) : null;
        return new StorageItem
        {
            Id = trashed ? reference.ToTrashId() : reference.ToItemId(),
            ParentId = parent,
            Name = root ? string.Empty : item.Name ?? string.Empty,
            Kind = kind,
            Size = reference.Type == BoxItemType.File ? item.Size : null,
            ModifiedUtc = (item.ContentModifiedAt ?? item.ModifiedAt)?.ToUniversalTime(),
            CreatedUtc = (item.ContentCreatedAt ?? item.CreatedAt)?.ToUniversalTime(),
            Version = string.IsNullOrEmpty(item.Etag) ? null : item.Etag,
            ContentVersion = reference.Type == BoxItemType.File ? item.FileVersion?.Id : null,
            Hashes = hashes,
            Flags = flags,
            Permissions = MapPermissions(reference.Type, item.Permissions),
            MimeType = reference.Type == BoxItemType.WebLink ? "text/x-uri" : null,
            WebUrl = webUrl,
            Owner = item.OwnedBy?.Name ?? item.OwnedBy?.Login,
        };
    }

    /// <summary>A SHA-1 as lower-case hexadecimal text; <c>null</c> for anything that is not one.</summary>
    public static string? NormalizeSha1(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string trimmed = value.Trim();
        if (trimmed.Length == 40 && trimmed.All(char.IsAsciiHexDigit))
        {
            return trimmed.ToLowerInvariant();
        }

        // Some answers carry the digest in Base64.
        Span<byte> bytes = stackalloc byte[20];
        return Convert.TryFromBase64String(trimmed, bytes, out int written) && written == 20 ? Convert.ToHexStringLower(bytes) : null;
    }

    private static ItemPermissions? MapPermissions(BoxItemType type, BoxPermissions? permissions)
    {
        if (permissions is null)
        {
            return null;
        }

        ItemPermissions result = ItemPermissions.None;
        bool download = permissions.CanDownload ?? true;
        bool upload = permissions.CanUpload ?? false;
        switch (type)
        {
            case BoxItemType.Folder:
                result |= ItemPermissions.Read | ItemPermissions.ListChildren;
                if (upload)
                {
                    result |= ItemPermissions.AddChildren;
                }

                if (download)
                {
                    result |= ItemPermissions.Copy;
                }

                break;
            case BoxItemType.File:
                if (download)
                {
                    result |= ItemPermissions.Read | ItemPermissions.Copy | ItemPermissions.ReadRevisions;
                }

                if (upload)
                {
                    result |= ItemPermissions.Write;
                }

                break;
            default:
                result |= ItemPermissions.Read;
                break;
        }

        if (permissions.CanRename == true)
        {
            result |= ItemPermissions.Rename;
        }

        if (permissions.CanDelete == true)
        {
            result |= ItemPermissions.Delete | ItemPermissions.Move;
        }

        if (permissions.CanShare == true)
        {
            result |= ItemPermissions.Share;
        }

        return result;
    }
}
