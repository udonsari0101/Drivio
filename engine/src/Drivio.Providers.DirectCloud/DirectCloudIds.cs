using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Drivio.Core.Storage;

namespace Drivio.Providers.DirectCloud;

/// <summary>What a handle of this provider names.</summary>
internal enum DirectCloudItemType
{
    /// <summary>The drive's root: the account's top level, which holds the system folders (My Box, Shared Box).</summary>
    Root = 0,

    /// <summary>A folder, including the system folders of the top level.</summary>
    Folder = 1,

    /// <summary>A file.</summary>
    File = 2,
}

/// <summary>A parsed handle.</summary>
/// <param name="Type">What the handle names.</param>
/// <param name="Seq">The folder's <c>dir_seq</c> or the file's <c>file_seq</c>; 0 for the root.</param>
/// <param name="Node">The folder's own node, or for a file the node of the folder holding it; empty for the root.</param>
/// <param name="ParentNode">For a folder: the node of the folder holding it, empty for the system folders of the top level.</param>
/// <param name="Name">The item's name when the handle was issued; empty for the root.</param>
internal readonly record struct DirectCloudRef(DirectCloudItemType Type, long Seq, string Node, string ParentNode, string Name)
{
    /// <summary>Whether this is a system folder of the top level (My Box or Shared Box).</summary>
    public bool IsTopLevel => Type == DirectCloudItemType.Folder && ParentNode.Length == 0;
}

/// <summary>
/// The handles of the provider. The service addresses a folder by its <em>node</em> (a code such as
/// <c>1{2011</c>) and identifies it by <c>dir_seq</c>; a file by its <c>file_seq</c> together with the node of
/// its folder - every file call takes that node in the path. A handle therefore carries those values, and
/// the item's name:
/// <list type="bullet">
/// <item><description>root: <c>/</c>;</description></item>
/// <item><description>folder: <c>d|{dir_seq}|{node}|{parent node}|{name}</c> (the parent node is needed to read the folder's own details);</description></item>
/// <item><description>file: <c>f|{file_seq}|{node of the folder}|{name}</c>.</description></item>
/// </list>
/// The separator <c>|</c> cannot occur in a node: the service itself joins nodes with it in its move calls.
/// The name comes last and may contain anything.
/// </summary>
/// <remarks>
/// Handles do not survive a move or a rename. A file's handle names its folder, and the documented
/// node-length rules (system folders have three characters, first-level shared folders six) together with
/// the examples show that a node is the path of three-character codes from the top, so a moved folder - and
/// everything below it - gets new nodes. A renamed item keeps its node and sequence number, but its handle
/// carries the old name and is no longer found by <see cref="IStorageProvider.TryGetItemAsync"/>: like a path
/// handle, a handle names an item at one place under one name, which is what the file system expects from a
/// store without stable handles.
/// </remarks>
internal static class DirectCloudIds
{
    private const char Separator = '|';

    /// <summary>The handle of the drive's root.</summary>
    public static ItemId Root { get; } = new("/");

    /// <summary>The handle of a folder.</summary>
    public static ItemId Folder(long dirSeq, string node, string parentNode, string name)
    {
        CheckPart(node, nameof(node));
        CheckPart(parentNode, nameof(parentNode));
        ArgumentNullException.ThrowIfNull(name);
        return new ItemId(string.Create(CultureInfo.InvariantCulture, $"d|{dirSeq}|{node}|{parentNode}|{name}"));
    }

    /// <summary>The handle of a file.</summary>
    public static ItemId File(long fileSeq, string node, string name)
    {
        CheckPart(node, nameof(node));
        ArgumentNullException.ThrowIfNull(name);
        return new ItemId(string.Create(CultureInfo.InvariantCulture, $"f|{fileSeq}|{node}|{name}"));
    }

    /// <summary>Reads a handle; <c>false</c> for text this provider did not issue.</summary>
    public static bool TryParse(ItemId id, out DirectCloudRef parsed)
    {
        parsed = default;
        string value = id.Value;
        if (value == "/")
        {
            parsed = new DirectCloudRef(DirectCloudItemType.Root, 0, string.Empty, string.Empty, string.Empty);
            return true;
        }

        if (value.StartsWith("d|", StringComparison.Ordinal))
        {
            string[] parts = value.Split(Separator, 5);
            if (parts.Length == 5 && TryParseSeq(parts[1], out long dirSeq) && parts[2].Length > 0 && parts[4].Length > 0)
            {
                parsed = new DirectCloudRef(DirectCloudItemType.Folder, dirSeq, parts[2], parts[3], parts[4]);
                return true;
            }
        }
        else if (value.StartsWith("f|", StringComparison.Ordinal))
        {
            string[] parts = value.Split(Separator, 4);
            if (parts.Length == 4 && TryParseSeq(parts[1], out long fileSeq) && parts[2].Length > 0 && parts[3].Length > 0)
            {
                parsed = new DirectCloudRef(DirectCloudItemType.File, fileSeq, parts[2], string.Empty, parts[3]);
                return true;
            }
        }

        return false;
    }

    /// <summary>Reads a handle; fails as not found for text this provider did not issue.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.NotFound"/>.</exception>
    public static DirectCloudRef Parse(ItemId id) =>
        TryParse(id, out DirectCloudRef parsed) ? parsed : throw StorageException.NotFound(id);

    /// <summary>Whether a node is the same as, or lies below, another node (the node-path structure described above).</summary>
    public static bool IsSameOrBelow(string node, string ancestor) =>
        ancestor.Length > 0 && node.StartsWith(ancestor, StringComparison.Ordinal);

    /// <summary>Whether a text can be a node in a handle.</summary>
    public static bool IsUsablePart([NotNullWhen(true)] string? part) => part is not null && part.IndexOf(Separator, StringComparison.Ordinal) < 0;

    private static bool TryParseSeq(string text, out long seq) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out seq) && seq >= 0;

    private static void CheckPart(string part, string name)
    {
        ArgumentNullException.ThrowIfNull(part, name);
        if (!IsUsablePart(part))
        {
            throw new ArgumentException("A node must not contain '|'.", name);
        }
    }
}
