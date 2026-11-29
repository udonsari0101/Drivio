using System.Text.Json;
using Microsoft.Win32;
using Drivio.Core.Hosting;
using Drivio.Core.Settings;
using Drivio.Engine.Platform;
using Drivio.Engine.Settings;

namespace Drivio.Host;

/// <summary>Removes the start-up entry of the current Windows user.</summary>
internal interface IAutostartEntry
{
    /// <summary>Removes the entry and its "approved" state; nothing happens when there is none.</summary>
    /// <returns>True when something was removed.</returns>
    bool Remove();
}

/// <summary>
/// The start-up entry in the per-user "run at sign-in" list of Windows (<see cref="AutostartContract.RunValueName"/>):
/// the value is removed through the engine's own writer of it
/// (<see cref="Drivio.Engine.Platform.RegistryAutostartRegistration"/>), and the "approved" state Windows keeps
/// for it in the <c>StartupApproved</c> list goes with it.
/// </summary>
internal sealed class RegistryAutostartEntry : IAutostartEntry
{
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    private readonly IAutostartRegistration _run;
    private readonly RegistryKey _root;
    private readonly string _approvedKey;

    public RegistryAutostartEntry()
        : this(RegistryAutostartRegistration.ForCurrentInstallation(), Registry.CurrentUser, ApprovedKey)
    {
    }

    internal RegistryAutostartEntry(IAutostartRegistration run, RegistryKey root, string approvedKey)
    {
        _run = run;
        _root = root;
        _approvedKey = approvedKey;
    }

    public bool Remove()
    {
        if (!_run.IsSupported || !_run.CanRemoveApproval)
        {
            return false;
        }

        bool removed = _run.GetState() != AutostartState.NotRegistered;
        _run.SetEnabled(false);
        if (_run.GetState() != AutostartState.NotRegistered)
        {
            // A foreign command was preserved; its Windows approval must remain untouched too.
            return false;
        }

        using RegistryKey? approved = _root.OpenSubKey(_approvedKey, writable: true);
        if (approved?.GetValue(AutostartContract.RunValueName) is not null)
        {
            approved.DeleteValue(AutostartContract.RunValueName, throwOnMissingValue: false);
            removed = true;
        }

        return removed;
    }
}

/// <summary>
/// <c>--uninstall-cleanup</c>: removes what the product keeps for the current Windows user - configuration,
/// secrets, cache (also a cache folder the settings moved elsewhere: its drive folders only), logs, crash
/// dumps, instance records, the sign-in window's profile - and the start-up entry. Refused while an engine
/// or the application of the same scope runs.
/// </summary>
/// <remarks>
/// Only the folders of the product's layout are removed from the data root, never anything else that might
/// be stored there; the data root itself is removed when it is empty afterwards. The start-up entry belongs
/// to the installation and is removed only for the default instance.
/// </remarks>
internal sealed class UninstallCleanup
{
    private static readonly string[] OwnFolders =
    [
        AppPathLayout.ConfigFolderName,
        AppPathLayout.SecretsFolderName,
        AppPathLayout.CacheFolderName,
        AppPathLayout.LogsFolderName,
        AppPathLayout.CrashDumpsFolderName,
        AppPathLayout.RuntimeFolderName,
        AppPathLayout.BrowserProfileFolderName,
    ];

    private readonly IAppPaths _paths;
    private readonly string? _instance;
    private readonly IAutostartEntry _autostart;
    private readonly Action<string> _report;
    private readonly Func<ProcessRole, bool> _isRunning;

    /// <summary>Creates the clean-up.</summary>
    /// <param name="paths">The paths to clean.</param>
    /// <param name="userSid">The current user's security identifier.</param>
    /// <param name="instance">The instance name; <see langword="null"/> for the default instance.</param>
    /// <param name="autostart">The start-up entry.</param>
    /// <param name="report">Receives one line per step (the console with <c>--verbose</c>).</param>
    /// <param name="isRunning">Tells whether a process of a role runs; <see langword="null"/> to look for its single-instance object.</param>
    public UninstallCleanup(
        IAppPaths paths, string userSid, string? instance, IAutostartEntry autostart, Action<string> report, Func<ProcessRole, bool>? isRunning = null)
    {
        _paths = paths;
        _instance = instance;
        _autostart = autostart;
        _report = report;
        _isRunning = isRunning ?? (role => HostInstanceGuard.IsRunning(role, userSid, instance));
    }

    /// <summary>Runs the clean-up.</summary>
    /// <returns>An exit code: <see cref="ExitCodes.Success"/>, <see cref="ExitCodes.AlreadyRunning"/> while an engine runs, <see cref="ExitCodes.MaintenanceFailed"/> while the application runs or when something could not be removed.</returns>
    public int Run()
    {
        if (_isRunning(ProcessRole.Host))
        {
            _report("The engine is running; exit Drivio first.");
            return ExitCodes.AlreadyRunning;
        }

        if (_isRunning(ProcessRole.App))
        {
            _report("The Drivio application is running; exit it first.");
            return ExitCodes.MaintenanceFailed;
        }

        bool complete = true;
        string? movedCacheRoot = ReadConfiguredCacheRoot();
        if (movedCacheRoot is not null)
        {
            complete &= RemoveDriveCacheFolders(movedCacheRoot);
        }

        foreach (string folder in OwnFolders)
        {
            complete &= RemoveFolder(Path.Combine(_paths.DataRoot, folder));
        }

        try
        {
            if (Directory.Exists(_paths.DataRoot) && !Directory.EnumerateFileSystemEntries(_paths.DataRoot).Any())
            {
                Directory.Delete(_paths.DataRoot);
                _report("Removed " + _paths.DataRoot);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _report("Could not remove " + _paths.DataRoot + ": " + exception.Message);
            complete = false;
        }

        if (_instance is null)
        {
            try
            {
                if (_autostart.Remove())
                {
                    _report("Removed the start-up entry.");
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                _report("Could not remove the start-up entry: " + exception.Message);
                complete = false;
            }
        }

        return complete ? ExitCodes.Success : ExitCodes.MaintenanceFailed;
    }

    private string? ReadConfiguredCacheRoot()
    {
        try
        {
            if (!File.Exists(_paths.SettingsFile))
            {
                return null;
            }

            using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(_paths.SettingsFile));
            if (FindCacheSection(document.RootElement) is { ValueKind: JsonValueKind.Object } cache
                && FindProperty(cache, "folder") is { ValueKind: JsonValueKind.String } folder
                && folder.GetString() is { } path
                && Path.IsPathFullyQualified(path))
            {
                string root = _paths.GetCacheRoot(path);
                return string.Equals(root, _paths.DefaultCacheRoot, StringComparison.OrdinalIgnoreCase) ? null : root;
            }
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            _report("The settings could not be read; a cache folder outside the data root is left: " + exception.Message);
        }

        return null;
    }

    /// <summary>The cache section of the settings document: at the top, or one level down when the store wraps the document.</summary>
    private static JsonElement? FindCacheSection(JsonElement root)
    {
        if (FindProperty(root, "cache") is { } cache)
        {
            return cache;
        }

        if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in root.EnumerateObject())
            {
                if (FindProperty(property.Value, "cache") is { } nested)
                {
                    return nested;
                }
            }
        }

        return null;
    }

    private static JsonElement? FindProperty(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return property.Value;
            }
        }

        return null;
    }

    private bool RemoveDriveCacheFolders(string cacheRoot)
    {
        if (!Directory.Exists(cacheRoot))
        {
            return true;
        }

        bool complete = true;
        foreach (string folder in Directory.EnumerateDirectories(cacheRoot))
        {
            if (Guid.TryParseExact(Path.GetFileName(folder), "D", out _))
            {
                complete &= RemoveFolder(folder);
            }
        }

        try
        {
            if (!Directory.EnumerateFileSystemEntries(cacheRoot).Any())
            {
                Directory.Delete(cacheRoot);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _report("Could not remove " + cacheRoot + ": " + exception.Message);
        }

        return complete;
    }

    private bool RemoveFolder(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return true;
        }

        try
        {
            Directory.Delete(folder, recursive: true);
            _report("Removed " + folder);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _report("Could not remove " + folder + ": " + exception.Message);
            return false;
        }
    }
}
