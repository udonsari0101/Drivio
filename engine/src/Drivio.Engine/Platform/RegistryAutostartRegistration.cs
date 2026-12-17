using Microsoft.Win32;
using System.Security;
using Drivio.Core.Hosting;
using Drivio.Core.Settings;
using Drivio.Engine.Settings;

namespace Drivio.Engine.Platform;

/// <summary>
/// The start-up entry in the registry of the current Windows user: the value
/// <see cref="AutostartContract.RunValueName"/> under <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c>,
/// whose command line starts the user interface hidden (<see cref="AutostartContract.BuildCommandLine"/>).
/// The "Startup apps" switch of Windows is read from the <c>StartupApproved\Run</c> list and never written.
/// </summary>
/// <remarks>Touches only the product's own value. Thread-safe.</remarks>
public sealed class RegistryAutostartRegistration : IAutostartRegistration
{
    /// <summary>The file name of the user-interface executable the entry starts.</summary>
    public const string AppExecutableName = "Drivio.App.exe";

    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string InstallationKeyPath = @"SOFTWARE\Drivio\Installation";
    private const string ApplicationPathValueName = "ApplicationPath";
    private const string AutostartSelectedValueName = "AutostartSelected";

    private readonly RegistryKey _root;
    private readonly string _runKeyPath;
    private readonly string _approvedKeyPath;
    private readonly string _valueName;
    private readonly Func<(string ApplicationPath, bool AutostartSelected)?> _readInstallation;
    private readonly Func<string, bool> _fileExists;
    private readonly ILogonTask? _logon;

    /// <summary>Creates the registration for a user-interface executable.</summary>
    /// <param name="appExecutablePath">The absolute path of the user-interface executable; must not be <see langword="null"/> or empty.</param>
    /// <exception cref="ArgumentException"><paramref name="appExecutablePath"/> is <see langword="null"/>, empty or not fully qualified.</exception>
    public RegistryAutostartRegistration(string appExecutablePath)
        : this(appExecutablePath, Registry.CurrentUser, RunKeyPath, ApprovedKeyPath, AutostartContract.RunValueName,
            ReadInstalledRegistration, File.Exists, new RegistryLogonTask(Registry.CurrentUser))
    {
    }

    /// <summary>Creates a registration against other keys (tests: a scratch key below the current user's hive).</summary>
    internal RegistryAutostartRegistration(
        string appExecutablePath, RegistryKey root, string runKeyPath, string approvedKeyPath, string valueName,
        Func<(string ApplicationPath, bool AutostartSelected)?>? readInstallation = null,
        Func<string, bool>? fileExists = null, ILogonTask? logon = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(appExecutablePath);
        if (!Path.IsPathFullyQualified(appExecutablePath))
        {
            throw new ArgumentException("The executable path must be fully qualified.", nameof(appExecutablePath));
        }

        ArgumentNullException.ThrowIfNull(root);
        ApplicationPath = appExecutablePath;
        _root = root;
        _runKeyPath = runKeyPath;
        _approvedKeyPath = approvedKeyPath;
        _valueName = valueName;
        _readInstallation = readInstallation ?? (() => null);
        _fileExists = fileExists ?? File.Exists;
        _logon = logon;
    }

    /// <summary>The user-interface executable the entry starts.</summary>
    public string ApplicationPath { get; }

    /// <summary>The command line the entry holds when it is written.</summary>
    public string CommandLine => AutostartContract.BuildCommandLine(ApplicationPath);

    /// <summary>True when this Windows user has chosen Task Scheduler instead of the normal Run entry.</summary>
    public bool UsesLogonTask => _logon?.RegisteredPath is not null;

    /// <summary>Changes only this installation's enabled startup entry, on explicit request in Settings.</summary>
    public void UseLogonTask(bool enabled)
    {
        if (_logon is null || InstalledDefault is null || GetState() != AutostartState.Enabled)
            throw new IOException("This installation has no enabled start-up entry.");
        if (enabled == UsesLogonTask)
            return;

        using RegistryKey run = _root.CreateSubKey(_runKeyPath, writable: true);
        if (enabled)
        {
            if (!string.Equals(run.GetValue(_valueName) as string, CommandLine, StringComparison.OrdinalIgnoreCase))
                throw new IOException("This installation does not own the start-up entry.");
            _logon.Register(ApplicationPath, null);
            try
            {
                run.DeleteValue(_valueName);
            }
            catch
            {
                _logon.Remove(ApplicationPath);
                throw;
            }
        }
        else
        {
            if (run.GetValue(_valueName) is not null || _logon.RegisteredPath is not { } path)
                throw new IOException("The start-up entry has changed.");
            run.SetValue(_valueName, CommandLine, RegistryValueKind.String);
            try
            {
                _logon.Remove(path);
            }
            catch
            {
                run.DeleteValue(_valueName, throwOnMissingValue: false);
                throw;
            }
        }
    }

    /// <summary>Removes only this installation's task during cleanup of an offline user profile.</summary>
    public static void RemoveProfileTask(RegistryKey hive, string sid, string applicationPath)
    {
        var task = new RegistryLogonTask(hive, sid);
        if (string.Equals(task.RegisteredPath, applicationPath, StringComparison.OrdinalIgnoreCase))
            task.Remove(applicationPath);
    }

    /// <inheritdoc />
    public bool IsSupported => GetValidInstallation() is not { } installed
        || SamePath(installed.ApplicationPath, ApplicationPath);

    /// <inheritdoc />
    public bool CanRemoveApproval
    {
        get
        {
            if (GetValidInstallation() is not { } installed)
            {
                return true;
            }

            if (!SamePath(installed.ApplicationPath, ApplicationPath))
            {
                return false;
            }

            using RegistryKey? run = _root.OpenSubKey(_runKeyPath, writable: false);
            object? existing = run?.GetValue(_valueName);
            return existing is null || existing is string command && IsProductCommand(command);
        }
    }

    /// <inheritdoc />
    public bool? InstalledDefault
    {
        get
        {
            (string path, bool selected)? installed = GetValidInstallation();
            return installed is { } owner && SamePath(owner.path, ApplicationPath) ? owner.selected : null;
        }
    }

    /// <inheritdoc />
    public bool NeedsRepair
    {
        get
        {
            if (GetValidInstallation() is not { } installed || !SamePath(installed.ApplicationPath, ApplicationPath)
                || GetState() != AutostartState.Enabled)
            {
                return false;
            }

            if (_logon?.RegisteredPath is { } path)
                return !SamePath(path, ApplicationPath);
            using RegistryKey? run = _root.OpenSubKey(_runKeyPath, writable: false);
            return IsOutdatedProductCommand(run?.GetValue(_valueName));
        }
    }

    /// <summary>Updates an existing Drivio startup command to this installation's executable.</summary>
    /// <remarks>An absent entry stays absent, and Windows' StartupApproved value is preserved.</remarks>
    public void RefreshInstalledCommand()
    {
        if (InstalledDefault is null)
        {
            return;
        }

        if (_logon?.RegisteredPath is { } path)
        {
            if (!SamePath(path, ApplicationPath) && _logon.Read(path) == AutostartState.Enabled)
                _logon.Register(ApplicationPath, path);
            return;
        }
        using RegistryKey? run = _root.OpenSubKey(_runKeyPath, writable: true);
        if (run is not null && IsOutdatedProductCommand(run.GetValue(_valueName)))
        {
            run.SetValue(_valueName, CommandLine, RegistryValueKind.String);
        }
    }

    /// <summary>The registration for the user interface that sits beside the running engine.</summary>
    /// <returns>A registration for <see cref="AppExecutableName"/> in <see cref="AppContext.BaseDirectory"/>.</returns>
    public static RegistryAutostartRegistration ForCurrentInstallation() =>
        new(Path.Combine(AppContext.BaseDirectory, AppExecutableName));

    /// <inheritdoc />
    public AutostartState GetState()
    {
        if (_logon?.RegisteredPath is { } path && IsSupported)
            return _logon.Read(path);
        using RegistryKey? run = _root.OpenSubKey(_runKeyPath, writable: false);
        if (run?.GetValue(_valueName) is not string command || string.IsNullOrWhiteSpace(command))
        {
            return AutostartState.NotRegistered;
        }

        using RegistryKey? approved = _root.OpenSubKey(_approvedKeyPath, writable: false);
        // The list holds 12 bytes per entry; an odd first byte means "switched off by the user".
        return approved?.GetValue(_valueName) is byte[] { Length: > 0 } flags && (flags[0] & 1) == 1
            ? AutostartState.DisabledInWindows
            : AutostartState.Enabled;
    }

    /// <inheritdoc />
    public void SetEnabled(bool enabled)
    {
        try
        {
            (string path, bool selected)? installed = GetValidInstallation();
            if (installed is { } owner && !SamePath(owner.path, ApplicationPath))
            {
                // A development or portable build must never take over the installed app's shared Run value.
                return;
            }

            if (_logon?.RegisteredPath is { } path && (installed is not null || SamePath(path, ApplicationPath)))
            {
                if (!enabled)
                    _logon.Remove(path);
                else if (installed is not null && _logon.Read(path) != AutostartState.DisabledInWindows)
                    _logon.Register(ApplicationPath, path);
                return;
            }

            if (enabled)
            {
                using RegistryKey run = _root.CreateSubKey(_runKeyPath, writable: true);
                object? existing = run.GetValue(_valueName);
                if (installed is not null && existing is not null && (existing is not string command || !IsProductCommand(command)))
                {
                    return;
                }

                if (!string.Equals(existing as string, CommandLine, StringComparison.Ordinal))
                {
                    run.SetValue(_valueName, CommandLine, RegistryValueKind.String);
                }
            }
            else
            {
                using RegistryKey? run = _root.OpenSubKey(_runKeyPath, writable: true);
                if (installed is not null && run?.GetValue(_valueName) is { } existing
                    && (existing is not string command || !IsProductCommand(command)))
                {
                    return;
                }

                run?.DeleteValue(_valueName, throwOnMissingValue: false);
            }
        }
        catch (System.Security.SecurityException exception)
        {
            throw new UnauthorizedAccessException("The start-up entry may not be changed.", exception);
        }
    }

    private (string ApplicationPath, bool AutostartSelected)? GetValidInstallation()
    {
        try
        {
            (string ApplicationPath, bool AutostartSelected)? installed = _readInstallation();
            return installed is { } candidate
                && Path.IsPathFullyQualified(candidate.ApplicationPath)
                && string.Equals(Path.GetFileName(candidate.ApplicationPath), AppExecutableName, StringComparison.OrdinalIgnoreCase)
                && _fileExists(candidate.ApplicationPath)
                    ? candidate : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            return null;
        }
    }

    private static (string ApplicationPath, bool AutostartSelected)? ReadInstalledRegistration()
    {
        // The package and installed executables use the same architecture-specific registry view.
        using RegistryKey? installation = Registry.LocalMachine.OpenSubKey(InstallationKeyPath);
        return installation?.GetValue(ApplicationPathValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames)
            is string path ? (path, installation.GetValue(AutostartSelectedValueName) is 1) : null;
    }

    private static bool SamePath(string left, string right) =>
        string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);

    private bool IsOutdatedProductCommand(object? value) => value is string command
        && !string.Equals(command, CommandLine, StringComparison.Ordinal)
        && IsProductCommand(command);

    private static bool IsProductCommand(string command)
    {
        const string suffix = " --background";
        if (!command.EndsWith(suffix, StringComparison.Ordinal))
        {
            return false;
        }

        string text = command[..^suffix.Length];
        string path = text.Length >= 2 && text[0] == '"' && text[^1] == '"' ? text[1..^1] : text;
        return Path.IsPathFullyQualified(path)
            && string.Equals(Path.GetFileName(path), AppExecutableName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(command, AutostartContract.BuildCommandLine(path), StringComparison.Ordinal);
    }
}
