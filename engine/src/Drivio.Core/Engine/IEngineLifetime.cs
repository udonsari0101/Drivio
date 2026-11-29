using System.Text.Json.Serialization;
using Drivio.Core.Capabilities;
using Drivio.Core.Drives;
using Drivio.Core.FileSystem;
using Drivio.Core.Hosting;
using Drivio.Core.Security;
using Drivio.Core.Settings;

namespace Drivio.Core.Engine;

/// <summary>Where an engine runs.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<EngineHostingMode>))]
public enum EngineHostingMode
{
    /// <summary>Inside the user-interface process (development mode). Drives disappear with that process.</summary>
    InProcess = 0,

    /// <summary>In the per-user background process, reached through the control channel. The normal mode.</summary>
    HostProcess = 1,

    /// <summary>In the optional machine-wide service component. A later addition.</summary>
    Service = 2,
}

/// <summary>What kind of program a client of the engine is.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<EngineClientKind>))]
public enum EngineClientKind
{
    /// <summary>The user interface (main window and notification-area icon).</summary>
    Application = 0,

    /// <summary>A command-line tool.</summary>
    CommandLine = 1,

    /// <summary>The file-manager integration.</summary>
    ShellIntegration = 2,

    /// <summary>The optional service component, or an engine acting on its behalf.</summary>
    Service = 3,

    /// <summary>A test harness.</summary>
    Test = 4,

    /// <summary>Anything else.</summary>
    Other = 5,
}

/// <summary>What a client tells the engine about itself in the handshake.</summary>
public sealed record EngineClientInfo
{
    /// <summary>The kind of client.</summary>
    public required EngineClientKind Kind { get; init; }

    /// <summary>The client's product version, for the log and the version-mismatch notice.</summary>
    public required string ProductVersion { get; init; }

    /// <summary>The protocol version the client speaks. Default <see cref="EngineContract.ProtocolVersion"/>.</summary>
    public int ProtocolVersion { get; init; } = EngineContract.ProtocolVersion;

    /// <summary>The client's Windows process id; 0 when unknown.</summary>
    public int ProcessId { get; init; }

    /// <summary>The Windows session the client runs in; 0 when unknown.</summary>
    public int SessionId { get; init; }

    /// <summary>A short name for logs and diagnostics; <see langword="null"/> for none.</summary>
    public string? Name { get; init; }

    /// <summary>
    /// Identifies the client object for its whole lifetime: a random value the client chooses once and sends
    /// with every hello, also after reconnecting to a restarted engine. The engine treats two hellos with the
    /// same value as the same client (<see cref="IEngineLifetime.AttachAsync"/> returns the same
    /// <see cref="EngineHandshake.ClientId"/>). <see langword="null"/> when the client does not say; the engine
    /// then treats <see cref="Kind"/>, <see cref="ProcessId"/> and <see cref="Name"/> together as the identity.
    /// </summary>
    public Guid? ClientInstanceId { get; init; }

    /// <summary>
    /// The culture name of the Windows display language of the client's session (for example <c>ko-KR</c>).
    /// The engine resolves "follow Windows" in the language setting with it; <see langword="null"/> when
    /// the client does not know.
    /// </summary>
    public string? DisplayLanguage { get; init; }

    /// <summary>True when the client will register an interaction handler (it can show sign-in windows and questions).</summary>
    public bool HandlesInteractions { get; init; }

    /// <summary>True when the client shows notices to the user (it wants the notice events).</summary>
    public bool ShowsNotices { get; init; }
}

/// <summary>What stays the same for the lifetime of one engine instance.</summary>
public sealed record EngineInfo
{
    /// <summary>Identifies this start of the engine. A client that sees another id after a reconnect knows the engine was restarted and reloads everything.</summary>
    public required Guid InstanceId { get; init; }

    /// <summary>The engine's product version.</summary>
    public required string ProductVersion { get; init; }

    /// <summary>The protocol version the engine speaks.</summary>
    public int ProtocolVersion { get; init; } = EngineContract.ProtocolVersion;

    /// <summary>The oldest client protocol version the engine serves.</summary>
    public int OldestClientProtocolVersion { get; init; } = EngineContract.OldestCompatibleProtocolVersion;

    /// <summary>Where the engine runs.</summary>
    public EngineHostingMode HostingMode { get; init; }

    /// <summary>The engine's Windows process id.</summary>
    public int ProcessId { get; init; }

    /// <summary>The Windows session the engine runs in.</summary>
    public int SessionId { get; init; }

    /// <summary>The security identifier of the Windows user the engine runs as, in text form; <see langword="null"/> when not determined.</summary>
    public string? UserSid { get; init; }

    /// <summary>The Windows account name of that user (without domain), as used in network names of drives; <see langword="null"/> when not determined.</summary>
    public string? UserName { get; init; }

    /// <summary>True when the engine process runs with administrator rights.</summary>
    public bool IsElevated { get; init; }

    /// <summary>When the engine started (UTC).</summary>
    public DateTimeOffset StartedUtc { get; init; }

    /// <summary>The schema version of the drive definitions the engine writes.</summary>
    public int DriveSchemaVersion { get; init; } = DriveSchema.CurrentVersion;

    /// <summary>The schema version of the settings document the engine writes.</summary>
    public int SettingsSchemaVersion { get; init; } = SettingsSchema.CurrentVersion;

    /// <summary>The largest number of clients the engine serves at the same time.</summary>
    public int MaxClients { get; init; } = EngineLimits.DefaultMaxPipeClients;

    /// <summary>Where the engine keeps its files; <see langword="null"/> when it does not say. A client shows and opens folders from here, never from paths of its own.</summary>
    public AppPaths? Paths { get; init; }
}

/// <summary>How far an engine is.</summary>
/// <remarks>The numeric values are stable.</remarks>
[JsonConverter(typeof(JsonStringEnumConverter<EngineReadyState>))]
public enum EngineReadyState
{
    /// <summary>The start checks are running (<see cref="EngineStatus.Stage"/>). Requests are accepted; those that need a finished start wait or answer <see cref="EngineErrorKind.DriveBusy"/>.</summary>
    Starting = 0,

    /// <summary>Started; drives can be managed and mounted.</summary>
    Ready = 1,

    /// <summary>
    /// Started, but something every mount depends on is missing (<see cref="EngineStatus.Problems"/>): the
    /// file-system driver, the secret store, a readable configuration. Configuration can still be viewed and
    /// edited where possible; nothing can be connected until the problem is solved and
    /// <see cref="IEngineLifetime.RefreshMachineFactsAsync"/> finds it gone.
    /// </summary>
    Blocked = 2,

    /// <summary>A shutdown is in progress; only status requests are served.</summary>
    ShuttingDown = 3,

    /// <summary>Stopped. A proxy reports this state after it lost the engine.</summary>
    Stopped = 4,
}

/// <summary>The steps of an engine start, in order.</summary>
/// <remarks>
/// The order is fixed and is the order of the lines in the start log: the driver first, because nothing
/// can be mounted without it and the check depends on nothing else; then the configuration, because the
/// cache root is a setting; then the cache; then the secret store, which the drives need before they
/// connect. A failed check does not stop the start: the later checks still run, the failure is listed in
/// <see cref="EngineStatus.Problems"/>, and the engine ends up <see cref="EngineReadyState.Blocked"/>.
/// </remarks>
[JsonConverter(typeof(JsonStringEnumConverter<EngineStartStage>))]
public enum EngineStartStage
{
    /// <summary>Looking for the file-system driver and checking its version.</summary>
    CheckingDriver = 0,

    /// <summary>Reading the settings and the drive definitions.</summary>
    LoadingConfiguration = 1,

    /// <summary>Preparing the cache root.</summary>
    PreparingCache = 2,

    /// <summary>Opening the secret store and the application lock.</summary>
    OpeningSecretStore = 3,

    /// <summary>Removing drive letters and mount folders left by an earlier run that ended abnormally.</summary>
    CleaningStaleMounts = 4,

    /// <summary>Connecting the drives that are marked "connect at program start".</summary>
    ConnectingDrives = 5,

    /// <summary>The start is complete.</summary>
    Completed = 6,
}

/// <summary>Whether the machine can reach any network.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ConnectivityState>))]
public enum ConnectivityState
{
    /// <summary>Not probed yet.</summary>
    Unknown = 0,

    /// <summary>A network is reachable.</summary>
    Online = 1,

    /// <summary>No network is reachable. Mounted drives stay mounted; reconnects wait for connectivity.</summary>
    Offline = 2,
}

/// <summary>A snapshot of the engine as a whole. Replaced as a whole on every change.</summary>
public sealed record EngineStatus
{
    /// <summary>The status a proxy reports while it has no engine.</summary>
    public static EngineStatus Stopped { get; } = new() { State = EngineReadyState.Stopped };

    /// <summary>How far the engine is.</summary>
    public EngineReadyState State { get; init; }

    /// <summary>The start step that is running or was reached last.</summary>
    public EngineStartStage Stage { get; init; }

    /// <summary>
    /// What stands in the way of mounting anything, most important first: driver problems
    /// (<see cref="EngineErrorKind.DriverNotInstalled"/>, <see cref="EngineErrorKind.DriverVersionUnsupported"/>,
    /// <see cref="EngineErrorKind.DriverRebootRequired"/>, <see cref="EngineErrorKind.DriverFailure"/>),
    /// store problems (<see cref="EngineErrorKind.StoreUnreadable"/>, <see cref="EngineErrorKind.SchemaTooNew"/>),
    /// secret-store problems, cache problems. Never <see langword="null"/>; empty when nothing does.
    /// </summary>
    public IReadOnlyList<EngineError> Problems { get; init; } = [];

    /// <summary>The technical facts every capability answer is derived from. Never <see langword="null"/>.</summary>
    public MachineFacts Facts { get; init; } = MachineFacts.Unknown;

    /// <summary>Whether a network is reachable.</summary>
    public ConnectivityState Connectivity { get; init; }

    /// <summary>Since when <see cref="Connectivity"/> has its value (UTC); <see langword="null"/> when never probed.</summary>
    public DateTimeOffset? ConnectivityChangedUtc { get; init; }

    /// <summary>The state of the application lock, repeated here so that one status read tells a starting client what to show first.</summary>
    public AppLockState LockState { get; init; }

    /// <summary>The number of clients attached right now.</summary>
    public int ConnectedClients { get; init; }

    /// <summary>True when at least one attached client has registered an interaction handler.</summary>
    public bool HasInteractionHandler { get; init; }

    /// <summary>The number of drives defined.</summary>
    public int DriveCount { get; init; }

    /// <summary>The number of drives in the state <see cref="DriveState.Connected"/>.</summary>
    public int ConnectedDriveCount { get; init; }

    /// <summary>True while pending uploads are being saved before a disconnect or an exit.</summary>
    public bool IsSaving { get; init; }

    /// <summary>When the snapshot was taken (UTC).</summary>
    public DateTimeOffset AsOfUtc { get; init; }

    /// <summary>True in the state <see cref="EngineReadyState.Ready"/>.</summary>
    [JsonIgnore]
    public bool IsReady => State == EngineReadyState.Ready;

    /// <summary>True in the states <see cref="EngineReadyState.Ready"/> and <see cref="EngineReadyState.Blocked"/>: the start has finished and the drive list is authoritative.</summary>
    [JsonIgnore]
    public bool IsStarted => State is EngineReadyState.Ready or EngineReadyState.Blocked;
}

/// <summary>The answer to a handshake.</summary>
public sealed record EngineHandshake
{
    /// <summary>
    /// Why the client is not served; <see langword="null"/> when it is. Kinds:
    /// <see cref="EngineErrorKind.ProtocolVersionMismatch"/> (arguments: client version, engine version,
    /// oldest version served) and <see cref="EngineErrorKind.TooManyClients"/> (argument: the limit).
    /// </summary>
    public EngineError? Error { get; init; }

    /// <summary>The engine's description. Present also when the client is refused, so that it can say which versions met.</summary>
    public required EngineInfo Engine { get; init; }

    /// <summary>The engine's status at the handshake; <see langword="null"/> when the client is refused.</summary>
    public EngineStatus? Status { get; init; }

    /// <summary>The id the engine gave this client for the lifetime of its attachment; <see cref="Guid.Empty"/> when refused.</summary>
    public Guid ClientId { get; init; }

    /// <summary>True when there is no <see cref="Error"/>.</summary>
    [JsonIgnore]
    public bool Accepted => Error is null;
}

/// <summary>Why the engine is asked to stop.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ShutdownReason>))]
public enum ShutdownReason
{
    /// <summary>The user chose "exit".</summary>
    UserExit = 0,

    /// <summary>The Windows session is ending (sign-out).</summary>
    SessionEnding = 1,

    /// <summary>Windows is shutting down or restarting.</summary>
    SystemShutdown = 2,

    /// <summary>The engine is to be started again (after an update of the product or a repair).</summary>
    Restart = 3,

    /// <summary>The product is being removed.</summary>
    Uninstall = 4,
}

/// <summary>What happens to changes that are not uploaded yet when drives are taken away.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PendingUploadHandling>))]
public enum PendingUploadHandling
{
    /// <summary>
    /// Wait for them: the drives stay mounted in the "saving" state until every pending upload has finished,
    /// the time limit passes, or the user decides otherwise (<see cref="IActivityService.ResolveSavingAsync"/>).
    /// </summary>
    Wait = 0,

    /// <summary>Do not wait: running uploads are stopped and everything unsent stays in the upload journal for the next connection.</summary>
    LeaveForLater = 1,
}

/// <summary>A request to stop the engine.</summary>
public sealed record ShutdownRequest
{
    /// <summary>Why. Default <see cref="ShutdownReason.UserExit"/>.</summary>
    public ShutdownReason Reason { get; init; } = ShutdownReason.UserExit;

    /// <summary>What happens to pending uploads. Default <see cref="PendingUploadHandling.Wait"/>.</summary>
    public PendingUploadHandling PendingUploads { get; init; } = PendingUploadHandling.Wait;

    /// <summary>
    /// The longest time to wait for pending uploads; <see langword="null"/> uses
    /// <see cref="EngineLimits.ShutdownFlushAllowanceMilliseconds"/>. When Windows ends the session, Windows'
    /// own limit applies as well. What is not sent by then stays in the upload journal.
    /// </summary>
    public TimeSpan? FlushTimeout { get; init; }

    /// <summary>
    /// When true (the default), drives are unmounted even while programs have files open on them: their
    /// handles become invalid. When false, a drive with open files stops the shutdown with
    /// <see cref="ShutdownOutcome.Refused"/>. The user interface asks the user before it sends true
    /// (<see cref="IDriveManager.CanDisconnectAsync"/>).
    /// </summary>
    public bool Force { get; init; } = true;
}

/// <summary>The steps of a shutdown, in order.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ShutdownStage>))]
public enum ShutdownStage
{
    /// <summary>Waiting for pending uploads.</summary>
    SavingPendingUploads = 0,

    /// <summary>Unmounting the drives.</summary>
    DisconnectingDrives = 1,

    /// <summary>Writing configuration, journals and the lock record.</summary>
    FlushingStores = 2,

    /// <summary>Releasing the driver, closing the control channel.</summary>
    Stopping = 3,

    /// <summary>Done.</summary>
    Completed = 4,
}

/// <summary>One progress report of a shutdown.</summary>
/// <param name="Stage">The step that is running.</param>
/// <param name="DrivesRemaining">Drives still mounted.</param>
/// <param name="PendingUploads">Files still waiting to be uploaded, over all drives.</param>
/// <param name="PendingUploadBytes">Bytes those files still have to send.</param>
/// <param name="CurrentDriveId">The drive being worked on; <see langword="null"/> when none in particular.</param>
public sealed record ShutdownProgress(
    ShutdownStage Stage, int DrivesRemaining = 0, int PendingUploads = 0, long PendingUploadBytes = 0, Guid? CurrentDriveId = null);

/// <summary>What a shutdown request did.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ShutdownOutcome>))]
public enum ShutdownOutcome
{
    /// <summary>Everything was uploaded, every drive unmounted; the engine has stopped.</summary>
    Completed = 0,

    /// <summary>The engine has stopped; some changes were left in the upload journal and are sent at the next connection.</summary>
    CompletedWithPendingUploads = 1,

    /// <summary>The user cancelled while pending uploads were being saved. The engine keeps running; drives stay connected.</summary>
    Cancelled = 2,

    /// <summary>Not carried out: files are open and <see cref="ShutdownRequest.Force"/> was false. The engine keeps running.</summary>
    Refused = 3,

    /// <summary>Another shutdown was already in progress; this call waited for it and reports its end.</summary>
    AlreadyShuttingDown = 4,

    /// <summary>The engine stopped, but a step failed (<see cref="ShutdownResult.Error"/>): a drive could not be unmounted cleanly, or a store could not be written.</summary>
    CompletedWithErrors = 5,
}

/// <summary>The answer to a shutdown request.</summary>
public sealed record ShutdownResult
{
    /// <summary>What happened.</summary>
    public required ShutdownOutcome Outcome { get; init; }

    /// <summary>Files whose changes stay in the upload journal.</summary>
    public int PendingUploadsLeft { get; init; }

    /// <summary>Bytes those files still have to send.</summary>
    public long PendingUploadBytesLeft { get; init; }

    /// <summary>The drives that have files open, for <see cref="ShutdownOutcome.Refused"/>; otherwise empty. Never <see langword="null"/>.</summary>
    public IReadOnlyList<Guid> DrivesInUse { get; init; } = [];

    /// <summary>The first failure, for <see cref="ShutdownOutcome.CompletedWithErrors"/>; otherwise <see langword="null"/>.</summary>
    public EngineError? Error { get; init; }

    /// <summary>True when the engine has stopped.</summary>
    [JsonIgnore]
    public bool HasStopped => Outcome is ShutdownOutcome.Completed or ShutdownOutcome.CompletedWithPendingUploads
        or ShutdownOutcome.CompletedWithErrors or ShutdownOutcome.AlreadyShuttingDown;
}

/// <summary>What a diagnostics request covers.</summary>
public sealed record DiagnosticsRequest
{
    /// <summary>Everything.</summary>
    public static DiagnosticsRequest Full { get; } = new();

    /// <summary>Include the per-drive figures. Default true.</summary>
    public bool IncludeDrives { get; init; } = true;

    /// <summary>Include the attached clients. Default true.</summary>
    public bool IncludeClients { get; init; } = true;

    /// <summary>The largest number of recent errors to include; 0 for none. Default 50.</summary>
    public int MaxRecentErrors { get; init; } = 50;
}

/// <summary>The diagnostic figures of one drive.</summary>
public sealed record DriveDiagnostics
{
    /// <summary>The drive.</summary>
    public required Guid DriveId { get; init; }

    /// <summary>The drive's name.</summary>
    public required string Name { get; init; }

    /// <summary>The catalogue key of its storage kind.</summary>
    public required string StorageKey { get; init; }

    /// <summary>Its state.</summary>
    public DriveState State { get; init; }

    /// <summary>Since when it is connected (UTC); <see langword="null"/> while it is not.</summary>
    public DateTimeOffset? ConnectedSinceUtc { get; init; }

    /// <summary>How often the engine re-established its connection since the engine started.</summary>
    public int ReconnectCount { get; init; }

    /// <summary>The counters of its mount; <see langword="null"/> while it is not mounted.</summary>
    public MountStatistics? Mount { get; init; }

    /// <summary>Its transfer figures. Never <see langword="null"/>.</summary>
    public DriveTransferCounters Transfers { get; init; } = DriveTransferCounters.Empty;

    /// <summary>Its cache usage; <see langword="null"/> when not gathered.</summary>
    public DriveCacheUsage? Cache { get; init; }

    /// <summary>The most recent failure of the drive since the engine started; <see langword="null"/> when none.</summary>
    public EngineError? LastError { get; init; }
}

/// <summary>One attached client, for diagnostics.</summary>
public sealed record EngineClientDescription
{
    /// <summary>The id the engine gave the client.</summary>
    public required Guid ClientId { get; init; }

    /// <summary>What the client said about itself.</summary>
    public required EngineClientInfo Info { get; init; }

    /// <summary>When it attached (UTC).</summary>
    public DateTimeOffset AttachedUtc { get; init; }

    /// <summary>True when it has an interaction handler registered right now.</summary>
    public bool HasInteractionHandler { get; init; }
}

/// <summary>Diagnostic information about a running engine. Contains no secret; host names, accounts and paths appear as they do in the drive list.</summary>
public sealed record EngineDiagnostics
{
    /// <summary>The engine's description.</summary>
    public required EngineInfo Engine { get; init; }

    /// <summary>The engine's status.</summary>
    public required EngineStatus Status { get; init; }

    /// <summary>When the figures were gathered (UTC).</summary>
    public DateTimeOffset CapturedUtc { get; init; }

    /// <summary>Time since the engine started.</summary>
    public TimeSpan Uptime { get; init; }

    /// <summary>The working set of the engine process in bytes.</summary>
    public long WorkingSetBytes { get; init; }

    /// <summary>The managed heap of the engine process in bytes.</summary>
    public long ManagedMemoryBytes { get; init; }

    /// <summary>The number of threads of the engine process.</summary>
    public int ThreadCount { get; init; }

    /// <summary>The number of operating-system handles of the engine process.</summary>
    public int HandleCount { get; init; }

    /// <summary>The log level in force.</summary>
    public AppLogLevel LogLevel { get; init; } = AppLogLevel.Information;

    /// <summary>The log file the engine is writing right now; <see langword="null"/> when it writes none.</summary>
    public string? CurrentLogFile { get; init; }

    /// <summary>The number of interactions waiting for an answer.</summary>
    public int PendingInteractions { get; init; }

    /// <summary>One entry per drive, in list order; empty when not asked for. Never <see langword="null"/>.</summary>
    public IReadOnlyList<DriveDiagnostics> Drives { get; init; } = [];

    /// <summary>The attached clients; empty when not asked for. Never <see langword="null"/>.</summary>
    public IReadOnlyList<EngineClientDescription> Clients { get; init; } = [];

    /// <summary>The most recent failures the engine recorded, newest first; empty when not asked for. Never <see langword="null"/>.</summary>
    public IReadOnlyList<EngineError> RecentErrors { get; init; } = [];
}

/// <summary>The answer to a ping.</summary>
/// <param name="EngineTimeUtc">The engine's clock when it answered.</param>
/// <param name="InstanceId">The engine instance that answered.</param>
/// <param name="State">The engine's state.</param>
public sealed record EnginePing(DateTimeOffset EngineTimeUtc, Guid InstanceId, EngineReadyState State);

/// <summary>
/// The life cycle of the engine as its clients see it: the handshake, the ready state, the shutdown with
/// its flush, and diagnostics.
/// </summary>
/// <remarks>
/// <para><b>Start.</b> An engine runs its start checks in the order of <see cref="EngineStartStage"/> and
/// then stays in <see cref="EngineReadyState.Ready"/> or <see cref="EngineReadyState.Blocked"/>. It accepts
/// clients from the first moment; a client shows the stage while it waits
/// (<see cref="WaitUntilStartedAsync"/>).</para>
/// <para><b>Clients.</b> Every client - also the user interface that hosts the engine in its own process -
/// attaches with <see cref="AttachAsync"/> before it calls anything else. At most
/// <see cref="EngineInfo.MaxClients"/> clients are attached at a time.</para>
/// <para><b>Supervision.</b> The user interface supervises a background engine: when the control channel
/// drops without a shutdown it starts the engine again (three attempts, after 1, 3 and 10 seconds) and
/// attaches anew; a different <see cref="EngineInfo.InstanceId"/> tells it to reload its state. The engine
/// reconnects the drives marked "connect at program start" and replays its upload journals by itself.</para>
/// <para><b>Threading and errors.</b> All members are thread-safe. <see cref="StatusChanged"/> is raised on
/// an arbitrary thread, in the order the changes occurred; handlers must not block for long and must not
/// throw. Outcomes are returned, not thrown; see <see cref="IDrivioEngine"/> for the exceptions common to
/// all members.</para>
/// </remarks>
public interface IEngineLifetime
{
    /// <summary>The engine's description; <see langword="null"/> before the first successful <see cref="AttachAsync"/> of a proxy. Never blocks.</summary>
    EngineInfo? Info { get; }

    /// <summary>The latest status. A snapshot; never <see langword="null"/>; never blocks. A proxy reports <see cref="EngineStatus.Stopped"/> while it has no engine.</summary>
    EngineStatus Status { get; }

    /// <summary>
    /// Raised after every change of <see cref="Status"/>: state and stage, problems, machine facts,
    /// connectivity, lock state, client count. Counters that change often (drive counts) are reported at most
    /// once per second.
    /// </summary>
    event EventHandler<EngineEventArgs<EngineStatus>>? StatusChanged;

    /// <summary>Performs the handshake: checks the protocol version, counts the client in, and returns what it needs to start.</summary>
    /// <remarks>
    /// <para>Must be the first call of a client. Calling it again on an attached client replaces the
    /// client's description and returns the same <see cref="EngineHandshake.ClientId"/>. Through the
    /// control channel it is the first message of a connection; the engine closes a connection whose first
    /// message is anything else.</para>
    /// <para><b>Refusal.</b> A client the engine does not serve - another protocol version, or one client
    /// too many - gets an ordinary answer: a handshake whose <see cref="EngineHandshake.Error"/> says why
    /// and whose <see cref="EngineHandshake.Engine"/> describes the engine, so that the client can tell the
    /// user which versions met. Over the control channel this is a normal response with that payload, not
    /// an error of the channel; the engine then announces the end of the connection and closes it.</para>
    /// <para><b>Stopping an engine one cannot talk to.</b> A client refused with
    /// <see cref="EngineErrorKind.ProtocolVersionMismatch"/> may still call <see cref="ShutdownAsync"/>
    /// with <see cref="ShutdownReason.Restart"/> - and nothing else - so that it can replace the engine by
    /// one of its own version without killing a process that has drives mounted. The shutdown request is
    /// the same in every protocol version. A client refused with
    /// <see cref="EngineErrorKind.TooManyClients"/> may not.</para>
    /// </remarks>
    /// <param name="client">The client's description; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The handshake; <see cref="EngineHandshake.Error"/> tells when the client is refused. A refused client is detached, with the one exception described in the remarks.</returns>
    ValueTask<EngineHandshake> AttachAsync(EngineClientInfo client, CancellationToken cancellationToken);

    /// <summary>Reads the current status from the engine (a proxy also refreshes <see cref="Status"/> with it).</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The status.</returns>
    ValueTask<EngineStatus> GetStatusAsync(CancellationToken cancellationToken);

    /// <summary>Waits until the start checks have finished.</summary>
    /// <param name="timeout">The longest time to wait; <see cref="Timeout.InfiniteTimeSpan"/> waits without limit.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The status when the engine left <see cref="EngineReadyState.Starting"/>, or the status at the time-out (still <see cref="EngineReadyState.Starting"/>).</returns>
    ValueTask<EngineStatus> WaitUntilStartedAsync(TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>
    /// Gathers the machine facts again - driver state and version, service component, elevation, registered
    /// provider families, shell integration - and publishes them. Called after the user installed or
    /// repaired the driver, and by the user interface when it returns to the foreground while
    /// <see cref="EngineReadyState.Blocked"/>.
    /// </summary>
    /// <param name="cancellationToken">Cancels the probe.</param>
    /// <returns>The new facts. A change also raises <see cref="StatusChanged"/> and can move the engine between <see cref="EngineReadyState.Blocked"/> and <see cref="EngineReadyState.Ready"/>.</returns>
    ValueTask<MachineFacts> RefreshMachineFactsAsync(CancellationToken cancellationToken);

    /// <summary>Stops the engine: saves pending uploads, unmounts every drive, writes its stores, and ends.</summary>
    /// <remarks>
    /// <para>The steps are those of <see cref="ShutdownStage"/>. While pending uploads are being saved the
    /// drives are in <see cref="DriveState.SavingPendingUploads"/> and the save status is published
    /// (<see cref="IActivityService.SaveStatusChanged"/>); the user can end the wait or cancel the shutdown
    /// with <see cref="IActivityService.ResolveSavingAsync"/>. Allowed while the application is locked.</para>
    /// <para>A background engine ends its process after the answer was sent; an engine hosted in the user
    /// interface's process only stops itself. After a shutdown that stopped the engine no member of the
    /// engine surface may be called any more.</para>
    /// </remarks>
    /// <param name="request">Why and how; <see langword="null"/> means a user exit that waits for uploads and forces the unmount.</param>
    /// <param name="progress">Receives each step as it starts and the figures while saving; may be <see langword="null"/>. Called on arbitrary threads.</param>
    /// <param name="cancellationToken">Cancels the wait for pending uploads only (outcome <see cref="ShutdownOutcome.Cancelled"/>); once drives are being unmounted the shutdown runs to its end.</param>
    /// <returns>The outcome.</returns>
    ValueTask<ShutdownResult> ShutdownAsync(ShutdownRequest? request, IProgress<ShutdownProgress>? progress, CancellationToken cancellationToken);

    /// <summary>Gathers diagnostic information.</summary>
    /// <param name="request">What to include; <see langword="null"/> means everything.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The information.</returns>
    ValueTask<EngineDiagnostics> GetDiagnosticsAsync(DiagnosticsRequest? request, CancellationToken cancellationToken);

    /// <summary>Asks the engine whether it is alive. Used by the supervising user interface; answered even while the engine is busy or shutting down.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The engine's clock, instance and state.</returns>
    ValueTask<EnginePing> PingAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The part of an engine that a host carrying several clients talks to: it tells the engine that a client has
/// gone. Not part of the engine surface - a client never calls it, and the control channel has no method for
/// it: the control-channel server calls it when a connection closes. Implemented by the engine's
/// <see cref="IEngineLifetime"/> object, so that wrappers of the engine that hand the services through keep
/// it reachable; a host finds it with <c>engine.Lifetime as IEngineClientTracking</c> and skips the call when
/// the engine does not track its clients (an engine whose process ends with its only client).
/// </summary>
public interface IEngineClientTracking
{
    /// <summary>
    /// Tells the engine that a client has gone: it is no longer counted in
    /// <see cref="EngineStatus.ConnectedClients"/>, its interaction handler and subscriptions end, interactions
    /// it was handling go back to waiting for another handler, and its <see cref="EngineHandshake.ClientId"/>
    /// is forgotten. Detaching an unknown or already detached client does nothing. Allowed while the
    /// application is locked and while the engine is shutting down. Thread-safe.
    /// </summary>
    /// <param name="clientId">The client's id from <see cref="EngineHandshake.ClientId"/>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that completes when the client is detached.</returns>
    ValueTask DetachAsync(Guid clientId, CancellationToken cancellationToken);
}

/// <summary>
/// The client on whose behalf the current call runs, for an engine that serves several clients through one
/// object (the control-channel server). The host sets it around each call it hands to the engine
/// (<see cref="Enter"/>); the engine reads it (<see cref="ClientId"/>) where it needs the caller - to route an
/// interaction to the client that started the operation, to fill <see cref="InteractionStatus.HandlerClientId"/>,
/// to attribute a log line. It flows with the asynchronous call (an <see cref="AsyncLocal{T}"/>), also into
/// work the call starts; work continued on another flow (a queued background job) carries no client and
/// falls back to the engine's general rule (the most recently registered interaction handler).
/// </summary>
public static class EngineCallContext
{
    private static readonly AsyncLocal<Guid?> Current = new();

    /// <summary>The client of the current call; <see langword="null"/> outside a call that a host attributed, and inside an in-process engine used directly.</summary>
    public static Guid? ClientId => Current.Value;

    /// <summary>Attributes the calls of the current asynchronous flow to a client until the returned scope is disposed.</summary>
    /// <param name="clientId">The client (<see cref="EngineHandshake.ClientId"/>).</param>
    /// <returns>A scope that restores the previous value when disposed; dispose it on the same flow.</returns>
    public static IDisposable Enter(Guid clientId)
    {
        var scope = new Scope(Current.Value);
        Current.Value = clientId;
        return scope;
    }

    private sealed class Scope(Guid? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                Current.Value = previous;
            }
        }
    }
}
