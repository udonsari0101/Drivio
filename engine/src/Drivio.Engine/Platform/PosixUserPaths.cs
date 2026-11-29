using Drivio.Core.Hosting;

namespace Drivio.Engine.Platform;

/// <summary>Resolves the current user's isolated application paths on Linux and macOS.</summary>
public static class PosixUserPaths
{
    /// <summary>Uses an explicit absolute root, or the platform's per-user application directory.</summary>
    public static AppPaths Create(string? overrideRoot = null)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException();
        }

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!Path.IsPathFullyQualified(home))
        {
            throw new InvalidOperationException("The current user's home folder is unavailable.");
        }

        string? state = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        string local = OperatingSystem.IsMacOS()
            ? Path.Combine(home, "Library", "Application Support")
            : state is { Length: > 0 } && Path.IsPathFullyQualified(state)
                ? state
                : Path.Combine(home, ".local", "state");
        string data = overrideRoot ?? Path.Combine(local, "Drivio");
        if (!Path.IsPathFullyQualified(data))
        {
            throw new ArgumentException("Use an absolute working data path.", nameof(overrideRoot));
        }

        string documents = Path.Combine(home, "Documents");
        return AppPaths.Create(Path.GetFullPath(data), Directory.Exists(documents) ? documents : home);
    }
}
