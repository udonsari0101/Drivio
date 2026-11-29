using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Localization;

namespace Drivio.Desktop;

internal sealed partial class ActivityPage
{
    private enum Section { Transfers, PendingUploads, Notices, Programs }

    private readonly Dictionary<Section, (NavigationTab Tab, TextBlock Label, string Key)> _navigation = [];
    private readonly Table _transferTable = new("Monitor_Transfers", "Monitor_TransfersEmpty", "2*,1*,1.4*,1*,124");
    private readonly Table _uploadTable = new("Monitor_PendingUploads", "Monitor_UploadsEmpty", "2*,1*,1.25*,1*,1.25*");
    private readonly Table _openFileTable = new("Monitor_OpenFiles", null, "40,2*,2*,1*");
    private readonly Table _logTable = new("Monitor_Activity", null, "72,1.25*,1*,1.8*,1.2*,0.8*,0.8*,1.2*");
    private readonly Button _retryAll = Ui.Button("Monitor_RetryAll", string.Empty, "link");
    private readonly TextBlock _summary = Ui.Text(string.Empty, "secondary");
    private readonly CheckBox _monitorSwitch = new() { IsChecked = true };
    private readonly ComboBox _driveFilter = new() { MinWidth = 124, MaxWidth = 230 };
    private readonly ComboBox _programFilter = new() { MinWidth = 124, MaxWidth = 230 };
    private readonly Button _clearLog = Ui.Button("Monitor_Clear", string.Empty, "link");
    private readonly Button _saveLog = Ui.Button("Monitor_Log", string.Empty, "link");
    private readonly TextBlock _programHeading = Ui.Text(string.Empty, "heading");
    private readonly TextBlock _logHeading = Ui.Text(string.Empty, "heading");
    private readonly TextBlock _hint = Ui.Text(string.Empty, "secondary");
    private readonly TextBlock _droppedText = Ui.Text(string.Empty, "secondary");
    private readonly Border _openFileDivider = Ui.HLine();
    private readonly WrapPanel _uploadBar = new() { Margin = new Thickness(8, 4) };
    private Control _uploadPanel = null!;
    private Control _programPanel = null!;
    private IReadOnlyList<DriveSnapshot> _drives = [];
    private Section _section;
    private bool _updatingChoices;
    private bool _programDirty = true;
    private bool _idle = true;
    private string? _language;

    private void InitializeTables()
    {
        AddTab(Section.Transfers, "Monitor_Tab_Transfers", UiStringKeys.Uploads.TransfersTitle);
        AddTab(Section.PendingUploads, "Monitor_Tab_PendingUploads", "tools.pending.uploads");
        AddTab(Section.Notices, "Monitor_Tab_Notices", UiStringKeys.Monitor.TabNotices);
        AddTab(Section.Programs, "Monitor_Tab_Activity", UiStringKeys.Monitor.TabPrograms);

        AutomationProperties.SetAutomationId(_summary, "Monitor_UploadsSummary");
        _uploadBar.Children.Add(_retryAll);
        _uploadBar.Children.Add(_summary);
        _summary.Margin = new Thickness(8, 6);
        _uploadPanel = StackRows(("Auto", _uploadBar), ("*", _uploadTable.Root));
        _retryAll.Click += async (_, _) =>
        {
            if (_owner.Engine is not { } engine) return;
            await _owner.RunPageOperationAsync(async token =>
            {
                ActivityBatchResult result = await engine.Activity.RetryAllUploadsAsync(null, token);
                if (result.Error is { } failure) _owner.ShowOperationError(_owner.Localizer.GetText(failure));
                else _owner.ShowStatus(string.Format(_owner.Localizer.Culture,
                    _owner.U("Started {0}. Skipped {1}.", "{0}개를 시작했고 {1}개를 건너뛰었습니다."), result.Started, result.Skipped));
            }, Text(UiStringKeys.Uploads.RetryAll));
        };

        SetId(_monitorSwitch, "Monitor_Switch");
        SetId(_driveFilter, "Monitor_FilterDrive");
        SetId(_programFilter, "Monitor_FilterProcess");
        SetId(_hint, "Monitor_Hint");
        SetId(_droppedText, "Monitor_Dropped");
        _driveFilter.Margin = _programFilter.Margin = new Thickness(8, 0);
        var programBar = new WrapPanel
        {
            Margin = new Thickness(12, 6),
            Children = { _monitorSwitch, _driveFilter, _programFilter, _clearLog, _saveLog },
        };
        foreach (TextBlock heading in new[] { _programHeading, _logHeading })
        {
            heading.Margin = new Thickness(12, 8, 12, 6);
            AutomationProperties.SetHeadingLevel(heading, 2);
        }
        _hint.Margin = _droppedText.Margin = new Thickness(12, 6);
        _openFileTable.Root.MaxHeight = 160;
        _programPanel = StackRows(("Auto", programBar), ("Auto", Ui.HLine()), ("Auto", _programHeading),
            ("Auto", _openFileTable.Root), ("Auto", _openFileDivider), ("Auto", _logHeading), ("*", _logTable.Root),
            ("Auto", _hint), ("Auto", _droppedText));
        _driveFilter.SelectionChanged += (_, _) => RefreshFilters();
        _programFilter.SelectionChanged += (_, _) => RefreshFilters();
        _monitorSwitch.IsCheckedChanged += (_, _) => RefreshFilters();
        _clearLog.Click += (_, _) =>
        {
            _operations.Clear();
            _dropped = 0;
            RefreshFilters();
        };
        _saveLog.Click += async (_, _) => await SaveLogAsync();
        _snapshotTimer.Tick += RefreshOpenFiles;
        Select(Section.Transfers);
    }

    private void AddTab(Section section, string id, string key)
    {
        var label = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        var tab = new NavigationTab
        {
            Classes = { "tab", "subtab" },
            Content = new Panel { Children = { label, new Border { Classes = { "tab-line" } } } },
        };
        SetId(tab, id);
        tab.Click += (_, _) => Select(section);
        _tabs.Children.Add(tab);
        _navigation.Add(section, (tab, label, key));
    }

    private void Select(Section section)
    {
        _section = section;
        foreach (var (kind, (tab, _, _)) in _navigation) tab.IsCurrent = kind == section;
        _content.Content = section switch
        {
            Section.PendingUploads => _uploadPanel,
            Section.Notices => _noticeTable,
            Section.Programs => _programPanel,
            _ => _transferTable.Root,
        };
        UpdateLiveTables();
    }

    public void SelectForSmoke(string subpage) =>
        Select(Enum.Parse<Section>(subpage, ignoreCase: false));

    public void ShowPendingUploads() => Select(Section.PendingUploads);

    private void UpdateTables()
    {
        string culture = _owner.Localizer.Culture.Name;
        if (_language != culture)
        {
            _language = culture;
            foreach (var (tab, label, key) in _navigation.Values)
            {
                label.Text = Text(key);
                AutomationProperties.SetName(tab, label.Text);
            }
            _transferTable.SetLabels(Text(UiStringKeys.Uploads.TransfersTitle), Text(UiStringKeys.Uploads.TransfersEmpty),
                Text(UiStringKeys.Monitor.ColumnFile), Text(UiStringKeys.Monitor.ColumnDrive),
                Text(UiStringKeys.Monitor.ColumnTransferred), Text(UiStringKeys.Monitor.ColumnRate), string.Empty);
            _uploadTable.SetLabels(Text("tools.pending.uploads"), Text(UiStringKeys.Uploads.Empty),
                Text(UiStringKeys.Uploads.ColumnFile), Text(UiStringKeys.Uploads.ColumnDrive),
                Text(UiStringKeys.Uploads.ColumnState), Text(UiStringKeys.Uploads.ColumnSize), Text(UiStringKeys.Uploads.ColumnChanged));
            _programHeading.Text = Text(UiStringKeys.Monitor.OpenFiles);
            _logHeading.Text = Text(UiStringKeys.Monitor.TabActivity);
            _openFileTable.SetLabels(_programHeading.Text, string.Empty,
                Text(UiStringKeys.Monitor.ColumnIo), Text(UiStringKeys.Monitor.ColumnFile), Text(UiStringKeys.Monitor.ColumnProcess), Text(UiStringKeys.Monitor.ColumnDrive));
            _logTable.SetLabels(_logHeading.Text, string.Empty, LogColumns());
            Ui.SetButton(_retryAll, Text(UiStringKeys.Uploads.RetryAll));
            Ui.SetButton(_clearLog, Text(UiStringKeys.Monitor.Clear));
            Ui.SetButton(_saveLog, Text(UiStringKeys.Monitor.Log));
            Label(_monitorSwitch, Text(UiStringKeys.Monitor.Switch));
            AutomationProperties.SetName(_driveFilter, Text(UiStringKeys.Monitor.ColumnDrive));
            AutomationProperties.SetName(_programFilter, Text(UiStringKeys.Monitor.ColumnProcess));
            ForgetRenderedRows();
        }
        _content.IsEnabled = _idle;
        UpdateLiveTables();
    }

    private void ForgetRenderedRows()
    {
        _transferTable.ForgetRows();
        _uploadTable.ForgetRows();
        _openFileTable.ForgetRows();
        _logTable.ForgetRows();
        _programDirty = true;
    }

    private void UpdateLiveTables()
    {
        bool hasEngine = _owner.Engine is not null;
        switch (_section)
        {
            case Section.Transfers:
                _transferTable.UpdateRows(_transfers.Values, TransferRow);
                break;
            case Section.PendingUploads:
                _uploadTable.UpdateRows(_uploads.Values, UploadRow);
                _summary.Text = _uploads.Count == 0 ? string.Empty
                    : _owner.Localizer.Format(UiStringKeys.Uploads.Summary, _uploads.Count, Size(_uploads.Values.Sum(item => item.LocalSize)));
                _uploadBar.IsVisible = _uploads.Count > 0;
                _retryAll.IsEnabled = hasEngine;
                break;
            case Section.Programs:
                UpdatePrograms(hasEngine);
                break;
        }
    }

    private ListBoxItem TransferRow(TransferInfo item)
    {
        string direction = Text(item.Direction == TransferDirection.Upload ? UiStringKeys.Uploads.DirectionUpload : UiStringKeys.Uploads.DirectionDownload);
        string? state = item.State switch
        {
            TransferState.Queued or TransferState.Delayed => Text(UiStringKeys.Uploads.StateWaiting),
            TransferState.Retrying => Text(UiStringKeys.Uploads.StateRetrying),
            _ => null,
        };
        string status = state is null ? direction : _owner.TF(UiStringKeys.Common.NameWithDetail, "{0} ({1})", direction, state);
        string bytes = item.TotalBytes is long total ? _owner.Localizer.Format(UiStringKeys.Uploads.Progress, Size(item.TransferredBytes), Size(total)) : Size(item.TransferredBytes);
        var progressBar = new ProgressBar { Height = 3, IsIndeterminate = item.Progress is null, Value = (item.Progress ?? 0) * 100 };
        AutomationProperties.SetName(progressBar, bytes);
        var progress = new StackPanel { Spacing = 4, Children = { Ui.Text(bytes), progressBar } };
        var file = new StackPanel { Spacing = 2, Children = { Cell(item.RemoteName ?? FileName(item.Path), item.Path), Ui.Text(status, "secondary") } };
        string key = ActivityKey(item.DriveId, item.TransferId);
        string cancelText = Text(UiStringKeys.Uploads.TransfersCancel);
        var cancel = Action("Monitor_Transfer_" + key + "_Cancel", cancelText,
            () => RunActivityAsync(cancelText, (service, token) => service.CancelTransferAsync(item.DriveId, item.TransferId, token)));
        return _transferTable.Row("Monitor_Transfer_" + key, item.Path, file, Ui.Text(DriveName(item.DriveId)), progress,
            Ui.Text(item.BytesPerSecond > 0 ? _owner.Localizer.FormatSpeed(item.BytesPerSecond) : string.Empty), cancel);
    }

    private ListBoxItem UploadRow(PendingUpload item)
    {
        string state = Text(item.State switch
        {
            PendingUploadState.Editing => UiStringKeys.Uploads.StateEditing,
            PendingUploadState.Uploading => UiStringKeys.Uploads.StateUploading,
            PendingUploadState.Retrying => UiStringKeys.Uploads.StateRetrying,
            PendingUploadState.Failed => UiStringKeys.Uploads.StateFailed,
            PendingUploadState.Conflict => UiStringKeys.Uploads.StateConflict,
            _ => UiStringKeys.Uploads.StateWaiting,
        });
        string key = "Monitor_Upload_" + ActivityKey(item.DriveId, item.UploadId);
        var actions = new WrapPanel { Margin = new Thickness(8, 0, 8, 4) };
        if (item.State == PendingUploadState.Conflict)
        {
            AddRetry("KeepMine", Text(UiStringKeys.Uploads.ConflictKeepMine), UploadConflictPolicy.Overwrite);
            AddRetry("KeepBoth", Text(UiStringKeys.Uploads.ConflictKeepBoth), UploadConflictPolicy.KeepBoth);
        }
        else if (item.State is PendingUploadState.Failed or PendingUploadState.Queued or PendingUploadState.Delayed)
        {
            AddRetry("Retry", Text(UiStringKeys.Common.Retry), null);
        }
        actions.Children.Add(Action(key + "_Discard", item.State == PendingUploadState.Conflict
            ? Text(UiStringKeys.Uploads.ConflictKeepRemote) : Text(UiStringKeys.Uploads.DiscardConfirmTitle), () => DiscardAsync(item)));
        actions.Children.Add(Action(key + "_SaveCopy", Text(UiStringKeys.Uploads.SaveCopyTitle), () => SaveCopyAsync(item)));
        foreach (Control action in actions.Children) action.Margin = new Thickness(0, 0, 12, 0);
        var stateText = Ui.Text(state);
        if (item.NeedsAttention) Ui.SetTone(stateText, StatusTone.Warning);
        if (item.ErrorStatus is VfsStatus status)
            ToolTip.SetTip(stateText, _owner.Localizer.Format(UiStringKeys.Uploads.ErrorTooltip, Text(status.GetMessageKey())));
        string size = item.State == PendingUploadState.Uploading
            ? _owner.Localizer.Format(UiStringKeys.Uploads.Progress, Size(item.UploadedBytes), Size(item.LocalSize)) : Size(item.LocalSize);
        return _uploadTable.RowWithFooter(key, item.Path, actions,
            Cell(item.RemoteName, item.Path), Ui.Text(DriveName(item.DriveId)), stateText, Ui.Text(size),
            Ui.Text(item.LocalModifiedTime == default ? string.Empty : LocalTime(item.LocalModifiedTime)));

        void AddRetry(string suffix, string caption, UploadConflictPolicy? policy) =>
            actions.Children.Add(Action(key + "_" + suffix, caption,
                () => RunActivityAsync(caption, (service, token) => service.RetryUploadAsync(item.DriveId, item.UploadId, policy, token))));
    }

    private void RefreshFilters()
    {
        if (_updatingChoices) return;
        _programDirty = true;
        UpdateLiveTables();
    }

    private void UpdatePrograms(bool hasEngine)
    {
        var driveOptions = new[] { new Choice<Guid>(Guid.Empty, Text(UiStringKeys.Monitor.FilterAllDrives)) }
            .Concat(_drives.Select(drive => new Choice<Guid>(drive.Definition.Id, DriveName(drive.Definition.Id)))).ToArray();
        string[] names = _operations.Select(row => row.Entry.ProcessName)
            .Concat(_snapshots.SelectMany(snapshot => snapshot.Files.SelectMany(file => file.Processes.Select(process => process.ProcessName))))
            .OfType<string>().Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var programOptions = new[] { new Choice<string>(string.Empty, Text(UiStringKeys.Monitor.FilterAllPrograms)) }
            .Concat(names.Select(name => new Choice<string>(name, name))).ToArray();
        _updatingChoices = true;
        try
        {
            _programDirty |= ChangeChoices(_driveFilter, driveOptions);
            _programDirty |= ChangeChoices(_programFilter, programOptions);
        }
        finally
        {
            _updatingChoices = false;
        }
        _saveLog.IsEnabled = hasEngine && MatchingOperations().Any();
        _clearLog.IsEnabled = hasEngine && _operations.Count > 0;
        _monitorSwitch.IsEnabled = hasEngine;
        if (!_programDirty) return;
        _programDirty = false;
        var files = _snapshots.Where(snapshot => MatchesDrive(snapshot.DriveId))
            .SelectMany(snapshot => snapshot.Files.Where(file => Program is null || file.Processes.Any(process => MatchesProgram(process.ProcessName)))
                .Select(file => (snapshot.DriveId, File: file)));
        _openFileTable.UpdateRows(files, row =>
        {
            string key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(row.File.Path)))[..16];
            return _openFileTable.Row(null, row.File.Path,
                Ui.Text((row.File.IsReading ? "R" : string.Empty) + (row.File.IsWriting ? "W" : string.Empty)),
                FileLink("Monitor_OpenFile_" + row.DriveId.ToString("N") + "_" + key, row.DriveId, row.File.Path),
                Ui.Text(_owner.Localizer.JoinList(row.File.Processes.Select(process => FormatProcess(process.ProcessName, process.ProcessId)))),
                Ui.Text(DriveName(row.DriveId)));
        });
        _openFileTable.Root.IsVisible = _programHeading.IsVisible = _openFileDivider.IsVisible = _openFileTable.List.Items.Count > 0;
        _logTable.UpdateRows(MatchingOperations().Reverse(), LogRow);
        _hint.Text = _monitorSwitch.IsChecked != true ? Text(UiStringKeys.Monitor.Paused)
            : _logTable.List.Items.Count > 0 || _openFileTable.List.Items.Count > 0 ? string.Empty
            : Text(_snapshots.Any(snapshot => snapshot.MonitoringEnabled) ? UiStringKeys.Monitor.Empty : UiStringKeys.Monitor.Disabled);
        _hint.IsVisible = !string.IsNullOrEmpty(_hint.Text);
        _droppedText.Text = _dropped > 0 ? _owner.Localizer.Format(UiStringKeys.Monitor.Dropped, _dropped) : string.Empty;
        _droppedText.IsVisible = _dropped > 0;
    }

    private ListBoxItem LogRow((long Sequence, FileActivity Entry) row)
    {
        FileActivity entry = row.Entry;
        string id = "Monitor_Activity_" + row.Sequence.ToString(CultureInfo.InvariantCulture);
        string path = entry.TargetPath is string target ? entry.Path + " → " + target : entry.Path;
        var status = Ui.Text(Text(entry.Result == VfsStatus.Success ? UiStringKeys.Common.Ok : entry.Result.GetMessageKey()));
        if (entry.Result != VfsStatus.Success) Ui.SetTone(status, StatusTone.Danger);
        return _logTable.Row(id, path,
            Ui.Text(entry.Timestamp.ToLocalTime().ToString("HH:mm:ss", _owner.Localizer.Culture)),
            Ui.Text(FormatProcess(entry.ProcessName, entry.ProcessId)), Ui.Text(Text(UiStringKeys.Monitor.ForOperation(entry.Operation))),
            FileLink(id + "_Reveal", entry.DriveId, entry.TargetPath ?? entry.Path), Ui.Text(DriveName(entry.DriveId)),
            Ui.Text(entry.Bytes > 0 ? Size(entry.Bytes) : string.Empty), Ui.Text(Duration(entry.Duration)), status);
    }

    private Button FileLink(string id, Guid drive, string path)
    {
        var button = Action(id, FileName(path), () => RevealAsync(drive, path));
        ToolTip.SetTip(button, path);
        if (button.Content is TextBlock title) title.TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis;
        return button;
    }

    private string[] LogColumns() =>
    [
        Text(UiStringKeys.Monitor.ColumnTime), Text(UiStringKeys.Monitor.ColumnProcess), Text(UiStringKeys.Monitor.ColumnOperation),
        Text(UiStringKeys.Monitor.ColumnFile), Text(UiStringKeys.Monitor.ColumnDrive), Text(UiStringKeys.Monitor.ColumnSize),
        Text(UiStringKeys.Monitor.ColumnDuration), Text(UiStringKeys.Monitor.ColumnResult),
    ];

    private Task RevealAsync(Guid drive, string path) => _owner.RunPageOperationAsync(async token =>
    {
        if (_owner.Engine is not { } engine) return;
        EngineResult result = await engine.Drives.OpenInFileManagerAsync(drive, new OpenInFileManagerRequest { Path = path, Select = true }, token);
        if (result.Error is { } failure) _owner.ShowOperationError(_owner.Localizer.GetText(failure));
    }, _owner.OpenLabel());

    private (long Sequence, FileActivity Entry)[] MatchingOperations() =>
        _operations.Where(row => MatchesDrive(row.Entry.DriveId) && MatchesProgram(row.Entry.ProcessName)).ToArray();

    private bool MatchesDrive(Guid id) =>
        _driveFilter.SelectedItem is not Choice<Guid> { Value: var chosen } || chosen == Guid.Empty || chosen == id;

    private string? Program => _programFilter.SelectedItem is Choice<string> { Value: { Length: > 0 } name } ? name : null;

    private bool MatchesProgram(string? name) => Program is not string chosen || StringComparer.OrdinalIgnoreCase.Equals(chosen, name);

    private static bool ChangeChoices<T>(ComboBox filter, IReadOnlyList<Choice<T>> choices)
    {
        if (filter.ItemsSource is IReadOnlyList<Choice<T>> previous && choices.SequenceEqual(previous)) return false;
        object? selected = filter.SelectedItem is Choice<T> choice ? choice.Value : null;
        filter.ItemsSource = choices;
        filter.SelectedItem = choices.FirstOrDefault(item => Equals(item.Value, selected)) ?? choices[0];
        return true;
    }

    private async Task SaveLogAsync()
    {
        if (_owner.Engine is null) return;
        await _owner.RunPageOperationAsync(async token =>
        {
            using var file = await _owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = Text(UiStringKeys.Monitor.LogDialogTitle),
                SuggestedFileName = "drivio-monitor-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".txt",
                DefaultExtension = "txt",
                FileTypeChoices = [new FilePickerFileType(Text(UiStringKeys.Monitor.LogFilter)) { Patterns = ["*.txt"] }],
            });
            if (file?.TryGetLocalPath() is not string path) return;

            var log = new StringBuilder();
            log.AppendJoin('\t', LogColumns()).AppendLine();
            foreach (var (_, entry) in MatchingOperations())
                log.AppendJoin('\t', LocalTime(entry.Timestamp), FormatProcess(entry.ProcessName, entry.ProcessId),
                    Text(UiStringKeys.Monitor.ForOperation(entry.Operation)), entry.TargetPath is { } target ? entry.Path + " → " + target : entry.Path,
                    DriveName(entry.DriveId), entry.Bytes > 0 ? Size(entry.Bytes) : string.Empty, Duration(entry.Duration),
                    Text(entry.Result == VfsStatus.Success ? UiStringKeys.Common.Ok : entry.Result.GetMessageKey())).AppendLine();
            await File.WriteAllTextAsync(path, log.ToString(), new UTF8Encoding(true), token);
            _owner.ShowStatus(_owner.Localizer.Format(UiStringKeys.Monitor.LogSaved, path));
        }, Text(UiStringKeys.Monitor.Log));
    }

    private async Task DiscardAsync(PendingUpload item)
    {
        if (_owner.Engine is null) return;
        string title = Text(UiStringKeys.Uploads.DiscardConfirmTitle);
        if (!await BasicDialog.ConfirmAsync(_owner, title, _owner.Localizer.Format(UiStringKeys.Uploads.DiscardConfirmText, item.Path),
                title, _owner.LockToken)) return;
        await RunActivityAsync(title, (service, token) => service.DiscardUploadAsync(item.DriveId, item.UploadId, token));
    }

    private Task SaveCopyAsync(PendingUpload item) => _owner.RunPageOperationAsync(async token =>
    {
        if (_owner.Engine is not { } engine) return;
        using var file = await _owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Text(UiStringKeys.Uploads.SaveCopyTitle),
            SuggestedFileName = item.RemoteName,
        });
        if (file?.TryGetLocalPath() is not string path) return;
        if (ShowResult(await engine.Activity.SaveUploadCopyAsync(item.DriveId, item.UploadId, path, token)))
            _owner.ShowStatus(_owner.Localizer.Format(UiStringKeys.Uploads.SaveCopyDone, path));
    }, Text(UiStringKeys.Uploads.SaveCopyTitle));

    private Task RunActivityAsync(string label, Func<IActivityService, CancellationToken, ValueTask<ActivityActionResult>> action) =>
        _owner.RunPageOperationAsync(async token =>
        {
            if (_owner.Engine is { } engine) ShowResult(await action(engine.Activity, token));
        }, label);

    private bool ShowResult(ActivityActionResult result)
    {
        if (!result.Succeeded)
            _owner.ShowOperationError(result.Error is { } failure ? _owner.Localizer.GetText(failure) : Text(result.Status.GetMessageKey()));
        return result.Succeeded;
    }

    private Button Action(string id, string caption, Func<Task> action)
    {
        var button = Ui.Button(id, caption, "link");
        button.IsEnabled = _owner.Engine is not null;
        button.Click += async (_, _) =>
        {
            try { await action(); }
            catch (OperationCanceledException) { }
        };
        return button;
    }

    private string FormatProcess(string? name, int id) => name is null && id == 0 ? "Drivio"
        : _owner.Localizer.Format(UiStringKeys.Monitor.ProcessEntry, name ?? Text(UiStringKeys.Common.Unknown), id);
    private string LocalTime(DateTimeOffset time) => time.ToLocalTime().ToString("g", _owner.Localizer.Culture);
    private string Duration(TimeSpan time) => time.TotalMilliseconds < 1000
        ? ((long)time.TotalMilliseconds).ToString(_owner.Localizer.Culture) + " ms" : _owner.Localizer.FormatDuration(time);
    private string Size(long bytes) => _owner.Localizer.FormatSize(bytes);
    private string Text(string key) => _owner.Localizer[key];
    private static string FileName(string path) => VfsPath.GetName(path) is { Length: > 0 } name ? name : path;
    private static void SetId(Control control, string id) => AutomationProperties.SetAutomationId(control, id);
    private static void Label(ContentControl control, string caption)
    {
        control.Content = caption;
        AutomationProperties.SetName(control, caption);
    }

    private static TextBlock Cell(string text, string path)
    {
        var cell = Ui.Text(text, null, wrap: false);
        ToolTip.SetTip(cell, path);
        return cell;
    }

    private static Grid StackRows(params (string Height, Control Item)[] rows)
    {
        var grid = new Grid { RowDefinitions = RowDefinitions.Parse(string.Join(",", rows.Select(row => row.Height))) };
        for (int index = 0; index < rows.Length; index++)
        {
            Grid.SetRow(rows[index].Item, index);
            grid.Children.Add(rows[index].Item);
        }
        return grid;
    }

    private sealed class Table
    {
        private readonly string _columns;
        private readonly Grid _header;
        private readonly TextBlock _empty = Ui.Text(string.Empty, "secondary");
        private object? _rows;

        public Table(string id, string? emptyId, string columns)
        {
            _columns = columns;
            _header = new Grid { ColumnDefinitions = ColumnDefinitions.Parse(_columns), MinHeight = 28 };
            List = new ListBox { Classes = { "table" } };
            KeyboardNavigation.SetTabNavigation(List, KeyboardNavigationMode.Continue);
            _empty.Margin = new Thickness(12);
            _empty.VerticalAlignment = VerticalAlignment.Top;
            SetId(List, id);
            if (emptyId is not null) SetId(_empty, emptyId);
            Root = StackRows(("Auto", new Border { Classes = { "chrome" }, Child = _header }), ("Auto", Ui.HLine()),
                ("*", new Grid { Children = { List, _empty } }));
        }

        public Control Root { get; }
        public ListBox List { get; }

        public void SetLabels(string name, string empty, params string[] labels)
        {
            AutomationProperties.SetName(List, name);
            _empty.Text = empty;
            _header.Children.Clear();
            for (int index = 0; index < labels.Length; index++)
            {
                TextBlock header = Ui.Text(labels[index], "column");
                Grid.SetColumn(header, index);
                _header.Children.Add(header);
            }
        }

        public void ForgetRows()
        {
            _rows = null;
            List.Items.Clear();
        }

        public void UpdateRows<T>(IEnumerable<T> values, Func<T, ListBoxItem> build)
        {
            T[] rows = values.ToArray();
            if (_rows is T[] displayed && rows.SequenceEqual(displayed)) return;
            _rows = rows;
            // Keep unchanged rows (and their keyboard focus) in place when the next batch updates another row.
            for (int index = 0; index < rows.Length; index++)
            {
                if (index < List.Items.Count && List.Items[index] is ListBoxItem old && Equals(old.Tag, rows[index])) continue;
                ListBoxItem item = build(rows[index]);
                item.Tag = rows[index];
                if (index < List.Items.Count)
                {
                    var previous = (ListBoxItem)List.Items[index]!;
                    var focus = TopLevel.GetTopLevel(previous)?.FocusManager?.GetFocusedElement() as Control;
                    string? restore = focus is not null && (focus == previous || previous.IsVisualAncestorOf(focus))
                        ? AutomationProperties.GetAutomationId(focus) : null;
                    List.Items[index] = item;
                    if (restore is { Length: > 0 } && AutomationProperties.GetAutomationId(item) == AutomationProperties.GetAutomationId(previous))
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (!item.IsEffectivelyEnabled || TopLevel.GetTopLevel(item) is not { } top
                                || top.FocusManager?.GetFocusedElement() is Control now && now != List && now != focus) return;
                            Control? next = AutomationProperties.GetAutomationId(item) == restore ? item
                                : item.GetVisualDescendants().OfType<Control>().FirstOrDefault(control => AutomationProperties.GetAutomationId(control) == restore);
                            next?.Focus(NavigationMethod.Tab);
                        }, DispatcherPriority.Loaded);
                    }
                }
                else List.Items.Add(item);
            }
            while (List.Items.Count > rows.Length) List.Items.RemoveAt(List.Items.Count - 1);
            _empty.IsVisible = rows.Length == 0 && !string.IsNullOrEmpty(_empty.Text);
        }

        public ListBoxItem Row(string? id, string name, params Control[] cells) =>
            CreateRow(id, name, null, cells);

        public ListBoxItem RowWithFooter(string? id, string name, Control footer, params Control[] cells) =>
            CreateRow(id, name, footer, cells);

        private ListBoxItem CreateRow(string? id, string name, Control? footer, Control[] cells)
        {
            var grid = new Grid { ColumnDefinitions = ColumnDefinitions.Parse(_columns), MinHeight = 32 };
            for (int index = 0; index < cells.Length; index++)
            {
                Control cell = cells[index];
                cell.Margin = new Thickness(8, 5);
                cell.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(cell, index);
                grid.Children.Add(cell);
            }
            var row = new ListBoxItem
            {
                Content = footer is null ? grid : new StackPanel { Children = { grid, footer } },
            };
            if (id is not null) SetId(row, id);
            AutomationProperties.SetName(row, string.Join(" ", cells.OfType<TextBlock>().Select(text => text.Text).Prepend(name)));
            return row;
        }
    }
}
