using Drivio.Core.Providers;

namespace Drivio.Core.Transfer;

/// <summary>
/// Every string key the export and import contracts refer to: the dialogs, the steps of the progress
/// display, the outcomes and remarks of the import report, and the error messages.
/// </summary>
/// <remarks>
/// Keys follow the convention of <see cref="ProviderStringKeys"/>: dot-separated lower-case words of
/// letters and digits. <see cref="All"/> is the complete list.
/// </remarks>
public static class TransferStringKeys
{
    /// <summary>Every key introduced by the transfer contracts, distinct, in ordinal order.</summary>
    public static IReadOnlyList<string> All { get; } = BuildAll();

    /// <summary>The message key of an error kind.</summary>
    /// <param name="kind">The kind.</param>
    /// <returns>A key of <see cref="Errors"/>.</returns>
    public static string Error(TransferErrorKind kind) => kind switch
    {
        TransferErrorKind.NotABundle => Errors.NotABundle,
        TransferErrorKind.UnsupportedVersion => Errors.UnsupportedVersion,
        TransferErrorKind.Corrupted => Errors.Corrupted,
        TransferErrorKind.TooLarge => Errors.TooLarge,
        TransferErrorKind.PasswordRequired => Errors.PasswordRequired,
        TransferErrorKind.WrongPassword => Errors.WrongPassword,
        TransferErrorKind.InvalidPassword => Errors.InvalidPassword,
        TransferErrorKind.AppLocked => Errors.AppLocked,
        TransferErrorKind.RemoveExistingFailed => Errors.RemoveExistingFailed,
        TransferErrorKind.StoreFailed => Errors.StoreFailed,
        TransferErrorKind.Cancelled => Errors.Cancelled,
        TransferErrorKind.NotSupported => Errors.NotSupported,
        TransferErrorKind.ForbiddenByPolicy => Errors.ForbiddenByPolicy,
        TransferErrorKind.InvalidFilePath => Errors.InvalidFilePath,
        TransferErrorKind.FileNotFound => Errors.FileNotFound,
        TransferErrorKind.FileAccessDenied => Errors.FileAccessDenied,
        TransferErrorKind.FileInUse => Errors.FileInUse,
        TransferErrorKind.DiskFull => Errors.DiskFull,
        TransferErrorKind.FileOnMountedDrive => Errors.FileOnMountedDrive,
        TransferErrorKind.FileUnreadable => Errors.FileUnreadable,
        _ => Errors.Unknown,
    };

    /// <summary>The text key of an import step.</summary>
    /// <param name="step">The step.</param>
    /// <returns>A key of <see cref="Import"/>.</returns>
    public static string StepText(ImportStep step) => step switch
    {
        ImportStep.Decrypting => Import.StepDecrypting,
        ImportStep.Planning => Import.StepPlanning,
        ImportStep.RemovingExistingDrives => Import.StepRemovingExistingDrives,
        ImportStep.ImportingSettings => Import.StepImportingSettings,
        ImportStep.ImportingDrives => Import.StepImportingDrives,
        ImportStep.Completed => Import.StepCompleted,
        _ => Import.StepReading,
    };

    /// <summary>The text key of what happened to a drive.</summary>
    /// <param name="outcome">The outcome.</param>
    /// <returns>A key of <see cref="Import"/>.</returns>
    public static string OutcomeText(ImportDriveOutcome outcome) => outcome switch
    {
        ImportDriveOutcome.SkippedDuplicate => Import.OutcomeSkippedDuplicate,
        ImportDriveOutcome.SkippedNoFreeLetter => Import.OutcomeSkippedNoFreeLetter,
        ImportDriveOutcome.SkippedInvalid => Import.OutcomeSkippedInvalid,
        ImportDriveOutcome.Failed => Import.OutcomeFailed,
        _ => Import.OutcomeImported,
    };

    /// <summary>The message key of an export password problem.</summary>
    /// <param name="problem">The problem.</param>
    /// <returns>A key of <see cref="Export"/>, or <see langword="null"/> for <see cref="PasswordProblem.None"/>.</returns>
    public static string? PasswordProblemText(PasswordProblem problem) => problem switch
    {
        PasswordProblem.Required => Export.PasswordRequired,
        PasswordProblem.TooShort => Export.PasswordTooShort,
        PasswordProblem.TooLong => Export.PasswordTooLong,
        _ => null,
    };

    private static IReadOnlyList<string> BuildAll()
    {
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string key in Export.All.Concat(Import.All).Concat(Notes.All).Concat(Errors.All))
        {
            keys.Add(key);
        }

        return Array.AsReadOnly(keys.ToArray());
    }

    /// <summary>Texts of the export dialog.</summary>
    public static class Export
    {
        /// <summary>Dialog title.</summary>
        public const string Title = "transfer.export.title";

        /// <summary>Explanation: what the file contains and that the lock settings are left out.</summary>
        public const string Description = "transfer.export.description";

        /// <summary>Check box: include the application settings.</summary>
        public const string IncludeSettings = "transfer.export.include.settings";

        /// <summary>Check box: include credentials.</summary>
        public const string IncludeSecrets = "transfer.export.include.secrets";

        /// <summary>Warning shown with "include credentials": the file then opens every drive; keep the password safe.</summary>
        public const string IncludeSecretsWarning = "transfer.export.include.secrets.warning";

        /// <summary>Caption: password.</summary>
        public const string Password = "transfer.export.password";

        /// <summary>Caption: password, repeated.</summary>
        public const string PasswordConfirm = "transfer.export.password.confirm";

        /// <summary>Problem: a password is required when credentials are included.</summary>
        public const string PasswordRequired = "transfer.export.password.required";

        /// <summary>Problem: the password is too short. Argument: minimum length.</summary>
        public const string PasswordTooShort = "transfer.export.password.too.short";

        /// <summary>Problem: the password is too long. Argument: maximum length.</summary>
        public const string PasswordTooLong = "transfer.export.password.too.long";

        /// <summary>Problem: the two password entries differ.</summary>
        public const string PasswordMismatch = "transfer.export.password.mismatch";

        /// <summary>Name of the file type in the save and open dialogs.</summary>
        public const string FileTypeName = "transfer.file.type.name";

        /// <summary>Result: the configuration was exported. Arguments: number of drives, file name.</summary>
        public const string Completed = "transfer.export.completed";

        internal static IReadOnlyList<string> All { get; } =
        [
            Title, Description, IncludeSettings, IncludeSecrets, IncludeSecretsWarning, Password, PasswordConfirm,
            PasswordRequired, PasswordTooShort, PasswordTooLong, PasswordMismatch, FileTypeName, Completed,
        ];
    }

    /// <summary>Texts of the import dialog, its progress display and its report.</summary>
    public static class Import
    {
        /// <summary>Dialog title.</summary>
        public const string Title = "transfer.import.title";

        /// <summary>Line that describes the chosen file. Arguments: number of drives, creation date.</summary>
        public const string FileSummary = "transfer.import.file.summary";

        /// <summary>Caption: password of the file.</summary>
        public const string Password = "transfer.import.password";

        /// <summary>Choice: add to the existing drives and skip duplicates.</summary>
        public const string ModeMerge = "transfer.import.mode.merge";

        /// <summary>Choice: remove the existing drives first.</summary>
        public const string ModeReplace = "transfer.import.mode.replace";

        /// <summary>Confirmation before the existing drives are removed. Argument: number of existing drives.</summary>
        public const string ReplaceConfirmation = "transfer.import.replace.confirmation";

        /// <summary>Check box: import the application settings.</summary>
        public const string ImportSettings = "transfer.import.settings";

        /// <summary>Check box: import credentials.</summary>
        public const string ImportSecrets = "transfer.import.secrets";

        /// <summary>Step: reading the file.</summary>
        public const string StepReading = "transfer.import.step.reading";

        /// <summary>Step: decrypting.</summary>
        public const string StepDecrypting = "transfer.import.step.decrypting";

        /// <summary>Step: checking the drives.</summary>
        public const string StepPlanning = "transfer.import.step.planning";

        /// <summary>Step: removing the existing drives. Arguments: current, total.</summary>
        public const string StepRemovingExistingDrives = "transfer.import.step.removing.existing.drives";

        /// <summary>Step: importing the settings.</summary>
        public const string StepImportingSettings = "transfer.import.step.importing.settings";

        /// <summary>Step: importing the drives. Arguments: current, total, drive name.</summary>
        public const string StepImportingDrives = "transfer.import.step.importing.drives";

        /// <summary>Step: done.</summary>
        public const string StepCompleted = "transfer.import.step.completed";

        /// <summary>Report headline. Arguments: imported, skipped, failed.</summary>
        public const string Summary = "transfer.import.summary";

        /// <summary>Report line: existing drives removed. Argument: the number.</summary>
        public const string SummaryRemoved = "transfer.import.summary.removed";

        /// <summary>Report line: the settings were imported.</summary>
        public const string SummarySettings = "transfer.import.summary.settings";

        /// <summary>Report section: options that cannot be used on this computer.</summary>
        public const string SummaryUnhonoured = "transfer.import.summary.unhonoured";

        /// <summary>Outcome: imported.</summary>
        public const string OutcomeImported = "transfer.import.outcome.imported";

        /// <summary>Outcome: skipped, the drive already exists.</summary>
        public const string OutcomeSkippedDuplicate = "transfer.import.outcome.skipped.duplicate";

        /// <summary>Outcome: skipped, no free drive letter.</summary>
        public const string OutcomeSkippedNoFreeLetter = "transfer.import.outcome.skipped.no.free.letter";

        /// <summary>Outcome: skipped, the drive's data is not valid.</summary>
        public const string OutcomeSkippedInvalid = "transfer.import.outcome.skipped.invalid";

        /// <summary>Outcome: failed.</summary>
        public const string OutcomeFailed = "transfer.import.outcome.failed";

        internal static IReadOnlyList<string> All { get; } =
        [
            Title, FileSummary, Password, ModeMerge, ModeReplace, ReplaceConfirmation, ImportSettings, ImportSecrets,
            StepReading, StepDecrypting, StepPlanning, StepRemovingExistingDrives, StepImportingSettings,
            StepImportingDrives, StepCompleted, Summary, SummaryRemoved, SummarySettings, SummaryUnhonoured,
            OutcomeImported, OutcomeSkippedDuplicate, OutcomeSkippedNoFreeLetter, OutcomeSkippedInvalid, OutcomeFailed,
        ];
    }

    /// <summary>Texts of the remarks of an import report (<see cref="ImportNoteKind"/>).</summary>
    public static class Notes
    {
        /// <summary>The letter was taken; another was assigned. Arguments: letter in the file, letter assigned.</summary>
        public const string LetterReassigned = "transfer.import.note.letter.reassigned";

        /// <summary>The name was taken; a counter was appended. Arguments: name in the file, name assigned.</summary>
        public const string NameChanged = "transfer.import.note.name.changed";

        /// <summary>An option cannot be used on this computer. Arguments (supplied by the user interface): option caption, reason, what is used instead.</summary>
        public const string OptionNotHonoured = "transfer.import.note.option.not.honoured";

        /// <summary>This version cannot use the drive's storage type. Argument: the storage key.</summary>
        public const string StorageUnavailable = "transfer.import.note.storage.unavailable";

        /// <summary>The drive will ask for sign-in at its first connection.</summary>
        public const string SignInRequired = "transfer.import.note.sign.in.required";

        /// <summary>A setting of the file is not valid on this computer and was not applied. Argument: the setting.</summary>
        public const string SettingNotApplied = "transfer.import.note.setting.not.applied";

        internal static IReadOnlyList<string> All { get; } =
        [
            LetterReassigned, NameChanged, OptionNotHonoured, StorageUnavailable, SignInRequired, SettingNotApplied,
        ];
    }

    /// <summary>Messages of export and import failures (<see cref="TransferErrorKind"/>).</summary>
    public static class Errors
    {
        /// <summary>Unclassified failure.</summary>
        public const string Unknown = "error.transfer.unknown";

        /// <summary>The file is not a configuration file of this application.</summary>
        public const string NotABundle = "error.transfer.not.a.bundle";

        /// <summary>The file was written by a newer version. Arguments: version found, version supported.</summary>
        public const string UnsupportedVersion = "error.transfer.unsupported.version";

        /// <summary>The file is damaged.</summary>
        public const string Corrupted = "error.transfer.corrupted";

        /// <summary>The file is too large.</summary>
        public const string TooLarge = "error.transfer.too.large";

        /// <summary>The file is protected; enter its password.</summary>
        public const string PasswordRequired = "error.transfer.password.required";

        /// <summary>The password is wrong or the file is damaged.</summary>
        public const string WrongPassword = "error.transfer.wrong.password";

        /// <summary>The export password is missing or does not have the required length.</summary>
        public const string InvalidPassword = "error.transfer.invalid.password";

        /// <summary>The application is locked.</summary>
        public const string AppLocked = "error.transfer.app.locked";

        /// <summary>The existing drives could not all be removed; nothing was imported.</summary>
        public const string RemoveExistingFailed = "error.transfer.remove.existing.failed";

        /// <summary>The configuration could not be read or written.</summary>
        public const string StoreFailed = "error.transfer.store.failed";

        /// <summary>Cancelled.</summary>
        public const string Cancelled = "error.transfer.cancelled";

        /// <summary>Export and import are not available in this version.</summary>
        public const string NotSupported = "error.transfer.not.supported";

        /// <summary>The administrator of this computer does not allow export or import.</summary>
        public const string ForbiddenByPolicy = "error.transfer.forbidden.by.policy";

        /// <summary>The path of the configuration file is not usable.</summary>
        public const string InvalidFilePath = "error.transfer.file.invalid.path";

        /// <summary>The configuration file does not exist.</summary>
        public const string FileNotFound = "error.transfer.file.not.found";

        /// <summary>Access to the configuration file was denied.</summary>
        public const string FileAccessDenied = "error.transfer.file.access.denied";

        /// <summary>The configuration file is in use by another program.</summary>
        public const string FileInUse = "error.transfer.file.in.use";

        /// <summary>The disk is full; the configuration file was not written.</summary>
        public const string DiskFull = "error.transfer.file.disk.full";

        /// <summary>The configuration file lies on a drive of this application; choose a place on this computer.</summary>
        public const string FileOnMountedDrive = "error.transfer.file.on.mounted.drive";

        /// <summary>Reading or writing the configuration file failed.</summary>
        public const string FileUnreadable = "error.transfer.file.unreadable";

        internal static IReadOnlyList<string> All { get; } =
        [
            Unknown, NotABundle, UnsupportedVersion, Corrupted, TooLarge, PasswordRequired, WrongPassword,
            InvalidPassword, AppLocked, RemoveExistingFailed, StoreFailed, Cancelled, NotSupported, ForbiddenByPolicy,
            InvalidFilePath, FileNotFound, FileAccessDenied, FileInUse, DiskFull, FileOnMountedDrive, FileUnreadable,
        ];
    }
}
