using System.Globalization;
using System.Text;
using Drivio.Core.Storage;

namespace Drivio.Providers.S3;

/// <summary>
/// The item handles of the provider and their object keys.
/// </summary>
/// <remarks>
/// <para>
/// A handle is the item's path below the drive's root, always with a leading '/': <c>/</c> for the root,
/// <c>/docs/report.pdf</c> for a file and <c>/docs/</c> (with a trailing '/') for a folder. The trailing
/// '/' tells files and folders apart, which an S3 bucket needs: the object <c>docs</c> and the prefix
/// <c>docs/</c> can exist side by side.
/// </para>
/// <para>
/// The object key is the root prefix of the drive followed by the handle without its leading '/'. A folder's
/// key is its prefix (ending in '/'), which is also the key of the folder's zero-byte marker object.
/// </para>
/// </remarks>
internal sealed class S3Keys
{
    /// <summary>The handle of the drive's root.</summary>
    public static readonly ItemId RootId = new("/");

    public S3Keys(string rootPrefix)
    {
        ArgumentNullException.ThrowIfNull(rootPrefix);
        RootPrefix = rootPrefix;
    }

    /// <summary>The key prefix the drive is rooted at: empty, or ending with '/'.</summary>
    public string RootPrefix { get; }

    /// <summary>Whether the handle names a folder (the root included).</summary>
    public static bool IsFolder(ItemId id) => id.Value.EndsWith('/');

    /// <summary>Whether the handle names the root.</summary>
    public static bool IsRoot(ItemId id) => id.Value == "/";

    /// <summary>
    /// Checks that a handle could have been issued by this provider.
    /// </summary>
    /// <exception cref="ArgumentException">The handle is empty or malformed.</exception>
    public static void Validate(ItemId id, string paramName)
    {
        string value = id.Value;
        if (value.Length == 0 || value[0] != '/' || value.Contains("//", StringComparison.Ordinal))
        {
            throw new ArgumentException($"'{value}' is not a handle of the S3 provider.", paramName);
        }
    }

    /// <summary>The object key of a handle: the folder's prefix for folders, the object's key for files.</summary>
    public string ToKey(ItemId id) => RootPrefix + id.Value[1..];

    /// <summary>The handle of an object key below the root, or <c>null</c> when the key lies outside the root.</summary>
    public ItemId? FromKey(string key, bool isFolder)
    {
        if (!key.StartsWith(RootPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        string relative = key[RootPrefix.Length..];
        if (relative.Length == 0)
        {
            return RootId;
        }

        if (isFolder && !relative.EndsWith('/'))
        {
            relative += "/";
        }

        return new ItemId("/" + relative);
    }

    /// <summary>The handle of the child named <paramref name="name"/> of a folder handle.</summary>
    public static ItemId Child(ItemId folder, string name, bool isFolder) =>
        new(folder.Value + name + (isFolder ? "/" : string.Empty));

    /// <summary>The last segment of a handle; empty for the root.</summary>
    public static string NameOf(ItemId id)
    {
        string value = id.Value;
        if (value.Length <= 1)
        {
            return string.Empty;
        }

        int end = value.EndsWith('/') ? value.Length - 1 : value.Length;
        int start = value.LastIndexOf('/', end - 1) + 1;
        return value[start..end];
    }

    /// <summary>The handle of the containing folder; <c>null</c> for the root.</summary>
    public static ItemId? ParentOf(ItemId id)
    {
        string value = id.Value;
        if (value.Length <= 1)
        {
            return null;
        }

        int end = value.EndsWith('/') ? value.Length - 1 : value.Length;
        int slash = value.LastIndexOf('/', end - 1);
        return new ItemId(value[..(slash + 1)]);
    }

    /// <summary>The same item named <paramref name="newName"/> inside <paramref name="newParent"/>.</summary>
    public static ItemId Relocate(ItemId id, ItemId newParent, string newName) => Child(newParent, newName, IsFolder(id));

    /// <summary>Whether <paramref name="candidate"/> is <paramref name="folder"/> itself or lies below it.</summary>
    public static bool IsSelfOrBelow(ItemId folder, ItemId candidate) =>
        IsFolder(folder) && candidate.Value.StartsWith(folder.Value, StringComparison.Ordinal);

    /// <summary>
    /// Checks a new name against the rules of the store: one segment, not "." or "..", no control characters,
    /// and a resulting key of at most <see cref="S3Constants.MaxKeyBytes"/> UTF-8 bytes.
    /// </summary>
    /// <exception cref="ArgumentException">The name is empty.</exception>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidName"/>.</exception>
    public void CheckNewName(ItemId parent, string name, bool isFolder)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        NameProblem problem = Names.Check(name);
        if (problem != NameProblem.None)
        {
            throw StorageException.InvalidName(name, problem.ToString());
        }

        string key = ToKey(Child(parent, name, isFolder));
        if (Encoding.UTF8.GetByteCount(key) > S3Constants.MaxKeyBytes)
        {
            throw StorageException.InvalidName(name, string.Create(CultureInfo.InvariantCulture, $"the object key would exceed {S3Constants.MaxKeyBytes} bytes"));
        }
    }

    /// <summary>The naming rules of the store, for <see cref="ProviderInfo.Names"/>.</summary>
    public NameRules Names => new()
    {
        MaxLength = S3Constants.MaxKeyBytes,
        MaxUtf8Bytes = S3Constants.MaxKeyBytes,
        MaxPathLength = Math.Max(1, S3Constants.MaxKeyBytes - Encoding.UTF8.GetByteCount(RootPrefix)),
        ForbidsControlChars = true,
        AllowsLeadingOrTrailingSpaceOrDot = true,
    };

    /// <summary>
    /// A listed name that the provider can hand out: not empty, not "." or "..", without '/'. Other names
    /// (keys with empty segments, for example) cannot be addressed by a handle and are left out of listings.
    /// </summary>
    public static bool IsListableName(string name) =>
        name.Length > 0 && name != "." && name != ".." && !name.Contains('/');

    /// <summary>
    /// The candidate names for "keep both": <c>name (2).ext</c>, <c>name (3).ext</c>, ... (folders get the
    /// number at the end).
    /// </summary>
    public static IEnumerable<string> AlternativeNames(string name, bool isFolder)
    {
        int dot = isFolder ? -1 : name.LastIndexOf('.');
        string stem = dot > 0 ? name[..dot] : name;
        string extension = dot > 0 ? name[dot..] : string.Empty;
        for (int number = 2; number < 10_000; number++)
        {
            yield return string.Create(CultureInfo.InvariantCulture, $"{stem} ({number}){extension}");
        }
    }

    /// <summary>An entity tag without its quotes.</summary>
    public static string? NormalizeETag(string? etag) => string.IsNullOrEmpty(etag) ? null : etag.Trim().Trim('"');

    /// <summary>An entity tag in the quoted form conditional headers need.</summary>
    public static string QuoteETag(string etag) => etag.StartsWith('"') ? etag : "\"" + etag + "\"";

    /// <summary>The MD5 digest an entity tag stands for, when it is one (single-part uploads).</summary>
    public static ContentHash? Md5FromETag(string? etag)
    {
        if (etag is not { Length: 32 })
        {
            return null;
        }

        foreach (char c in etag)
        {
            if (!char.IsAsciiHexDigit(c))
            {
                return null;
            }
        }

        return new ContentHash(HashAlgorithms.Md5, etag.ToLowerInvariant());
    }
}
