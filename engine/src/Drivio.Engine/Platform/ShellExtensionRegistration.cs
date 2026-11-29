using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Drivio.Engine;

/// <summary>
/// Tells whether the Explorer extension is registered for the current Windows user (CR-135): its COM class
/// under <c>HKEY_CURRENT_USER\Software\Classes\CLSID\{...}\InprocServer32</c> names a DLL that exists. Only
/// reads the registry.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class ShellExtensionRegistration
{
    /// <summary>The class id of the extension's context-menu handler (the extension registers it first).</summary>
    public const string ContextMenuClassId = "{8D118AC2-D4B1-45EB-A10C-40D8A7398B6D}";

    /// <summary>The key of the in-process server below the current user's classes.</summary>
    public const string ServerKeyPath = @"Software\Classes\CLSID\" + ContextMenuClassId + @"\InprocServer32";

    /// <summary>Reads the registration of the current user.</summary>
    /// <returns>True when the registration names a DLL that exists.</returns>
    public static bool IsRegisteredForCurrentUser() => IsRegistered(ReadServerPath, File.Exists);

    /// <summary>Decides from a registration's server path; for tests without the registry.</summary>
    /// <param name="readServerPath">Reads the default value of the server key; <see langword="null"/> when there is none.</param>
    /// <param name="fileExists">Tells whether a file exists.</param>
    /// <returns>True when the path names a DLL that exists.</returns>
    public static bool IsRegistered(Func<string?> readServerPath, Func<string, bool> fileExists)
    {
        ArgumentNullException.ThrowIfNull(readServerPath);
        ArgumentNullException.ThrowIfNull(fileExists);
        string? path = readServerPath()?.Trim().Trim('"');
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        path = Environment.ExpandEnvironmentVariables(path);
        return Path.IsPathFullyQualified(path) && fileExists(path);
    }

    private static string? ReadServerPath()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(ServerKeyPath, writable: false);
        return key?.GetValue(null) as string;
    }
}
