namespace Drivio.Core.FileSystem;

/// <summary>Lexical POSIX path validation for folder mounts and item routing.</summary>
public static class PosixMountPath
{
    /// <summary>Accepts an absolute path with no relative or ambiguous components.</summary>
    public static bool TryCanonical(string? path, out string canonical)
    {
        canonical = string.Empty;
        if (path is null || !path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal)
            || path.Contains('\\') || path.Any(char.IsControl))
        {
            return false;
        }

        string[] components = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (components.Any(component => component is "." or ".."))
        {
            return false;
        }

        canonical = "/" + string.Join('/', components);
        return true;
    }

    /// <summary>Gets the in-volume path for an item inside a specific mounted folder.</summary>
    public static bool TryGetVolumePath(string path, string root, out string relative)
    {
        relative = string.Empty;
        if (!TryCanonical(path, out string item) || !TryCanonical(root, out string parent) || parent == "/")
        {
            return false;
        }

        if (item.Equals(parent, StringComparison.Ordinal))
        {
            relative = "\\";
            return true;
        }

        if (!item.StartsWith(parent + "/", StringComparison.Ordinal))
        {
            return false;
        }

        relative = item[parent.Length..].Replace('/', '\\');
        return true;
    }
}
