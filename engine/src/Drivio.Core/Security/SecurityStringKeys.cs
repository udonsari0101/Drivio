using Drivio.Core.Providers;

namespace Drivio.Core.Security;

/// <summary>
/// Every string key the application-lock and secret-store contracts refer to: the lock screen, the PIN
/// dialogs, lock states and reasons, and the messages of secret-store failures.
/// </summary>
/// <remarks>
/// Keys follow the convention of <see cref="ProviderStringKeys"/>: dot-separated lower-case words of
/// letters and digits. <see cref="All"/> is the complete list.
/// </remarks>
public static class SecurityStringKeys
{
    /// <summary>Every key introduced by the security contracts, distinct, in ordinal order.</summary>
    public static IReadOnlyList<string> All { get; } = BuildAll();

    /// <summary>The name key of a lock state.</summary>
    /// <param name="state">The state.</param>
    /// <returns>A key of <see cref="Lock"/>.</returns>
    public static string StateName(AppLockState state) => state switch
    {
        AppLockState.Unlocked => Lock.StateUnlocked,
        AppLockState.Locked => Lock.StateLocked,
        AppLockState.LockedOut => Lock.StateLockedOut,
        _ => Lock.StateDisabled,
    };

    /// <summary>The key of the sentence that tells why the application is locked.</summary>
    /// <param name="reason">The reason.</param>
    /// <returns>A key of <see cref="Lock"/>.</returns>
    public static string ReasonMessage(LockReason reason) => reason switch
    {
        LockReason.Idle => Lock.ReasonIdle,
        LockReason.Startup => Lock.ReasonStartup,
        LockReason.PinSet => Lock.ReasonPinSet,
        _ => Lock.ReasonManual,
    };

    /// <summary>The message key of a PIN defect.</summary>
    /// <param name="problem">The defect.</param>
    /// <returns>A key of <see cref="Pin"/>; <see cref="Pin.ProblemEmpty"/> for <see cref="PinProblem.None"/> and undefined values.</returns>
    public static string PinProblemMessage(PinProblem problem) => problem switch
    {
        PinProblem.TooShort => Pin.ProblemTooShort,
        PinProblem.TooLong => Pin.ProblemTooLong,
        PinProblem.NotDigits => Pin.ProblemNotDigits,
        PinProblem.Mismatch => Pin.ProblemMismatch,
        _ => Pin.ProblemEmpty,
    };

    /// <summary>The message key of a PIN change outcome.</summary>
    /// <param name="outcome">The outcome.</param>
    /// <returns>A key of <see cref="Pin"/>.</returns>
    public static string PinChangeMessage(PinChangeOutcome outcome) => outcome switch
    {
        PinChangeOutcome.Changed => Pin.Changed,
        PinChangeOutcome.InvalidNewPin => Pin.Invalid,
        PinChangeOutcome.WrongCurrentPin => Pin.WrongCurrent,
        PinChangeOutcome.LockedOut => Lock.LockedOut,
        PinChangeOutcome.AlreadySet => Pin.AlreadySet,
        PinChangeOutcome.NotSet => Pin.NotSet,
        PinChangeOutcome.Locked => Lock.Refused,
        _ => Pin.StoreFailed,
    };

    /// <summary>The message key of a secret-store failure.</summary>
    /// <param name="kind">The failure kind.</param>
    /// <returns>A key of <see cref="SecretStore"/>.</returns>
    public static string SecretStoreError(SecretStoreErrorKind kind) => kind switch
    {
        SecretStoreErrorKind.ProtectionUnavailable => SecretStore.ProtectionUnavailable,
        SecretStoreErrorKind.ProtectionFailed => SecretStore.ProtectionFailed,
        SecretStoreErrorKind.Corrupted => SecretStore.Corrupted,
        SecretStoreErrorKind.StorageFailed => SecretStore.StorageFailed,
        _ => SecretStore.Unknown,
    };

    private static IReadOnlyList<string> BuildAll()
    {
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string key in Lock.All.Concat(Pin.All).Concat(SecretStore.All))
        {
            keys.Add(key);
        }

        return Array.AsReadOnly(keys.ToArray());
    }

    /// <summary>Texts of the lock screen, the lock commands and the lock states.</summary>
    public static class Lock
    {
        /// <summary>Command: lock now (title bar, notification-area menu, tools panel).</summary>
        public const string LockNow = "lock.command.lock";

        /// <summary>Command: unlock (notification-area menu; shows the lock screen).</summary>
        public const string Unlock = "lock.command.unlock";

        /// <summary>Lock screen: prompt above the PIN box.</summary>
        public const string EnterPin = "lock.screen.enter.pin";

        /// <summary>Lock screen: the PIN is being checked.</summary>
        public const string Checking = "lock.screen.checking";

        /// <summary>Lock screen: wrong PIN. Argument: attempts left before a waiting time starts.</summary>
        public const string WrongPin = "lock.screen.wrong.pin";

        /// <summary>Lock screen and PIN dialogs: too many wrong PINs, entry is refused. Argument: remaining time.</summary>
        public const string LockedOut = "lock.screen.locked.out";

        /// <summary>Lock screen: drives are being connected after unlocking. Argument: number of drives.</summary>
        public const string ConnectingDrives = "lock.screen.connecting.drives";

        /// <summary>Lock screen: drives were disconnected by the lock. Argument: number of drives.</summary>
        public const string DrivesDisconnected = "lock.screen.drives.disconnected";

        /// <summary>Message of an operation refused because the application is locked.</summary>
        public const string Refused = "lock.refused";

        /// <summary>Why locked: locked by the user.</summary>
        public const string ReasonManual = "lock.reason.manual";

        /// <summary>Why locked: no input for the idle time.</summary>
        public const string ReasonIdle = "lock.reason.idle";

        /// <summary>Why locked: the application started locked.</summary>
        public const string ReasonStartup = "lock.reason.startup";

        /// <summary>Why locked: the PIN was just set.</summary>
        public const string ReasonPinSet = "lock.reason.pin.set";

        /// <summary>State name: no PIN set.</summary>
        public const string StateDisabled = "lock.state.disabled";

        /// <summary>State name: unlocked.</summary>
        public const string StateUnlocked = "lock.state.unlocked";

        /// <summary>State name: locked.</summary>
        public const string StateLocked = "lock.state.locked";

        /// <summary>State name: locked, PIN entry refused for a while.</summary>
        public const string StateLockedOut = "lock.state.locked.out";

        internal static IReadOnlyList<string> All { get; } =
        [
            LockNow, Unlock, EnterPin, Checking, WrongPin, LockedOut, ConnectingDrives, DrivesDisconnected, Refused,
            ReasonManual, ReasonIdle, ReasonStartup, ReasonPinSet, StateDisabled, StateUnlocked, StateLocked,
            StateLockedOut,
        ];
    }

    /// <summary>Texts of the PIN set-up, change and removal dialogs.</summary>
    public static class Pin
    {
        /// <summary>Dialog title: set a PIN.</summary>
        public const string SetupTitle = "lock.pin.setup.title";

        /// <summary>Dialog title: change the PIN.</summary>
        public const string ChangeTitle = "lock.pin.change.title";

        /// <summary>Dialog title: remove the PIN.</summary>
        public const string RemoveTitle = "lock.pin.remove.title";

        /// <summary>Caption: current PIN.</summary>
        public const string Current = "lock.pin.current";

        /// <summary>Caption: new PIN.</summary>
        public const string New = "lock.pin.new";

        /// <summary>Caption: new PIN, repeated.</summary>
        public const string Confirm = "lock.pin.confirm";

        /// <summary>Explanation: form of a PIN. Arguments: minimum length, maximum length.</summary>
        public const string Rules = "lock.pin.rules";

        /// <summary>Warning: a forgotten PIN cannot be recovered.</summary>
        public const string NoRecovery = "lock.pin.no.recovery";

        /// <summary>Problem: nothing entered.</summary>
        public const string ProblemEmpty = "lock.pin.problem.empty";

        /// <summary>Problem: too short. Argument: minimum length.</summary>
        public const string ProblemTooShort = "lock.pin.problem.too.short";

        /// <summary>Problem: too long. Argument: maximum length.</summary>
        public const string ProblemTooLong = "lock.pin.problem.too.long";

        /// <summary>Problem: only digits are allowed.</summary>
        public const string ProblemNotDigits = "lock.pin.problem.not.digits";

        /// <summary>Problem: the two entries differ.</summary>
        public const string ProblemMismatch = "lock.pin.problem.mismatch";

        /// <summary>Result: the PIN was set, changed or removed.</summary>
        public const string Changed = "lock.pin.changed";

        /// <summary>Result: the new PIN is not acceptable.</summary>
        public const string Invalid = "lock.pin.invalid";

        /// <summary>Result: the current PIN is wrong.</summary>
        public const string WrongCurrent = "lock.pin.wrong.current";

        /// <summary>Result: a PIN is already set.</summary>
        public const string AlreadySet = "lock.pin.already.set";

        /// <summary>Result: no PIN is set.</summary>
        public const string NotSet = "lock.pin.not.set";

        /// <summary>Result: the PIN could not be stored.</summary>
        public const string StoreFailed = "lock.pin.store.failed";

        internal static IReadOnlyList<string> All { get; } =
        [
            SetupTitle, ChangeTitle, RemoveTitle, Current, New, Confirm, Rules, NoRecovery, ProblemEmpty,
            ProblemTooShort, ProblemTooLong, ProblemNotDigits, ProblemMismatch, Changed, Invalid, WrongCurrent,
            AlreadySet, NotSet, StoreFailed,
        ];
    }

    /// <summary>Messages of secret-store failures (<see cref="SecretStoreErrorKind"/>).</summary>
    public static class SecretStore
    {
        /// <summary>Unclassified failure of the secret store.</summary>
        public const string Unknown = "error.secrets.unknown";

        /// <summary>Windows cannot protect data for this user right now.</summary>
        public const string ProtectionUnavailable = "error.secrets.protection.unavailable";

        /// <summary>The protected data cannot be opened by this user on this computer.</summary>
        public const string ProtectionFailed = "error.secrets.protection.failed";

        /// <summary>The stored sign-in data of a drive is damaged; the user has to sign in again.</summary>
        public const string Corrupted = "error.secrets.corrupted";

        /// <summary>The secret store's files cannot be read or written.</summary>
        public const string StorageFailed = "error.secrets.storage.failed";

        internal static IReadOnlyList<string> All { get; } =
        [
            Unknown, ProtectionUnavailable, ProtectionFailed, Corrupted, StorageFailed,
        ];
    }
}
