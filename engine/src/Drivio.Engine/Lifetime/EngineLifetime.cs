using System.Globalization;
using Microsoft.Extensions.Logging;
using Drivio.Core.Capabilities;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Hosting;
using Drivio.Core.Policy;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Engine.Settings;

namespace Drivio.Engine.Runtime;

/// <summary>
/// The life cycle of the engine: the start checks in their fixed order, the ready state with its problems,
/// the machine facts, connectivity, the attached clients, the shutdown with its "saving" step, diagnostics.
/// </summary>
/// <remarks>
/// It also implements <see cref="IEngineClientTracking"/>: a host that serves several clients through this
/// engine (the control-channel server) tells it here that a client has gone. A client is identified by
/// <see cref="EngineClientInfo.ClientInstanceId"/> when it sends one, otherwise by its kind, process and name.
/// </remarks>
internal sealed class EngineLifetime : IEngineLifetime, IEngineClientTracking, IAsyncDisposable
{
    /// <summary>The optional parts this build of the engine contains.</summary>
    public const EngineFeatures BuildFeatures = EngineFeatures.BandwidthLimits | EngineFeatures.ProcessMonitoring
        | EngineFeatures.FileLock | EngineFeatures.QuickOperations | EngineFeatures.DeferredUpload
        | EngineFeatures.ProcessAccessRestriction | EngineFeatures.PersistentMetadata
        | EngineFeatures.CacheEncryption | EngineFeatures.ConfigurationExchange | EngineFeatures.AppLock;

    private const int MaxRecentErrors = 100;
    private readonly object _gate = new();
    private readonly object _policyTaskGate = new();
    private readonly Dictionary<Guid, EngineClientDescription> _clients = [];
    private readonly Queue<EngineError> _recentErrors = new();
    private readonly List<EngineError> _problems = [];
    private readonly TaskCompletionSource<EngineStatus> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _factsRefreshGate = new(1, 1);
    private readonly CancellationTokenSource _policyCancellation = new();
    private readonly EngineContext _engine;
    private readonly DriveManager _drives;
    private readonly IPowerEventSource? _power;
    private readonly Func<CancellationToken, Task<EngineError?>>? _loadSettings;
    private readonly Func<CancellationToken, Task>? _openLock;
    private readonly ILogger _logger;
    private EngineStatus _status;
    private Task<ShutdownResult>? _shutdown;
    private ITimer? _reprobeTimer;
    private bool? _internetHint;
    private ITimer? _statusTimer;
    private ITimer? _policyTimer;
    private IDisposable? _policyWatch;
    private Task _policyRefreshTask = Task.CompletedTask;
    private int _policyDirty;
    private int _policyRefreshRunning;
    private CancellationTokenSource _startCancellation = new();
    private Task _startTask = Task.CompletedTask;
    private int _disposed;

    public EngineLifetime(
        EngineContext engine,
        DriveManager drives,
        IPowerEventSource? power,
        Func<CancellationToken, Task<EngineError?>>? loadSettings,
        Func<CancellationToken, Task>? openLock)
    {
        _engine = engine;
        _drives = drives;
        _power = power;
        _loadSettings = loadSettings;
        _openLock = openLock;
        _logger = engine.LoggerFactory.CreateLogger<EngineLifetime>();
        DateTimeOffset now = engine.Time.GetUtcNow();
        Info = new EngineInfo
        {
            InstanceId = Guid.NewGuid(),
            ProductVersion = engine.ProductVersion,
            HostingMode = engine.InProcess ? EngineHostingMode.InProcess : EngineHostingMode.HostProcess,
            ProcessId = engine.Environment.ProcessId,
            SessionId = engine.Environment.SessionId,
            UserSid = engine.Environment.UserSid,
            UserName = engine.Environment.UserName,
            IsElevated = engine.Environment.IsElevated,
            StartedUtc = now,
            Paths = engine.Paths as AppPaths ?? AppPaths.Create(engine.Paths.DataRoot, engine.Paths.DefaultExportDirectory, engine.Paths.MachineDataRoot),
        };
        _status = new EngineStatus { State = EngineReadyState.Starting, Stage = EngineStartStage.CheckingDriver, AsOfUtc = now };

        _engine.Lock.Changed += OnLockChanged;
        _engine.Network.NetworkChanged += OnNetworkChanged;
        _engine.Notices.NoticeRaised += OnNoticeRaised;
        _engine.Broker.InteractionChanged += OnInteractionChanged;
        _drives.DrivesChanged += OnDrivesChanged;
        if (_power is not null)
        {
            _power.PowerChanged += OnPowerChanged;
        }
    }

    public EngineInfo? Info { get; }

    public EngineStatus Status
    {
        get
        {
            lock (_gate)
            {
                return _status;
            }
        }
    }

    public event EventHandler<EngineEventArgs<EngineStatus>>? StatusChanged;

    /// <summary>Records the display language a client reported (resolves "follow Windows"); <see langword="null"/> when not wired.</summary>
    public Func<string?, CancellationToken, ValueTask>? SetDisplayLanguage { get; init; }

    /// <summary>Starts the start checks in the background.</summary>
    public void Start()
    {
        StartPolicyWatch();
        _startTask = Task.Run(() => RunStartAsync(_startCancellation.Token));
    }

    /// <summary>Completes when the start checks and the connects at start have finished.</summary>
    public Task StartTask => _startTask;

    public async ValueTask<EngineHandshake> AttachAsync(EngineClientInfo client, CancellationToken cancellationToken)
    {
        EngineHandshake handshake = Attach(client, cancellationToken);
        if (handshake.Accepted && client.DisplayLanguage is { Length: > 0 } language && client.Kind != EngineClientKind.Service
            && SetDisplayLanguage is { } setLanguage)
        {
            // "Follow Windows" in the language setting resolves with the display language of the client's session (CR-053).
            try
            {
                await setLanguage(language, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
            {
                _logger.LogWarning(exception, "The display language of a client could not be applied.");
            }
        }

        return handshake;
    }

    private EngineHandshake Attach(EngineClientInfo client, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        cancellationToken.ThrowIfCancellationRequested();

        EngineInfo info = Info!;
        if (!EngineContract.IsCompatible(client.ProtocolVersion))
        {
            EngineError error = new()
            {
                Kind = EngineErrorKind.ProtocolVersionMismatch,
                Message = "The client speaks another protocol version.",
                Arguments =
                [
                    client.ProtocolVersion.ToString(CultureInfo.InvariantCulture),
                    EngineContract.ProtocolVersion.ToString(CultureInfo.InvariantCulture),
                    EngineContract.OldestCompatibleProtocolVersion.ToString(CultureInfo.InvariantCulture),
                ],
            };
            _engine.Notices.Raise(EngineNoticeKind.ProtocolVersionMismatch, arguments: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["client.version"] = client.ProductVersion,
                ["engine.version"] = info.ProductVersion,
            });
            return new EngineHandshake { Error = error, Engine = info };
        }

        Guid clientId = Guid.Empty;
        bool refused = false;
        lock (_gate)
        {
            PruneClients();
            EngineClientDescription? existing = FindClientLocked(client);
            if (existing is not null)
            {
                clientId = existing.ClientId;
                _clients[clientId] = existing with { Info = client };
            }
            else if (_clients.Count >= info.MaxClients)
            {
                refused = true;
            }
            else
            {
                clientId = Guid.NewGuid();
                _clients[clientId] = new EngineClientDescription
                {
                    ClientId = clientId,
                    Info = client,
                    AttachedUtc = _engine.Time.GetUtcNow(),
                };
            }
        }

        if (refused)
        {
            _engine.Notices.Raise(EngineNoticeKind.ClientLimitReached, arguments: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["limit"] = info.MaxClients.ToString(CultureInfo.InvariantCulture),
            });
            return new EngineHandshake
            {
                Error = new EngineError
                {
                    Kind = EngineErrorKind.TooManyClients,
                    Message = "The engine already serves its largest number of clients.",
                    Arguments = [info.MaxClients.ToString(CultureInfo.InvariantCulture)],
                },
                Engine = info,
            };
        }

        _logger.LogInformation("Client {Kind} {Name} attached.", client.Kind, client.Name);
        EngineStatus status = Publish(current => current);
        return new EngineHandshake { Engine = info, Status = status, ClientId = clientId };
    }

    /// <summary>The attached client a hello names again: by its instance id when it sends one, otherwise by kind, process and name.</summary>
    private EngineClientDescription? FindClientLocked(EngineClientInfo client)
    {
        if (client.ClientInstanceId is { } instance)
        {
            return _clients.Values.FirstOrDefault(entry => entry.Info.ClientInstanceId == instance);
        }

        return client.ProcessId != 0
            ? _clients.Values.FirstOrDefault(entry => entry.Info.ClientInstanceId is null && entry.Info.ProcessId == client.ProcessId
                && entry.Info.Kind == client.Kind && string.Equals(entry.Info.Name, client.Name, StringComparison.Ordinal))
            : null;
    }

    /// <summary>
    /// Forgets a client whose connection ended: it no longer counts against the client limit, its interaction
    /// handler and its activity subscriptions end, and interactions it was handling go back to waiting for
    /// another handler. Unknown and already detached clients are ignored.
    /// </summary>
    public async ValueTask DetachAsync(Guid clientId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (clientId == Guid.Empty)
        {
            return;
        }

        bool removed;
        lock (_gate)
        {
            removed = _clients.Remove(clientId);
        }

        int handlers = _engine.Broker.DetachClient(clientId);
        await _engine.Activity.DetachClientAsync(clientId).ConfigureAwait(false);
        if (removed || handlers > 0)
        {
            _logger.LogInformation("A client detached ({Handlers} interaction handler(s) ended).", handlers);
            Publish(current => current);
        }
    }

    public ValueTask<EngineStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Publish(current => current, raise: false));
    }

    public async ValueTask<EngineStatus> WaitUntilStartedAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_started.Task.IsCompleted)
        {
            return Status;
        }

        try
        {
            return timeout == Timeout.InfiniteTimeSpan
                ? await _started.Task.WaitAsync(cancellationToken).ConfigureAwait(false)
                : await _started.Task.WaitAsync(timeout, _engine.Time, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return Status;
        }
    }

    public async ValueTask<MachineFacts> RefreshMachineFactsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _factsRefreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            MachinePolicy? previousPolicy = _engine.Facts.Policy;
            MachineFacts facts = await GatherFactsAsync(cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                _problems.RemoveAll(problem => IsDriverProblem(problem.Kind));
                if (DriverProblem(facts) is { } problem)
                {
                    _problems.Insert(0, problem);
                }
            }

            _engine.SetFacts(facts);
            if (!ReferenceEquals(previousPolicy, facts.Policy))
            {
                if (_engine.Settings is SettingsService settings)
                {
                    await settings.ApplyMachinePolicyAsync(facts.Policy, cancellationToken).ConfigureAwait(false);
                }

                await _drives.ApplyMachinePolicyAsync(facts.Policy, cancellationToken).ConfigureAwait(false);
            }

            _drives.OnFactsChanged();
            Publish(current => current with
            {
                Facts = facts,
                State = current.State is EngineReadyState.Ready or EngineReadyState.Blocked ? ReadyState() : current.State,
            });
            return facts;
        }
        finally
        {
            _factsRefreshGate.Release();
        }
    }

    public async ValueTask<ShutdownResult> ShutdownAsync(ShutdownRequest? request, IProgress<ShutdownProgress>? progress, CancellationToken cancellationToken)
    {
        request ??= new ShutdownRequest();
        Task<ShutdownResult>? running;
        lock (_gate)
        {
            running = _shutdown;
        }

        if (running is not null)
        {
            ShutdownResult earlier = await running.ConfigureAwait(false);
            return earlier.HasStopped ? earlier with { Outcome = ShutdownOutcome.AlreadyShuttingDown } : await ShutdownAsync(request, progress, cancellationToken).ConfigureAwait(false);
        }

        if (!request.Force)
        {
            DisconnectCheck check = await _drives.CanDisconnectAsync(null, cancellationToken).ConfigureAwait(false);
            List<Guid> inUse = [.. check.Drives.Where(drive => !drive.HasNoOpenFiles).Select(drive => drive.DriveId)];
            if (inUse.Count > 0)
            {
                return new ShutdownResult { Outcome = ShutdownOutcome.Refused, DrivesInUse = inUse };
            }
        }

        var completion = new TaskCompletionSource<ShutdownResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_shutdown is not null)
            {
                running = _shutdown;
            }
            else
            {
                _shutdown = completion.Task;
            }
        }

        if (running is not null)
        {
            return (await running.ConfigureAwait(false)) with { Outcome = ShutdownOutcome.AlreadyShuttingDown };
        }

        ShutdownResult result;
        try
        {
            result = await RunShutdownAsync(request, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "The shutdown failed.");
            result = new ShutdownResult
            {
                Outcome = ShutdownOutcome.CompletedWithErrors,
                Error = EngineError.Create(EngineErrorKind.Internal, exception.Message),
            };
            Publish(current => current with { State = EngineReadyState.Stopped });
        }

        if (!result.HasStopped)
        {
            lock (_gate)
            {
                _shutdown = null;
            }
        }

        completion.TrySetResult(result);
        return result;
    }

    public ValueTask<EngineDiagnostics> GetDiagnosticsAsync(DiagnosticsRequest? request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        request ??= DiagnosticsRequest.Full;
        DateTimeOffset now = _engine.Time.GetUtcNow();
        (long workingSet, long managed, int threads, int handles) = _engine.Environment.GetResourceFigures();

        List<DriveDiagnostics> drives = [];
        if (request.IncludeDrives)
        {
            foreach (DriveRuntime runtime in _drives.GetOrderedRuntimes())
            {
                DriveSnapshot snapshot = runtime.Snapshot();
                MountStatistics? statistics = null;
                if (runtime.Connection is { IsLive: true } connection)
                {
                    try
                    {
                        statistics = connection.Mounted.GetStatistics();
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        _logger.LogDebug(exception, "The mount statistics of drive {DriveId} could not be read.", runtime.Id);
                    }
                }

                drives.Add(new DriveDiagnostics
                {
                    DriveId = runtime.Id,
                    Name = snapshot.Definition.Name,
                    StorageKey = snapshot.Definition.StorageKey,
                    State = snapshot.Status.State,
                    ConnectedSinceUtc = snapshot.Status.ConnectedSinceUtc,
                    ReconnectCount = runtime.ReconnectCount,
                    Mount = statistics,
                    Transfers = snapshot.Status.Transfers,
                    LastError = runtime.LastError,
                });
            }
        }

        List<EngineClientDescription> clients;
        List<EngineError> errors;
        lock (_gate)
        {
            bool handler = _engine.Broker.HasHandler;
            clients = request.IncludeClients ? [.. _clients.Values.Select(client => client with { HasInteractionHandler = handler })] : [];
            errors = request.MaxRecentErrors > 0 ? [.. _recentErrors.Reverse().Take(request.MaxRecentErrors)] : [];
        }

        return ValueTask.FromResult(new EngineDiagnostics
        {
            Engine = Info!,
            Status = Status,
            CapturedUtc = now,
            Uptime = now - Info!.StartedUtc,
            WorkingSetBytes = workingSet,
            ManagedMemoryBytes = managed,
            ThreadCount = threads,
            HandleCount = handles,
            LogLevel = _engine.CurrentSettings.Logging.Level,
            PendingInteractions = _engine.Broker.PendingCount,
            Drives = drives,
            Clients = clients,
            RecentErrors = errors,
        });
    }

    public ValueTask<EnginePing> PingAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new EnginePing(_engine.Time.GetUtcNow(), Info!.InstanceId, Status.State));
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _startCancellation.CancelAsync().ConfigureAwait(false);
        _policyWatch?.Dispose();
        _policyTimer?.Dispose();
        await _policyCancellation.CancelAsync().ConfigureAwait(false);
        try
        {
            await _startTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        _startCancellation.Dispose();
        Task policyRefresh;
        lock (_policyTaskGate)
        {
            policyRefresh = _policyRefreshTask;
        }

        try
        {
            await policyRefresh.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        _policyCancellation.Dispose();
        _reprobeTimer?.Dispose();
        _statusTimer?.Dispose();
        _engine.Lock.Changed -= OnLockChanged;
        _engine.Network.NetworkChanged -= OnNetworkChanged;
        _engine.Notices.NoticeRaised -= OnNoticeRaised;
        _engine.Broker.InteractionChanged -= OnInteractionChanged;
        _drives.DrivesChanged -= OnDrivesChanged;
        if (_power is not null)
        {
            _power.PowerChanged -= OnPowerChanged;
        }
    }

    // ------------------------------------------------------------------ start

    private async Task RunStartAsync(CancellationToken cancellationToken)
    {
        try
        {
            // 1. The driver: nothing can be mounted without it, and the check depends on nothing else.
            SetStage(EngineStartStage.CheckingDriver);
            MachineFacts facts = await GatherFactsAsync(cancellationToken).ConfigureAwait(false);
            _engine.SetFacts(facts);
            if (DriverProblem(facts) is { } driverProblem)
            {
                AddProblem(driverProblem);
                _engine.Notices.RaiseVolume(EngineNotification.Create(EngineNotificationKind.DriverProblem, null, _engine.Time) with
                {
                    Actions = NotificationActions.FixDriver,
                });
            }

            Publish(current => current with { Facts = facts });
            _logger.LogInformation("Start check 1: driver {State} {Version}.", facts.Driver, facts.DriverVersion);

            // 2. The configuration: the cache root is a setting.
            SetStage(EngineStartStage.LoadingConfiguration);
            if (_loadSettings is not null && await _loadSettings(cancellationToken).ConfigureAwait(false) is { } settingsProblem)
            {
                AddProblem(settingsProblem);
            }

            await LoadDrivesAsync(cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Start check 2: configuration loaded.");

            // 3. The cache.
            SetStage(EngineStartStage.PreparingCache);
            PrepareCache();
            _logger.LogInformation("Start check 3: cache prepared.");

            // 4. The secret store, which the drives need before they connect.
            SetStage(EngineStartStage.OpeningSecretStore);
            OpenSecretStore();
            if (_openLock is not null)
            {
                await _openLock(cancellationToken).ConfigureAwait(false);
                Publish(current => current);
            }

            _logger.LogInformation("Start check 4: secret store and application lock opened.");

            // 5. Leftovers of an earlier run.
            SetStage(EngineStartStage.CleaningStaleMounts);
            await CleanStaleMountsAsync(facts, cancellationToken).ConfigureAwait(false);

            ProbeConnectivity();
            _drives.StartAutomation();
            Publish(current => current with { State = ReadyState(), Stage = EngineStartStage.ConnectingDrives });
            _started.TrySetResult(Status);

            // 6. The drives marked "connect at program start" (not with --no-autoconnect).
            if (_engine.NoAutoConnect)
            {
                _logger.LogInformation("Start check 6: the drives marked to connect at program start are left disconnected (no auto-connect).");
            }
            else if (Status.State == EngineReadyState.Ready)
            {
                await _drives.ConnectAtStartAsync(cancellationToken).ConfigureAwait(false);
            }

            Publish(current => current with { Stage = EngineStartStage.Completed });
            _logger.LogInformation("The engine has started: {State}.", Status.State);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _drives.MarkLoaded();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "The engine start failed.");
            AddProblem(EngineError.Create(EngineErrorKind.Internal, exception.Message));
            _drives.MarkLoaded();
            Publish(current => current with { State = EngineReadyState.Blocked });
        }
        finally
        {
            _started.TrySetResult(Status);
            SchedulePolicyRefresh();
        }
    }

    private void StartPolicyWatch()
    {
        if (_engine.PolicySource is not ProgramDataMachinePolicySource source)
        {
            return;
        }

        try
        {
            _policyTimer = _engine.Time.CreateTimer(_ => OnPolicyTimer(), null,
                Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _policyWatch = source.Watch(OnPolicyFileChanged);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The machine policy could not be watched; refresh machine facts to reload it.");
        }
    }

    private void OnPolicyFileChanged()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref _policyDirty, 1);
        SchedulePolicyRefresh();
    }

    private void SchedulePolicyRefresh()
    {
        if (_started.Task.IsCompleted && Volatile.Read(ref _policyDirty) != 0 && Volatile.Read(ref _disposed) == 0)
        {
            try
            {
                _policyTimer?.Change(TimeSpan.FromMilliseconds(250), Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
            {
            }
        }
    }

    private void OnPolicyTimer()
    {
        lock (_policyTaskGate)
        {
            if (Volatile.Read(ref _disposed) != 0 || Interlocked.CompareExchange(ref _policyRefreshRunning, 1, 0) != 0)
            {
                return;
            }

            _policyRefreshTask = Task.Run(RefreshWatchedPolicyAsync);
        }
    }

    private async Task RefreshWatchedPolicyAsync()
    {
        try
        {
            await _startTask.ConfigureAwait(false);
            if (Interlocked.Exchange(ref _policyDirty, 0) != 0)
            {
                await RefreshMachineFactsAsync(_policyCancellation.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_policyCancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The changed machine policy could not be applied.");
        }
        finally
        {
            Interlocked.Exchange(ref _policyRefreshRunning, 0);
            SchedulePolicyRefresh();
        }
    }

    private async Task LoadDrivesAsync(CancellationToken cancellationToken)
    {
        try
        {
            DriveStoreLoadResult result = await _drives.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (result.Error is { } error)
            {
                // A document of a newer build must not be overwritten: nothing connects until it is resolved.
                // An unreadable document was set aside by the store; the engine goes on with what it recovered.
                if (error.Kind == StoreErrorKind.SchemaTooNew)
                {
                    AddProblem(EngineError.FromStore(error));
                }
                else
                {
                    RecordError(EngineError.FromStore(error));
                }

                if (result.Source is StoreLoadSource.Backup or StoreLoadSource.Empty)
                {
                    _engine.Notices.Raise(EngineNoticeKind.ConfigurationRecovered, arguments: new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["document"] = "drives",
                    });
                }
            }
        }
        finally
        {
            _drives.MarkLoaded();
        }
    }

    private void PrepareCache()
    {
        string root = _engine.Paths.GetCacheRoot(_engine.CurrentSettings.Cache.Folder);
        try
        {
            Directory.CreateDirectory(root);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            _logger.LogError(exception, "The cache folder cannot be used.");
            AddProblem(EngineError.Create(EngineErrorKind.CacheFailure, exception.Message));
        }
    }

    private void OpenSecretStore()
    {
        try
        {
            _ = _engine.Secrets.GetKeys(SecretScope.Application);
            _drives.PrepareSecrets();
        }
        catch (SecretStoreException exception)
        {
            _logger.LogError(exception, "The secret store cannot be used.");
            AddProblem(EngineError.Create(
                exception.Kind == SecretStoreErrorKind.ProtectionUnavailable ? EngineErrorKind.SecretStoreUnavailable : EngineErrorKind.SecretStoreFailed,
                exception.Message));
        }
    }

    private async Task CleanStaleMountsAsync(MachineFacts facts, CancellationToken cancellationToken)
    {
        if (facts.Driver != DriverState.Ready)
        {
            return;
        }

        try
        {
            StaleMountCleanupResult cleanup = await _engine.Mounter.CleanupStaleMountsAsync(cancellationToken).ConfigureAwait(false);
            if (cleanup.RemovedLetters.Count > 0 || cleanup.RemovedFolders.Count > 0 || cleanup.Failures.Count > 0)
            {
                _logger.LogInformation(
                    "Start check 5: {Letters} stale letters and {Folders} stale folders removed, {Failures} could not be removed.",
                    cleanup.RemovedLetters.Count, cleanup.RemovedFolders.Count, cleanup.Failures.Count);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Leftovers of an earlier run could not be removed.");
        }
    }

    private async Task<MachineFacts> GatherFactsAsync(CancellationToken cancellationToken)
    {
        MachineFacts facts = new MachineFacts
        {
            IsElevated = _engine.Environment.IsElevated,
            ServiceAvailable = false,
            ShellExtensionRegistered = IsShellExtensionRegistered(),
            FileEncryptionAvailable = CacheEncryptionSupport.IsAvailable(
                _engine.Paths.GetCacheRoot(_engine.CurrentSettings.Cache.Folder)),
            Features = BuildFeatures,
            GatheredUtc = _engine.Time.GetUtcNow(),
        }.WithProviders(_engine.Providers);

        try
        {
            MounterCapabilities capabilities = await _engine.Mounter.GetCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
            facts = facts.WithMounter(capabilities);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            _logger.LogError(exception, "The mounter could not report what it can do.");
            facts = facts with { Driver = DriverState.Unusable };
        }

        if (_engine.ServiceFacts is { } serviceFacts)
        {
            // What the machine-wide service adds: its presence and the public mount kinds it can make (CR-131).
            try
            {
                facts = serviceFacts(facts);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogWarning(exception, "The machine-wide service's facts could not be added.");
            }
        }

        // A missing file explicitly removes the policy. A malformed or untrusted replacement keeps the last
        // valid policy in force and warns the user, so an interrupted save cannot silently remove restrictions.
        try
        {
            if (_engine.PolicySource is ProgramDataMachinePolicySource fileSource)
            {
                MachinePolicyRead read = fileSource.Read();
                facts = facts.WithPolicy(read.Ignored ? _engine.Facts.Policy : read.Policy);
                if (read.Ignored)
                {
                    _engine.Notices.Raise(EngineNoticeKind.MachinePolicyIgnored,
                        repeatKey: EngineNotice.GetMessageKey(EngineNoticeKind.MachinePolicyIgnored));
                }
                else
                {
                    _engine.Notices.ClearRepeat(EngineNotice.GetMessageKey(EngineNoticeKind.MachinePolicyIgnored));
                }
            }
            else
            {
                facts = facts.WithPolicy(_engine.PolicySource.Load());
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            facts = facts.WithPolicy(_engine.Facts.Policy);
            _logger.LogWarning(exception, "The machine policy could not be loaded; the last valid policy remains in force.");
            _engine.Notices.Raise(EngineNoticeKind.MachinePolicyIgnored,
                repeatKey: EngineNotice.GetMessageKey(EngineNoticeKind.MachinePolicyIgnored));
        }

        return facts;
    }

    private bool IsShellExtensionRegistered()
    {
        if (_engine.ShellExtensionRegistered is not { } probe)
        {
            return false;
        }

        try
        {
            return probe();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogDebug(exception, "Whether the Explorer extension is registered could not be read.");
            return false;
        }
    }

    private static EngineError? DriverProblem(MachineFacts facts) => facts.Driver switch
    {
        DriverState.Ready => null,
        DriverState.NotInstalled => EngineError.Create(EngineErrorKind.DriverNotInstalled, "The file-system driver is not installed."),
        DriverState.VersionUnsupported => EngineError.Create(EngineErrorKind.DriverVersionUnsupported, "The file-system driver is too old.") with
        {
            Arguments = [facts.DriverVersion?.ToString() ?? string.Empty],
        },
        DriverState.RebootRequired => EngineError.Create(EngineErrorKind.DriverRebootRequired, "Windows must restart before the driver works."),
        _ => EngineError.Create(EngineErrorKind.DriverFailure, "The file-system driver cannot be used."),
    };

    private static bool IsDriverProblem(EngineErrorKind kind) => kind is EngineErrorKind.DriverNotInstalled
        or EngineErrorKind.DriverVersionUnsupported or EngineErrorKind.DriverRebootRequired or EngineErrorKind.DriverFailure;

    /// <summary>The problem every connect meets right now, or <see langword="null"/>.</summary>
    public EngineError? GetBlockingProblem()
    {
        lock (_gate)
        {
            return _problems.Count > 0 ? _problems[0] : null;
        }
    }

    private void AddProblem(EngineError problem)
    {
        lock (_gate)
        {
            _problems.Add(problem);
        }

        Publish(current => current);
    }

    private EngineReadyState ReadyState()
    {
        lock (_gate)
        {
            return _problems.Count > 0 ? EngineReadyState.Blocked : EngineReadyState.Ready;
        }
    }

    private void SetStage(EngineStartStage stage) => Publish(current => current with { Stage = stage });

    // ------------------------------------------------------------------ shutdown

    private async Task<ShutdownResult> RunShutdownAsync(ShutdownRequest request, IProgress<ShutdownProgress>? progress, CancellationToken cancellationToken)
    {
        bool sessionEnding = request.Reason is ShutdownReason.SessionEnding or ShutdownReason.SystemShutdown;
        EngineReadyState before = Status.State;
        _drives.SetStopping(true);
        Publish(current => current with { State = EngineReadyState.ShuttingDown });
        _logger.LogInformation("The engine stops ({Reason}).", request.Reason);

        IReadOnlyList<DriveRuntime> drives = _drives.GetOrderedRuntimes();
        if (request.PendingUploads == PendingUploadHandling.Wait && _drives.HasPendingUploads())
        {
            progress?.Report(new ShutdownProgress(ShutdownStage.SavingPendingUploads, DrivesRemaining: _drives.ActiveConnectionCount));
            SaveReason reason = sessionEnding ? SaveReason.SessionEnding : SaveReason.Exit;
            DateTimeOffset deadline = _engine.Time.GetUtcNow() + (request.FlushTimeout ?? _engine.Tuning.ShutdownFlushAllowance);
            void OnSave(object? sender, EngineEventArgs<SaveStatus> e) =>
                progress?.Report(new ShutdownProgress(ShutdownStage.SavingPendingUploads, e.Data.Drives.Count, e.Data.PendingUploads, e.Data.PendingBytes));
            _engine.Saves.SaveStatusChanged += OnSave;
            SaveOutcome[] outcomes;
            try
            {
                outcomes = await Task.WhenAll(drives.Select(drive => drive.SaveForShutdownAsync(reason, deadline, canCancel: !sessionEnding, cancellationToken))).ConfigureAwait(false);
            }
            finally
            {
                _engine.Saves.SaveStatusChanged -= OnSave;
            }

            if (outcomes.Contains(SaveOutcome.Cancelled) && !sessionEnding)
            {
                _engine.Saves.Resolve(SaveDecision.Cancel, null);
                foreach (DriveRuntime drive in drives)
                {
                    await drive.CancelAsync(CancellationToken.None).ConfigureAwait(false);
                }

                _drives.SetStopping(false);
                Publish(current => current with { State = before });
                _logger.LogInformation("The shutdown was called off while saving.");
                return new ShutdownResult { Outcome = ShutdownOutcome.Cancelled };
            }
        }

        int pendingLeft = 0;
        long pendingBytesLeft = 0;
        foreach (DriveRuntime drive in drives)
        {
            if (drive.BuildDisconnectCheck() is { } check)
            {
                pendingLeft += check.PendingUploads;
                pendingBytesLeft += check.PendingUploadBytes;
            }
        }

        progress?.Report(new ShutdownProgress(ShutdownStage.DisconnectingDrives, _drives.ActiveConnectionCount, pendingLeft, pendingBytesLeft));
        _engine.Broker.Stop();
        EngineError? firstError = null;
        using (var limiter = new SemaphoreSlim(Math.Max(1, _engine.Tuning.DisconnectParallelism)))
        {
            await Task.WhenAll(drives.Select(async drive =>
            {
                await limiter.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    DriveOperationResult result = await drive.ShutdownAsync(sessionEnding).ConfigureAwait(false);
                    if (!result.Succeeded)
                    {
                        Interlocked.CompareExchange(ref firstError, result.Error, null);
                    }
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    _logger.LogError(exception, "Drive {DriveId} could not be taken away cleanly.", drive.Id);
                    Interlocked.CompareExchange(ref firstError, EngineError.FromException(exception, drive.Id), null);
                }
                finally
                {
                    limiter.Release();
                }
            })).ConfigureAwait(false);
        }

        progress?.Report(new ShutdownProgress(ShutdownStage.FlushingStores));
        progress?.Report(new ShutdownProgress(ShutdownStage.Stopping));
        _drives.StopAutomation();
        _reprobeTimer?.Dispose();
        _reprobeTimer = null;
        await _startCancellation.CancelAsync().ConfigureAwait(false);
        Publish(current => current with { State = EngineReadyState.Stopped });
        progress?.Report(new ShutdownProgress(ShutdownStage.Completed));
        _logger.LogInformation("The engine has stopped; {Count} changes are left for the next connection.", pendingLeft);

        return new ShutdownResult
        {
            Outcome = firstError is not null
                ? ShutdownOutcome.CompletedWithErrors
                : pendingLeft > 0 ? ShutdownOutcome.CompletedWithPendingUploads : ShutdownOutcome.Completed,
            PendingUploadsLeft = pendingLeft,
            PendingUploadBytesLeft = pendingBytesLeft,
            Error = firstError,
        };
    }

    // ------------------------------------------------------------------ connectivity, power, lock

    private void ProbeConnectivity()
    {
        bool available = _engine.Network.IsNetworkAvailable();
        bool? internetHint = _engine.Network.IsInternetAvailable();
        ConnectivityState state = available ? ConnectivityState.Online : ConnectivityState.Offline;
        ConnectivityState previous = Status.Connectivity;
        bool internetRestored = _internetHint is false && internetHint is true;
        _internetHint = internetHint;
        if (previous != state)
        {
            DateTimeOffset now = _engine.Time.GetUtcNow();
            Publish(current => current with { Connectivity = state, ConnectivityChangedUtc = now });
            if (previous != ConnectivityState.Unknown)
            {
                _engine.Notices.Raise(available ? EngineNoticeKind.ConnectivityRestored : EngineNoticeKind.ConnectivityLost,
                    repeatKey: available ? null : EngineNotice.GetMessageKey(EngineNoticeKind.ConnectivityLost));
                if (available)
                {
                    _engine.Notices.ClearRepeat(EngineNotice.GetMessageKey(EngineNoticeKind.ConnectivityLost));
                }
            }

            _logger.LogInformation("Network connectivity: {State}.", state);
        }

        if (previous != state || internetRestored)
        {
            _drives.OnNetworkChanged(available);
        }

        ArmReprobe(state, internetHint);
    }

    private void ArmReprobe(ConnectivityState state, bool? internetHint)
    {
        _reprobeTimer?.Dispose();
        _reprobeTimer = null;
        if ((state == ConnectivityState.Offline || internetHint is false) && Volatile.Read(ref _disposed) == 0)
        {
            TimeSpan interval = _engine.Tuning.ConnectivityReprobeInterval;
            _reprobeTimer = _engine.Time.CreateTimer(_ => SafeProbe(), null, interval, Timeout.InfiniteTimeSpan);
        }
    }

    private void SafeProbe()
    {
        try
        {
            ProbeConnectivity();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "The connectivity probe failed.");
        }
    }

    private void OnNetworkChanged(object? sender, EventArgs e)
    {
        if (Status.State is EngineReadyState.Ready or EngineReadyState.Blocked)
        {
            SafeProbe();
        }
    }

    private void OnPowerChanged(object? sender, PowerTransition transition)
    {
        if (transition != PowerTransition.Resumed || Status.State is not (EngineReadyState.Ready or EngineReadyState.Blocked))
        {
            return;
        }

        _logger.LogInformation("The machine resumed; connections are checked again.");
        SafeProbe();
        _ = _drives.OnResumedAsync().ContinueWith(
            task => _logger.LogError(task.Exception, "Re-checking the drives after resume failed."),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    private void OnLockChanged(object? sender, AppLockChangedEventArgs e)
    {
        Publish(current => current with { LockState = e.Current.State });
        _drives.OnLockChanged(e.Previous, e.Current);
    }

    private void OnNoticeRaised(object? sender, EngineEventArgs<EngineNotice> e)
    {
        if (e.Data.Error is { } error)
        {
            RecordError(error);
        }
    }

    private void OnInteractionChanged(object? sender, EngineEventArgs<InteractionStatus> e)
    {
        if (e.Data.Request.DriveId is { } driveId && _drives.Find(driveId) is { } runtime)
        {
            runtime.OnInteractionChanged(e.Data);
        }

        bool handler = _engine.Broker.HasHandler;
        if (Status.HasInteractionHandler != handler)
        {
            Publish(current => current with { HasInteractionHandler = handler });
        }
    }

    /// <summary>Records a failure for the diagnostics.</summary>
    public void RecordError(EngineError error)
    {
        lock (_gate)
        {
            _recentErrors.Enqueue(error.OccurredUtc is null ? error with { OccurredUtc = _engine.Time.GetUtcNow() } : error);
            while (_recentErrors.Count > MaxRecentErrors)
            {
                _recentErrors.Dequeue();
            }
        }
    }

    private void OnDrivesChanged(object? sender, EventArgs e)
    {
        lock (_gate)
        {
            if (_statusTimer is not null || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _statusTimer = _engine.Time.CreateTimer(_ => OnStatusTimer(), null, _engine.Tuning.StatusCounterInterval, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnStatusTimer()
    {
        lock (_gate)
        {
            _statusTimer?.Dispose();
            _statusTimer = null;
        }

        Publish(current => current);
    }

    private EngineStatus Publish(Func<EngineStatus, EngineStatus> change, bool raise = true)
    {
        // Gathered before the lock: these sources raise events of their own and must never wait for this lock.
        IReadOnlyList<DriveRuntime> drives = _drives.GetOrderedRuntimes();
        int driveCount = drives.Count;
        int connectedCount = drives.Count(drive => drive.Status.State == DriveState.Connected);
        AppLockState lockState = _engine.Lock.State;
        bool hasHandler = _engine.Broker.HasHandler;
        bool isSaving = _engine.Saves.Current.IsSaving;

        EngineStatus status;
        lock (_gate)
        {
            PruneClients();
            _engine.Broker.SetSoleClient(_clients.Count == 1 ? _clients.Keys.First() : null);
            EngineStatus updated = change(_status) with
            {
                Problems = [.. _problems],
                LockState = lockState,
                ConnectedClients = _clients.Count,
                HasInteractionHandler = hasHandler,
                DriveCount = driveCount,
                ConnectedDriveCount = connectedCount,
                IsSaving = isSaving,
            };

            bool changed = !Equivalent(updated, _status);
            _status = updated with { AsOfUtc = changed ? _engine.Time.GetUtcNow() : _status.AsOfUtc };
            status = _status;
            if (changed && raise)
            {
                RaiseLocked(status);
            }
        }

        return status;
    }

    private static bool Equivalent(EngineStatus a, EngineStatus b) =>
        a with { AsOfUtc = default, Problems = [] } == b with { AsOfUtc = default, Problems = [] }
        && a.Problems.SequenceEqual(b.Problems);

    private void PruneClients()
    {
        foreach (Guid id in _clients.Values
            .Where(client => client.Info.ProcessId != 0 && client.Info.ProcessId != _engine.Environment.ProcessId
                && !_engine.Environment.IsProcessAlive(client.Info.ProcessId))
            .Select(client => client.ClientId)
            .ToList())
        {
            _clients.Remove(id);
        }
    }

    private void RaiseLocked(EngineStatus status)
    {
        EventHandler<EngineEventArgs<EngineStatus>>? handler = StatusChanged;
        if (handler is null)
        {
            return;
        }

        var args = new EngineEventArgs<EngineStatus>(status);
        foreach (EventHandler<EngineEventArgs<EngineStatus>> single in handler.GetInvocationList().Cast<EventHandler<EngineEventArgs<EngineStatus>>>())
        {
            try
            {
                single(this, args);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogError(exception, "A status handler failed.");
            }
        }
    }
}
