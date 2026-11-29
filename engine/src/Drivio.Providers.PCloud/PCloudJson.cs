using System.Globalization;
using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.PCloud;

/// <summary>Reads members of the service's JSON answers, which give numbers as numbers or as text and times as timestamps or RFC 2822 text.</summary>
internal static class PCloudJson
{
    /// <summary>The member, or <c>null</c> when it is absent or JSON null.</summary>
    public static JsonElement? Get(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) && value.ValueKind != JsonValueKind.Null
            ? value
            : null;

    /// <summary>A text member.</summary>
    public static string? GetString(JsonElement element, string name) => Get(element, name) is { } value
        ? value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        }
        : null;

    /// <summary>A signed 64-bit number given as number or numeric text.</summary>
    public static long? GetInt64(JsonElement element, string name)
    {
        if (Get(element, name) is not { } value)
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number))
        {
            return number;
        }

        return value.ValueKind == JsonValueKind.String
            && long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed)
            ? parsed
            : null;
    }

    /// <summary>An unsigned 64-bit number (the content hash of the metadata).</summary>
    public static ulong? GetUInt64(JsonElement element, string name)
    {
        if (Get(element, name) is not { } value)
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetUInt64(out ulong number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long signed))
        {
            return unchecked((ulong)signed);
        }

        return value.ValueKind == JsonValueKind.String
            && ulong.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out ulong parsed)
            ? parsed
            : null;
    }

    /// <summary>A boolean given as true/false or as 0/1.</summary>
    public static bool GetBoolean(JsonElement element, string name, bool fallback = false)
    {
        if (Get(element, name) is not { } value)
        {
            return fallback;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => value.TryGetInt64(out long number) ? number != 0 : fallback,
            JsonValueKind.String => value.GetString() is "1" or "true",
            _ => fallback,
        };
    }

    /// <summary>
    /// A time: a Unix timestamp (the answers to requests with <c>timeformat=timestamp</c>) or the default
    /// RFC 2822 text such as <c>Wed, 02 Oct 2013 13:11:53 +0000</c>.
    /// </summary>
    public static DateTimeOffset? GetTime(JsonElement element, string name)
    {
        if (Get(element, name) is not { } value)
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long seconds))
        {
            return FromUnix(seconds);
        }

        return value.ValueKind == JsonValueKind.String ? ParseTime(value.GetString()) : null;
    }

    /// <summary>Parses a timestamp or RFC 2822 date text.</summary>
    public static DateTimeOffset? ParseTime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        string trimmed = text.Trim();
        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long seconds))
        {
            return FromUnix(seconds);
        }

        // "+0000" -> "+00:00" so that the invariant pattern can read the offset.
        if (trimmed.Length > 5 && trimmed[^5] is '+' or '-' && trimmed[^6] == ' ')
        {
            trimmed = trimmed[..^2] + ":" + trimmed[^2..];
        }

        return DateTimeOffset.TryParseExact(
            trimmed,
            ["ddd, dd MMM yyyy HH:mm:ss zzz", "ddd, d MMM yyyy HH:mm:ss zzz", "dd MMM yyyy HH:mm:ss zzz"],
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal,
            out DateTimeOffset parsed)
            ? parsed.ToUniversalTime()
            : null;
    }

    /// <summary>Seconds since 1970 as a UTC time; <c>null</c> for values outside the calendar.</summary>
    public static DateTimeOffset? FromUnix(long seconds) =>
        seconds is >= -62135596800 and <= 253402300799 ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;

    /// <summary>A time as whole Unix seconds, for parameters.</summary>
    public static string ToUnix(DateTimeOffset time) => time.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// One entry of the service's metadata structure: a file or a folder, live or in the trash.
/// </summary>
internal sealed record PCloudEntry
{
    public required bool IsFolder { get; init; }

    /// <summary>The folder id (folders) or file id (files).</summary>
    public required long Id { get; init; }

    public required string Name { get; init; }

    public long? ParentFolderId { get; init; }

    public DateTimeOffset? Created { get; init; }

    public DateTimeOffset? Modified { get; init; }

    public long? Size { get; init; }

    public ulong? Hash { get; init; }

    public string? ContentType { get; init; }

    public bool IsMine { get; init; } = true;

    public bool IsShared { get; init; }

    public bool CanRead { get; init; } = true;

    public bool CanModify { get; init; } = true;

    public bool CanDelete { get; init; } = true;

    public bool CanCreate { get; init; } = true;

    public bool IsDeleted { get; init; }

    /// <summary>For trash entries: the folder the item was in before it was deleted.</summary>
    public long? OriginalParentFolderId { get; init; }

    /// <summary>The file this one replaced in the same operation (<c>deletedfileid</c>).</summary>
    public long? DeletedFileId { get; init; }

    /// <summary>The children, when the answer includes them.</summary>
    public IReadOnlyList<PCloudEntry>? Contents { get; init; }

    /// <summary>The item's handle: <c>d</c> or <c>f</c> followed by the id, as the service spells its own <c>id</c> member.</summary>
    public ItemId ItemId => PCloudIds.For(IsFolder, Id);

    /// <summary>Whether this is the account's root folder.</summary>
    public bool IsRoot => IsFolder && Id == PCloudConstants.RootFolderId;

    /// <summary>Reads a metadata object; <c>null</c> when it has neither a folder id nor a file id.</summary>
    /// <param name="element">The metadata object.</param>
    /// <param name="withContents">Read the <c>contents</c> array too.</param>
    public static PCloudEntry? Parse(JsonElement element, bool withContents = false)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        bool isFolder = PCloudJson.GetBoolean(element, "isfolder");
        long? id = isFolder ? PCloudJson.GetInt64(element, "folderid") : PCloudJson.GetInt64(element, "fileid");
        id ??= PCloudIds.TryParse(PCloudJson.GetString(element, "id"), out bool idIsFolder, out long parsed) && idIsFolder == isFolder ? parsed : null;
        if (id is null)
        {
            return null;
        }

        List<PCloudEntry>? contents = null;
        if (withContents && PCloudJson.Get(element, "contents") is { ValueKind: JsonValueKind.Array } array)
        {
            contents = new List<PCloudEntry>(array.GetArrayLength());
            foreach (JsonElement child in array.EnumerateArray())
            {
                if (Parse(child) is { } entry)
                {
                    contents.Add(entry);
                }
            }
        }

        bool isMine = PCloudJson.GetBoolean(element, "ismine", fallback: true);
        return new PCloudEntry
        {
            IsFolder = isFolder,
            Id = id.Value,
            Name = PCloudJson.GetString(element, "name") ?? string.Empty,
            ParentFolderId = PCloudJson.GetInt64(element, "parentfolderid"),
            Created = PCloudJson.GetTime(element, "created"),
            Modified = PCloudJson.GetTime(element, "modified"),
            Size = isFolder ? null : PCloudJson.GetInt64(element, "size"),
            Hash = isFolder ? null : PCloudJson.GetUInt64(element, "hash"),
            ContentType = isFolder ? null : PCloudJson.GetString(element, "contenttype"),
            IsMine = isMine,
            IsShared = PCloudJson.GetBoolean(element, "isshared"),
            CanRead = isMine || PCloudJson.GetBoolean(element, "canread", fallback: true),
            CanModify = isMine || PCloudJson.GetBoolean(element, "canmodify", fallback: true),
            CanDelete = isMine || PCloudJson.GetBoolean(element, "candelete", fallback: true),
            CanCreate = isMine || PCloudJson.GetBoolean(element, "cancreate", fallback: true),
            IsDeleted = PCloudJson.GetBoolean(element, "isdeleted"),
            OriginalParentFolderId = PCloudJson.GetInt64(element, "origparentfolderid"),
            DeletedFileId = PCloudJson.GetInt64(element, "deletedfileid"),
            Contents = contents,
        };
    }

    /// <summary>The content hash as the provider-neutral digest (16 lower-case hexadecimal digits).</summary>
    public ContentHash? ServiceHash => Hash is { } hash
        ? new ContentHash(HashAlgorithms.ServiceSpecific, hash.ToString("x16", CultureInfo.InvariantCulture))
        : null;

    /// <summary>The change token of the content: the content hash (files only).</summary>
    public string? ContentVersion => Hash?.ToString(CultureInfo.InvariantCulture);

    /// <summary>The change token of the item: content hash and modification time.</summary>
    public string Version
    {
        get
        {
            string modified = Modified?.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) ?? "0";
            return IsFolder ? "m" + modified : ContentVersion + ":" + modified;
        }
    }

    /// <summary>Converts the entry into the provider-neutral item.</summary>
    /// <param name="extraHashes">Further digests (from <c>checksumfile</c>); <c>null</c> for none.</param>
    public StorageItem ToItem(IReadOnlyList<ContentHash>? extraHashes = null)
    {
        var hashes = new List<ContentHash>(3);
        if (ServiceHash is { } service)
        {
            hashes.Add(service);
        }

        if (extraHashes is not null)
        {
            foreach (ContentHash extra in extraHashes)
            {
                if (hashes.TrueForAll(existing => !string.Equals(existing.Algorithm, extra.Algorithm, StringComparison.Ordinal)))
                {
                    hashes.Add(extra);
                }
            }
        }

        ItemFlags flags = ItemFlags.None;
        if (IsShared)
        {
            flags |= ItemFlags.Shared;
        }

        if (!IsMine)
        {
            flags |= ItemFlags.SharedWithMe;
            if (!CanModify)
            {
                flags |= ItemFlags.ReadOnly;
            }
        }

        if (IsDeleted)
        {
            flags |= ItemFlags.Trashed;
        }

        return new StorageItem
        {
            Id = ItemId,
            ParentId = IsRoot || ParentFolderId is null ? null : PCloudIds.Folder(ParentFolderId.Value),
            Name = IsRoot ? string.Empty : Name,
            Kind = IsFolder ? ItemKind.Folder : ItemKind.File,
            Size = IsFolder ? null : Size ?? 0,
            ModifiedUtc = Modified,
            CreatedUtc = Created,
            Version = Version,
            ContentVersion = IsFolder ? null : ContentVersion,
            Hashes = hashes,
            Flags = flags,
            Permissions = IsMine ? null : Permissions(),
            MimeType = ContentType,
        };
    }

    private ItemPermissions Permissions()
    {
        ItemPermissions permissions = ItemPermissions.None;
        if (CanRead)
        {
            permissions |= ItemPermissions.Read | ItemPermissions.Copy | ItemPermissions.ReadRevisions;
            if (IsFolder)
            {
                permissions |= ItemPermissions.ListChildren;
            }
        }

        if (CanModify)
        {
            permissions |= ItemPermissions.Write | ItemPermissions.Rename | ItemPermissions.Move;
        }

        if (CanDelete)
        {
            permissions |= ItemPermissions.Delete;
        }

        if (IsFolder && CanCreate)
        {
            permissions |= ItemPermissions.AddChildren;
        }

        return permissions;
    }
}

/// <summary>The handles of the provider: <c>d&lt;folderid&gt;</c> and <c>f&lt;fileid&gt;</c>.</summary>
internal static class PCloudIds
{
    /// <summary>The handle of the account's root folder.</summary>
    public static ItemId Root { get; } = Folder(PCloudConstants.RootFolderId);

    public static ItemId Folder(long id) => new("d" + id.ToString(CultureInfo.InvariantCulture));

    public static ItemId File(long id) => new("f" + id.ToString(CultureInfo.InvariantCulture));

    public static ItemId For(bool isFolder, long id) => isFolder ? Folder(id) : File(id);

    /// <summary>Splits a handle; <c>false</c> for text this provider did not issue.</summary>
    public static bool TryParse(string? text, out bool isFolder, out long id)
    {
        isFolder = false;
        id = 0;
        if (string.IsNullOrEmpty(text) || text.Length < 2 || text[0] is not ('d' or 'f'))
        {
            return false;
        }

        isFolder = text[0] == 'd';
        return long.TryParse(text.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out id) && id >= 0;
    }

    /// <summary>The id as parameter text.</summary>
    public static string Text(long id) => id.ToString(CultureInfo.InvariantCulture);
}
