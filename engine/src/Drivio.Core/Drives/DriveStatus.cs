using System.Text.Json.Serialization;
using Drivio.Core.FileSystem;
using Drivio.Core.Storage;

namespace Drivio.Core.Drives;

/// <summary>Where a drive is mounted right now.</summary>
public sealed record DriveMountInfo
{
    /// <summary>The combination of target, appearance and scope that was actually mounted (it can differ from the stored options; see <see cref="DriveStatus.UnhonouredOptions"/>).</summary>
    public required MountKind Kind { get; init; }

    /// <summary>The drive letter obtained (upper case) for a letter mount; <see langword="null"/> for a folder mount.</summary>
    public char? Letter { get; init; }

    /// <summary>The folder of a folder mount, without trailing backslash; <see langword="null"/> for a letter mount.</summary>
    public string? FolderPath { get; init; }

    /// <summary>The root as programs address it, with a trailing backslash: <c>"R:\"</c> or the folder path plus backslash. This is what "open in file manager" opens.</summary>
    public required string RootPath { get; init; }

    /// <summary>The UNC name of a network-drive mount (<c>\\Server\Share</c>); <see langword="null"/> for a local disk.</summary>
    public string? UncPath { get; init; }

    /// <summary>When the mount became usable (UTC).</summary>
    public DateTimeOffset MountedUtc { get; init; }

    /// <summary>The mount point as short text for lists: <c>"R:"</c> or the folder path.</summary>
    [JsonIgnore]
    public string DisplayText => Letter is { } letter ? letter + ":" : FolderPath ?? RootPath;

    /// <summary>Builds the value from what the mounter reported.</summary>
    /// <param name="mountPoint">The mounter's description; must not be <see langword="null"/>.</param>
    /// <param name="mountedUtc">When the mount became usable.</param>
    /// <returns>The mount information.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="mountPoint"/> is <see langword="null"/>.</exception>
    public static DriveMountInfo From(MountPointInfo mountPoint, DateTimeOffset mountedUtc)
    {
        ArgumentNullException.ThrowIfNull(mountPoint);
        return new DriveMountInfo
        {
            Kind = mountPoint.Kind,
            Letter = mountPoint.Letter,
            FolderPath = mountPoint.FolderPath,
            RootPath = mountPoint.RootPath,
            UncPath = mountPoint.UncPrefix?.ToUncPath(),
            MountedUtc = mountedUtc,
        };
    }
}

/// <summary>The transfer figures of one drive, as shown on its row and used for "can this drive be disconnected".</summary>
public sealed record DriveTransferCounters
{
    /// <summary>All figures zero.</summary>
    public static DriveTransferCounters Empty { get; } = new();

    /// <summary>Files with changes that are not uploaded yet: being edited, queued, uploading, or failed and kept.</summary>
    public int PendingUploads { get; init; }

    /// <summary>Bytes those files still have to send.</summary>
    public long PendingUploadBytes { get; init; }

    /// <summary>Of <see cref="PendingUploads"/>, the files whose upload finally failed and that wait for the user's decision.</summary>
    public int FailedUploads { get; init; }

    /// <summary>Uploads transferring at this moment.</summary>
    public int ActiveUploads { get; init; }

    /// <summary>Downloads transferring at this moment.</summary>
    public int ActiveDownloads { get; init; }

    /// <summary>Sum of the upload speeds in bytes per second.</summary>
    public long UploadBytesPerSecond { get; init; }

    /// <summary>Sum of the download speeds in bytes per second.</summary>
    public long DownloadBytesPerSecond { get; init; }

    /// <summary>Distinct files that programs hold open on the drive.</summary>
    public int OpenFiles { get; init; }

    /// <summary>Folders waiting for a background listing refresh.</summary>
    public int QueuedListingRefreshes { get; init; }

    /// <summary>True when disconnecting now would lose nothing and disturb nobody: no open file, no pending and no active upload.</summary>
    [JsonIgnore]
    public bool IsIdle => OpenFiles == 0 && PendingUploads == 0 && ActiveUploads == 0;

    /// <summary>Builds the figures from the volume's own reports.</summary>
    /// <param name="usage">The volume's usage; must not be <see langword="null"/>.</param>
    /// <param name="activity">An optional activity snapshot. Otherwise use speeds reported by the volume.</param>
    /// <param name="failedUploads">The number of failed pending uploads.</param>
    /// <returns>The figures.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="usage"/> is <see langword="null"/>.</exception>
    public static DriveTransferCounters From(VolumeUsage usage, DriveActivitySnapshot? activity = null, int failedUploads = 0)
    {
        ArgumentNullException.ThrowIfNull(usage);
        return new DriveTransferCounters
        {
            PendingUploads = usage.PendingUploads,
            PendingUploadBytes = usage.PendingUploadBytes,
            FailedUploads = failedUploads,
            ActiveUploads = usage.ActiveUploads,
            ActiveDownloads = usage.ActiveDownloads,
            UploadBytesPerSecond = activity?.UploadBytesPerSecond ?? usage.UploadBytesPerSecond ?? 0,
            DownloadBytesPerSecond = activity?.DownloadBytesPerSecond ?? usage.DownloadBytesPerSecond ?? 0,
            OpenFiles = usage.OpenFiles,
            QueuedListingRefreshes = usage.QueuedListingRefreshes,
        };
    }
}

/// <summary>
/// The live state of one drive: everything about it that is not part of its definition. Produced by the
/// engine, replaced as a whole on every change, never persisted.
/// </summary>
/// <remarks>
/// Immutable and serialisable. All times are UTC. Members that only make sense while the drive is mounted
/// are <see langword="null"/> (or empty) otherwise; the summary of each member says so.
/// </remarks>
public sealed record DriveStatus
{
    /// <summary>The drive.</summary>
    public required Guid DriveId { get; init; }

    /// <summary>The state. Default <see cref="DriveState.Disconnected"/>.</summary>
    public DriveState State { get; init; } = DriveState.Disconnected;

    /// <summary>What is being done to the drive right now. Default <see cref="DriveActivity.Idle"/>.</summary>
    public DriveActivity Activity { get; init; } = DriveActivity.Idle;

    /// <summary>The milestone a running connect has reached; <see langword="null"/> when no connect is running.</summary>
    public DriveConnectStage? Stage { get; init; }

    /// <summary>What the drive is waiting for, when it is not progressing. Default <see cref="DriveWaitReason.None"/>.</summary>
    public DriveWaitReason WaitReason { get; init; } = DriveWaitReason.None;

    /// <summary>When the drive entered <see cref="State"/>.</summary>
    public DateTimeOffset SinceUtc { get; init; }

    /// <summary>Where the drive is mounted; <see langword="null"/> while it is not mounted.</summary>
    public DriveMountInfo? Mount { get; init; }

    /// <summary>
    /// The failure behind the states <see cref="DriveState.Error"/>, <see cref="DriveState.SignInRequired"/>
    /// and <see cref="DriveState.Reconnecting"/>: kind, message key and arguments. Cleared when the drive
    /// connects or is reset; <see langword="null"/> otherwise.
    /// </summary>
    public EngineError? Error { get; init; }

    /// <summary>The storage's last definitive result; <see langword="null"/> while a read is pending or retryable.</summary>
    public SpaceInfo? Space { get; init; }

    /// <summary>A pending read, available figures, or a storage that cannot provide them.</summary>
    [JsonIgnore]
    public CapacityState Capacity => Space switch
    {
        null => CapacityState.Pending,
        { IsUnknown: true } => CapacityState.Unavailable,
        _ => CapacityState.Available,
    };

    /// <summary>When <see cref="Space"/> was read; <see langword="null"/> when it never was.</summary>
    public DateTimeOffset? SpaceAsOfUtc { get; init; }

    /// <summary>The signed-in account as the storage reports it; <see langword="null"/> when not connected or the storage does not say.</summary>
    public AccountInfo? Account { get; init; }

    /// <summary>Transfer figures. Never <see langword="null"/>; all zero while not connected.</summary>
    public DriveTransferCounters Transfers { get; init; } = DriveTransferCounters.Empty;

    /// <summary>True when content was read from the drive within the last second (the "R" indicator). Only reported while process monitoring is on.</summary>
    public bool IsReading { get; init; }

    /// <summary>True when content was written to the drive within the last second (the "W" indicator). Only reported while process monitoring is on.</summary>
    public bool IsWriting { get; init; }

    /// <summary>
    /// Which of the drive's addresses the connection uses: 0 for the primary address, 1 for the first
    /// alternate address, and so on; <see langword="null"/> while not connected or for storage kinds
    /// without an address. Copied by the engine from <see cref="ProviderInfo.AddressIndex"/> after every
    /// connect and reconnect.
    /// </summary>
    public int? AddressIndex { get; init; }

    /// <summary>
    /// The address in use as <c>host:port</c>, for the row's tool-tip; <see langword="null"/> when
    /// <see cref="AddressIndex"/> is. Copied from <see cref="ProviderInfo.Address"/>.
    /// </summary>
    public string? Address { get; init; }

    /// <summary>When the next automatic connect attempt starts; <see langword="null"/> when none is scheduled (an attempt is running, the drive waits for the network, or nothing is retried).</summary>
    public DateTimeOffset? NextRetryAtUtc { get; init; }

    /// <summary>The number of automatic attempts made since the connection was lost or the connect first failed; 0 when no retry sequence is running.</summary>
    public int RetryAttempt { get; init; }

    /// <summary>Since when the drive is connected; <see langword="null"/> while it is not.</summary>
    public DateTimeOffset? ConnectedSinceUtc { get; init; }

    /// <summary>What the connected provider can do; <see langword="null"/> while not connected.</summary>
    public ProviderCapabilities? Capabilities { get; init; }

    /// <summary>Free-form description of the server found at connect time, for the details view; <see langword="null"/> when none.</summary>
    public string? ServerDescription { get; init; }

    /// <summary>Whether the mounted drive is writable, and if not why. Meaningful while mounted; <see cref="DriveAccessMode.ReadWrite"/> otherwise.</summary>
    public DriveAccessMode Access { get; init; } = DriveAccessMode.ReadWrite;

    /// <summary>
    /// The stored options that are not honoured on this machine, as decided at the last connect (or, for a
    /// drive that is not connected, as they would be decided now). Never <see langword="null"/>; a
    /// non-empty list lights the "option unavailable on this system" indicator.
    /// </summary>
    public IReadOnlyList<UnhonouredOption> UnhonouredOptions { get; init; } = [];

    /// <summary>True in the state <see cref="DriveState.Connected"/>.</summary>
    [JsonIgnore]
    public bool IsConnected => State == DriveState.Connected;

    /// <summary>True while the drive is mounted (<see cref="Mount"/> is present).</summary>
    [JsonIgnore]
    public bool IsMounted => Mount is not null;

    /// <summary>The string key of the state's name (<see cref="DriveStringKeys.StateName"/>).</summary>
    [JsonIgnore]
    public string StateKey => DriveStringKeys.StateName(State);

    /// <summary>The commands the state allows (<see cref="DriveStateMachine.GetAllowedCommands"/>); none besides "cancel" while an activity other than idle is running on a resting state.</summary>
    [JsonIgnore]
    public DriveCommands AllowedCommands
    {
        get
        {
            DriveCommands commands = DriveStateMachine.GetAllowedCommands(State);
            bool busyOnRestingState = Activity != DriveActivity.Idle && !DriveStateMachine.IsBusy(State)
                && State != DriveState.Connected;
            return busyOnRestingState ? commands & DriveCommands.Cancel : commands;
        }
    }

    /// <summary>The status of a drive that is not connected.</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="sinceUtc">Since when; the engine passes the current time.</param>
    /// <returns>A status in the state <see cref="DriveState.Disconnected"/> with everything else at its default.</returns>
    public static DriveStatus Disconnected(Guid driveId, DateTimeOffset sinceUtc = default) =>
        new() { DriveId = driveId, SinceUtc = sinceUtc };
}

/// <summary>A drive together with its live state: one row of the drive list.</summary>
/// <param name="Definition">The persisted description.</param>
/// <param name="Status">The live state; its <see cref="DriveStatus.DriveId"/> equals the definition's id.</param>
public sealed record DriveSnapshot(DriveDefinition Definition, DriveStatus Status);
