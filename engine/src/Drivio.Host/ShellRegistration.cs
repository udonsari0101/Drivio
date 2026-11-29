using System.Globalization;
using Drivio.Core.Hosting;
using Drivio.Shell;

namespace Drivio.Host;

/// <summary>Registers and unregisters the File Explorer extension for the current Windows user; a seam so that tests never touch the real registration.</summary>
internal interface IShellRegistration
{
    /// <summary>The full path of the native extension the commands use.</summary>
    string DllPath { get; }

    /// <summary>Tells whether the extension exists at <see cref="DllPath"/>.</summary>
    /// <returns>True when the file exists.</returns>
    bool Exists();

    /// <summary>Calls the extension's own registration export.</summary>
    /// <returns>Its HRESULT: 0 on success.</returns>
    int Register();

    /// <summary>Calls the extension's own unregistration export.</summary>
    /// <returns>Its HRESULT: 0 on success.</returns>
    int Unregister();
}

/// <summary>The real registration: <see cref="ShellExtensionInstaller"/> with the extension installed in the folder <c>shell</c> next to the executables.</summary>
internal sealed class ShellExtensionRegistration : IShellRegistration
{
    /// <summary>Creates the registration of the extension next to this executable.</summary>
    public ShellExtensionRegistration()
        : this(ShellExtensionInstaller.DefaultDllPath(AppContext.BaseDirectory))
    {
    }

    /// <summary>Creates the registration of an extension at a path.</summary>
    /// <param name="dllPath">The full path of the native DLL.</param>
    public ShellExtensionRegistration(string dllPath)
    {
        DllPath = dllPath;
    }

    /// <inheritdoc />
    public string DllPath { get; }

    /// <inheritdoc />
    public bool Exists() => File.Exists(DllPath);

    /// <inheritdoc />
    public int Register() => ShellExtensionInstaller.Register(DllPath);

    /// <inheritdoc />
    public int Unregister() => ShellExtensionInstaller.Unregister(DllPath);
}

/// <summary>
/// The commands <c>--register-shell</c> and <c>--unregister-shell</c>: write or remove the current Windows
/// user's registration of the File Explorer extension through the extension's own exports (per user; no
/// elevation), and say what happened on the caller's console. <c>--unregister-shell</c> is what the installer
/// runs for the installing user at uninstall, so it also removes that user's "start with Windows" entry
/// (SET-001) - also when the extension is missing or refuses.
/// </summary>
internal static class ShellRegistrationCommand
{
    /// <summary>Runs <c>--register-shell</c>.</summary>
    /// <param name="registration">The registration to use.</param>
    /// <param name="console">Where the outcome is written.</param>
    /// <param name="verbose">True to write the path of the extension as well.</param>
    /// <returns><see cref="ExitCodes.Success"/>, or <see cref="ExitCodes.MaintenanceFailed"/> when the extension is missing, is not the extension, or refused.</returns>
    public static int Register(IShellRegistration registration, HostConsole console, bool verbose) =>
        Register(registration, new UnavailableSparsePackageRegistration(), console, verbose);

    /// <summary>Registers the classic menu, then the optional Windows 11 command package.</summary>
    public static int Register(IShellRegistration registration, ISparsePackageRegistration sparse, HostConsole console, bool verbose)
    {
        int classic = RunExtension(register: true, registration, console, verbose);
        if (classic != ExitCodes.Success)
        {
            return classic;
        }

        SparsePackageResult modern = sparse.Register();
        if (modern.Outcome == SparsePackageOutcome.Success)
        {
            console.WriteLine(console.Text(HostConsole.Keys.ShellModernRegistered, "The Windows 11 File Explorer command is registered for this Windows user."));
        }
        else if (modern.Outcome == SparsePackageOutcome.Failed)
        {
            console.WriteLine(console.Text(HostConsole.Keys.ShellModernFallback,
                "The Windows 11 File Explorer command could not be enabled ({0}); the classic menu remains available.",
                FormatError(modern.ErrorCode)));
        }

        return ExitCodes.Success;
    }

    /// <summary>
    /// Runs <c>--unregister-shell</c>: removes the extension's registration, then the start-up entry, and writes
    /// both outcomes. Running it again when nothing is left succeeds.
    /// </summary>
    /// <param name="registration">The registration to use.</param>
    /// <param name="autostart">The start-up entry of the current user.</param>
    /// <param name="console">Where the outcomes are written.</param>
    /// <param name="verbose">True to write the path of the extension as well.</param>
    /// <returns>
    /// <see cref="ExitCodes.Success"/> when both parts succeeded (also when there was nothing to remove);
    /// <see cref="ExitCodes.MaintenanceFailed"/> when the extension is missing, is not the extension or refused,
    /// or when the start-up entry could not be removed.
    /// </returns>
    public static int Unregister(IShellRegistration registration, IAutostartEntry autostart, HostConsole console, bool verbose)
        => Unregister(registration, new UnavailableSparsePackageRegistration(), autostart, console, verbose);

    /// <summary>Removes the optional package, the classic menu and the current user's start-up entry.</summary>
    public static int Unregister(IShellRegistration registration, ISparsePackageRegistration sparse, IAutostartEntry autostart, HostConsole console, bool verbose)
    {
        ArgumentNullException.ThrowIfNull(autostart);
        SparsePackageResult modern = sparse.Unregister();
        if (modern.Outcome == SparsePackageOutcome.Success)
        {
            console.WriteLine(console.Text(HostConsole.Keys.ShellModernUnregistered, "The Windows 11 File Explorer command was removed for this Windows user."));
        }
        else if (modern.Outcome == SparsePackageOutcome.Failed)
        {
            console.WriteLine(console.Text(HostConsole.Keys.ShellModernUnregisterFailed,
                "The Windows 11 File Explorer command could not be removed ({0}).",
                FormatError(modern.ErrorCode)));
        }

        int extension = RunExtension(register: false, registration, console, verbose);
        int entry = RemoveAutostart(autostart, console);
        return modern.Outcome != SparsePackageOutcome.Failed && extension == ExitCodes.Success && entry == ExitCodes.Success
            ? ExitCodes.Success : ExitCodes.MaintenanceFailed;
    }

    private static int RemoveAutostart(IAutostartEntry autostart, HostConsole console)
    {
        bool removed;
        try
        {
            removed = autostart.Remove();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            console.WriteLine(console.Text(HostConsole.Keys.AutostartFailed, "The start-up entry of this Windows user could not be removed: {0}", exception.Message));
            return ExitCodes.MaintenanceFailed;
        }

        console.WriteLine(removed
            ? console.Text(HostConsole.Keys.AutostartRemoved, "The start-up entry of this Windows user was removed.")
            : console.Text(HostConsole.Keys.AutostartNone, "This Windows user has no start-up entry to remove."));
        return ExitCodes.Success;
    }

    private static int RunExtension(bool register, IShellRegistration registration, HostConsole console, bool verbose)
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentNullException.ThrowIfNull(console);
        if (verbose)
        {
            console.WriteLine(console.Text(HostConsole.Keys.ShellExtensionPath, "File Explorer extension: {0}", registration.DllPath));
        }

        if (!registration.Exists())
        {
            console.WriteLine(console.Text(
                HostConsole.Keys.ShellMissing,
                "The File Explorer extension is not installed: {0} was not found.",
                registration.DllPath));
            return ExitCodes.MaintenanceFailed;
        }

        int result;
        try
        {
            result = register ? registration.Register() : registration.Unregister();
        }
        catch (Exception exception) when (exception is FileNotFoundException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            console.WriteLine(console.Text(
                HostConsole.Keys.ShellNotAnExtension,
                "The file {0} is not the File Explorer extension of this product.",
                registration.DllPath));
            return ExitCodes.MaintenanceFailed;
        }

        if (result != 0)
        {
            string code = FormatError(result);
            console.WriteLine(register
                ? console.Text(HostConsole.Keys.ShellRegisterFailed, "The File Explorer integration could not be registered (error {0}).", code)
                : console.Text(HostConsole.Keys.ShellUnregisterFailed, "The registration of the File Explorer integration could not be removed (error {0}).", code));
            return ExitCodes.MaintenanceFailed;
        }

        console.WriteLine(register
            ? console.Text(HostConsole.Keys.ShellRegistered, "The File Explorer integration is registered for this Windows user.")
            : console.Text(HostConsole.Keys.ShellUnregistered, "The registration of the File Explorer integration was removed for this Windows user."));
        return ExitCodes.Success;
    }

    private static string FormatError(int result) => "0x" + result.ToString("X8", CultureInfo.InvariantCulture);
}
