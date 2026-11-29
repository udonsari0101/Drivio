using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Hosting;
using Drivio.Core.Policy;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Engine.Platform;
using Drivio.Engine.Runtime;
using Drivio.Engine.Security;
using Drivio.Engine.Settings;
using Drivio.Engine.Transfer;
using Drivio.Mount.WinFsp;
using Drivio.Providers;
using Drivio.Vfs;

namespace Drivio.Engine.ServiceBridge;

/// <summary>
/// What <see cref="ServiceEngineComposition.CreateAsync"/> needs to build the engine that runs one owner's
/// public drives inside the machine-wide service.
/// </summary>
/// <remarks>
/// The service keeps one such engine per Windows user who registered public drives. Each engine has its own
/// stores (handed in, so that the service decides where and how they are protected), its own settings (the
/// owner's, as the owner's per-user engine handed them over), and shares the service's mounter with the
/// other owners' engines.
/// </remarks>
public sealed record ServiceEngineOptions
{
    /// <summary>The path layout of the owner's workspace below the machine-wide data root.</summary>
    public required IAppPaths Paths { get; init; }

    /// <summary>The logger factory of the service.</summary>
    public required ILoggerFactory LoggerFactory { get; init; }

    /// <summary>The clock. <see cref="TimeProvider.System"/> by default.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>The security identifier (text form) of the Windows user who owns the drives of this engine.</summary>
    public required string OwnerSid { get; init; }

    /// <summary>The owner's account name without domain: the server part of the UNC name of a network-drive mount.</summary>
    public required string OwnerAccountName { get; init; }

    /// <summary>The owner's drive definitions as the service keeps them.</summary>
    public required IDriveStore DriveStore { get; init; }

    /// <summary>The owner's secrets as the service keeps them (protected for the machine).</summary>
    public required ISecretStore Secrets { get; init; }

    /// <summary>The owner's settings document as the service keeps it.</summary>
    public required ISettingsStore SettingsStore { get; init; }

    /// <summary>The service's mounter. Shared by every owner's engine; the engine never disposes it.</summary>
    public required IVolumeMounter Mounter { get; init; }

    /// <summary>The factory of the drives' file systems; <see langword="null"/> for the virtual file system of this build.</summary>
    public IVirtualVolumeFactory? VolumeFactory { get; init; }

    /// <summary>The provider registry; <see langword="null"/> for every provider package of this build.</summary>
    public IProviderRegistry? Providers { get; init; }

    /// <summary>The administrator policy source shared with the per-user engine; <see langword="null"/> reads the secured machine policy file.</summary>
    public IMachinePolicySource? MachinePolicySource { get; init; }

    /// <summary>Sleep and resume as the service control manager reports them; <see langword="null"/> when the engine is not told.</summary>
    public ServicePowerRelay? Power { get; init; }

    /// <summary>The Windows session the service runs in (0 for a real service).</summary>
    public int ServiceSessionId { get; init; }
}

/// <summary>
/// Passes the sleep and resume notifications the service control manager sends to the service on to every
/// engine of the service. Thread-safe.
/// </summary>
public sealed class ServicePowerRelay
{
    /// <summary>Raised on the caller's thread of <see cref="ReportSuspending"/> or <see cref="ReportResumed"/>; the argument is true for a resume.</summary>
    public event EventHandler<bool>? Changed;

    /// <summary>Reports that the machine is about to sleep.</summary>
    public void ReportSuspending() => Changed?.Invoke(this, false);

    /// <summary>Reports that the machine woke up.</summary>
    public void ReportResumed() => Changed?.Invoke(this, true);
}

/// <summary>
/// Builds the engine of one owner's public drives for the machine-wide service from the real parts of the
/// engine: drive manager and connection state machines, providers, virtual file system, mounter, settings,
/// interaction broker, activity, cache maintenance and item operations.
/// </summary>
/// <remarks>
/// <para>Differences from <see cref="EngineComposition"/>: the stores are handed in; no start-up entry, update
/// check, system proxy, browser list or file-manager window is touched (the service has no desktop and no
/// user profile of its own); the session end is the service's business, so no session-end watcher is
/// created; sleep and resume arrive through a <see cref="ServicePowerRelay"/>; the engine reports the
/// owner's account as its user.</para>
/// <para>The engine connects the drives whose definition the store hands out with "connect at program start"
/// when it starts. The service's store view decides which those are (the drives to connect at boot).</para>
/// </remarks>
public static class ServiceEngineComposition
{
    /// <summary>Builds the engine and starts its start checks in the background.</summary>
    /// <param name="options">The parts.</param>
    /// <param name="cancellationToken">Cancels the composition.</param>
    /// <returns>The engine. The caller owns it and disposes it; the shared mounter stays alive.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> or one of its required members is <see langword="null"/>.</exception>
    public static ValueTask<DrivioEngine> CreateAsync(ServiceEngineOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Paths);
        ArgumentNullException.ThrowIfNull(options.LoggerFactory);
        ArgumentNullException.ThrowIfNull(options.DriveStore);
        ArgumentNullException.ThrowIfNull(options.Secrets);
        ArgumentNullException.ThrowIfNull(options.SettingsStore);
        ArgumentNullException.ThrowIfNull(options.Mounter);
        ArgumentException.ThrowIfNullOrEmpty(options.OwnerSid);
        ArgumentException.ThrowIfNullOrEmpty(options.OwnerAccountName);
        cancellationToken.ThrowIfCancellationRequested();

        ILoggerFactory loggers = options.LoggerFactory;
        TimeProvider time = options.TimeProvider ?? TimeProvider.System;
        var owned = new List<object>();

        var parts = new EngineParts
        {
            LoggerFactory = loggers,
            Time = time,
            Paths = options.Paths,
            Providers = options.Providers ?? AllProviders.CreateRegistry(),
            Mounter = options.Mounter,
            VolumeFactory = options.VolumeFactory ?? new VfsVolumeFactory(loggers, time),
            DriveStore = options.DriveStore,
            Secrets = options.Secrets,
            MachinePolicySource = options.MachinePolicySource
                ?? new ProgramDataMachinePolicySource(loggers.CreateLogger<ProgramDataMachinePolicySource>()),
            Network = Own(owned, new NetworkMonitor(loggers.CreateLogger<NetworkMonitor>())),
            Power = options.Power is { } relay ? Own(owned, new RelayedPowerSource(relay)) : null,
            FileManager = new NoFileManager(),
            Processes = new ProcessResolver(),
            Environment = new OwnerProcessEnvironment(options.OwnerSid, options.OwnerAccountName, options.ServiceSessionId),
            InProcess = false,
            ServiceWorkspace = true,
            ProductVersion = ProductVersion.Current,
            OwnedParts = owned,
        };

        var core = new EngineCore(parts);
        try
        {
            var settings = new SettingsService(options.SettingsStore, options.Secrets, options.Paths, loggers, new SettingsServiceOptions
            {
                TimeProvider = time,
                Autostart = new NoAutostart(),
                UpdateChecker = new NoUpdateChecker(),
                SystemProxy = new NoSystemProxy(),
                Browsers = new NoBrowsers(),
                SideEffects = core.Drives,
                Notices = core.Notices,
                MachinePolicySource = parts.MachinePolicySource,
            });
            var appLock = new AppLockService(options.Secrets, settings, new NeverIdle(), loggers, new AppLockServiceOptions
            {
                TimeProvider = time,
                Drives = core.Drives,
                Notices = core.Notices,
            });
            var transfer = new ConfigTransferService(core.Drives, settings, options.Secrets, appLock, loggers, new ConfigTransferOptions
            {
                TimeProvider = time,
                Notices = core.Notices,
            });

            DrivioEngine engine = core.Complete(new EngineServices
            {
                Settings = settings,
                Lock = appLock,
                Transfer = transfer,
                LoadSettings = async token =>
                {
                    SettingsStoreLoadResult loaded = await settings.InitializeAsync(token).ConfigureAwait(false);
                    return loaded.Error is { Kind: StoreErrorKind.SchemaTooNew } tooNew ? EngineError.FromStore(tooNew) : null;
                },
                OpenLock = async token => await appLock.InitializeAsync(token).ConfigureAwait(false),
                DeferConnections = null,
                SettingsSideEffectsWired = true,
                Owned = [appLock, settings],
            });

            return ValueTask.FromResult(engine);
        }
        catch
        {
            core.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
    }

    /// <summary>The mounter of this build for a service: the WinFsp mounter with its journal in the service's run folder.</summary>
    /// <param name="loggerFactory">The logger factory.</param>
    /// <param name="runtimeDirectory">The folder of the mount journal (the service's run folder).</param>
    /// <returns>A new mounter; the caller owns it.</returns>
    public static IVolumeMounter CreateDefaultMounter(ILoggerFactory loggerFactory, string runtimeDirectory)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
        ArgumentException.ThrowIfNullOrEmpty(runtimeDirectory);
        return new WinFspVolumeMounter(loggerFactory, new WinFspMounterOptions { JournalDirectory = runtimeDirectory });
    }

    private static T Own<T>(List<object> owned, T part)
        where T : class
    {
        owned.Add(part);
        return part;
    }

    /// <summary>The service has no desktop: a file-manager window cannot be opened from it.</summary>
    private sealed class NoFileManager : IFileManagerLauncher
    {
        public ValueTask<bool> OpenAsync(string path, bool select, CancellationToken cancellationToken) => ValueTask.FromResult(false);
    }

    /// <summary>The service never writes a start-up entry.</summary>
    private sealed class NoAutostart : IAutostartRegistration
    {
        public AutostartState GetState() => AutostartState.NotRegistered;

        public void SetEnabled(bool enabled)
        {
        }
    }

    /// <summary>The service never looks for updates; the per-user engine does.</summary>
    private sealed class NoUpdateChecker : IUpdateChecker
    {
        public ValueTask<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(new UpdateCheckResult { CurrentVersion = ProductVersion.Current, IsUpToDate = true });
    }

    /// <summary>The system proxy of the service account is meaningless; drives use the owner's application proxy or their own.</summary>
    private sealed class NoSystemProxy : ISystemProxyReader
    {
        public ProxyEndpoint? ReadSystemProxy() => null;
    }

    /// <summary>The service opens no browser; sign-ins are carried out by the owner's session.</summary>
    private sealed class NoBrowsers : IInstalledBrowserSource
    {
        public IReadOnlyList<InstalledBrowser> GetBrowsers() => [];
    }

    /// <summary>Nobody works at the service's desk: the application lock never runs out of idle time there.</summary>
    private sealed class NeverIdle : IIdleTimeSource
    {
        public TimeSpan GetIdleTime() => TimeSpan.Zero;
    }

    /// <summary>The engine's power source fed by the service's relay; disposing it detaches from the relay.</summary>
    private sealed class RelayedPowerSource : IPowerEventSource
    {
        private readonly ServicePowerRelay _relay;
        private int _disposed;

        public RelayedPowerSource(ServicePowerRelay relay)
        {
            _relay = relay;
            _relay.Changed += OnChanged;
        }

        public event EventHandler<PowerTransition>? PowerChanged;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _relay.Changed -= OnChanged;
            }
        }

        private void OnChanged(object? sender, bool resumed)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                PowerChanged?.Invoke(this, resumed ? PowerTransition.Resumed : PowerTransition.Suspending);
            }
        }
    }

    /// <summary>The process facts of the service, with the drives' owner as the engine's user.</summary>
    private sealed class OwnerProcessEnvironment : IProcessEnvironment
    {
        private readonly ProcessEnvironment _process = new();

        public OwnerProcessEnvironment(string ownerSid, string ownerAccountName, int sessionId)
        {
            UserSid = ownerSid;
            UserName = ownerAccountName;
            SessionId = sessionId;
        }

        public int ProcessId => _process.ProcessId;

        public int SessionId { get; }

        public string UserName { get; }

        public string? UserSid { get; }

        public bool IsElevated => _process.IsElevated;

        public string? GetRemotePath(char letter) => _process.GetRemotePath(letter);

        public bool IsProcessAlive(int processId) => _process.IsProcessAlive(processId);

        public (long WorkingSet, long ManagedMemory, int Threads, int Handles) GetResourceFigures() => _process.GetResourceFigures();
    }
}
