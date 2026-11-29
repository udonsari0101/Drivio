using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;
using Drivio.Core.Settings;
using Drivio.Engine.Settings;

namespace Drivio.Engine.Platform;

/// <summary>
/// Finds the browsers registered with Windows (<c>Software\Clients\StartMenuInternet</c> of the user and of
/// the machine, both registry views) and marks the one Windows uses for web links. Reads only. Thread-safe.
/// </summary>
public sealed class RegistryBrowserSource : IInstalledBrowserSource
{
    private const string ClientsKeyPath = @"Software\Clients\StartMenuInternet";
    private const string UserChoiceKeyPath = @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice";
    private const string UserChoiceHttpKeyPath = @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\http\UserChoice";

    private readonly ILogger _logger;

    /// <summary>Creates the source.</summary>
    /// <param name="logger">Receives the registrations that could not be read; <see langword="null"/> for none.</param>
    public RegistryBrowserSource(ILogger<RegistryBrowserSource>? logger = null)
    {
        _logger = logger ?? NullLogger<RegistryBrowserSource>.Instance;
    }

    /// <inheritdoc />
    public IReadOnlyList<InstalledBrowser> GetBrowsers()
    {
        var found = new Dictionary<string, Registration>(StringComparer.OrdinalIgnoreCase);
        Collect(Registry.CurrentUser, RegistryView.Default, found);
        Collect(RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64), RegistryView.Registry64, found);
        Collect(RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32), RegistryView.Registry32, found);

        string? defaultProgId = ReadDefaultProgId();
        string? defaultExecutable = defaultProgId is null ? null : ReadProgIdExecutable(defaultProgId);

        var browsers = new List<InstalledBrowser>(found.Count);
        foreach (Registration registration in found.Values)
        {
            bool isDefault = (defaultProgId is not null && registration.ProgIds.Contains(defaultProgId))
                || (defaultExecutable is not null && string.Equals(defaultExecutable, registration.ExecutablePath, StringComparison.OrdinalIgnoreCase));
            browsers.Add(new InstalledBrowser
            {
                Id = registration.Id,
                Name = registration.Name,
                Version = ReadVersion(registration.ExecutablePath),
                ExecutablePath = registration.ExecutablePath,
                IsSystemDefault = isDefault,
                SupportsPrivateWindow = BrowserPrivateSwitches.Get(registration.ExecutablePath) is not null,
            });
        }

        return browsers;
    }

    /// <summary>Extracts the executable from a registered command line (<c>"C:\path\app.exe" --arg</c> or <c>C:\path\app.exe</c>). Pure.</summary>
    internal static string? ParseExecutable(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        string text = Environment.ExpandEnvironmentVariables(command.Trim());
        if (text.StartsWith('"'))
        {
            int close = text.IndexOf('"', 1);
            return close > 1 ? text[1..close] : null;
        }

        int exe = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exe > 0 ? text[..(exe + 4)] : text;
    }

    private void Collect(RegistryKey hive, RegistryView view, Dictionary<string, Registration> found)
    {
        try
        {
            using RegistryKey? clients = hive.OpenSubKey(ClientsKeyPath, writable: false);
            if (clients is null)
            {
                return;
            }

            foreach (string id in clients.GetSubKeyNames())
            {
                if (found.ContainsKey(id))
                {
                    continue;
                }

                using RegistryKey? browser = clients.OpenSubKey(id, writable: false);
                if (browser is null)
                {
                    continue;
                }

                string? executable = ParseExecutable(ReadDefault(browser, @"shell\open\command"));
                if (executable is null || !File.Exists(executable))
                {
                    continue;
                }

                string name = (browser.GetValue(null) as string)?.Trim() is { Length: > 0 } title
                    ? title
                    : (ReadValue(browser, "Capabilities", "ApplicationName") ?? id);
                var progIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string scheme in new[] { "http", "https" })
                {
                    if (ReadValue(browser, @"Capabilities\URLAssociations", scheme) is { Length: > 0 } progId)
                    {
                        progIds.Add(progId);
                    }
                }

                found[id] = new Registration(id, name, executable, progIds);
            }
        }
        catch (Exception exception) when (exception is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            _logger.LogDebug(exception, "The browser registrations of the {View} registry view could not be read.", view);
        }
        finally
        {
            if (!ReferenceEquals(hive, Registry.CurrentUser))
            {
                hive.Dispose();
            }
        }
    }

    private static string? ReadDefaultProgId()
    {
        foreach (string path in new[] { UserChoiceKeyPath, UserChoiceHttpKeyPath })
        {
            using RegistryKey? choice = Registry.CurrentUser.OpenSubKey(path, writable: false);
            if (choice?.GetValue("ProgId") is string { Length: > 0 } progId)
            {
                return progId;
            }
        }

        return null;
    }

    private static string? ReadProgIdExecutable(string progId)
    {
        using RegistryKey? command = Registry.ClassesRoot.OpenSubKey(progId + @"\shell\open\command", writable: false);
        return ParseExecutable(command?.GetValue(null) as string);
    }

    private static string? ReadDefault(RegistryKey key, string subKey)
    {
        using RegistryKey? child = key.OpenSubKey(subKey, writable: false);
        return child?.GetValue(null) as string;
    }

    private static string? ReadValue(RegistryKey key, string subKey, string name)
    {
        using RegistryKey? child = key.OpenSubKey(subKey, writable: false);
        return (child?.GetValue(name) as string)?.Trim();
    }

    private static string? ReadVersion(string executablePath)
    {
        try
        {
            FileVersionInfo info = FileVersionInfo.GetVersionInfo(executablePath);
            string? version = info.ProductVersion ?? info.FileVersion;
            return string.IsNullOrWhiteSpace(version) ? null : version.Trim();
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    private sealed record Registration(string Id, string Name, string ExecutablePath, HashSet<string> ProgIds);
}
