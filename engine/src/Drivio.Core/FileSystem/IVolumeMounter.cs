using System.Text.Json.Serialization;

namespace Drivio.Core.FileSystem;

/// <summary>Why a mount (or a step of it) failed.</summary>
public enum MountErrorKind
{
    /// <summary>A failure without a more specific kind; see <see cref="MountError.Message"/> and the status fields.</summary>
    Unknown = 0,

    /// <summary>The request contradicts itself or the volume (see <see cref="MountRequestValidator"/>).</summary>
    InvalidOptions = 1,

    /// <summary>The drive letter or folder path is not a valid mount point.</summary>
    InvalidMountPoint = 2,

    /// <summary>The UNC prefix is missing, malformed, too long, or present on a local-disk mount.</summary>
    InvalidUncPrefix = 3,

    /// <summary>The file-system driver is not installed on this machine.</summary>
    DriverNotInstalled = 10,

    /// <summary>The installed driver is older than the oldest supported version.</summary>
    DriverVersionUnsupported = 11,

    /// <summary>The driver was installed or updated and Windows must be restarted before it works.</summary>
    DriverRebootRequired = 12,

    /// <summary>The driver is installed but could not be loaded or refused to create the file system.</summary>
    DriverFailure = 13,

    /// <summary>The requested drive letter (or folder) is already in use as a mount point or by another drive.</summary>
    MountPointInUse = 20,

    /// <summary>An automatic letter was requested and no letter outside the exclusions is free.</summary>
    NoFreeDriveLetter = 21,

    /// <summary>Another mounted volume already uses the UNC prefix.</summary>
    UncPrefixInUse = 22,

    /// <summary>The mount folder exists and contains something.</summary>
    FolderNotEmpty = 23,

    /// <summary>The parent of the mount folder does not exist, or the path names a file.</summary>
    FolderNotFound = 24,

    /// <summary>The mount folder lies somewhere folder mounts are not possible (not a local disk with a suitable file system).</summary>
    FolderLocationUnsupported = 25,

    /// <summary>
    /// Windows refused the operation for lack of rights. <see cref="MountError.RequiresElevation"/> tells
    /// whether administrator rights or the background service would make it work.
    /// </summary>
    AccessDenied = 30,

    /// <summary>
    /// This kind of mount is not possible in the current process or with the installed driver
    /// (<see cref="MounterCapabilities"/> says which kinds are).
    /// </summary>
    NotSupported = 31,

    /// <summary>The drive id is already mounted by this mounter.</summary>
    AlreadyMounted = 32,

    /// <summary>The volume answered <see cref="IVirtualVolume.OnMountedAsync"/> with a failure; the mount was undone.</summary>
    VolumeRejectedMount = 33,

    /// <summary>
    /// The volume was mounted but the drive letter could not be defined in the required logon session.
    /// As an error: the primary session failed and the mount was undone. As a warning: an additional
    /// session failed.
    /// </summary>
    SessionMappingFailed = 34,

    /// <summary>Icon, label or shell announcement failed. Only ever a warning.</summary>
    ShellPresentationFailed = 35,

    /// <summary>The network share could not be created. Only ever a warning.</summary>
    LanShareFailed = 36,

    /// <summary>The mount did not complete within <see cref="MountTimeouts.Mount"/>; it was undone.</summary>
    Timeout = 40,

    /// <summary>The caller's token was cancelled; the mount was undone.</summary>
    Cancelled = 41,
}

/// <summary>A mount failure or warning.</summary>
/// <remarks>
/// <see cref="Message"/> is English diagnostic text for logs. User interfaces show the localised text for
/// <see cref="MessageKey"/> and may append the status values.
/// </remarks>
public sealed record MountError
{
    /// <summary>The category.</summary>
    public required MountErrorKind Kind { get; init; }

    /// <summary>Diagnostic text for logs; never <see langword="null"/>, may be empty. Contains no secret.</summary>
    public string Message { get; init; } = string.Empty;

    /// <summary>The NTSTATUS value returned by the driver for the failing step, when there is one.</summary>
    public int? NtStatus { get; init; }

    /// <summary>The Win32 error code of the failing step, when there is one.</summary>
    public int? Win32Error { get; init; }

    /// <summary>
    /// True when the same request would succeed from an elevated process or through the background
    /// service; the UI can then offer that route.
    /// </summary>
    public bool RequiresElevation { get; init; }

    /// <summary>
    /// The resource key of the user-visible text for <see cref="Kind"/>: <c>mount.error.</c> followed by
    /// the dot-separated lower-case words of the kind, for example <c>mount.error.mount.point.in.use</c>.
    /// </summary>
    [JsonIgnore]
    public string MessageKey => GetMessageKey(Kind);

    /// <summary>Returns the resource key for a kind; see <see cref="MessageKey"/>.</summary>
    /// <param name="kind">The kind.</param>
    /// <returns>A dot-separated lower-case key; <c>mount.error.unknown</c> for undefined values.</returns>
    public static string GetMessageKey(MountErrorKind kind) => kind switch
    {
        MountErrorKind.InvalidOptions => "mount.error.invalid.options",
        MountErrorKind.InvalidMountPoint => "mount.error.invalid.mount.point",
        MountErrorKind.InvalidUncPrefix => "mount.error.invalid.unc.prefix",
        MountErrorKind.DriverNotInstalled => "mount.error.driver.not.installed",
        MountErrorKind.DriverVersionUnsupported => "mount.error.driver.version.unsupported",
        MountErrorKind.DriverRebootRequired => "mount.error.driver.reboot.required",
        MountErrorKind.DriverFailure => "mount.error.driver.failure",
        MountErrorKind.MountPointInUse => "mount.error.mount.point.in.use",
        MountErrorKind.NoFreeDriveLetter => "mount.error.no.free.drive.letter",
        MountErrorKind.UncPrefixInUse => "mount.error.unc.prefix.in.use",
        MountErrorKind.FolderNotEmpty => "mount.error.folder.not.empty",
        MountErrorKind.FolderNotFound => "mount.error.folder.not.found",
        MountErrorKind.FolderLocationUnsupported => "mount.error.folder.location.unsupported",
        MountErrorKind.AccessDenied => "mount.error.access.denied",
        MountErrorKind.NotSupported => "mount.error.not.supported",
        MountErrorKind.AlreadyMounted => "mount.error.already.mounted",
        MountErrorKind.VolumeRejectedMount => "mount.error.volume.rejected.mount",
        MountErrorKind.SessionMappingFailed => "mount.error.session.mapping.failed",
        MountErrorKind.ShellPresentationFailed => "mount.error.shell.presentation.failed",
        MountErrorKind.LanShareFailed => "mount.error.lan.share.failed",
        MountErrorKind.Timeout => "mount.error.timeout",
        MountErrorKind.Cancelled => "mount.error.cancelled",
        _ => "mount.error.unknown",
    };
}

/// <summary>The steps of a mount, reported through the progress callback of <see cref="IVolumeMounter.MountAsync"/>.</summary>
public enum MountStage
{
    /// <summary>Checking the request.</summary>
    Validating = 0,

    /// <summary>Checking that the driver is present and usable.</summary>
    CheckingDriver = 1,

    /// <summary>Choosing or verifying the mount point.</summary>
    SelectingMountPoint = 2,

    /// <summary>Creating the file system object and setting its parameters.</summary>
    CreatingFileSystem = 3,

    /// <summary>Attaching the volume to the mount point and starting the dispatcher.</summary>
    Mounting = 4,

    /// <summary>Defining the drive letter in the logon sessions concerned.</summary>
    MappingSessions = 5,

    /// <summary>Registering icon and label, creating the network share.</summary>
    RegisteringPresentation = 6,

    /// <summary>Waiting for the volume to answer through its mount point.</summary>
    WaitingForVolume = 7,

    /// <summary>Announcing the drive to the shell.</summary>
    AnnouncingToShell = 8,

    /// <summary>Done; the volume is usable.</summary>
    Completed = 9,
}

/// <summary>The life cycle of a mount.</summary>
public enum MountState
{
    /// <summary>Being set up; not yet usable.</summary>
    Mounting = 0,

    /// <summary>Usable.</summary>
    Mounted = 1,

    /// <summary>An unmount is in progress.</summary>
    Unmounting = 2,

    /// <summary>Unmounted on request. Final.</summary>
    Unmounted = 3,

    /// <summary>Lost without a request (driver stopped, mount point removed). Final.</summary>
    Dismounted = 4,
}

/// <summary>Which of a user's logon sessions a drive letter was defined in.</summary>
public enum LogonSessionKind
{
    /// <summary>The logon session of the mounting process itself.</summary>
    Current = 0,

    /// <summary>The same user's other logon session (elevated when the mounting process is not, and the reverse).</summary>
    Linked = 1,

    /// <summary>The machine-wide namespace that every session sees (public mounts).</summary>
    Global = 2,

    /// <summary>A logon session of another Windows session, defined by a service on the owner's behalf.</summary>
    Other = 3,
}

/// <summary>One definition of the drive letter in one logon session.</summary>
public sealed record SessionMapping
{
    /// <summary>Which logon session.</summary>
    public required LogonSessionKind Kind { get; init; }

    /// <summary>The Windows session id the logon session belongs to; <see langword="null"/> for <see cref="LogonSessionKind.Global"/>.</summary>
    public int? WindowsSessionId { get; init; }

    /// <summary>True when the letter is defined there.</summary>
    public required bool Succeeded { get; init; }

    /// <summary>True when the letter already pointed at this volume and was left as it was.</summary>
    public bool AlreadyPresent { get; init; }

    /// <summary>The Win32 error when <see cref="Succeeded"/> is false.</summary>
    public int? Win32Error { get; init; }
}

/// <summary>Where a volume is actually mounted.</summary>
public sealed record MountPointInfo
{
    /// <summary>The kind of mount obtained (equal to the requested kind).</summary>
    public required MountKind Kind { get; init; }

    /// <summary>The drive letter obtained (upper case) for a letter mount; <see langword="null"/> for a folder mount.</summary>
    public char? Letter { get; init; }

    /// <summary>The folder for a folder mount, without trailing backslash; <see langword="null"/> for a letter mount.</summary>
    public string? FolderPath { get; init; }

    /// <summary>
    /// The root as programs address it, with a trailing backslash: <c>"R:\"</c> or the folder path plus
    /// backslash.
    /// </summary>
    public required string RootPath { get; init; }

    /// <summary>The UNC name of a network-drive mount; <see langword="null"/> for a local disk.</summary>
    public UncPrefix? UncPrefix { get; init; }

    /// <summary>
    /// The Windows device path the mount point leads to, when the mounter knows it (diagnostics, stale-mount
    /// detection); otherwise <see langword="null"/>.
    /// </summary>
    public string? DevicePath { get; init; }

    /// <summary>
    /// Every logon session the letter was defined in or attempted for. Empty for folder mounts.
    /// </summary>
    public IReadOnlyList<SessionMapping> Sessions { get; init; } = [];
}

/// <summary>The answer of <see cref="IVolumeMounter.MountAsync"/>.</summary>
public sealed record MountResult
{
    /// <summary>The mount, when it succeeded; otherwise <see langword="null"/>.</summary>
    public IMountedVolume? Volume { get; init; }

    /// <summary>The failure, when it did not succeed; otherwise <see langword="null"/>.</summary>
    public MountError? Error { get; init; }

    /// <summary>
    /// Problems that did not prevent the mount (a failed icon registration, a letter that could not be
    /// defined in the linked logon session, a share that could not be created). Never <see langword="null"/>.
    /// </summary>
    public IReadOnlyList<MountError> Warnings { get; init; } = [];

    /// <summary>True when <see cref="Volume"/> is present. Exactly one of <see cref="Volume"/> and <see cref="Error"/> is set.</summary>
    public bool Succeeded => Volume is not null;

    /// <summary>Creates a failed result.</summary>
    /// <param name="error">The failure; must not be <see langword="null"/>.</param>
    /// <returns>A result without a volume.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="error"/> is <see langword="null"/>.</exception>
    public static MountResult Failed(MountError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new MountResult { Error = error };
    }
}

/// <summary>How an unmount is to be carried out.</summary>
public sealed record UnmountOptions
{
    /// <summary>
    /// Why the unmount happens. <see cref="UnmountReason.SessionEnding"/> makes the mounter skip everything
    /// that is pointless or harmful while Windows tears the session down: per-session letter removal, shell
    /// announcements and window closing.
    /// </summary>
    public UnmountReason Reason { get; init; } = UnmountReason.Requested;

    /// <summary>
    /// When false (the default) the unmount is refused with <see cref="UnmountOutcome.RefusedInUse"/> if the
    /// volume still has open handles or unsent changes after the optional flush. When true the volume is
    /// taken away regardless: open handles of programs become invalid and unsent changes stay in staging
    /// for the next connection.
    /// </summary>
    /// <remarks>
    /// "Open handles" are those a program has not closed yet. An open whose program already released it
    /// (cleanup arrived) while Windows has not sent the final close does not count: the mounter waits up to
    /// two seconds for such closes before it decides. An open that stays open after that - a memory-mapped
    /// view, for example - counts as in use (<see cref="VolumeUsage.IsIdle"/> is false).
    /// </remarks>
    public bool Force { get; init; }

    /// <summary>
    /// When set, the mounter first calls <see cref="IVirtualVolume.FlushAsync"/> and waits at most this long
    /// for pending uploads; <see langword="null"/> (the default) does not flush - the engine normally does
    /// that itself beforehand.
    /// </summary>
    public TimeSpan? FlushTimeout { get; init; }

    /// <summary>The default: a requested, unforced unmount without flush.</summary>
    public static UnmountOptions Default { get; } = new();
}

/// <summary>What an unmount call did.</summary>
public enum UnmountOutcome
{
    /// <summary>The volume was unmounted by this call.</summary>
    Unmounted = 0,

    /// <summary>The volume was already unmounted or dismounted; nothing was done.</summary>
    AlreadyUnmounted = 1,

    /// <summary>The volume is in use and <see cref="UnmountOptions.Force"/> was not set; it stays mounted.</summary>
    RefusedInUse = 2,

    /// <summary>
    /// The driver did not release the volume within <see cref="MountTimeouts.Unmount"/>, or the call was
    /// cancelled. The mount is in an undefined state until <see cref="IMountedVolume.State"/> changes.
    /// </summary>
    Failed = 3,
}

/// <summary>The answer of <see cref="IMountedVolume.UnmountAsync"/>.</summary>
public sealed record UnmountResult
{
    /// <summary>What happened.</summary>
    public required UnmountOutcome Outcome { get; init; }

    /// <summary>The volume's usage at the moment of refusal, for <see cref="UnmountOutcome.RefusedInUse"/>; otherwise <see langword="null"/>.</summary>
    public VolumeUsage? Usage { get; init; }

    /// <summary>Detail for <see cref="UnmountOutcome.Failed"/>; otherwise <see langword="null"/>.</summary>
    public MountError? Error { get; init; }

    /// <summary>
    /// Clean-up steps that failed without preventing the unmount (letter removal in a session, registration
    /// removal, share removal). Never <see langword="null"/>.
    /// </summary>
    public IReadOnlyList<MountError> Warnings { get; init; } = [];

    /// <summary>True when the volume is not mounted after the call.</summary>
    public bool Succeeded => Outcome is UnmountOutcome.Unmounted or UnmountOutcome.AlreadyUnmounted;
}

/// <summary>Data of <see cref="IMountedVolume.StateChanged"/>.</summary>
public sealed class MountStateChangedEventArgs : EventArgs
{
    /// <summary>Creates the event data.</summary>
    /// <param name="previous">State before.</param>
    /// <param name="current">State now.</param>
    public MountStateChangedEventArgs(MountState previous, MountState current)
    {
        Previous = previous;
        Current = current;
    }

    /// <summary>The state before the change.</summary>
    public MountState Previous { get; }

    /// <summary>The state after the change.</summary>
    public MountState Current { get; }
}

/// <summary>Data of <see cref="IMountedVolume.Dismounted"/>.</summary>
public sealed class DismountedEventArgs : EventArgs
{
    /// <summary>Creates the event data.</summary>
    /// <param name="reason">Why the mount was lost; never <see cref="UnmountReason.Requested"/>.</param>
    /// <param name="error">Detail, when known.</param>
    public DismountedEventArgs(UnmountReason reason, MountError? error)
    {
        Reason = reason;
        Error = error;
    }

    /// <summary>
    /// Why the mount was lost: <see cref="UnmountReason.DriverStopped"/>,
    /// <see cref="UnmountReason.MountPointRemoved"/> or <see cref="UnmountReason.SessionEnding"/>.
    /// </summary>
    public UnmountReason Reason { get; }

    /// <summary>Detail for logs, when known; otherwise <see langword="null"/>.</summary>
    public MountError? Error { get; }
}

/// <summary>Data of <see cref="IMountedVolume.DisplayLabelChanged"/>.</summary>
public sealed class DisplayLabelChangedEventArgs : EventArgs
{
    /// <summary>Creates the event data.</summary>
    /// <param name="label">The new display label; never <see langword="null"/>, may be empty when the user removed it.</param>
    public DisplayLabelChangedEventArgs(string label)
    {
        ArgumentNullException.ThrowIfNull(label);
        Label = label;
    }

    /// <summary>The label the file manager now shows for the drive; empty when the user removed their label.</summary>
    public string Label { get; }
}

/// <summary>Counters of a mount, for diagnostics and for the question "is anything still going on".</summary>
public sealed record MountStatistics
{
    /// <summary>Descriptors currently in the adapter's table.</summary>
    public int OpenDescriptors { get; init; }

    /// <summary>Driver requests being served right now, deferred ones included.</summary>
    public int RequestsInFlight { get; init; }

    /// <summary>Of those, the ones answered "pending" and not yet completed.</summary>
    public int DeferredRequests { get; init; }

    /// <summary>Driver requests served since the mount.</summary>
    public long TotalRequests { get; init; }

    /// <summary>Requests answered with <see cref="VfsStatus.IoTimeout"/> because the hard limit elapsed.</summary>
    public long TimedOutRequests { get; init; }

    /// <summary>Exceptions that escaped the volume and were translated by the adapter (each one is a defect).</summary>
    public long TranslatedExceptions { get; init; }
}

/// <summary>
/// A volume that is, or was, mounted. Returned by <see cref="IVolumeMounter.MountAsync"/>.
/// </summary>
/// <remarks>
/// <para><b>Threading.</b> All members are thread-safe. Events are raised on arbitrary threads, never
/// while the mounter holds a lock; a handler may call any member, including
/// <see cref="UnmountAsync"/>. Handlers must not block for long and must not throw (exceptions are caught
/// and logged).</para>
/// <para><b>Lifetime.</b> <see cref="IAsyncDisposable.DisposeAsync"/> is a forced
/// <see cref="UnmountAsync"/> (reason <see cref="UnmountReason.Requested"/>) if the volume is still mounted,
/// then releases the adapter's resources. It never throws and is idempotent. The
/// <see cref="IVirtualVolume"/> is not disposed.</para>
/// </remarks>
public interface IMountedVolume : IAsyncDisposable
{
    /// <summary>The drive the mount belongs to (from the request).</summary>
    Guid DriveId { get; }

    /// <summary>The volume being served.</summary>
    IVirtualVolume Volume { get; }

    /// <summary>The current state. <see cref="MountState.Unmounted"/> and <see cref="MountState.Dismounted"/> are final.</summary>
    MountState State { get; }

    /// <summary>
    /// Where the volume is mounted. Letter, folder, UNC name and device are fixed after the mount succeeded;
    /// the instance is replaced when <see cref="RefreshSessionMappingsAsync"/> changes the session list.
    /// </summary>
    MountPointInfo MountPoint { get; }

    /// <summary>The options the mount was made with (from the request).</summary>
    MountOptions Options { get; }

    /// <summary>When the mount became usable.</summary>
    DateTimeOffset MountedAt { get; }

    /// <summary>
    /// Raised after every change of <see cref="State"/>, in order. Not raised for the initial
    /// <see cref="MountState.Mounted"/> state, which the mount call itself reports.
    /// </summary>
    event EventHandler<MountStateChangedEventArgs>? StateChanged;

    /// <summary>
    /// Raised once when the mount is lost without <see cref="UnmountAsync"/> having been called - the
    /// driver stopped, the mount point vanished. By then <see cref="State"/> is
    /// <see cref="MountState.Dismounted"/>, the driver delivers no more requests,
    /// <see cref="IVirtualVolume.OnUnmountedAsync"/> has been called, and the mounter has removed the
    /// letters and registrations it could still remove. The engine reacts by reconnecting or reporting.
    /// Never raised after a requested unmount.
    /// </summary>
    event EventHandler<DismountedEventArgs>? Dismounted;

    /// <summary>
    /// Raised when the user gave the mounted drive another name in the file manager and the mounter noticed
    /// it (see <see cref="ShellPresentation.WatchDisplayLabel"/>). The engine stores the label with the
    /// drive and passes it as <see cref="ShellPresentation.DisplayLabel"/> at the next mount. Not raised
    /// for labels the mounter registered itself, nor for a rename that reaches the volume through
    /// <see cref="IVirtualVolume.SetLabelAsync"/> (that one is reported by the volume).
    /// </summary>
    event EventHandler<DisplayLabelChangedEventArgs>? DisplayLabelChanged;

    /// <summary>Returns the adapter's counters. Never blocks.</summary>
    /// <returns>A snapshot.</returns>
    MountStatistics GetStatistics();

    /// <summary>Asks the platform shell to reread this mount's capacity.</summary>
    void NotifyCapacityChanged()
    {
    }

    /// <summary>Unmounts the volume.</summary>
    /// <remarks>
    /// Steps: optional flush; the in-use check unless forced; removal of the network share; announcement
    /// and window closing; removal of the letter in every session it was defined in; stopping the
    /// dispatcher and detaching the volume; removal of icon and label registrations;
    /// <see cref="IVirtualVolume.OnUnmountedAsync"/>. With <see cref="UnmountReason.SessionEnding"/> the
    /// shell and per-session steps are skipped. Concurrent calls are serialised; the later ones observe
    /// <see cref="UnmountOutcome.AlreadyUnmounted"/>.
    /// </remarks>
    /// <param name="options">How to unmount; <see langword="null"/> means <see cref="UnmountOptions.Default"/>.</param>
    /// <param name="cancellationToken">
    /// Cancels the wait for the flush and for the in-use check. Once the volume is being detached the call
    /// runs to completion.
    /// </param>
    /// <returns>What happened. The method does not throw for unmount failures.</returns>
    ValueTask<UnmountResult> UnmountAsync(UnmountOptions? options, CancellationToken cancellationToken);

    /// <summary>
    /// Re-evaluates in which logon sessions the drive letter has to be defined and defines it where it is
    /// missing. Called by the engine when the set of sessions may have changed: a session of the owner was
    /// created or reconnected, the user elevated for the first time, the machine resumed from sleep.
    /// </summary>
    /// <remarks>
    /// Never removes a definition and never touches a letter that points somewhere else (such a session is
    /// reported as failed). Does nothing for folder mounts and for mounts that are not in state
    /// <see cref="MountState.Mounted"/>. <see cref="MountPoint"/> reflects the result afterwards.
    /// </remarks>
    /// <param name="cancellationToken">Cancels the operation; definitions already made stay.</param>
    /// <returns>The complete, current list of session mappings (also available from <see cref="MountPoint"/>).</returns>
    ValueTask<IReadOnlyList<SessionMapping>> RefreshSessionMappingsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Asks file-manager windows that show the drive, or one folder of it, to refresh. A hint; does nothing
    /// when no such window exists or the mounter cannot reach the shell.
    /// </summary>
    /// <param name="path">A seam path of a folder, or <see langword="null"/> for every window on the drive.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>A task that completes when the request was handed to the shell.</returns>
    ValueTask RefreshShellAsync(string? path, CancellationToken cancellationToken);
}

/// <summary>The state of the file-system driver on this machine.</summary>
public enum DriverState
{
    /// <summary>Installed, supported and usable.</summary>
    Ready = 0,

    /// <summary>Not installed.</summary>
    NotInstalled = 1,

    /// <summary>Installed, but older than <see cref="DriverStatus.MinimumVersion"/>.</summary>
    VersionUnsupported = 2,

    /// <summary>Installed or updated; Windows must restart before it works.</summary>
    RebootRequired = 3,

    /// <summary>Installed but cannot be loaded (damaged installation, blocked by policy, wrong architecture).</summary>
    Unusable = 4,
}

/// <summary>What the mounter found out about the file-system driver.</summary>
public sealed record DriverStatus
{
    /// <summary>The state.</summary>
    public required DriverState State { get; init; }

    /// <summary>The installed version, when one was found.</summary>
    public Version? InstalledVersion { get; init; }

    /// <summary>The oldest version this product works with.</summary>
    public required Version MinimumVersion { get; init; }

    /// <summary>The driver's installation folder, when found.</summary>
    public string? InstallDirectory { get; init; }

    /// <summary>Diagnostic detail for logs when the state is not <see cref="DriverState.Ready"/>.</summary>
    public string? Detail { get; init; }

    /// <summary>True when mounts can be attempted.</summary>
    [JsonIgnore]
    public bool IsReady => State == DriverState.Ready;
}

/// <summary>Whether one kind of mount can be made by this mounter in this process.</summary>
public enum MountAvailability
{
    /// <summary>Can be made now.</summary>
    Available = 0,

    /// <summary>Needs administrator rights that the current process does not have.</summary>
    RequiresElevation = 1,

    /// <summary>Needs the optional background service, which is not installed or not running.</summary>
    RequiresService = 2,

    /// <summary>The driver is missing or not usable; see <see cref="MounterCapabilities.Driver"/>.</summary>
    DriverUnavailable = 3,

    /// <summary>Windows or the driver cannot do this at all on this machine.</summary>
    Unsupported = 4,

    /// <summary>Possible in principle but not built into this mounter yet.</summary>
    NotImplemented = 5,
}

/// <summary>The availability of one mount kind.</summary>
/// <param name="Kind">The combination of target, appearance and scope.</param>
/// <param name="Availability">Whether it can be made.</param>
/// <param name="Detail">Diagnostic explanation when not available; otherwise <see langword="null"/>.</param>
public sealed record MountKindSupport(MountKind Kind, MountAvailability Availability, string? Detail = null);

/// <summary>
/// What a mounter can technically do in the current process on this machine. The capability profile of the
/// application is built from it, so that the UI offers exactly what would work.
/// </summary>
public sealed record MounterCapabilities
{
    /// <summary>The driver's state.</summary>
    public required DriverStatus Driver { get; init; }

    /// <summary>
    /// One entry for each of the eight <see cref="MountKind.All"/> combinations, in that order.
    /// </summary>
    public required IReadOnlyList<MountKindSupport> Kinds { get; init; }

    /// <summary>
    /// The <see cref="LocalDiskVariant"/> values this mounter can make where a local-disk kind is
    /// available; variants not listed are not available.
    /// </summary>
    public IReadOnlyList<LocalDiskVariant> LocalDiskVariants { get; init; } = [LocalDiskVariant.Standard];

    /// <summary>True when a private letter can also be defined in the owner's linked logon session.</summary>
    public bool CanMapLinkedLogonSession { get; init; }

    /// <summary>True when a public local-disk mount can be shared on the network (<see cref="LanShareOptions"/>).</summary>
    public bool CanShareOnLan { get; init; }

    /// <summary>True when a per-letter icon and display label can be registered.</summary>
    public bool CanRegisterShellPresentation { get; init; }

    /// <summary>True when a mount can be made before any user signs in (the mounter runs as a service).</summary>
    public bool CanMountBeforeSignIn { get; init; }

    /// <summary>The request classes the adapter can complete later; a subset of <see cref="DeferredCompletion.All"/>.</summary>
    public DeferredCompletion DeferredCompletion { get; init; }

    /// <summary>True when the Windows cache manager mode (<see cref="KernelCacheOptions.UsesCacheManager"/>) is supported.</summary>
    public bool SupportsCacheManager { get; init; }

    /// <summary>Returns the availability of a mount kind.</summary>
    /// <param name="kind">The kind.</param>
    /// <returns>The entry's availability; <see cref="MountAvailability.Unsupported"/> when <see cref="Kinds"/> has no entry for it.</returns>
    public MountAvailability GetAvailability(MountKind kind)
    {
        foreach (MountKindSupport support in Kinds)
        {
            if (support.Kind == kind)
                return support.Availability;
        }

        return MountAvailability.Unsupported;
    }

    /// <summary>Tells whether a mount kind can be made now.</summary>
    /// <param name="kind">The kind.</param>
    /// <returns><see langword="true"/> for <see cref="MountAvailability.Available"/>.</returns>
    public bool Supports(MountKind kind) => GetAvailability(kind) == MountAvailability.Available;
}

/// <summary>What a drive letter is currently used for.</summary>
public enum DriveLetterUse
{
    /// <summary>Free in the current logon session.</summary>
    Free = 0,

    /// <summary>A local fixed or removable disk, an optical drive or a RAM disk.</summary>
    LocalDrive = 1,

    /// <summary>A network drive of another provider.</summary>
    NetworkDrive = 2,

    /// <summary>A volume mounted by this mounter.</summary>
    OwnMount = 3,

    /// <summary>
    /// A leftover of an earlier run of this product: the letter points at a volume device of the driver that
    /// no longer answers. <see cref="IVolumeMounter.CleanupStaleMountsAsync"/> removes it.
    /// </summary>
    StaleOwnMount = 4,

    /// <summary>In use by something that could not be classified.</summary>
    Other = 5,
}

/// <summary>The state of one drive letter, for the letter list of the drive form.</summary>
/// <param name="Letter">The letter, upper case.</param>
/// <param name="Use">What it is used for.</param>
/// <param name="DriveId">The drive mounted on it, for <see cref="DriveLetterUse.OwnMount"/>; otherwise <see langword="null"/>.</param>
/// <param name="VolumeLabel">The label of the volume that holds the letter, when one could be read; otherwise <see langword="null"/>.</param>
public sealed record DriveLetterInfo(char Letter, DriveLetterUse Use, Guid? DriveId = null, string? VolumeLabel = null)
{
    /// <summary>True when a new mount could take the letter.</summary>
    public bool IsAvailable => Use is DriveLetterUse.Free or DriveLetterUse.StaleOwnMount;
}

/// <summary>The answer of <see cref="IVolumeMounter.CleanupStaleMountsAsync"/>.</summary>
public sealed record StaleMountCleanupResult
{
    /// <summary>Letters that pointed at dead volumes of this product and were removed, upper case, ascending.</summary>
    public IReadOnlyList<char> RemovedLetters { get; init; } = [];

    /// <summary>Stale mount folders that were removed.</summary>
    public IReadOnlyList<string> RemovedFolders { get; init; } = [];

    /// <summary>Stale items that could not be removed, with the reason.</summary>
    public IReadOnlyList<MountError> Failures { get; init; } = [];
}

/// <summary>A step of a mount in progress.</summary>
/// <param name="Stage">The step that is starting.</param>
/// <param name="Detail">Optional diagnostic detail (for example the chosen letter); never user-facing text.</param>
public readonly record struct MountProgress(MountStage Stage, string? Detail = null);

/// <summary>
/// Makes <see cref="IVirtualVolume"/> instances visible to Windows and takes them away again. Implemented
/// by the driver adapter project; the engine depends only on this interface.
/// </summary>
/// <remarks>
/// <para><b>Threading.</b> All members are thread-safe; mounts of different drives may run in parallel.</para>
/// <para><b>Errors.</b> No member throws for mount failures; they are returned as <see cref="MountError"/>.
/// Members throw only for <see langword="null"/> arguments.</para>
/// <para><b>Scope of responsibility.</b> A mounter touches only mount points it created itself in the
/// current run, plus leftovers it can prove to be its own (<see cref="CleanupStaleMountsAsync"/>). It never
/// removes or redefines a letter that belongs to something else.</para>
/// <para><b>Lifetime.</b> <see cref="IAsyncDisposable.DisposeAsync"/> force-unmounts everything still
/// mounted and releases helpers. Volumes are not disposed.</para>
/// </remarks>
public interface IVolumeMounter : IAsyncDisposable
{
    /// <summary>The mounts that currently exist (state <see cref="MountState.Mounted"/> or <see cref="MountState.Unmounting"/>). A snapshot; never blocks.</summary>
    IReadOnlyList<IMountedVolume> MountedVolumes { get; }

    /// <summary>
    /// Finds out what can be mounted in the current process: driver state, the eight mount kinds, and the
    /// optional features.
    /// </summary>
    /// <remarks>
    /// The answer reflects the moment of the call (the driver may be installed later, the service may
    /// start); callers ask again when they need a fresh answer. The call changes nothing on the system.
    /// </remarks>
    /// <param name="cancellationToken">Cancels the probe.</param>
    /// <returns>The capabilities. Never <see langword="null"/>; a failed probe yields "unavailable" entries with detail.</returns>
    ValueTask<MounterCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken);

    /// <summary>Lists all 26 drive letters with their current use, A first.</summary>
    /// <param name="cancellationToken">Cancels the scan.</param>
    /// <returns>Exactly 26 entries.</returns>
    ValueTask<IReadOnlyList<DriveLetterInfo>> GetDriveLettersAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Checks whether a request could be mounted right now, without mounting or changing anything:
    /// <see cref="MountRequestValidator"/>, driver state, availability of the mount kind, and whether the
    /// mount point and the UNC prefix are free and usable.
    /// </summary>
    /// <param name="request">The request; must not be <see langword="null"/>.</param>
    /// <param name="facts">The facts of the volume that would be mounted; <see langword="null"/> when not known yet.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns><see langword="null"/> when nothing speaks against the mount; otherwise the first problem found.</returns>
    ValueTask<MountError?> PreflightAsync(MountRequest request, VolumeFacts? facts, CancellationToken cancellationToken);

    /// <summary>Mounts a volume.</summary>
    /// <remarks>
    /// <para>The steps are those of <see cref="MountStage"/>. The call returns when the volume is usable
    /// through its mount point (state <see cref="MountState.Mounted"/>) and
    /// <see cref="IVirtualVolume.OnMountedAsync"/> has succeeded, or when the attempt has been undone
    /// completely. On failure nothing is left behind: no letter, no registration, no dispatcher; the volume
    /// has received <see cref="IVirtualVolume.OnUnmountedAsync"/> with
    /// <see cref="UnmountReason.MountFailed"/> if it had received the mounted call.</para>
    /// <para>The mounter subscribes to the volume's changes (<see cref="IVirtualVolume.SubscribeChanges"/>)
    /// for the duration of the mount.</para>
    /// </remarks>
    /// <param name="volume">The volume to serve; must not be <see langword="null"/>. It must stay alive until the mount is gone.</param>
    /// <param name="request">Where and how; must not be <see langword="null"/>.</param>
    /// <param name="progress">Receives each <see cref="MountStage"/> as it starts; may be <see langword="null"/>. Called on arbitrary threads.</param>
    /// <param name="cancellationToken">Cancels the attempt; the mount is undone and <see cref="MountErrorKind.Cancelled"/> returned.</param>
    /// <returns>
    /// The mount, or the failure. Failure kinds: every <see cref="MountErrorKind"/> except the warning-only
    /// ones (<see cref="MountErrorKind.ShellPresentationFailed"/>, <see cref="MountErrorKind.LanShareFailed"/>).
    /// </returns>
    ValueTask<MountResult> MountAsync(IVirtualVolume volume, MountRequest request, IProgress<MountProgress>? progress, CancellationToken cancellationToken);

    /// <summary>
    /// Removes leftovers of earlier runs of this product: drive letters and mount folders that still point
    /// at volume devices of the driver which no longer answer. Called once at start, before the first mount.
    /// </summary>
    /// <remarks>
    /// Only items that provably belong to this product and are dead are removed; a letter whose volume
    /// answers is never touched, whoever owns it.
    /// </remarks>
    /// <param name="cancellationToken">Cancels the scan; items already removed stay removed.</param>
    /// <returns>What was removed and what could not be.</returns>
    ValueTask<StaleMountCleanupResult> CleanupStaleMountsAsync(CancellationToken cancellationToken);
}
