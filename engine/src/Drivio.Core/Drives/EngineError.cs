using System.Text.Json.Serialization;
using Drivio.Core.FileSystem;
using Drivio.Core.Settings;
using Drivio.Core.Storage;

namespace Drivio.Core.Drives;

/// <summary>
/// The kinds of failure the engine itself reports for a drive operation or a control request. Failures of
/// the storage are not duplicated here: they are wrapped as <see cref="Storage"/> and keep their own
/// <see cref="StorageErrorKind"/>.
/// </summary>
/// <remarks>The numeric values are stable; new kinds are appended within their group, existing values are never reused.</remarks>
[JsonConverter(typeof(JsonStringEnumConverter<EngineErrorKind>))]
public enum EngineErrorKind
{
    /// <summary>A failure without a more specific kind.</summary>
    Unknown = 0,

    // ---- file-system driver

    /// <summary>The file-system driver is not installed; nothing can be mounted.</summary>
    DriverNotInstalled = 10,

    /// <summary>The installed file-system driver is older than the oldest supported version.</summary>
    DriverVersionUnsupported = 11,

    /// <summary>The file-system driver was installed or updated; Windows must restart before it works.</summary>
    DriverRebootRequired = 12,

    /// <summary>The file-system driver is installed but could not be loaded or refused to create the file system.</summary>
    DriverFailure = 13,

    // ---- mounting

    /// <summary>The drive asks for an automatic letter and no letter is free.</summary>
    NoFreeDriveLetter = 20,

    /// <summary>The drive letter or the mount folder is not a valid mount point.</summary>
    InvalidMountPoint = 21,

    /// <summary>The drive letter, the mount folder or the network name is already in use.</summary>
    MountPointInUse = 22,

    /// <summary>The mount folder is not empty, does not exist, or lies where folder mounts are not possible.</summary>
    MountFolderUnusable = 23,

    /// <summary>This kind of mount is not possible in the current process or with the installed driver.</summary>
    MountNotPossible = 24,

    /// <summary>Windows refused the mount for lack of rights.</summary>
    MountAccessDenied = 25,

    /// <summary>The mount failed for another reason.</summary>
    MountFailed = 26,

    /// <summary>The mount did not complete in time and was undone.</summary>
    MountTimeout = 27,

    /// <summary>The drive could not be unmounted; it stays connected.</summary>
    UnmountFailed = 28,

    // ---- configuration

    /// <summary>The drive definition violates a rule; <see cref="EngineError.OptionKey"/> names the option when one is at fault.</summary>
    InvalidDriveDefinition = 40,

    /// <summary>The drive's storage kind is not in this build's catalogue.</summary>
    UnknownStorage = 41,

    /// <summary>The storage kind is known but this build has no provider for it.</summary>
    StorageNotImplemented = 42,

    /// <summary>The stored drives or settings could not be read.</summary>
    StoreUnreadable = 43,

    /// <summary>The drives or settings could not be written.</summary>
    StoreWriteFailed = 44,

    /// <summary>The stored data was written by a newer build.</summary>
    SchemaTooNew = 45,

    // ---- drive

    /// <summary>Another operation on the drive is in progress.</summary>
    DriveBusy = 60,

    /// <summary>No drive with that id exists (the caller's list is stale).</summary>
    DriveNotFound = 61,

    /// <summary>The drive is already connected.</summary>
    AlreadyConnected = 62,

    /// <summary>The operation needs a connected drive.</summary>
    NotConnected = 63,

    /// <summary>The connection of a connected drive was lost; the engine reconnects.</summary>
    ConnectionClosed = 64,

    /// <summary>Files on the drive are open or changes are not uploaded yet; the disconnect was not carried out.</summary>
    DriveInUse = 65,

    /// <summary>A drive with that id already exists.</summary>
    DriveAlreadyExists = 66,

    // ---- storage

    /// <summary>The storage reported a failure; <see cref="EngineError.Storage"/> carries it.</summary>
    Storage = 80,

    // ---- network

    /// <summary>The machine has no network connectivity at all.</summary>
    NetworkUnavailable = 90,

    // ---- cache

    /// <summary>Reading from the cache folder failed.</summary>
    CacheRead = 100,

    /// <summary>Writing to the cache folder failed.</summary>
    CacheWrite = 101,

    /// <summary>The cache disk has too little free space.</summary>
    CacheDiskFull = 102,

    /// <summary>The cache folder cannot be used (missing, not on a local disk, access denied).</summary>
    CacheFailure = 103,

    // ---- secrets

    /// <summary>The secret store cannot be used for this Windows user.</summary>
    SecretStoreUnavailable = 110,

    /// <summary>A secret could not be read, protected or written.</summary>
    SecretStoreFailed = 111,

    // ---- control channel

    /// <summary>The user interface and the engine speak different protocol versions.</summary>
    ProtocolVersionMismatch = 120,

    /// <summary>The engine already serves its maximum number of clients.</summary>
    TooManyClients = 121,

    /// <summary>The engine process is not running or does not answer.</summary>
    EngineUnavailable = 122,

    // ---- application lock and prompts

    /// <summary>The application is locked; the operation is refused until it is unlocked.</summary>
    AppLocked = 130,

    /// <summary>A question the engine asked (credentials, one-time code, trust decision) was not answered in time.</summary>
    PromptTimeout = 131,

    // ---- general

    /// <summary>The operation was cancelled by the user. Never shown as an error.</summary>
    Cancelled = 140,

    /// <summary>The operation did not complete in time.</summary>
    Timeout = 141,

    /// <summary>The engine does not offer the operation (in this build or for this drive).</summary>
    NotSupported = 142,

    /// <summary>A defect in the engine.</summary>
    Internal = 150,
}

/// <summary>What the user can do about an error; the buttons a dialog or a notification offers besides "close".</summary>
[Flags]
[JsonConverter(typeof(JsonStringEnumConverter<ErrorActions>))]
public enum ErrorActions
{
    /// <summary>Nothing.</summary>
    None = 0,

    /// <summary>Try the same operation again.</summary>
    Retry = 1 << 0,

    /// <summary>Sign in to the storage again (credential prompt or browser).</summary>
    SignIn = 1 << 1,

    /// <summary>Open the drive's properties.</summary>
    EditDrive = 1 << 2,

    /// <summary>Install, update or repair the file-system driver, or restart Windows.</summary>
    FixDriver = 1 << 3,

    /// <summary>Open the proxy section of the settings.</summary>
    OpenProxySettings = 1 << 4,

    /// <summary>Open the cache section of the settings.</summary>
    OpenCacheSettings = 1 << 5,

    /// <summary>Unlock the application.</summary>
    Unlock = 1 << 6,

    /// <summary>Restart the engine process.</summary>
    RestartEngine = 1 << 7,
}

/// <summary>
/// One failure as the engine reports it to its clients: in a drive's status, as the result of a control
/// request, and in the connection-error dialog.
/// </summary>
/// <remarks>
/// Immutable and serialisable. <see cref="Message"/> is English diagnostic text for logs and never contains
/// a secret; user interfaces show the localised text for <see cref="MessageKey"/> with
/// <see cref="Arguments"/> inserted and may append <see cref="Message"/> as detail.
/// </remarks>
public sealed record EngineError
{
    /// <summary>The category.</summary>
    public required EngineErrorKind Kind { get; init; }

    /// <summary>Diagnostic text for logs; never <see langword="null"/>, may be empty.</summary>
    public string Message { get; init; } = string.Empty;

    /// <summary>The drive the failure concerns; <see langword="null"/> for failures that concern no single drive.</summary>
    public Guid? DriveId { get; init; }

    /// <summary>The storage failure for <see cref="EngineErrorKind.Storage"/>; otherwise <see langword="null"/>.</summary>
    public StorageError? Storage { get; init; }

    /// <summary>The mount failure when the error came from the mounter; otherwise <see langword="null"/>.</summary>
    public MountError? Mount { get; init; }

    /// <summary>
    /// For <see cref="EngineErrorKind.InvalidDriveDefinition"/>: the option at fault
    /// (<see cref="DriveOptionKeys"/>), when one can be named; otherwise <see langword="null"/>.
    /// </summary>
    public string? OptionKey { get; init; }

    /// <summary>Values to insert into the message of <see cref="MessageKey"/>, in the order it expects them. Invariant text; never <see langword="null"/>.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>When the failure occurred (UTC); <see langword="null"/> when not recorded.</summary>
    public DateTimeOffset? OccurredUtc { get; init; }

    /// <summary>The kind of the wrapped storage failure; <see langword="null"/> when there is none.</summary>
    [JsonIgnore]
    public StorageErrorKind? StorageKind => Storage?.Kind;

    /// <summary>
    /// The string key of the user-visible text: the storage failure's own key for
    /// <see cref="EngineErrorKind.Storage"/>, the mount failure's own key when <see cref="Mount"/> is
    /// present, otherwise <see cref="GetMessageKey"/> of <see cref="Kind"/>.
    /// </summary>
    [JsonIgnore]
    public string MessageKey => Kind == EngineErrorKind.Storage && Storage is not null
        ? Storage.MessageKey
        : Mount is not null ? Mount.MessageKey : GetMessageKey(Kind);

    /// <summary>
    /// True when the same operation may succeed later without the user doing anything: a transient storage
    /// failure, lost connectivity, a busy drive, a time-out. The engine's reconnect policy acts on it.
    /// </summary>
    [JsonIgnore]
    public bool IsTransient => Kind switch
    {
        EngineErrorKind.Storage => Storage is { IsTransient: true } || (Storage?.Kind.IsTransient() ?? false),
        EngineErrorKind.NetworkUnavailable
            or EngineErrorKind.ConnectionClosed
            or EngineErrorKind.DriveBusy
            or EngineErrorKind.Timeout
            or EngineErrorKind.MountTimeout => true,
        _ => false,
    };

    /// <summary>
    /// True when the user has to sign in to the storage again before the drive can connect: the storage
    /// failure is <see cref="StorageErrorKind.AuthenticationRequired"/> or
    /// <see cref="StorageErrorKind.InteractionRequired"/>.
    /// </summary>
    [JsonIgnore]
    public bool RequiresSignIn =>
        Storage?.Kind is StorageErrorKind.AuthenticationRequired or StorageErrorKind.InteractionRequired;

    /// <summary>
    /// True when nothing is shown for this failure: the user cancelled (the operation or an interactive
    /// sign-in).
    /// </summary>
    [JsonIgnore]
    public bool IsSilent =>
        Kind == EngineErrorKind.Cancelled || Storage?.Kind == StorageErrorKind.AuthenticationCanceled;

    /// <summary>The actions to offer for this failure. Pure.</summary>
    /// <returns>
    /// Nothing for silent failures; "sign in" and "retry" when the storage wants a new sign-in; the proxy
    /// settings for proxy sign-in; the drive's properties for configuration, trust and mount-point
    /// problems; the driver fix for driver problems; the cache settings for cache problems; "unlock" while
    /// locked; "restart engine" for channel problems; otherwise "retry".
    /// </returns>
    public ErrorActions GetSuggestedActions()
    {
        if (IsSilent)
        {
            return ErrorActions.None;
        }

        if (Kind == EngineErrorKind.Storage)
        {
            return Storage?.Kind switch
            {
                StorageErrorKind.AuthenticationRequired or StorageErrorKind.InteractionRequired
                    => ErrorActions.SignIn | ErrorActions.Retry,
                StorageErrorKind.ProxyAuthenticationRequired => ErrorActions.OpenProxySettings | ErrorActions.Retry,
                StorageErrorKind.UntrustedServer => ErrorActions.Retry | ErrorActions.EditDrive,
                StorageErrorKind.InvalidConfiguration => ErrorActions.EditDrive,
                StorageErrorKind.AccessDenied => ErrorActions.SignIn | ErrorActions.Retry | ErrorActions.EditDrive,
                _ => ErrorActions.Retry,
            };
        }

        return Kind switch
        {
            EngineErrorKind.DriverNotInstalled
                or EngineErrorKind.DriverVersionUnsupported
                or EngineErrorKind.DriverRebootRequired
                or EngineErrorKind.DriverFailure => ErrorActions.FixDriver,
            EngineErrorKind.NoFreeDriveLetter
                or EngineErrorKind.InvalidMountPoint
                or EngineErrorKind.MountPointInUse
                or EngineErrorKind.MountFolderUnusable
                or EngineErrorKind.MountNotPossible => ErrorActions.EditDrive | ErrorActions.Retry,
            EngineErrorKind.InvalidDriveDefinition => ErrorActions.EditDrive,
            EngineErrorKind.UnknownStorage
                or EngineErrorKind.StorageNotImplemented
                or EngineErrorKind.SchemaTooNew
                or EngineErrorKind.DriveNotFound
                or EngineErrorKind.DriveAlreadyExists
                or EngineErrorKind.AlreadyConnected
                or EngineErrorKind.NotSupported => ErrorActions.None,
            EngineErrorKind.CacheRead
                or EngineErrorKind.CacheWrite
                or EngineErrorKind.CacheDiskFull
                or EngineErrorKind.CacheFailure => ErrorActions.OpenCacheSettings | ErrorActions.Retry,
            EngineErrorKind.AppLocked => ErrorActions.Unlock,
            EngineErrorKind.ProtocolVersionMismatch
                or EngineErrorKind.EngineUnavailable => ErrorActions.RestartEngine,
            _ => ErrorActions.Retry,
        };
    }

    /// <summary>Returns the string key of the user-visible text for a kind: <c>error.engine.</c> followed by the dot-separated lower-case words of the kind.</summary>
    /// <param name="kind">The kind.</param>
    /// <returns>The key; <c>error.engine.unknown</c> for undefined values. <see cref="EngineErrorKind.Storage"/> has a generic key used only when no storage failure is attached.</returns>
    public static string GetMessageKey(EngineErrorKind kind) => kind switch
    {
        EngineErrorKind.DriverNotInstalled => "error.engine.driver.not.installed",
        EngineErrorKind.DriverVersionUnsupported => "error.engine.driver.version.unsupported",
        EngineErrorKind.DriverRebootRequired => "error.engine.driver.reboot.required",
        EngineErrorKind.DriverFailure => "error.engine.driver.failure",
        EngineErrorKind.NoFreeDriveLetter => "error.engine.no.free.drive.letter",
        EngineErrorKind.InvalidMountPoint => "error.engine.invalid.mount.point",
        EngineErrorKind.MountPointInUse => "error.engine.mount.point.in.use",
        EngineErrorKind.MountFolderUnusable => "error.engine.mount.folder.unusable",
        EngineErrorKind.MountNotPossible => "error.engine.mount.not.possible",
        EngineErrorKind.MountAccessDenied => "error.engine.mount.access.denied",
        EngineErrorKind.MountFailed => "error.engine.mount.failed",
        EngineErrorKind.MountTimeout => "error.engine.mount.timeout",
        EngineErrorKind.UnmountFailed => "error.engine.unmount.failed",
        EngineErrorKind.InvalidDriveDefinition => "error.engine.invalid.drive.definition",
        EngineErrorKind.UnknownStorage => "error.engine.unknown.storage",
        EngineErrorKind.StorageNotImplemented => "error.engine.storage.not.implemented",
        EngineErrorKind.StoreUnreadable => "error.engine.store.unreadable",
        EngineErrorKind.StoreWriteFailed => "error.engine.store.write.failed",
        EngineErrorKind.SchemaTooNew => "error.engine.schema.too.new",
        EngineErrorKind.DriveBusy => "error.engine.drive.busy",
        EngineErrorKind.DriveNotFound => "error.engine.drive.not.found",
        EngineErrorKind.AlreadyConnected => "error.engine.already.connected",
        EngineErrorKind.NotConnected => "error.engine.not.connected",
        EngineErrorKind.ConnectionClosed => "error.engine.connection.closed",
        EngineErrorKind.DriveInUse => "error.engine.drive.in.use",
        EngineErrorKind.DriveAlreadyExists => "error.engine.drive.already.exists",
        EngineErrorKind.Storage => "error.engine.storage",
        EngineErrorKind.NetworkUnavailable => "error.engine.network.unavailable",
        EngineErrorKind.CacheRead => "error.engine.cache.read",
        EngineErrorKind.CacheWrite => "error.engine.cache.write",
        EngineErrorKind.CacheDiskFull => "error.engine.cache.disk.full",
        EngineErrorKind.CacheFailure => "error.engine.cache.failure",
        EngineErrorKind.SecretStoreUnavailable => "error.engine.secret.store.unavailable",
        EngineErrorKind.SecretStoreFailed => "error.engine.secret.store.failed",
        EngineErrorKind.ProtocolVersionMismatch => "error.engine.protocol.version.mismatch",
        EngineErrorKind.TooManyClients => "error.engine.too.many.clients",
        EngineErrorKind.EngineUnavailable => "error.engine.engine.unavailable",
        EngineErrorKind.AppLocked => "error.engine.app.locked",
        EngineErrorKind.PromptTimeout => "error.engine.prompt.timeout",
        EngineErrorKind.Cancelled => "error.engine.cancelled",
        EngineErrorKind.Timeout => "error.engine.timeout",
        EngineErrorKind.NotSupported => "error.engine.not.supported",
        EngineErrorKind.Internal => "error.engine.internal",
        _ => "error.engine.unknown",
    };

    /// <summary>Creates an error of a kind.</summary>
    /// <param name="kind">The category.</param>
    /// <param name="message">Diagnostic text; <see langword="null"/> becomes empty.</param>
    /// <param name="driveId">The drive concerned, when there is one.</param>
    /// <returns>The error.</returns>
    public static EngineError Create(EngineErrorKind kind, string? message = null, Guid? driveId = null) =>
        new() { Kind = kind, Message = message ?? string.Empty, DriveId = driveId };

    /// <summary>Wraps a storage failure.</summary>
    /// <param name="error">The storage failure; must not be <see langword="null"/>.</param>
    /// <param name="driveId">The drive concerned, when there is one.</param>
    /// <returns>An error of kind <see cref="EngineErrorKind.Storage"/> - or <see cref="EngineErrorKind.Cancelled"/> for a cancelled sign-in - with the storage failure attached.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="error"/> is <see langword="null"/>.</exception>
    public static EngineError FromStorage(StorageError error, Guid? driveId = null)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new EngineError
        {
            Kind = error.Kind == StorageErrorKind.AuthenticationCanceled ? EngineErrorKind.Cancelled : EngineErrorKind.Storage,
            Message = error.Message,
            DriveId = driveId,
            Storage = error,
            OptionKey = error.SettingKey is { } settingKey ? DriveOptionKeys.Setting(settingKey) : null,
        };
    }

    /// <summary>Translates a problem of a configuration store (<see cref="IDriveStore"/>, <see cref="ISettingsStore"/>).</summary>
    /// <param name="error">The store's problem; must not be <see langword="null"/>.</param>
    /// <returns>
    /// An error of kind <see cref="EngineErrorKind.StoreUnreadable"/>, <see cref="EngineErrorKind.StoreWriteFailed"/>
    /// or <see cref="EngineErrorKind.SchemaTooNew"/> with the store's diagnostic text. The message of
    /// <see cref="EngineErrorKind.SchemaTooNew"/> gets the version found and the version this build writes
    /// as its arguments when the store reported the version found.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="error"/> is <see langword="null"/>.</exception>
    public static EngineError FromStore(StoreError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new EngineError
        {
            Kind = error.Kind switch
            {
                StoreErrorKind.WriteFailed => EngineErrorKind.StoreWriteFailed,
                StoreErrorKind.SchemaTooNew => EngineErrorKind.SchemaTooNew,
                _ => EngineErrorKind.StoreUnreadable,
            },
            Message = error.Message,
            Arguments = error is { Kind: StoreErrorKind.SchemaTooNew, FoundSchemaVersion: { } found }
                ?
                [
                    found.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    DriveSchema.CurrentVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ]
                : [],
        };
    }

    /// <summary>Wraps a mount failure.</summary>
    /// <param name="error">The mount failure; must not be <see langword="null"/>.</param>
    /// <param name="driveId">The drive concerned, when there is one.</param>
    /// <returns>An error whose kind is <see cref="MapMountErrorKind"/> of the mount failure's kind, with the mount failure attached.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="error"/> is <see langword="null"/>.</exception>
    public static EngineError FromMount(MountError error, Guid? driveId = null)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new EngineError
        {
            Kind = MapMountErrorKind(error.Kind),
            Message = error.Message,
            DriveId = driveId,
            Mount = error,
        };
    }

    /// <summary>
    /// Translates any exception into an error: a <see cref="StorageException"/> (or anything
    /// <see cref="StorageException.From"/> can classify) is wrapped with <see cref="FromStorage"/>;
    /// <see cref="OperationCanceledException"/> becomes <see cref="EngineErrorKind.Cancelled"/>.
    /// </summary>
    /// <param name="exception">The exception; must not be <see langword="null"/>.</param>
    /// <param name="driveId">The drive concerned, when there is one.</param>
    /// <returns>The error. Never throws for any exception type.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="exception"/> is <see langword="null"/>.</exception>
    public static EngineError FromException(Exception exception, Guid? driveId = null)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception is OperationCanceledException
            ? Create(EngineErrorKind.Cancelled, exception.Message, driveId)
            : FromStorage(StorageError.FromException(exception), driveId);
    }

    /// <summary>The engine error kind that corresponds to a mount failure kind.</summary>
    /// <param name="kind">The mount failure kind.</param>
    /// <returns>The driver kinds one to one; the mount-point kinds grouped as documented on <see cref="EngineErrorKind"/>; <see cref="EngineErrorKind.MountFailed"/> for everything without a closer match.</returns>
    public static EngineErrorKind MapMountErrorKind(MountErrorKind kind) => kind switch
    {
        MountErrorKind.InvalidOptions or MountErrorKind.InvalidUncPrefix => EngineErrorKind.InvalidDriveDefinition,
        MountErrorKind.InvalidMountPoint => EngineErrorKind.InvalidMountPoint,
        MountErrorKind.DriverNotInstalled => EngineErrorKind.DriverNotInstalled,
        MountErrorKind.DriverVersionUnsupported => EngineErrorKind.DriverVersionUnsupported,
        MountErrorKind.DriverRebootRequired => EngineErrorKind.DriverRebootRequired,
        MountErrorKind.DriverFailure => EngineErrorKind.DriverFailure,
        MountErrorKind.MountPointInUse or MountErrorKind.UncPrefixInUse => EngineErrorKind.MountPointInUse,
        MountErrorKind.NoFreeDriveLetter => EngineErrorKind.NoFreeDriveLetter,
        MountErrorKind.FolderNotEmpty
            or MountErrorKind.FolderNotFound
            or MountErrorKind.FolderLocationUnsupported => EngineErrorKind.MountFolderUnusable,
        MountErrorKind.AccessDenied => EngineErrorKind.MountAccessDenied,
        MountErrorKind.NotSupported => EngineErrorKind.MountNotPossible,
        MountErrorKind.AlreadyMounted => EngineErrorKind.AlreadyConnected,
        MountErrorKind.Timeout => EngineErrorKind.MountTimeout,
        MountErrorKind.Cancelled => EngineErrorKind.Cancelled,
        _ => EngineErrorKind.MountFailed,
    };
}
