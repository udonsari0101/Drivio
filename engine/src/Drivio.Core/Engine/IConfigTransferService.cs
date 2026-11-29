using System.Text.Json.Serialization;
using Drivio.Core.Hosting;
using Drivio.Core.Transfer;

namespace Drivio.Core.Engine;

/// <summary>The answer to an export to a file.</summary>
public sealed record ExportFileResult
{
    /// <summary>
    /// Why nothing was written; <see langword="null"/> when the file was written. Either a failure of the
    /// export itself (see <see cref="IConfigurationExchange.ExportAsync"/>) or a problem with the target
    /// file: <see cref="TransferErrorKind.InvalidFilePath"/>, <see cref="TransferErrorKind.FileAccessDenied"/>,
    /// <see cref="TransferErrorKind.FileInUse"/>, <see cref="TransferErrorKind.DiskFull"/>,
    /// <see cref="TransferErrorKind.FileOnMountedDrive"/>, <see cref="TransferErrorKind.FileUnreadable"/>.
    /// </summary>
    public TransferError? Error { get; init; }

    /// <summary>The file that was written; <see langword="null"/> when the export failed.</summary>
    public string? FilePath { get; init; }

    /// <summary>The size of the written file in bytes.</summary>
    public long FileSizeBytes { get; init; }

    /// <summary>What the bundle contains.</summary>
    public BundleContents Contents { get; init; }

    /// <summary>The number of drives written.</summary>
    public int DriveCount { get; init; }

    /// <summary>True when the bundle is password-protected.</summary>
    public bool IsProtected { get; init; }

    /// <summary>True when the file was written.</summary>
    [JsonIgnore]
    public bool Succeeded => Error is null;
}

/// <summary>
/// Export and import of the configuration to and from a file: all drives and the application settings,
/// optionally with credentials, in the product's own bundle format (<see cref="BundleFormat"/>).
/// </summary>
/// <remarks>
/// <para><b>Division of work.</b> The user interface shows the file dialogs and passes the chosen path; the
/// engine reads or writes the file itself, as the Windows user it runs as. The rules of what a bundle
/// contains, how it is protected and how an import is planned are those of
/// <see cref="IConfigurationExchange"/>, which this service drives. Nothing is sent anywhere.</para>
/// <para><b>Paths.</b> Absolute, and not on a drive of this product. The export dialog starts in
/// <see cref="IAppPaths.DefaultExportDirectory"/> with the name of
/// <see cref="IAppPaths.GetSuggestedExportFile"/>; bundle files have the extension
/// <see cref="BundleFormat.FileExtension"/>. An export replaces an existing file; it is written to a
/// temporary file beside the target first, so that a failed export leaves no partial file.</para>
/// <para><b>Problems with the file.</b> A file that cannot be used is reported with the same error record
/// as every other failure of an export or import (<see cref="TransferError"/>), with one of the kinds
/// <see cref="TransferErrorKind.InvalidFilePath"/>, <see cref="TransferErrorKind.FileNotFound"/>,
/// <see cref="TransferErrorKind.FileAccessDenied"/>, <see cref="TransferErrorKind.FileInUse"/>,
/// <see cref="TransferErrorKind.DiskFull"/>, <see cref="TransferErrorKind.FileOnMountedDrive"/> or
/// <see cref="TransferErrorKind.FileUnreadable"/>.</para>
/// <para><b>Secrets.</b> Passwords in the option records travel to the engine only and are never stored or
/// logged. A bundle with credentials is always password-protected.</para>
/// <para><b>Lock, threading, errors.</b> Every member is refused while the application is locked
/// (<see cref="TransferErrorKind.AppLocked"/>). Thread-safe; one export or import runs at a time and a
/// second call waits. Outcomes are returned in the results; cancellation is reported as
/// <see cref="TransferErrorKind.Cancelled"/>. An import changes drives and settings through the ordinary
/// services, so the drive and settings events are raised for every client. See
/// <see cref="IDrivioEngine"/> for the exceptions common to all members.</para>
/// </remarks>
public interface IConfigTransferService
{
    /// <summary>Writes the configuration into a bundle file.</summary>
    /// <param name="filePath">The file to write; must not be <see langword="null"/>.</param>
    /// <param name="options">What to include and how to protect it; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the export; no file is left.</param>
    /// <returns>
    /// What was written, or why not: a <see cref="TransferError"/> of one of the file kinds named for the
    /// interface (all but <see cref="TransferErrorKind.FileNotFound"/>), or of the kinds
    /// <see cref="TransferErrorKind.InvalidPassword"/>, <see cref="TransferErrorKind.AppLocked"/>,
    /// <see cref="TransferErrorKind.StoreFailed"/>, <see cref="TransferErrorKind.Cancelled"/>,
    /// <see cref="TransferErrorKind.NotSupported"/>.
    /// </returns>
    ValueTask<ExportFileResult> ExportToFileAsync(string filePath, ExportOptions options, CancellationToken cancellationToken);

    /// <summary>Reads the header of a bundle file: what it is, what it contains, and whether it needs a password. Changes nothing and needs no password.</summary>
    /// <param name="filePath">The file to look at; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>
    /// The header facts. <see cref="BundleInspection.Error"/> tells when the file is not a usable bundle or
    /// could not be read at all: one of the file kinds named for the interface, or
    /// <see cref="TransferErrorKind.TooLarge"/>, <see cref="TransferErrorKind.NotABundle"/>,
    /// <see cref="TransferErrorKind.UnsupportedVersion"/>, <see cref="TransferErrorKind.Corrupted"/>,
    /// <see cref="TransferErrorKind.AppLocked"/>. The other members then keep their defaults.
    /// </returns>
    ValueTask<BundleInspection> InspectFileAsync(string filePath, CancellationToken cancellationToken);

    /// <summary>Works out what an import of a bundle file would do, without changing anything.</summary>
    /// <param name="filePath">The file; must not be <see langword="null"/>.</param>
    /// <param name="options">Mode and password; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A report with <see cref="ImportReport.IsPreview"/> set; the same errors as <see cref="ImportFromFileAsync"/> except those of storing.</returns>
    ValueTask<ImportReport> PreviewImportAsync(string filePath, ImportOptions options, CancellationToken cancellationToken);

    /// <summary>Imports a bundle file.</summary>
    /// <remarks>
    /// With <see cref="ImportMode.MergeSkipDuplicates"/> the imported drives are added to the existing ones
    /// and duplicates are skipped; with <see cref="ImportMode.ReplaceAll"/> every existing drive is
    /// disconnected and removed first, which cannot be undone. Imported drives arrive disconnected.
    /// </remarks>
    /// <param name="filePath">The file; must not be <see langword="null"/>.</param>
    /// <param name="options">Mode and password; must not be <see langword="null"/>.</param>
    /// <param name="progress">Receives each step as it starts and each drive as it is processed; may be <see langword="null"/>. Called on arbitrary threads.</param>
    /// <param name="cancellationToken">Cancels between steps and between drives; what was stored stays stored and is reported.</param>
    /// <returns>
    /// The report. <see cref="ImportReport.Error"/> tells when the import as a whole failed or the file
    /// could not be read: a <see cref="TransferError"/> of the kinds of <see cref="InspectFileAsync"/> and
    /// <see cref="TransferErrorKind.PasswordRequired"/>, <see cref="TransferErrorKind.WrongPassword"/>,
    /// <see cref="TransferErrorKind.RemoveExistingFailed"/>, <see cref="TransferErrorKind.StoreFailed"/>,
    /// <see cref="TransferErrorKind.Cancelled"/>, <see cref="TransferErrorKind.NotSupported"/>.
    /// </returns>
    ValueTask<ImportReport> ImportFromFileAsync(
        string filePath, ImportOptions options, IProgress<ImportProgress>? progress, CancellationToken cancellationToken);
}
