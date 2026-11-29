using Drivio.Core.Hosting;
using Drivio.Ipc.Transport;

namespace Drivio.Host;

/// <summary>Entry point of the background engine process.</summary>
internal static class Program
{
    private static int Main(string[] args) => HostProgram.Run(args, new HostConsole(), Environment.GetEnvironmentVariable(HostEngineFactories.TestBootstrapVariable));
}

/// <summary>Reads the command line and runs what it asks for.</summary>
internal static class HostProgram
{
    /// <summary>Runs the engine executable.</summary>
    /// <param name="arguments">The arguments without the executable's own path.</param>
    /// <param name="console">Where help, version, errors and verbose output go.</param>
    /// <param name="bootstrap">The value of <see cref="HostEngineFactories.TestBootstrapVariable"/>; <see langword="null"/> when unset.</param>
    /// <returns>
    /// <see cref="ExitCodes.InvalidCommandLine"/> for a command line with errors; <see cref="ExitCodes.Success"/>
    /// for <c>--help</c>, <c>--version</c> and a run that ended cleanly; <see cref="ExitCodes.AlreadyRunning"/>
    /// when an engine of the same user, session and instance runs; <see cref="ExitCodes.EngineUnavailable"/>
    /// when the engine or its pipe could not be created; <see cref="ExitCodes.MaintenanceFailed"/> for a
    /// maintenance command that could not be completed; <see cref="ExitCodes.Crashed"/> after an unhandled error.
    /// </returns>
    public static int Run(IReadOnlyList<string> arguments, HostConsole console, string? bootstrap) =>
        Run(arguments, console, bootstrap, new ShellExtensionRegistration(), new SparsePackageRegistration(), new RegistryAutostartEntry());

    /// <summary>Runs the engine executable with another registration of the File Explorer extension (tests).</summary>
    /// <param name="arguments">The arguments without the executable's own path.</param>
    /// <param name="console">Where help, version, errors and verbose output go.</param>
    /// <param name="bootstrap">The value of <see cref="HostEngineFactories.TestBootstrapVariable"/>; <see langword="null"/> when unset.</param>
    /// <param name="shell">What <c>--register-shell</c> and <c>--unregister-shell</c> use.</param>
    /// <param name="autostart">The start-up entry <c>--unregister-shell</c> and <c>--uninstall-cleanup</c> remove.</param>
    /// <returns>As <see cref="Run(IReadOnlyList{string}, HostConsole, string?)"/>.</returns>
    internal static int Run(IReadOnlyList<string> arguments, HostConsole console, string? bootstrap, IShellRegistration shell, IAutostartEntry autostart)
        => Run(arguments, console, bootstrap, shell, new UnavailableSparsePackageRegistration(), autostart);

    /// <summary>Runs the maintenance commands with fakeable classic and sparse package registrations.</summary>
    internal static int Run(IReadOnlyList<string> arguments, HostConsole console, string? bootstrap, IShellRegistration shell, ISparsePackageRegistration sparse, IAutostartEntry autostart)
    {
        ArgumentNullException.ThrowIfNull(shell);
        ArgumentNullException.ThrowIfNull(sparse);
        ArgumentNullException.ThrowIfNull(autostart);

        bool portable = AppPathLayout.IsPortableMode(Environment.GetEnvironmentVariable(AppPathLayout.PortableModeEnvironmentVariable));
        if (arguments is [InstalledAutostartCommand.Switch or InstalledAutostartCommand.RefreshSwitch])
        {
            return portable ? ExitCodes.InvalidCommandLine
                : InstalledAutostartCommand.Run(console, refresh: arguments[0] == InstalledAutostartCommand.RefreshSwitch);
        }

        HostCommandLine commandLine = CommandLineParser.ParseHost(arguments);
        if (!commandLine.IsValid)
        {
            console.WriteErrors(commandLine.Errors);
            return ExitCodes.InvalidCommandLine;
        }

        if (commandLine.ShowHelp)
        {
            console.WriteHelp();
            return ExitCodes.Success;
        }

        if (commandLine.ShowVersion)
        {
            console.WriteVersion();
            return ExitCodes.Success;
        }

        if (portable)
        {
            if (commandLine.Command != HostCommandKind.Run)
            {
                console.WriteLine("Installed Windows integration commands are unavailable in portable mode.");
                return ExitCodes.InvalidCommandLine;
            }

            commandLine = commandLine with
            {
                Common = PortableStartup.Resolve(commandLine.Common,
                    Environment.GetEnvironmentVariable(AppPathLayout.DataRootEnvironmentVariable), AppContext.BaseDirectory),
            };
        }

        IAppPaths paths = ResolvePaths(commandLine.Common);
        switch (commandLine.Command)
        {
            case HostCommandKind.UninstallCleanup:
                // The MSI runs the separate --all-users opt-in only with DRIVIO_PURGE_USER_DATA=1.
                if (commandLine.CleanupAllUsers)
                {
                    var otherUsers = new WindowsOtherUserCleanupPlatform();
                    return new OtherUserUninstallCleanup(otherUsers, AppContext.BaseDirectory,
                        commandLine.Verbose ? console.WriteLine : static _ => { }).Run();
                }

                return new UninstallCleanup(
                    paths,
                    IpcPipeSecurity.GetCurrentUserSid().Value,
                    commandLine.Common.Instance,
                    autostart,
                    commandLine.Verbose ? console.WriteLine : static _ => { }).Run();

            case HostCommandKind.RegisterShellIntegration:
                return ShellRegistrationCommand.Register(shell, sparse, console, commandLine.Verbose);

            case HostCommandKind.UnregisterShellIntegration:
                return ShellRegistrationCommand.Unregister(shell, sparse, autostart, console, commandLine.Verbose);
        }

        (HostEngineFactory factory, string? description) = HostEngineFactories.Select(commandLine, bootstrap);
        return HostRunner.RunAsync(new HostRunOptions
        {
            CommandLine = commandLine,
            Paths = paths,
            IsPortable = portable,
            EngineFactory = factory,
            Bootstrap = description,
        }).GetAwaiter().GetResult();
    }

    /// <summary>The paths of the run: the data root given with <c>--data-root</c>, or the one of <see cref="AppPathLayout.DataRootEnvironmentVariable"/>, or the user's default.</summary>
    /// <param name="common">The start options.</param>
    /// <returns>The paths.</returns>
    internal static IAppPaths ResolvePaths(CommonStartOptions common)
    {
        string localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (!Path.IsPathFullyQualified(documents))
        {
            documents = localData;
        }

        string? overrideRoot = common.DataRoot;
        if (overrideRoot is null
            && Environment.GetEnvironmentVariable(AppPathLayout.DataRootEnvironmentVariable) is { } fromEnvironment
            && Path.IsPathFullyQualified(fromEnvironment))
        {
            overrideRoot = fromEnvironment;
        }

        return AppPaths.ForUser(localData, documents, overrideRoot);
    }
}
