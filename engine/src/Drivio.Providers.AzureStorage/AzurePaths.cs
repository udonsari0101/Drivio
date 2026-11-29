using System.Globalization;
using System.Text;
using Drivio.Core.Storage;

namespace Drivio.Providers.AzureStorage;

/// <summary>Where an item handle points: a container or share and the path inside it.</summary>
/// <param name="Container">The container or share; <c>null</c> for the account level (every container as a folder).</param>
/// <param name="Path">The path inside the container without a leading '/'; folders end with '/'; empty for the container itself.</param>
/// <param name="IsFolder">Whether the handle names a folder (a container, a prefix or a directory).</param>
internal readonly record struct AzureLocation(string? Container, string Path, bool IsFolder)
{
    /// <summary>Whether this is the account level, above every container.</summary>
    public bool IsAccount => Container is null;

    /// <summary>Whether this is a container or share itself.</summary>
    public bool IsContainerRoot => Container is not null && Path.Length == 0;

    /// <summary>The path without a trailing '/' (directory paths of the File service).</summary>
    public string TrimmedPath => Path.EndsWith('/') ? Path[..^1] : Path;
}

/// <summary>
/// The item handles of the provider.
/// </summary>
/// <remarks>
/// <para>
/// A handle is the item's path below the drive's root, always with a leading '/': <c>/</c> for the root,
/// <c>/docs/report.pdf</c> for a file and <c>/docs/</c> (with a trailing '/') for a folder. The trailing '/'
/// tells files and folders apart, which a container needs: the blob <c>docs</c> and the prefix <c>docs/</c>
/// can exist side by side.
/// </para>
/// <para>
/// A drive with a container or share has that container at its root. A drive without one shows every
/// container or share as a top-level folder; the first segment of a handle is then the container.
/// </para>
/// </remarks>
internal sealed class AzurePaths
{
    /// <summary>The handle of the drive's root.</summary>
    public static readonly ItemId RootId = new("/");

    public AzurePaths(string? fixedContainer, AzureServiceKind kind)
    {
        FixedContainer = fixedContainer;
        Kind = kind;
    }

    /// <summary>The container the drive is rooted at; <c>null</c> when it shows every container.</summary>
    public string? FixedContainer { get; }

    public AzureServiceKind Kind { get; }

    /// <summary>Whether the root lists the containers or shares of the account.</summary>
    public bool ShowsAccount => FixedContainer is null;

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
            throw new ArgumentException($"'{value}' is not a handle of the Azure Storage provider.", paramName);
        }
    }

    /// <summary>Where a handle points.</summary>
    public AzureLocation Locate(ItemId id)
    {
        string value = id.Value;
        bool folder = value.EndsWith('/');
        if (FixedContainer is not null)
        {
            return new AzureLocation(FixedContainer, value[1..], folder);
        }

        if (value == "/")
        {
            return new AzureLocation(null, string.Empty, true);
        }

        int slash = value.IndexOf('/', 1);
        if (slash < 0)
        {
            // "/name" without a trailing '/': a file directly in the account, which cannot exist.
            return new AzureLocation(value[1..], string.Empty, false);
        }

        return new AzureLocation(value[1..slash], value[(slash + 1)..], folder);
    }

    /// <summary>The handle of a location.</summary>
    public ItemId ToId(string? container, string path)
    {
        if (FixedContainer is not null || container is null)
        {
            return new ItemId("/" + path);
        }

        return new ItemId("/" + container + "/" + path);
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
    public static bool IsSelfOrBelow(ItemId folder, ItemId candidate, StringComparison comparison) =>
        IsFolder(folder) && candidate.Value.StartsWith(folder.Value, comparison);

    /// <summary>A name the provider can hand out: not empty, not "." or "..", without '/'.</summary>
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

    /// <summary>The naming rules of the service, for <see cref="ProviderInfo.Names"/>.</summary>
    public NameRules Names => Kind == AzureServiceKind.Blob
        ? new NameRules
        {
            MaxLength = AzureConstants.MaxBlobNameLength,
            MaxPathLength = AzureConstants.MaxBlobNameLength,
            ForbidsControlChars = true,

            // Leading and trailing spaces are kept; a blob name that ends with a dot loses the dot on the
            // service, so only that case is refused.
            AllowsLeadingOrTrailingSpaceOrDot = true,
            AllowsTrailingDot = false,
        }
        : new NameRules
        {
            MaxLength = AzureConstants.MaxFileNameLength,
            MaxPathLength = AzureConstants.MaxFilePathLength,
            ForbiddenChars = "\"\\:|<>*?",
            ForbidsControlChars = true,
            AllowsLeadingOrTrailingSpaceOrDot = false,
        };

    /// <summary>
    /// Checks a new name: a container or share name at the account level, otherwise the naming rules of the
    /// service and the length of the resulting path.
    /// </summary>
    /// <exception cref="ArgumentException">The name is empty.</exception>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidName"/>.</exception>
    public void CheckNewName(ItemId parent, string name, bool isFolder)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        AzureLocation location = Locate(parent);
        if (location.IsAccount)
        {
            if (!isFolder)
            {
                throw StorageException.AccessDenied("storing a file outside a container or share", parent);
            }

            if (!AzureSettings.IsValidContainerName(name, Kind))
            {
                throw StorageException.InvalidName(name, Kind == AzureServiceKind.Blob ? "not a valid container name" : "not a valid share name");
            }

            return;
        }

        NameProblem problem = Names.Check(name);
        if (problem != NameProblem.None)
        {
            throw StorageException.InvalidName(name, problem.ToString());
        }

        int length = location.Path.Length + name.Length + (isFolder && Kind == AzureServiceKind.Blob ? 1 : 0);
        int limit = Kind == AzureServiceKind.Blob ? AzureConstants.MaxBlobNameLength : AzureConstants.MaxFilePathLength;
        if (length > limit)
        {
            throw StorageException.InvalidName(name, string.Create(CultureInfo.InvariantCulture, $"the path would exceed {limit} characters"));
        }
    }

    /// <summary>A short, non-identifying description of a handle for Debug logs: its depth and kind.</summary>
    public static string Describe(ItemId id)
    {
        var text = new StringBuilder();
        text.Append(IsFolder(id) ? "folder" : "file").Append(" at depth ").Append(id.Value.Count(c => c == '/') - (IsFolder(id) ? 1 : 0));
        return text.ToString();
    }
}
