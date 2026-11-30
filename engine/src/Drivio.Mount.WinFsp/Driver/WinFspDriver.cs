using System.Diagnostics;
using System.Runtime.InteropServices;
using Fsp;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using Drivio.Core.FileSystem;

namespace Drivio.Mount.WinFsp.Driver;

/// <summary>What the mounter needs to know about the installed file-system driver.</summary>
internal interface IDriverProbe
{
    /// <summary>Finds out the driver's state now. Changes nothing on the system.</summary>
    /// <returns>The state; never <see langword="null"/>.</returns>
    DriverStatus Probe();
}

/// <summary>
/// Detects the WinFsp driver: installation folder, native library, version, and whether its devices can be
/// opened. The managed binding is touched only after the native library was found, so that a missing
/// driver does not poison the binding's type initialiser for the life of the process.
/// </summary>
internal sealed class WinFspDriver : IDriverProbe
{
    /// <summary>The oldest driver version this product works with.</summary>
    public static readonly Version MinimumVersion = new(2, 2);

    private const string RegistryPath = @"SOFTWARE\WinFsp";
    private const int StatusObjectNameNotFound = unchecked((int)0xC0000034);
    private const int StatusNoSuchDevice = unchecked((int)0xC000000E);
    private const int StatusObjectPathNotFound = unchecked((int)0xC000003A);

    private readonly ILogger _logger;

    /// <summary>Creates the probe.</summary>
    /// <param name="logger">The logger.</param>
    public WinFspDriver(ILogger logger)
    {
        _logger = logger;
    }

    /// <inheritdoc/>
    public DriverStatus Probe()
    {
        string? installDirectory = ReadInstallDirectory();
        if (installDirectory is null)
            return Status(DriverState.NotInstalled, null, null, "The driver's installation key was not found.");

        string library = Path.Combine(installDirectory, "bin", NativeLibraryName());
        if (!File.Exists(library))
            return Status(DriverState.Unusable, null, installDirectory, "The driver's native library is missing.");

        Version? version = ReadVersion(library);
        if (version is null)
            return Status(DriverState.Unusable, null, installDirectory, "The driver's version could not be read.");
        if (version < MinimumVersion)
            return Status(DriverState.VersionUnsupported, version, installDirectory, $"Version {version} is older than {MinimumVersion}.");

        try
        {
            Version api = FileSystemHost.Version();
            if (api < MinimumVersion)
                return Status(DriverState.VersionUnsupported, version, installDirectory, $"The driver's interface version {api} is too old.");
        }
        catch (Exception ex) when (ex is TypeInitializationException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or InvalidOperationException)
        {
            Log.DriverLibraryUnusable(_logger, ex);
            return Status(DriverState.Unusable, version, installDirectory, "The driver's library could not be loaded: " + ex.GetBaseException().Message);
        }

        int preflight = PreflightDevices();
        if (preflight >= 0)
            return Status(DriverState.Ready, version, installDirectory, null);

        if (preflight is StatusObjectNameNotFound or StatusNoSuchDevice or StatusObjectPathNotFound && IsRestartPending())
            return Status(DriverState.RebootRequired, version, installDirectory, $"The driver's devices are not available (0x{preflight:X8}) and Windows has a restart pending.");

        return Status(DriverState.Unusable, version, installDirectory, $"The driver's devices could not be opened (0x{preflight:X8}).");
    }

    /// <summary>
    /// Asks the driver whether both of its devices can be used, with a mount point that does not exist (a
    /// preflight never creates anything).
    /// </summary>
    /// <returns>The first failing NTSTATUS, or 0.</returns>
    private static int PreflightDevices()
    {
        string probe = Path.Combine(Path.GetTempPath(), "drivio-preflight-" + Guid.NewGuid().ToString("N"));
        using var disk = new FileSystemHost(new FileSystemBase());
        int result = disk.Preflight(probe);
        if (result < 0)
            return result;

        using var network = new FileSystemHost(new FileSystemBase()) { Prefix = @"\drivio-preflight\probe" };
        return network.Preflight(probe);
    }

    private static string NativeLibraryName() => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.Arm64 => "winfsp-a64.dll",
        Architecture.X86 => "winfsp-x86.dll",
        _ => "winfsp-x64.dll",
    };

    private static string? ReadInstallDirectory()
    {
        foreach (RegistryView view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
        {
            using RegistryKey hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using RegistryKey? key = hive.OpenSubKey(RegistryPath);
            if (key?.GetValue("InstallDir") is string directory && !string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
                return directory;
        }

        return null;
    }

    private static Version? ReadVersion(string library)
    {
        FileVersionInfo info = FileVersionInfo.GetVersionInfo(library);
        if (info.FileMajorPart == 0 && info.FileMinorPart == 0)
            return null;
        return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
    }

    private static bool IsRestartPending()
    {
        using RegistryKey? session = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager");
        if (session?.GetValue("PendingFileRenameOperations") is string[] operations)
        {
            foreach (string operation in operations)
            {
                if (operation.Contains("winfsp", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        using RegistryKey? reboot = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending");
        return reboot is not null;
    }

    private static DriverStatus Status(DriverState state, Version? version, string? directory, string? detail) => new()
    {
        State = state,
        InstalledVersion = version,
        MinimumVersion = MinimumVersion,
        InstallDirectory = directory,
        Detail = detail,
    };
}
