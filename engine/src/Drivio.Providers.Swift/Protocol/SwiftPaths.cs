using System.Globalization;
using System.Text;
using Drivio.Core.Storage;

namespace Drivio.Providers.Swift.Protocol;

/// <summary>
/// The item handles of the provider and the object names behind them.
/// </summary>
/// <remarks>
/// <para>
/// A handle is the item's path below the container, always with a leading '/': <c>/</c> for the root,
/// <c>/docs/report.pdf</c> for a file and <c>/docs/</c> (with a trailing '/') for a folder. The trailing '/'
/// tells files and folders apart, which a container needs: the object <c>docs</c> and the pseudo-folder
/// <c>docs/</c> can exist side by side.
/// </para>
/// <para>
/// The object name is the handle without its leading '/'. A folder's name is its prefix (ending in '/'),
/// which is also the name of the folder's zero-byte marker object.
/// </para>
/// </remarks>
internal static class SwiftPaths
{
    /// <summary>The handle of the drive's root (the container).</summary>
    public static readonly ItemId RootId = new("/");

    /// <summary>Whether the handle names a folder (the root included).</summary>
    public static bool IsFolder(ItemId id) => id.Value.EndsWith('/');

    /// <summary>Whether the handle names the root.</summary>
    public static bool IsRoot(ItemId id) => id.Value == "/";

    /// <summary>Checks that a handle could have been issued by this provider.</summary>
    /// <exception cref="ArgumentException">The handle is empty or malformed.</exception>
    public static void Validate(ItemId id, string paramName)
    {
        string value = id.Value;
        if (value.Length == 0 || value[0] != '/' || value.Contains("//", StringComparison.Ordinal))
        {
            throw new ArgumentException($"'{value}' is not a handle of the Swift provider.", paramName);
        }
    }

    /// <summary>The object name of a handle: the folder's prefix for folders, the object's name for files; empty for the root.</summary>
    public static string ToName(ItemId id) => id.Value[1..];

    /// <summary>The handle of an object name.</summary>
    public static ItemId FromName(string name, bool isFolder)
    {
        if (name.Length == 0)
        {
            return RootId;
        }

        if (isFolder && !name.EndsWith('/'))
        {
            name += "/";
        }

        return new ItemId("/" + name);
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

    /// <summary>Whether <paramref name="candidate"/> is <paramref name="folder"/> itself or lies below it.</summary>
    public static bool IsSelfOrBelow(ItemId folder, ItemId candidate) =>
        IsFolder(folder) && candidate.Value.StartsWith(folder.Value, StringComparison.Ordinal);

    /// <summary>
    /// A listed name that the provider can hand out: not empty, not "." or "..", without '/'. Other names
    /// (objects with empty or dot segments) cannot be addressed by a handle and are left out of listings.
    /// </summary>
    public static bool IsListableName(string name) =>
        name.Length > 0 && name != "." && name != ".." && !name.Contains('/', StringComparison.Ordinal);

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

    /// <summary>
    /// The path of an object below the storage URL, percent-encoded segment by segment ('/' stays a separator):
    /// <c>/container/a/b.txt</c>; <c>/container</c> for an empty name.
    /// </summary>
    public static string ObjectPath(string container, string name) =>
        name.Length == 0 ? "/" + Escape(container) : "/" + Escape(container) + "/" + EscapeName(name);

    /// <summary>The path of a container below the storage URL.</summary>
    public static string ContainerPath(string container) => "/" + Escape(container);

    /// <summary>Percent-encodes one path segment (no '/' kept).</summary>
    public static string Escape(string segment) => Uri.EscapeDataString(segment);

    /// <summary>Percent-encodes an object name, keeping its '/' separators.</summary>
    public static string EscapeName(string name)
    {
        var builder = new StringBuilder(name.Length + 16);
        int start = 0;
        while (true)
        {
            int slash = name.IndexOf('/', start);
            if (slash < 0)
            {
                builder.Append(Uri.EscapeDataString(name[start..]));
                return builder.ToString();
            }

            builder.Append(Uri.EscapeDataString(name[start..slash])).Append('/');
            start = slash + 1;
        }
    }

    /// <summary>An entity tag without its quotes.</summary>
    public static string? NormalizeETag(string? etag) => string.IsNullOrWhiteSpace(etag) ? null : etag.Trim().Trim('"');

    /// <summary>An entity tag in the quoted form conditional headers need.</summary>
    public static string QuoteETag(string etag) => etag.StartsWith('"') ? etag : "\"" + etag + "\"";

    /// <summary>The MD5 digest an entity tag stands for, when it is one (objects stored in one piece).</summary>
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
