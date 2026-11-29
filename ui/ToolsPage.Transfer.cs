using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Drivio.Core.Engine;
using Drivio.Core.Transfer;
using Drivio.Localization;

namespace Drivio.Desktop;

internal sealed partial class ToolsPage
{
    private Task ExportAsync() => _owner.RunPageOperationAsync(async token =>
    {
        if (_owner.Engine is not { } engine || engine.Lifetime.Status.Facts.Policy?.ForbidExport == true) return;
        ExportOptions? options = await AskExportAsync(token);
        if (options is null) return;
        string suggested = BundleFormat.SuggestFileName(DateTimeOffset.UtcNow);
        using IStorageFolder? start = await TryGetExportFolderAsync(engine);
        using IStorageFile? file = await _owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Text(UiStringKeys.Transfer.ExportSaveTitle),
            SuggestedFileName = suggested,
            SuggestedStartLocation = start,
            DefaultExtension = BundleFormat.FileExtension.TrimStart('.'),
            FileTypeChoices = [BundleFileType()],
            ShowOverwritePrompt = true,
        });
        if (file is null) return;
        if (!TryLocalPath(file, out string path)) return;
        ExportFileResult result = await engine.Transfer.ExportToFileAsync(path, options, token);
        if (result.Error is { } failure)
        {
            await ShowTransferErrorAsync(UiStringKeys.Transfer.ExportFailedTitle, failure, token);
            return;
        }
        string written = result.FilePath ?? path;
        var okay = Ui.Button("Dialog_Primary", Text(UiStringKeys.Common.Ok), "primary dialog");
        var open = Ui.Button("Dialog_Secondary", Text(UiStringKeys.Transfer.ExportShowInFolder), "dialog");
        okay.IsDefault = okay.IsCancel = true;
        Window dialog = BasicDialog.Create(_owner, Text(TransferStringKeys.Export.Title), StatusTone.Info,
            Ui.Text(_owner.Localizer.Format(TransferStringKeys.Export.Completed, result.DriveCount, Path.GetFileName(written))), okay, open);
        okay.Click += (_, _) => dialog.Close(false);
        open.Click += (_, _) => dialog.Close(true);
        if (await ShowOwnedDialogAsync<bool>(dialog, okay, token) && Path.GetDirectoryName(written) is string folder
            && !await _owner.Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(folder)))
            _owner.ShowOperationError(_owner.U("The folder could not be opened.", "폴더를 열지 못했습니다."));
    }, Text(TransferStringKeys.Export.Title));

    private async Task<ExportOptions?> AskExportAsync(CancellationToken token)
    {
        var settings = Check("Dialog_Export_Settings", Text(TransferStringKeys.Export.IncludeSettings), true);
        var secrets = Check("Dialog_Export_Secrets", Text(TransferStringKeys.Export.IncludeSecrets), false);
        var warning = Ui.Text(Text(TransferStringKeys.Export.IncludeSecretsWarning));
        AutomationProperties.SetAutomationId(warning, "Dialog_Export_SecretsWarning");
        Ui.SetTone(warning, StatusTone.Warning);
        warning.IsVisible = false;
        secrets.IsCheckedChanged += (_, _) => warning.IsVisible = secrets.IsChecked == true;
        var (password, passwordField) = PasswordField("Dialog_Export_Password", Text(TransferStringKeys.Export.Password));
        var (confirmation, confirmationField) = PasswordField("Dialog_Export_PasswordConfirm", Text(TransferStringKeys.Export.PasswordConfirm));
        var status = ErrorLine("Dialog_Export_Problem");
        var body = new StackPanel
        {
            Spacing = 8,
            Children = { Ui.Text(Text(TransferStringKeys.Export.Description)), settings, secrets, warning, passwordField, confirmationField, status },
        };
        var accept = Ui.Button("Dialog_Export_Ok", Text(UiStringKeys.Transfer.ExportAction), "primary dialog");
        var cancel = CancelButton("Dialog_Export_Cancel");
        accept.IsDefault = true;
        Window dialog = BasicDialog.Create(_owner, Text(TransferStringKeys.Export.Title), null, body, accept, cancel);
        AutomationProperties.SetAutomationId(dialog, "Dialog_Export");
        cancel.Click += (_, _) => dialog.Close();
        dialog.Closed += (_, _) => { password.Text = null; confirmation.Text = null; };
        accept.Click += (_, _) =>
        {
            string? secret = password.Text;
            bool includeSecrets = secrets.IsChecked == true;
            PasswordProblem problem = BundleRules.CheckPassword(secret, includeSecrets);
            string? error = problem switch
            {
                PasswordProblem.TooShort => _owner.Localizer.Format(TransferStringKeys.Export.PasswordTooShort, BundleFormat.MinPasswordLength),
                PasswordProblem.TooLong => _owner.Localizer.Format(TransferStringKeys.Export.PasswordTooLong, BundleFormat.MaxPasswordLength),
                PasswordProblem.Required => Text(TransferStringKeys.Export.PasswordRequired),
                _ when !string.Equals(secret ?? string.Empty, confirmation.Text ?? string.Empty, StringComparison.Ordinal) =>
                    Text(TransferStringKeys.Export.PasswordMismatch),
                _ => null,
            };
            if (error is not null) { ShowError(status, error); return; }
            dialog.Close(new ExportOptions { IncludeSettings = settings.IsChecked == true, IncludeSecrets = includeSecrets, Password = secret });
        };
        return await ShowOwnedDialogAsync<ExportOptions?>(dialog, settings, token);
    }

    private Task ImportAsync() => _owner.RunPageOperationAsync(async token =>
    {
        if (_owner.Engine is not { } engine || engine.Lifetime.Status.Facts.Policy?.ForbidImport == true) return;
        using IStorageFolder? start = await TryGetExportFolderAsync(engine);
        IReadOnlyList<IStorageFile> picked = await _owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Text(UiStringKeys.Transfer.ImportOpenTitle),
            AllowMultiple = false,
            SuggestedStartLocation = start,
            FileTypeFilter = [BundleFileType(), FilePickerFileTypes.All],
        });
        using IStorageFile? file = picked.FirstOrDefault();
        if (file is null || !TryLocalPath(file, out string path)) return;

        BundleInspection inspection = await engine.Transfer.InspectFileAsync(path, token);
        if (inspection.Error is { } unreadable)
        {
            await ShowTransferErrorAsync(UiStringKeys.Transfer.ImportFailedTitle, unreadable, token);
            return;
        }
        ImportOptions? options = await AskImportAsync(engine.Transfer, path, inspection, token);
        if (options is null) return;
        int existing = options.Mode == ImportMode.ReplaceAll ? (await engine.Drives.GetDrivesAsync(token)).Count : 0;
        if (options.Mode == ImportMode.ReplaceAll && existing > 0
            && !await BasicDialog.ConfirmAsync(_owner, Text(TransferStringKeys.Import.Title),
                _owner.Localizer.Format(TransferStringKeys.Import.ReplaceConfirmation, existing), Text(UiStringKeys.Transfer.ImportAction), token))
            return;

        bool importing = true;
        var progress = new Progress<ImportProgress>(step =>
        {
            if (importing && !token.IsCancellationRequested) _owner.ShowOperationProgress(DescribeStep(step));
        });
        ImportReport report;
        try
        {
            report = await engine.Transfer.ImportFromFileAsync(path, options, progress, token);
        }
        finally
        {
            importing = false;
        }
        // Even a cancelled or partial import may have updated drives; refresh after the operation immediately.
        await _owner.RefreshPageOperationStateAsync();
        if (report.Error is { } failure && report.Drives.Count == 0)
        {
            if (!token.IsCancellationRequested) await ShowTransferErrorAsync(UiStringKeys.Transfer.ImportFailedTitle, failure, token);
            else _owner.ShowOperationError(_owner.Localizer.Format(failure.MessageKey, failure.Arguments));
            return;
        }
        _owner.ShowStatus(_owner.Localizer.Format(TransferStringKeys.Import.Summary, report.ImportedCount, report.SkippedCount, report.FailedCount));
        if (!token.IsCancellationRequested)
            await ShowMessageAsync(Text(TransferStringKeys.Import.Title), ImportReportBody(report), token, dialogId: "Dialog_ImportReport");
    }, Text(TransferStringKeys.Import.Title));

    private async Task<ImportOptions?> AskImportAsync(IConfigTransferService service, string path, BundleInspection inspection, CancellationToken token)
    {
        var summary = Ui.Text(_owner.Localizer.Format(TransferStringKeys.Import.FileSummary, inspection.DriveCount,
            inspection.CreatedUtc?.ToLocalTime().ToString("g", _owner.Localizer.Culture) ?? string.Empty));
        AutomationProperties.SetAutomationId(summary, "Dialog_Import_Summary");
        var body = new StackPanel { Spacing = 8, Children = { summary } };
        var (password, passwordField) = PasswordField("Dialog_Import_Password", Text(TransferStringKeys.Import.Password));
        if (inspection.IsProtected)
        {
            body.Children.Add(Ui.Text(Text(UiStringKeys.Transfer.ImportProtected)));
            body.Children.Add(passwordField);
        }

        var merge = Radio("Dialog_Import_Merge", Text(TransferStringKeys.Import.ModeMerge), true);
        var replace = Radio("Dialog_Import_Replace", Text(TransferStringKeys.Import.ModeReplace), false);
        body.Children.Add(merge);
        body.Children.Add(replace);
        var settings = Check("Dialog_Import_Settings", Text(TransferStringKeys.Import.ImportSettings), true);
        var secrets = Check("Dialog_Import_Secrets", Text(TransferStringKeys.Import.ImportSecrets), true);
        if (inspection.Contents.HasFlag(BundleContents.Settings)) body.Children.Add(settings);
        if (inspection.Contents.HasFlag(BundleContents.Secrets)) body.Children.Add(secrets);

        var status = ErrorLine("Dialog_Import_Problem");
        var previewBody = new ContentControl();
        var preview = Ui.Button("Dialog_Import_Preview", Text(UiStringKeys.Transfer.ImportPreviewTitle), "link");
        body.Children.Add(preview);
        body.Children.Add(status);
        body.Children.Add(previewBody);
        var accept = Ui.Button("Dialog_Import_Ok", Text(UiStringKeys.Transfer.ImportAction), "primary dialog");
        var cancel = CancelButton("Dialog_Import_Cancel");
        preview.IsDefault = true;
        accept.IsEnabled = false;
        Window dialog = BasicDialog.Create(_owner, Text(TransferStringKeys.Import.Title), null, body, accept, cancel);
        AutomationProperties.SetAutomationId(dialog, "Dialog_Import");
        long revision = 0;
        ImportOptions? validated = null;
        string defaultProgress = _owner.U("Preparing preview…", "미리 보기를 준비하는 중…");
        cancel.Click += (_, _) => dialog.Close();
        dialog.Closed += (_, _) => { revision++; password.Text = null; };
        accept.Click += (_, _) => { if (validated is not null) dialog.Close(validated); };
        preview.Click += async (_, _) => await PreviewAsync();
        foreach (var option in new Avalonia.Controls.Primitives.ToggleButton[] { merge, replace, settings, secrets })
            option.IsCheckedChanged += (_, _) => Invalidate();
        password.TextChanged += (_, _) => Invalidate();
        return await ShowOwnedDialogAsync<ImportOptions?>(dialog, inspection.IsProtected ? password : merge, token);

        void Invalidate()
        {
            revision++;
            validated = null;
            accept.IsEnabled = false;
            accept.IsDefault = false;
            preview.IsDefault = true;
            previewBody.Content = null;
            ShowError(status, null);
        }

        async Task PreviewAsync()
        {
            if (!preview.IsEnabled) return;
            long version = revision;
            var options = new ImportOptions
            {
                Mode = replace.IsChecked == true ? ImportMode.ReplaceAll : ImportMode.MergeSkipDuplicates,
                Password = inspection.IsProtected ? password.Text : null,
                ImportSettings = inspection.Contents.HasFlag(BundleContents.Settings) && settings.IsChecked == true,
                ImportSecrets = inspection.Contents.HasFlag(BundleContents.Secrets) && secrets.IsChecked == true,
            };
            preview.IsEnabled = false;
            previewBody.Content = Ui.Text(defaultProgress, "secondary");
            ShowError(status, null);
            try
            {
                ImportReport report = await service.PreviewImportAsync(path, options, token);
                if (!dialog.IsVisible || version != revision || token.IsCancellationRequested) return;
                if (report.Error is { } failure)
                {
                    previewBody.Content = null;
                    ShowError(status, _owner.Localizer.Format(failure.MessageKey, failure.Arguments));
                    return;
                }
                validated = options;
                previewBody.Content = ImportReportBody(report);
                accept.IsEnabled = true;
                preview.IsDefault = false;
                accept.IsDefault = true;
                accept.Focus(NavigationMethod.Tab);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (!dialog.IsVisible || version != revision) return;
                previewBody.Content = null;
                ShowError(status, error is EngineException engineError ? _owner.Localizer.GetText(engineError.Error)
                    : _owner.U("The preview could not be prepared.", "미리 보기를 준비하지 못했습니다."));
            }
            finally
            {
                preview.IsEnabled = true;
            }
        }
    }

    private StackPanel ImportReportBody(ImportReport report)
    {
        var body = new StackPanel { Spacing = 5 };
        var summary = Ui.Text(_owner.Localizer.Format(TransferStringKeys.Import.Summary,
            report.ImportedCount, report.SkippedCount, report.FailedCount));
        if (!report.IsPreview) AutomationProperties.SetAutomationId(summary, "Dialog_ImportReport_Summary");
        body.Children.Add(summary);
        if (report.RemovedDriveCount > 0)
            body.Children.Add(Ui.Text(_owner.Localizer.Format(TransferStringKeys.Import.SummaryRemoved, report.RemovedDriveCount), "secondary"));
        if (report.SettingsImported)
            body.Children.Add(Ui.Text(Text(TransferStringKeys.Import.SummarySettings), "secondary"));
        foreach (ImportNote note in report.SettingsNotes)
            body.Children.Add(Ui.Text(DescribeNote(note), "secondary"));
        if (report.Error is { } failure)
        {
            var issue = Ui.Text(_owner.Localizer.Format(failure.MessageKey, failure.Arguments));
            Ui.SetTone(issue, StatusTone.Danger);
            body.Children.Add(issue);
        }
        if (report.Drives.Count == 0) return body;

        var drives = new StackPanel { Spacing = 6 };
        AutomationProperties.SetAutomationId(drives, "Dialog_ImportReport_Drives");
        foreach (ImportDriveResult drive in report.Drives)
        {
            drives.Children.Add(Ui.HLine());
            drives.Children.Add(Ui.Text(_owner.TF(UiStringKeys.Common.NameWithDetail, "{0} ({1})",
                drive.Name, Text(TransferStringKeys.OutcomeText(drive.Outcome)))));
            foreach (ImportNote note in drive.Notes) drives.Children.Add(Ui.Text(DescribeNote(note), "secondary"));
            foreach (var issue in drive.ValidationErrors)
                drives.Children.Add(Ui.Text(_owner.Localizer.Format(issue.MessageKey, issue.Arguments), "secondary"));
            if (drive.Error is { } error)
                drives.Children.Add(Ui.Text(_owner.Localizer.GetText(error), "secondary"));
        }
        body.Children.Add(drives);
        return body;
    }

    private string DescribeNote(ImportNote note)
    {
        if (note.Kind == ImportNoteKind.OptionNotHonoured)
        {
            string reason = note.Reason is { ReasonKey: { } key } cause ? _owner.Localizer.Format(key, cause.Argument ?? string.Empty) : string.Empty;
            return _owner.Localizer.Format(note.MessageKey, note.OptionKey ?? string.Empty, reason,
                note.FallbackKey is string fallback ? Text(fallback) : string.Empty).Trim();
        }
        if (note.Kind == ImportNoteKind.StorageUnavailable && note.Arguments.Count == 0 && note.Reason is { ReasonKey: { } reasonKey } storage)
            return _owner.Localizer.Format(note.MessageKey, _owner.Localizer.Format(reasonKey, storage.Argument ?? string.Empty));
        return _owner.Localizer.Format(note.MessageKey, note.Arguments);
    }

    private string DescribeStep(ImportProgress step)
    {
        string key = TransferStringKeys.StepText(step.Step);
        return step.Step switch
        {
            ImportStep.ImportingDrives => _owner.Localizer.Format(key, step.Current, step.Total, step.DriveName ?? string.Empty),
            ImportStep.RemovingExistingDrives => _owner.Localizer.Format(key, step.Current, step.Total),
            _ => Text(key),
        };
    }

    private async Task ShowTransferErrorAsync(string title, TransferError error, CancellationToken token)
    {
        string text = _owner.Localizer.Format(error.MessageKey, error.Arguments);
        _owner.ShowOperationError(text);
        await ShowMessageAsync(Text(title), Ui.Text(text), token, StatusTone.Danger);
    }

    private async Task ShowMessageAsync(string title, Control body, CancellationToken token, StatusTone tone = StatusTone.Info, string? dialogId = null)
    {
        var close = Ui.Button(dialogId is null ? "Dialog_Close" : dialogId + "_Ok", Text(UiStringKeys.Common.Close), "primary dialog");
        close.IsDefault = close.IsCancel = true;
        Window dialog = BasicDialog.Create(_owner, title, tone, body, close);
        if (dialogId is not null) AutomationProperties.SetAutomationId(dialog, dialogId);
        close.Click += (_, _) => dialog.Close();
        await ShowOwnedDialogAsync<object?>(dialog, close, token);
    }

    private async Task<T> ShowOwnedDialogAsync<T>(Window dialog, Control focus, CancellationToken token)
    {
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(token, _owner.LockToken);
        scope.Token.ThrowIfCancellationRequested();
        dialog.Opened += (_, _) => focus.Focus(NavigationMethod.Tab);
        using var registration = scope.Token.Register(() => Dispatcher.UIThread.Post(() => { if (dialog.IsVisible) dialog.Close(); }));
        return await dialog.ShowDialog<T>(_owner);
    }

    private async Task<IStorageFolder?> TryGetExportFolderAsync(IDrivioEngine engine)
    {
        if (engine.Lifetime.Info?.Paths?.DefaultExportDirectory is not { } path) return null;
        return await _owner.StorageProvider.TryGetFolderFromPathAsync(path);
    }

    private bool TryLocalPath(IStorageFile file, out string path)
    {
        path = file.TryGetLocalPath() ?? string.Empty;
        if (path.Length > 0) return true;
        _owner.ShowOperationError(_owner.U("Choose a file on the local file system.", "로컬 파일 시스템에서 파일을 선택하십시오."));
        return false;
    }

    private FilePickerFileType BundleFileType() =>
        new(Text(TransferStringKeys.Export.FileTypeName)) { Patterns = ["*" + BundleFormat.FileExtension] };

    private Button CancelButton(string id)
    {
        var button = Ui.Button(id, Text(UiStringKeys.Common.Cancel), "dialog");
        button.IsCancel = true;
        return button;
    }

    private static CheckBox Check(string id, string caption, bool chosen)
    {
        var box = new CheckBox { Content = caption, IsChecked = chosen };
        AutomationProperties.SetAutomationId(box, id);
        AutomationProperties.SetName(box, caption);
        return box;
    }

    private static RadioButton Radio(string id, string caption, bool chosen)
    {
        var radio = new RadioButton { Content = caption, IsChecked = chosen, GroupName = "ImportMode" };
        AutomationProperties.SetAutomationId(radio, id);
        AutomationProperties.SetName(radio, caption);
        return radio;
    }

    private static (TextBox Input, Control Row) PasswordField(string id, string caption)
    {
        var box = new TextBox { PasswordChar = '•', MaxLength = BundleFormat.MaxPasswordLength };
        AutomationProperties.SetAutomationId(box, id);
        AutomationProperties.SetName(box, caption);
        return (box, new StackPanel { Spacing = 4, Children = { Ui.Text(caption, "secondary"), box } });
    }

    private static TextBlock ErrorLine(string id)
    {
        var line = Ui.Text(string.Empty);
        line.IsVisible = false;
        Ui.SetTone(line, StatusTone.Danger);
        AutomationProperties.SetAutomationId(line, id);
        AutomationProperties.SetLiveSetting(line, AutomationLiveSetting.Polite);
        return line;
    }

    private static void ShowError(TextBlock line, string? text)
    {
        line.Text = text;
        line.IsVisible = text is not null;
    }

    private string Text(string key) => _owner.Localizer[key];
}
