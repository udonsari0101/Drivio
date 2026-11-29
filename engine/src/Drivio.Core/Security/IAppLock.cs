using System.Text.Json.Serialization;
using Drivio.Core.Settings;

namespace Drivio.Core.Security;

/// <summary>The state of the application lock.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AppLockState>))]
public enum AppLockState
{
    /// <summary>No PIN is set; the lock cannot engage and nothing is refused.</summary>
    Disabled = 0,

    /// <summary>A PIN is set and the application is open for use.</summary>
    Unlocked = 1,

    /// <summary>The application is locked; the PIN can be entered.</summary>
    Locked = 2,

    /// <summary>
    /// The application is locked and, after too many wrong PINs, refuses PIN entry until
    /// <see cref="AppLockStatus.RetryAllowedAtUtc"/>. Becomes <see cref="Locked"/> by itself at that time.
    /// </summary>
    LockedOut = 3,
}

/// <summary>Why the application was locked.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<LockReason>))]
public enum LockReason
{
    /// <summary>The user chose "lock" (title bar, notification-area menu, tools panel).</summary>
    Manual = 0,

    /// <summary>No keyboard or mouse input for the configured idle time.</summary>
    Idle = 1,

    /// <summary>The application started while the lock is enabled and "lock at start" is on.</summary>
    Startup = 2,

    /// <summary>The PIN was set for the first time with the request to lock at once.</summary>
    PinSet = 3,
}

/// <summary>What is wrong with a candidate PIN.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PinProblem>))]
public enum PinProblem
{
    /// <summary>The PIN is acceptable.</summary>
    None = 0,

    /// <summary>Nothing was entered.</summary>
    Empty = 1,

    /// <summary>Fewer than <see cref="PinPolicy.MinLength"/> characters.</summary>
    TooShort = 2,

    /// <summary>More than <see cref="PinPolicy.MaxLength"/> characters.</summary>
    TooLong = 3,

    /// <summary>A character other than the digits 0 to 9.</summary>
    NotDigits = 4,

    /// <summary>The two entries of the set-up dialog differ.</summary>
    Mismatch = 5,
}

/// <summary>The form a PIN must have. Pure.</summary>
public static class PinPolicy
{
    /// <summary>Shortest PIN: 4 digits.</summary>
    public const int MinLength = 4;

    /// <summary>Longest PIN: 12 digits.</summary>
    public const int MaxLength = 12;

    /// <summary>Checks a candidate PIN: only the digits 0-9, <see cref="MinLength"/> to <see cref="MaxLength"/> of them.</summary>
    /// <param name="pin">The candidate; <see langword="null"/> counts as empty.</param>
    /// <returns><see cref="PinProblem.None"/> when acceptable, otherwise the first problem in the order empty, not digits, too short, too long.</returns>
    public static PinProblem Check(string? pin)
    {
        if (string.IsNullOrEmpty(pin))
        {
            return PinProblem.Empty;
        }

        foreach (char c in pin)
        {
            if (!char.IsAsciiDigit(c))
            {
                return PinProblem.NotDigits;
            }
        }

        if (pin.Length < MinLength)
        {
            return PinProblem.TooShort;
        }

        return pin.Length > MaxLength ? PinProblem.TooLong : PinProblem.None;
    }

    /// <summary>Checks the two entries of the set-up dialog.</summary>
    /// <param name="pin">The first entry.</param>
    /// <param name="confirmation">The second entry.</param>
    /// <returns>The problem of <paramref name="pin"/> by <see cref="Check(string)"/>; <see cref="PinProblem.Mismatch"/> when it is acceptable but the entries differ; otherwise <see cref="PinProblem.None"/>.</returns>
    public static PinProblem Check(string? pin, string? confirmation)
    {
        PinProblem problem = Check(pin);
        if (problem != PinProblem.None)
        {
            return problem;
        }

        return string.Equals(pin, confirmation, StringComparison.Ordinal) ? PinProblem.None : PinProblem.Mismatch;
    }
}

/// <summary>
/// How wrong PINs are answered: a number of free attempts, then a waiting time that doubles with every
/// further failure up to a ceiling. Pure.
/// </summary>
/// <remarks>
/// <para>The failure counter is kept across restarts of the application (<see cref="AppLockRecord"/>) and is
/// reset by a correct PIN only. All values are this product's own choice.</para>
/// <para><b>The rule in force</b> (<see cref="Default"/>), which is what the lock screen shows and what the
/// tests of the lock assert - they read the numbers from the constants below, not from a text: the first
/// four wrong PINs in a row are answered at once; the fifth starts a waiting time of 30 seconds; every
/// further wrong PIN doubles it - 60 seconds, 2, 4 and 8 minutes - up to 15 minutes, where it stays. While
/// a waiting time runs no PIN is checked at all (<see cref="AppLockState.LockedOut"/>).</para>
/// </remarks>
public sealed record PinRetryPolicy
{
    /// <summary>The number of consecutive wrong PINs at which the first waiting time starts: 5.</summary>
    public const int DefaultFreeAttempts = 5;

    /// <summary>The first waiting time in seconds: 30.</summary>
    public const int DefaultInitialDelaySeconds = 30;

    /// <summary>The factor between one waiting time and the next: 2.</summary>
    public const double DefaultFactor = 2.0;

    /// <summary>The longest waiting time in seconds: 900 (15 minutes).</summary>
    public const int DefaultMaxDelaySeconds = 900;

    /// <summary>The policy in force: 5 free attempts, then 30 seconds, doubling up to 15 minutes.</summary>
    public static PinRetryPolicy Default { get; } = new();

    /// <summary>Consecutive wrong PINs that are answered at once; the failure that reaches this count starts the first waiting time. Default <see cref="DefaultFreeAttempts"/>. At least 1.</summary>
    public int FreeAttempts { get; init; } = DefaultFreeAttempts;

    /// <summary>The first waiting time. Default <see cref="DefaultInitialDelaySeconds"/> seconds. Positive.</summary>
    public TimeSpan InitialDelay { get; init; } = TimeSpan.FromSeconds(DefaultInitialDelaySeconds);

    /// <summary>Factor between one waiting time and the next. Default <see cref="DefaultFactor"/>. At least 1.</summary>
    public double Factor { get; init; } = DefaultFactor;

    /// <summary>The longest waiting time. Default <see cref="DefaultMaxDelaySeconds"/> seconds (15 minutes). Not below <see cref="InitialDelay"/>.</summary>
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(DefaultMaxDelaySeconds);

    /// <summary>The waiting time that follows a given number of consecutive wrong PINs.</summary>
    /// <param name="consecutiveFailures">The count after the latest failure; values below 0 count as 0.</param>
    /// <returns>
    /// <see cref="TimeSpan.Zero"/> below <see cref="FreeAttempts"/>; <see cref="InitialDelay"/> at exactly
    /// <see cref="FreeAttempts"/>; multiplied by <see cref="Factor"/> for each further failure; never above
    /// <see cref="MaxDelay"/>.
    /// </returns>
    public TimeSpan GetDelay(int consecutiveFailures)
    {
        int free = Math.Max(1, FreeAttempts);
        if (consecutiveFailures < free)
        {
            return TimeSpan.Zero;
        }

        double factor = Math.Max(1.0, Factor);
        double seconds = InitialDelay.TotalSeconds;
        double ceiling = Math.Max(MaxDelay.TotalSeconds, seconds);
        for (int i = free; i < consecutiveFailures && seconds < ceiling; i++)
        {
            seconds *= factor;
        }

        return TimeSpan.FromSeconds(Math.Min(seconds, ceiling));
    }

    /// <summary>The attempts left before the next failure starts a waiting time.</summary>
    /// <param name="consecutiveFailures">The current count.</param>
    /// <returns><see cref="FreeAttempts"/> minus the count, never below 0.</returns>
    public int GetRemainingFreeAttempts(int consecutiveFailures) =>
        Math.Max(0, Math.Max(1, FreeAttempts) - Math.Max(0, consecutiveFailures));
}

/// <summary>
/// The stored form of the PIN: a salted, deliberately slow one-way derivation. The PIN itself is never
/// stored anywhere. Kept as JSON in the application scope of the secret store under
/// <see cref="AppSecretKeys.LockPinVerifier"/>, which adds the per-user protection of that store.
/// </summary>
/// <remarks>
/// Algorithm (the only one defined so far, <see cref="Pbkdf2Sha256"/>): PBKDF2 with HMAC-SHA-256 over the
/// UTF-8 bytes of the PIN, <see cref="Iterations"/> rounds, the random <see cref="Salt"/>, producing
/// <see cref="HashLengthBytes"/> bytes. Verification derives again and compares in constant time. A PIN has
/// little entropy, so the iteration count is high and the retry policy (<see cref="PinRetryPolicy"/>)
/// limits guessing through the application; the protection of the secret store limits guessing offline.
/// </remarks>
public sealed record PinVerifier
{
    /// <summary>Name of the derivation defined in the type remarks.</summary>
    public const string Pbkdf2Sha256 = "PBKDF2-HMAC-SHA256";

    /// <summary>The iteration count new verifiers are created with: 600,000.</summary>
    public const int DefaultIterations = 600_000;

    /// <summary>The smallest iteration count a stored verifier may have; a verifier below it is treated as corrupted.</summary>
    public const int MinIterations = 100_000;

    /// <summary>Length of the random salt in bytes: 16.</summary>
    public const int SaltLengthBytes = 16;

    /// <summary>Length of the derived value in bytes: 32.</summary>
    public const int HashLengthBytes = 32;

    /// <summary>The derivation's name. Default <see cref="Pbkdf2Sha256"/>.</summary>
    public string Algorithm { get; init; } = Pbkdf2Sha256;

    /// <summary>The iteration count the hash was derived with.</summary>
    public required int Iterations { get; init; }

    /// <summary>The salt, Base64.</summary>
    public required string Salt { get; init; }

    /// <summary>The derived value, Base64.</summary>
    public required string Hash { get; init; }

    /// <summary>When the PIN was set or last changed (UTC).</summary>
    public DateTimeOffset CreatedUtc { get; init; }

    /// <summary>Hides salt and hash.</summary>
    /// <returns>A text that names only the algorithm and the iteration count.</returns>
    public override string ToString() => $"PinVerifier {{ Algorithm = {Algorithm}, Iterations = {Iterations} }}";
}

/// <summary>
/// The part of the lock's state that survives a restart, kept as JSON in the application scope of the
/// secret store under <see cref="AppSecretKeys.LockState"/>.
/// </summary>
public sealed record AppLockRecord
{
    /// <summary>Consecutive wrong PINs since the last correct one.</summary>
    public int FailedAttempts { get; init; }

    /// <summary>The earliest time a PIN is accepted again (UTC); <see langword="null"/> when no waiting time is running.</summary>
    public DateTimeOffset? RetryAllowedAtUtc { get; init; }

    /// <summary>True when the application was locked when it last stopped; it then starts locked whatever "lock at start" says.</summary>
    public bool WasLocked { get; init; }

    /// <summary>The drives to connect after the next unlock (disconnected by the lock, or held back at start). Never <see langword="null"/>.</summary>
    public IReadOnlyList<Guid> DrivesToConnect { get; init; } = [];
}

/// <summary>A snapshot of the lock for display and for decisions.</summary>
public sealed record AppLockStatus
{
    /// <summary>The status of an application without a PIN.</summary>
    public static AppLockStatus Disabled { get; } = new();

    /// <summary>The state. Default <see cref="AppLockState.Disabled"/>.</summary>
    public AppLockState State { get; init; } = AppLockState.Disabled;

    /// <summary>Why the application is locked; <see langword="null"/> while it is not locked.</summary>
    public LockReason? Reason { get; init; }

    /// <summary>Since when the application is locked (UTC); <see langword="null"/> while it is not locked.</summary>
    public DateTimeOffset? LockedSinceUtc { get; init; }

    /// <summary>Consecutive wrong PINs since the last correct one.</summary>
    public int FailedAttempts { get; init; }

    /// <summary>Wrong PINs still answered at once before a waiting time starts; 0 once waiting times apply.</summary>
    public int RemainingFreeAttempts { get; init; }

    /// <summary>The earliest time a PIN is accepted again (UTC), for the countdown of the lock screen; <see langword="null"/> unless the state is <see cref="AppLockState.LockedOut"/>.</summary>
    public DateTimeOffset? RetryAllowedAtUtc { get; init; }

    /// <summary>The drives that will be connected after the next unlock. Never <see langword="null"/>; empty unless "connect after unlock" is on.</summary>
    public IReadOnlyList<Guid> DrivesToConnect { get; init; } = [];

    /// <summary>True when a PIN is set (every state except <see cref="AppLockState.Disabled"/>).</summary>
    [JsonIgnore]
    public bool IsEnabled => State != AppLockState.Disabled;

    /// <summary>True in the states <see cref="AppLockState.Locked"/> and <see cref="AppLockState.LockedOut"/>: guarded operations are refused.</summary>
    [JsonIgnore]
    public bool IsLocked => State is AppLockState.Locked or AppLockState.LockedOut;
}

/// <summary>What a request to set, change or remove the PIN did.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PinChangeOutcome>))]
public enum PinChangeOutcome
{
    /// <summary>Done.</summary>
    Changed = 0,

    /// <summary>The new PIN does not have the required form; see <see cref="PinChangeResult.Problem"/>.</summary>
    InvalidNewPin = 1,

    /// <summary>The current PIN given with the request is wrong; the failure counter was increased.</summary>
    WrongCurrentPin = 2,

    /// <summary>PIN entry is refused for the time being; see <see cref="PinChangeResult.RetryAfter"/>.</summary>
    LockedOut = 3,

    /// <summary>A PIN is already set (set was asked for; use change).</summary>
    AlreadySet = 4,

    /// <summary>No PIN is set (change or remove was asked for).</summary>
    NotSet = 5,

    /// <summary>The application is locked; unlock first.</summary>
    Locked = 6,

    /// <summary>The verifier or the settings could not be stored; nothing changed.</summary>
    StoreFailed = 7,
}

/// <summary>The answer to a PIN change request.</summary>
public sealed record PinChangeResult
{
    /// <summary>What happened.</summary>
    public required PinChangeOutcome Outcome { get; init; }

    /// <summary>The defect of the new PIN for <see cref="PinChangeOutcome.InvalidNewPin"/>; otherwise <see cref="PinProblem.None"/>.</summary>
    public PinProblem Problem { get; init; }

    /// <summary>How long PIN entry stays refused, for <see cref="PinChangeOutcome.LockedOut"/> and, when the failure started a waiting time, for <see cref="PinChangeOutcome.WrongCurrentPin"/>; otherwise <see langword="null"/>.</summary>
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>True for <see cref="PinChangeOutcome.Changed"/>.</summary>
    [JsonIgnore]
    public bool Succeeded => Outcome == PinChangeOutcome.Changed;

    /// <summary>The string key of the message for the outcome (<see cref="SecurityStringKeys.Pin"/>); for an invalid new PIN the key of <see cref="Problem"/>.</summary>
    [JsonIgnore]
    public string MessageKey => Outcome == PinChangeOutcome.InvalidNewPin
        ? SecurityStringKeys.PinProblemMessage(Problem)
        : SecurityStringKeys.PinChangeMessage(Outcome);
}

/// <summary>What a PIN check found.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PinVerificationOutcome>))]
public enum PinVerificationOutcome
{
    /// <summary>The PIN is correct; the failure counter was reset.</summary>
    Correct = 0,

    /// <summary>The PIN is wrong; the failure counter was increased.</summary>
    Wrong = 1,

    /// <summary>PIN entry is refused for the time being; the PIN was not looked at.</summary>
    LockedOut = 2,

    /// <summary>No PIN is set.</summary>
    NotSet = 3,
}

/// <summary>The answer of <see cref="IAppLock.VerifyPinAsync"/>.</summary>
public sealed record PinVerificationResult
{
    /// <summary>What was found.</summary>
    public required PinVerificationOutcome Outcome { get; init; }

    /// <summary>Consecutive wrong PINs after this check.</summary>
    public int FailedAttempts { get; init; }

    /// <summary>Wrong PINs still answered at once before a waiting time starts.</summary>
    public int RemainingFreeAttempts { get; init; }

    /// <summary>How long PIN entry is refused from now; <see langword="null"/> when it is not.</summary>
    public TimeSpan? RetryAfter { get; init; }
}

/// <summary>A request to lock.</summary>
public sealed record AppLockRequest
{
    /// <summary>Why. Default <see cref="LockReason.Manual"/>.</summary>
    public LockReason Reason { get; init; } = LockReason.Manual;

    /// <summary>
    /// Whether the connected drives are disconnected as part of locking. <see langword="null"/> (the
    /// default) follows the settings: <see cref="LockSettings.DisconnectOnManualLock"/> for a manual lock,
    /// <see cref="LockSettings.DisconnectOnIdle"/> for an idle lock, never for the other reasons.
    /// </summary>
    public bool? DisconnectDrives { get; init; }
}

/// <summary>What a lock request did.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AppLockOutcome>))]
public enum AppLockOutcome
{
    /// <summary>The application is now locked by this call.</summary>
    Locked = 0,

    /// <summary>It was locked already; nothing changed (drives are not disconnected by a repeated request).</summary>
    AlreadyLocked = 1,

    /// <summary>No PIN is set; the application cannot be locked.</summary>
    NotEnabled = 2,
}

/// <summary>The answer of <see cref="IAppLock.LockAsync"/>.</summary>
public sealed record AppLockResult
{
    /// <summary>What happened.</summary>
    public required AppLockOutcome Outcome { get; init; }

    /// <summary>The drives that were disconnected as part of locking. Never <see langword="null"/>.</summary>
    public IReadOnlyList<Guid> DisconnectedDrives { get; init; } = [];

    /// <summary>The drives that should have been disconnected but could not be (they stay connected). Never <see langword="null"/>.</summary>
    public IReadOnlyList<Guid> DrivesStillConnected { get; init; } = [];
}

/// <summary>What an unlock attempt did.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<UnlockOutcome>))]
public enum UnlockOutcome
{
    /// <summary>The PIN was correct; the application is unlocked.</summary>
    Unlocked = 0,

    /// <summary>The PIN was wrong; the application stays locked and the failure counter was increased.</summary>
    WrongPin = 1,

    /// <summary>PIN entry is refused for the time being; the PIN was not looked at.</summary>
    LockedOut = 2,

    /// <summary>The application is not locked; nothing changed and the PIN was not looked at.</summary>
    NotLocked = 3,

    /// <summary>No PIN is set.</summary>
    NotEnabled = 4,
}

/// <summary>The answer of <see cref="IAppLock.UnlockAsync"/>.</summary>
public sealed record UnlockResult
{
    /// <summary>What happened.</summary>
    public required UnlockOutcome Outcome { get; init; }

    /// <summary>Consecutive wrong PINs after this attempt.</summary>
    public int FailedAttempts { get; init; }

    /// <summary>Wrong PINs still answered at once before a waiting time starts.</summary>
    public int RemainingFreeAttempts { get; init; }

    /// <summary>How long PIN entry is refused from now; <see langword="null"/> when it is not.</summary>
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>
    /// The drives the engine started to connect because of the unlock ("connect after unlock"). Their
    /// progress is reported through the ordinary drive events. Never <see langword="null"/>.
    /// </summary>
    public IReadOnlyList<Guid> ConnectingDrives { get; init; } = [];

    /// <summary>True for <see cref="UnlockOutcome.Unlocked"/>.</summary>
    [JsonIgnore]
    public bool Succeeded => Outcome == UnlockOutcome.Unlocked;
}

/// <summary>Data of <see cref="IAppLock.Changed"/>.</summary>
public sealed class AppLockChangedEventArgs : EventArgs
{
    /// <summary>Creates the event data.</summary>
    /// <param name="previous">The status before; must not be <see langword="null"/>.</param>
    /// <param name="current">The status now; must not be <see langword="null"/>.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public AppLockChangedEventArgs(AppLockStatus previous, AppLockStatus current)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(current);
        Previous = previous;
        Current = current;
    }

    /// <summary>The status before the change.</summary>
    public AppLockStatus Previous { get; }

    /// <summary>The status after the change.</summary>
    public AppLockStatus Current { get; }
}

/// <summary>What the idle rule asks for.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<IdleLockAction>))]
public enum IdleLockAction
{
    /// <summary>Nothing.</summary>
    None = 0,

    /// <summary>Lock the application.</summary>
    Lock = 1,

    /// <summary>Lock the application and disconnect the connected drives.</summary>
    LockAndDisconnect = 2,
}

/// <summary>
/// The operations of the application that the lock guards. While the application is locked a guarded
/// operation is refused, whichever surface or process asks for it.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<GuardedOperation>))]
public enum GuardedOperation
{
    /// <summary>Reading the drive list and the live state of the drives. Allowed while locked.</summary>
    ViewDrives = 0,

    /// <summary>Adding a drive. Refused.</summary>
    AddDrive = 1,

    /// <summary>Opening the properties of a drive, changing them, or reordering drives. Refused.</summary>
    EditDrive = 2,

    /// <summary>Removing a drive. Refused.</summary>
    RemoveDrive = 3,

    /// <summary>Connecting a drive, cancelling a connect, or signing in again on the user's request. Refused.</summary>
    ConnectDrive = 4,

    /// <summary>Disconnecting a drive on the user's request. Refused.</summary>
    DisconnectDrive = 5,

    /// <summary>Opening the settings page or reading the settings for display. Refused.</summary>
    ViewSettings = 6,

    /// <summary>Changing settings, application-level secrets or application registrations. Refused.</summary>
    ChangeSettings = 7,

    /// <summary>Exporting the configuration. Refused.</summary>
    ExportConfiguration = 8,

    /// <summary>Importing a configuration. Refused.</summary>
    ImportConfiguration = 9,

    /// <summary>Clearing or browsing the cache, and retrying, saving or discarding pending uploads. Refused.</summary>
    ManageCacheAndUploads = 10,

    /// <summary>Opening the process monitor. Refused.</summary>
    ViewProcessMonitor = 11,

    /// <summary>Opening a connected drive in the file manager from the application. Allowed: the drive is reachable in the file manager anyway.</summary>
    OpenInFileManager = 12,

    /// <summary>Answering a question the engine asks during a connect that is already running (one-time code, trust decision). Refused: the question is cancelled.</summary>
    AnswerPrompt = 13,

    /// <summary>Checking for updates and reading "about". Allowed.</summary>
    CheckForUpdate = 14,

    /// <summary>Exiting the application (which disconnects all drives). Allowed.</summary>
    Exit = 15,

    /// <summary>Setting, changing or removing the PIN. Refused; unlock first.</summary>
    ChangePin = 16,

    /// <summary>
    /// Operations on the items of a drive that are asked for through the application's own surface: quick
    /// copy, move and delete, the trash, earlier versions, share links, locks, check-out and the commands
    /// of the storage service, including the queries that prepare them (item state, menus). Refused. The
    /// same operations asked for by the file-manager integration on a mounted drive are not subject to the
    /// lock: they are file operations on a drive that stays usable to every program while the application
    /// is locked.
    /// </summary>
    ItemOperations = 17,
}

/// <summary>
/// The rules of the application lock that need no state: what is refused while locked, and when the idle
/// rule fires. Pure and thread-safe; used by the engine to enforce and by the user interface to grey out.
/// </summary>
public static class AppLockPolicy
{
    /// <summary>Tells whether an operation is refused while the application is locked.</summary>
    /// <remarks>
    /// Allowed while locked: <see cref="GuardedOperation.ViewDrives"/>,
    /// <see cref="GuardedOperation.OpenInFileManager"/>, <see cref="GuardedOperation.CheckForUpdate"/> and
    /// <see cref="GuardedOperation.Exit"/>. Everything else, including values this build does not know, is
    /// refused. The lock never stops what is already running: connected drives stay usable for every
    /// program, uploads continue, and the engine keeps reconnecting drives that lose their connection.
    /// Drives the lock itself disconnected stay disconnected until the application is unlocked.
    /// </remarks>
    /// <param name="operation">The operation.</param>
    /// <returns><see langword="true"/> when the operation must be refused in the locked states.</returns>
    public static bool IsRefusedWhileLocked(GuardedOperation operation) => operation switch
    {
        GuardedOperation.ViewDrives
            or GuardedOperation.OpenInFileManager
            or GuardedOperation.CheckForUpdate
            or GuardedOperation.Exit => false,
        _ => true,
    };

    /// <summary>Tells whether an operation may run in a given lock state.</summary>
    /// <param name="state">The lock state.</param>
    /// <param name="operation">The operation.</param>
    /// <returns><see langword="true"/> unless the state is locked or locked-out and the operation is refused while locked.</returns>
    public static bool IsAllowed(AppLockState state, GuardedOperation operation) =>
        state is not (AppLockState.Locked or AppLockState.LockedOut) || !IsRefusedWhileLocked(operation);

    /// <summary>Applies the idle rule.</summary>
    /// <param name="settings">The lock settings; must not be <see langword="null"/>.</param>
    /// <param name="state">The current lock state.</param>
    /// <param name="idleTime">Time since the last keyboard or mouse input in the user's session.</param>
    /// <returns>
    /// <see cref="IdleLockAction.None"/> unless the state is <see cref="AppLockState.Unlocked"/>, the lock is
    /// enabled, <see cref="LockSettings.IdleTimeSeconds"/> is positive and <paramref name="idleTime"/> has
    /// reached it; then <see cref="IdleLockAction.LockAndDisconnect"/> when
    /// <see cref="LockSettings.DisconnectOnIdle"/> is on, otherwise <see cref="IdleLockAction.Lock"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="settings"/> is <see langword="null"/>.</exception>
    public static IdleLockAction EvaluateIdle(LockSettings settings, AppLockState state, TimeSpan idleTime)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (state != AppLockState.Unlocked || !settings.Enabled || settings.IdleTimeSeconds <= 0
            || idleTime < TimeSpan.FromSeconds(settings.IdleTimeSeconds))
        {
            return IdleLockAction.None;
        }

        return settings.DisconnectOnIdle ? IdleLockAction.LockAndDisconnect : IdleLockAction.Lock;
    }

    /// <summary>Decides whether a lock request disconnects the connected drives.</summary>
    /// <param name="settings">The lock settings; must not be <see langword="null"/>.</param>
    /// <param name="request">The request; must not be <see langword="null"/>.</param>
    /// <returns><see cref="AppLockRequest.DisconnectDrives"/> when given; otherwise the setting that belongs to the request's reason (see <see cref="AppLockRequest.DisconnectDrives"/>).</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static bool ShouldDisconnect(LockSettings settings, AppLockRequest request)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(request);

        return request.DisconnectDrives ?? request.Reason switch
        {
            LockReason.Manual => settings.DisconnectOnManualLock,
            LockReason.Idle => settings.DisconnectOnIdle,
            _ => false,
        };
    }

    /// <summary>Decides the state the application starts in.</summary>
    /// <param name="settings">The lock settings; must not be <see langword="null"/>.</param>
    /// <param name="hasPin">Whether a PIN verifier is stored.</param>
    /// <param name="record">The persisted lock record; <see langword="null"/> when none exists.</param>
    /// <param name="now">The current time (UTC).</param>
    /// <returns>
    /// <see cref="AppLockState.Disabled"/> without a PIN or with the lock switched off;
    /// <see cref="AppLockState.LockedOut"/> when a waiting time from before the restart is still running;
    /// <see cref="AppLockState.Locked"/> when "lock at start" is on or the application was locked when it
    /// stopped; otherwise <see cref="AppLockState.Unlocked"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="settings"/> is <see langword="null"/>.</exception>
    public static AppLockState GetStartState(LockSettings settings, bool hasPin, AppLockRecord? record, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (!hasPin || !settings.Enabled)
        {
            return AppLockState.Disabled;
        }

        if (record?.RetryAllowedAtUtc is { } retryAt && retryAt > now)
        {
            return AppLockState.LockedOut;
        }

        return settings.LockAtStart || record?.WasLocked == true ? AppLockState.Locked : AppLockState.Unlocked;
    }
}

/// <summary>Supplies the time since the last user input; implemented over the operating system by the engine, replaced in tests.</summary>
public interface IIdleTimeSource
{
    /// <summary>Returns the time since the last keyboard or mouse input in the current user's session.</summary>
    /// <returns>The idle time; <see cref="TimeSpan.Zero"/> when it cannot be determined. Never negative. Never blocks.</returns>
    TimeSpan GetIdleTime();
}

/// <summary>
/// The application lock: a PIN gate in front of the application's own surface. It protects the drive
/// configuration and the settings from a passer-by; it does not encrypt anything and does not hide mounted
/// drives from programs (disconnecting on lock does that).
/// </summary>
/// <remarks>
/// <para><b>Ownership.</b> Implemented by the engine, which also enforces it: every engine entry point
/// checks <see cref="AppLockPolicy.IsAllowed"/> for its <see cref="GuardedOperation"/> and answers a refused
/// call with the "application is locked" error, so that no client can bypass the lock by talking to the
/// engine directly. The user interface additionally shows the lock screen in place of its content.</para>
/// <para><b>PIN.</b> Digits only, <see cref="PinPolicy.MinLength"/> to <see cref="PinPolicy.MaxLength"/>
/// long. Only a <see cref="PinVerifier"/> is stored. There is no recovery: a forgotten PIN can only be
/// removed by resetting the application's secret data. PINs passed to this interface travel from the user
/// interface to the engine only and are never logged.</para>
/// <para><b>Wrong PINs.</b> Counted across <see cref="UnlockAsync"/>, <see cref="VerifyPinAsync"/>,
/// <see cref="ChangePinAsync"/> and <see cref="RemovePinAsync"/> and answered according to
/// <see cref="PinRetryPolicy.Default"/>; the counter survives restarts.</para>
/// <para><b>Idle.</b> While unlocked the implementation polls an <see cref="IIdleTimeSource"/> (at least
/// every 5 seconds) and applies <see cref="AppLockPolicy.EvaluateIdle"/>.</para>
/// <para><b>Settings.</b> <see cref="SetPinAsync"/> and <see cref="RemovePinAsync"/> switch
/// <see cref="LockSettings.Enabled"/>; the other lock options are ordinary settings. Lock settings and the
/// verifier are never exported or imported.</para>
/// <para><b>Threading and errors.</b> All members are thread-safe; calls are serialised. Outcomes are
/// returned, not thrown; members throw only <see cref="ArgumentNullException"/> and, when cancelled before
/// anything changed, <see cref="OperationCanceledException"/>. <see cref="Changed"/> is raised on an
/// arbitrary thread after the new status is in force; handlers must not block for long.</para>
/// </remarks>
public interface IAppLock
{
    /// <summary>The current status. A snapshot; never <see langword="null"/>; never blocks.</summary>
    AppLockStatus Status { get; }

    /// <summary>
    /// Raised after every change of <see cref="Status"/>: state transitions, a changed failure counter, a
    /// started or elapsed waiting time, a changed list of drives to connect.
    /// </summary>
    event EventHandler<AppLockChangedEventArgs>? Changed;

    /// <summary>Sets the first PIN and thereby enables the lock.</summary>
    /// <param name="newPin">The PIN; must not be <see langword="null"/>.</param>
    /// <param name="lockNow">When true the application is locked at once (reason <see cref="LockReason.PinSet"/>); otherwise it stays unlocked.</param>
    /// <param name="cancellationToken">Cancels the call before anything is stored.</param>
    /// <returns>
    /// <see cref="PinChangeOutcome.Changed"/>, <see cref="PinChangeOutcome.InvalidNewPin"/>,
    /// <see cref="PinChangeOutcome.AlreadySet"/> or <see cref="PinChangeOutcome.StoreFailed"/>.
    /// </returns>
    ValueTask<PinChangeResult> SetPinAsync(string newPin, bool lockNow, CancellationToken cancellationToken);

    /// <summary>Replaces the PIN. Only while unlocked.</summary>
    /// <param name="currentPin">The PIN in force; must not be <see langword="null"/>.</param>
    /// <param name="newPin">The new PIN; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the call before anything is stored.</param>
    /// <returns>
    /// <see cref="PinChangeOutcome.Changed"/> (the failure counter is reset),
    /// <see cref="PinChangeOutcome.InvalidNewPin"/>, <see cref="PinChangeOutcome.WrongCurrentPin"/>,
    /// <see cref="PinChangeOutcome.LockedOut"/>, <see cref="PinChangeOutcome.NotSet"/>,
    /// <see cref="PinChangeOutcome.Locked"/> or <see cref="PinChangeOutcome.StoreFailed"/>.
    /// </returns>
    ValueTask<PinChangeResult> ChangePinAsync(string currentPin, string newPin, CancellationToken cancellationToken);

    /// <summary>Removes the PIN and thereby disables the lock. Only while unlocked.</summary>
    /// <param name="currentPin">The PIN in force; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the call before anything is stored.</param>
    /// <returns>
    /// <see cref="PinChangeOutcome.Changed"/> (verifier and lock record are deleted, the state becomes
    /// <see cref="AppLockState.Disabled"/>), <see cref="PinChangeOutcome.WrongCurrentPin"/>,
    /// <see cref="PinChangeOutcome.LockedOut"/>, <see cref="PinChangeOutcome.NotSet"/>,
    /// <see cref="PinChangeOutcome.Locked"/> or <see cref="PinChangeOutcome.StoreFailed"/>.
    /// </returns>
    ValueTask<PinChangeResult> RemovePinAsync(string currentPin, CancellationToken cancellationToken);

    /// <summary>
    /// Checks a PIN without locking or unlocking - for confirming a sensitive action while unlocked. Counts
    /// as an attempt: a wrong PIN increases the failure counter, a correct one resets it.
    /// </summary>
    /// <param name="pin">The PIN to check; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the call before the PIN is checked.</param>
    /// <returns>The outcome with the counters after the check.</returns>
    ValueTask<PinVerificationResult> VerifyPinAsync(string pin, CancellationToken cancellationToken);

    /// <summary>Locks the application.</summary>
    /// <remarks>
    /// The state becomes <see cref="AppLockState.Locked"/> first; then, when
    /// <see cref="AppLockPolicy.ShouldDisconnect"/> says so, every connected drive is disconnected: pending
    /// uploads are saved to the upload journal and sent at the next connection, open handles of programs
    /// become invalid. With <see cref="LockSettings.ConnectAfterUnlock"/> the disconnected drives are
    /// remembered in <see cref="AppLockStatus.DrivesToConnect"/>. The call returns when the disconnects
    /// have finished.
    /// </remarks>
    /// <param name="request">Why and how; <see langword="null"/> means a manual lock that follows the settings.</param>
    /// <param name="cancellationToken">Cancels the wait for the disconnects; the application stays locked.</param>
    /// <returns>The outcome and what happened to the drives.</returns>
    ValueTask<AppLockResult> LockAsync(AppLockRequest? request, CancellationToken cancellationToken);

    /// <summary>Tries to unlock the application with a PIN.</summary>
    /// <remarks>
    /// The lock screen calls this as the PIN is typed, once the entry has at least
    /// <see cref="PinPolicy.MinLength"/> digits; a call with a shorter or malformed PIN is answered
    /// <see cref="UnlockOutcome.WrongPin"/> without counting as an attempt. On success the failure counter
    /// is reset and, with <see cref="LockSettings.ConnectAfterUnlock"/>, the drives of
    /// <see cref="AppLockStatus.DrivesToConnect"/> start connecting; the call does not wait for them.
    /// </remarks>
    /// <param name="pin">The PIN; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the call before the PIN is checked.</param>
    /// <returns>The outcome with the counters after the attempt.</returns>
    ValueTask<UnlockResult> UnlockAsync(string pin, CancellationToken cancellationToken);
}

/// <summary>Convenience members over <see cref="IAppLock"/>.</summary>
public static class AppLockExtensions
{
    /// <summary>Tells whether an operation may run right now.</summary>
    /// <param name="appLock">The lock; must not be <see langword="null"/>.</param>
    /// <param name="operation">The operation.</param>
    /// <returns><see cref="AppLockPolicy.IsAllowed"/> for the lock's current state.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="appLock"/> is <see langword="null"/>.</exception>
    public static bool IsAllowed(this IAppLock appLock, GuardedOperation operation)
    {
        ArgumentNullException.ThrowIfNull(appLock);
        return AppLockPolicy.IsAllowed(appLock.Status.State, operation);
    }
}
