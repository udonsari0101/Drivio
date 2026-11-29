using Drivio.Core.Storage;
using Drivio.Providers.SugarSync.Xml;

namespace Drivio.Providers.SugarSync;

/// <summary>Turns the service's documents into <see cref="StorageItem"/>s.</summary>
internal static class SugarSyncMapper
{
    /// <summary>What may be done inside a read-only received share.</summary>
    private const ItemPermissions ReadOnlyShare = ItemPermissions.Read | ItemPermissions.ListChildren | ItemPermissions.Copy | ItemPermissions.ReadRevisions;

    /// <summary>What may be done inside a writable received share (public links belong to the owner).</summary>
    private const ItemPermissions WritableShare = ItemPermissions.All & ~ItemPermissions.Share;

    /// <summary>What may be done with the shared folder itself: it can be neither renamed, moved nor left through the API.</summary>
    private const ItemPermissions ShareRootLimits = ItemPermissions.Rename | ItemPermissions.Move | ItemPermissions.Delete | ItemPermissions.Share;

    /// <summary>A file of a listing or of the file resource.</summary>
    public static StorageItem File(SsFile file, SugarSyncHandle self, ItemId? parent)
    {
        ItemFlags flags = Flags(self.Mode, shareRoot: false);
        if (file.PresentOnServer == false)
        {
            flags |= ItemFlags.NotDownloadable;
        }

        if (file.PublicLinkEnabled)
        {
            flags |= ItemFlags.Shared;
        }

        return new StorageItem
        {
            Id = self.ToItemId(),
            ParentId = parent,
            Name = file.Name,
            Kind = ItemKind.File,
            Size = file.Size,
            ModifiedUtc = file.LastModified,
            CreatedUtc = file.TimeCreated,
            MimeType = file.MediaType,
            Flags = flags,
            Permissions = Permissions(self.Mode, shareRoot: false),
        };
    }

    /// <summary>A folder of a listing, the folder resource, a sync folder or the folder of a received share.</summary>
    public static StorageItem Folder(string name, SugarSyncHandle self, ItemId? parent, DateTimeOffset? created, bool shareRoot) => new()
    {
        Id = self.ToItemId(),
        ParentId = parent,
        Name = name,
        Kind = ItemKind.Folder,
        CreatedUtc = created,
        Flags = Flags(self.Mode, shareRoot),
        Permissions = Permissions(self.Mode, shareRoot),
    };

    /// <summary>The flags of an item in a share context.</summary>
    public static ItemFlags Flags(ShareMode mode, bool shareRoot)
    {
        ItemFlags flags = mode switch
        {
            ShareMode.ReadOnly => ItemFlags.ReadOnly | ItemFlags.SharedWithMe,
            ShareMode.ReadWrite => ItemFlags.SharedWithMe,
            _ => ItemFlags.None,
        };

        return shareRoot ? flags | ItemFlags.ShareRoot : flags;
    }

    /// <summary>The permissions of an item in a share context; <c>null</c> (not reported) for the account's own items.</summary>
    public static ItemPermissions? Permissions(ShareMode mode, bool shareRoot)
    {
        ItemPermissions? granted = mode switch
        {
            ShareMode.ReadOnly => ReadOnlyShare,
            ShareMode.ReadWrite => WritableShare,
            _ => null,
        };

        return shareRoot && granted is { } value ? value & ~ShareRootLimits : granted;
    }

    /// <summary>The media type of a new file by its extension; <see cref="SugarSyncConstants.DefaultMediaType"/> when unknown.</summary>
    public static string MediaType(string name)
    {
        int dot = name.LastIndexOf('.');
        string extension = dot >= 0 && dot < name.Length - 1 ? name[(dot + 1)..].ToLowerInvariant() : string.Empty;
        return extension switch
        {
            "txt" or "log" or "ini" => "text/plain",
            "htm" or "html" => "text/html",
            "css" => "text/css",
            "csv" => "text/csv",
            "xml" => "application/xml",
            "json" => "application/json",
            "js" => "text/javascript",
            "pdf" => "application/pdf",
            "rtf" => "application/rtf",
            "zip" => "application/zip",
            "gz" => "application/gzip",
            "7z" => "application/x-7z-compressed",
            "rar" => "application/vnd.rar",
            "png" => "image/png",
            "jpg" or "jpeg" => "image/jpeg",
            "gif" => "image/gif",
            "bmp" => "image/bmp",
            "webp" => "image/webp",
            "svg" => "image/svg+xml",
            "tif" or "tiff" => "image/tiff",
            "heic" => "image/heic",
            "mp3" => "audio/mpeg",
            "wav" => "audio/wav",
            "m4a" => "audio/mp4",
            "ogg" => "audio/ogg",
            "flac" => "audio/flac",
            "mp4" => "video/mp4",
            "mov" => "video/quicktime",
            "avi" => "video/x-msvideo",
            "mkv" => "video/x-matroska",
            "webm" => "video/webm",
            "doc" => "application/msword",
            "docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            "xls" => "application/vnd.ms-excel",
            "xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            "ppt" => "application/vnd.ms-powerpoint",
            "pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            "odt" => "application/vnd.oasis.opendocument.text",
            "ods" => "application/vnd.oasis.opendocument.spreadsheet",
            "odp" => "application/vnd.oasis.opendocument.presentation",
            _ => SugarSyncConstants.DefaultMediaType,
        };
    }

    /// <summary>
    /// A free name in the "keep both" style - <c>name (2).ext</c>, <c>name (3).ext</c>, ... - that none of
    /// <paramref name="taken"/> matches without regard to case.
    /// </summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.AlreadyExists"/> when no free name was found.</exception>
    public static string FreeName(string name, IEnumerable<string> taken, ItemId parent)
    {
        var used = new HashSet<string>(taken, StringComparer.OrdinalIgnoreCase);
        int dot = name.LastIndexOf('.');
        string stem = dot > 0 ? name[..dot] : name;
        string extension = dot > 0 ? name[dot..] : string.Empty;
        for (int number = 2; number < SugarSyncConstants.MaxRenameAttempts; number++)
        {
            string candidate = $"{stem} ({number.ToString(System.Globalization.CultureInfo.InvariantCulture)}){extension}";
            if (!used.Contains(candidate) && Names().IsValid(candidate))
            {
                return candidate;
            }
        }

        throw StorageException.AlreadyExists(parent, name);
    }

    private static NameRules Names() => SugarSyncStorageProvider.Names;
}
