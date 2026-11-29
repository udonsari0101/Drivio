using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.UlozTo;

/// <summary>The members of the service's own-folder entity (<c>PrivateViewFolderV2</c> / <c>PrivateViewTrashedFolder</c>) this provider reads.</summary>
internal sealed record UlozToFolder
{
    public required string Slug { get; init; }

    public required string Name { get; init; }

    public string? ParentSlug { get; init; }

    /// <summary>Documented values: <c>ok</c>, <c>trash</c>, <c>del</c>.</summary>
    public string Status { get; init; } = "ok";

    /// <summary>Documented values include <c>root</c>, <c>favorites</c> and <c>normal</c>.</summary>
    public string? Type { get; init; }

    public string? Privacy { get; init; }

    public DateTimeOffset? Created { get; init; }

    public DateTimeOffset? LastModified { get; init; }

    public DateTimeOffset? TrashedAt { get; init; }

    public string? TrashedBy { get; init; }

    /// <summary>Whether the folder is in the trash or gone.</summary>
    public bool IsTrashed => !string.Equals(Status, "ok", StringComparison.Ordinal);

    /// <summary>Reads the entity; <c>null</c> when it lacks a slug or a name.</summary>
    public static UlozToFolder? Read(JsonElement element)
    {
        string? slug = UlozToJson.GetString(element, "slug");
        string? name = UlozToJson.GetString(element, "name");
        if (!UlozToIds.IsValidSlug(slug) || name is null)
        {
            return null;
        }

        string status = UlozToJson.GetString(element, "status") ?? "ok";
        if (string.Equals(UlozToJson.GetString(element, "discriminator"), "folder_trash", StringComparison.Ordinal) && status == "ok")
        {
            status = "trash";
        }

        return new UlozToFolder
        {
            Slug = slug!,
            Name = name,
            ParentSlug = UlozToJson.GetString(element, "parent_folder_slug") is { } parent && UlozToIds.IsValidSlug(parent) ? parent : null,
            Status = status,
            Type = UlozToJson.GetString(element, "type"),
            Privacy = UlozToJson.GetString(element, "privacy"),
            Created = UlozToJson.GetTime(element, "created"),
            LastModified = UlozToJson.GetTime(element, "last_user_modified"),
            TrashedAt = UlozToJson.GetTime(element, "trashed_at"),
            TrashedBy = UlozToJson.GetString(element, "trashed_by"),
        };
    }

    /// <summary>The folder as a storage item; the root of the drive has no parent and an empty name.</summary>
    /// <param name="rootSlug">The slug of the drive's root folder.</param>
    public StorageItem ToItem(string rootSlug)
    {
        bool isRoot = string.Equals(Slug, rootSlug, StringComparison.Ordinal);
        ItemFlags flags = Privacy is "public" or "link" ? ItemFlags.Shared : ItemFlags.None;
        if (IsTrashed)
        {
            flags |= ItemFlags.Trashed;
        }

        if (Type is "favorites")
        {
            flags |= ItemFlags.System;
        }

        return new StorageItem
        {
            Id = UlozToIds.Folder(Slug),
            ParentId = isRoot || ParentSlug is null ? null : UlozToIds.Folder(ParentSlug),
            Name = isRoot ? string.Empty : Name,
            Kind = ItemKind.Folder,
            ModifiedUtc = LastModified ?? Created,
            CreatedUtc = Created,
            Flags = flags,
        };
    }
}

/// <summary>The members of the service's own-file entity (<c>PrivateViewFileV3</c> / <c>PrivateViewFileV3Trash</c>) this provider reads.</summary>
internal sealed record UlozToFile
{
    public required string Slug { get; init; }

    public required string Name { get; init; }

    public string? FolderSlug { get; init; }

    public long? Size { get; init; }

    public string? Url { get; init; }

    public string? Privacy { get; init; }

    public string? ContentStatus { get; init; }

    public string? MalwareStatus { get; init; }

    public long? ExpireDownload { get; init; }

    public DateTimeOffset? Uploaded { get; init; }

    public DateTimeOffset? LastModified { get; init; }

    /// <summary>The raw modification text, part of the version token.</summary>
    public string? VersionStamp { get; init; }

    public bool IsIncomplete { get; init; }

    public bool IsInTrash { get; init; }

    public DateTimeOffset? TrashedAt { get; init; }

    public string? TrashedBy { get; init; }

    /// <summary>Whether the file is an ordinary live file: neither in the trash nor part of an uncommitted upload.</summary>
    public bool IsLive => !IsInTrash && !IsIncomplete;

    /// <summary>Reads the entity; <c>null</c> when it lacks a slug or a name.</summary>
    public static UlozToFile? Read(JsonElement element)
    {
        string? slug = UlozToJson.GetString(element, "slug");
        string? name = UlozToJson.GetString(element, "name");
        if (!UlozToIds.IsValidSlug(slug) || name is null)
        {
            return null;
        }

        bool trashed = UlozToJson.GetBoolean(element, "is_in_trash") == true
            || string.Equals(UlozToJson.GetString(element, "discriminator"), "file_trash", StringComparison.Ordinal);
        string? folder = UlozToJson.GetString(element, "folder_slug");
        return new UlozToFile
        {
            Slug = slug!,
            Name = name,
            FolderSlug = UlozToIds.IsValidSlug(folder) ? folder : null,
            Size = UlozToJson.GetInt64(element, "filesize"),
            Url = UlozToJson.GetString(element, "url"),
            Privacy = UlozToJson.GetString(element, "privacy"),
            ContentStatus = UlozToJson.GetString(element, "content_status"),
            MalwareStatus = UlozToJson.GetString(element, "malware_status"),
            ExpireDownload = UlozToJson.GetInt64(element, "expire_download"),
            Uploaded = UlozToJson.GetTime(element, "upload_time"),
            LastModified = UlozToJson.GetTime(element, "last_user_modified"),
            VersionStamp = UlozToJson.GetString(element, "last_user_modified") ?? UlozToJson.GetString(element, "upload_time"),
            IsIncomplete = UlozToJson.GetBoolean(element, "is_incomplete") == true,
            IsInTrash = trashed,
            TrashedAt = UlozToJson.GetTime(element, "trashed_at"),
            TrashedBy = UlozToJson.GetString(element, "trashed_by"),
        };
    }

    /// <summary>The file as a storage item.</summary>
    /// <param name="md5">The content's MD5 digest when known (from a download link or the upload).</param>
    public StorageItem ToItem(string? md5 = null)
    {
        ItemFlags flags = Privacy is "public_file" or "with_link" ? ItemFlags.Shared : ItemFlags.None;
        if (IsInTrash)
        {
            flags |= ItemFlags.Trashed;
        }

        if (ContentStatus is "limited" || MalwareStatus is "unwanted")
        {
            flags |= ItemFlags.Restricted;
        }

        return new StorageItem
        {
            Id = UlozToIds.File(Slug),
            ParentId = FolderSlug is null ? null : UlozToIds.Folder(FolderSlug),
            Name = Name,
            Kind = ItemKind.File,
            Size = Size,
            ModifiedUtc = LastModified ?? Uploaded,
            CreatedUtc = Uploaded,

            // The content of a slug never changes (new content is a new upload with a new slug); the version
            // follows the metadata too.
            Version = Slug + "@" + (VersionStamp ?? string.Empty),
            ContentVersion = Slug,
            Hashes = md5 is null ? [] : [new ContentHash(HashAlgorithms.Md5, md5)],
            Flags = flags,
            WebUrl = Uri.TryCreate(Url, UriKind.Absolute, out Uri? web) && web.Scheme == Uri.UriSchemeHttps ? web : null,
        };
    }
}

/// <summary>The user session of a successful sign-in (<c>POST /v6/auth/token</c>).</summary>
internal sealed record UlozToUserSession
{
    /// <summary>The user token, sent as <c>X-User-Token</c>. Confidential.</summary>
    public required string Token { get; init; }

    /// <summary>When the service said the token stops working (it may stop earlier).</summary>
    public required DateTimeOffset ExpiresUtc { get; init; }

    /// <summary>
    /// When the session is renewed before use: <see cref="UlozToConstants.SessionRenewMargin"/> before
    /// <see cref="ExpiresUtc"/>, or half-way through a validity shorter than twice that margin.
    /// </summary>
    public required DateTimeOffset RenewUtc { get; init; }

    /// <summary>The account's full login, used in every address that names the user.</summary>
    public required string Login { get; init; }

    public string? UserId { get; init; }

    /// <summary>The slug of the account's root folder.</summary>
    public required string RootFolderSlug { get; init; }

    public string? FavoritesFolderSlug { get; init; }

    /// <summary>Hides the token.</summary>
    public override string ToString() => $"UlozToUserSession {{ Login = {Login}, ExpiresUtc = {ExpiresUtc:O} }}";
}

/// <summary>What <c>POST /v6/upload/link</c> answered.</summary>
internal sealed record UlozToUploadLink
{
    /// <summary>The single-request upload address (carries a token; never logged).</summary>
    public Uri? UploadUrl { get; init; }

    /// <summary>The batch's private slug (used like a secret: it authorises actions on the batch).</summary>
    public required string PrivateSlug { get; init; }

    /// <summary>The signature of resumable uploads (confidential).</summary>
    public string? Signature { get; init; }

    /// <summary>The base address of the resumable-upload service.</summary>
    public Uri? ResumableBase { get; init; }

    /// <summary>When the link stops working.</summary>
    public DateTimeOffset? ExpiresUtc { get; init; }

    /// <summary>Hides the secrets.</summary>
    public override string ToString() => $"UlozToUploadLink {{ ExpiresUtc = {ExpiresUtc:O} }}";
}
