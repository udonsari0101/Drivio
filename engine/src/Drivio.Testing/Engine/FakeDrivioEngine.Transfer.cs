using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Core.Transfer;

namespace Drivio.Testing.Engine;

public sealed partial class FakeDrivioEngine
{
    /// <summary>Export to and import from bundle "files" kept in <see cref="Files"/>, in the product's bundle format.</summary>
    internal sealed class TransferService(FakeDrivioEngine engine) : IConfigTransferService
    {
        private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };
        private readonly SemaphoreSlim _serial = new(1, 1);

        public async ValueTask<ExportFileResult> ExportToFileAsync(string filePath, ExportOptions options, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(filePath);
            ArgumentNullException.ThrowIfNull(options);
            cancellationToken.ThrowIfCancellationRequested();
            await _serial.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (Refuse(GuardedOperation.ExportConfiguration, filePath) is { } refused)
                {
                    return new ExportFileResult { Error = refused };
                }

                if (BundleRules.CheckPassword(options.Password, options.IncludeSecrets) != PasswordProblem.None)
                {
                    return new ExportFileResult { Error = TransferError.Create(options.Password is null ? TransferErrorKind.PasswordRequired : TransferErrorKind.InvalidPassword) };
                }

                BundlePayload payload;
                lock (engine.Gate)
                {
                    IReadOnlyList<DriveEntry> drives = engine.OrderedEntries();
                    payload = new BundlePayload
                    {
                        Drives = [.. drives.Select(entry => BundleRules.PrepareDriveForExport(entry.Definition))],
                        Settings = options.IncludeSettings ? BundleRules.PrepareSettingsForExport(engine.SettingsImpl.Stored) : null,
                        DriveSecrets = options.IncludeSecrets
                            ? [.. drives.Select(entry => new BundleDriveSecrets { DriveId = entry.Definition.Id, Values = engine.Secrets.GetAll(SecretScope.ForDrive(entry.Definition.Id)) })]
                            : [],
                        ApplicationSecrets = options.IncludeSecrets
                            ? BundleRules.SelectExportableSecrets(engine.Secrets.GetAll(SecretScope.Application))
                            : new Dictionary<string, string>(),
                    };
                }

                BundleContents contents = BundleContents.Drives
                    | (options.IncludeSettings ? BundleContents.Settings : BundleContents.None)
                    | (options.IncludeSecrets ? BundleContents.Secrets : BundleContents.None);
                var bundle = new ConfigurationBundle
                {
                    CreatedUtc = engine.Now,
                    ProductVersion = ProductVersion,
                    Contents = contents,
                    DriveCount = payload.Drives.Count,
                };
                bundle = options.Password is { Length: > 0 } password ? Protect(bundle, payload, password) : bundle with { Payload = payload };
                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(bundle, Json);
                engine.Files[filePath] = bytes;
                return new ExportFileResult
                {
                    FilePath = filePath,
                    FileSizeBytes = bytes.LongLength,
                    Contents = contents,
                    DriveCount = payload.Drives.Count,
                    IsProtected = bundle.Protection is not null,
                };
            }
            finally
            {
                _serial.Release();
            }
        }

        public ValueTask<BundleInspection> InspectFileAsync(string filePath, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(filePath);
            cancellationToken.ThrowIfCancellationRequested();
            if (Refuse(GuardedOperation.ImportConfiguration, filePath) is { } refused)
            {
                return ValueTask.FromResult(new BundleInspection { Error = refused });
            }

            if (Read(filePath, out ConfigurationBundle? bundle) is { } error)
            {
                return ValueTask.FromResult(new BundleInspection { Error = error });
            }

            return ValueTask.FromResult(new BundleInspection
            {
                FormatVersion = bundle!.FormatVersion,
                CreatedUtc = bundle.CreatedUtc,
                ProductVersion = bundle.ProductVersion,
                Contents = bundle.Contents,
                DriveCount = bundle.DriveCount,
                IsProtected = bundle.Protection is not null,
            });
        }

        public ValueTask<ImportReport> PreviewImportAsync(string filePath, ImportOptions options, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(filePath);
            ArgumentNullException.ThrowIfNull(options);
            cancellationToken.ThrowIfCancellationRequested();
            if (Open(filePath, options, out BundlePayload? payload) is { } error)
            {
                return ValueTask.FromResult(ImportReport.Failed(error, options.Mode));
            }

            ImportPlan plan = Plan(payload!, options);
            return ValueTask.FromResult(new ImportReport
            {
                IsPreview = true,
                Mode = options.Mode,
                Drives = plan.Drives,
                RemovedDriveCount = plan.DrivesToRemove.Count,
                SettingsImported = options.ImportSettings && payload!.Settings is not null,
                SecretsImported = options.ImportSecrets && (payload!.DriveSecrets.Count > 0 || payload.ApplicationSecrets.Count > 0),
            });
        }

        public async ValueTask<ImportReport> ImportFromFileAsync(
            string filePath, ImportOptions options, IProgress<ImportProgress>? progress, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(filePath);
            ArgumentNullException.ThrowIfNull(options);
            cancellationToken.ThrowIfCancellationRequested();
            await _serial.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                progress?.Report(new ImportProgress(ImportStep.Reading));
                progress?.Report(new ImportProgress(ImportStep.Decrypting));
                if (Open(filePath, options, out BundlePayload? payload) is { } error)
                {
                    return ImportReport.Failed(error, options.Mode);
                }

                progress?.Report(new ImportProgress(ImportStep.Planning));
                ImportPlan plan = Plan(payload!, options);
                if (options.Mode == ImportMode.ReplaceAll)
                {
                    progress?.Report(new ImportProgress(ImportStep.RemovingExistingDrives, 0, plan.DrivesToRemove.Count));
                    DriveBatchResult removed = await engine.DriveManagerImpl.RemoveAllAsync(
                        new DriveRemoveOptions { DisconnectFirst = true, Force = true, DiscardPendingUploads = true }, cancellationToken).ConfigureAwait(false);
                    if (!removed.Succeeded)
                    {
                        return ImportReport.Failed(TransferError.Create(TransferErrorKind.RemoveExistingFailed, removed.Error?.Message), options.Mode);
                    }

                    lock (engine.Gate)
                    {
                        engine.RaiseDriveChange(DriveChangeKind.Reset, null, null);
                    }
                }

                bool settingsImported = false;
                if (options.ImportSettings && payload!.Settings is { } imported)
                {
                    progress?.Report(new ImportProgress(ImportStep.ImportingSettings));
                    AppSettings current = engine.SettingsImpl.Stored;
                    SettingsUpdateResult update = await engine.SettingsImpl.UpdateAsync(
                        BundleRules.MergeImportedSettings(current, imported) with { Revision = current.Revision }, cancellationToken).ConfigureAwait(false);
                    settingsImported = update.Succeeded;
                }

                if (options.ImportSecrets && payload!.ApplicationSecrets.Count > 0)
                {
                    engine.Secrets.SetMany(SecretScope.Application, payload.ApplicationSecrets.ToDictionary(pair => pair.Key, pair => (string?)pair.Value, StringComparer.Ordinal));
                }

                var results = new List<ImportDriveResult>();
                List<ImportDriveResult> accepted = [.. plan.Drives.Where(drive => drive.Outcome == ImportDriveOutcome.Imported)];
                int index = 0;
                foreach (ImportDriveResult drive in plan.Drives)
                {
                    if (drive.Outcome != ImportDriveOutcome.Imported || drive.Definition is null)
                    {
                        results.Add(drive);
                        continue;
                    }

                    progress?.Report(new ImportProgress(ImportStep.ImportingDrives, ++index, accepted.Count, drive.Name));
                    BundleDriveSecrets? secrets = options.ImportSecrets ? payload!.DriveSecrets.FirstOrDefault(entry => entry.DriveId == drive.SourceId) : null;
                    DriveOperationResult added = await engine.DriveManagerImpl.AddAsync(
                        drive.Definition,
                        secrets is null ? null : new DriveSecrets { Values = secrets.Values.ToDictionary(pair => pair.Key, pair => (string?)pair.Value, StringComparer.Ordinal) },
                        null,
                        cancellationToken).ConfigureAwait(false);
                    results.Add(added.Succeeded
                        ? drive with { Definition = added.Drive?.Definition ?? drive.Definition }
                        : drive with { Outcome = ImportDriveOutcome.Failed, Error = added.Error });
                }

                progress?.Report(new ImportProgress(ImportStep.Completed));
                engine.NotificationsImpl.Raise(EngineNoticeKind.ConfigurationImported, null);
                return new ImportReport
                {
                    Mode = options.Mode,
                    Drives = results,
                    RemovedDriveCount = plan.DrivesToRemove.Count,
                    SettingsImported = settingsImported,
                    SecretsImported = options.ImportSecrets,
                };
            }
            finally
            {
                _serial.Release();
            }
        }

        private ImportPlan Plan(BundlePayload payload, ImportOptions options)
        {
            lock (engine.Gate)
            {
                return ImportPlanner.Plan(payload.Drives, options.Mode, new ImportEnvironment
                {
                    ExistingDrives = [.. engine.OrderedEntries().Select(entry => entry.Definition)],
                    Settings = engine.SettingsImpl.Stored,
                });
            }
        }

        private TransferError? Refuse(GuardedOperation operation, string filePath)
        {
            if (engine.Guard(operation) is not null)
            {
                return TransferError.Create(TransferErrorKind.AppLocked);
            }

            if (!Path.IsPathFullyQualified(filePath))
            {
                return TransferError.Create(TransferErrorKind.InvalidFilePath);
            }

            lock (engine.Gate)
            {
                foreach (DriveEntry entry in engine.DriveEntries.Values)
                {
                    if (entry.Status.Mount is { } mount && filePath.StartsWith(mount.RootPath, StringComparison.OrdinalIgnoreCase))
                    {
                        return TransferError.Create(TransferErrorKind.FileOnMountedDrive);
                    }
                }
            }

            return null;
        }

        private TransferError? Read(string filePath, out ConfigurationBundle? bundle)
        {
            bundle = null;
            if (!engine.Files.TryGetValue(filePath, out byte[]? bytes))
            {
                return TransferError.Create(TransferErrorKind.FileNotFound);
            }

            if (bytes.Length > BundleFormat.MaxFileSizeBytes)
            {
                return TransferError.Create(TransferErrorKind.TooLarge);
            }

            try
            {
                bundle = JsonSerializer.Deserialize<ConfigurationBundle>(bytes, Json);
            }
            catch (JsonException exception)
            {
                return TransferError.Create(TransferErrorKind.NotABundle, exception.Message);
            }

            return BundleRules.ValidateHeader(bundle);
        }

        private TransferError? Open(string filePath, ImportOptions options, out BundlePayload? payload)
        {
            payload = null;
            if (Refuse(GuardedOperation.ImportConfiguration, filePath) is { } refused)
            {
                return refused;
            }

            if (Read(filePath, out ConfigurationBundle? bundle) is { } error)
            {
                return error;
            }

            if (bundle!.Protection is null)
            {
                payload = bundle.Payload ?? new BundlePayload();
                return null;
            }

            if (string.IsNullOrEmpty(options.Password))
            {
                return TransferError.Create(TransferErrorKind.PasswordRequired);
            }

            return Unprotect(bundle, options.Password, out payload);
        }

        private static ConfigurationBundle Protect(ConfigurationBundle bundle, BundlePayload payload, string password)
        {
            byte[] salt = RandomNumberGenerator.GetBytes(BundleFormat.SaltLengthBytes);
            byte[] nonce = RandomNumberGenerator.GetBytes(BundleFormat.NonceLengthBytes);
            var protection = new BundleProtection
            {
                Iterations = BundleFormat.MinKdfIterations,
                Salt = Convert.ToBase64String(salt),
                Nonce = Convert.ToBase64String(nonce),
            };
            ConfigurationBundle header = bundle with { Protection = protection, Payload = null };
            byte[] plain = JsonSerializer.SerializeToUtf8Bytes(payload, Json);
            byte[] cipher = new byte[plain.Length];
            byte[] tag = new byte[BundleFormat.TagLengthBytes];
            using (var aes = new AesGcm(DeriveKey(password, salt, protection.Iterations), BundleFormat.TagLengthBytes))
            {
                aes.Encrypt(nonce, plain, cipher, tag, Encoding.UTF8.GetBytes(BundleFormat.GetAssociatedData(header)));
            }

            return header with { ProtectedPayload = Convert.ToBase64String([.. cipher, .. tag]) };
        }

        private static TransferError? Unprotect(ConfigurationBundle bundle, string password, out BundlePayload? payload)
        {
            payload = null;
            try
            {
                BundleProtection protection = bundle.Protection!;
                byte[] all = Convert.FromBase64String(bundle.ProtectedPayload ?? string.Empty);
                if (all.Length < BundleFormat.TagLengthBytes)
                {
                    return TransferError.Create(TransferErrorKind.Corrupted);
                }

                byte[] cipher = all[..^BundleFormat.TagLengthBytes];
                byte[] tag = all[^BundleFormat.TagLengthBytes..];
                byte[] plain = new byte[cipher.Length];
                using var aes = new AesGcm(DeriveKey(password, Convert.FromBase64String(protection.Salt), protection.Iterations), BundleFormat.TagLengthBytes);
                aes.Decrypt(Convert.FromBase64String(protection.Nonce), cipher, tag, plain, Encoding.UTF8.GetBytes(BundleFormat.GetAssociatedData(bundle)));
                payload = JsonSerializer.Deserialize<BundlePayload>(plain, Json);
                return payload is null ? TransferError.Create(TransferErrorKind.Corrupted) : null;
            }
            catch (AuthenticationTagMismatchException)
            {
                return TransferError.Create(TransferErrorKind.WrongPassword);
            }
            catch (Exception exception) when (exception is FormatException or JsonException or CryptographicException)
            {
                return TransferError.Create(TransferErrorKind.Corrupted, exception.Message);
            }
        }

        private static byte[] DeriveKey(string password, byte[] salt, int iterations) =>
            Rfc2898DeriveBytes.Pbkdf2(
                Encoding.UTF8.GetBytes(password.Normalize(NormalizationForm.FormC)), salt, iterations, HashAlgorithmName.SHA256, BundleFormat.KeyLengthBytes);
    }
}
