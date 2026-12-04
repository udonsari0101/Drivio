using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using Drivio.Core.Drives;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Core.Engine;

/// <summary>
/// Secret values of a drive on their way from the user interface to the engine: what the user typed into
/// the secret fields of the drive form (passwords, keys, passphrases, tokens), keyed by field key.
/// </summary>
/// <remarks>
/// <para><b>Direction.</b> Secrets travel from the user interface to the engine only. The engine stores them
/// in its secret store and never returns one: no result, status or event of the engine surface contains a
/// secret value. What is stored is reported as key names only
/// (<see cref="IDriveManager.GetStoredSecretKeysAsync"/>).</para>
/// <para><b>Meaning of an entry.</b> A key that is absent leaves the stored value as it is; a key with a
/// <see langword="null"/> or empty value removes the stored value; any other value replaces it. Keys are
/// the keys of the secret fields of the storage kind's form, the well-known keys of
/// <c>ProviderSecretKeys</c> and those of <c>DriveSecretKeys</c>; compared ordinally.</para>
/// </remarks>
public sealed record DriveSecrets
{
    /// <summary>No secrets: everything stored stays as it is.</summary>
    public static DriveSecrets None { get; } = new();

    /// <summary>The entries. Never <see langword="null"/>.</summary>
    public IReadOnlyDictionary<string, string?> Values { get; init; } = ReadOnlyDictionary<string, string?>.Empty;

    /// <summary>True when there is no entry.</summary>
    [JsonIgnore]
    public bool IsEmpty => Values.Count == 0;

    /// <summary>Hides the values.</summary>
    /// <returns>A text that names only the number of entries.</returns>
    public override string ToString() => $"DriveSecrets {{ Count = {Values.Count} }}";
}

/// <summary>
/// A drive as it stands in the add or edit form: the definition with the current form values, and the
/// secrets typed so far. Nothing of it needs to be stored yet.
/// </summary>
/// <remarks>
/// The definition always has an id (<see cref="DriveDefinition.CreateNew"/> assigns one when the form
/// opens). The engine uses that id as the owner of anything a form step stores before the drive itself is
/// saved - the tokens of an interactive sign-in in particular - and
/// <see cref="IDriveManager.DiscardDraftAsync"/> removes it again when the form is cancelled. For an
/// existing drive, stored secrets are used for every key that <see cref="Secrets"/> does not mention.
/// </remarks>
public sealed record DriveDraft
{
    /// <summary>The definition with the form's current values. Need not be valid yet.</summary>
    public required DriveDefinition Definition { get; init; }

    /// <summary>The secrets typed into the form and not stored yet. Never <see langword="null"/>.</summary>
    public DriveSecrets Secrets { get; init; } = DriveSecrets.None;

    /// <summary>True for a drive that is being added; false for a stored drive that is being edited.</summary>
    public bool IsNew { get; init; }
}

/// <summary>Who asked for a drive operation. Recorded in the log and used for decisions that differ between a user's request and the engine's own.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DriveCommandOrigin>))]
public enum DriveCommandOrigin
{
    /// <summary>The user, in the main window.</summary>
    Window = 0,

    /// <summary>The user, in the notification-area menu.</summary>
    Tray = 1,

    /// <summary>A command line.</summary>
    CommandLine = 2,

    /// <summary>The file-manager integration.</summary>
    Shell = 3,

    /// <summary>The engine itself: program start, automatic reconnect, unlock, a settings change, an import.</summary>
    Automatic = 4,
}

/// <summary>What happens when a stored drive that is connected is changed.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ConnectedDriveUpdate>))]
public enum ConnectedDriveUpdate
{
    /// <summary>The update is refused with <see cref="EngineErrorKind.AlreadyConnected"/>; the user disconnects first. The default.</summary>
    Refuse = 0,

    /// <summary>The drive is disconnected (by the rules of a normal disconnect), the definition is stored, and the drive is connected again.</summary>
    Reconnect = 1,
}

/// <summary>How a drive is added.</summary>
public sealed record DriveAddOptions
{
    /// <summary>Connect the drive right after it was stored - what the form's primary button does. Default false.</summary>
    public bool ConnectAfterAdd { get; init; }

    /// <summary>The options of that connect; <see langword="null"/> for the defaults of an interactive connect.</summary>
    public DriveConnectOptions? Connect { get; init; }
}

/// <summary>How a drive is updated.</summary>
public sealed record DriveUpdateOptions
{
    /// <summary>When supplied, reject an edit based on an older definition.</summary>
    public DateTimeOffset? ExpectedModifiedUtc { get; init; }

    /// <summary>What to do when the drive is connected. Default <see cref="ConnectedDriveUpdate.Refuse"/>.</summary>
    public ConnectedDriveUpdate WhenConnected { get; init; } = ConnectedDriveUpdate.Refuse;
}

/// <summary>How a drive is removed.</summary>
public sealed record DriveRemoveOptions
{
    /// <summary>Disconnect the drive first when it is connected. Default false: removing a connected drive is refused with <see cref="EngineErrorKind.AlreadyConnected"/>.</summary>
    public bool DisconnectFirst { get; init; }

    /// <summary>With <see cref="DisconnectFirst"/>: unmount even while programs have files open on the drive. Default false.</summary>
    public bool Force { get; init; }

    /// <summary>
    /// Remove the drive even when its cache holds changes that were never uploaded; they are lost. Default
    /// false: such a removal is refused with <see cref="EngineErrorKind.DriveInUse"/>.
    /// </summary>
    public bool DiscardPendingUploads { get; init; }
}

/// <summary>How a drive is connected.</summary>
public sealed record DriveConnectOptions
{
    /// <summary>The options of a connect the user asked for in the main window.</summary>
    public static DriveConnectOptions Default { get; } = new();

    /// <summary>
    /// True (the default) when a user is there to sign in or answer questions: the connect may open the
    /// sign-in browser and ask through the interaction broker. False for unattended connects: a drive that
    /// needs the user then goes to <see cref="DriveState.SignInRequired"/> instead.
    /// </summary>
    public bool Interactive { get; init; } = true;

    /// <summary>Who asked. Default <see cref="DriveCommandOrigin.Window"/>.</summary>
    public DriveCommandOrigin Origin { get; init; } = DriveCommandOrigin.Window;

    /// <summary>Open a file-manager window at the drive when it is connected; <see langword="null"/> (the default) follows the settings.</summary>
    public bool? OpenFileManager { get; init; }

    /// <summary>
    /// Credentials for this connection only - for drives with "sign in on each connection", whose secrets
    /// are never stored. Kept in the engine's memory until the drive disconnects. <see langword="null"/> for
    /// none (the engine then asks through the interaction broker when it needs them).
    /// </summary>
    public DriveSecrets? SessionSecrets { get; init; }

    /// <summary>
    /// True (the default): the call returns when the drive is usable or the attempt has ended. False: the
    /// call returns as soon as the attempt has started; its progress and end arrive as drive events.
    /// </summary>
    public bool WaitForCompletion { get; init; } = true;
}

/// <summary>How a drive is disconnected.</summary>
public sealed record DriveDisconnectOptions
{
    /// <summary>The options of a disconnect the user asked for in the main window.</summary>
    public static DriveDisconnectOptions Default { get; } = new();

    /// <summary>
    /// Unmount even while programs have files open on the drive (their handles become invalid). Default
    /// false: the disconnect is then refused with <see cref="EngineErrorKind.DriveInUse"/> and the list of
    /// open files. The user interface asks first (<see cref="IDriveManager.CanDisconnectAsync"/>) and
    /// repeats the request with true when the user agrees.
    /// </summary>
    public bool Force { get; init; }

    /// <summary>What happens to changes that are not uploaded yet. Default <see cref="PendingUploadHandling.Wait"/>.</summary>
    public PendingUploadHandling PendingUploads { get; init; } = PendingUploadHandling.Wait;

    /// <summary>Who asked. Default <see cref="DriveCommandOrigin.Window"/>.</summary>
    public DriveCommandOrigin Origin { get; init; } = DriveCommandOrigin.Window;

    /// <summary>True (the default): the call returns when the drive is unmounted or the attempt has ended. False: it returns as soon as the disconnect has started.</summary>
    public bool WaitForCompletion { get; init; } = true;
}

/// <summary>One file or folder a program has open on a drive.</summary>
/// <param name="Path">The path inside the drive, in the form the file-system seam uses (rooted, backslashes).</param>
/// <param name="WindowsPath">The full path as programs see it (<c>R:\folder\file.txt</c>); <see langword="null"/> when the drive is not mounted.</param>
/// <param name="IsFolder">True for a folder.</param>
/// <param name="IsWriting">True when the program holds a handle that can write.</param>
public sealed record OpenFileUse(string Path, string? WindowsPath, bool IsFolder, bool IsWriting);

/// <summary>The files one program has open on a drive.</summary>
public sealed record ProcessOpenFiles
{
    /// <summary>The Windows process id.</summary>
    public required int ProcessId { get; init; }

    /// <summary>The image file name (<c>winword.exe</c>); <see langword="null"/> when unknown.</summary>
    public string? ProcessName { get; init; }

    /// <summary>The full path of the image; <see langword="null"/> when unknown.</summary>
    public string? ImagePath { get; init; }

    /// <summary>The files and folders it has open, most recently opened first. Never <see langword="null"/>.</summary>
    public IReadOnlyList<OpenFileUse> Files { get; init; } = [];
}

/// <summary>Whether one drive can be disconnected right now without disturbing anybody.</summary>
public sealed record DriveDisconnectCheck
{
    /// <summary>The drive.</summary>
    public required Guid DriveId { get; init; }

    /// <summary>The drive's name.</summary>
    public required string Name { get; init; }

    /// <summary>The mount point as short text (<c>R:</c> or a folder path); <see langword="null"/> when not mounted.</summary>
    public string? MountPoint { get; init; }

    /// <summary>The programs with open files, largest number of files first. Never <see langword="null"/>.</summary>
    public IReadOnlyList<ProcessOpenFiles> Processes { get; init; } = [];

    /// <summary>Files with changes that are not uploaded yet (failed ones included).</summary>
    public int PendingUploads { get; init; }

    /// <summary>Bytes those files still have to send.</summary>
    public long PendingUploadBytes { get; init; }

    /// <summary>Of <see cref="PendingUploads"/>, the files whose upload finally failed.</summary>
    public int FailedUploads { get; init; }

    /// <summary>Transfers running right now.</summary>
    public int ActiveTransfers { get; init; }

    /// <summary>True when no program has a file open on the drive.</summary>
    [JsonIgnore]
    public bool HasNoOpenFiles => Processes.Count == 0;

    /// <summary>True when the drive can be disconnected without forcing and without waiting: no open file, no pending upload, no running transfer.</summary>
    [JsonIgnore]
    public bool IsIdle => Processes.Count == 0 && PendingUploads == 0 && ActiveTransfers == 0;
}

/// <summary>The answer to "can these drives be disconnected now?".</summary>
public sealed record DisconnectCheck
{
    /// <summary>One entry per drive asked about that is mounted, in list order. Drives that are not mounted are left out. Never <see langword="null"/>.</summary>
    public IReadOnlyList<DriveDisconnectCheck> Drives { get; init; } = [];

    /// <summary>True when every drive of <see cref="Drives"/> is idle.</summary>
    [JsonIgnore]
    public bool AllIdle
    {
        get
        {
            foreach (DriveDisconnectCheck drive in Drives)
            {
                if (!drive.IsIdle)
                {
                    return false;
                }
            }

            return true;
        }
    }
}

/// <summary>The outcome of an operation on one drive.</summary>
public sealed record DriveOperationResult
{
    /// <summary>The drive the operation was about.</summary>
    public required Guid DriveId { get; init; }

    /// <summary>
    /// The drive after the operation: definition and live state. Present whenever the drive exists
    /// afterwards, also when the operation failed; <see langword="null"/> after a removal and for an unknown
    /// drive.
    /// </summary>
    public DriveSnapshot? Drive { get; init; }

    /// <summary>The failure; <see langword="null"/> when the operation succeeded.</summary>
    public EngineError? Error { get; init; }

    /// <summary>The validation result when the operation checked a definition (add, update); otherwise <see langword="null"/>. Warnings may be present on success.</summary>
    public DriveValidationResult? Validation { get; init; }

    /// <summary>For a disconnect or removal refused with <see cref="EngineErrorKind.DriveInUse"/>: what is in use; otherwise <see langword="null"/>.</summary>
    public DriveDisconnectCheck? InUse { get; init; }

    /// <summary>True when there is no <see cref="Error"/>.</summary>
    [JsonIgnore]
    public bool Succeeded => Error is null;
}

/// <summary>The outcome of an operation on several drives.</summary>
public sealed record DriveBatchResult
{
    /// <summary>Why the operation as a whole was not carried out (for example the application is locked); <see langword="null"/> when it ran.</summary>
    public EngineError? Error { get; init; }

    /// <summary>One entry per drive the operation touched, in list order. Never <see langword="null"/>.</summary>
    public IReadOnlyList<DriveOperationResult> Results { get; init; } = [];

    /// <summary>True when the operation ran and every drive's result succeeded.</summary>
    [JsonIgnore]
    public bool Succeeded
    {
        get
        {
            if (Error is not null)
            {
                return false;
            }

            foreach (DriveOperationResult result in Results)
            {
                if (!result.Succeeded)
                {
                    return false;
                }
            }

            return true;
        }
    }
}

/// <summary>What a check of a draft found, beyond the pure rules a user interface can evaluate itself.</summary>
public sealed record DriveValidationReport
{
    /// <summary>
    /// The result of the drive validator, evaluated by the engine with the full context: the other drives
    /// (name and mount-point uniqueness), the storage kind's form, and the secrets that are already stored.
    /// </summary>
    public required DriveValidationResult Validation { get; init; }

    /// <summary>How the drive's options would be honoured on this machine, and which cannot be; <see langword="null"/> when the storage kind is unknown.</summary>
    public EffectiveDriveOptions? Effective { get; init; }

    /// <summary>The problem a mount of this definition would meet right now (letter taken, folder unusable, driver missing); <see langword="null"/> when none was found or the check was not possible.</summary>
    public EngineError? MountProblem { get; init; }

    /// <summary>Whether the drive needs an interactive sign-in before it can connect.</summary>
    public AuthorizationState Authorization { get; init; }

    /// <summary>A one-line description of where the drive points, for the form's preview; <see langword="null"/> while the values are incomplete or there is nothing to show.</summary>
    public EndpointSummary? Endpoint { get; init; }
}

/// <summary>The outcome of trying a draft against its storage without mounting anything.</summary>
public sealed record DriveTestResult
{
    /// <summary>The failure; <see langword="null"/> when the storage was reached, signed in to and its root read.</summary>
    public EngineError? Error { get; init; }

    /// <summary>The validation result that preceded the attempt. A draft with errors is not tried: <see cref="Error"/> is then <see cref="EngineErrorKind.InvalidDriveDefinition"/>.</summary>
    public DriveValidationResult? Validation { get; init; }

    /// <summary>What the connected provider can do; <see langword="null"/> on failure.</summary>
    public ProviderCapabilities? Capabilities { get; init; }

    /// <summary>The signed-in account, when the storage reports one.</summary>
    public AccountInfo? Account { get; init; }

    /// <summary>The storage's capacity figures, when it reports them.</summary>
    public SpaceInfo? Space { get; init; }

    /// <summary>Free-form description of the server that answered; <see langword="null"/> when none.</summary>
    public string? ServerDescription { get; init; }

    /// <summary>Which of the drive's addresses answered: 0 for the primary, 1 for the first alternate; <see langword="null"/> for storage kinds without an address. Copied from <see cref="ProviderInfo.AddressIndex"/>.</summary>
    public int? AddressIndex { get; init; }

    /// <summary>The address that answered as <c>host:port</c>; <see langword="null"/> when <see cref="AddressIndex"/> is. Copied from <see cref="ProviderInfo.Address"/>.</summary>
    public string? Address { get; init; }

    /// <summary>How long the attempt took.</summary>
    public TimeSpan Elapsed { get; init; }

    /// <summary>True when there is no <see cref="Error"/>.</summary>
    [JsonIgnore]
    public bool Succeeded => Error is null;
}

/// <summary>The outcome of an interactive sign-in for a draft.</summary>
public sealed record DriveAuthorizationResult
{
    /// <summary>
    /// The failure; <see langword="null"/> when the sign-in succeeded or was not needed. A sign-in the user
    /// gave up is <see cref="EngineErrorKind.Cancelled"/> (shown as nothing); a missing application
    /// registration is a storage failure of kind <see cref="StorageErrorKind.InvalidConfiguration"/>.
    /// </summary>
    public EngineError? Error { get; init; }

    /// <summary>The state after the attempt.</summary>
    public AuthorizationState State { get; init; }

    /// <summary>The account that signed in; <see langword="null"/> when the service does not tell or nothing was signed in.</summary>
    public AccountInfo? Account { get; init; }

    /// <summary>
    /// The draft's definition with what the sign-in determined merged in: non-secret settings (for example
    /// the account's regional address) and the account's display text. The form continues with this
    /// definition. <see langword="null"/> on failure.
    /// </summary>
    public DriveDefinition? Definition { get; init; }

    /// <summary>True when there is no <see cref="Error"/>.</summary>
    [JsonIgnore]
    public bool Succeeded => Error is null;
}

/// <summary>Whether a draft can connect without the user, and what the form should offer.</summary>
public sealed record DriveAuthorizationInfo
{
    /// <summary>The state.</summary>
    public AuthorizationState State { get; init; }

    /// <summary>True when the storage kind signs in interactively at all (browser or embedded window).</summary>
    public bool UsesInteractiveSignIn { get; init; }

    /// <summary>
    /// For kinds that sign in with an application registration: the key of the registration the user has to
    /// supply in the settings before a sign-in can work (<c>ApplicationKeys</c>); <see langword="null"/> when
    /// none is needed or it is already complete.
    /// </summary>
    public string? MissingApplicationKey { get; init; }

    /// <summary>The account text stored with the drive from an earlier sign-in; <see langword="null"/> when none.</summary>
    public string? AccountDisplay { get; init; }
}

/// <summary>One drive letter with what holds it, for the letter list of the drive form.</summary>
public sealed record DriveLetterDescription
{
    /// <summary>The letter, upper case.</summary>
    public required char Letter { get; init; }

    /// <summary>What the letter is used for in the engine's logon session.</summary>
    public DriveLetterUse Use { get; init; }

    /// <summary>True when the drive form lists the letter (<c>D</c> to <c>Z</c>).</summary>
    public bool IsOffered { get; init; }

    /// <summary>
    /// True when the drive the list was asked for can take the letter: it is free, it is a leftover of an
    /// earlier run of this product, or it is that drive's own current letter - and no other drive of the
    /// list has it stored.
    /// </summary>
    public bool IsSelectable { get; init; }

    /// <summary>The drive of this product mounted on the letter right now; <see langword="null"/> when none is.</summary>
    public Guid? MountedDriveId { get; init; }

    /// <summary>
    /// The drive of this product that has the letter stored as its fixed letter without being mounted on it
    /// right now; <see langword="null"/> when none has. Such a letter is free in Windows but taken in the list.
    /// </summary>
    public Guid? ReservedByDriveId { get; init; }

    /// <summary>The name of the drive of <see cref="MountedDriveId"/> or <see cref="ReservedByDriveId"/>; otherwise <see langword="null"/>.</summary>
    public string? DriveName { get; init; }

    /// <summary>The label of the volume that holds the letter, when one could be read; otherwise <see langword="null"/>.</summary>
    public string? VolumeLabel { get; init; }

    /// <summary>The network name a letter of another network provider points at (<c>\\server\share</c>); otherwise <see langword="null"/>.</summary>
    public string? RemotePath { get; init; }

    /// <summary>
    /// The string key of the suffix that says what holds the letter:
    /// <see cref="EngineStringKeys.LetterReserved"/> for a reserved letter, otherwise
    /// <see cref="DriveStringKeys.LetterUseLabel"/> of <see cref="Use"/>; <see langword="null"/> for a letter
    /// nothing holds.
    /// </summary>
    [JsonIgnore]
    public string? UseLabelKey => ReservedByDriveId is not null && Use is DriveLetterUse.Free or DriveLetterUse.StaleOwnMount
        ? EngineStringKeys.LetterReserved
        : DriveStringKeys.LetterUseLabel(Use);
}

/// <summary>What to show when a drive is opened in the file manager.</summary>
public sealed record OpenInFileManagerRequest
{
    /// <summary>The path inside the drive (seam form) of the folder to open or of the item to reveal; <see langword="null"/> for the drive's root.</summary>
    public string? Path { get; init; }

    /// <summary>When true and <see cref="Path"/> names an item, its parent folder is opened with the item selected; otherwise the path is opened as a folder.</summary>
    public bool Select { get; init; }
}

/// <summary>What changed about the drive list.</summary>
/// <remarks>The numeric values are stable.</remarks>
[JsonConverter(typeof(JsonStringEnumConverter<DriveChangeKind>))]
public enum DriveChangeKind
{
    /// <summary>A drive was added. <see cref="DriveChange.Drive"/> is the new drive.</summary>
    Added = 0,

    /// <summary>A drive's definition changed (its live state may have changed with it). <see cref="DriveChange.Drive"/> is the drive now.</summary>
    Updated = 1,

    /// <summary>A drive was removed. <see cref="DriveChange.Drive"/> is the drive as it last was.</summary>
    Removed = 2,

    /// <summary>Only the live state of a drive changed. <see cref="DriveChange.Drive"/> is the drive now.</summary>
    StatusChanged = 3,

    /// <summary>The list order changed. <see cref="DriveChange.Order"/> holds every drive id in the new order.</summary>
    Reordered = 4,

    /// <summary>The whole list was replaced (an import that removed the existing drives, a reload of the configuration). Clients read the list again.</summary>
    Reset = 5,
}

/// <summary>One change of the drive list or of a drive's live state.</summary>
public sealed record DriveChange
{
    /// <summary>What changed.</summary>
    public required DriveChangeKind Kind { get; init; }

    /// <summary>
    /// The position of the change in the engine's stream of drive changes: starts at 1 with every engine
    /// instance and grows by one per change. A client that sees a gap has missed changes and reads the list
    /// again.
    /// </summary>
    public long Sequence { get; init; }

    /// <summary>The drive concerned; <see cref="Guid.Empty"/> for <see cref="DriveChangeKind.Reordered"/> and <see cref="DriveChangeKind.Reset"/>.</summary>
    public Guid DriveId { get; init; }

    /// <summary>The drive; see <see cref="DriveChangeKind"/> for which version. <see langword="null"/> for <see cref="DriveChangeKind.Reordered"/> and <see cref="DriveChangeKind.Reset"/>.</summary>
    public DriveSnapshot? Drive { get; init; }

    /// <summary>The state the drive was in before, for <see cref="DriveChangeKind.StatusChanged"/> and <see cref="DriveChangeKind.Updated"/>; otherwise <see langword="null"/>.</summary>
    public DriveState? PreviousState { get; init; }

    /// <summary>For <see cref="DriveChangeKind.Reordered"/>: every drive id in the new order; otherwise empty. Never <see langword="null"/>.</summary>
    public IReadOnlyList<Guid> Order { get; init; } = [];
}
