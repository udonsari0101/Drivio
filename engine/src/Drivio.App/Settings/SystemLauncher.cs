using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Microsoft.Extensions.Logging;
using Drivio.Core.Settings;

namespace Drivio.App.Settings;

/// <summary>
/// Hands things to Windows: opens a folder or reveals a file in File Explorer, opens a web page in the default
/// browser, opens a page of the Windows settings. The seam the screens use, replaced in tests.
/// </summary>
internal interface ISystemLauncher
{
    /// <summary>Opens a folder in File Explorer.</summary>
    /// <param name="path">The absolute path of the folder.</param>
    /// <returns><see langword="true"/> when Windows accepted the request.</returns>
    bool OpenFolder(string path);

    /// <summary>Opens File Explorer at the folder of a file with the file selected.</summary>
    /// <param name="path">The absolute path of the file.</param>
    /// <returns><see langword="true"/> when Windows accepted the request.</returns>
    bool RevealFile(string path);

    /// <summary>Opens a web page in the user's default browser.</summary>
    /// <param name="uri">An absolute <c>https</c> address.</param>
    /// <returns><see langword="true"/> when Windows accepted the request.</returns>
    bool OpenWebPage(Uri uri);

    /// <summary>Opens the "Startup apps" page of the Windows settings.</summary>
    /// <returns><see langword="true"/> when Windows accepted the request.</returns>
    bool OpenStartupApps();
}

/// <summary>The launcher over the Windows shell.</summary>
/// <param name="logger">Logging; paths are logged at debug level only.</param>
internal sealed class ShellSystemLauncher(ILogger<ShellSystemLauncher> logger) : ISystemLauncher
{
    /// <summary>The address of the "Startup apps" page of the Windows settings (<see cref="WindowsSettingsPages.StartupApps"/>).</summary>
    public const string StartupAppsUri = WindowsSettingsPages.StartupApps;

    /// <inheritdoc />
    public bool OpenFolder(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Directory.Exists(path))
        {
            logger.LogInformation("A folder to open does not exist.");
            return false;
        }

        return Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { path }, UseShellExecute = false });
    }

    /// <inheritdoc />
    public bool RevealFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Start(new ProcessStartInfo("explorer.exe") { Arguments = "/select,\"" + path.Replace("\"", string.Empty, StringComparison.Ordinal) + "\"", UseShellExecute = false });
    }

    /// <inheritdoc />
    public bool OpenWebPage(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps)
        {
            logger.LogWarning("Only https addresses are opened.");
            return false;
        }

        return Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }

    /// <inheritdoc />
    public bool OpenStartupApps() => Start(new ProcessStartInfo(StartupAppsUri) { UseShellExecute = true });

    private bool Start(ProcessStartInfo info)
    {
        try
        {
            using Process? process = Process.Start(info);
            return true;
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            logger.LogWarning(exception, "Windows did not accept a request to open something.");
            return false;
        }
    }
}
