using System.Text;
using Drivio.Core.Storage;

namespace Drivio.Providers.MailRuCloud;

/// <summary>
/// Paths of the Mail.ru Cloud store. The store is path-addressed: the handle of an item is its absolute path
/// below the account's root ("/" for the root, "/folder/file.txt" below it), exactly as the service spells it.
/// Names are compared without regard to case, as the service does.
/// </summary>
internal static class MailRuPath
{
    /// <summary>The root path.</summary>
    public const string Root = "/";

    /// <summary>Reads a handle this provider issued.</summary>
    /// <param name="id">The handle.</param>
    /// <param name="parameterName">The name of the argument, for the exception.</param>
    /// <returns>The normalised absolute path.</returns>
    /// <exception cref="ArgumentException">The handle is empty or not an absolute path.</exception>
    public static string FromId(ItemId id, string parameterName)
    {
        string value = id.Value;
        if (value.Length == 0 || value[0] != '/')
        {
            throw new ArgumentException($"'{id}' is not a handle of a Mail.ru Cloud drive.", parameterName);
        }

        if (value == Root)
        {
            return Root;
        }

        if (value.EndsWith('/') || value.Contains("//", StringComparison.Ordinal))
        {
            throw new ArgumentException($"'{id}' is not a normalised Mail.ru Cloud path.", parameterName);
        }

        return value;
    }

    /// <summary>The handle of a path.</summary>
    public static ItemId ToId(string path) => new(path);

    /// <summary>Normalises a path the service returned: leading '/', no trailing '/', no empty segment. <c>null</c> when it is not usable.</summary>
    public static string? Normalize(string? path)
    {
        if (string.IsNullOrEmpty(path) || path[0] != '/')
        {
            return null;
        }

        string[] segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return Root;
        }

        foreach (string segment in segments)
        {
            if (segment is "." or "..")
            {
                return null;
            }
        }

        return "/" + string.Join('/', segments);
    }

    /// <summary>The child path of a folder path.</summary>
    public static string Combine(string folder, string name) => folder == Root ? Root + name : folder + "/" + name;

    /// <summary>The parent path; the root has none (<c>null</c>).</summary>
    public static string? Parent(string path)
    {
        if (path == Root)
        {
            return null;
        }

        int slash = path.LastIndexOf('/');
        return slash <= 0 ? Root : path[..slash];
    }

    /// <summary>The last segment of a path; empty for the root.</summary>
    public static string Name(string path) => path == Root ? string.Empty : path[(path.LastIndexOf('/') + 1)..];

    /// <summary>Whether two paths name the same item on the service (letter case does not count).</summary>
    public static bool SameItem(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="ancestor"/> is <paramref name="path"/> or one of the folders above it (letter case does not count).</summary>
    public static bool IsSelfOrBelow(string path, string ancestor)
    {
        if (ancestor == Root || SameItem(path, ancestor))
        {
            return true;
        }

        return path.Length > ancestor.Length
            && path[ancestor.Length] == '/'
            && path.StartsWith(ancestor, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The path in the form a content server address takes it: without the leading '/', each segment
    /// escaped (<c>/a b/c.txt</c> becomes <c>a%20b/c.txt</c>).
    /// </summary>
    public static string ToUrlPath(string path)
    {
        if (path == Root)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(path.Length + 16);
        foreach (string segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (builder.Length > 0)
            {
                builder.Append('/');
            }

            builder.Append(Uri.EscapeDataString(segment));
        }

        return builder.ToString();
    }
}
