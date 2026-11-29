using System.Text.Json.Serialization;
using Drivio.Core.Capabilities;
using Drivio.Core.Drives;

namespace Drivio.Core.Transfer;

/// <summary>Why an export or an import as a whole could not be carried out.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TransferErrorKind>))]
public enum TransferErrorKind
{
    /// <summary>A failure without a more specific kind.</summary>
    Unknown = 0,

    /// <summary>The file is not a configuration bundle of this product (not JSON, or the format marker is missing).</summary>
    NotABundle = 1,

    /// <summary>The bundle was written in a format version this build does not read. Arguments: version found, newest version supported.</summary>
    UnsupportedVersion = 2,

    /// <summary>The bundle is damaged or inconsistent.</summary>
    Corrupted = 3,

    /// <summary>The file is larger than <see cref="BundleFormat.MaxFileSizeBytes"/>.</summary>
    TooLarge = 4,

    /// <summary>The bundle is protected and no password was given.</summary>
    PasswordRequired = 5,

    /// <summary>The content could not be decrypted: the password is wrong or the file is damaged.</summary>
    WrongPassword = 6,

    /// <summary>The export password is missing although credentials are included, or does not have the required length.</summary>
    InvalidPassword = 7,

    /// <summary>The application is locked.</summary>
    AppLocked = 8,

    /// <summary>The existing drives could not all be disconnected and removed (replace-all import); nothing was imported.</summary>
    RemoveExistingFailed = 9,

    /// <summary>The configuration could not be read from or written to the application's stores.</summary>
    StoreFailed = 10,

    /// <summary>The operation was cancelled.</summary>
    Cancelled = 11,

    /// <summary>Export and import are not part of this build.</summary>
    NotSupported = 12,

    /// <summary>The administrator policy of this computer forbids the operation (export or import).</summary>
    ForbiddenByPolicy = 13,

    // ---- problems with the bundle file itself, before its content is looked at (exports to and imports
    //      from a file; see IConfigTransferService in Drivio.Core.Engine)

    /// <summary>The path is not an absolute path of a local or network file.</summary>
    InvalidFilePath = 20,

    /// <summary>The file to import does not exist.</summary>
    FileNotFound = 21,

    /// <summary>The file cannot be opened or created for lack of rights.</summary>
    FileAccessDenied = 22,

    /// <summary>The file is in use by another program.</summary>
    FileInUse = 23,

    /// <summary>The disk is full; the export was not written and no partial file is left.</summary>
    DiskFull = 24,

    /// <summary>
    /// The path lies on a drive of this product. Configuration is not exported to or imported from a
    /// mounted drive, whose availability depends on the configuration itself.
    /// </summary>
    FileOnMountedDrive = 25,

    /// <summary>Reading or writing the file failed for another reason (device error, the file vanished while it was read).</summary>
    FileUnreadable = 26,
}

/// <summary>A failure of an export or import as a whole.</summary>
public sealed record TransferError
{
    /// <summary>The category.</summary>
    public required TransferErrorKind Kind { get; init; }

    /// <summary>Diagnostic text for logs; never <see langword="null"/>, never contains a password or a secret.</summary>
    public string Message { get; init; } = string.Empty;

    /// <summary>Values to insert into the message of <see cref="MessageKey"/>. Invariant text; never <see langword="null"/>.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>The string key of the user-visible text (<see cref="TransferStringKeys.Errors"/>).</summary>
    [JsonIgnore]
    public string MessageKey => TransferStringKeys.Error(Kind);

    /// <summary>Creates an error.</summary>
    /// <param name="kind">The category.</param>
    /// <param name="message">Diagnostic text; <see langword="null"/> becomes empty.</param>
    /// <param name="arguments">Values for the user-visible message.</param>
    /// <returns>The error.</returns>
    public static TransferError Create(TransferErrorKind kind, string? message = null, params string[] arguments) =>
        new() { Kind = kind, Message = message ?? string.Empty, Arguments = arguments ?? [] };
}

/// <summary>What an export contains and how it is protected.</summary>
public sealed record ExportOptions
{
    /// <summary>Include the application settings (general, browser, language, cache, proxy, quick operations and so on; never the lock settings). Default true.</summary>
    public bool IncludeSettings { get; init; } = true;

    /// <summary>
    /// Include credentials: the stored secrets of every drive and of the application. Default false.
    /// Makes <see cref="Password"/> mandatory. Drives with "sign in on each connection" have nothing to
    /// include.
    /// </summary>
    public bool IncludeSecrets { get; init; }

    /// <summary>
    /// The password that protects the bundle; <see langword="null"/> or empty writes a plain bundle.
    /// <see cref="BundleFormat.MinPasswordLength"/> to <see cref="BundleFormat.MaxPasswordLength"/>
    /// characters when given. Confidential; never stored.
    /// </summary>
    public string? Password { get; init; }

    /// <summary>Hides the password.</summary>
    /// <returns>A text without the password.</returns>
    public override string ToString() =>
        $"ExportOptions {{ IncludeSettings = {IncludeSettings}, IncludeSecrets = {IncludeSecrets}, HasPassword = {!string.IsNullOrEmpty(Password)} }}";
}

/// <summary>The answer of <see cref="IConfigurationExchange.ExportAsync"/>.</summary>
public sealed record ExportResult
{
    /// <summary>The failure; <see langword="null"/> when the export succeeded.</summary>
    public TransferError? Error { get; init; }

    /// <summary>The bytes of the bundle file; empty when the export failed. A protected bundle is safe to hand to the user interface; a plain one contains no secret.</summary>
    public ReadOnlyMemory<byte> Content { get; init; }

    /// <summary>A file name to propose in the save dialog (<see cref="BundleFormat.SuggestFileName"/>).</summary>
    public string SuggestedFileName { get; init; } = string.Empty;

    /// <summary>What the bundle contains.</summary>
    public BundleContents Contents { get; init; }

    /// <summary>The number of drives written.</summary>
    public int DriveCount { get; init; }

    /// <summary>True when the bundle is password-protected.</summary>
    public bool IsProtected { get; init; }

    /// <summary>True when there is no <see cref="Error"/>.</summary>
    [JsonIgnore]
    public bool Succeeded => Error is null;
}

/// <summary>How imported drives are combined with the drives that exist.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ImportMode>))]
public enum ImportMode
{
    /// <summary>
    /// Keep the existing drives and add the imported ones, skipping every imported drive that duplicates an
    /// existing or an earlier imported one (<see cref="DriveDuplicateKey"/>). The default.
    /// </summary>
    MergeSkipDuplicates = 0,

    /// <summary>
    /// Remove every existing drive first - connected drives are disconnected, their definitions, secrets and
    /// caches are deleted - and then add all imported drives. Irreversible; the user interface asks for
    /// confirmation. When the existing drives cannot all be removed nothing is imported.
    /// </summary>
    ReplaceAll = 1,
}

/// <summary>How an import is carried out.</summary>
public sealed record ImportOptions
{
    /// <summary>Merge or replace. Default <see cref="ImportMode.MergeSkipDuplicates"/>.</summary>
    public ImportMode Mode { get; init; } = ImportMode.MergeSkipDuplicates;

    /// <summary>The password of a protected bundle; ignored for a plain one. Confidential; never stored.</summary>
    public string? Password { get; init; }

    /// <summary>Import the application settings when the bundle has any (the lock settings of this machine always stay). Default true.</summary>
    public bool ImportSettings { get; init; } = true;

    /// <summary>Import credentials when the bundle has any. Default true. When false the imported drives ask for sign-in at their first connection.</summary>
    public bool ImportSecrets { get; init; } = true;

    /// <summary>Hides the password.</summary>
    /// <returns>A text without the password.</returns>
    public override string ToString() =>
        $"ImportOptions {{ Mode = {Mode}, ImportSettings = {ImportSettings}, ImportSecrets = {ImportSecrets}, HasPassword = {!string.IsNullOrEmpty(Password)} }}";
}

/// <summary>The steps of an import, in order; reported through the progress callback.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ImportStep>))]
public enum ImportStep
{
    /// <summary>Parsing the file and checking its header.</summary>
    Reading = 0,

    /// <summary>Deriving the key and decrypting the content (protected bundles only).</summary>
    Decrypting = 1,

    /// <summary>Planning: duplicates, letters, validity.</summary>
    Planning = 2,

    /// <summary>Disconnecting and removing the existing drives (replace-all only). <see cref="ImportProgress.Current"/> counts drives.</summary>
    RemovingExistingDrives = 3,

    /// <summary>Applying the application settings.</summary>
    ImportingSettings = 4,

    /// <summary>Storing the drives and their secrets. <see cref="ImportProgress.Current"/> counts drives.</summary>
    ImportingDrives = 5,

    /// <summary>Done.</summary>
    Completed = 6,
}

/// <summary>One progress report of an import.</summary>
/// <param name="Step">The step that is running.</param>
/// <param name="Current">Items of the step done so far; 0 for steps without items.</param>
/// <param name="Total">Items of the step in total; 0 for steps without items.</param>
/// <param name="DriveName">The drive being processed, for the steps that count drives; otherwise <see langword="null"/>.</param>
public readonly record struct ImportProgress(ImportStep Step, int Current = 0, int Total = 0, string? DriveName = null);

/// <summary>What happened to one drive of the bundle.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ImportDriveOutcome>))]
public enum ImportDriveOutcome
{
    /// <summary>The drive was added. It arrives disconnected, whatever its "connect at start" option says, until the next start or the user connects it.</summary>
    Imported = 0,

    /// <summary>Skipped: an existing drive, or an earlier drive of the same bundle, has the same duplicate key.</summary>
    SkippedDuplicate = 1,

    /// <summary>Skipped: the drive is mounted on a letter and no letter is free for it.</summary>
    SkippedNoFreeLetter = 2,

    /// <summary>Skipped: the definition violates a rule that cannot be repaired by the import (see <see cref="ImportDriveResult.ValidationErrors"/>).</summary>
    SkippedInvalid = 3,

    /// <summary>The drive should have been added but storing it failed (see <see cref="ImportDriveResult.Error"/>).</summary>
    Failed = 4,
}

/// <summary>The kinds of remark an import attaches to a drive or to the settings.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ImportNoteKind>))]
public enum ImportNoteKind
{
    /// <summary>The drive's letter was taken; another free letter was assigned. Arguments: letter in the bundle, letter assigned.</summary>
    LetterReassigned = 0,

    /// <summary>The drive's name was taken by a different drive; a counter was appended. Arguments: name in the bundle, name assigned.</summary>
    NameChanged = 1,

    /// <summary>A stored option cannot be honoured on this machine; it is kept and the nearest behaviour is used. <see cref="ImportNote.OptionKey"/> and <see cref="ImportNote.Reason"/> are set.</summary>
    OptionNotHonoured = 2,

    /// <summary>This build cannot use the drive's storage kind; the drive is kept and cannot be connected. <see cref="ImportNote.Reason"/> is set.</summary>
    StorageUnavailable = 3,

    /// <summary>The bundle carried no credentials for the drive (or they were not imported); the drive asks for sign-in at its first connection.</summary>
    SignInRequired = 4,

    /// <summary>A setting of the bundle is not valid on this machine and was left as it is here. Argument: the setting's identifier.</summary>
    SettingNotApplied = 5,

    /// <summary>A warning of the drive validator. <see cref="ImportNote.OptionKey"/> is set.</summary>
    Warning = 6,
}

/// <summary>One remark of an import.</summary>
public sealed record ImportNote
{
    /// <summary>What the remark is about.</summary>
    public required ImportNoteKind Kind { get; init; }

    /// <summary>String key of the remark's text (<see cref="TransferStringKeys.Notes"/>, or a validator message key for <see cref="ImportNoteKind.Warning"/>).</summary>
    public required string MessageKey { get; init; }

    /// <summary>Values to insert into the text. Invariant text; never <see langword="null"/>.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>The drive option or setting concerned; <see langword="null"/> when none.</summary>
    public string? OptionKey { get; init; }

    /// <summary>The technical reason, for <see cref="ImportNoteKind.OptionNotHonoured"/> and <see cref="ImportNoteKind.StorageUnavailable"/>; otherwise <see langword="null"/>.</summary>
    public CapabilityAnswer? Reason { get; init; }

    /// <summary>String key of what is used instead, for <see cref="ImportNoteKind.OptionNotHonoured"/>; otherwise <see langword="null"/>.</summary>
    public string? FallbackKey { get; init; }
}

/// <summary>The result for one drive of the bundle.</summary>
public sealed record ImportDriveResult
{
    /// <summary>The drive's id inside the bundle.</summary>
    public required Guid SourceId { get; init; }

    /// <summary>The drive's name inside the bundle.</summary>
    public required string Name { get; init; }

    /// <summary>The drive's storage key.</summary>
    public required string StorageKey { get; init; }

    /// <summary>What happened.</summary>
    public required ImportDriveOutcome Outcome { get; init; }

    /// <summary>
    /// The definition as it was (or, in a plan, will be) stored: normalised, with the id, name, letter and
    /// list position the import assigned. <see langword="null"/> for skipped drives.
    /// </summary>
    public DriveDefinition? Definition { get; init; }

    /// <summary>For <see cref="ImportDriveOutcome.SkippedDuplicate"/>: the id of the drive it duplicates; otherwise <see langword="null"/>.</summary>
    public Guid? DuplicateOf { get; init; }

    /// <summary>Remarks: reassigned letter, options that cannot be honoured here, missing credentials. Never <see langword="null"/>.</summary>
    public IReadOnlyList<ImportNote> Notes { get; init; } = [];

    /// <summary>For <see cref="ImportDriveOutcome.SkippedInvalid"/>: the errors of the drive validator; otherwise empty. Never <see langword="null"/>.</summary>
    public IReadOnlyList<DriveValidationError> ValidationErrors { get; init; } = [];

    /// <summary>For <see cref="ImportDriveOutcome.Failed"/>: the failure; otherwise <see langword="null"/>.</summary>
    public EngineError? Error { get; init; }
}

/// <summary>
/// The report of an import (or of its preview): what was imported, what was skipped and why, and which
/// options cannot be honoured on this machine.
/// </summary>
public sealed record ImportReport
{
    /// <summary>The failure of the import as a whole; <see langword="null"/> when it ran (individual drives may still have been skipped or failed).</summary>
    public TransferError? Error { get; init; }

    /// <summary>True for the result of <see cref="IConfigurationExchange.PreviewAsync"/>: nothing was changed.</summary>
    public bool IsPreview { get; init; }

    /// <summary>The mode the import ran in.</summary>
    public ImportMode Mode { get; init; }

    /// <summary>One entry per drive of the bundle, in bundle order. Never <see langword="null"/>.</summary>
    public IReadOnlyList<ImportDriveResult> Drives { get; init; } = [];

    /// <summary>The number of existing drives that were removed first (replace-all), or would be in a preview.</summary>
    public int RemovedDriveCount { get; init; }

    /// <summary>True when the bundle's application settings were applied (or would be).</summary>
    public bool SettingsImported { get; init; }

    /// <summary>True when credentials from the bundle were stored (or would be).</summary>
    public bool SecretsImported { get; init; }

    /// <summary>Remarks about the settings. Never <see langword="null"/>.</summary>
    public IReadOnlyList<ImportNote> SettingsNotes { get; init; } = [];

    /// <summary>The number of drives with outcome <see cref="ImportDriveOutcome.Imported"/>.</summary>
    [JsonIgnore]
    public int ImportedCount => Count(ImportDriveOutcome.Imported);

    /// <summary>The number of drives that were skipped for any reason.</summary>
    [JsonIgnore]
    public int SkippedCount =>
        Count(ImportDriveOutcome.SkippedDuplicate) + Count(ImportDriveOutcome.SkippedNoFreeLetter) + Count(ImportDriveOutcome.SkippedInvalid);

    /// <summary>The number of drives with outcome <see cref="ImportDriveOutcome.Failed"/>.</summary>
    [JsonIgnore]
    public int FailedCount => Count(ImportDriveOutcome.Failed);

    /// <summary>The options that cannot be honoured on this machine, over all imported drives: every note of kind <see cref="ImportNoteKind.OptionNotHonoured"/> or <see cref="ImportNoteKind.StorageUnavailable"/> with its drive.</summary>
    [JsonIgnore]
    public IEnumerable<(ImportDriveResult Drive, ImportNote Note)> UnhonouredOptions
    {
        get
        {
            foreach (ImportDriveResult drive in Drives)
            {
                foreach (ImportNote note in drive.Notes)
                {
                    if (note.Kind is ImportNoteKind.OptionNotHonoured or ImportNoteKind.StorageUnavailable)
                    {
                        yield return (drive, note);
                    }
                }
            }
        }
    }

    /// <summary>True when there is no <see cref="Error"/>.</summary>
    [JsonIgnore]
    public bool Succeeded => Error is null;

    /// <summary>Creates the report of an import that failed as a whole.</summary>
    /// <param name="error">The failure; must not be <see langword="null"/>.</param>
    /// <param name="mode">The mode that was asked for.</param>
    /// <returns>A report without drive results.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="error"/> is <see langword="null"/>.</exception>
    public static ImportReport Failed(TransferError error, ImportMode mode = ImportMode.MergeSkipDuplicates)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new ImportReport { Error = error, Mode = mode };
    }

    private int Count(ImportDriveOutcome outcome)
    {
        int count = 0;
        foreach (ImportDriveResult drive in Drives)
        {
            if (drive.Outcome == outcome)
            {
                count++;
            }
        }

        return count;
    }
}

/// <summary>What can be told about a bundle without its password.</summary>
public sealed record BundleInspection
{
    /// <summary>The problem with the file; <see langword="null"/> when its header is readable and consistent. When the file itself could not be read (one of the file kinds of <see cref="TransferErrorKind"/>) the other members keep their defaults.</summary>
    public TransferError? Error { get; init; }

    /// <summary>The format version of the file.</summary>
    public int FormatVersion { get; init; }

    /// <summary>When the bundle was written; <see langword="null"/> when unreadable.</summary>
    public DateTimeOffset? CreatedUtc { get; init; }

    /// <summary>The application version that wrote it; <see langword="null"/> when not recorded.</summary>
    public string? ProductVersion { get; init; }

    /// <summary>What the bundle contains.</summary>
    public BundleContents Contents { get; init; }

    /// <summary>The number of drives in the bundle.</summary>
    public int DriveCount { get; init; }

    /// <summary>True when a password is needed to import it.</summary>
    public bool IsProtected { get; init; }
}

/// <summary>
/// Export and import of the configuration: all drives and the application settings, optionally with
/// credentials, as one file of this product's own format (<see cref="BundleFormat"/>). Implemented by the
/// engine; the user interface chooses the file, reads or writes its bytes, and shows the report.
/// </summary>
/// <remarks>
/// <para><b>Local only.</b> A bundle is written to a file the user picks. Nothing is sent anywhere, and no
/// account is involved.</para>
/// <para><b>Export.</b> All drives are written, each prepared by
/// <see cref="BundleRules.PrepareDriveForExport"/>, in list order; the settings when asked for, prepared by
/// <see cref="BundleRules.PrepareSettingsForExport"/>; secrets only when asked for, and then only into a
/// protected bundle. Exporting changes nothing.</para>
/// <para><b>Import.</b> The steps are those of <see cref="ImportStep"/>. The drives to add are decided by
/// <see cref="ImportPlanner.Plan"/>. Imported drives are stored disconnected. An option an imported drive
/// asks for that this machine cannot honour is kept as stored and reported in the drive's notes. Settings
/// are merged by <see cref="BundleRules.MergeImportedSettings"/> and applied through the settings service;
/// settings that are not valid here are left as they are and noted. Credentials are stored under the ids
/// the import assigned. An import is not transactional across drives: a failure of one drive is reported
/// for that drive and the others are still imported.</para>
/// <para><b>Lock.</b> Both operations are refused while the application is locked
/// (<see cref="TransferErrorKind.AppLocked"/>).</para>
/// <para><b>Policy.</b> <see cref="ExportAsync"/> is refused with <see cref="TransferErrorKind.ForbiddenByPolicy"/>
/// when the administrator policy forbids export, and <see cref="ImportAsync"/> likewise when it forbids import.
/// <see cref="InspectAsync"/> and <see cref="PreviewAsync"/> stay allowed: they reveal nothing and change
/// nothing.</para>
/// <para><b>Threading and errors.</b> Thread-safe; one export or import runs at a time, a second call waits.
/// Outcomes are returned in the result, not thrown; members throw only
/// <see cref="ArgumentNullException"/>. Cancellation is reported as
/// <see cref="TransferErrorKind.Cancelled"/>; an import that was cancelled while storing drives reports the
/// drives already stored. Passwords and secrets are never logged.</para>
/// </remarks>
public interface IConfigurationExchange
{
    /// <summary>Writes the configuration into a bundle.</summary>
    /// <param name="options">What to include and how to protect it; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the export.</param>
    /// <returns>
    /// The bundle's bytes, or an error: <see cref="TransferErrorKind.InvalidPassword"/> (see
    /// <see cref="BundleRules.CheckPassword"/>), <see cref="TransferErrorKind.AppLocked"/>,
    /// <see cref="TransferErrorKind.ForbiddenByPolicy"/> when the administrator policy forbids export,
    /// <see cref="TransferErrorKind.StoreFailed"/>, <see cref="TransferErrorKind.Cancelled"/>,
    /// <see cref="TransferErrorKind.NotSupported"/>.
    /// </returns>
    ValueTask<ExportResult> ExportAsync(ExportOptions options, CancellationToken cancellationToken);

    /// <summary>Reads the header of a bundle: enough for the import dialog to show what the file is and whether it needs a password. Changes nothing and needs no password.</summary>
    /// <param name="content">The bytes of the file.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>
    /// The header facts, or an error: <see cref="TransferErrorKind.TooLarge"/>,
    /// <see cref="TransferErrorKind.NotABundle"/>, <see cref="TransferErrorKind.UnsupportedVersion"/>,
    /// <see cref="TransferErrorKind.Corrupted"/>.
    /// </returns>
    ValueTask<BundleInspection> InspectAsync(ReadOnlyMemory<byte> content, CancellationToken cancellationToken);

    /// <summary>Works out what an import would do, without changing anything.</summary>
    /// <param name="content">The bytes of the file.</param>
    /// <param name="options">Mode and password; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A report with <see cref="ImportReport.IsPreview"/> set; the same errors as <see cref="ImportAsync"/> except those of storing.</returns>
    ValueTask<ImportReport> PreviewAsync(ReadOnlyMemory<byte> content, ImportOptions options, CancellationToken cancellationToken);

    /// <summary>Imports a bundle.</summary>
    /// <param name="content">The bytes of the file.</param>
    /// <param name="options">Mode and password; must not be <see langword="null"/>.</param>
    /// <param name="progress">Receives each step as it starts and each drive as it is processed; may be <see langword="null"/>. Called on arbitrary threads.</param>
    /// <param name="cancellationToken">Cancels the import between steps and between drives; what was stored stays stored.</param>
    /// <returns>
    /// The report. Errors of the whole import: those of <see cref="InspectAsync"/>, and
    /// <see cref="TransferErrorKind.PasswordRequired"/>, <see cref="TransferErrorKind.WrongPassword"/>,
    /// <see cref="TransferErrorKind.AppLocked"/>, <see cref="TransferErrorKind.ForbiddenByPolicy"/> when the
    /// administrator policy forbids import, <see cref="TransferErrorKind.RemoveExistingFailed"/>,
    /// <see cref="TransferErrorKind.StoreFailed"/>, <see cref="TransferErrorKind.Cancelled"/>,
    /// <see cref="TransferErrorKind.NotSupported"/>.
    /// </returns>
    ValueTask<ImportReport> ImportAsync(
        ReadOnlyMemory<byte> content, ImportOptions options, IProgress<ImportProgress>? progress, CancellationToken cancellationToken);
}
