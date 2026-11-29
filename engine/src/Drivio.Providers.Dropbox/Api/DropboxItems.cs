using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.Dropbox.Api;

/// <summary>One entry of a listing or change feed: a file or folder, or a deletion.</summary>
/// <param name="PathLower">The lower-case path (relative to the root namespace).</param>
/// <param name="Name">The name as the service keeps it.</param>
/// <param name="Item">The item; <c>null</c> for a deletion.</param>
internal readonly record struct DropboxEntry(string PathLower, string Name, StorageItem? Item)
{
    /// <summary>Whether the entry reports a deletion.</summary>
    public bool IsDeleted => Item is null;
}

/// <summary>Turns the metadata documents of the API into <see cref="StorageItem"/>s.</summary>
internal static class DropboxItems
{
    /// <summary>The permissions on a read-only shared item: everything that does not change it.</summary>
    private const ItemPermissions ReadOnlyPermissions =
        ItemPermissions.Read | ItemPermissions.ListChildren | ItemPermissions.Copy | ItemPermissions.ReadRevisions;

    /// <summary>The export formats the provider knows by name, with their MIME type and extension.</summary>
    private static readonly Dictionary<string, (string Mime, string Extension)> KnownFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        ["html"] = ("text/html", ".html"),
        ["markdown"] = ("text/markdown", ".md"),
        ["txt"] = ("text/plain", ".txt"),
        ["pdf"] = ("application/pdf", ".pdf"),
        ["docx"] = ("application/vnd.openxmlformats-officedocument.wordprocessingml.document", ".docx"),
        ["xlsx"] = ("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", ".xlsx"),
        ["pptx"] = ("application/vnd.openxmlformats-officedocument.presentationml.presentation", ".pptx"),
        ["odt"] = ("application/vnd.oasis.opendocument.text", ".odt"),
        ["ods"] = ("application/vnd.oasis.opendocument.spreadsheet", ".ods"),
        ["odp"] = ("application/vnd.oasis.opendocument.presentation", ".odp"),
        ["rtf"] = ("application/rtf", ".rtf"),
        ["csv"] = ("text/csv", ".csv"),
        ["png"] = ("image/png", ".png"),
        ["jpg"] = ("image/jpeg", ".jpg"),
    };

    /// <summary>The MIME type prefix of export formats the provider has no table entry for.</summary>
    private const string UnknownFormatMimePrefix = "application/x-dropbox-export-";

    /// <summary>The root folder.</summary>
    public static StorageItem Root { get; } = StorageItem.Folder(DropboxPaths.RootId, string.Empty);

    /// <summary>Reads one metadata document (<c>.tag</c> file, folder or deleted).</summary>
    /// <param name="metadata">The document.</param>
    /// <param name="parentPath">The lower-case path of the listed folder, used when the service omits <c>path_lower</c>; <c>null</c> when unknown.</param>
    /// <returns>The entry, or <c>null</c> when the document cannot be placed (no path at all).</returns>
    public static DropboxEntry? ReadEntry(JsonElement metadata, string? parentPath = null)
    {
        string tag = DropboxJson.Tag(metadata) ?? "file";
        string? display = DropboxJson.String(metadata, "path_display");
        string name = DropboxJson.String(metadata, "name") ?? (display is null ? string.Empty : DropboxPaths.NameOf(display));
        string? lower = DropboxJson.String(metadata, "path_lower");
        if (lower is null)
        {
            if (display is not null)
            {
                lower = DropboxPaths.Lower(display);
            }
            else if (parentPath is not null && name.Length > 0)
            {
                lower = parentPath + "/" + DropboxPaths.Lower(name);
            }
            else
            {
                return null;
            }
        }

        if (lower.Length == 0 || lower[0] != '/')
        {
            return null;
        }

        return tag switch
        {
            "deleted" => new DropboxEntry(lower, name, null),
            "folder" => new DropboxEntry(lower, name, Folder(metadata, lower, name)),
            _ => new DropboxEntry(lower, name, File(metadata, lower, name)),
        };
    }

    /// <summary>Reads a metadata document that must describe a live file or folder.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.Transient"/> when the document is not usable.</exception>
    public static StorageItem ReadItem(JsonElement metadata, string operation) =>
        ReadEntry(metadata) is { Item: { } item }
            ? item
            : throw new StorageException(StorageErrorKind.Transient, $"{operation}: the service answered without usable metadata.");

    /// <summary>The service's name of an export format for a MIME type of <see cref="StorageItem.ExportFormats"/>; <c>null</c> when unknown.</summary>
    public static string? FormatForMime(string mime, StorageItem item)
    {
        foreach (string format in item.ExportFormats.Select(f => f.MimeType))
        {
            if (!string.Equals(format, mime, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (mime.StartsWith(UnknownFormatMimePrefix, StringComparison.OrdinalIgnoreCase))
            {
                return mime[UnknownFormatMimePrefix.Length..];
            }

            foreach (KeyValuePair<string, (string Mime, string Extension)> known in KnownFormats)
            {
                if (string.Equals(known.Value.Mime, mime, StringComparison.OrdinalIgnoreCase))
                {
                    return known.Key;
                }
            }
        }

        return null;
    }

    private static StorageItem Folder(JsonElement metadata, string lower, string name)
    {
        ItemFlags flags = ItemFlags.None;
        ItemPermissions? permissions = null;
        if (DropboxJson.String(metadata, "shared_folder_id") is not null)
        {
            flags |= ItemFlags.Shared | ItemFlags.ShareRoot;
        }

        if (DropboxJson.String(metadata, "parent_shared_folder_id") is not null)
        {
            flags |= ItemFlags.Shared;
        }

        if (DropboxJson.Child(metadata, "sharing_info") is { } sharing)
        {
            if (DropboxJson.String(sharing, "shared_folder_id") is not null)
            {
                flags |= ItemFlags.Shared | ItemFlags.ShareRoot;
            }

            if (DropboxJson.String(sharing, "parent_shared_folder_id") is not null)
            {
                flags |= ItemFlags.Shared;
            }

            if (DropboxJson.Boolean(sharing, "no_access"))
            {
                // The folder is visible but its content is not.
                flags |= ItemFlags.ReadOnly;
                permissions = ItemPermissions.None;
            }
            else if (DropboxJson.Boolean(sharing, "traverse_only"))
            {
                // Only the sub-folders the account has access to can be reached.
                flags |= ItemFlags.ReadOnly;
                permissions = ItemPermissions.ListChildren;
            }
            else if (DropboxJson.Boolean(sharing, "read_only"))
            {
                flags |= ItemFlags.ReadOnly;
                permissions = ReadOnlyPermissions;
            }
        }

        return new StorageItem
        {
            Id = DropboxPaths.FromApi(lower),
            ParentId = DropboxPaths.ParentOf(lower),
            Name = name,
            Kind = ItemKind.Folder,
            Flags = flags,
            Permissions = permissions,
        };
    }

    private static StorageItem File(JsonElement metadata, string lower, string name)
    {
        ItemFlags flags = ItemFlags.Versioned;
        ItemPermissions? permissions = null;
        if (DropboxJson.String(metadata, "parent_shared_folder_id") is not null)
        {
            flags |= ItemFlags.Shared;
        }

        if (DropboxJson.Child(metadata, "sharing_info") is { } sharing)
        {
            flags |= ItemFlags.Shared;
            if (DropboxJson.Boolean(sharing, "read_only"))
            {
                flags |= ItemFlags.ReadOnly;
                permissions = ReadOnlyPermissions;
            }
        }

        if (DropboxJson.Child(metadata, "file_lock_info") is { } fileLock
            && (DropboxJson.String(fileLock, "lockholder_name") is not null || DropboxJson.Boolean(fileLock, "is_lockholder")))
        {
            flags |= ItemFlags.Locked;
        }

        string? hash = DropboxJson.String(metadata, "content_hash")?.ToLowerInvariant();
        bool downloadable = DropboxJson.Boolean(metadata, "is_downloadable", fallback: true);
        IReadOnlyList<ExportFormat> exports = downloadable ? [] : ReadExportFormats(metadata);
        ItemKind kind = ItemKind.File;
        if (!downloadable)
        {
            if (exports.Count > 0)
            {
                kind = ItemKind.NativeDocument;
            }
            else
            {
                flags |= ItemFlags.NotDownloadable;
            }
        }

        return new StorageItem
        {
            Id = DropboxPaths.FromApi(lower),
            ParentId = DropboxPaths.ParentOf(lower),
            Name = name,
            Kind = kind,
            Size = kind == ItemKind.NativeDocument ? null : DropboxJson.Int64(metadata, "size"),
            ModifiedUtc = DropboxJson.Time(metadata, "client_modified") ?? DropboxJson.Time(metadata, "server_modified"),
            Version = DropboxJson.String(metadata, "rev"),
            ContentVersion = hash,
            Hashes = hash is null ? [] : [new ContentHash(DropboxConstants.HashAlgorithm, hash)],
            Flags = flags,
            Permissions = permissions,
            ExportFormats = exports,
        };
    }

    private static IReadOnlyList<ExportFormat> ReadExportFormats(JsonElement metadata)
    {
        if (DropboxJson.Child(metadata, "export_info") is not { } info)
        {
            return [];
        }

        var names = new List<string>();
        if (DropboxJson.String(info, "export_as") is { Length: > 0 } exportAs)
        {
            names.Add(exportAs);
        }

        foreach (JsonElement option in DropboxJson.Array(info, "export_options"))
        {
            if (option.ValueKind == JsonValueKind.String && option.GetString() is { Length: > 0 } format
                && !names.Contains(format, StringComparer.OrdinalIgnoreCase))
            {
                names.Add(format);
            }
        }

        var formats = new List<ExportFormat>(names.Count);
        foreach (string format in names)
        {
            if (!format.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            {
                continue;
            }

            formats.Add(KnownFormats.TryGetValue(format, out (string Mime, string Extension) known)
                ? new ExportFormat(known.Mime, known.Extension)
                : new ExportFormat(UnknownFormatMimePrefix + format.ToLowerInvariant(), "." + format.ToLowerInvariant()));
        }

        return formats;
    }
}
