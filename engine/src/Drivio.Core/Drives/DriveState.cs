using System.Text.Json.Serialization;

namespace Drivio.Core.Drives;

/// <summary>The live state of one drive. Never persisted: every drive starts <see cref="Disconnected"/> when the engine starts.</summary>
/// <remarks>The numeric values are stable. Transitions are defined by <see cref="DriveStateMachine"/>.</remarks>
[JsonConverter(typeof(JsonStringEnumConverter<DriveState>))]
public enum DriveState
{
    /// <summary>The drive is defined and nothing is mounted. The state of a new drive and after a disconnect.</summary>
    Disconnected = 0,

    /// <summary>A connect is running: authenticating, starting the file system, mounting. Can be cancelled.</summary>
    Connecting = 1,

    /// <summary>
    /// The connect waits for the user: a browser sign-in is open, or a question (credentials, one-time
    /// code, passphrase, trust decision) is on screen. Can be cancelled; times out into
    /// <see cref="Error"/>.
    /// </summary>
    WaitingForSignIn = 2,

    /// <summary>The drive is mounted and usable.</summary>
    Connected = 3,

    /// <summary>
    /// A disconnect (or an exit of the application) waits for changes that are not uploaded yet. The drive
    /// is still mounted. Can be cancelled, which keeps the drive connected, or forced, which leaves the
    /// rest in the upload journal for the next connection.
    /// </summary>
    SavingPendingUploads = 4,

    /// <summary>The drive is being unmounted.</summary>
    Disconnecting = 5,

    /// <summary>
    /// The connection was lost, or a connect failed for a reason that may pass, and the engine tries again
    /// on its own: either an attempt is running, or the drive waits for the next one
    /// (<see cref="DriveStatus.NextRetryAtUtc"/>, <see cref="DriveStatus.WaitReason"/>). A drive that lost
    /// its connection may stay mounted meanwhile.
    /// </summary>
    Reconnecting = 6,

    /// <summary>
    /// The storage refuses the stored credentials (wrong, expired, revoked) and nobody was there to sign in
    /// again. Nothing is retried until the user signs in.
    /// </summary>
    SignInRequired = 7,

    /// <summary>The last connect or the connection failed for a reason that needs the user; see <see cref="DriveStatus.Error"/>. Nothing is retried.</summary>
    Error = 8,
}

/// <summary>
/// What is being done to a drive's list row right now - the transient activity that greys the row's buttons
/// and shows its progress ring. Independent of <see cref="DriveState"/>: a row can be "editing" while
/// disconnected.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<DriveActivity>))]
public enum DriveActivity
{
    /// <summary>Nothing; the row is idle.</summary>
    Idle = 0,

    /// <summary>A connect requested by the user or by the engine is running.</summary>
    Connecting = 1,

    /// <summary>A disconnect is running.</summary>
    Disconnecting = 2,

    /// <summary>An interactive sign-in is running.</summary>
    Authorizing = 3,

    /// <summary>The drive is being added (its definition and secrets are being stored).</summary>
    Adding = 4,

    /// <summary>A change of the drive's definition is being stored.</summary>
    Editing = 5,

    /// <summary>The drive is being removed.</summary>
    Deleting = 6,

    /// <summary>Pending uploads are being saved before a disconnect.</summary>
    Saving = 7,

    /// <summary>The engine is re-establishing a lost connection.</summary>
    Reconnecting = 100,
}

/// <summary>The milestones of a connect, in the order they are passed; shown as the detail of the "connecting" state.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DriveConnectStage>))]
public enum DriveConnectStage
{
    /// <summary>Checking the definition, the driver and the mount point.</summary>
    Preparing = 0,

    /// <summary>Waiting for the user's sign-in or answer.</summary>
    SigningIn = 1,

    /// <summary>Authenticating against the storage and reading its root.</summary>
    Authenticating = 2,

    /// <summary>Recovering pending uploads of an earlier session and starting the background folder refresh.</summary>
    StartingFileSystem = 3,

    /// <summary>Creating the volume and attaching it to the mount point.</summary>
    Mounting = 4,

    /// <summary>Defining the letter in the logon sessions and announcing the drive to the file manager.</summary>
    AnnouncingDrive = 5,

    /// <summary>Reading the storage's capacity figures.</summary>
    ReadingSpace = 6,

    /// <summary>Done; the drive is usable.</summary>
    Completed = 7,
}

/// <summary>What a drive that is not progressing right now is waiting for.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DriveWaitReason>))]
public enum DriveWaitReason
{
    /// <summary>Not waiting.</summary>
    None = 0,

    /// <summary>The pause before the next automatic connect attempt (<see cref="DriveStatus.NextRetryAtUtc"/>).</summary>
    RetryDelay = 1,

    /// <summary>The machine has no network; the next attempt starts when connectivity returns.</summary>
    Network = 2,

    /// <summary>The user's sign-in in the browser.</summary>
    BrowserSignIn = 3,

    /// <summary>The user's answer to a question of the engine.</summary>
    UserPrompt = 4,

    /// <summary>The application lock: the drive connects after the application was unlocked.</summary>
    AppUnlock = 5,

    /// <summary>Uploads that must finish before the drive can disconnect.</summary>
    PendingUploads = 6,

    /// <summary>The storage asked the client to wait (throttling) until <see cref="DriveStatus.NextRetryAtUtc"/>.</summary>
    StorageBackoff = 7,
}

/// <summary>The events that move a drive from one <see cref="DriveState"/> to another.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DriveTrigger>))]
public enum DriveTrigger
{
    /// <summary>A connect was requested: by the user, at program start, after unlock, or as a manual "retry now".</summary>
    ConnectRequested = 0,

    /// <summary>The running connect needs the user (browser sign-in opened, question asked).</summary>
    SignInStarted = 1,

    /// <summary>The user signed in or answered; the connect continues.</summary>
    SignInCompleted = 2,

    /// <summary>The user cancelled the running connect or sign-in. Shows no error.</summary>
    CancelRequested = 3,

    /// <summary>The connect (or reconnect) finished: the drive is mounted.</summary>
    ConnectSucceeded = 4,

    /// <summary>The connect failed for a reason that needs the user.</summary>
    ConnectFailed = 5,

    /// <summary>The connect failed for a reason that may pass (no network, time-out, server trouble); the engine will try again.</summary>
    ConnectFailedTransient = 6,

    /// <summary>The storage refused the credentials and no interactive sign-in is possible right now.</summary>
    SignInRejected = 7,

    /// <summary>The connection of a connected drive was lost, or its volume was dismounted unexpectedly.</summary>
    ConnectionLost = 8,

    /// <summary>A disconnect was requested and nothing stands in its way.</summary>
    DisconnectRequested = 9,

    /// <summary>A disconnect was requested while changes are not uploaded yet; saving starts.</summary>
    SaveStarted = 10,

    /// <summary>Saving finished (or the user chose to leave the rest for later); the unmount starts.</summary>
    SaveCompleted = 11,

    /// <summary>The drive was unmounted.</summary>
    DisconnectCompleted = 12,

    /// <summary>The unmount failed; the drive stays connected.</summary>
    DisconnectFailed = 13,

    /// <summary>The automatic retries were given up (a permanent failure surfaced, or the user stopped them).</summary>
    RetryAbandoned = 14,

    /// <summary>The error or sign-in-required state was acknowledged without connecting (the user pressed "disconnect" or edited the drive).</summary>
    Reset = 15,
}

/// <summary>The commands a drive's row, tray sub-menu and Explorer menu offer.</summary>
[Flags]
[JsonConverter(typeof(JsonStringEnumConverter<DriveCommands>))]
public enum DriveCommands
{
    /// <summary>None.</summary>
    None = 0,

    /// <summary>Connect (also "retry now" while reconnecting).</summary>
    Connect = 1 << 0,

    /// <summary>Disconnect.</summary>
    Disconnect = 1 << 1,

    /// <summary>Cancel the running connect, sign-in or save.</summary>
    Cancel = 1 << 2,

    /// <summary>Change the drive's properties. Without it the form opens read-only.</summary>
    Edit = 1 << 3,

    /// <summary>Open the drive in the file manager.</summary>
    Open = 1 << 4,

    /// <summary>Remove the drive.</summary>
    Remove = 1 << 5,

    /// <summary>Sign in to the storage again.</summary>
    SignIn = 1 << 6,
}

/// <summary>
/// The state machine of a drive as a pure transition table, and the rules that follow from a state. No
/// state is kept here; the engine owns each drive's current state and uses these functions to move it.
/// Thread-safe.
/// </summary>
public static class DriveStateMachine
{
    /// <summary>The state every drive starts in.</summary>
    public const DriveState InitialState = DriveState.Disconnected;

    /// <summary>
    /// Returns the state a trigger leads to.
    /// </summary>
    /// <remarks>
    /// <code>
    /// Disconnected          ConnectRequested        -> Connecting
    /// Error, SignInRequired ConnectRequested        -> Connecting
    /// Error, SignInRequired Reset                   -> Disconnected
    /// Connecting            SignInStarted           -> WaitingForSignIn
    /// Connecting            ConnectSucceeded        -> Connected
    /// Connecting            ConnectFailed           -> Error
    /// Connecting            ConnectFailedTransient  -> Reconnecting
    /// Connecting            SignInRejected          -> SignInRequired
    /// Connecting            CancelRequested         -> Disconnected
    /// WaitingForSignIn      SignInCompleted         -> Connecting
    /// WaitingForSignIn      CancelRequested         -> Disconnected
    /// WaitingForSignIn      ConnectFailed           -> Error            (the sign-in timed out or was refused)
    /// Connected             DisconnectRequested     -> Disconnecting
    /// Connected             SaveStarted             -> SavingPendingUploads
    /// Connected             ConnectionLost          -> Reconnecting
    /// Connected             SignInRejected          -> SignInRequired
    /// SavingPendingUploads  SaveCompleted           -> Disconnecting
    /// SavingPendingUploads  CancelRequested         -> Connected
    /// SavingPendingUploads  ConnectionLost          -> Reconnecting
    /// Disconnecting         DisconnectCompleted     -> Disconnected
    /// Disconnecting         DisconnectFailed        -> Connected
    /// Reconnecting          ConnectRequested        -> Reconnecting     (retry now)
    /// Reconnecting          SignInStarted           -> WaitingForSignIn
    /// Reconnecting          ConnectSucceeded        -> Connected
    /// Reconnecting          ConnectFailedTransient  -> Reconnecting
    /// Reconnecting          ConnectFailed           -> Error
    /// Reconnecting          RetryAbandoned          -> Error
    /// Reconnecting          SignInRejected          -> SignInRequired
    /// Reconnecting          DisconnectRequested     -> Disconnecting
    /// Reconnecting          CancelRequested         -> Disconnecting
    /// </code>
    /// Every other pair is not a transition. In particular a connected drive cannot be connected again, a
    /// drive that is busy connecting or disconnecting accepts only what is listed, and a connected drive is
    /// never edited or removed (see <see cref="GetAllowedCommands"/>).
    /// </remarks>
    /// <param name="state">The current state.</param>
    /// <param name="trigger">The event.</param>
    /// <param name="next">The resulting state when the method returns <see langword="true"/>; otherwise <paramref name="state"/>.</param>
    /// <returns><see langword="true"/> when the pair is a transition of the table.</returns>
    public static bool TryTransition(DriveState state, DriveTrigger trigger, out DriveState next)
    {
        DriveState? result = (state, trigger) switch
        {
            (DriveState.Disconnected or DriveState.Error or DriveState.SignInRequired, DriveTrigger.ConnectRequested) => DriveState.Connecting,
            (DriveState.Error or DriveState.SignInRequired, DriveTrigger.Reset) => DriveState.Disconnected,

            (DriveState.Connecting, DriveTrigger.SignInStarted) => DriveState.WaitingForSignIn,
            (DriveState.Connecting, DriveTrigger.ConnectSucceeded) => DriveState.Connected,
            (DriveState.Connecting, DriveTrigger.ConnectFailed) => DriveState.Error,
            (DriveState.Connecting, DriveTrigger.ConnectFailedTransient) => DriveState.Reconnecting,
            (DriveState.Connecting, DriveTrigger.SignInRejected) => DriveState.SignInRequired,
            (DriveState.Connecting, DriveTrigger.CancelRequested) => DriveState.Disconnected,

            (DriveState.WaitingForSignIn, DriveTrigger.SignInCompleted) => DriveState.Connecting,
            (DriveState.WaitingForSignIn, DriveTrigger.CancelRequested) => DriveState.Disconnected,
            (DriveState.WaitingForSignIn, DriveTrigger.ConnectFailed) => DriveState.Error,

            (DriveState.Connected, DriveTrigger.DisconnectRequested) => DriveState.Disconnecting,
            (DriveState.Connected, DriveTrigger.SaveStarted) => DriveState.SavingPendingUploads,
            (DriveState.Connected, DriveTrigger.ConnectionLost) => DriveState.Reconnecting,
            (DriveState.Connected, DriveTrigger.SignInRejected) => DriveState.SignInRequired,

            (DriveState.SavingPendingUploads, DriveTrigger.SaveCompleted) => DriveState.Disconnecting,
            (DriveState.SavingPendingUploads, DriveTrigger.CancelRequested) => DriveState.Connected,
            (DriveState.SavingPendingUploads, DriveTrigger.ConnectionLost) => DriveState.Reconnecting,

            (DriveState.Disconnecting, DriveTrigger.DisconnectCompleted) => DriveState.Disconnected,
            (DriveState.Disconnecting, DriveTrigger.DisconnectFailed) => DriveState.Connected,

            (DriveState.Reconnecting, DriveTrigger.ConnectRequested) => DriveState.Reconnecting,
            (DriveState.Reconnecting, DriveTrigger.SignInStarted) => DriveState.WaitingForSignIn,
            (DriveState.Reconnecting, DriveTrigger.ConnectSucceeded) => DriveState.Connected,
            (DriveState.Reconnecting, DriveTrigger.ConnectFailedTransient) => DriveState.Reconnecting,
            (DriveState.Reconnecting, DriveTrigger.ConnectFailed or DriveTrigger.RetryAbandoned) => DriveState.Error,
            (DriveState.Reconnecting, DriveTrigger.SignInRejected) => DriveState.SignInRequired,
            (DriveState.Reconnecting, DriveTrigger.DisconnectRequested or DriveTrigger.CancelRequested) => DriveState.Disconnecting,

            _ => null,
        };

        next = result ?? state;
        return result is not null;
    }

    /// <summary>Returns the state a trigger leads to, or the unchanged state when the pair is not a transition.</summary>
    /// <param name="state">The current state.</param>
    /// <param name="trigger">The event.</param>
    /// <returns>The resulting state.</returns>
    public static DriveState Apply(DriveState state, DriveTrigger trigger)
    {
        TryTransition(state, trigger, out DriveState next);
        return next;
    }

    /// <summary>
    /// Chooses the trigger for a failed connect attempt from its error.
    /// </summary>
    /// <param name="error">The failure; must not be <see langword="null"/>.</param>
    /// <param name="interactive">Whether a user is there to sign in (a connect requested from the user interface) or not (program start, automatic retry).</param>
    /// <returns>
    /// <see cref="DriveTrigger.CancelRequested"/> for a silent failure (the user cancelled);
    /// <see cref="DriveTrigger.SignInRejected"/> when the storage wants a new sign-in and the attempt was not
    /// interactive; <see cref="DriveTrigger.ConnectFailedTransient"/> when <see cref="EngineError.IsTransient"/>;
    /// otherwise <see cref="DriveTrigger.ConnectFailed"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="error"/> is <see langword="null"/>.</exception>
    public static DriveTrigger GetFailureTrigger(EngineError error, bool interactive)
    {
        ArgumentNullException.ThrowIfNull(error);

        if (error.IsSilent)
        {
            return DriveTrigger.CancelRequested;
        }

        if (error.RequiresSignIn && !interactive)
        {
            return DriveTrigger.SignInRejected;
        }

        return error.IsTransient ? DriveTrigger.ConnectFailedTransient : DriveTrigger.ConnectFailed;
    }

    /// <summary>
    /// Returns the commands that make sense in a state. The application lock, the capability profile and a
    /// running <see cref="DriveActivity"/> restrict them further.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description>Connect: disconnected, error, sign-in required; while reconnecting it means "retry now".</description></item>
    /// <item><description>Disconnect: connected, reconnecting; in error and sign-in required it clears the state.</description></item>
    /// <item><description>Cancel: connecting, waiting for sign-in, saving pending uploads.</description></item>
    /// <item><description>Edit and Remove: disconnected, error, sign-in required - never while the drive is connected or busy.</description></item>
    /// <item><description>Open: connected and while saving pending uploads (the drive is still mounted).</description></item>
    /// <item><description>Sign in: sign-in required, error, disconnected.</description></item>
    /// </list>
    /// </remarks>
    /// <param name="state">The drive's state.</param>
    /// <returns>The commands.</returns>
    public static DriveCommands GetAllowedCommands(DriveState state) => state switch
    {
        DriveState.Disconnected => DriveCommands.Connect | DriveCommands.Edit | DriveCommands.Remove | DriveCommands.SignIn,
        DriveState.Error or DriveState.SignInRequired =>
            DriveCommands.Connect | DriveCommands.Disconnect | DriveCommands.Edit | DriveCommands.Remove | DriveCommands.SignIn,
        DriveState.Connecting or DriveState.WaitingForSignIn => DriveCommands.Cancel,
        DriveState.Connected => DriveCommands.Disconnect | DriveCommands.Open,
        DriveState.SavingPendingUploads => DriveCommands.Cancel | DriveCommands.Open,
        DriveState.Reconnecting => DriveCommands.Connect | DriveCommands.Disconnect,
        _ => DriveCommands.None,
    };

    /// <summary>Tells whether the drive is mounted (possibly without a working connection) in a state.</summary>
    /// <param name="state">The state.</param>
    /// <returns><see langword="true"/> for connected, saving pending uploads and disconnecting. A reconnecting drive may or may not be mounted; <see cref="DriveStatus.Mount"/> tells.</returns>
    public static bool IsMounted(DriveState state) =>
        state is DriveState.Connected or DriveState.SavingPendingUploads or DriveState.Disconnecting;

    /// <summary>Tells whether an operation is in progress that will end by itself.</summary>
    /// <param name="state">The state.</param>
    /// <returns><see langword="true"/> for connecting, waiting for sign-in, saving pending uploads, disconnecting and reconnecting.</returns>
    public static bool IsBusy(DriveState state) => state is
        DriveState.Connecting or DriveState.WaitingForSignIn or DriveState.SavingPendingUploads
        or DriveState.Disconnecting or DriveState.Reconnecting;

    /// <summary>The row activity that normally accompanies a state.</summary>
    /// <param name="state">The state.</param>
    /// <returns>The activity; <see cref="DriveActivity.Idle"/> for the resting states.</returns>
    public static DriveActivity GetDefaultActivity(DriveState state) => state switch
    {
        DriveState.Connecting => DriveActivity.Connecting,
        DriveState.WaitingForSignIn => DriveActivity.Authorizing,
        DriveState.SavingPendingUploads => DriveActivity.Saving,
        DriveState.Disconnecting => DriveActivity.Disconnecting,
        DriveState.Reconnecting => DriveActivity.Reconnecting,
        _ => DriveActivity.Idle,
    };

    /// <summary>
    /// The pause before automatic connect attempt number <paramref name="attempt"/> after a failure.
    /// </summary>
    /// <param name="attempt">1 for the first retry after the failed attempt, 2 for the second, and so on; values below 1 count as 1.</param>
    /// <returns>5 s, 15 s, 60 s, 5 min, then 10 min for every later attempt. A wait the storage itself demands, and the return of network connectivity (which triggers an attempt at once), take precedence.</returns>
    public static TimeSpan GetRetryDelay(int attempt) => attempt switch
    {
        <= 1 => TimeSpan.FromSeconds(5),
        2 => TimeSpan.FromSeconds(15),
        3 => TimeSpan.FromSeconds(60),
        4 => TimeSpan.FromMinutes(5),
        _ => TimeSpan.FromMinutes(10),
    };

    /// <summary>The longest a row may stay in the connecting activity before the engine fails the attempt with a time-out: 90 seconds, not counting time spent waiting for the user.</summary>
    public static TimeSpan ConnectWatchdog { get; } = TimeSpan.FromSeconds(90);

    /// <summary>The longest a row may stay in any other activity (adding, editing, deleting, disconnecting without pending uploads): 60 seconds.</summary>
    public static TimeSpan ActivityWatchdog { get; } = TimeSpan.FromSeconds(60);

    /// <summary>How long the engine waits for a browser sign-in or for the answer to a question before it fails the connect: 5 minutes. The user can extend a browser sign-in.</summary>
    public static TimeSpan SignInTimeout { get; } = TimeSpan.FromMinutes(5);
}
