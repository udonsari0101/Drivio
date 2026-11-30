using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Core.Transfer;
using Drivio.Engine.Platform;
using Drivio.Engine.Settings;

namespace Drivio.Engine.Transfer;

/// <summary>The collaborators and tunables of <see cref="ConfigTransferService"/>.</summary>
public sealed record ConfigTransferOptions
{
    /// <summary>The clock (bundle time, suggested file name). Default <see cref="TimeProvider.System"/>.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>The iteration count of the key derivation of new bundles. Default <see cref="BundleFormat.DefaultKdfIterations"/>; clamped to the range readers accept.</summary>
    public int KdfIterations { get; init; } = BundleFormat.DefaultKdfIterations;

    /// <summary>The product version recorded in new bundles. Default <see cref="Settings.ProductVersion.Current"/>.</summary>
    public string ProductVersion { get; init; } = Settings.ProductVersion.Current;

    /// <summary>Where notices go (<see cref="EngineNoticeKind.ConfigurationImported"/>); <see langword="null"/> drops them.</summary>
    public IEngineNoticeSink? Notices { get; init; }

    /// <summary>The source of salts and nonces; tests replace it to obtain known answers. Default: the system's cryptographic generator.</summary>
    internal Func<int, byte[]> RandomBytes { get; init; } = RandomNumberGenerator.GetBytes;

    /// <summary>The source of ids for imported drives whose id is taken; tests replace it. Default <see cref="Guid.NewGuid"/>.</summary>
    internal Func<Guid> NewId { get; init; } = Guid.NewGuid;
}

/// <summary>
/// Export and import of the configuration (<see cref="IConfigTransferService"/> for files,
/// <see cref="IConfigurationExchange"/> for the bytes of a bundle): all drives and the application settings,
/// optionally with credentials in a password-protected bundle (<see cref="BundleFormat"/>); import by
/// merging and skipping duplicates or by replacing everything (<see cref="ImportPlanner"/>), with a report
/// of what was imported, skipped, failed or cannot be honoured on this machine.
/// </summary>
/// <remarks>
/// <para><b>Files.</b> Paths must be absolute and must not lie on a drive this product has mounted. An export
/// is written to a temporary file beside the target and renamed over it, so a failure leaves no partial file;
/// an import refuses files above <see cref="BundleFormat.MaxFileSizeBytes"/> before reading them. File
/// problems are reported with the file kinds of <see cref="TransferErrorKind"/>.</para>
/// <para><b>Import.</b> Drives are planned with <see cref="ImportPlanner.Plan"/>, stored disconnected through
/// <see cref="IConfigTransferHost.AddImportedDriveAsync"/> with their credentials stored first under the id
/// the import assigned; settings are merged by <see cref="BundleRules.MergeImportedSettings"/>, settings
/// that are not valid here are left as they are and noted, and the rest is applied through the settings
/// service; the lock settings and the PIN are never touched. A failure of one drive is reported for it and
/// the others continue.</para>
/// <para><b>Lock, threading, secrets.</b> Every member is refused while the application is locked. One
/// export or import runs at a time; a second call waits. Outcomes are returned, not thrown; cancellation is
/// reported as <see cref="TransferErrorKind.Cancelled"/>. Passwords and secrets are never logged.</para>
/// </remarks>
public sealed class ConfigTransferService : IConfigTransferService, IConfigurationExchange
{
    private readonly IConfigTransferHost _host;
    private readonly IEngineSettingsService _settings;
    private readonly ISecretStore _secrets;
    private readonly IAppLock _lock;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly int _iterations;
    private readonly string _productVersion;
    private readonly IEngineNoticeSink _notices;
    private readonly Func<int, byte[]> _random;
    private readonly Func<Guid> _newId;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Creates the service.</summary>
    /// <param name="host">The drive side (the engine's drive manager); must not be <see langword="null"/>.</param>
    /// <param name="settings">The settings service; must not be <see langword="null"/>.</param>
    /// <param name="secrets">The secret store; must not be <see langword="null"/>.</param>
    /// <param name="appLock">The application lock; must not be <see langword="null"/>.</param>
    /// <param name="loggerFactory">The logger factory; must not be <see langword="null"/>.</param>
    /// <param name="options">Collaborators and tunables; <see langword="null"/> for the defaults.</param>
    public ConfigTransferService(
        IConfigTransferHost host,
        IEngineSettingsService settings,
        ISecretStore secrets,
        IAppLock appLock,
        ILoggerFactory loggerFactory,
        ConfigTransferOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(appLock);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        options ??= new ConfigTransferOptions();

        _host = host;
        _settings = settings;
        _secrets = secrets;
        _lock = appLock;
        _logger = loggerFactory.CreateLogger<ConfigTransferService>();
        _time = options.TimeProvider ?? TimeProvider.System;
        _iterations = Math.Clamp(options.KdfIterations, BundleFormat.MinKdfIterations, BundleFormat.MaxKdfIterations);
        _productVersion = options.ProductVersion ?? Settings.ProductVersion.Current;
        _notices = options.Notices ?? NullEngineNoticeSink.Instance;
        _random = options.RandomBytes ?? RandomNumberGenerator.GetBytes;
        _newId = options.NewId ?? Guid.NewGuid;
    }

    // ------------------------------------------------------------------ files

    /// <inheritdoc />
    public async ValueTask<ExportFileResult> ExportToFileAsync(string filePath, ExportOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filePath);
        ArgumentNullException.ThrowIfNull(options);
        if (!_lock.IsAllowed(GuardedOperation.ExportConfiguration))
        {
            return new ExportFileResult { Error = TransferError.Create(TransferErrorKind.AppLocked, "The application is locked.") };
        }

        TransferError? pathError = await CheckPathAsync(filePath, reading: false, cancellationToken).ConfigureAwait(false);
        if (pathError is not null)
        {
            return new ExportFileResult { Error = pathError };
        }

        string target = Path.GetFullPath(filePath.Trim());
        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new ExportFileResult { Error = TransferError.Create(TransferErrorKind.Cancelled, "The export was cancelled.") };
        }

        try
        {
            ExportResult export = await ExportHoldingGateAsync(options, cancellationToken).ConfigureAwait(false);
            return export.Error is not null
                ? new ExportFileResult { Error = export.Error }
                : await WriteBundleFileAsync(target, export, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask<ExportFileResult> WriteBundleFileAsync(string target, ExportResult export, CancellationToken cancellationToken)
    {
        string temporary = Path.Combine(
            Path.GetDirectoryName(target) ?? string.Empty,
            "." + Path.GetFileName(target) + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp");
        try
        {
            var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough);
            await using (stream.ConfigureAwait(false))
            {
                await stream.WriteAsync(export.Content, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, target, overwrite: true);
        }
        catch (OperationCanceledException)
        {
            Stores.AtomicFile.TryDelete(temporary);
            return new ExportFileResult { Error = TransferError.Create(TransferErrorKind.Cancelled, "The export was cancelled.") };
        }
        catch (Exception exception) when (FileErrors.IsFileSystemException(exception) || exception is NotSupportedException)
        {
            Stores.AtomicFile.TryDelete(temporary);
            TransferError error = MapFileError(exception, reading: false);
            _logger.LogWarning("The configuration bundle could not be written ({Kind}).", error.Kind);
            return new ExportFileResult { Error = error };
        }

        _logger.LogInformation(
            "Exported {Count} drives to a configuration bundle (protected: {Protected}, contents: {Contents}).",
            export.DriveCount, export.IsProtected, export.Contents);
        return new ExportFileResult
        {
            FilePath = target,
            FileSizeBytes = export.Content.Length,
            Contents = export.Contents,
            DriveCount = export.DriveCount,
            IsProtected = export.IsProtected,
        };
    }

    /// <inheritdoc />
    public async ValueTask<BundleInspection> InspectFileAsync(string filePath, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filePath);
        if (!_lock.IsAllowed(GuardedOperation.ImportConfiguration))
        {
            return new BundleInspection { Error = TransferError.Create(TransferErrorKind.AppLocked, "The application is locked.") };
        }

        (byte[]? content, TransferError? error) = await ReadFileAsync(filePath, cancellationToken).ConfigureAwait(false);
        return error is not null ? new BundleInspection { Error = error } : await InspectAsync(content, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<ImportReport> PreviewImportAsync(string filePath, ImportOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filePath);
        ArgumentNullException.ThrowIfNull(options);
        if (!_lock.IsAllowed(GuardedOperation.ImportConfiguration))
        {
            return ImportReport.Failed(TransferError.Create(TransferErrorKind.AppLocked, "The application is locked."), options.Mode) with { IsPreview = true };
        }

        (byte[]? content, TransferError? error) = await ReadFileAsync(filePath, cancellationToken).ConfigureAwait(false);
        return error is not null
            ? ImportReport.Failed(error, options.Mode) with { IsPreview = true }
            : await PreviewAsync(content, options, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<ImportReport> ImportFromFileAsync(
        string filePath, ImportOptions options, IProgress<ImportProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filePath);
        ArgumentNullException.ThrowIfNull(options);
        if (!_lock.IsAllowed(GuardedOperation.ImportConfiguration))
        {
            return ImportReport.Failed(TransferError.Create(TransferErrorKind.AppLocked, "The application is locked."), options.Mode);
        }

        // The import reports its first step, reading, itself; the file is read before it.
        (byte[]? content, TransferError? error) = await ReadFileAsync(filePath, cancellationToken).ConfigureAwait(false);
        return error is not null
            ? ImportReport.Failed(error, options.Mode)
            : await ImportAsync(content, options, progress, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ bytes

    /// <inheritdoc />
    public async ValueTask<ExportResult> ExportAsync(ExportOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!_lock.IsAllowed(GuardedOperation.ExportConfiguration))
        {
            return new ExportResult { Error = TransferError.Create(TransferErrorKind.AppLocked, "The application is locked.") };
        }

        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new ExportResult { Error = TransferError.Create(TransferErrorKind.Cancelled, "The export was cancelled.") };
        }

        try
        {
            return await ExportHoldingGateAsync(options, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public ValueTask<BundleInspection> InspectAsync(ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_lock.IsAllowed(GuardedOperation.ImportConfiguration))
        {
            return ValueTask.FromResult(new BundleInspection { Error = TransferError.Create(TransferErrorKind.AppLocked, "The application is locked.") });
        }

        (ConfigurationBundle? bundle, TransferError? error) = BundleCodec.Read(content.Span);
        if (bundle is null)
        {
            return ValueTask.FromResult(new BundleInspection { Error = error });
        }

        return ValueTask.FromResult(new BundleInspection
        {
            Error = error,
            FormatVersion = bundle.FormatVersion,
            CreatedUtc = bundle.CreatedUtc,
            ProductVersion = bundle.ProductVersion,
            Contents = bundle.Contents,
            DriveCount = bundle.DriveCount,
            IsProtected = bundle.IsProtected,
        });
    }

    /// <inheritdoc />
    public async ValueTask<ImportReport> PreviewAsync(ReadOnlyMemory<byte> content, ImportOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ImportReport report = await RunImportAsync(content, options, progress: null, preview: true, cancellationToken).ConfigureAwait(false);
        return report with { IsPreview = true };
    }

    /// <inheritdoc />
    public ValueTask<ImportReport> ImportAsync(
        ReadOnlyMemory<byte> content, ImportOptions options, IProgress<ImportProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        return RunImportAsync(content, options, progress, preview: false, cancellationToken);
    }

    // ------------------------------------------------------------------ export

    /// <summary>Checks the password and builds the bundle. The gate is held by the caller.</summary>
    private async ValueTask<ExportResult> ExportHoldingGateAsync(ExportOptions options, CancellationToken cancellationToken)
    {
        if (_host.Capabilities?.Facts.Policy is { ForbidExport: true })
        {
            return new ExportResult { Error = TransferError.Create(TransferErrorKind.ForbiddenByPolicy, "The administrator policy forbids export.") };
        }

        PasswordProblem problem = BundleRules.CheckPassword(options.Password, options.IncludeSecrets);
        if (problem != PasswordProblem.None)
        {
            return new ExportResult
            {
                Error = TransferError.Create(TransferErrorKind.InvalidPassword, "The export password is missing or has the wrong length.", problem.ToString()),
            };
        }

        try
        {
            return await ExportCoreAsync(options, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new ExportResult { Error = TransferError.Create(TransferErrorKind.Cancelled, "The export was cancelled.") };
        }
    }

    private async ValueTask<ExportResult> ExportCoreAsync(ExportOptions options, CancellationToken cancellationToken)
    {
        IReadOnlyList<DriveDefinition> drives = await _host.GetDriveDefinitionsAsync(cancellationToken).ConfigureAwait(false);
        AppSettings? settings = options.IncludeSettings ? BundleRules.PrepareSettingsForExport(_settings.Current) : null;

        var driveSecrets = new List<BundleDriveSecrets>();
        IReadOnlyDictionary<string, string> applicationSecrets = new Dictionary<string, string>(StringComparer.Ordinal);
        if (options.IncludeSecrets)
        {
            try
            {
                foreach (DriveDefinition drive in drives)
                {
                    if (drive.Behavior.SignInOnEachConnection)
                    {
                        continue;
                    }

                    // The engine's own bookkeeping in the drive's scope (held server-side locks) is not a credential of the drive.
                    var values = _secrets.GetAll(SecretScope.ForDrive(drive.Id))
                        .Where(entry => !Runtime.SecretHeldLockStore.IsEngineKey(entry.Key)
                            && entry.Key != Runtime.CloudflareWebAccessSession.SecretKey)
                        .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
                    if (values.Count > 0)
                    {
                        driveSecrets.Add(new BundleDriveSecrets { DriveId = drive.Id, Values = values });
                    }
                }

                applicationSecrets = BundleRules.SelectExportableSecrets(_secrets.GetAll(SecretScope.Application));
            }
            catch (SecretStoreException exception)
            {
                _logger.LogError("The credentials could not be read for the export ({Kind}).", exception.Kind);
                return new ExportResult { Error = TransferError.Create(TransferErrorKind.StoreFailed, "The stored credentials could not be read.") };
            }
        }

        var payload = new BundlePayload
        {
            Drives = [.. drives.Select(BundleRules.PrepareDriveForExport)],
            Settings = settings,
            DriveSecrets = driveSecrets,
            ApplicationSecrets = applicationSecrets,
        };

        BundleContents contents = BundleContents.Drives
            | (settings is not null ? BundleContents.Settings : BundleContents.None)
            | (options.IncludeSecrets ? BundleContents.Secrets : BundleContents.None);
        DateTimeOffset now = _time.GetUtcNow();
        var header = new ConfigurationBundle
        {
            CreatedUtc = now,
            ProductVersion = _productVersion,
            Contents = contents,
            DriveCount = payload.Drives.Count,
        };

        ConfigurationBundle bundle;
        if (string.IsNullOrEmpty(options.Password))
        {
            bundle = header with { Payload = payload };
        }
        else
        {
            byte[] salt = _random(BundleFormat.SaltLengthBytes);
            byte[] nonce = _random(BundleFormat.NonceLengthBytes);
            string password = options.Password;
            cancellationToken.ThrowIfCancellationRequested();
            bundle = await Task.Run(() => BundleCodec.Protect(header, payload, password, _iterations, salt, nonce), cancellationToken).ConfigureAwait(false);
        }

        byte[] bytes = BundleCodec.Serialize(bundle);
        return new ExportResult
        {
            Content = bytes,
            SuggestedFileName = BundleFormat.SuggestFileName(now),
            Contents = contents,
            DriveCount = payload.Drives.Count,
            IsProtected = bundle.IsProtected,
        };
    }

    // ------------------------------------------------------------------ import

    private async ValueTask<ImportReport> RunImportAsync(
        ReadOnlyMemory<byte> content, ImportOptions options, IProgress<ImportProgress>? progress, bool preview, CancellationToken cancellationToken)
    {
        if (!_lock.IsAllowed(GuardedOperation.ImportConfiguration))
        {
            return ImportReport.Failed(TransferError.Create(TransferErrorKind.AppLocked, "The application is locked."), options.Mode);
        }

        // A real import is forbidden by policy; a preview (which changes nothing) stays allowed.
        if (!preview && _host.Capabilities?.Facts.Policy is { ForbidImport: true })
        {
            return ImportReport.Failed(TransferError.Create(TransferErrorKind.ForbiddenByPolicy, "The administrator policy forbids import."), options.Mode);
        }

        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return ImportReport.Failed(TransferError.Create(TransferErrorKind.Cancelled, "The import was cancelled."), options.Mode);
        }

        try
        {
            return await ImportCoreAsync(content, options, progress, preview, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return ImportReport.Failed(TransferError.Create(TransferErrorKind.Cancelled, "The import was cancelled."), options.Mode);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask<ImportReport> ImportCoreAsync(
        ReadOnlyMemory<byte> content, ImportOptions options, IProgress<ImportProgress>? progress, bool preview, CancellationToken cancellationToken)
    {
        ImportMode mode = options.Mode;
        Report(progress, new ImportProgress(ImportStep.Reading));
        (ConfigurationBundle? bundle, TransferError? readError) = BundleCodec.Read(content.Span);
        if (readError is not null || bundle is null)
        {
            return ImportReport.Failed(readError ?? TransferError.Create(TransferErrorKind.NotABundle), mode);
        }

        BundlePayload payload;
        if (bundle.IsProtected)
        {
            if (string.IsNullOrEmpty(options.Password))
            {
                return ImportReport.Failed(TransferError.Create(TransferErrorKind.PasswordRequired, "The bundle is protected."), mode);
            }

            Report(progress, new ImportProgress(ImportStep.Decrypting));
            string password = options.Password;
            try
            {
                payload = await Task.Run(() => BundleCodec.Unprotect(bundle, password), cancellationToken).ConfigureAwait(false);
            }
            catch (CryptographicException)
            {
                _logger.LogWarning("A protected configuration bundle could not be decrypted: wrong password or damaged file.");
                return ImportReport.Failed(TransferError.Create(TransferErrorKind.WrongPassword, "The bundle could not be decrypted."), mode);
            }
            catch (Exception exception) when (exception is JsonException or FormatException)
            {
                return ImportReport.Failed(TransferError.Create(TransferErrorKind.Corrupted, "The decrypted content of the bundle cannot be read."), mode);
            }
        }
        else
        {
            payload = bundle.Payload!;
        }

        cancellationToken.ThrowIfCancellationRequested();
        Report(progress, new ImportProgress(ImportStep.Planning));
        IReadOnlyList<DriveDefinition> existing = await _host.GetDriveDefinitionsAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<DriveLetterInfo>? letters = await _host.GetDriveLettersAsync(cancellationToken).ConfigureAwait(false);

        AppSettings current = _settings.Current;
        AppSettings? settingsToApply = null;
        var settingsNotes = new List<ImportNote>();
        if (options.ImportSettings && payload.Settings is { } importedSettings)
        {
            AppSettings merged = BundleRules.MergeImportedSettings(current, SettingsRepair.Normalize(importedSettings));
            settingsToApply = SettingsRepair.RevertInvalid(merged, current, out IReadOnlyList<string> notApplied) with { Revision = current.Revision };
            settingsNotes.AddRange(notApplied.Select(SettingNotAppliedNote));
        }

        ImportPlan plan = ImportPlanner.Plan(
            payload.Drives ?? [],
            mode,
            new ImportEnvironment
            {
                ExistingDrives = existing,
                Letters = letters,
                Capabilities = _host.Capabilities,
                Settings = settingsToApply ?? current,
            },
            _newId);

        bool withSecrets = options.ImportSecrets && (bundle.Contents & BundleContents.Secrets) != 0;
        var driveSecrets = new Dictionary<Guid, IReadOnlyDictionary<string, string>>();
        IReadOnlyDictionary<string, string> applicationSecrets = new Dictionary<string, string>(StringComparer.Ordinal);
        if (withSecrets)
        {
            foreach (BundleDriveSecrets entry in payload.DriveSecrets ?? [])
            {
                if (entry?.Values is { Count: > 0 })
                {
                    driveSecrets.TryAdd(entry.DriveId, entry.Values);
                }
            }

            applicationSecrets = BundleRules.SelectExportableSecrets(payload.ApplicationSecrets ?? new Dictionary<string, string>());
        }

        List<ImportDriveResult> planned = [.. plan.Drives.Select(drive => AddSignInNote(drive, driveSecrets))];
        bool anyDriveSecrets = planned.Any(drive => drive is { Outcome: ImportDriveOutcome.Imported, Definition: { } definition }
            && !definition.Behavior.SignInOnEachConnection
            && driveSecrets.ContainsKey(drive.SourceId));

        if (preview)
        {
            return new ImportReport
            {
                IsPreview = true,
                Mode = mode,
                Drives = planned,
                RemovedDriveCount = plan.DrivesToRemove.Count,
                SettingsImported = settingsToApply is not null,
                SecretsImported = anyDriveSecrets || applicationSecrets.Count > 0,
                SettingsNotes = settingsNotes,
            };
        }

        if (plan.DrivesToRemove.Count > 0)
        {
            int total = plan.DrivesToRemove.Count;
            Report(progress, new ImportProgress(ImportStep.RemovingExistingDrives, 0, total));
            var removalProgress = new InlineProgress<int>(done => Report(progress, new ImportProgress(ImportStep.RemovingExistingDrives, done, total)));
            ImportRemovalResult removal = await _host.RemoveDrivesAsync(plan.DrivesToRemove, removalProgress, cancellationToken).ConfigureAwait(false);
            if (!removal.Succeeded)
            {
                _logger.LogWarning("The replace-all import stopped: {Count} existing drives could not be removed.", removal.Failed.Count);
                return ImportReport.Failed(
                    TransferError.Create(TransferErrorKind.RemoveExistingFailed, "Not every existing drive could be removed.", removal.Failed.Count.ToString(CultureInfo.InvariantCulture)),
                    mode) with { RemovedDriveCount = removal.Removed.Count };
            }
        }

        bool settingsImported = false;
        if (settingsToApply is not null)
        {
            Report(progress, new ImportProgress(ImportStep.ImportingSettings));
            settingsImported = await ApplySettingsAsync(settingsToApply, settingsNotes, cancellationToken).ConfigureAwait(false);
        }

        bool secretsImported = false;
        if (applicationSecrets.Count > 0)
        {
            try
            {
                _secrets.SetMany(SecretScope.Application, applicationSecrets.ToDictionary(pair => pair.Key, pair => (string?)pair.Value, StringComparer.Ordinal));
                secretsImported = true;
            }
            catch (SecretStoreException exception)
            {
                _logger.LogError("The application's credentials of the bundle could not be stored ({Kind}).", exception.Kind);
            }
        }

        int toStore = planned.Count(drive => drive.Outcome == ImportDriveOutcome.Imported);
        Report(progress, new ImportProgress(ImportStep.ImportingDrives, 0, toStore));
        var results = new List<ImportDriveResult>(planned.Count);
        int stored = 0;
        bool cancelled = false;
        foreach (ImportDriveResult drive in planned)
        {
            if (drive.Outcome != ImportDriveOutcome.Imported || drive.Definition is null)
            {
                results.Add(drive);
                continue;
            }

            if (cancelled || cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
                results.Add(drive with
                {
                    Outcome = ImportDriveOutcome.Failed,
                    Error = EngineError.Create(EngineErrorKind.Cancelled, "The import was cancelled before the drive was stored.", drive.Definition.Id),
                });
                continue;
            }

            stored++;
            Report(progress, new ImportProgress(ImportStep.ImportingDrives, stored, toStore, drive.Definition.Name));
            (ImportDriveResult result, bool withDriveSecrets) = await StoreDriveAsync(drive, driveSecrets).ConfigureAwait(false);
            secretsImported |= withDriveSecrets;
            results.Add(result);
        }

        Report(progress, new ImportProgress(ImportStep.Completed));
        var report = new ImportReport
        {
            Error = cancelled ? TransferError.Create(TransferErrorKind.Cancelled, "The import was cancelled; the drives stored before stay stored.") : null,
            Mode = mode,
            Drives = results,
            RemovedDriveCount = plan.DrivesToRemove.Count,
            SettingsImported = settingsImported,
            SecretsImported = secretsImported,
            SettingsNotes = settingsNotes,
        };

        _logger.LogInformation(
            "Imported a configuration bundle: {Imported} drives imported, {Skipped} skipped, {Failed} failed; settings {Settings}.",
            report.ImportedCount, report.SkippedCount, report.FailedCount, settingsImported);
        _notices.Raise(EngineNoticeRequest.Create(
            EngineNoticeKind.ConfigurationImported,
            ("imported", report.ImportedCount.ToString(CultureInfo.InvariantCulture)),
            ("skipped", report.SkippedCount.ToString(CultureInfo.InvariantCulture)),
            ("failed", report.FailedCount.ToString(CultureInfo.InvariantCulture))));
        return report;
    }

    /// <summary>Applies the imported settings; a setting that is refused is left as it is here and noted.</summary>
    private async ValueTask<bool> ApplySettingsAsync(AppSettings settings, List<ImportNote> notes, CancellationToken cancellationToken)
    {
        AppSettings candidate = settings;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            AppSettings current = _settings.Current;
            SettingsUpdateResult result = await _settings.UpdateAsync(candidate with { Revision = current.Revision, Lock = current.Lock }, cancellationToken)
                .ConfigureAwait(false);
            switch (result.Outcome)
            {
                case SettingsUpdateOutcome.Applied or SettingsUpdateOutcome.Unchanged:
                    return true;
                case SettingsUpdateOutcome.Invalid:
                    foreach (SettingValidationError error in result.Validation.Errors)
                    {
                        candidate = SettingsRepair.Copy(candidate, current, error.Key);
                        if (!notes.Any(note => note.OptionKey == error.Key))
                        {
                            notes.Add(SettingNotAppliedNote(error.Key));
                        }
                    }

                    continue;
                case SettingsUpdateOutcome.RevisionConflict:
                    continue;
                default:
                    _logger.LogWarning("The settings of the bundle were not applied ({Outcome}).", result.Outcome);
                    notes.Add(SettingNotAppliedNote("settings"));
                    return false;
            }
        }

        notes.Add(SettingNotAppliedNote("settings"));
        return false;
    }

    /// <summary>Stores one planned drive: credentials first under its new id, then the definition.</summary>
    private async ValueTask<(ImportDriveResult Result, bool WithSecrets)> StoreDriveAsync(
        ImportDriveResult planned, IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, string>> driveSecrets)
    {
        DriveDefinition definition = planned.Definition!;
        var scope = SecretScope.ForDrive(definition.Id);
        bool memoryOnly = definition.Behavior.SignInOnEachConnection;
        bool withSecrets = false;
        try
        {
            _secrets.SetPersistence(scope, memoryOnly ? SecretPersistence.MemoryOnly : SecretPersistence.Persistent);
            if (!memoryOnly && driveSecrets.TryGetValue(planned.SourceId, out IReadOnlyDictionary<string, string>? values) && values.Count > 0)
            {
                Dictionary<string, string?> credentials = values
                    .Where(pair => !Runtime.SecretHeldLockStore.IsEngineKey(pair.Key)
                        && pair.Key != Runtime.CloudflareWebAccessSession.SecretKey)
                    .ToDictionary(pair => pair.Key, pair => (string?)pair.Value, StringComparer.Ordinal);
                if (credentials.Count > 0)
                {
                    _secrets.SetMany(scope, credentials);
                    withSecrets = true;
                }
            }
        }
        catch (SecretStoreException exception)
        {
            _logger.LogError("The credentials of an imported drive could not be stored ({Kind}).", exception.Kind);
            return (planned with
            {
                Outcome = ImportDriveOutcome.Failed,
                Error = EngineError.Create(EngineErrorKind.SecretStoreFailed, "The drive's credentials could not be stored.", definition.Id),
            }, false);
        }

        EngineError? error;
        try
        {
            error = await _host.AddImportedDriveAsync(definition, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogError(exception, "An imported drive could not be stored.");
            error = EngineError.FromException(exception, definition.Id);
        }

        if (error is null)
        {
            return (planned, withSecrets);
        }

        try
        {
            _secrets.DeleteScope(scope);
        }
        catch (SecretStoreException exception)
        {
            _logger.LogWarning("The credentials of a drive that could not be imported were not removed ({Kind}).", exception.Kind);
        }

        return (planned with { Outcome = ImportDriveOutcome.Failed, Error = error }, false);
    }

    private static ImportDriveResult AddSignInNote(ImportDriveResult drive, IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, string>> driveSecrets)
    {
        if (drive is not { Outcome: ImportDriveOutcome.Imported, Definition: { } definition } || driveSecrets.ContainsKey(drive.SourceId))
        {
            return drive;
        }

        // A drive that signs in on every connection asks anyway; a storage without sign-in needs nothing.
        if (definition.Behavior.SignInOnEachConnection
            || definition.FindDescriptor() is { Auth: ProviderAuthStyles.None or ProviderAuthStyles.Anonymous })
        {
            return drive;
        }

        return drive with
        {
            Notes =
            [
                .. drive.Notes,
                new ImportNote { Kind = ImportNoteKind.SignInRequired, MessageKey = TransferStringKeys.Notes.SignInRequired },
            ],
        };
    }

    private static ImportNote SettingNotAppliedNote(string key) => new()
    {
        Kind = ImportNoteKind.SettingNotApplied,
        MessageKey = TransferStringKeys.Notes.SettingNotApplied,
        Arguments = [key],
        OptionKey = key,
    };

    // ------------------------------------------------------------------ helpers

    private async ValueTask<(byte[] Content, TransferError? Error)> ReadFileAsync(string filePath, CancellationToken cancellationToken)
    {
        TransferError? pathError = await CheckPathAsync(filePath, reading: true, cancellationToken).ConfigureAwait(false);
        if (pathError is not null)
        {
            return ([], pathError);
        }

        string path = Path.GetFullPath(filePath.Trim());
        try
        {
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using (stream.ConfigureAwait(false))
            {
                if (stream.Length > BundleFormat.MaxFileSizeBytes)
                {
                    return ([], TransferError.Create(TransferErrorKind.TooLarge, "The file is larger than a configuration bundle can be."));
                }

                byte[] content = new byte[(int)stream.Length];
                await stream.ReadExactlyAsync(content, cancellationToken).ConfigureAwait(false);
                return (content, null);
            }
        }
        catch (OperationCanceledException)
        {
            return ([], TransferError.Create(TransferErrorKind.Cancelled, "The import was cancelled."));
        }
        catch (EndOfStreamException)
        {
            return ([], TransferError.Create(TransferErrorKind.FileUnreadable, "The file changed while it was read."));
        }
        catch (Exception exception) when (FileErrors.IsFileSystemException(exception) || exception is NotSupportedException)
        {
            TransferError error = MapFileError(exception, reading: true);
            _logger.LogWarning("The configuration bundle could not be read ({Kind}).", error.Kind);
            return ([], error);
        }
    }

    /// <summary>Checks the form of a path and that it does not lie on a drive of this product.</summary>
    private async ValueTask<TransferError?> CheckPathAsync(string filePath, bool reading, CancellationToken cancellationToken)
    {
        string? full = NormalizePath(filePath);
        if (full is null)
        {
            return TransferError.Create(TransferErrorKind.InvalidFilePath, "The path is not an absolute path of a file.");
        }

        IReadOnlyList<string> roots;
        try
        {
            roots = await _host.GetMountedRootsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return TransferError.Create(TransferErrorKind.Cancelled, reading ? "The import was cancelled." : "The export was cancelled.");
        }

        return IsBelowAnyRoot(full, roots)
            ? TransferError.Create(TransferErrorKind.FileOnMountedDrive, "The file lies on a drive of this product.")
            : null;
    }

    /// <summary>The full form of a path to a file, or <see langword="null"/> when it is not one. Pure.</summary>
    internal static string? NormalizePath(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        string trimmed = filePath.Trim();
        if (!Path.IsPathFullyQualified(trimmed)
            || trimmed.StartsWith(@"\\?\", StringComparison.Ordinal)
            || trimmed.StartsWith(@"\\.\", StringComparison.Ordinal)
            || trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0
            || trimmed.EndsWith('\\')
            || trimmed.EndsWith('/'))
        {
            return null;
        }

        try
        {
            string full = Path.GetFullPath(trimmed);
            string name = Path.GetFileName(full);
            return name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ? null : full;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>Tells whether a full path lies at or below one of the given roots, comparing ignoring case. Pure.</summary>
    internal static bool IsBelowAnyRoot(string fullPath, IReadOnlyList<string>? roots)
    {
        foreach (string? root in roots ?? [])
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            string normalized;
            try
            {
                string text = root.Trim();
                if (text.Length == 2 && text[1] == ':')
                {
                    text += "\\";
                }

                normalized = Path.GetFullPath(text);
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            string prefix = normalized.EndsWith('\\') ? normalized : normalized + "\\";
            if (fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                || string.Equals(fullPath.TrimEnd('\\'), normalized.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static TransferError MapFileError(Exception exception, bool reading)
    {
        if (exception is PathTooLongException)
        {
            return TransferError.Create(TransferErrorKind.InvalidFilePath, "The path is too long.");
        }

        if (FileErrors.IsNotFound(exception))
        {
            return reading
                ? TransferError.Create(TransferErrorKind.FileNotFound, "The file does not exist.")
                : TransferError.Create(TransferErrorKind.InvalidFilePath, "The folder of the file does not exist.");
        }

        if (FileErrors.IsAccessDenied(exception))
        {
            return TransferError.Create(TransferErrorKind.FileAccessDenied, "Access to the file was denied.");
        }

        if (FileErrors.IsInUse(exception))
        {
            return TransferError.Create(TransferErrorKind.FileInUse, "The file is in use by another program.");
        }

        if (FileErrors.IsDiskFull(exception))
        {
            return TransferError.Create(TransferErrorKind.DiskFull, "The disk is full.");
        }

        return TransferError.Create(TransferErrorKind.FileUnreadable, exception.GetType().Name + ": " + exception.Message);
    }

    private void Report(IProgress<ImportProgress>? progress, ImportProgress value)
    {
        if (progress is null)
        {
            return;
        }

        try
        {
            progress.Report(value);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "A progress handler of the import failed.");
        }
    }

    /// <summary>A progress sink that calls its action on the reporting thread.</summary>
    private sealed class InlineProgress<T>(Action<T> action) : IProgress<T>
    {
        public void Report(T value) => action(value);
    }
}
