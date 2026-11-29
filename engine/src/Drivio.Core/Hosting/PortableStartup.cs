using System.Security.Cryptography;
using System.Text;

namespace Drivio.Core.Hosting;

/// <summary>Gives a portable copy its own data directory and background process identity.</summary>
public static class PortableStartup
{
    /// <summary>
    /// Resolves options for a portable launch. Explicit arguments take precedence over the launcher's
    /// absolute data path. Without either path, use the data directory next to the executable.
    /// </summary>
    public static CommonStartOptions Resolve(CommonStartOptions commandLine, string? environmentDataRoot, string executableDirectory)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        ArgumentException.ThrowIfNullOrWhiteSpace(executableDirectory);

        string fallbackRoot = environmentDataRoot is not null && Path.IsPathFullyQualified(environmentDataRoot)
            ? environmentDataRoot
            : Path.Combine(executableDirectory, "data");
        string dataRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(commandLine.DataRoot ?? fallbackRoot));
        string key = OperatingSystem.IsWindows() ? dataRoot.Replace('/', '\\').ToUpperInvariant() : dataRoot;
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return commandLine with
        {
            DataRoot = dataRoot,
            Instance = commandLine.Instance ?? "portable-" + Convert.ToHexStringLower(digest.AsSpan(0, 8)),
        };
    }
}
