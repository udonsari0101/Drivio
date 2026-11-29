namespace Drivio.Core.FileSystem;

/// <summary>Pure Windows-path checks for routing a request into a mounted drive.</summary>
/// <remarks>
/// A caller may supply a path, so routing accepts only fully-qualified ordinary drive or UNC paths.
/// Relative segments and device spellings are refused before matching a mount root. This does not open
/// the path or follow reparse points; local file I/O in the machine service has a separate rights check.
/// </remarks>
public static class WindowsMountPath
{
    /// <summary>Canonicalises an ordinary absolute path for a lexical mount-root comparison.</summary>
    /// <param name="path">A Windows drive or UNC path.</param>
    /// <param name="canonical">The canonical path, or an empty string on failure.</param>
    /// <returns>True when the path is an ordinary fully-qualified path without relative segments.</returns>
    public static bool TryCanonical(string? path, out string canonical)
    {
        canonical = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string candidate = path.Replace('/', '\\');
        if (candidate.StartsWith(@"\\?\", StringComparison.Ordinal)
            || candidate.StartsWith(@"\\.\", StringComparison.Ordinal)
            || candidate.StartsWith(@"\??\", StringComparison.Ordinal)
            || candidate.Split('\\').Any(segment => segment is "." or "..")
            || !Path.IsPathFullyQualified(candidate))
        {
            return false;
        }

        try
        {
            canonical = Path.GetFullPath(candidate);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>Whether a path is the root itself or a descendant, without accepting a sibling prefix.</summary>
    /// <param name="path">The requested path.</param>
    /// <param name="root">The mounted root.</param>
    /// <returns>True only for ordinary absolute paths inside the root.</returns>
    public static bool IsAtOrBelow(string? path, string? root)
    {
        if (!TryCanonical(path, out string candidate) || !TryCanonical(root, out string mount))
        {
            return false;
        }

        string withSlash = mount.EndsWith('\\') ? mount : mount + "\\";
        return candidate.Equals(mount.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
            || candidate.StartsWith(withSlash, StringComparison.OrdinalIgnoreCase);
    }
}
