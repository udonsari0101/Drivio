using System.Globalization;
using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.MicrosoftGraph;

/// <summary>A drive as Graph reports it.</summary>
/// <param name="Id">The drive id (normalised).</param>
/// <param name="DriveType"><c>personal</c>, <c>business</c> or <c>documentLibrary</c>.</param>
/// <param name="Name">The drive's name (the library name of a site library).</param>
/// <param name="Owner">Display name of the owner, when reported.</param>
/// <param name="WebUrl">Address of the drive in the web interface, when reported.</param>
/// <param name="Quota">The quota, when reported.</param>
internal sealed record GraphDrive(string Id, string? DriveType, string? Name, string? Owner, Uri? WebUrl, SpaceInfo? Quota)
{
    /// <summary>Whether the drive is a consumer OneDrive.</summary>
    public bool IsPersonal => string.Equals(DriveType, "personal", StringComparison.OrdinalIgnoreCase);
}

/// <summary>A SharePoint site as Graph reports it.</summary>
/// <param name="Id">The site id (<c>host,siteCollectionId,webId</c>).</param>
/// <param name="DisplayName">The title of the site.</param>
/// <param name="Name">The site's name.</param>
/// <param name="WebUrl">The address of the site.</param>
internal sealed record GraphSite(string Id, string? DisplayName, string? Name, string? WebUrl)
{
    /// <summary>What to show: the title, the name, or the id.</summary>
    public string Label => DisplayName ?? Name ?? WebUrl ?? Id;
}

/// <summary>Reading the JSON shapes of Microsoft Graph without reflection.</summary>
internal static class GraphJson
{
    /// <summary>The string property, or <c>null</c>.</summary>
    public static string? GetString(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>The 64-bit number property, or <c>null</c>.</summary>
    public static long? GetInt64(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt64(out long number)
            ? number
            : null;

    /// <summary>The number property as a double, or <c>null</c>.</summary>
    public static double? GetDouble(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number
            ? value.GetDouble()
            : null;

    /// <summary>The object property, or <c>null</c>.</summary>
    public static JsonElement? GetObject(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Object
            ? value
            : null;

    /// <summary>Whether the object property (a facet) is present, also when it is empty.</summary>
    public static bool Has(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Object;

    /// <summary>The time property as UTC, or <c>null</c>.</summary>
    public static DateTimeOffset? GetTime(this JsonElement element, string name) =>
        element.GetString(name) is { } text
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset time)
            ? time.ToUniversalTime()
            : null;

    /// <summary>The display name of an identity set (<c>user</c>, then <c>group</c>, then <c>application</c>).</summary>
    public static string? GetIdentityName(this JsonElement element, string name)
    {
        if (element.GetObject(name) is not { } set)
        {
            return null;
        }

        foreach (string kind in (ReadOnlySpan<string>)["user", "group", "siteUser", "application"])
        {
            if (set.GetObject(kind) is { } identity && (identity.GetString("displayName") ?? identity.GetString("email")) is { Length: > 0 } display)
            {
                return display;
            }
        }

        return null;
    }

    /// <summary>The array property, or an empty sequence.</summary>
    public static IEnumerable<JsonElement> GetArray(this JsonElement element, string name)
    {
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement entry in value.EnumerateArray())
            {
                yield return entry;
            }
        }
    }

    /// <summary>Reads a drive resource.</summary>
    public static GraphDrive ReadDrive(JsonElement element)
    {
        string id = GraphIds.NormalizeDriveId(element.GetString("id")) ?? throw Malformed("drive");
        SpaceInfo? quota = null;
        if (element.GetObject("quota") is { } q)
        {
            long? total = q.GetInt64("total");
            long? used = q.GetInt64("used");
            long? remaining = q.GetInt64("remaining");
            long? deleted = q.GetInt64("deleted");
            quota = new SpaceInfo(
                total is >= 0 ? total : null,
                used is >= 0 ? used : null,
                remaining is >= 0 ? remaining : null,
                deleted is >= 0 ? deleted : null);
            if (quota.IsUnknown)
            {
                quota = null;
            }
        }

        return new GraphDrive(
            id,
            element.GetString("driveType"),
            element.GetString("name"),
            element.GetIdentityName("owner"),
            TryUri(element.GetString("webUrl")),
            quota);
    }

    /// <summary>Reads a site resource.</summary>
    public static GraphSite ReadSite(JsonElement element) =>
        new(element.GetString("id") ?? throw Malformed("site"), element.GetString("displayName"), element.GetString("name"), element.GetString("webUrl"));

    /// <summary>Whether a drive item JSON is a deletion (the <c>deleted</c> facet).</summary>
    public static bool IsDeleted(JsonElement element) => element.Has("deleted");

    /// <summary>
    /// Reads a drive item into a <see cref="StorageItem"/>. An item that stands for an item of another drive
    /// (the <c>remoteItem</c> facet: shared items added to the account's drive) is reported with the handle and
    /// the kind of the item it points to, under its own name.
    /// </summary>
    /// <param name="element">The driveItem JSON.</param>
    /// <param name="driveId">The drive the request addressed; used when the item does not name its drive.</param>
    /// <param name="mainDriveId">
    /// The drive the mount is based in; items elsewhere carry their drive as <see cref="StorageItem.ContainerId"/>.
    /// <c>null</c> for mounts that span drives without a main one (a site, the shared items): every item carries its drive.
    /// </param>
    /// <param name="parentOverride">The parent handle to report instead of the item's own (virtual folders); <c>null</c> to read it.</param>
    /// <param name="isRoot">The item is the root of the mount: no parent and an empty name.</param>
    public static StorageItem ReadItem(JsonElement element, string driveId, string? mainDriveId, ItemId? parentOverride = null, bool isRoot = false)
    {
        string id = element.GetString("id") ?? throw Malformed("driveItem");
        JsonElement? parentReference = element.GetObject("parentReference");
        string ownDrive = GraphIds.NormalizeDriveId(parentReference?.GetString("driveId")) ?? driveId;
        string? name = element.GetString("name");

        JsonElement source = element;
        string targetDrive = ownDrive;
        string targetId = id;
        ItemFlags flags = ItemFlags.None;
        ItemKind kind;
        if (element.GetObject("remoteItem") is { } remote && !element.Has("file") && !element.Has("folder"))
        {
            source = remote;
            targetId = remote.GetString("id") ?? id;
            targetDrive = GraphIds.NormalizeDriveId(remote.GetObject("parentReference")?.GetString("driveId")) ?? ownDrive;
            name ??= remote.GetString("name");
            flags |= ItemFlags.SharedWithMe;
            kind = remote.Has("folder") || remote.Has("package") ? ItemKind.Folder : remote.Has("file") ? ItemKind.File : ItemKind.Link;
        }
        else
        {
            kind = element.Has("folder") || element.Has("package") || element.Has("root") ? ItemKind.Folder : ItemKind.File;
        }

        if (source.Has("package"))
        {
            flags |= ItemFlags.Package;
        }

        if (source.Has("shared") || element.Has("shared"))
        {
            flags |= ItemFlags.Shared;
        }

        if (source.GetObject("publication") is { } publication
            && string.Equals(publication.GetString("level"), "checkout", StringComparison.OrdinalIgnoreCase))
        {
            flags |= ItemFlags.CheckedOut;
        }

        JsonElement? fileSystem = source.GetObject("fileSystemInfo") ?? element.GetObject("fileSystemInfo");
        DateTimeOffset? modified = fileSystem?.GetTime("lastModifiedDateTime") ?? source.GetTime("lastModifiedDateTime") ?? element.GetTime("lastModifiedDateTime");
        DateTimeOffset? created = fileSystem?.GetTime("createdDateTime") ?? source.GetTime("createdDateTime") ?? element.GetTime("createdDateTime");

        ItemId handle = kind == ItemKind.Link ? GraphIds.Of(ownDrive, id) : GraphIds.Of(targetDrive, targetId);
        ItemId? parent = null;
        if (!isRoot)
        {
            parent = parentOverride ?? (parentReference?.GetString("id") is { } parentId ? GraphIds.Of(ownDrive, parentId) : null);
        }

        JsonElement? file = source.GetObject("file");
        return new StorageItem
        {
            Id = handle,
            ParentId = parent,
            Name = isRoot ? string.Empty : name ?? string.Empty,
            Kind = kind,
            Size = kind == ItemKind.File ? source.GetInt64("size") ?? element.GetInt64("size") : null,
            ModifiedUtc = modified,
            CreatedUtc = created,
            AccessedUtc = fileSystem?.GetTime("lastAccessedDateTime"),
            Version = source.GetString("eTag") ?? element.GetString("eTag"),
            ContentVersion = kind == ItemKind.File ? source.GetString("cTag") : null,
            Hashes = file is { } f ? ReadHashes(f) : [],
            Flags = flags,
            MimeType = file?.GetString("mimeType"),
            TargetId = kind == ItemKind.Link ? GraphIds.Of(targetDrive, targetId) : null,
            WebUrl = TryUri(source.GetString("webUrl") ?? element.GetString("webUrl")),
            Owner = source.GetObject("shared")?.GetIdentityName("owner")
                ?? source.GetIdentityName("createdBy")
                ?? source.GetIdentityName("lastModifiedBy"),
            ContainerId = mainDriveId is null || !string.Equals(targetDrive, mainDriveId, StringComparison.Ordinal) ? targetDrive : null,
            ChildCount = source.GetObject("folder")?.GetInt64("childCount") is { } count and >= 0 and <= int.MaxValue ? (int)count : null,
        };
    }

    /// <summary>
    /// The shortcut item itself when a drive item stands for an item of another drive (the <c>remoteItem</c>
    /// facet without a <c>file</c> or <c>folder</c> facet of its own); <c>null</c> otherwise.
    /// </summary>
    public static GraphRef? TryGetShortcut(JsonElement element, string driveId)
    {
        if (element.GetObject("remoteItem") is null || element.Has("file") || element.Has("folder") || element.GetString("id") is not { } id)
        {
            return null;
        }

        string drive = GraphIds.NormalizeDriveId(element.GetObject("parentReference")?.GetString("driveId")) ?? driveId;
        return drive.Length == 0 ? null : new GraphRef(drive, id);
    }

    /// <summary>The digests of a <c>file</c> facet, converted to lower-case hexadecimal.</summary>
    public static IReadOnlyList<ContentHash> ReadHashes(JsonElement file)
    {
        if (file.GetObject("hashes") is not { } hashes)
        {
            return [];
        }

        var result = new List<ContentHash>(3);
        if (hashes.GetString("quickXorHash") is { Length: > 0 } quickXor)
        {
            try
            {
                byte[] bytes = Convert.FromBase64String(quickXor);
                if (bytes.Length == QuickXorHash.HashSize)
                {
                    result.Add(new ContentHash(HashAlgorithms.QuickXor, Convert.ToHexStringLower(bytes)));
                }
            }
            catch (FormatException)
            {
                // A digest that cannot be read is not reported; the item stays usable without it.
            }
        }

        AddHex(result, HashAlgorithms.Sha1, hashes.GetString("sha1Hash"), 40);
        AddHex(result, HashAlgorithms.Sha256, hashes.GetString("sha256Hash"), 64);
        return result;
    }

    /// <summary>An absolute address, or <c>null</c>.</summary>
    public static Uri? TryUri(string? text) =>
        !string.IsNullOrWhiteSpace(text) && Uri.TryCreate(text, UriKind.Absolute, out Uri? uri) ? uri : null;

    /// <summary>The failure of an answer whose shape is not the documented one.</summary>
    public static StorageException Malformed(string what) =>
        new(StorageErrorKind.Transient, $"The service answered with a {what} that could not be read.") { ProviderCode = "malformed.response" };

    private static void AddHex(List<ContentHash> result, string algorithm, string? value, int length)
    {
        if (value is { } text && text.Length == length)
        {
            foreach (char c in text)
            {
                if (!char.IsAsciiHexDigit(c))
                {
                    return;
                }
            }

            result.Add(new ContentHash(algorithm, text.ToLowerInvariant()));
        }
    }
}
