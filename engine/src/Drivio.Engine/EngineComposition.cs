using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Hosting;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Engine.Platform;
using Drivio.Engine.Runtime;
using Drivio.Engine.Security;
#if WINDOWS
using Drivio.Engine.ServiceBridge;
#endif
using Drivio.Engine.Settings;
using Drivio.Engine.Stores;
using Drivio.Engine.Transfer;

namespace Drivio.Engine;

/// <summary>
/// What <see cref="EngineComposition.CreateAsync"/> needs to build an engine. Members left <c>null</c> mean
/// "use the default implementation of this build".
/// </summary>
public sealed record EngineCompositionOptions
{
    /// <summary>The per-user path layout: configuration, secrets, cache, logs.</summary>
    public required IAppPaths Paths { get; init; }

    /// <summary>The logger factory every part of the engine logs through.</summary>
    public required ILoggerFactory LoggerFactory { get; init; }

    /// <summary>The clock of the engine (time-outs, back-off, lifetimes). <see cref="TimeProvider.System"/> by default.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>
    /// <c>true</c> when the engine runs inside the user-interface process (development mode); <c>false</c>
    /// when it runs in the per-user background process. Only the background engine watches the end of the
    /// Windows session itself; the user interface reports it through a shutdown request.
    /// </summary>
    public bool InProcess { get; init; }

    /// <summary>The provider registry; <c>null</c> for the registry of every provider package of this build.</summary>
    public IProviderRegistry? Providers { get; init; }

    /// <summary>
    /// The source of the administrator machine policy; <c>null</c> for the default
    /// (<c>%ProgramData%\Drivio\policy.json</c>). Tests pass a fake source.
    /// </summary>
    public Drivio.Core.Policy.IMachinePolicySource? MachinePolicySource { get; init; }

    /// <summary>The platform mounter. Windows uses its default WinFsp mounter when none is supplied.</summary>
    public IVolumeMounter? Mounter { get; init; }

    /// <summary>Release a supplied mounter when the engine shuts down.</summary>
    public bool OwnMounter { get; init; }

    /// <summary>The factory of the drives' virtual file systems; <c>null</c> for the virtual file system of this build.</summary>
    public IVirtualVolumeFactory? VolumeFactory { get; init; }

    /// <summary>
    /// <c>true</c> to start without connecting the drives marked "connect at program start" (the background
    /// process's <c>--no-autoconnect</c>). Drives are still connected when a client asks; the upload journals
    /// of drives that connect later are replayed then.
    /// </summary>
    public bool NoAutoConnect { get; init; }

    /// <summary>Named and portable sessions do not own the installed user's startup registration.</summary>
    public bool IsolatedStartup { get; init; }

    /// <summary>
    /// The content source of the drives' marker files of the file-manager integration; <c>null</c> for none.
    /// When set, every volume the engine creates is given this source (unless its request already carries
    /// one) and its own switch of the integration is turned on, so that whether a folder shows the marker is
    /// decided by the source at every open - the hook of the Explorer integration
    /// (<c>Drivio.Shell.ShellIntegration</c>) passes its source here instead of wrapping
    /// <see cref="VolumeFactory"/>.
    /// </summary>
    public IShellMarkerSource? ShellMarkerSource { get; init; }

    /// <summary>
    /// <c>true</c> (the default) to let a background engine attach to the optional machine-wide service, so
    /// that the user's public drives are run by it. Ignored for an engine that runs inside the user-interface
    /// process (<see cref="InProcess"/>), which never attaches. Tests of the background engine turn it off.
    /// </summary>
    public bool AttachToMachineService { get; init; } = true;
}

/// <summary>
/// The composition root of the engine: builds a ready-to-attach <see cref="IDrivioEngine"/> from its parts.
/// </summary>
public static partial class EngineComposition
{
    /// <summary>
    /// Builds the engine, starts its start checks and returns it. The engine serves calls from the moment it
    /// is returned; its start stages continue in the background and are reported through its lifetime
    /// service (<see cref="IEngineLifetime.WaitUntilStartedAsync"/>).
    /// </summary>
    /// <param name="options">The parts and the paths of the engine.</param>
    /// <param name="cancellationToken">Cancels the composition.</param>
    /// <returns>The engine (a <see cref="DrivioEngine"/>). The caller owns it and disposes it.</returns>
    public static ValueTask<IDrivioEngine> CreateAsync(EngineCompositionOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Paths);
        ArgumentNullException.ThrowIfNull(options.LoggerFactory);
        cancellationToken.ThrowIfCancellationRequested();

        ILoggerFactory loggers = options.LoggerFactory;
        TimeProvider time = options.TimeProvider ?? TimeProvider.System;
        IAppPaths paths = options.Paths;
        var owned = new List<object>();

#if !WINDOWS
        if (OperatingSystem.IsWindows() || (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()))
        {
            throw new PlatformNotSupportedException("The portable engine targets Linux and macOS.");
        }

        ArgumentNullException.ThrowIfNull(options.Mounter);
        owned.Add(PosixDataRootLease.Open(paths.DataRoot));
#endif
        IVolumeMounter mounter = options.Mounter ?? CreateDefaultMounter(loggers, paths);
        if (options.Mounter is null || options.OwnMounter)
        {
            owned.Add(mounter);
        }
        IVirtualVolumeFactory volumes = options.VolumeFactory ?? CreateDefaultVolumeFactory(loggers, time);
        if (options.ShellMarkerSource is { } markers)
        {
            volumes = new MarkerVolumeFactory(volumes, markers);
        }

        IProviderRegistry providers = options.Providers ?? CreateDefaultProviders();
        JsonDriveStore driveStore = Own(owned, new JsonDriveStore(paths, loggers));
        JsonSettingsStore settingsStore = Own(owned, new JsonSettingsStore(paths, loggers));
        var secrets = new DpapiSecretStore(paths, loggers);

        var parts = new EngineParts
        {
            LoggerFactory = loggers,
            Time = time,
            Paths = paths,
            Providers = providers,
            MachinePolicySource = options.MachinePolicySource
#if WINDOWS
                ?? new ProgramDataMachinePolicySource(loggers.CreateLogger<ProgramDataMachinePolicySource>()),
#else
                ?? PosixMachinePolicy.Create(loggers.CreateLogger<ProgramDataMachinePolicySource>()),
#endif
            Mounter = mounter,
            VolumeFactory = volumes,
            DriveStore = driveStore,
            Secrets = secrets,
            Network = Own(owned, new NetworkMonitor(loggers.CreateLogger<NetworkMonitor>())),
#if WINDOWS
            Power = Own(owned, new PowerEventSource(loggers.CreateLogger<PowerEventSource>())),
            FileManager = new FileManagerLauncher(loggers.CreateLogger<FileManagerLauncher>()),
            Processes = new ProcessResolver(),
            Environment = new ProcessEnvironment(),
            ShellExtensionRegistered = ShellExtensionRegistration.IsRegisteredForCurrentUser,
#else
            FileManager = new PosixFileManagerLauncher(loggers.CreateLogger<PosixFileManagerLauncher>()),
            Processes = new PosixProcessResolver(),
            Environment = new PosixProcessEnvironment(),
#endif
            InProcess = options.InProcess,
            NoAutoConnect = options.NoAutoConnect,
            ProductVersion = ProductVersion.Current,
            OwnedParts = owned,
        };

        var core = new EngineCore(parts);
        try
        {
            var settings = new SettingsService(settingsStore, secrets, paths, loggers, new SettingsServiceOptions
            {
                TimeProvider = time,
                SideEffects = core.Drives,
                Autostart = options.IsolatedStartup ? new AutostartUnavailable() : null,
                Notices = core.Notices,
                MachinePolicySource = parts.MachinePolicySource,
                LanguageFiles = new LocalizationLanguageFileLoader(),
            });
#if WINDOWS
            IIdleTimeSource idle = new Win32IdleTimeSource();
#else
            IIdleTimeSource idle = new PosixIdleTimeSource();
#endif
            var appLock = new AppLockService(secrets, settings, idle, loggers, new AppLockServiceOptions
            {
                TimeProvider = time,
                Drives = core.Drives,
                Notices = core.Notices,
            });
            var transfer = new ConfigTransferService(core.Drives, settings, secrets, appLock, loggers, new ConfigTransferOptions
            {
                TimeProvider = time,
                Notices = core.Notices,
            });

#if WINDOWS
            Action<DrivioEngine>? wireService = !options.InProcess && options.AttachToMachineService
                ? created => AttachToMachineService(created, core, secrets, loggers, owned)
                : null;
#else
            Action<DrivioEngine>? wireService = null;
#endif
            DrivioEngine engine = core.Complete(new EngineServices
            {
                Settings = settings,
                Lock = appLock,
                Transfer = transfer,
                LoadSettings = async token =>
                {
                    SettingsStoreLoadResult loaded = await settings.InitializeAsync(token).ConfigureAwait(false);
                    if (loaded.Error is { Kind: StoreErrorKind.SchemaTooNew } tooNew)
                    {
                        return EngineError.FromStore(tooNew);
                    }

                    if (loaded.Error is not null && loaded.Source is StoreLoadSource.Backup or StoreLoadSource.Empty)
                    {
                        core.Notices.Raise(EngineNoticeKind.ConfigurationRecovered, arguments: new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["document"] = "settings",
                        });
                    }

                    return null;
                },
                OpenLock = async token => await appLock.InitializeAsync(token).ConfigureAwait(false),
                DeferConnections = appLock.TryDeferConnectionsAsync,
                SettingsSideEffectsWired = true,
                SetDisplayLanguage = settings.SetDisplayLanguageAsync,
                Owned = [appLock, settings],
            }, wireService);

#if WINDOWS
            if (!options.InProcess)
            {
                owned.Add(new SessionEndWatcher(
                    core.Drives.HasPendingUploads,
                    allowance => engine.Lifetime.ShutdownAsync(
                        new ShutdownRequest { Reason = ShutdownReason.SessionEnding, FlushTimeout = allowance, Force = true },
                        null,
                        CancellationToken.None).AsTask(),
                    () => core.Context.Texts.Get(EngineStringKeys.Lifetime.ShutdownBlockReason, "Drivio is saving changes to your drives."),
                    parts.Tuning.ShutdownFlushAllowance,
                    loggers.CreateLogger<SessionEndWatcher>()));
            }
#endif

            return ValueTask.FromResult<IDrivioEngine>(engine);
        }
        catch
        {
            core.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
    }

    /// <summary>
    /// Joins a background engine to the optional machine-wide service (CR-131): the service's presence and the
    /// public mount kinds it can make enter the machine facts, public drives are registered with it and run by
    /// it while it answers, and its notices and interactions for the user's public drives reach the engine's
    /// clients. Nothing changes while no service is installed; the attachment keeps looking for one.
    /// </summary>
#if WINDOWS
    private static void AttachToMachineService(DrivioEngine engine, EngineCore core, ISecretStore secrets, ILoggerFactory loggers, List<object> owned)
    {
        ILogger logger = loggers.CreateLogger("Drivio.Engine.ServiceBridge");
        ServiceBridgeAttachment attachment = ServiceBridgeAttachment.Attach(engine, new MachineServiceBridge(null, loggers), loggers, new ServiceBridgeAttachmentOptions
        {
            ApplicationSecrets = () => ReadHandedOverSecrets(secrets, logger),
            PresentationJournalDirectory = core.Context.Paths.RuntimeDirectory,
        });

        core.Context.ServiceFacts = attachment.ApplyTo;
        owned.Add(engine.AttachForwardedServices(attachment));
        attachment.Bridge.AvailabilityChanged += (_, _) => _ = RefreshFactsAsync(engine, logger);

        // Released with the engine's other parts; the lease detaches the drive manager from the service first.
        owned.Add(new AttachmentLease(core, attachment));
        core.Drives.AttachPublicDriveHost(attachment, () => Task.Run(() => StartAttachmentAsync(attachment, logger)));
    }

    private static DriveSecrets? ReadHandedOverSecrets(ISecretStore secrets, ILogger logger)
    {
        try
        {
            return new DriveSecrets
            {
                Values = secrets.GetAll(SecretScope.Application)
                    .Where(entry => !AppSecretKeys.IsLockKey(entry.Key))
                    .ToDictionary(entry => entry.Key, entry => (string?)entry.Value, StringComparer.Ordinal),
            };
        }
        catch (SecretStoreException exception)
        {
            logger.LogWarning("The application secrets could not be read for the background service ({Kind}).", exception.Kind);
            return null;
        }
    }

    private static async Task StartAttachmentAsync(ServiceBridgeAttachment attachment, ILogger logger)
    {
        try
        {
            bool found = await attachment.StartAsync(CancellationToken.None).ConfigureAwait(false);
            logger.LogInformation(found ? "The background service answered." : "No background service answered; public drives are run by this engine.");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "The attachment to the background service could not be started.");
        }
    }

    private static async Task RefreshFactsAsync(DrivioEngine engine, ILogger logger)
    {
        try
        {
            await engine.Lifetime.RefreshMachineFactsAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not ObjectDisposedException and not OperationCanceledException)
        {
            logger.LogDebug(exception, "The machine facts could not be refreshed after the background service changed.");
        }
    }

    /// <summary>Ends the attachment to the service together with the engine, and detaches the drive manager from it first.</summary>
    private sealed class AttachmentLease(EngineCore core, ServiceBridgeAttachment attachment) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            core.Drives.DetachPublicDriveHost();
            core.Context.ServiceFacts = null;
            await attachment.DisposeAsync().ConfigureAwait(false);
        }
    }
#endif

    private static T Own<T>(List<object> owned, T part)
        where T : class
    {
        owned.Add(part);
        return part;
    }

    /// <summary>The mounter of this build (the WinFsp mounter), with its mount journal below the engine's data root.</summary>
    /// <param name="loggerFactory">Logging.</param>
    /// <param name="paths">The engine's paths: the mount journal lies in their instance-record folder.</param>
    /// <returns>The mounter.</returns>
    internal static partial IVolumeMounter CreateDefaultMounter(ILoggerFactory loggerFactory, IAppPaths paths);

    /// <summary>The virtual file system of this build.</summary>
    private static partial IVirtualVolumeFactory CreateDefaultVolumeFactory(ILoggerFactory loggerFactory, TimeProvider timeProvider);

    /// <summary>The registry of every provider package of this build.</summary>
    private static partial IProviderRegistry CreateDefaultProviders();
}
