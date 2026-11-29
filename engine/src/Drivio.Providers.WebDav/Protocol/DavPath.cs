using System.Text;
using Drivio.Core.Storage;

namespace Drivio.Providers.WebDav.Protocol;

/// <summary>
/// The handle format of the provider and the path arithmetic around it.
/// </summary>
/// <remarks>
/// A handle is the decoded path of an item relative to the drive's root, starting with '/'. Folder handles end
/// with '/', file handles do not, so that a URL can be built without asking the server what the item is and
/// collections are always addressed with their trailing slash. The root is "/".
/// </remarks>
internal static class DavPath
{
    public const string Root = "/";

    /// <summary>Whether the handle names a folder.</summary>
    public static bool IsFolder(string handle) => handle.EndsWith('/');

    /// <summary>
    /// The handle text of an <see cref="ItemId"/> this provider issued, checked for shape.
    /// </summary>
    /// <exception cref="ArgumentException">The handle is empty or was not issued by this provider.</exception>
    public static string FromId(ItemId id, string paramName)
    {
        string value = id.Value;
        if (value.Length == 0 || value[0] != '/' || value.Contains("//", StringComparison.Ordinal))
        {
            throw new ArgumentException($"'{value}' is not a handle of this WebDAV drive.", paramName);
        }

        foreach (string segment in value.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment is "." or "..")
            {
                throw new ArgumentException($"'{value}' is not a handle of this WebDAV drive.", paramName);
            }
        }

        return value;
    }

    /// <summary>The handle of a child.</summary>
    public static string Child(string folderHandle, string name, bool isFolder)
    {
        string folder = AsFolder(folderHandle);
        return isFolder ? folder + name + "/" : folder + name;
    }

    /// <summary>The handle with a trailing slash.</summary>
    public static string AsFolder(string handle) => handle.EndsWith('/') ? handle : handle + "/";

    /// <summary>The handle without a trailing slash (the root stays "/").</summary>
    public static string AsFile(string handle) => handle.Length > 1 ? handle.TrimEnd('/') : handle;

    /// <summary>The handle of the containing folder; the root is its own parent.</summary>
    public static string Parent(string handle)
    {
        string trimmed = AsFile(handle);
        if (trimmed == Root)
        {
            return Root;
        }

        int index = trimmed.LastIndexOf('/');
        return index <= 0 ? Root : trimmed[..(index + 1)];
    }

    /// <summary>The last segment; empty for the root.</summary>
    public static string Name(string handle)
    {
        string trimmed = AsFile(handle);
        return trimmed == Root ? string.Empty : trimmed[(trimmed.LastIndexOf('/') + 1)..];
    }

    /// <summary>Whether <paramref name="descendant"/> lies strictly below the folder <paramref name="folder"/>.</summary>
    public static bool IsBelow(string folder, string descendant, StringComparison comparison)
    {
        string prefix = AsFolder(folder);
        return descendant.Length > prefix.Length && descendant.StartsWith(prefix, comparison);
    }

    /// <summary>Whether two handles name the same path, whatever their trailing slash.</summary>
    public static bool SamePath(string a, string b, StringComparison comparison) => string.Equals(AsFile(a), AsFile(b), comparison);

    /// <summary>
    /// Percent-encodes every segment of a decoded path for use in a URL; '/' separators are kept. Only the RFC
    /// 3986 unreserved characters stay as they are, so '#', '?', '%', '+' and non-ASCII letters in names can
    /// never be misread by a server.
    /// </summary>
    public static string Encode(string decodedPath)
    {
        if (decodedPath.Length == 0)
        {
            return decodedPath;
        }

        var builder = new StringBuilder(decodedPath.Length + 16);
        int start = 0;
        while (start <= decodedPath.Length)
        {
            int slash = decodedPath.IndexOf('/', start);
            int end = slash < 0 ? decodedPath.Length : slash;
            if (end > start)
            {
                builder.Append(Uri.EscapeDataString(decodedPath[start..end]));
            }

            if (slash < 0)
            {
                break;
            }

            builder.Append('/');
            start = slash + 1;
        }

        return builder.ToString();
    }

    /// <summary>
    /// A name that does not exist yet next to <paramref name="name"/>: "name (2).ext", "name (3).ext", ...
    /// </summary>
    public static string NumberedName(string name, int number, bool isFolder)
    {
        int dot = isFolder ? -1 : name.LastIndexOf('.');
        return dot > 0
            ? $"{name[..dot]} ({number}){name[dot..]}"
            : $"{name} ({number})";
    }
}
