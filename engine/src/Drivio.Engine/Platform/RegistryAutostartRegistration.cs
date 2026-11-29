using Microsoft.Win32;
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

    /// <summary>Creates the registration for a user-interface executable.</summary>
    /// <param name="appExecutablePath">The absolute path of the user-interface executable; must not be <see langword="null"/> or empty.</param>
    /// <exception cref="ArgumentException"><paramref name="appExecutablePath"/> is <see langword="null"/>, empty or not fully qualified.</exception>
    public RegistryAutostartRegistration(string appExecutablePath)
        : this(appExecutablePath, Registry.CurrentUser, RunKeyPath, ApprovedKeyPath, AutostartContract.RunValueName)
    {
    }

    /// <summary>Creates a registration against other keys (tests: a scratch key below the current user's hive).</summary>
    internal RegistryAutostartRegistration(
        string appExecutablePath, RegistryKey root, string runKeyPath, string approvedKeyPath, string valueName)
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
    }

    /// <summary>The user-interface executable the entry starts.</summary>
    public string ApplicationPath { get; }

    /// <summary>The command line the entry holds when it is written.</summary>
    public string CommandLine => AutostartContract.BuildCommandLine(ApplicationPath);

    /// <inheritdoc />
    public bool? InstalledDefault
    {
        get
        {
            // The package and the installed executables use the same architecture-specific registry view.
            using RegistryKey? installation = Registry.LocalMachine.OpenSubKey(InstallationKeyPath);
            if (installation?.GetValue(ApplicationPathValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames)
                is not string installedPath || !string.Equals(installedPath, ApplicationPath, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return installation.GetValue(AutostartSelectedValueName) is 1;
        }
    }

    /// <summary>The registration for the user interface that sits beside the running engine.</summary>
    /// <returns>A registration for <see cref="AppExecutableName"/> in <see cref="AppContext.BaseDirectory"/>.</returns>
    public static RegistryAutostartRegistration ForCurrentInstallation() =>
        new(Path.Combine(AppContext.BaseDirectory, AppExecutableName));

    /// <inheritdoc />
    public AutostartState GetState()
    {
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
            if (enabled)
            {
                using RegistryKey run = _root.CreateSubKey(_runKeyPath, writable: true);
                if (!string.Equals(run.GetValue(_valueName) as string, CommandLine, StringComparison.Ordinal))
                {
                    run.SetValue(_valueName, CommandLine, RegistryValueKind.String);
                }
            }
            else
            {
                using RegistryKey? run = _root.OpenSubKey(_runKeyPath, writable: true);
                run?.DeleteValue(_valueName, throwOnMissingValue: false);
            }
        }
        catch (System.Security.SecurityException exception)
        {
            throw new UnauthorizedAccessException("The start-up entry may not be changed.", exception);
        }
    }
}
