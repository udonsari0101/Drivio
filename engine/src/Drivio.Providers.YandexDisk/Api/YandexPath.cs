using Drivio.Core.Storage;

namespace Drivio.Providers.YandexDisk.Api;

/// <summary>
/// The paths of the REST API and the item handles built from them. The API addresses everything by path:
/// <c>disk:/folder/file.txt</c> on the disk, <c>trash:/name_suffix</c> in the trash. A handle is the path in
/// that spelling, normalised: one '/' between segments, no trailing '/', the root as <c>disk:/</c>.
/// </summary>
internal static class YandexPath
{
    /// <summary>The scheme prefix of paths on the disk.</summary>
    public const string DiskPrefix = "disk:";

    /// <summary>The scheme prefix of paths in the trash.</summary>
    public const string TrashPrefix = "trash:";

    /// <summary>The root of the disk.</summary>
    public const string DiskRoot = "disk:/";

    /// <summary>The root of the trash.</summary>
    public const string TrashRoot = "trash:/";

    /// <summary>The handle of the disk's root.</summary>
    public static ItemId RootId { get; } = new(DiskRoot);

    /// <summary>
    /// Normalises a path as the service reports it: <c>disk:/a/b</c>, <c>/a/b</c> (implicit disk root),
    /// <c>trash:/x</c>; trailing slashes are dropped. Returns <c>null</c> for anything else.
    /// </summary>
    /// <param name="path">The path from a response.</param>
    public static string? Normalize(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        string prefix;
        string rest;
        if (path.StartsWith(DiskPrefix, StringComparison.Ordinal))
        {
            prefix = DiskPrefix;
            rest = path[DiskPrefix.Length..];
        }
        else if (path.StartsWith(TrashPrefix, StringComparison.Ordinal))
        {
            prefix = TrashPrefix;
            rest = path[TrashPrefix.Length..];
        }
        else if (path[0] == '/')
        {
            prefix = DiskPrefix;
            rest = path;
        }
        else
        {
            return null;
        }

        string[] segments = rest.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length == 0 ? prefix + "/" : prefix + "/" + string.Join('/', segments);
    }

    /// <summary>The disk path a handle names.</summary>
    /// <param name="id">A handle issued by the provider.</param>
    /// <param name="parameter">The argument name for the exception.</param>
    /// <exception cref="ArgumentException">The handle is not a disk path of this provider.</exception>
    public static string FromId(ItemId id, string parameter)
    {
        string value = id.Value;
        if (!value.StartsWith(DiskRoot, StringComparison.Ordinal) || (value.Length > DiskRoot.Length && value[^1] == '/'))
        {
            throw new ArgumentException($"'{value}' is not a handle of the Yandex Disk provider.", parameter);
        }

        return value;
    }

    /// <summary>The trash path a handle of a trashed item names.</summary>
    /// <param name="id">A handle from a trash listing.</param>
    /// <param name="parameter">The argument name for the exception.</param>
    /// <exception cref="ArgumentException">The handle is not a trashed item of this provider (the trash root is not one).</exception>
    public static string TrashFromId(ItemId id, string parameter)
    {
        string value = id.Value;
        if (!value.StartsWith(TrashRoot, StringComparison.Ordinal) || value.Length == TrashRoot.Length || value[^1] == '/')
        {
            throw new ArgumentException($"'{value}' is not a trashed item of the Yandex Disk provider.", parameter);
        }

        return value;
    }

    /// <summary>Whether a path is the root of the disk or of the trash.</summary>
    public static bool IsRoot(string path) => path is DiskRoot or TrashRoot;

    /// <summary>The last segment; empty for a root.</summary>
    public static string Name(string path) => IsRoot(path) ? string.Empty : path[(path.LastIndexOf('/') + 1)..];

    /// <summary>The containing folder; a root is its own parent.</summary>
    public static string Parent(string path)
    {
        if (IsRoot(path))
        {
            return path;
        }

        int index = path.LastIndexOf('/');
        string parent = path[..index];
        return parent.EndsWith(':') ? parent + "/" : parent;
    }

    /// <summary>The path of a child.</summary>
    /// <param name="parent">The folder's path.</param>
    /// <param name="name">A single segment, already checked.</param>
    public static string Child(string parent, string name) => parent[^1] == '/' ? parent + name : parent + "/" + name;

    /// <summary>Whether <paramref name="descendant"/> lies strictly below <paramref name="ancestor"/>.</summary>
    public static bool IsBelow(string ancestor, string descendant)
    {
        if (ancestor[^1] == '/')
        {
            return descendant.Length > ancestor.Length && descendant.StartsWith(ancestor, StringComparison.Ordinal);
        }

        return descendant.Length > ancestor.Length + 1
            && descendant.StartsWith(ancestor, StringComparison.Ordinal)
            && descendant[ancestor.Length] == '/';
    }

    /// <summary>Whether <paramref name="path"/> is <paramref name="ancestor"/> or lies below it.</summary>
    public static bool IsSelfOrBelow(string ancestor, string path) =>
        string.Equals(ancestor, path, StringComparison.Ordinal) || IsBelow(ancestor, path);

    /// <summary>A disk path as a display path relative to the disk root ('/'-separated, starting with '/').</summary>
    public static string ToDisplay(string path) =>
        path.StartsWith(DiskPrefix, StringComparison.Ordinal) ? path[DiskPrefix.Length..] : path;

    /// <summary>
    /// The candidates of "keep both": <c>name (2).ext</c>, <c>name (3).ext</c>, ... - the number goes before the
    /// extension of a file and at the end of a folder's name.
    /// </summary>
    /// <param name="name">The taken name.</param>
    /// <param name="isFolder">Whether the item is a folder.</param>
    /// <param name="count">How many candidates.</param>
    public static IEnumerable<string> NumberedNames(string name, bool isFolder, int count)
    {
        int dot = isFolder ? -1 : name.LastIndexOf('.');
        string stem = dot > 0 ? name[..dot] : name;
        string extension = dot > 0 ? name[dot..] : string.Empty;
        for (int number = 2; number < count + 2; number++)
        {
            yield return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{stem} ({number}){extension}");
        }
    }
}
