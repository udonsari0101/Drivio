using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.Premiumize.Api;

/// <summary>How a name in a listing compares with a wanted name.</summary>
internal enum NameMatch
{
    /// <summary>Different names.</summary>
    None = 0,

    /// <summary>The same name without regard to case.</summary>
    Caseless = 1,

    /// <summary>Exactly the same name.</summary>
    Exact = 2,
}

/// <summary>Reads members of the service's JSON answers tolerantly: ids and numbers may come as text or as numbers.</summary>
internal static class PremiumizeJson
{
    /// <summary>The member, or <c>null</c> when it is missing or JSON <c>null</c>.</summary>
    public static JsonElement? Get(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) && value.ValueKind != JsonValueKind.Null
            ? value
            : null;

    /// <summary>A text member; numbers are returned in invariant notation.</summary>
    public static string? GetString(JsonElement element, string name) => Get(element, name) switch
    {
        { ValueKind: JsonValueKind.String } value => value.GetString(),
        { ValueKind: JsonValueKind.Number } value => value.GetRawText(),
        _ => null,
    };

    /// <summary>A whole number; text that holds a whole number is accepted too.</summary>
    public static long? GetInt64(JsonElement element, string name) => Get(element, name) switch
    {
        { ValueKind: JsonValueKind.Number } value when value.TryGetInt64(out long number) => number,
        { ValueKind: JsonValueKind.Number } value when value.TryGetDouble(out double real) && real is >= long.MinValue and <= long.MaxValue => (long)Math.Round(real),
        { ValueKind: JsonValueKind.String } value when long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed) => parsed,
        _ => null,
    };

    /// <summary>A number; text that holds a number is accepted too.</summary>
    public static double? GetDouble(JsonElement element, string name) => Get(element, name) switch
    {
        { ValueKind: JsonValueKind.Number } value when value.TryGetDouble(out double number) => number,
        { ValueKind: JsonValueKind.String } value when double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) => parsed,
        _ => null,
    };

    /// <summary>A Unix time stamp (seconds; values that can only be milliseconds are read as such).</summary>
    public static DateTimeOffset? GetTime(JsonElement element, string name)
    {
        if (GetInt64(element, name) is not { } value || value <= 0)
        {
            return null;
        }

        try
        {
            return value > 100_000_000_000L ? DateTimeOffset.FromUnixTimeMilliseconds(value) : DateTimeOffset.FromUnixTimeSeconds(value);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }
}

/// <summary>One file or folder as the service describes it (an entry of <c>folder/list</c> or the answer of <c>item/details</c>).</summary>
/// <param name="Id">The service's id.</param>
/// <param name="Name">The name.</param>
/// <param name="IsFolder">Whether it is a folder.</param>
/// <param name="Size">The size of a file in bytes.</param>
/// <param name="CreatedUtc">When the item was created (the only time the service keeps).</param>
/// <param name="MimeType">The content type of a file.</param>
/// <param name="Link">The download address of a file. Confidential: it grants access to the content.</param>
/// <param name="FolderId">The containing folder, where the answer names it (<c>item/details</c>).</param>
internal sealed record PremiumizeEntry(
    string Id,
    string Name,
    bool IsFolder,
    long? Size,
    DateTimeOffset? CreatedUtc,
    string? MimeType,
    string? Link,
    string? FolderId)
{
    /// <summary>
    /// The change token of the item: the service never changes the content of a file in place (new content is
    /// a new upload with a new id), so creation time and size identify the content of an id.
    /// </summary>
    public string? Version => IsFolder
        ? null
        : string.Create(CultureInfo.InvariantCulture, $"{CreatedUtc?.ToUnixTimeSeconds() ?? 0}-{Size ?? -1}");

    /// <summary>Reads an entry; <c>null</c> when it lacks an id or a name, or has a type this provider does not know.</summary>
    public static PremiumizeEntry? Parse(JsonElement element, string? folderId = null)
    {
        string? id = PremiumizeJson.GetString(element, "id");
        string? name = PremiumizeJson.GetString(element, "name");
        if (!PremiumizeIds.IsValidId(id) || string.IsNullOrEmpty(name))
        {
            return null;
        }

        string? type = PremiumizeJson.GetString(element, "type");
        bool isFolder;
        if (string.Equals(type, "folder", StringComparison.Ordinal))
        {
            isFolder = true;
        }
        else if (string.Equals(type, "file", StringComparison.Ordinal) || (type is null && PremiumizeJson.Get(element, "size") is not null))
        {
            // item/details answers for files only; its type member is optional.
            isFolder = false;
        }
        else
        {
            return null;
        }

        long? size = PremiumizeJson.GetInt64(element, "size");
        return new PremiumizeEntry(
            id!,
            name,
            isFolder,
            isFolder ? null : (size is >= 0 ? size : null),
            PremiumizeJson.GetTime(element, "created_at"),
            isFolder ? null : PremiumizeJson.GetString(element, "mime_type"),
            isFolder ? null : PremiumizeJson.GetString(element, "link"),
            PremiumizeJson.GetString(element, "folder_id") ?? folderId);
    }

    /// <summary>The item, with <paramref name="parent"/> as its containing folder.</summary>
    public StorageItem ToItem(ItemId? parent) => new()
    {
        Id = PremiumizeIds.For(IsFolder, Id),
        ParentId = parent,
        Name = Name,
        Kind = IsFolder ? ItemKind.Folder : ItemKind.File,
        Size = Size,
        ModifiedUtc = CreatedUtc,
        CreatedUtc = CreatedUtc,
        Version = Version,
        MimeType = MimeType,
    };
}

/// <summary>
/// The answer of <c>folder/list</c>: the folder's own name and parent, its breadcrumbs when asked for, and its
/// content (read on demand, so that a lookup in a large folder does not build every entry).
/// </summary>
internal sealed class PremiumizeFolder
{
    private readonly JsonElement _content;
    private IReadOnlyList<PremiumizeEntry>? _entries;

    private PremiumizeFolder(string? folderId, string? name, string? parentId, IReadOnlyList<string> breadcrumbs, JsonElement content)
    {
        FolderId = folderId;
        Name = name;
        ParentId = parentId;
        Breadcrumbs = breadcrumbs;
        _content = content;
    }

    /// <summary>The folder's id as the service reports it (for the root: the root's real id), when it does.</summary>
    public string? FolderId { get; }

    /// <summary>The folder's name.</summary>
    public string? Name { get; }

    /// <summary>The containing folder's id; <c>null</c> for the root.</summary>
    public string? ParentId { get; }

    /// <summary>The ids of the folders from the root down to this folder, when asked for (<c>includebreadcrumbs</c>).</summary>
    public IReadOnlyList<string> Breadcrumbs { get; }

    /// <summary>Every entry of the content this provider understands, in the service's order, work files included.</summary>
    public IReadOnlyList<PremiumizeEntry> Entries => _entries ??= ReadEntries();

    /// <summary>The number of entries that are not work files of this provider.</summary>
    public int VisibleCount => Entries.Count(entry => !PremiumizeConstants.IsWorkFile(entry.Name));

    /// <summary>Reads the answer.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.Transient"/> when the answer has no content list.</exception>
    public static PremiumizeFolder Parse(JsonElement answer)
    {
        if (PremiumizeJson.Get(answer, "content") is not { ValueKind: JsonValueKind.Array } content)
        {
            throw new StorageException(StorageErrorKind.Transient, "Premiumize.me folder/list: the answer has no content list.")
            {
                ProviderCode = "invalid.response",
            };
        }

        var breadcrumbs = new List<string>();
        if (PremiumizeJson.Get(answer, "breadcrumbs") is { ValueKind: JsonValueKind.Array } trail)
        {
            foreach (JsonElement crumb in trail.EnumerateArray())
            {
                if (PremiumizeJson.GetString(crumb, "id") is { Length: > 0 } id)
                {
                    breadcrumbs.Add(id);
                }
            }
        }

        return new PremiumizeFolder(
            PremiumizeJson.GetString(answer, "folder_id"),
            PremiumizeJson.GetString(answer, "name"),
            PremiumizeJson.GetString(answer, "parent_id"),
            breadcrumbs,
            content);
    }

    /// <summary>
    /// The entry with a name, compared as the service compares names (without regard to case; an exact match
    /// wins), leaving out <paramref name="except"/> and work files. Only names are read until a match is found.
    /// </summary>
    public PremiumizeEntry? Find(string name, string? except = null)
    {
        PremiumizeEntry? caseless = null;
        bool workName = PremiumizeConstants.IsWorkFile(name);
        foreach (JsonElement element in _content.EnumerateArray())
        {
            NameMatch match = Compare(element, name);
            if (match == NameMatch.None
                || workName
                || PremiumizeEntry.Parse(element) is not { } entry
                || PremiumizeConstants.IsWorkFile(entry.Name)
                || string.Equals(entry.Id, except, StringComparison.Ordinal))
            {
                continue;
            }

            if (match == NameMatch.Exact)
            {
                return entry;
            }

            caseless ??= entry;
        }

        return caseless;
    }

    /// <summary>The entry with exactly this name, work files included (to find an upload under its work name).</summary>
    public PremiumizeEntry? FindExact(string name)
    {
        foreach (JsonElement element in _content.EnumerateArray())
        {
            if (Compare(element, name) == NameMatch.Exact && PremiumizeEntry.Parse(element) is { } entry)
            {
                return entry;
            }
        }

        return null;
    }

    /// <summary>The entry with an id, or <c>null</c>.</summary>
    public PremiumizeEntry? FindId(string id)
    {
        foreach (JsonElement element in _content.EnumerateArray())
        {
            if (string.Equals(PremiumizeJson.GetString(element, "id"), id, StringComparison.Ordinal) && PremiumizeEntry.Parse(element) is { } entry)
            {
                return entry;
            }
        }

        return null;
    }

    /// <summary>
    /// A name like the wanted one that no entry has (compared without regard to case): "name (2).ext",
    /// "name (3).ext", ...
    /// </summary>
    public string FreeName(string wanted)
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonElement element in _content.EnumerateArray())
        {
            if (PremiumizeJson.GetString(element, "name") is { } name)
            {
                taken.Add(name);
            }
        }

        if (!taken.Contains(wanted))
        {
            return wanted;
        }

        int dot = wanted.LastIndexOf('.');
        string stem = dot > 0 ? wanted[..dot] : wanted;
        string extension = dot > 0 ? wanted[dot..] : string.Empty;
        int maxLength = PremiumizeConstants.Names.MaxLength;
        for (int number = 2; ; number++)
        {
            string suffix = string.Create(CultureInfo.InvariantCulture, $" ({number}){extension}");

            // Keep the name within the service's limit by shortening the stem.
            string head = stem.Length + suffix.Length > maxLength ? stem[..Math.Max(1, maxLength - suffix.Length)] : stem;
            string candidate = head + suffix;
            if (!taken.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>
    /// How the <c>name</c> of an entry compares with a name, without building a string for the usual names (the
    /// lookups of an upload run over every entry of a folder that may hold thousands).
    /// </summary>
    private static NameMatch Compare(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty("name", out JsonElement value)
            || value.ValueKind != JsonValueKind.String)
        {
            return NameMatch.None;
        }

        if (value.ValueEquals(name))
        {
            return NameMatch.Exact;
        }

        ReadOnlySpan<byte> raw = JsonMarshal.GetRawUtf8Value(value);
        if (raw.Length >= 2 && raw[0] == (byte)'"' && raw[^1] == (byte)'"')
        {
            raw = raw[1..^1];
        }

        if (raw.Contains((byte)'\\') || raw.Length > 1024)
        {
            // Escaped or long: compare the decoded text.
            return string.Equals(value.GetString(), name, StringComparison.OrdinalIgnoreCase) ? NameMatch.Caseless : NameMatch.None;
        }

        // Equal names without regard to case have the same UTF-16 length, which is 1 to 3 UTF-8 bytes per unit.
        if (raw.Length < name.Length || raw.Length > 3 * name.Length)
        {
            return NameMatch.None;
        }

        Span<char> chars = stackalloc char[raw.Length];
        int count = Encoding.UTF8.GetChars(raw, chars);
        return chars[..count].Equals(name, StringComparison.OrdinalIgnoreCase) ? NameMatch.Caseless : NameMatch.None;
    }

    private List<PremiumizeEntry> ReadEntries()
    {
        var entries = new List<PremiumizeEntry>(_content.GetArrayLength());
        foreach (JsonElement element in _content.EnumerateArray())
        {
            if (PremiumizeEntry.Parse(element, FolderId) is { } entry)
            {
                entries.Add(entry);
            }
        }

        return entries;
    }
}

/// <summary>The answer of <c>folder/uploadinfo</c>: a single-use token and the address to post the file to.</summary>
/// <param name="Token">The upload token. Confidential.</param>
/// <param name="Url">The upload address. Confidential.</param>
internal sealed record PremiumizeUploadInfo(string Token, Uri Url)
{
    /// <summary>Hides the token and the address.</summary>
    public override string ToString() => "PremiumizeUploadInfo { }";
}

/// <summary>The answer of <c>account/info</c>.</summary>
/// <param name="CustomerId">The account's public identifier.</param>
/// <param name="SpaceUsed">Bytes in use on the cloud storage (documented as informational), when reported.</param>
/// <param name="PremiumUntil">When the premium period ends; <c>null</c> for free accounts.</param>
/// <param name="LimitUsed">The fair-use fraction in [0, 1], when reported.</param>
internal sealed record PremiumizeAccount(string? CustomerId, long? SpaceUsed, DateTimeOffset? PremiumUntil, double? LimitUsed)
{
    /// <summary>Reads the answer.</summary>
    public static PremiumizeAccount Parse(JsonElement answer)
    {
        long? spaceUsed = PremiumizeJson.GetInt64(answer, "space_used");
        return new PremiumizeAccount(
            PremiumizeJson.GetString(answer, "customer_id"),
            spaceUsed is >= 0 ? spaceUsed : null,
            PremiumizeJson.GetTime(answer, "premium_until"),
            PremiumizeJson.GetDouble(answer, "limit_used"));
    }

    /// <summary>The account for display.</summary>
    public AccountInfo ToAccountInfo() => new()
    {
        Id = CustomerId,
        DisplayName = string.IsNullOrWhiteSpace(CustomerId) ? "Premiumize.me" : CustomerId,
    };
}
