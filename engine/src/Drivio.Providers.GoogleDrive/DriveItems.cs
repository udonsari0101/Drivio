using System.Collections.Frozen;
using Drivio.Core.Storage;

namespace Drivio.Providers.GoogleDrive;

/// <summary>File extensions of MIME types, in both directions, for uploads and exports.</summary>
internal static class DriveMimeMap
{
    public const string Docx = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
    public const string Xlsx = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    public const string Pptx = "application/vnd.openxmlformats-officedocument.presentationml.presentation";
    public const string Pdf = "application/pdf";

    private static readonly FrozenDictionary<string, string> ExtensionByMime = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [Docx] = ".docx",
        [Xlsx] = ".xlsx",
        [Pptx] = ".pptx",
        ["application/vnd.oasis.opendocument.text"] = ".odt",
        ["application/x-vnd.oasis.opendocument.text"] = ".odt",
        ["application/vnd.oasis.opendocument.spreadsheet"] = ".ods",
        ["application/x-vnd.oasis.opendocument.spreadsheet"] = ".ods",
        ["application/vnd.oasis.opendocument.presentation"] = ".odp",
        ["application/x-vnd.oasis.opendocument.presentation"] = ".odp",
        ["application/vnd.oasis.opendocument.graphics"] = ".odg",
        ["application/rtf"] = ".rtf",
        [Pdf] = ".pdf",
        ["text/plain"] = ".txt",
        ["text/html"] = ".html",
        ["application/zip"] = ".zip",
        ["application/epub+zip"] = ".epub",
        ["text/markdown"] = ".md",
        ["text/x-markdown"] = ".md",
        ["text/csv"] = ".csv",
        ["text/tab-separated-values"] = ".tsv",
        ["image/jpeg"] = ".jpg",
        ["image/png"] = ".png",
        ["image/svg+xml"] = ".svg",
        ["image/gif"] = ".gif",
        ["application/vnd.google-apps.script+json"] = ".json",
        ["application/json"] = ".json",
        ["video/mp4"] = ".mp4",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> MimeByExtension = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [".txt"] = "text/plain",
        [".log"] = "text/plain",
        [".md"] = "text/markdown",
        [".csv"] = "text/csv",
        [".tsv"] = "text/tab-separated-values",
        [".htm"] = "text/html",
        [".html"] = "text/html",
        [".css"] = "text/css",
        [".js"] = "text/javascript",
        [".json"] = "application/json",
        [".xml"] = "application/xml",
        [".pdf"] = Pdf,
        [".rtf"] = "application/rtf",
        [".doc"] = "application/msword",
        [".docx"] = Docx,
        [".xls"] = "application/vnd.ms-excel",
        [".xlsx"] = Xlsx,
        [".ppt"] = "application/vnd.ms-powerpoint",
        [".pptx"] = Pptx,
        [".odt"] = "application/vnd.oasis.opendocument.text",
        [".ods"] = "application/vnd.oasis.opendocument.spreadsheet",
        [".odp"] = "application/vnd.oasis.opendocument.presentation",
        [".epub"] = "application/epub+zip",
        [".zip"] = "application/zip",
        [".7z"] = "application/x-7z-compressed",
        [".gz"] = "application/gzip",
        [".tar"] = "application/x-tar",
        [".rar"] = "application/vnd.rar",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".png"] = "image/png",
        [".gif"] = "image/gif",
        [".bmp"] = "image/bmp",
        [".webp"] = "image/webp",
        [".svg"] = "image/svg+xml",
        [".tif"] = "image/tiff",
        [".tiff"] = "image/tiff",
        [".heic"] = "image/heic",
        [".ico"] = "image/vnd.microsoft.icon",
        [".mp3"] = "audio/mpeg",
        [".wav"] = "audio/wav",
        [".flac"] = "audio/flac",
        [".m4a"] = "audio/mp4",
        [".ogg"] = "audio/ogg",
        [".mp4"] = "video/mp4",
        [".m4v"] = "video/mp4",
        [".mov"] = "video/quicktime",
        [".avi"] = "video/x-msvideo",
        [".mkv"] = "video/x-matroska",
        [".webm"] = "video/webm",
        [".wmv"] = "video/x-ms-wmv",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>The extension (with dot) of a MIME type; <c>null</c> when unknown.</summary>
    public static string? ExtensionOf(string mimeType) => ExtensionByMime.TryGetValue(mimeType, out string? extension) ? extension : null;

    /// <summary>The MIME type to upload a file of this name with; <c>application/octet-stream</c> when unknown.</summary>
    public static string MimeTypeOf(string name)
    {
        string extension = Path.GetExtension(name);
        return extension.Length > 1 && MimeByExtension.TryGetValue(extension, out string? mime) ? mime : DriveMimeTypes.OctetStream;
    }
}

/// <summary>
/// The formats each kind of native document can be exported to: the account's own table from
/// <c>about.exportFormats</c> when it was read, otherwise the table of the API documentation. Office formats
/// come first, then PDF, then the rest.
/// </summary>
internal sealed class DriveExportCatalog
{
    private static readonly FrozenDictionary<string, string[]> Documented = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        [DriveMimeTypes.Document] =
        [
            DriveMimeMap.Docx, "application/vnd.oasis.opendocument.text", "application/rtf", DriveMimeMap.Pdf, "text/plain",
            "application/zip", "application/epub+zip", "text/markdown",
        ],
        [DriveMimeTypes.Spreadsheet] =
        [
            DriveMimeMap.Xlsx, "application/x-vnd.oasis.opendocument.spreadsheet", DriveMimeMap.Pdf, "text/csv",
            "text/tab-separated-values", "application/zip",
        ],
        [DriveMimeTypes.Presentation] =
        [
            DriveMimeMap.Pptx, "application/vnd.oasis.opendocument.presentation", DriveMimeMap.Pdf, "text/plain", "image/jpeg",
            "image/png", "image/svg+xml",
        ],
        [DriveMimeTypes.Drawing] = [DriveMimeMap.Pdf, "image/jpeg", "image/png", "image/svg+xml"],
        [DriveMimeTypes.Script] = ["application/vnd.google-apps.script+json"],
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private readonly FrozenDictionary<string, IReadOnlyList<ExportFormat>> _formats;

    public DriveExportCatalog(IReadOnlyDictionary<string, List<string>>? accountTable)
    {
        var formats = new Dictionary<string, IReadOnlyList<ExportFormat>>(StringComparer.Ordinal);
        foreach ((string source, string[] targets) in Documented)
        {
            formats[source] = Build(targets);
        }

        if (accountTable is not null)
        {
            foreach ((string source, List<string> targets) in accountTable)
            {
                if (DriveMimeTypes.IsNativeDocument(source) && targets is { Count: > 0 })
                {
                    formats[source] = Build(targets);
                }
            }
        }

        _formats = formats.ToFrozenDictionary(StringComparer.Ordinal);
    }

    /// <summary>The table of the API documentation alone.</summary>
    public static DriveExportCatalog Default { get; } = new(null);

    /// <summary>The formats a document of this type can be exported to; empty for types without export (forms, sites).</summary>
    public IReadOnlyList<ExportFormat> For(string? mimeType) =>
        mimeType is not null && _formats.TryGetValue(mimeType, out IReadOnlyList<ExportFormat>? formats) ? formats : [];

    /// <summary>The office format of a document type (word processing, spreadsheet, presentation); <c>null</c> when it has none.</summary>
    public ExportFormat? OfficeFormat(string? mimeType)
    {
        foreach (ExportFormat format in For(mimeType))
        {
            if (format.Extension is ".docx" or ".xlsx" or ".pptx")
            {
                return format;
            }
        }

        return null;
    }

    /// <summary>PDF, when the document type can be exported to it.</summary>
    public ExportFormat? PdfFormat(string? mimeType)
    {
        foreach (ExportFormat format in For(mimeType))
        {
            if (string.Equals(format.MimeType, DriveMimeMap.Pdf, StringComparison.OrdinalIgnoreCase))
            {
                return format;
            }
        }

        return null;
    }

    private static IReadOnlyList<ExportFormat> Build(IEnumerable<string> targets)
    {
        var list = new List<ExportFormat>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string target in targets)
        {
            if (DriveMimeMap.ExtensionOf(target) is { } extension && seen.Add(target))
            {
                list.Add(new ExportFormat(target, extension));
            }
        }

        // Office formats first, PDF next, then the service's order.
        return
        [
            .. list.Where(format => format.Extension is ".docx" or ".xlsx" or ".pptx"),
            .. list.Where(format => format.Extension == ".pdf"),
            .. list.Where(format => format.Extension is not ".docx" and not ".xlsx" and not ".pptx" and not ".pdf"),
        ];
    }
}

/// <summary>Turns Drive resources into <see cref="StorageItem"/>s.</summary>
internal static class DriveItemMapper
{
    /// <summary>The handle of a file resource: a shortcut handle for shortcuts with a target, the plain id otherwise.</summary>
    public static ItemId HandleOf(DriveFile file) =>
        file.IsShortcut && file.ShortcutDetails?.TargetId is { } target && DriveHandle.IsValidFileId(target)
            ? DriveHandle.ForShortcut(file.Id!, target)
            : DriveHandle.ForFile(file.Id!);

    /// <summary>
    /// Maps a file resource. <paramref name="parent"/> is the handle of the folder the item was found in;
    /// <c>null</c> takes the resource's first parent.
    /// </summary>
    public static StorageItem ToItem(DriveFile file, ItemId? parent, DriveExportCatalog exports, bool trashed = false)
    {
        ArgumentNullException.ThrowIfNull(file);
        string mime = file.MimeType ?? DriveMimeTypes.OctetStream;
        ItemKind kind;
        string? kindMime = mime;
        ItemId? targetId = null;
        ItemFlags flags = ItemFlags.None;
        if (file.IsShortcut)
        {
            DriveShortcutDetails? details = file.ShortcutDetails;
            if (details?.TargetId is { } target && DriveHandle.IsValidFileId(target))
            {
                targetId = DriveHandle.ForFile(target);
                kindMime = details.TargetMimeType;
                kind = kindMime switch
                {
                    null => ItemKind.Link,
                    DriveMimeTypes.Folder => ItemKind.Folder,
                    DriveMimeTypes.Shortcut => ItemKind.Link,
                    _ when DriveMimeTypes.IsNativeDocument(kindMime) => ItemKind.NativeDocument,
                    _ => ItemKind.File,
                };
            }
            else
            {
                kind = ItemKind.Link;
                flags |= ItemFlags.BrokenLink;
            }
        }
        else if (file.IsFolder)
        {
            kind = ItemKind.Folder;
        }
        else if (DriveMimeTypes.IsNativeDocument(mime))
        {
            kind = ItemKind.NativeDocument;
        }
        else
        {
            kind = ItemKind.File;
        }

        if (file.Shared == true)
        {
            flags |= ItemFlags.Shared;
        }

        if (file.OwnedByMe == false && file.DriveId is null)
        {
            flags |= ItemFlags.SharedWithMe;
        }

        DriveFileCapabilities? capabilities = file.Capabilities;
        bool restricted = file.ContentRestrictions?.Exists(restriction => restriction.ReadOnly == true) == true;
        if (capabilities?.CanEdit == false || restricted)
        {
            flags |= ItemFlags.ReadOnly;
        }

        if (capabilities?.CanDownload == false)
        {
            flags |= ItemFlags.NotDownloadable;
        }

        if (file.HasThumbnail == true)
        {
            flags |= ItemFlags.HasThumbnail;
        }

        if (file.HeadRevisionId is not null)
        {
            flags |= ItemFlags.Versioned;
        }

        if (trashed || file.IsTrashed)
        {
            flags |= ItemFlags.Trashed;
        }

        var hashes = new List<ContentHash>(3);
        if (kind == ItemKind.File && !file.IsShortcut)
        {
            AddHash(hashes, HashAlgorithms.Md5, file.Md5Checksum);
            AddHash(hashes, HashAlgorithms.Sha1, file.Sha1Checksum);
            AddHash(hashes, HashAlgorithms.Sha256, file.Sha256Checksum);
        }

        string? owner = file.Owners is { Count: > 0 } owners
            ? owners[0].DisplayName ?? owners[0].EmailAddress
            : file.LastModifyingUser?.DisplayName ?? file.LastModifyingUser?.EmailAddress;

        return new StorageItem
        {
            Id = HandleOf(file),
            ParentId = parent ?? (file.Parents is { Count: > 0 } parents && DriveHandle.IsValidFileId(parents[0]) ? DriveHandle.ForFile(parents[0]) : null),
            Name = file.Name ?? string.Empty,
            Kind = kind,
            Size = kind == ItemKind.File && !file.IsShortcut ? file.Size : null,
            ModifiedUtc = file.ModifiedTime?.ToUniversalTime(),
            CreatedUtc = file.CreatedTime?.ToUniversalTime(),
            Version = file.IsShortcut ? null : file.Version?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ContentVersion = file.IsShortcut ? null : file.HeadRevisionId ?? file.Md5Checksum,
            Hashes = hashes,
            Flags = flags,
            Permissions = capabilities is null ? null : MapPermissions(capabilities, kind),
            MimeType = file.IsShortcut ? kindMime : mime,
            TargetId = kind == ItemKind.Link ? targetId : null,
            WebUrl = Uri.TryCreate(file.WebViewLink, UriKind.Absolute, out Uri? web) ? web : null,
            ExportFormats = kind == ItemKind.NativeDocument ? exports.For(kindMime) : [],
            Owner = owner,
            ContainerId = file.DriveId,
        };
    }

    /// <summary>
    /// Maps a shortcut together with its target: the target's content facts under the shortcut's handle,
    /// name and place.
    /// </summary>
    public static StorageItem ToShortcutItem(DriveFile shortcut, DriveFile target, ItemId? parent, DriveExportCatalog exports)
    {
        StorageItem resolved = ToItem(target, parent, exports);
        StorageItem own = ToItem(shortcut, parent, exports);
        return resolved with
        {
            Id = own.Id,
            ParentId = own.ParentId,
            Name = own.Name,
            Flags = resolved.Flags & ~ItemFlags.Trashed,
        };
    }

    /// <summary>A shared drive as a folder of the synthetic "shared drives" root.</summary>
    public static StorageItem ToItem(SharedDrive drive, ItemId parent, Uri webBase)
    {
        ArgumentNullException.ThrowIfNull(drive);
        SharedDriveCapabilities? capabilities = drive.Capabilities;
        ItemPermissions? permissions = null;
        if (capabilities is not null)
        {
            permissions = ItemPermissions.None;
            Add(ref permissions, capabilities.CanListChildren != false, ItemPermissions.Read | ItemPermissions.ListChildren);
            Add(ref permissions, capabilities.CanAddChildren == true, ItemPermissions.AddChildren | ItemPermissions.Write);
            Add(ref permissions, capabilities.CanShare == true, ItemPermissions.Share);
            Add(ref permissions, capabilities.CanReadRevisions == true, ItemPermissions.ReadRevisions);
            Add(ref permissions, capabilities.CanCopy == true, ItemPermissions.Copy);
        }

        return new StorageItem
        {
            Id = DriveHandle.ForFile(drive.Id!),
            ParentId = parent,
            Name = drive.Name ?? string.Empty,
            Kind = ItemKind.Folder,
            CreatedUtc = drive.CreatedTime?.ToUniversalTime(),
            ModifiedUtc = drive.CreatedTime?.ToUniversalTime(),
            Flags = ItemFlags.Shared | ItemFlags.ShareRoot | (capabilities?.CanAddChildren == false ? ItemFlags.ReadOnly : ItemFlags.None),
            Permissions = permissions,
            MimeType = DriveMimeTypes.Folder,
            WebUrl = new Uri(webBase, "drive/folders/" + drive.Id),
            ContainerId = drive.Id,
        };
    }

    private static void AddHash(List<ContentHash> hashes, string algorithm, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            hashes.Add(new ContentHash(algorithm, value.ToLowerInvariant()));
        }
    }

    private static ItemPermissions MapPermissions(DriveFileCapabilities capabilities, ItemKind kind)
    {
        ItemPermissions? result = null;
        bool folder = kind == ItemKind.Folder;
        Add(ref result, capabilities.CanDownload != false || folder, ItemPermissions.Read);
        Add(ref result, capabilities.CanEdit == true && !folder, ItemPermissions.Write);
        Add(ref result, folder && capabilities.CanListChildren != false, ItemPermissions.ListChildren);
        Add(ref result, folder && capabilities.CanAddChildren == true, ItemPermissions.AddChildren);
        Add(ref result, capabilities.CanRename == true, ItemPermissions.Rename);
        Add(ref result, capabilities.CanMoveItemWithinDrive == true, ItemPermissions.Move);
        Add(ref result, capabilities.CanTrash == true || capabilities.CanDelete == true, ItemPermissions.Delete);
        Add(ref result, capabilities.CanCopy == true, ItemPermissions.Copy);
        Add(ref result, capabilities.CanShare == true, ItemPermissions.Share);
        Add(ref result, capabilities.CanReadRevisions == true, ItemPermissions.ReadRevisions);
        return result ?? ItemPermissions.None;
    }

    private static void Add(ref ItemPermissions? permissions, bool condition, ItemPermissions flag)
    {
        if (condition)
        {
            permissions = (permissions ?? ItemPermissions.None) | flag;
        }
    }
}
