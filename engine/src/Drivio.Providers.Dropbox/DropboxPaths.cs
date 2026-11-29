using Drivio.Core.Storage;

namespace Drivio.Providers.Dropbox;

/// <summary>
/// The handles of the provider and the naming rules of the service.
/// </summary>
/// <remarks>
/// <para>
/// The provider addresses items by path. A handle is the item's lower-case path as the service reports it
/// (<c>path_lower</c>) relative to the drive's root namespace, so that every spelling of a name maps to one
/// handle on this case-insensitive store; the root is <c>/</c>. The API spells the root as the empty string.
/// Handles do not survive a move (no <see cref="ProviderCapabilities.StableIds"/>); the change feed reports
/// deletions by the same lower-case path, so feed entries and handles match.
/// </para>
/// <para>
/// The service keeps names as typed (<c>path_display</c>) and compares them without regard to case. It refuses
/// a backslash, control characters and the names its own clients never synchronise: temporary files of office
/// suites and the folder-settings files of desktop systems. Those names are declared in
/// <see cref="Names"/>, so that the file system above keeps such files on this computer only.
/// </para>
/// </remarks>
internal static class DropboxPaths
{
    /// <summary>The handle of the root folder.</summary>
    public static readonly ItemId RootId = new("/");

    /// <summary>The naming rules of the service.</summary>
    public static NameRules Names { get; } = new()
    {
        MaxLength = 255,
        ForbiddenChars = "\\",
        ForbidsControlChars = true,
        ReservedNames = ["desktop.ini", "thumbs.db", ".ds_store", "icon\r", ".dropbox", ".dropbox.attr"],
        ForbiddenPatterns = ["~$*", ".~*", "~*.tmp"],

        // The service answers malformed_path for a name that ends with a space; a leading space and a trailing
        // dot are kept as typed. The answer is still mapped to InvalidName for names that reach the service.
        AllowsLeadingOrTrailingSpaceOrDot = true,
        AllowsTrailingSpace = false,
    };

    /// <summary>Whether the handle is the root.</summary>
    public static bool IsRoot(ItemId id) => id.Value == "/";

    /// <summary>
    /// The API spelling of a handle: the empty string for the root, the path otherwise.
    /// </summary>
    /// <exception cref="ArgumentException">The handle was not issued by this provider.</exception>
    public static string ToApi(ItemId id)
    {
        string value = id.Value;
        if (value.Length == 0 || value[0] != '/' || (value.Length > 1 && value[^1] == '/') || value.Contains("//", StringComparison.Ordinal))
        {
            throw new ArgumentException($"'{value}' is not a handle of the Dropbox provider.", nameof(id));
        }

        return value == "/" ? string.Empty : value;
    }

    /// <summary>The API path of a child named <paramref name="name"/> of a folder.</summary>
    /// <exception cref="ArgumentException">The handle was not issued by this provider, or the name is not one path segment.</exception>
    public static string Child(ItemId folder, string name)
    {
        string parent = ToApi(folder);
        if (!StoragePath.IsValidSegment(name))
        {
            throw new ArgumentException($"'{name}' is not a single name.", nameof(name));
        }

        return parent + "/" + name;
    }

    /// <summary>The handle of an item from the lower-case API path the service reported.</summary>
    public static ItemId FromApi(string pathLower) => pathLower.Length == 0 ? RootId : new ItemId(pathLower);

    /// <summary>The handle of the parent of an API path; <c>null</c> for the root.</summary>
    public static ItemId? ParentOf(string pathLower)
    {
        if (pathLower.Length == 0)
        {
            return null;
        }

        int slash = pathLower.LastIndexOf('/');
        return slash <= 0 ? RootId : new ItemId(pathLower[..slash]);
    }

    /// <summary>The last segment of an API path.</summary>
    public static string NameOf(string path)
    {
        int slash = path.LastIndexOf('/');
        return slash < 0 ? path : path[(slash + 1)..];
    }

    /// <summary>Whether <paramref name="path"/> is <paramref name="ancestor"/> or lies below it, without regard to case.</summary>
    public static bool IsSameOrBelow(string ancestor, string path)
    {
        if (ancestor.Length == 0)
        {
            return true;
        }

        return path.Length >= ancestor.Length
            && path.StartsWith(ancestor, StringComparison.OrdinalIgnoreCase)
            && (path.Length == ancestor.Length || path[ancestor.Length] == '/');
    }

    /// <summary>The lower-case spelling used when the service does not report one (an item outside the mounted namespaces).</summary>
    public static string Lower(string path) => path.ToLowerInvariant();

    /// <summary>Fails with <see cref="StorageErrorKind.InvalidName"/> when the service would refuse the name.</summary>
    public static void CheckName(string name)
    {
        NameProblem problem = Names.Check(name);
        if (problem != NameProblem.None)
        {
            throw new StorageException(StorageErrorKind.InvalidName, $"The name is not accepted by Dropbox ({problem}).")
            {
                ProviderCode = "name." + problem.ToString().ToLowerInvariant(),
            };
        }
    }
}
