namespace Drivio.Core.Providers;

/// <summary>Formats a login-relative SFTP mount path for connection setup and display.</summary>
public static class SftpMountPath
{
    /// <summary>Returns a home-qualified path when the drive uses the login folder as its base.</summary>
    public static string? FromLoginFolder(IReadOnlyDictionary<string, string> settings)
    {
        if (!bool.TryParse(settings.GetValueOrDefault(FieldKeys.SftpPathFromHome), out bool enabled) || !enabled)
        {
            return null;
        }

        string path = (settings.GetValueOrDefault(FieldKeys.Path) ?? string.Empty).Trim().Replace('\\', '/').TrimStart('/');
        if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal))
        {
            path = path[1..].TrimStart('/');
        }

        while (path.StartsWith("./", StringComparison.Ordinal))
        {
            path = path[2..].TrimStart('/');
        }

        return path is "" or "." ? "~" : "~/" + path;
    }
}
