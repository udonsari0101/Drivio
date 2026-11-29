using System.Globalization;
using System.Text;
using Drivio.Core.Storage;

namespace Drivio.Providers.GoogleCloudStorage;

/// <summary>
/// The item handles of the provider and their object names.
/// </summary>
/// <remarks>
/// <para>
/// A handle is the item's path below the bucket, always with a leading '/': <c>/</c> for the root,
/// <c>/docs/report.pdf</c> for a file and <c>/docs/</c> (with a trailing '/') for a folder. The trailing '/'
/// tells files and folders apart, which a flat bucket needs: the object <c>docs</c> and the prefix
/// <c>docs/</c> can exist side by side.
/// </para>
/// <para>
/// The object name of a handle is the handle without its leading '/'. A folder's name is its prefix (ending
/// in '/'): the name of its zero-byte marker object in a flat bucket, the name of the folder resource in a
/// bucket with hierarchical namespace.
/// </para>
/// </remarks>
internal static class GcsKeys
{
    /// <summary>The handle of the drive's root.</summary>
    public static readonly ItemId RootId = new("/");

    /// <summary>The naming rules of the store, for <see cref="ProviderInfo.Names"/>.</summary>
    public static NameRules Names { get; } = new()
    {
        MaxLength = GcsConstants.MaxObjectNameBytes,
        MaxUtf8Bytes = GcsConstants.MaxObjectNameBytes,
        MaxPathLength = GcsConstants.MaxObjectNameBytes,
        ForbidsControlChars = true,
        AllowsLeadingOrTrailingSpaceOrDot = true,
    };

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
            throw new ArgumentException($"'{value}' is not a handle of the Google Cloud Storage provider.", paramName);
        }
    }

    /// <summary>The object name of a handle: the folder's prefix for folders (empty for the root), the object's name for files.</summary>
    public static string ToName(ItemId id) => id.Value[1..];

    /// <summary>The handle of an object or folder name.</summary>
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
    /// Checks a new name against the rules of the store: one segment, not "." or "..", no control characters
    /// (carriage return and line feed are refused by the service), and a resulting object name of at most
    /// <see cref="GcsConstants.MaxObjectNameBytes"/> UTF-8 bytes.
    /// </summary>
    /// <exception cref="ArgumentException">The name is empty.</exception>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidName"/>.</exception>
    public static void CheckNewName(ItemId parent, string name, bool isFolder)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        NameProblem problem = Names.Check(name);
        if (problem != NameProblem.None)
        {
            throw StorageException.InvalidName(name, problem.ToString());
        }

        string objectName = ToName(Child(parent, name, isFolder));
        if (Encoding.UTF8.GetByteCount(objectName) > GcsConstants.MaxObjectNameBytes)
        {
            throw StorageException.InvalidName(name, string.Create(CultureInfo.InvariantCulture, $"the object name would exceed {GcsConstants.MaxObjectNameBytes} bytes"));
        }

        if (objectName.StartsWith(".well-known/acme-challenge/", StringComparison.Ordinal))
        {
            throw StorageException.InvalidName(name, "the service reserves names below .well-known/acme-challenge/");
        }
    }

    /// <summary>
    /// A listed name that the provider can hand out: not empty, not "." or "..", without '/'. Other names
    /// (objects with empty segments, for example) cannot be addressed by a handle and are left out of listings.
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

    /// <summary>Escapes an object, folder or bucket name for one segment of a request path ('/' becomes %2F).</summary>
    public static string Escape(string name) => Uri.EscapeDataString(name);
}
