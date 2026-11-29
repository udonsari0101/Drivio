using System.Reflection;
using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Policy;
using Drivio.Engine.ServiceBridge;
using Drivio.Ipc;
using Drivio.Ipc.Messages;
using Drivio.Service.Channel;
using Drivio.Service.Drives;
using Drivio.Service.Mounting;
using Drivio.Service.Security;
using Drivio.Service.Sessions;
using Drivio.Service.Storage;

namespace Drivio.Service.Hosting;

/// <summary>Why the service stops.</summary>
public enum ServiceStopReason
{
    /// <summary>Somebody stopped the service (service control manager, an administrator, an uninstall).</summary>
    Stop = 0,

    /// <summary>Windows shuts down and announced it early (pre-shutdown): there is time to save pending uploads.</summary>
    Preshutdown = 1,

    /// <summary>Windows shuts down now (the late shutdown notification): only a short flush is possible.</summary>
    SystemShutdown = 2,
}

/// <summary>What changed about a Windows session, as the service control manager reports it.</summary>
public enum SessionChangeKind
{
    /// <summary>A session was connected to the console.</summary>
    ConsoleConnect = 1,

    /// <summary>A session was disconnected from the console.</summary>
    ConsoleDisconnect = 2,

    /// <summary>A session was connected from a remote client.</summary>
    RemoteConnect = 3,

    /// <summary>A session was disconnected from its remote client.</summary>
    RemoteDisconnect = 4,

    /// <summary>A user signed in.</summary>
    SessionLogon = 5,

    /// <summary>A user signed out.</summary>
    SessionLogoff = 6,

    /// <summary>A session was locked.</summary>
    SessionLock = 7,

    /// <summary>A session was unlocked.</summary>
    SessionUnlock = 8,

    /// <summary>The remote-control status of a session changed.</summary>
    SessionRemoteControl = 9,
}

/// <summary>How the service runs: data root, pipe, limits, boot connections.</summary>
public sealed record ServiceRuntimeOptions
{
    /// <summary>The machine-wide data root (<see cref="ServiceDataLayout.DefaultRoot"/> for the installed service).</summary>
    public required string DataRoot { get; init; }

    /// <summary>The pipe and its limits.</summary>
    public ServiceChannelOptions Channel { get; init; } = new();

    /// <summary>True when the process runs as a Windows service (session 0, Local System); false for a console run.</summary>
    public bool RunsAsService { get; init; }

    /// <summary>True to connect the drives marked "connect at boot" after the start. Default true.</summary>
    public bool ConnectAtBoot { get; init; } = true;

    /// <summary>The limits of the boot connections.</summary>
    public BootConnectOptions Boot { get; init; } = new();

    /// <summary>The longest wait for one owner's engine to finish its start checks. Default 60 seconds.</summary>
    public TimeSpan EngineStartTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>The longest wait for pending uploads when the service is stopped. Default 45 seconds (within the extra time the service asks for).</summary>
    public TimeSpan StopFlushAllowance { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>The longest wait for pending uploads when Windows shuts down with notice. Default <see cref="EngineLimits.ShutdownFlushAllowanceMilliseconds"/> less half a minute.</summary>
    public TimeSpan PreshutdownFlushAllowance { get; init; } = TimeSpan.FromMilliseconds(EngineLimits.ShutdownFlushAllowanceMilliseconds) - TimeSpan.FromSeconds(30);

    /// <summary>The longest wait for pending uploads at the late shutdown notification. Default 10 seconds.</summary>
    public TimeSpan ShutdownFlushAllowance { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How long status changes are gathered before one status event goes out. Default 250 ms.</summary>
    public TimeSpan StatusCoalescing { get; init; } = TimeSpan.FromMilliseconds(250);
}

/// <summary>The replaceable parts of the service: everything that touches Windows, for tests.</summary>
public sealed record ServiceRuntimeParts
{
    /// <summary>The logger factory.</summary>
    public required ILoggerFactory LoggerFactory { get; init; }

    /// <summary>The clock.</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>The file-system driver's mounter; the service owns it from now on.</summary>
    public required IVolumeMounter DriverMounter { get; init; }

    /// <summary>The protection of secret files. Default: the data protection facility in machine scope.</summary>
    public ISecretProtector Protector { get; init; } = new DpapiMachineSecretProtector();

    /// <summary>The file-sharing functions.</summary>
    public INetShareApi NetShares { get; init; } = new Win32NetShareApi();

    /// <summary>The session functions behind per-session letters.</summary>
    public ISessionApi Sessions { get; init; } = new WindowsSessionApi();

    /// <summary>Identifies callers from their pipe connection.</summary>
    public ICallerIdentityResolver Callers { get; init; } = new PipeCallerIdentityResolver();

    /// <summary>Secures the data root.</summary>
    public IDataDirectoryGuard DataGuard { get; init; } = new AclDataDirectoryGuard();

    /// <summary>What the boot connections wait for.</summary>
    public IBootConditions BootConditions { get; init; } = new SystemBootConditions();

    /// <summary>Builds the owners' engines; <see langword="null"/> for the real engine of this build over the service's mounter.</summary>
    public Func<IVolumeMounter, ServicePowerRelay, IWorkspaceEngineFactory>? WorkspaceFactory { get; init; }

    /// <summary>The provider registry for the real engine; <see langword="null"/> for every provider of this build.</summary>
    public IProviderRegistry? Providers { get; init; }

    /// <summary>The file-system factory for the real engine; <see langword="null"/> for the virtual file system of this build.</summary>
    public IVirtualVolumeFactory? Volumes { get; init; }

    /// <summary>The administrator policy source for public-drive workspaces; <see langword="null"/> reads the secured machine policy file.</summary>
    public IMachinePolicySource? MachinePolicySource { get; init; }

    /// <summary>Checks an owner-selected service cache path; the default requires a secured local NTFS directory.</summary>
    public IServiceCacheFolderGuard CacheFolderGuard { get; init; } = new SecureServiceCacheFolderGuard();
}

/// <summary>
/// The service itself: its state, the owners' workspaces with their engines, the mounter with network shares,
/// the per-session letters, the interaction relays and the channel server - started in a fixed order and
/// stopped with the saving flush. Independent of how the process runs (Windows service or console).
/// </summary>
/// <remarks>
/// <para><b>Start.</b> Data root (secured) → driver probe → leftovers of an earlier run → channel open (the
/// service answers status requests from now on) → every owner's workspace loaded and its engine started →
/// ready → the drives marked "connect at boot", in the background.</para>
/// <para><b>Stop.</b> State "shutting down" (announced) → boot connections cancelled → every engine saves its
/// pending uploads within the allowance of the stop reason and unmounts → the connections are told and closed
/// → the letters the service defined in user sessions are removed (not while Windows shuts down) → network
/// shares removed → mounter released → state "stopped".</para>
/// <para>Thread-safe.</para>
/// </remarks>
public sealed class ServiceRuntime : IServiceChannelHost, IAsyncDisposable
{
    private readonly ServiceRuntimeOptions _options;
    private readonly ServiceRuntimeParts _parts;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _stopGate = new(1, 1);
    private readonly object _powerGate = new();
    private Task _boot = Task.CompletedTask;
    private int _statusScheduled;
    private int _started;
    private int _stopped;
    private bool _systemShuttingDown;
    private bool _suspended;

    /// <summary>Builds the service from its parts; nothing runs until <see cref="StartAsync"/>.</summary>
    /// <param name="options">How it runs.</param>
    /// <param name="parts">The parts.</param>
    public ServiceRuntime(ServiceRuntimeOptions options, ServiceRuntimeParts parts)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(parts);
        _options = options;
        _parts = parts;
        ILoggerFactory loggers = parts.LoggerFactory;
        _logger = loggers.CreateLogger<ServiceRuntime>();

        Layout = new ServiceDataLayout(options.DataRoot);
        Info = new ServiceInfo
        {
            InstanceId = Guid.NewGuid(),
            ProductVersion = ProductVersionText(),
            StartedUtc = parts.Time.GetUtcNow(),
        };
        State = new ServiceState(Info, parts.Time);
        Shares = new LanShareManager(parts.NetShares, loggers.CreateLogger<LanShareManager>());
        Mounter = new ServiceVolumeMounter(
            parts.DriverMounter, Shares, new ServiceMounterOptions { RunsAsService = options.RunsAsService }, loggers.CreateLogger<ServiceVolumeMounter>());
        Power = new ServicePowerRelay();
        IWorkspaceEngineFactory factory = parts.WorkspaceFactory?.Invoke(Mounter, Power)
            ?? new EngineWorkspaceFactory(loggers, parts.Time, Mounter, Power, parts.Providers, parts.Volumes,
                machinePolicySource: parts.MachinePolicySource, cacheFolderGuard: parts.CacheFolderGuard);
        Workspaces = new WorkspaceRegistry(Layout, parts.Protector, factory, loggers, parts.Time);
        Letters = new SessionLetterMapper(parts.Sessions, loggers.CreateLogger<SessionLetterMapper>());
        Server = new ServiceChannelServer(options.Channel, this, parts.Callers, loggers.CreateLogger<ServiceChannelServer>());
        Relays = new InteractionRelays(InteractionConnections, loggers);
        Boot = new BootConnector(Workspaces, parts.BootConditions, options.Boot, parts.Time, loggers.CreateLogger<BootConnector>());
        Table = new ServiceDispatchTable();
        ServiceHandlers.Register(Table, this);
        ForwardedHandlers.Register(Table, this);

        State.Changed += (_, _) => ScheduleStatus();
        Workspaces.DriveChanged += OnDriveChanged;
        Workspaces.NoticeRaised += OnNoticeRaised;
        Workspaces.InteractionChanged += OnInteractionChanged;
        Workspaces.SaveStatusChanged += OnSaveStatusChanged;
        Workspaces.WorkspaceOpened += OnWorkspaceOpened;
    }

    /// <inheritdoc />
    public ServiceInfo Info { get; }

    /// <summary>How far the service is.</summary>
    public ServiceState State { get; }

    /// <summary>Where the service keeps its data.</summary>
    public ServiceDataLayout Layout { get; }

    /// <summary>Checks whether a caller-selected cache folder is safe for service-owned content.</summary>
    public IServiceCacheFolderGuard CacheFolderGuard => _parts.CacheFolderGuard;

    /// <summary>The owners' workspaces.</summary>
    public WorkspaceRegistry Workspaces { get; }

    /// <summary>The service's mounter.</summary>
    public ServiceVolumeMounter Mounter { get; }

    /// <summary>The network shares of public local disks.</summary>
    public LanShareManager Shares { get; }

    /// <summary>The letters defined in user sessions.</summary>
    public SessionLetterMapper Letters { get; }

    /// <summary>The channel server.</summary>
    public ServiceChannelServer Server { get; }

    /// <summary>The interaction relays of the owners' engines.</summary>
    public InteractionRelays Relays { get; }

    /// <summary>The relay of sleep and resume to the engines.</summary>
    public ServicePowerRelay Power { get; }

    /// <summary>The boot connections.</summary>
    public BootConnector Boot { get; }

    /// <inheritdoc />
    public ServiceDispatchTable Table { get; }

    /// <inheritdoc />
    public bool IsShuttingDown => State.IsShuttingDown;

    /// <summary>The time limits and switches the service runs with.</summary>
    public ServiceRuntimeOptions Options => _options;

    /// <summary>The service's clock.</summary>
    public TimeProvider Time => _parts.Time;

    /// <summary>The logger factory.</summary>
    public ILoggerFactory LoggerFactory => _parts.LoggerFactory;

    /// <summary>Completes when the boot connections have finished (at once when there are none).</summary>
    public Task BootCompletion => _boot;

    /// <summary>Starts the service; see the type remarks for the order.</summary>
    /// <param name="cancellationToken">Cancels the start.</param>
    /// <returns>A task that completes when the service is ready (the boot connections continue in the background).</returns>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            throw new InvalidOperationException("The service was started already.");
        }

        _logger.LogInformation("Drivio service {Version} starting ({Mode}).", Info.ProductVersion, _options.RunsAsService ? "Windows service" : "console");

        // 1. The data root: open to the operating system and the administrators only.
        _parts.DataGuard.Secure(Layout.Root);
        Directory.CreateDirectory(Layout.OwnersDirectory);
        Directory.CreateDirectory(Layout.RuntimeDirectory);

        // 2. The driver.
        MounterCapabilities capabilities = await Mounter.GetCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
        State.SetCapabilities(capabilities);
        if (DriverProblem(capabilities.Driver) is { } problem)
        {
            State.AddProblem(problem);
            _logger.LogWarning("The file-system driver cannot be used: {State}.", capabilities.Driver.State);
        }

        // 3. Leftovers of an earlier run of the service.
        if (capabilities.Driver.IsReady)
        {
            try
            {
                StaleMountCleanupResult cleanup = await Mounter.CleanupStaleMountsAsync(cancellationToken).ConfigureAwait(false);
                if (cleanup.RemovedLetters.Count + cleanup.RemovedFolders.Count + cleanup.Failures.Count > 0)
                {
                    _logger.LogInformation(
                        "Leftovers of an earlier run: {Letters} letters and {Folders} folders removed, {Failures} not removable.",
                        cleanup.RemovedLetters.Count, cleanup.RemovedFolders.Count, cleanup.Failures.Count);
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
            {
                _logger.LogWarning(exception, "Leftovers of an earlier run could not be removed.");
            }
        }

        // 4. The channel: from now on engines can ask for the status.
        Server.Start();

        // 5. The owners' workspaces.
        await Workspaces.LoadAsync(_options.EngineStartTimeout, cancellationToken).ConfigureAwait(false);
        State.SetState(capabilities.Driver.IsReady ? EngineReadyState.Ready : EngineReadyState.Blocked);
        _logger.LogInformation("The service is {State} with {Owners} owners of public drives.", State.State, Workspaces.Workspaces.Count);

        // 6. The drives marked "connect at boot".
        if (_options.ConnectAtBoot && capabilities.Driver.IsReady)
        {
            _boot = Task.Run(() => RunBootAsync(_lifetime.Token), CancellationToken.None);
        }
        else
        {
            State.MarkBootConnectCompleted();
        }
    }

    /// <summary>Stops the service with the saving flush; see the type remarks for the order. Idempotent.</summary>
    /// <param name="reason">Why.</param>
    /// <param name="cancellationToken">Cuts the waits short (the service control manager's patience ended).</param>
    /// <returns>A task that completes when everything has stopped.</returns>
    public async Task StopAsync(ServiceStopReason reason, CancellationToken cancellationToken)
    {
        await _stopGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (Interlocked.Exchange(ref _stopped, 1) != 0)
            {
                return;
            }

            _systemShuttingDown = reason is ServiceStopReason.Preshutdown or ServiceStopReason.SystemShutdown;
            TimeSpan allowance = reason switch
            {
                ServiceStopReason.Preshutdown => _options.PreshutdownFlushAllowance,
                ServiceStopReason.SystemShutdown => _options.ShutdownFlushAllowance,
                _ => _options.StopFlushAllowance,
            };
            _logger.LogInformation("The service stops ({Reason}); pending uploads get {Seconds} seconds.", reason, (int)allowance.TotalSeconds);

            State.SetState(EngineReadyState.ShuttingDown);
            await PublishStatusNowAsync().ConfigureAwait(false);
            await _lifetime.CancelAsync().ConfigureAwait(false);
            try
            {
                await _boot.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is OperationCanceledException or TimeoutException)
            {
                _logger.LogDebug("The boot connections were cut short.");
            }

            await Workspaces.StopAllAsync(
                _systemShuttingDown ? ShutdownReason.SystemShutdown : ShutdownReason.UserExit, allowance, cancellationToken).ConfigureAwait(false);

            await Server.StopAsync(new ChannelClosing(ChannelCloseReason.EngineShuttingDown)).ConfigureAwait(false);
            int removed = Letters.ReleaseAll(_systemShuttingDown);
            if (removed > 0)
            {
                _logger.LogInformation("{Count} letters the service defined in user sessions were removed.", removed);
            }

            await Relays.DisposeAsync().ConfigureAwait(false);
            await Workspaces.DisposeAsync().ConfigureAwait(false);
            await Mounter.DisposeAsync().ConfigureAwait(false);
            State.SetState(EngineReadyState.Stopped);
            _logger.LogInformation("The service has stopped.");
        }
        finally
        {
            _stopGate.Release();
        }
    }

    /// <summary>Follows a change of a Windows session.</summary>
    /// <param name="kind">What changed.</param>
    /// <param name="sessionId">The session.</param>
    public void OnSessionChange(SessionChangeKind kind, int sessionId)
    {
        switch (kind)
        {
            case SessionChangeKind.SessionLogoff:
                // Windows discards the session's namespaces itself: the letters defined there are only forgotten.
                int forgotten = Letters.ForgetSession(sessionId);
                _logger.LogInformation("Session {Session} signed out; {Count} letters defined there are forgotten.", sessionId, forgotten);
                break;
            case SessionChangeKind.SessionLogon:
                // Public drives are in the global namespace already; the user's engine asks for the rest.
                _logger.LogInformation("Session {Session} signed in.", sessionId);
                ScheduleStatus();
                break;
            case SessionChangeKind.ConsoleConnect or SessionChangeKind.RemoteConnect:
            case SessionChangeKind.ConsoleDisconnect or SessionChangeKind.RemoteDisconnect:
                // Drives stay mounted across fast user switching and remote connections.
                _logger.LogDebug("Session {Session}: {Change}.", sessionId, kind);
                break;
            default:
                // Lock and unlock change nothing: public drives stay usable, the application lock is a desktop matter.
                _logger.LogDebug("Session {Session}: {Change} (nothing to do).", sessionId, kind);
                break;
        }
    }

    /// <summary>Follows sleep and resume.</summary>
    /// <param name="resumed">True for a resume, false for "about to sleep".</param>
    public void OnPowerChange(bool resumed)
    {
        lock (_powerGate)
        {
            if (resumed == !_suspended)
            {
                // Windows reports a resume twice (automatic and by the user); the engines need it once.
                return;
            }

            _suspended = !resumed;
        }

        _logger.LogInformation(resumed ? "The machine resumed." : "The machine is going to sleep.");
        if (resumed)
        {
            Power.ReportResumed();
        }
        else
        {
            Power.ReportSuspending();
        }
    }

    /// <inheritdoc />
    public Task<ServiceStatus> GetStatusAsync(CancellationToken cancellationToken) => State.SnapshotAsync(Workspaces, cancellationToken);

    /// <inheritdoc />
    public void OnAccepted(ServiceConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (connection.Caller is { } caller)
        {
            _ = RefreshRelayAsync(caller.UserSid);
        }
    }

    /// <inheritdoc />
    public void OnClosed(ServiceConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        Relays.OnConnectionClosed(connection);
        if (!_systemShuttingDown)
        {
            int removed = Letters.ReleaseConnection(connection.Id);
            if (removed > 0)
            {
                _logger.LogInformation("{Count} letters defined for an engine that went away were removed.", removed);
            }
        }

        if (connection.Caller is { } caller)
        {
            _ = RefreshRelayAsync(caller.UserSid);
        }
    }

    /// <summary>The accepted connections of an owner, most recent first.</summary>
    /// <param name="ownerSid">The owner.</param>
    /// <returns>The connections.</returns>
    public IReadOnlyList<ServiceConnection> ConnectionsOf(string ownerSid) =>
        [.. Server.Connections.Where(connection => string.Equals(connection.Caller?.UserSid, ownerSid, StringComparison.OrdinalIgnoreCase))];

    /// <summary>Re-registers an owner's interaction relay after the owner's connections or workspace changed.</summary>
    /// <param name="ownerSid">The owner.</param>
    /// <returns>A task that completes when the registration matches.</returns>
    public Task RefreshRelayAsync(string ownerSid) => RefreshRelayAsync(ownerSid, Workspaces.Find(ownerSid));

    private async Task RefreshRelayAsync(string ownerSid, OwnerWorkspace? workspace)
    {
        try
        {
            await Relays.RefreshAsync(ownerSid, workspace, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The interaction relay of an owner could not be updated.");
        }
    }

    /// <summary>Sends the status to every connection soon, gathering changes that follow each other quickly.</summary>
    public void ScheduleStatus()
    {
        if (Interlocked.Exchange(ref _statusScheduled, 1) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(_options.StatusCoalescing, _parts.Time).ConfigureAwait(false);
            }
            finally
            {
                Volatile.Write(ref _statusScheduled, 0);
            }

            await PublishStatusNowAsync().ConfigureAwait(false);
        });
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Volatile.Read(ref _started) != 0)
        {
            await StopAsync(ServiceStopReason.Stop, CancellationToken.None).ConfigureAwait(false);
        }
        else
        {
            await Server.DisposeAsync().ConfigureAwait(false);
            await Workspaces.DisposeAsync().ConfigureAwait(false);
            await Mounter.DisposeAsync().ConfigureAwait(false);
        }

        _lifetime.Dispose();
    }

    private static string ProductVersionText() =>
        typeof(ServiceRuntime).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? typeof(ServiceRuntime).Assembly.GetName().Version?.ToString(3)
        ?? "0.0.0";

    private static EngineError? DriverProblem(DriverStatus driver) => driver.State switch
    {
        DriverState.Ready => null,
        DriverState.NotInstalled => EngineError.Create(EngineErrorKind.DriverNotInstalled, "The file-system driver is not installed."),
        DriverState.VersionUnsupported => EngineError.Create(EngineErrorKind.DriverVersionUnsupported, "The file-system driver is too old."),
        DriverState.RebootRequired => EngineError.Create(EngineErrorKind.DriverRebootRequired, "Windows must restart before the driver works."),
        _ => EngineError.Create(EngineErrorKind.DriverFailure, "The file-system driver cannot be used."),
    };

    private IReadOnlyList<ServiceConnection> InteractionConnections(string ownerSid) =>
        [.. ConnectionsOf(ownerSid).Where(connection => connection.HandlesInteractions)];

    private async Task RunBootAsync(CancellationToken cancellationToken)
    {
        try
        {
            BootConnectReport report = await Boot.RunAsync(cancellationToken).ConfigureAwait(false);
            if (report.Failed.Count > 0)
            {
                _logger.LogWarning("{Count} public drives could not be connected at boot.", report.Failed.Count);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "The boot connections failed.");
        }

        State.MarkBootConnectCompleted();
    }

    private async Task PublishStatusNowAsync()
    {
        try
        {
            ServiceStatus status = await State.SnapshotAsync(Workspaces, CancellationToken.None).ConfigureAwait(false);
            Server.Broadcast(ServiceEvents.StatusChanged, _ => status);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogDebug(exception, "The service status could not be published.");
        }
    }

    private void OnDriveChanged(object? sender, WorkspaceEvent<DriveChange> e)
    {
        string owner = e.Workspace.OwnerSid;
        DriveChange change = ServiceDrivePresenter.ToStored(e.Value, e.Workspace.Drives);
        bool everyone = ServiceDrivePresenter.IsForEveryone(change);
        Server.Broadcast(ServiceEvents.DriveChanged, connection =>
        {
            bool manage = ServiceAuthorization.MayManage(connection.Caller!, owner);
            return manage || everyone ? connection.Number(ServiceDrivePresenter.ForCaller(change, manage)) : null;
        });

        if (change.Kind is DriveChangeKind.Added or DriveChangeKind.Removed or DriveChangeKind.StatusChanged or DriveChangeKind.Reset)
        {
            ScheduleStatus();
        }
    }

    private void OnNoticeRaised(object? sender, WorkspaceEvent<EngineNotice> e)
    {
        string owner = e.Workspace.OwnerSid;
        Server.Broadcast(
            ServiceEvents.NoticeRaised,
            connection => connection.Number(e.Value),
            connection => string.Equals(connection.Caller?.UserSid, owner, StringComparison.OrdinalIgnoreCase));
    }

    private void OnInteractionChanged(object? sender, WorkspaceEvent<InteractionStatus> e)
    {
        string owner = e.Workspace.OwnerSid;
        Server.Broadcast(
            ServiceEvents.InteractionChanged,
            _ => e.Value,
            connection => string.Equals(connection.Caller?.UserSid, owner, StringComparison.OrdinalIgnoreCase));
    }

    private void OnSaveStatusChanged(object? sender, WorkspaceEvent<SaveStatus> e)
    {
        string owner = e.Workspace.OwnerSid;
        Server.Broadcast(
            ControlEvents.SaveStatusChanged,
            _ => e.Value,
            connection => string.Equals(connection.Caller?.UserSid, owner, StringComparison.OrdinalIgnoreCase));
    }

    private void OnWorkspaceOpened(object? sender, OwnerWorkspace workspace) => _ = RefreshRelayAsync(workspace.OwnerSid, workspace);
}
