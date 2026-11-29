using System.IO;
using Microsoft.Extensions.Logging;
using Drivio.App.Engine;
using Drivio.App.Hosting;
using Drivio.App.Settings;
using Drivio.App.Shell.Dialogs;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Transfer;
using Drivio.Localization;

namespace Drivio.App.Tools;

/// <summary>
/// Export and import of the configuration as the tools panel runs them. Export: the options dialog (settings,
/// sign-in data, password), the save dialog, the engine writes the file, the result with "show in folder".
/// Import: the open dialog, the file's header, the options dialog (password checked by a preview, merge or
/// replace, settings, sign-in data), a confirmation before existing drives are removed, a progress dialog with
/// the steps, and the report of imported, skipped and failed drives and of options that cannot be used here.
/// </summary>
internal sealed class ConfigurationTransferFlows
{
    private readonly IEngineSession _session;
    private readonly IDialogService _dialogs;
    private readonly IConfigurationDialogs _transferDialogs;
    private readonly ISystemLauncher _launcher;
    private readonly ILocalizer _localizer;
    private readonly AppEnvironment _environment;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;

    /// <summary>Creates the flows.</summary>
    /// <param name="session">The engine session.</param>
    /// <param name="dialogs">The shell's dialogs.</param>
    /// <param name="transferDialogs">The export and import dialogs.</param>
    /// <param name="launcher">Reveals the written file.</param>
    /// <param name="localizer">The texts.</param>
    /// <param name="environment">Paths of this process.</param>
    /// <param name="timeProvider">The clock (the proposed file name).</param>
    /// <param name="logger">Logging (never a password).</param>
    public ConfigurationTransferFlows(
        IEngineSession session,
        IDialogService dialogs,
        IConfigurationDialogs transferDialogs,
        ISystemLauncher launcher,
        ILocalizer localizer,
        AppEnvironment environment,
        TimeProvider timeProvider,
        ILogger<ConfigurationTransferFlows> logger)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(transferDialogs);
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _session = session;
        _dialogs = dialogs;
        _transferDialogs = transferDialogs;
        _launcher = launcher;
        _localizer = localizer;
        _environment = environment;
        _time = timeProvider;
        _logger = logger;
    }

    /// <summary>Runs the export.</summary>
    /// <returns>The engine's answer; <see langword="null"/> when the user cancelled or the engine could not be asked.</returns>
    public async Task<ExportFileResult?> ExportAsync()
    {
        if (_session.Engine is not { } engine)
        {
            return null;
        }

        ExportChoice? choice = await _transferDialogs.AskExportAsync().ConfigureAwait(true);
        if (choice is null)
        {
            return null;
        }

        string suggested = _environment.Paths.GetSuggestedExportFile(_time.GetUtcNow());
        string? path = _dialogs.PickSaveFile(new FileDialogRequest
        {
            Title = _localizer[UiStringKeys.Transfer.ExportSaveTitle],
            InitialDirectory = Path.GetDirectoryName(suggested),
            FileName = Path.GetFileName(suggested),
            Filters = [FileFilter()],
            DefaultExtension = BundleFormat.FileExtension.TrimStart('.'),
        });
        if (path is null)
        {
            return null;
        }

        try
        {
            ExportFileResult result = await engine.Transfer.ExportToFileAsync(path, choice.ToOptions(), CancellationToken.None).ConfigureAwait(true);
            _logger.LogInformation("Export: {Outcome} ({Drives} drives, contents {Contents}).", result.Error?.Kind.ToString() ?? "written", result.DriveCount, result.Contents);
            if (result.Error is { } error)
            {
                await _dialogs.ShowMessageAsync(new MessageRequest
                {
                    Title = _localizer[UiStringKeys.Transfer.ExportFailedTitle],
                    Message = _localizer.Format(error.MessageKey, error.Arguments),
                    Severity = DialogSeverity.Error,
                }).ConfigureAwait(true);
                return result;
            }

            string written = result.FilePath ?? path;
            DialogButton button = await _dialogs.ShowMessageAsync(new MessageRequest
            {
                Title = _localizer[TransferStringKeys.Export.Title],
                Message = _localizer.Format(TransferStringKeys.Export.Completed, result.DriveCount, Path.GetFileName(written)),
                Severity = DialogSeverity.Information,
                PrimaryText = _localizer[UiStringKeys.Common.Ok],
                SecondaryText = _localizer[UiStringKeys.Transfer.ExportShowInFolder],
            }).ConfigureAwait(true);
            if (button == DialogButton.Secondary)
            {
                _launcher.RevealFile(written);
            }

            return result;
        }
        catch (EngineException exception)
        {
            _session.ReportUnreachable(exception);
            return null;
        }
    }

    /// <summary>Runs the import.</summary>
    /// <returns>The report; <see langword="null"/> when the user cancelled before anything was imported or the engine could not be asked.</returns>
    public async Task<ImportReport?> ImportAsync()
    {
        if (_session.Engine is not { } engine)
        {
            return null;
        }

        string? path = _dialogs.PickOpenFile(new FileDialogRequest
        {
            Title = _localizer[UiStringKeys.Transfer.ImportOpenTitle],
            InitialDirectory = _environment.Paths.DefaultExportDirectory,
            Filters = [FileFilter(), new FileFilter(_localizer[UiStringKeys.Common.FilterAllFiles], ["*.*"])],
        });
        if (path is null)
        {
            return null;
        }

        try
        {
            BundleInspection inspection = await engine.Transfer.InspectFileAsync(path, CancellationToken.None).ConfigureAwait(true);
            if (inspection.Error is { } unreadable)
            {
                _logger.LogInformation("Import: the file cannot be used ({Kind}).", unreadable.Kind);
                await ShowImportFailureAsync(unreadable).ConfigureAwait(true);
                return null;
            }

            int existing = _session.Drives.Count;
            ImportChoice? choice = await _transferDialogs.AskImportAsync(new ImportDialogRequest
            {
                Inspection = inspection,
                ExistingDriveCount = existing,
                Check = async options =>
                {
                    try
                    {
                        ImportReport preview = await engine.Transfer.PreviewImportAsync(path, options, CancellationToken.None).ConfigureAwait(true);
                        return preview.Error is { } error ? (null, _localizer.Format(error.MessageKey, error.Arguments)) : (preview, null);
                    }
                    catch (EngineException exception)
                    {
                        _session.ReportUnreachable(exception);
                        return (null, _localizer[EngineStringKeys.Lifetime.Unavailable]);
                    }
                },
            }).ConfigureAwait(true);
            if (choice is null)
            {
                return null;
            }

            if (choice.Options.Mode == ImportMode.ReplaceAll && existing > 0)
            {
                bool confirmed = await _dialogs.ConfirmAsync(
                    _localizer[TransferStringKeys.Import.Title],
                    _localizer.Format(TransferStringKeys.Import.ReplaceConfirmation, existing),
                    _localizer[UiStringKeys.Transfer.ImportAction]).ConfigureAwait(true);
                if (!confirmed)
                {
                    return null;
                }
            }

            ImportReport report;
            IProgressHandle progress = await _dialogs.ShowProgressAsync(new ProgressRequest
            {
                Title = _localizer[TransferStringKeys.Import.Title],
                Message = _localizer[TransferStringKeys.Import.StepReading],
                Cancellable = true,
            }).ConfigureAwait(true);
            try
            {
                report = await engine.Transfer.ImportFromFileAsync(path, choice.Options, new ImmediateProgress(step => ShowStep(progress, step)), progress.Cancelled).ConfigureAwait(true);
            }
            finally
            {
                await progress.DisposeAsync().ConfigureAwait(true);
            }

            _logger.LogInformation(
                "Import: {Outcome}; {Imported} imported, {Skipped} skipped, {Failed} failed.",
                report.Error?.Kind.ToString() ?? "done", report.ImportedCount, report.SkippedCount, report.FailedCount);
            if (report.Error is { } failure && report.Drives.Count == 0)
            {
                await ShowImportFailureAsync(failure).ConfigureAwait(true);
                return report;
            }

            await _transferDialogs.ShowImportReportAsync(BuildReport(_localizer, report)).ConfigureAwait(true);
            return report;
        }
        catch (EngineException exception)
        {
            _session.ReportUnreachable(exception);
            return null;
        }
    }

    /// <summary>Composes the report dialog's texts. Pure apart from the localiser.</summary>
    /// <param name="localizer">The texts.</param>
    /// <param name="report">The engine's report.</param>
    /// <returns>The texts.</returns>
    public static ImportReportView BuildReport(ILocalizer localizer, ImportReport report)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(report);
        var details = new List<string>();
        if (report.RemovedDriveCount > 0)
        {
            details.Add(localizer.Format(TransferStringKeys.Import.SummaryRemoved, report.RemovedDriveCount));
        }

        if (report.SettingsImported)
        {
            details.Add(localizer[TransferStringKeys.Import.SummarySettings]);
        }

        details.AddRange(report.SettingsNotes.Select(note => DescribeNote(localizer, note)));
        if (report.Error is { } error)
        {
            details.Add(localizer.Format(error.MessageKey, error.Arguments));
        }

        var lines = report.Drives.Select(drive => new ImportReportLine(
            drive.Name,
            localizer[TransferStringKeys.OutcomeText(drive.Outcome)],
            string.Join(
                Environment.NewLine,
                drive.Notes.Where(note => note.Kind is not (ImportNoteKind.OptionNotHonoured or ImportNoteKind.StorageUnavailable)).Select(note => DescribeNote(localizer, note))
                    .Concat(drive.ValidationErrors.Select(problem => localizer.Format(problem.MessageKey, problem.Arguments)))
                    .Concat(drive.Error is { } failed ? [localizer.GetText(failed)] : [])),
            drive.Outcome != ImportDriveOutcome.Imported)).ToList();

        var unhonoured = report.UnhonouredOptions.Select(entry => localizer.Format(UiStringKeys.Common.NameWithDetail, entry.Drive.Name, DescribeNote(localizer, entry.Note))).ToList();
        return new ImportReportView(
            localizer[TransferStringKeys.Import.Title],
            localizer.Format(TransferStringKeys.Import.Summary, report.ImportedCount, report.SkippedCount, report.FailedCount),
            details,
            lines,
            unhonoured.Count > 0 ? localizer[TransferStringKeys.Import.SummaryUnhonoured] : string.Empty,
            unhonoured);
    }

    /// <summary>The text of one remark of an import.</summary>
    /// <param name="localizer">The texts.</param>
    /// <param name="note">The remark.</param>
    /// <returns>The text.</returns>
    public static string DescribeNote(ILocalizer localizer, ImportNote note)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(note);
        if (note.Kind == ImportNoteKind.OptionNotHonoured)
        {
            string reason = note.Reason is { ReasonKey: { } reasonKey } answer ? localizer.Format(reasonKey, answer.Argument ?? string.Empty) : string.Empty;
            string fallback = note.FallbackKey is { } fallbackKey ? localizer[fallbackKey] : string.Empty;
            return localizer.Format(note.MessageKey, note.OptionKey ?? string.Empty, reason, fallback).Trim();
        }

        if (note.Kind == ImportNoteKind.StorageUnavailable && note.Reason is { ReasonKey: { } key } storage && note.Arguments.Count == 0)
        {
            return localizer.Format(note.MessageKey, localizer.Format(key, storage.Argument ?? string.Empty));
        }

        return localizer.Format(note.MessageKey, note.Arguments);
    }

    /// <summary>The text of an import step.</summary>
    /// <param name="localizer">The texts.</param>
    /// <param name="step">The step.</param>
    /// <returns>The text with the counts and the drive's name.</returns>
    public static string DescribeStep(ILocalizer localizer, ImportProgress step)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        string key = TransferStringKeys.StepText(step.Step);
        return step.Step switch
        {
            ImportStep.ImportingDrives => localizer.Format(key, step.Current, step.Total, step.DriveName ?? string.Empty),
            ImportStep.RemovingExistingDrives => localizer.Format(key, step.Current, step.Total),
            _ => localizer[key],
        };
    }

    private void ShowStep(IProgressHandle progress, ImportProgress step)
    {
        progress.SetMessage(DescribeStep(_localizer, step));
        if (step.Total > 0)
        {
            progress.SetProgress((double)step.Current / step.Total);
        }
        else
        {
            progress.SetIndeterminate();
        }
    }

    private Task ShowImportFailureAsync(TransferError error) => _dialogs.ShowMessageAsync(new MessageRequest
    {
        Title = _localizer[UiStringKeys.Transfer.ImportFailedTitle],
        Message = _localizer.Format(error.MessageKey, error.Arguments),
        Severity = DialogSeverity.Error,
    });

    private FileFilter FileFilter() => new(_localizer[TransferStringKeys.Export.FileTypeName], ["*" + BundleFormat.FileExtension]);

    /// <summary>Reports progress on the caller's thread at once (the progress handle marshals itself).</summary>
    /// <param name="report">The callback.</param>
    private sealed class ImmediateProgress(Action<ImportProgress> report) : IProgress<ImportProgress>
    {
        public void Report(ImportProgress value) => report(value);
    }
}
