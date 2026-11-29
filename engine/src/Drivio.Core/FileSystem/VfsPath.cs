namespace Drivio.Core.FileSystem;

/// <summary>
/// Pure helpers for the path form used at the file-system seam.
/// </summary>
/// <remarks>
/// <para><b>Path form.</b> A seam path is a Windows-style path relative to the volume root:</para>
/// <list type="bullet">
/// <item><description>it starts with one backslash; the root itself is exactly <c>"\"</c> (<see cref="Root"/>);</description></item>
/// <item><description>components are separated by single backslashes; there is no trailing backslash except for the root;</description></item>
/// <item><description>there is no drive letter, no UNC prefix, no <c>"."</c> or <c>".."</c> component and no forward slash;</description></item>
/// <item><description>the spelling is whatever the calling program typed; the volume resolves it according to its case rule
/// (<see cref="VolumeFacts.CaseSensitiveSearch"/>) and reports the stored spelling back
/// (<see cref="OpenResult.NormalizedPath"/>, <see cref="DirectoryEntry.Name"/>);</description></item>
/// <item><description>a named-stream suffix (<c>"\file.txt:stream"</c>) may arrive from Windows; volumes without named
/// streams answer <see cref="VfsStatus.ObjectNameInvalid"/> (see <see cref="HasStreamSuffix"/>).</description></item>
/// </list>
/// <para>
/// All methods are pure and thread-safe, never touch a file system, and treat their arguments as opaque
/// UTF-16 text (no normalisation). Unless stated otherwise they require a well-formed path
/// (<see cref="IsWellFormed"/>) and throw <see cref="ArgumentNullException"/> for <see langword="null"/>.
/// </para>
/// </remarks>
public static class VfsPath
{
    /// <summary>The component separator, a backslash.</summary>
    public const char Separator = '\\';

    /// <summary>The path of the volume root: a single backslash.</summary>
    public const string Root = "\\";

    /// <summary>Tells whether a path is the volume root.</summary>
    /// <param name="path">A seam path.</param>
    /// <returns><see langword="true"/> for exactly <c>"\"</c>.</returns>
    public static bool IsRoot(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.Length == 1 && path[0] == Separator;
    }

    /// <summary>
    /// Checks the syntactic rules listed in the type remarks. It does not check whether the components are
    /// valid Windows names (see <see cref="WindowsNames.Check"/>) and ignores a named-stream suffix.
    /// </summary>
    /// <param name="path">The text to check; <see langword="null"/> is allowed and yields <see langword="false"/>.</param>
    /// <returns><see langword="true"/> when <paramref name="path"/> is a well-formed seam path.</returns>
    public static bool IsWellFormed(string? path)
    {
        if (string.IsNullOrEmpty(path) || path[0] != Separator)
            return false;
        if (path.Length == 1)
            return true;
        if (path[^1] == Separator || path.Contains('/'))
            return false;

        int start = 1;
        while (start <= path.Length)
        {
            int end = path.IndexOf(Separator, start);
            if (end < 0)
                end = path.Length;

            ReadOnlySpan<char> component = path.AsSpan(start, end - start);
            if (component.Length == 0 || component is "." || component is "..")
                return false;

            start = end + 1;
        }

        return true;
    }

    /// <summary>Returns the last component of a path.</summary>
    /// <param name="path">A well-formed seam path.</param>
    /// <returns>The text after the last backslash; the empty string for the root.</returns>
    public static string GetName(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        int index = path.LastIndexOf(Separator);
        return index < 0 ? path : path[(index + 1)..];
    }

    /// <summary>Returns the path of the containing folder.</summary>
    /// <param name="path">A well-formed seam path.</param>
    /// <returns>
    /// The parent path (<c>"\"</c> for a first-level item); <see langword="null"/> for the root, which has
    /// no parent.
    /// </returns>
    public static string? GetParent(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Length <= 1)
            return null;

        int index = path.LastIndexOf(Separator);
        return index <= 0 ? Root : path[..index];
    }

    /// <summary>Appends one component to a folder path.</summary>
    /// <param name="directory">A well-formed seam path of a folder.</param>
    /// <param name="name">One component; must not be empty and must not contain a backslash.</param>
    /// <returns>The combined path.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or contains a backslash.</exception>
    public static string Combine(string directory, string name)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(name);
        if (name.Length == 0 || name.Contains(Separator))
            throw new ArgumentException("A path component must be non-empty and must not contain a backslash.", nameof(name));

        return directory.Length <= 1 ? Root + name : directory + Separator + name;
    }

    /// <summary>Splits a path into its components.</summary>
    /// <param name="path">A well-formed seam path.</param>
    /// <returns>The components from the root downwards; an empty array for the root.</returns>
    public static string[] Split(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.Length <= 1 ? [] : path[1..].Split(Separator);
    }

    /// <summary>Counts the components of a path.</summary>
    /// <param name="path">A well-formed seam path.</param>
    /// <returns>0 for the root, 1 for a first-level item, and so on.</returns>
    public static int GetDepth(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.Length <= 1 ? 0 : path.AsSpan().Count(Separator);
    }

    /// <summary>
    /// Tells whether <paramref name="path"/> names <paramref name="ancestor"/> itself or something below it.
    /// Used, for example, to refuse moving a folder into its own subtree.
    /// </summary>
    /// <param name="path">A well-formed seam path.</param>
    /// <param name="ancestor">A well-formed seam path.</param>
    /// <param name="caseSensitive">The volume's case rule; <see langword="false"/> compares ordinally ignoring case.</param>
    /// <returns><see langword="true"/> when <paramref name="path"/> equals or lies below <paramref name="ancestor"/>.</returns>
    public static bool IsSameOrDescendant(string path, string ancestor, bool caseSensitive = false)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(ancestor);

        StringComparison comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (ancestor.Length <= 1)
            return true;
        if (!path.StartsWith(ancestor, comparison))
            return false;
        return path.Length == ancestor.Length || path[ancestor.Length] == Separator;
    }

    /// <summary>
    /// Returns the comparer that implements a volume's name-matching rule for whole names and whole paths.
    /// </summary>
    /// <param name="caseSensitive">
    /// <see langword="true"/> for exact (ordinal) matching; <see langword="false"/> for the Windows default,
    /// ordinal matching that ignores case.
    /// </param>
    /// <returns><see cref="StringComparer.Ordinal"/> or <see cref="StringComparer.OrdinalIgnoreCase"/>.</returns>
    public static StringComparer GetComparer(bool caseSensitive) =>
        caseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    /// <summary>
    /// Tells whether the last component carries a named-stream suffix, that is, contains a colon.
    /// </summary>
    /// <param name="path">A seam path.</param>
    /// <returns><see langword="true"/> when the last component contains <c>':'</c>.</returns>
    public static bool HasStreamSuffix(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        int index = path.LastIndexOf(Separator);
        return path.AsSpan(index + 1).Contains(':');
    }
}
