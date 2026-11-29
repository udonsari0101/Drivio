namespace Drivio.Shell.Dispatch;

/// <summary>The path rules of the shell channel: which paths lie on a drive, and which are acceptable local paths.</summary>
internal static class ShellPaths
{
    private const string LongPathPrefix = @"\\?\";
    private const string LongUncPrefix = @"\\?\UNC\";

    /// <summary>
    /// Normalises a full Windows path for comparison: strips the long-path prefix, resolves <c>.</c> and
    /// <c>..</c> segments (a pure string operation that does not touch the disk) and removes a trailing
    /// backslash except after a drive letter.
    /// </summary>
    /// <param name="path">The path.</param>
    /// <returns>The normalised path, or <see langword="null"/> when the path is not a fully qualified Windows path.</returns>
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

        try
        {
            candidate = Path.GetFullPath(candidate);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        if (candidate.Length > 3 && candidate.EndsWith('\\'))
        {
            candidate = candidate.TrimEnd('\\');
        }

        return candidate;
    }

    /// <summary>Tells whether a path lies on a drive with the given roots (the root itself included).</summary>
    /// <param name="path">The path.</param>
    /// <param name="roots">The spellings of the drive's root, each with a trailing backslash.</param>
    /// <returns>True when the normalised path is a root or lies below one.</returns>
    public static bool IsOnDrive(string? path, IReadOnlyList<string> roots)
    {
        string? normalised = Normalise(path);
        if (normalised is null)
        {
            return false;
        }

        foreach (string root in roots)
        {
            string? normalisedRoot = Normalise(root);
            if (normalisedRoot is null)
            {
                continue;
            }

            string bare = normalisedRoot.TrimEnd('\\');
            if (string.Equals(normalised.TrimEnd('\\'), bare, StringComparison.OrdinalIgnoreCase)
                || normalised.StartsWith(bare + "\\", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Tells whether a path is a fully qualified Windows path (a local path an operation may write or read).</summary>
    /// <param name="path">The path.</param>
    /// <returns>True when it can be normalised.</returns>
    public static bool IsFullyQualified(string? path) => Normalise(path) is not null;

    /// <summary>The total length of a list of paths in UTF-16 units, saturating at <see cref="int.MaxValue"/>.</summary>
    /// <param name="paths">The paths.</param>
    /// <returns>The sum of their lengths.</returns>
    public static long TotalLength(IEnumerable<string?> paths)
    {
        long total = 0;
        foreach (string? path in paths)
        {
            total += path?.Length ?? 0;
        }

        return total;
    }
}
