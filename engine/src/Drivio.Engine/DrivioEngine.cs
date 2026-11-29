using Microsoft.Extensions.Logging;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Hosting;
using Drivio.Core.Policy;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Drives;
using Drivio.Core.Settings;
using Drivio.Engine.Runtime;
#if WINDOWS
using Drivio.Engine.ServiceBridge;
#endif

namespace Drivio.Engine;

/// <summary>
/// The engine: one object that holds the drive manager, the connection state machines of the drives, the
/// lifetime with its start checks and shutdown, the activity, notice and interaction services, the item
/// operations and the cache maintenance, together with the settings, lock and configuration-transfer
/// services. Built by <see cref="EngineComposition.CreateAsync"/>; hosted in the background process or, for
/// development, in the user interface's process.
/// </summary>
/// <remarks>
/// Every member follows the contract of <see cref="IDrivioEngine"/>. Disposing the engine stops it as a
/// shutdown that leaves pending uploads for later would, then releases what it holds.
/// </remarks>
public sealed class DrivioEngine : IDrivioEngine
{
    private readonly EngineCore _core;
    private readonly IAsyncDisposable[] _ownedServices;
    private IActivityService _activity;
    private ICacheMaintenance _cache;
    private IDriveItemService _items;
    private int _disposed;

    internal DrivioEngine(EngineCore core, EngineServices services)
    {
        _core = core;
        _activity = core.Activity;
        _cache = core.Cache;
        _items = core.Items;
        Settings = services.Settings;
        Lock = services.Lock;
        Transfer = services.Transfer;
        _ownedServices = [.. services.Owned];
    }

    /// <inheritdoc />
    public IEngineLifetime Lifetime => _core.Lifetime;

    /// <inheritdoc />
    public IDriveManager Drives => _core.Drives;

    /// <inheritdoc />
    public IEngineSettingsService Settings { get; }

    /// <inheritdoc />
    public IAppLockService Lock { get; }

    /// <inheritdoc />
    public IConfigTransferService Transfer { get; }

    /// <inheritdoc />
    public IActivityService Activity => _activity;

    /// <inheritdoc />
    public INotificationSource Notifications => _core.Notices;

    /// <inheritdoc />
    public IInteractionBroker Interactions => _core.Broker;

    /// <inheritdoc />
    public ICacheMaintenance Cache => _cache;

    /// <inheritdoc />
    public IDriveItemService Items => _items;

#if WINDOWS
    /// <summary>Routes the public-drive surfaces through the service attached to a background engine.</summary>
    internal IAsyncDisposable AttachForwardedServices(IForwardedService service)
    {
        var activity = new HostedActivityService(_core.Activity, _core.Drives, service, _core.Logger);
        _activity = activity;
        _cache = new HostedCacheMaintenance(_core.Cache, _core.Drives, service);
        _items = new HostedDriveItemService(_core.Items, _core.Drives, service);
        return activity;
    }
#endif

    /// <summary>Completes when the start checks and the connects at program start have finished (for hosts and tests).</summary>
    public Task Started => _core.Lifetime.StartTask;

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_core.Lifetime.Status.State is not EngineReadyState.Stopped)
        {
            try
            {
                await _core.Lifetime.ShutdownAsync(
                    new ShutdownRequest { PendingUploads = PendingUploadHandling.LeaveForLater, Force = true },
                    null,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _core.Logger.LogError(exception, "The engine did not stop cleanly while it was disposed.");
            }
        }

        foreach (IAsyncDisposable service in _ownedServices)
        {
            try
            {
                await service.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _core.Logger.LogWarning(exception, "A service of the engine could not be released cleanly.");
            }
        }

        await _core.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>What the core of the engine is built from.</summary>
internal sealed record EngineParts
{
    public required ILoggerFactory LoggerFactory { get; init; }

    public required TimeProvider Time { get; init; }

    public required IAppPaths Paths { get; init; }

    public required IProviderRegistry Providers { get; init; }

    /// <summary>The source of the administrator machine policy; <see langword="null"/> uses a permissive (no-policy) source.</summary>
    public IMachinePolicySource? MachinePolicySource { get; init; }

    public required IVolumeMounter Mounter { get; init; }

    public required IVirtualVolumeFactory VolumeFactory { get; init; }

    public required IDriveStore DriveStore { get; init; }

    public required ISecretStore Secrets { get; init; }

    public required INetworkMonitor Network { get; init; }

    public IPowerEventSource? Power { get; init; }

    public required IFileManagerLauncher FileManager { get; init; }

    public required IProcessResolver Processes { get; init; }

    public required IProcessEnvironment Environment { get; init; }

    public EngineTuning Tuning { get; init; } = EngineTuning.Default;

    public bool InProcess { get; init; }

    /// <summary>True only for an owner's workspace inside the machine service.</summary>
    public bool ServiceWorkspace { get; init; }

    /// <summary>True to skip the connects at program start (<see cref="EngineCompositionOptions.NoAutoConnect"/>).</summary>
    public bool NoAutoConnect { get; init; }

    /// <summary>Tells whether the Explorer extension is registered for the current user; <see langword="null"/> for "not".</summary>
    public Func<bool>? ShellExtensionRegistered { get; init; }

    public string ProductVersion { get; init; } = typeof(DrivioEngine).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    /// <summary>Disposed together with the engine (mounter, network monitor, power source of a real composition).</summary>
    public IReadOnlyList<object> OwnedParts { get; init; } = [];
}

/// <summary>The settings, lock and configuration-transfer services the engine is completed with.</summary>
internal sealed record EngineServices
{
    public required IEngineSettingsService Settings { get; init; }

    public required IAppLockService Lock { get; init; }

    public required IConfigTransferService Transfer { get; init; }

    /// <summary>Reads the settings document during the start checks; returns the problem when it could not be read.</summary>
    public Func<CancellationToken, Task<EngineError?>>? LoadSettings { get; init; }

    /// <summary>Opens the application lock during the start checks (after the secret store was opened).</summary>
    public Func<CancellationToken, Task>? OpenLock { get; init; }

    /// <summary>Lets the lock hold back the connects at program start until it is unlocked; <see langword="null"/> when the lock cannot.</summary>
    public Func<IReadOnlyList<Guid>, CancellationToken, ValueTask<bool>>? DeferConnections { get; init; }

    /// <summary>
    /// True when the settings service hands the drive side of a change to the drive manager itself (as its
    /// side-effect seam); false when the engine follows the settings' change event instead.
    /// </summary>
    public bool SettingsSideEffectsWired { get; init; }

    /// <summary>
    /// Records the Windows display language a client reported in its hello, which resolves "follow Windows" in
    /// the language setting; <see langword="null"/> when the settings service cannot.
    /// </summary>
    public Func<string?, CancellationToken, ValueTask>? SetDisplayLanguage { get; init; }

    /// <summary>Services the engine disposes when it is disposed.</summary>
    public IReadOnlyList<IAsyncDisposable> Owned { get; init; } = [];
}

/// <summary>
/// The core of the engine: everything except the settings, lock and transfer services, which are built
/// afterwards because they need the drive manager.
/// </summary>
internal sealed class EngineCore : IAsyncDisposable
{
    private readonly EngineParts _parts;
    private EngineServices? _services;
    private int _disposed;

    public EngineCore(EngineParts parts)
    {
        _parts = parts;
        ILoggerFactory loggers = parts.LoggerFactory;
        Logger = loggers.CreateLogger<DrivioEngine>();
        LockGate = new LockGate();
        Notices = new NotificationCenter(parts.Time, loggers.CreateLogger<NotificationCenter>());
        Broker = new InteractionBroker(parts.Time, LockGate, loggers.CreateLogger<InteractionBroker>());
        Saves = new SaveCoordinator(parts.Time, loggers.CreateLogger<SaveCoordinator>());
        Activity = new ActivityService(LockGate, Saves, parts.Time, loggers.CreateLogger<ActivityService>());
        Context = new EngineContext
        {
            LoggerFactory = loggers,
            Time = parts.Time,
            Paths = parts.Paths,
            Providers = parts.Providers,
            PolicySource = parts.MachinePolicySource ?? NullMachinePolicySource.Instance,
            Mounter = parts.Mounter,
            VolumeFactory = parts.VolumeFactory,
            DriveStore = parts.DriveStore,
            Secrets = parts.Secrets,
            Lock = LockGate,
            Notices = Notices,
            Broker = Broker,
            Activity = Activity,
            Saves = Saves,
            Network = parts.Network,
            FileManager = parts.FileManager,
            Processes = parts.Processes,
            Environment = parts.Environment,
            Tuning = parts.Tuning,
            ProductVersion = parts.ProductVersion,
            InProcess = parts.InProcess,
            ServiceWorkspace = parts.ServiceWorkspace,
            NoAutoConnect = parts.NoAutoConnect,
            ShellExtensionRegistered = parts.ShellExtensionRegistered,
        };
        Drives = new DriveManager(Context);
        Activity.Attach(Drives);
        Cache = new CacheMaintenanceService(Context, Drives);
        Items = new DriveItemService(Context, Drives);
    }

    public ILogger Logger { get; }

    public LockGate LockGate { get; }

    public NotificationCenter Notices { get; }

    public InteractionBroker Broker { get; }

    public SaveCoordinator Saves { get; }

    public ActivityService Activity { get; }

    public EngineContext Context { get; }

    public DriveManager Drives { get; }

    public CacheMaintenanceService Cache { get; }

    public DriveItemService Items { get; }

    public EngineLifetime Lifetime { get; private set; } = null!;

    /// <summary>Completes the core with the services that were built around the drive manager, and starts it.</summary>
    public DrivioEngine Complete(EngineServices services, Action<DrivioEngine>? configureBeforeStart = null)
    {
        _services = services;
        Context.Settings = services.Settings;
        IEngineSettingsService presentation = services.Settings;
        Context.Texts = new Drivio.Engine.Settings.EngineTexts(() => presentation.Presentation.Language);
        LockGate.Attach(services.Lock);
        if (!services.SettingsSideEffectsWired)
        {
            services.Settings.Changed += OnSettingsChanged;
        }

        Drives.SetConnectionDeferral(services.DeferConnections);
        Lifetime = new EngineLifetime(Context, Drives, _parts.Power, services.LoadSettings, services.OpenLock)
        {
            SetDisplayLanguage = services.SetDisplayLanguage,
        };
        Drives.SetBlockingProblem(Lifetime.GetBlockingProblem);
        var engine = new DrivioEngine(this, services);
        configureBeforeStart?.Invoke(engine);
        Lifetime.Start();
        return engine;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_services is { SettingsSideEffectsWired: false })
        {
            _services.Settings.Changed -= OnSettingsChanged;
        }

        LockGate.Detach();
        if (Lifetime is not null)
        {
            await Lifetime.DisposeAsync().ConfigureAwait(false);
        }

        await Drives.DisposeAsync().ConfigureAwait(false);
        await Activity.DisposeAsync().ConfigureAwait(false);
        Items.Dispose();
        Broker.Dispose();
        Saves.Dispose();

        foreach (object part in _parts.OwnedParts)
        {
            try
            {
                switch (part)
                {
                    case IAsyncDisposable asyncDisposable:
                        await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                        break;
                    case IDisposable disposable:
                        disposable.Dispose();
                        break;
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                Logger.LogWarning(exception, "A part of the engine could not be released cleanly.");
            }
        }
    }

    private void OnSettingsChanged(object? sender, AppSettingsChangedEventArgs e)
    {
        try
        {
            Drives.OnSettingsChanged(e);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Logger.LogError(exception, "Applying a settings change to the drives failed.");
        }
    }
}
