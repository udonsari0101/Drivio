namespace Drivio.ShellExtension.Shell;

/// <summary>Path rules of the extension: normalising what Explorer hands over, and matching a path against a drive's roots.</summary>
internal static class ShellPath
{
    private const string LongPathPrefix = @"\\?\";
    private const string LongUncPrefix = @"\\?\UNC\";

    /// <summary>
    /// Normalises a full Windows path: strips the long-path prefix, turns forward slashes into backslashes and
    /// removes a trailing backslash except after a drive letter (<c>R:\</c>). Pure string work.
    /// </summary>
    /// <param name="path">The path.</param>
    /// <returns>The normalised path, or <see langword="null"/> when it is not a fully qualified path.</returns>
    public static string? Normalise(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0', StringComparison.Ordinal))
        {
            return null;
        }

        string candidate = path;
        if (candidate.StartsWith(LongUncPrefix, StringComparison.OrdinalIgnoreCase))
        {
            candidate = @"\\" + candidate[LongUncPrefix.Length..];
        }
        else if (candidate.StartsWith(LongPathPrefix, StringComparison.Ordinal))
        {
            candidate = candidate[LongPathPrefix.Length..];
        }

        candidate = candidate.Replace('/', '\\');
        if (!Path.IsPathFullyQualified(candidate))
        {
            return null;
        }

        if (candidate.Length > 3 && candidate.EndsWith('\\'))
        {
            candidate = candidate.TrimEnd('\\');
        }

        return candidate;
    }

    /// <summary>The folder that contains an item, or <see langword="null"/> for a root.</summary>
    /// <param name="path">A normalised path.</param>
    /// <returns>The parent folder, normalised.</returns>
    public static string? Parent(string path)
    {
        string? parent = Path.GetDirectoryName(path);
        return parent is null ? null : Normalise(parent);
    }

    /// <summary>Tells whether a path is one of the roots, comparing ignoring case and trailing backslashes.</summary>
    /// <param name="path">A normalised path.</param>
    /// <param name="roots">The spellings of a drive's root.</param>
    /// <returns>True when the path is a root.</returns>
    public static bool IsRoot(string path, IReadOnlyList<string> roots)
    {
        string bare = path.TrimEnd('\\');
        foreach (string root in roots)
        {
            if (string.Equals(bare, root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Tells whether a path lies on a drive with the given roots (the root included).</summary>
    /// <param name="path">A normalised path.</param>
    /// <param name="roots">The spellings of the drive's root.</param>
    /// <returns>True when the path is a root or lies below one.</returns>
    public static bool IsOnDrive(string path, IReadOnlyList<string> roots)
    {
        string bare = path.TrimEnd('\\');
        foreach (string root in roots)
        {
            string rootBare = root.TrimEnd('\\');
            if (rootBare.Length == 0)
            {
                continue;
            }

            if (string.Equals(bare, rootBare, StringComparison.OrdinalIgnoreCase)
                || bare.StartsWith(rootBare + "\\", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
