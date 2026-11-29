using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Drivio.Core.Capabilities;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Core.Storage;
using Drivio.Testing.Storage;
using Drivio.Testing.Stores;

namespace Drivio.Testing.Engine;

/// <summary>
/// An in-memory implementation of the whole engine surface (<see cref="IDrivioEngine"/> and every service
/// it aggregates) for user-interface development and tests: drives are stored, connected, disconnected and
/// removed with the state transitions, events and errors the contracts document; every drive's storage is an
/// <see cref="InMemoryStore"/>; settings, the application lock, export and import, activity, notices and
/// interactions all work. Nothing is mounted and nothing touches the disk or the network.
/// </summary>
/// <remarks>
/// <para><b>Pace.</b> With the default options every operation completes at once but still passes, and
/// announces, every intermediate state. <see cref="FakeEngineOptions.StepDelay"/> and the other durations
/// slow it down on the engine's clock, so that a test with a manual clock can look at each state.</para>
/// <para><b>Scripting.</b> The members under "simulation" make things happen that the engine surface cannot
/// ask for: a failing connect, a lost connection, programs with open files, pending uploads, transfers,
/// notices, cached files. Storage-level faults are set on the drive's store (<see cref="GetStore"/>).</para>
/// <para><b>Events.</b> Every event is raised synchronously, in the order of the changes, before the result
/// of the operation that caused it is returned, under the engine's ordering lock: a handler may call back
/// into the engine on its own thread, but must not wait for work of another thread. A handler that throws is
/// logged and recorded in <see cref="HandlerFailures"/>; it does not disturb the operation.</para>
/// </remarks>
public sealed partial class FakeDrivioEngine : IDrivioEngine
{
    /// <summary>The product version the fake engine reports.</summary>
    public const string ProductVersion = "0.1.0-fake";

    private readonly object _gate = new();
    private readonly Dictionary<Guid, DriveEntry> _drives = [];
    private readonly List<DriveChange> _driveChanges = [];
    private readonly List<Exception> _handlerFailures = [];
    private readonly ILogger _logger;
    private readonly LifetimeService _lifetime;
    private readonly DriveManager _driveManager;
    private readonly SettingsService _settings;
    private readonly LockService _lock;
    private readonly TransferService _transfer;
    private readonly ActivityService _activity;
    private readonly NotificationService _notifications;
    private readonly InteractionBroker _interactions;
    private readonly CacheService _cache;
    private readonly ItemService _items;
    private long _driveSequence;
    private bool _disposed;

    /// <summary>Creates an engine with the given behaviour and starting state.</summary>
    /// <param name="options">The behaviour; <see langword="null"/> for the defaults.</param>
    public FakeDrivioEngine(FakeEngineOptions? options = null)
    {
        Options = options ?? new FakeEngineOptions();
        Clock = Options.Clock ?? TimeProvider.System;
        _logger = Options.Logger ?? NullLogger.Instance;
        StorageFactory = new InMemoryProviderFactory(personality: Options.Personality, clock: Clock);
        DriveStore = new InMemoryDriveStore(Options.Drives, Clock);
        SettingsStore = new InMemorySettingsStore(Options.Settings, Clock);
        Secrets = new InMemorySecretStore();

        _lifetime = new LifetimeService(this);
        _driveManager = new DriveManager(this);
        _settings = new SettingsService(this, Options.Settings ?? AppSettings.Default);
        _lock = new LockService(this, Options.Pin);
        _transfer = new TransferService(this);
        _activity = new ActivityService(this);
        _notifications = new NotificationService(this);
        _interactions = new InteractionBroker(this);
        _cache = new CacheService(this);
        _items = new ItemService(this);

        DateTimeOffset now = Clock.GetUtcNow();
        int order = 0;
        foreach (DriveDefinition definition in Options.Drives.OrderBy(drive => drive.Order).ThenBy(drive => drive.CreatedUtc))
        {
            _drives[definition.Id] = new DriveEntry(definition with { Order = order++ }, DriveStatus.Disconnected(definition.Id, now));
        }

        _lifetime.Initialize();
    }

    /// <summary>A machine on which everything is possible: driver ready, service and integration present, every provider family implemented, every engine feature built.</summary>
    public static MachineFacts CapableMachine { get; } = new()
    {
        Driver = DriverState.Ready,
        DriverVersion = new Version(2, 2),
        ServiceAvailable = true,
        ShellExtensionRegistered = true,
        FileEncryptionAvailable = true,
        ImplementedFamilies = StorageCatalog.Families,
        ImplementedStorageKeys = [.. StorageCatalog.All.Select(entry => entry.Key)],
        Features = EngineFeatures.BandwidthLimits | EngineFeatures.ProcessMonitoring | EngineFeatures.FileLock
            | EngineFeatures.QuickOperations | EngineFeatures.ProcessAccessRestriction | EngineFeatures.PersistentMetadata
            | EngineFeatures.DeferredUpload | EngineFeatures.ConfigurationExchange | EngineFeatures.CacheEncryption
            | EngineFeatures.AppLock,
    };

    /// <summary>The behaviour the engine was created with.</summary>
    public FakeEngineOptions Options { get; }

    /// <summary>The engine's clock.</summary>
    public TimeProvider Clock { get; }

    /// <summary>Where the drive definitions are stored; its fault switches make saves fail.</summary>
    public InMemoryDriveStore DriveStore { get; }

    /// <summary>Where the settings are stored; its fault switches make saves fail.</summary>
    public InMemorySettingsStore SettingsStore { get; }

    /// <summary>Where every secret goes; tests can see what was stored and make the store fail.</summary>
    public InMemorySecretStore Secrets { get; }

    /// <summary>The factory whose stores hold the drives' remote content.</summary>
    public InMemoryProviderFactory StorageFactory { get; }

    /// <summary>The "files" written by export and read by import, by absolute path (no disk is touched).</summary>
    public ConcurrentDictionary<string, byte[]> Files { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every drive change raised so far, in order.</summary>
    public IReadOnlyList<DriveChange> DriveChanges
    {
        get
        {
            lock (_gate)
            {
                return [.. _driveChanges];
            }
        }
    }

    /// <summary>Exceptions thrown by event handlers (and ignored by the engine), in order.</summary>
    public IReadOnlyList<Exception> HandlerFailures
    {
        get
        {
            lock (_gate)
            {
                return [.. _handlerFailures];
            }
        }
    }

    /// <summary>The drives "opened in the file manager", in order.</summary>
    public IReadOnlyList<(Guid DriveId, OpenInFileManagerRequest? Request)> OpenedInFileManager => _driveManager.Opened;

    /// <inheritdoc />
    public IEngineLifetime Lifetime => _lifetime;

    /// <inheritdoc />
    public IDriveManager Drives => _driveManager;

    /// <inheritdoc />
    public IEngineSettingsService Settings => _settings;

    /// <inheritdoc />
    public IAppLockService Lock => _lock;

    /// <inheritdoc />
    public IConfigTransferService Transfer => _transfer;

    /// <inheritdoc />
    public IActivityService Activity => _activity;

    /// <inheritdoc />
    public INotificationSource Notifications => _notifications;

    /// <inheritdoc />
    public IInteractionBroker Interactions => _interactions;

    /// <inheritdoc />
    public ICacheMaintenance Cache => _cache;

    /// <inheritdoc />
    public IDriveItemService Items => _items;

    internal object Gate => _gate;

    internal DateTimeOffset Now => Clock.GetUtcNow();

    internal ILogger Logger => _logger;

    internal LifetimeService LifetimeImpl => _lifetime;

    internal DriveManager DriveManagerImpl => _driveManager;

    internal SettingsService SettingsImpl => _settings;

    internal LockService LockImpl => _lock;

    internal ActivityService ActivityImpl => _activity;

    internal NotificationService NotificationsImpl => _notifications;

    internal InteractionBroker InteractionsImpl => _interactions;

    internal Dictionary<Guid, DriveEntry> DriveEntries => _drives;

    /// <summary>Stops the engine as a shutdown that leaves pending uploads for later would.</summary>
    /// <returns>A task.</returns>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_lifetime.Status.State != EngineReadyState.Stopped)
        {
            await _lifetime.ShutdownAsync(
                new ShutdownRequest { PendingUploads = PendingUploadHandling.LeaveForLater, Force = true, Reason = ShutdownReason.UserExit },
                null,
                CancellationToken.None).ConfigureAwait(false);
        }

        _lock.Dispose();
        _interactions.WithdrawAll();
    }

    // ------------------------------------------------------------------ simulation

    /// <summary>The in-memory storage of a drive (or draft): its content, and the faults the drive's connections meet.</summary>
    /// <param name="driveId">The drive or draft id.</param>
    /// <returns>The store; created empty on first use.</returns>
    public InMemoryStore GetStore(Guid driveId) => StorageFactory.GetStore(driveId);

    /// <summary>Makes the next connect attempt of a drive fail with an error (attempts consume the queued errors in order).</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="error">The failure; its drive id is set by the engine.</param>
    public void FailNextConnect(Guid driveId, EngineError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        lock (_gate)
        {
            Entry(driveId).ConnectFailures.Enqueue(error with { DriveId = driveId });
        }
    }

    /// <summary>Makes the next connect attempt of a drive fail with a storage failure of a kind.</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="kind">The kind.</param>
    public void FailNextConnect(Guid driveId, StorageErrorKind kind) =>
        FailNextConnect(driveId, EngineError.FromStorage(new StorageException(kind, $"Simulated failure: {kind}.").ToError(), driveId));

    /// <summary>
    /// The connection of a connected drive breaks: the drive goes to <see cref="DriveState.Reconnecting"/>
    /// (staying mounted) and the engine retries on the schedule of <see cref="DriveStateMachine.GetRetryDelay"/>.
    /// </summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="kind">The failure that broke it.</param>
    public void SimulateConnectionLost(Guid driveId, StorageErrorKind kind = StorageErrorKind.Offline) =>
        _driveManager.ConnectionLost(driveId, EngineError.FromStorage(new StorageException(kind, $"Simulated connection loss: {kind}.").ToError(), driveId));

    /// <summary>A program opens a file or folder on a connected drive.</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="file">The use.</param>
    public void SimulateOpenFile(Guid driveId, SimulatedOpenFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        lock (_gate)
        {
            DriveEntry entry = Entry(driveId);
            entry.OpenFiles.Add(file);
            _driveManager.UpdateCounters(entry);
        }
    }

    /// <summary>Every program closes its files on a drive.</summary>
    /// <param name="driveId">The drive.</param>
    public void CloseSimulatedFiles(Guid driveId)
    {
        lock (_gate)
        {
            DriveEntry entry = Entry(driveId);
            entry.OpenFiles.Clear();
            _driveManager.UpdateCounters(entry);
        }
    }

    /// <summary>A file of a drive gets changes that are not uploaded yet.</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="path">The seam path of the file.</param>
    /// <param name="bytes">The size of the staged content.</param>
    /// <param name="state">The record's state.</param>
    /// <returns>The record.</returns>
    public PendingUpload SimulatePendingUpload(Guid driveId, string path, long bytes, PendingUploadState state = PendingUploadState.Queued) =>
        _activity.AddPendingUpload(driveId, path, bytes, state);

    /// <summary>A transfer starts on a drive.</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="path">The seam path of the file.</param>
    /// <param name="direction">Upload or download.</param>
    /// <param name="totalBytes">Bytes to move.</param>
    /// <returns>The transfer.</returns>
    public TransferInfo SimulateTransfer(Guid driveId, string path, TransferDirection direction, long totalBytes) =>
        _activity.AddTransfer(driveId, path, direction, totalBytes);

    /// <summary>A transfer moves on: new figures or a new state.</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="transferId">The transfer.</param>
    /// <param name="transferredBytes">Bytes moved so far.</param>
    /// <param name="state">The new state; <see langword="null"/> keeps it.</param>
    public void SimulateTransferProgress(Guid driveId, long transferId, long transferredBytes, TransferState? state = null) =>
        _activity.UpdateTransfer(driveId, transferId, transferredBytes, state);

    /// <summary>
    /// Raises an interaction of any kind (a question, a host key or certificate decision, a process-access
    /// question) as a provider or a volume would, and waits for a handler's answer.
    /// </summary>
    /// <param name="request">The request; an empty id is replaced by a new one, a missing expiry by the kind's time limit.</param>
    /// <param name="cancellationToken">Withdraws the interaction.</param>
    /// <returns>The answer, or <see langword="null"/> when no handler could show it, the user cancelled, or it timed out or was withdrawn.</returns>
    public Task<InteractionResponse?> RequestInteractionAsync(InteractionRequest request, CancellationToken cancellationToken = default) =>
        _interactions.AskAsync(request, cancellationToken);

    /// <summary>A program's operation on a drive, for the process monitor.</summary>
    /// <param name="activity">The operation.</param>
    public void SimulateFileActivity(FileActivity activity) => _activity.AddFileActivity(activity);

    /// <summary>Raises a notice of a volume, as a drive's file system would.</summary>
    /// <param name="notification">The notification.</param>
    public void SimulateVolumeNotification(EngineNotification notification) => _notifications.RaiseVolume(notification);

    /// <summary>A file of a drive is in the local cache.</summary>
    /// <param name="file">The cached file.</param>
    public void SimulateCachedFile(CachedFileInfo file) => _cache.Add(file);

    /// <summary>Replaces the machine facts and, from them, the engine's state (ready or blocked).</summary>
    /// <param name="facts">The facts.</param>
    public void SetMachineFacts(MachineFacts facts) => _lifetime.SetFacts(facts);

    /// <summary>Changes the machine's connectivity; a return to online retries every reconnecting drive at once.</summary>
    /// <param name="state">The new state.</param>
    public void SetConnectivity(ConnectivityState state) => _lifetime.SetConnectivity(state);

    /// <summary>Walks an engine created with <see cref="FakeEngineOptions.StartReady"/> off through the start stages to ready.</summary>
    /// <param name="cancellationToken">Cancels the walk.</param>
    /// <returns>A task.</returns>
    public Task CompleteStartAsync(CancellationToken cancellationToken = default) => _lifetime.CompleteStartAsync(cancellationToken);

    // ------------------------------------------------------------------ shared machinery

    internal DriveEntry Entry(Guid driveId) =>
        _drives.TryGetValue(driveId, out DriveEntry? entry) ? entry : throw new ArgumentException($"No drive has the id {driveId}.", nameof(driveId));

    internal IReadOnlyList<DriveEntry> OrderedEntries() =>
        [.. _drives.Values.OrderBy(entry => entry.Definition.Order).ThenBy(entry => entry.Definition.CreatedUtc)];

    internal EngineError? Guard(GuardedOperation operation, Guid? driveId = null) =>
        AppLockPolicy.IsAllowed(_lock.CurrentState, operation)
            ? null
            : EngineError.Create(EngineErrorKind.AppLocked, "The application is locked.", driveId);

    /// <summary>Raises an engine event to every handler, recording handlers that throw.</summary>
    internal void Raise<T>(EventHandler<EngineEventArgs<T>>? handler, object sender, T data)
        where T : notnull
    {
        if (handler is null)
        {
            return;
        }

        var args = new EngineEventArgs<T>(data);
        lock (_gate)
        {
            foreach (EventHandler<EngineEventArgs<T>> single in handler.GetInvocationList().Cast<EventHandler<EngineEventArgs<T>>>())
            {
                Invoke(() => single(sender, args));
            }
        }
    }

    /// <summary>Calls one handler, recording an exception it throws.</summary>
    internal void Invoke(Action call)
    {
        try
        {
            call();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            lock (_gate)
            {
                _handlerFailures.Add(exception);
            }

            _logger.LogWarning(exception, "An event handler of the fake engine threw; the engine carries on.");
        }
    }

    internal void RaiseDriveChange(DriveChangeKind kind, DriveEntry? entry, DriveState? previous, IReadOnlyList<Guid>? order = null, DriveSnapshot? snapshot = null)
    {
        lock (_gate)
        {
            var change = new DriveChange
            {
                Kind = kind,
                Sequence = ++_driveSequence,
                DriveId = entry?.Definition.Id ?? Guid.Empty,
                Drive = snapshot ?? entry?.Snapshot,
                PreviousState = kind is DriveChangeKind.StatusChanged or DriveChangeKind.Updated ? previous : null,
                Order = order ?? [],
            };
            _driveChanges.Add(change);
            _driveManager.RaiseChanged(change);
            _lifetime.DriveCountsChanged();
        }
    }

    internal async ValueTask StepDelayAsync(CancellationToken cancellationToken)
    {
        if (Options.StepDelay > TimeSpan.Zero)
        {
            await Task.Delay(Options.StepDelay, Clock, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
    }
}

/// <summary>A program's use of a file or folder on a drive, as scripted with <see cref="FakeDrivioEngine.SimulateOpenFile"/>.</summary>
/// <param name="Path">The seam path.</param>
/// <param name="ProcessId">The program's process id.</param>
/// <param name="ProcessName">The program's image name.</param>
/// <param name="IsWriting">True when it can write.</param>
/// <param name="IsFolder">True for a folder.</param>
public sealed record SimulatedOpenFile(string Path, int ProcessId, string? ProcessName, bool IsWriting = false, bool IsFolder = false);

/// <summary>Everything the fake engine knows about one drive. Used under the engine's lock.</summary>
internal sealed class DriveEntry(DriveDefinition definition, DriveStatus status)
{
    public DriveDefinition Definition { get; set; } = definition;

    public DriveStatus Status { get; set; } = status;

    public CancellationTokenSource? Operation { get; set; }

    public ITimer? RetryTimer { get; set; }

    public InMemoryStorageProvider? Provider { get; set; }

    public List<SimulatedOpenFile> OpenFiles { get; } = [];

    public List<PendingUpload> Uploads { get; } = [];

    public List<TransferInfo> Transfers { get; } = [];

    public Queue<EngineError> ConnectFailures { get; } = new();

    public TaskCompletionSource<SaveDecision>? SaveDecision { get; set; }

    public int ReconnectCount { get; set; }

    public EngineError? LastError { get; set; }

    public DateTimeOffset LastCountersRaise { get; set; }

    public ITimer? CountersTimer { get; set; }

    public bool LockDisconnected { get; set; }

    public DriveSnapshot Snapshot => new(Definition, Status);

    public int ActivePendingUploads => Uploads.Count(upload => !upload.IsFinished);
}
