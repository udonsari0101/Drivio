using System.Diagnostics.CodeAnalysis;
using Drivio.Core.Storage;

namespace Drivio.Providers.Koofr;

/// <summary>
/// The handle of one item of a Koofr drive. Koofr addresses every file by a pair of mount ("place") id and a
/// path inside that mount; the handle carries both.
/// </summary>
/// <remarks>
/// <para>
/// Spelling: <c>/</c> for the drive's virtual root (the list of places), <c>{mountId}:{path}</c> for
/// everything inside a place, with <c>{mountId}:/</c> for the root of the place. Paths start with '/', have
/// no empty segment and no trailing '/'. Names keep the spelling the service reported.
/// </para>
/// <para>
/// The service matches names without regard to case, so the comparisons that decide whether two handles
/// name the same item (<see cref="SameItem"/>, <see cref="IsSameOrAncestorOf"/>) ignore case; equality of the
/// record itself is ordinal, like <see cref="ItemId"/>.
/// </para>
/// </remarks>
/// <param name="MountId">The mount id; <c>null</c> only for the virtual root.</param>
/// <param name="Path">The path inside the mount; "/" for the mount's root and for the virtual root.</param>
internal readonly record struct KoofrHandle(string? MountId, string Path)
{
    /// <summary>The spelling of the virtual root.</summary>
    public const string VirtualRootText = "/";

    /// <summary>The drive's virtual root, whose children are the places of the account.</summary>
    public static KoofrHandle VirtualRoot { get; } = new(null, "/");

    /// <summary>Whether this is the virtual root.</summary>
    public bool IsVirtualRoot => MountId is null;

    /// <summary>Whether this is the root of a place.</summary>
    public bool IsMountRoot => MountId is not null && Path.Length == 1;

    /// <summary>The last path segment; empty for a root.</summary>
    public string Name => Path.Length == 1 ? string.Empty : Path[(Path.LastIndexOf('/') + 1)..];

    /// <summary>The containing folder: the parent path in the same place; the root of a place lies in the virtual root.</summary>
    public KoofrHandle Parent
    {
        get
        {
            if (MountId is null)
            {
                return VirtualRoot;
            }

            if (Path.Length == 1)
            {
                return VirtualRoot;
            }

            int index = Path.LastIndexOf('/');
            return new KoofrHandle(MountId, index == 0 ? "/" : Path[..index]);
        }
    }

    /// <summary>The root of a place.</summary>
    /// <param name="mountId">The mount id.</param>
    public static KoofrHandle MountRoot(string mountId) => new(mountId, "/");

    /// <summary>The child <paramref name="name"/> of this folder inside the same place.</summary>
    /// <param name="name">A single segment.</param>
    /// <exception cref="InvalidOperationException">This is the virtual root (its children are places, not paths).</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> is not a valid segment.</exception>
    public KoofrHandle Child(string name)
    {
        if (MountId is null)
        {
            throw new InvalidOperationException("The children of the virtual root are places; they have no path of their own.");
        }

        if (!StoragePath.IsValidSegment(name))
        {
            throw new ArgumentException($"'{name}' is not a valid single path segment.", nameof(name));
        }

        return new KoofrHandle(MountId, CombinePath(Path, name));
    }

    /// <summary>Joins a folder path and a name.</summary>
    /// <param name="folder">A path starting with '/'.</param>
    /// <param name="name">A single segment.</param>
    public static string CombinePath(string folder, string name) => folder.Length == 1 ? "/" + name : folder + "/" + name;

    /// <summary>The handle as an <see cref="ItemId"/>.</summary>
    public ItemId ToItemId() => new(MountId is null ? VirtualRootText : MountId + ":" + Path);

    /// <summary>Whether both handles name the same item of the case-insensitive store.</summary>
    /// <param name="other">The other handle.</param>
    public bool SameItem(KoofrHandle other) =>
        string.Equals(MountId, other.MountId, StringComparison.Ordinal)
        && string.Equals(Path, other.Path, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="other"/> is this item or lies below it (same place, case-insensitive).</summary>
    /// <param name="other">The other handle.</param>
    public bool IsSameOrAncestorOf(KoofrHandle other)
    {
        if (MountId is null)
        {
            return true;
        }

        if (!string.Equals(MountId, other.MountId, StringComparison.Ordinal))
        {
            return false;
        }

        if (Path.Length == 1 || string.Equals(Path, other.Path, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return other.Path.Length > Path.Length
            && other.Path.StartsWith(Path, StringComparison.OrdinalIgnoreCase)
            && other.Path[Path.Length] == '/';
    }

    /// <summary>Reads a handle this provider issued.</summary>
    /// <param name="id">The handle.</param>
    /// <param name="handle">The parsed handle.</param>
    /// <returns>Whether the text is a well-formed handle.</returns>
    public static bool TryParse(ItemId id, out KoofrHandle handle)
    {
        handle = VirtualRoot;
        string text = id.Value;
        if (text == VirtualRootText)
        {
            handle = VirtualRoot;
            return true;
        }

        int colon = text.IndexOf(':', StringComparison.Ordinal);
        if (colon <= 0)
        {
            return false;
        }

        string mountId = text[..colon];
        string path = text[(colon + 1)..];
        if (!IsValidMountId(mountId) || !IsValidPath(path))
        {
            return false;
        }

        handle = new KoofrHandle(mountId, path);
        return true;
    }

    /// <summary>Whether a mount id can be part of a handle: not empty, without ':' '/' or control characters.</summary>
    /// <param name="mountId">The id.</param>
    public static bool IsValidMountId([NotNullWhen(true)] string? mountId)
    {
        if (string.IsNullOrEmpty(mountId) || mountId.Length > 256)
        {
            return false;
        }

        foreach (char c in mountId)
        {
            if (c is ':' or '/' or '\\' || char.IsControl(c) || char.IsWhiteSpace(c))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Whether a path is in the normal form of a handle.</summary>
    /// <param name="path">The path.</param>
    public static bool IsValidPath(string path)
    {
        if (path.Length == 0 || path[0] != '/')
        {
            return false;
        }

        if (path.Length == 1)
        {
            return true;
        }

        if (path[^1] == '/')
        {
            return false;
        }

        foreach (string segment in path[1..].Split('/'))
        {
            if (!StoragePath.IsValidSegment(segment))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The handle's text.</summary>
    public override string ToString() => ToItemId().Value;
}
