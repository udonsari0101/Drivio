using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Drivio.App.Engine;
using Drivio.App.Settings;
using Drivio.App.Shell;
using Drivio.App.Shell.Dialogs;
using Drivio.App.Shell.Navigation;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Settings;
using Drivio.Localization;

namespace Drivio.App.Tools;

/// <summary>One finished operation of a program on a drive, as the monitor lists it.</summary>
internal sealed class ActivityRow
{
    /// <summary>Creates the row.</summary>
    /// <param name="activity">The operation.</param>
    /// <param name="driveText">The drive's name and letter.</param>
    /// <param name="localizer">The texts.</param>
    /// <param name="zone">The local time zone.</param>
    /// <param name="sequence">The row's number in the monitor's list, for its automation id.</param>
    public ActivityRow(FileActivity activity, string driveText, ILocalizer localizer, TimeZoneInfo zone, long sequence)
    {
        ArgumentNullException.ThrowIfNull(activity);
        ArgumentNullException.ThrowIfNull(localizer);
        Activity = activity;
        Sequence = sequence;
        DriveText = driveText;
        TimeText = TimeZoneInfo.ConvertTime(activity.Timestamp, zone).ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        ProcessText = activity.ProcessId == 0 && activity.ProcessName is null
            ? AppNameOfEngine
            : localizer.Format(UiStringKeys.Monitor.ProcessEntry, activity.ProcessName ?? localizer[UiStringKeys.Common.Unknown], activity.ProcessId);
        OperationText = localizer[UiStringKeys.Monitor.ForOperation(activity.Operation)];
        FileName = VfsPath.GetName(activity.Path) is { Length: > 0 } name ? name : activity.Path;
        PathText = activity.TargetPath is { } target ? activity.Path + " → " + target : activity.Path;
        SizeText = activity.Bytes > 0 ? localizer.FormatSize(activity.Bytes) : string.Empty;
        DurationText = activity.Duration.TotalMilliseconds < 1000
            ? ((long)activity.Duration.TotalMilliseconds).ToString(localizer.Culture) + " ms"
            : localizer.FormatDuration(activity.Duration);
        IsFailure = activity.Result != VfsStatus.Success;
        ResultText = IsFailure ? localizer[activity.Result.GetMessageKey()] : localizer[UiStringKeys.Common.Ok];
    }

    /// <summary>The name shown for operations the engine made itself (no program).</summary>
    public const string AppNameOfEngine = "Drivio";

    /// <summary>The operation.</summary>
    public FileActivity Activity { get; }

    /// <summary>The row's number in the monitor's list.</summary>
    public long Sequence { get; }

    /// <summary>When it finished (local time).</summary>
    public string TimeText { get; }

    /// <summary>The drive.</summary>
    public string DriveText { get; }

    /// <summary>The program: image name and process id.</summary>
    public string ProcessText { get; }

    /// <summary>What was done.</summary>
    public string OperationText { get; }

    /// <summary>The file's name.</summary>
    public string FileName { get; }

    /// <summary>The path inside the drive (and the new path of a rename).</summary>
    public string PathText { get; }

    /// <summary>The bytes read, written or transferred; empty for none.</summary>
    public string SizeText { get; }

    /// <summary>How long it took.</summary>
    public string DurationText { get; }

    /// <summary>The outcome.</summary>
    public string ResultText { get; }

    /// <summary>True when the operation failed.</summary>
    public bool IsFailure { get; }

    /// <summary>What a screen reader announces for the row (never the type name).</summary>
    /// <returns>Time, program, operation, file and result.</returns>
    public override string ToString() => string.Join(" ", TimeText, ProcessText, OperationText, FileName, ResultText);
}

/// <summary>One open file of a monitored drive with its read / write marks and programs.</summary>
/// <param name="DriveId">The drive.</param>
/// <param name="Path">The path inside the drive.</param>
/// <param name="FileName">The file's name.</param>
/// <param name="IoText">"R", "W" or "RW".</param>
/// <param name="ProcessesText">The programs, each with its process id.</param>
/// <param name="DriveText">The drive's name and letter.</param>
internal sealed record OpenFileRow(Guid DriveId, string Path, string FileName, string IoText, string ProcessesText, string DriveText)
{
    /// <summary>What a screen reader announces for the row (never the record's generated text).</summary>
    /// <returns>The file, its marks and its programs.</returns>
    public override string ToString() => FileName + " " + IoText + " " + ProcessesText;
}

/// <summary>One upload or download in progress.</summary>
internal sealed partial class TransferRow : ObservableObject
{
    /// <summary>Creates the row.</summary>
    /// <param name="transfer">The transfer.</param>
    public TransferRow(TransferInfo transfer)
    {
        ArgumentNullException.ThrowIfNull(transfer);
        DriveId = transfer.DriveId;
        TransferId = transfer.TransferId;
    }

    /// <summary>The drive.</summary>
    public Guid DriveId { get; }

    /// <summary>The transfer within the drive.</summary>
    public long TransferId { get; }

    /// <summary>Drive and transfer, for automation ids.</summary>
    public string AutomationKey => DriveId.ToString("N", CultureInfo.InvariantCulture) + "_" + TransferId.ToString(CultureInfo.InvariantCulture);

    /// <summary>The latest state.</summary>
    [ObservableProperty]
    public partial TransferInfo? Transfer { get; private set; }

    /// <summary>The file's name.</summary>
    [ObservableProperty]
    public partial string FileName { get; private set; } = string.Empty;

    /// <summary>The drive's name and letter.</summary>
    [ObservableProperty]
    public partial string DriveText { get; private set; } = string.Empty;

    /// <summary>Upload or download, and the state.</summary>
    [ObservableProperty]
    public partial string StateText { get; private set; } = string.Empty;

    /// <summary>"x of y".</summary>
    [ObservableProperty]
    public partial string ProgressText { get; private set; } = string.Empty;

    /// <summary>The speed.</summary>
    [ObservableProperty]
    public partial string SpeedText { get; private set; } = string.Empty;

    /// <summary>The fraction done in per cent; 0 when unknown.</summary>
    [ObservableProperty]
    public partial double Percent { get; private set; }

    /// <summary>True when the total is not known.</summary>
    [ObservableProperty]
    public partial bool IsIndeterminate { get; private set; }

    /// <summary>Takes a new state.</summary>
    /// <param name="transfer">The transfer.</param>
    /// <param name="driveText">The drive's name and letter.</param>
    /// <param name="localizer">The texts.</param>
    public void Update(TransferInfo transfer, string driveText, ILocalizer localizer)
    {
        Transfer = transfer;
        FileName = VfsPath.GetName(transfer.Path) is { Length: > 0 } name ? name : transfer.Path;
        DriveText = driveText;
        string direction = localizer[transfer.Direction == TransferDirection.Upload ? UiStringKeys.Uploads.DirectionUpload : UiStringKeys.Uploads.DirectionDownload];
        string? state = transfer.State switch
        {
            TransferState.Queued or TransferState.Delayed => localizer[UiStringKeys.Uploads.StateWaiting],
            TransferState.Retrying => localizer[UiStringKeys.Uploads.StateRetrying],
            TransferState.Failed => localizer[UiStringKeys.Uploads.StateFailed],
            _ => null,
        };
        StateText = state is null ? direction : localizer.Format(UiStringKeys.Common.NameWithDetail, direction, state);
        ProgressText = transfer.TotalBytes is { } total
            ? localizer.Format(UiStringKeys.Uploads.Progress, localizer.FormatSize(transfer.TransferredBytes), localizer.FormatSize(total))
            : localizer.FormatSize(transfer.TransferredBytes);
        SpeedText = transfer.BytesPerSecond > 0 ? localizer.FormatSpeed(transfer.BytesPerSecond) : string.Empty;
        IsIndeterminate = transfer.Progress is null;
        Percent = (transfer.Progress ?? 0) * 100;
    }

    /// <summary>What a screen reader announces for the row (never the type name).</summary>
    /// <returns>The file, the drive and the progress.</returns>
    public override string ToString() => string.Join(" ", FileName, DriveText, StateText, ProgressText);
}

/// <summary>One file with changes that are not uploaded yet.</summary>
internal sealed partial class PendingUploadRow : ObservableObject
{
    /// <summary>Creates the row.</summary>
    /// <param name="upload">The record.</param>
    public PendingUploadRow(PendingUpload upload)
    {
        ArgumentNullException.ThrowIfNull(upload);
        DriveId = upload.DriveId;
        UploadId = upload.UploadId;
    }

    /// <summary>The drive.</summary>
    public Guid DriveId { get; }

    /// <summary>The record within the drive.</summary>
    public long UploadId { get; }

    /// <summary>Drive and record, for automation ids.</summary>
    public string AutomationKey => DriveId.ToString("N", CultureInfo.InvariantCulture) + "_" + UploadId.ToString(CultureInfo.InvariantCulture);

    /// <summary>The latest state.</summary>
    [ObservableProperty]
    public partial PendingUpload? Upload { get; private set; }

    /// <summary>The file's name.</summary>
    [ObservableProperty]
    public partial string FileName { get; private set; } = string.Empty;

    /// <summary>The path inside the drive.</summary>
    [ObservableProperty]
    public partial string PathText { get; private set; } = string.Empty;

    /// <summary>The drive's name and letter.</summary>
    [ObservableProperty]
    public partial string DriveText { get; private set; } = string.Empty;

    /// <summary>The size (with the uploaded part while uploading).</summary>
    [ObservableProperty]
    public partial string SizeText { get; private set; } = string.Empty;

    /// <summary>The state.</summary>
    [ObservableProperty]
    public partial string StateText { get; private set; } = string.Empty;

    /// <summary>When the file was last changed.</summary>
    [ObservableProperty]
    public partial string ChangedText { get; private set; } = string.Empty;

    /// <summary>The last failure; empty for none.</summary>
    [ObservableProperty]
    public partial string ErrorText { get; private set; } = string.Empty;

    /// <summary>True for a failed or conflicting upload that waits for a decision.</summary>
    [ObservableProperty]
    public partial bool NeedsAttention { get; private set; }

    /// <summary>True for a conflict (the three decisions are offered).</summary>
    [ObservableProperty]
    public partial bool IsConflict { get; private set; }

    /// <summary>True when a new round of attempts can start (not while editing or uploading).</summary>
    [ObservableProperty]
    public partial bool CanRetry { get; private set; }

    /// <summary>Takes a new state.</summary>
    /// <param name="upload">The record.</param>
    /// <param name="driveText">The drive's name and letter.</param>
    /// <param name="localizer">The texts.</param>
    /// <param name="zone">The local time zone.</param>
    public void Update(PendingUpload upload, string driveText, ILocalizer localizer, TimeZoneInfo zone)
    {
        Upload = upload;
        FileName = upload.RemoteName.Length > 0 ? upload.RemoteName : VfsPath.GetName(upload.Path);
        PathText = upload.Path;
        DriveText = driveText;
        SizeText = upload.State == PendingUploadState.Uploading && upload.UploadedBytes > 0
            ? localizer.Format(UiStringKeys.Uploads.Progress, localizer.FormatSize(upload.UploadedBytes), localizer.FormatSize(upload.LocalSize))
            : localizer.FormatSize(upload.LocalSize);
        StateText = localizer[upload.State switch
        {
            PendingUploadState.Editing => UiStringKeys.Uploads.StateEditing,
            PendingUploadState.Uploading => UiStringKeys.Uploads.StateUploading,
            PendingUploadState.Retrying => UiStringKeys.Uploads.StateRetrying,
            PendingUploadState.Failed => UiStringKeys.Uploads.StateFailed,
            PendingUploadState.Conflict => UiStringKeys.Uploads.StateConflict,
            _ => UiStringKeys.Uploads.StateWaiting,
        }];
        ChangedText = upload.LocalModifiedTime == default ? string.Empty : TimeZoneInfo.ConvertTime(upload.LocalModifiedTime, zone).ToString("g", localizer.Culture);
        ErrorText = upload.ErrorStatus is { } status
            ? localizer.Format(UiStringKeys.Uploads.ErrorTooltip, localizer[status.GetMessageKey()])
            : string.Empty;
        NeedsAttention = upload.NeedsAttention;
        IsConflict = upload.State == PendingUploadState.Conflict;
        CanRetry = upload.State is PendingUploadState.Failed or PendingUploadState.Conflict or PendingUploadState.Queued or PendingUploadState.Delayed;
    }

    /// <summary>What a screen reader announces for the row (never the type name).</summary>
    /// <returns>The file, the drive and the state.</returns>
    public override string ToString() => string.Join(" ", FileName, DriveText, StateText);
}

/// <summary>One engine notice as the Notices tab lists it: time, severity mark, drive, text.</summary>
internal sealed class NoticeRow
{
    /// <summary>Creates the row.</summary>
    /// <param name="notice">The notice.</param>
    /// <param name="driveText">The drive's name and letter; empty for a notice about the application.</param>
    /// <param name="localizer">The texts.</param>
    /// <param name="zone">The local time zone.</param>
    public NoticeRow(EngineNotice notice, string driveText, ILocalizer localizer, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(notice);
        ArgumentNullException.ThrowIfNull(localizer);
        Notice = notice;
        DriveText = driveText;
        TimeText = TimeZoneInfo.ConvertTime(notice.TimestampUtc, zone).ToString("g", localizer.Culture);
        Text = localizer.GetText(notice);
        Tone = notice.Severity switch
        {
            NotificationSeverity.Error => StatusTone.Danger,
            NotificationSeverity.Warning => StatusTone.Warning,
            _ => StatusTone.None,
        };
        SeverityText = localizer[notice.Severity switch
        {
            NotificationSeverity.Error => UiStringKeys.Dialog.ErrorTitle,
            NotificationSeverity.Warning => UiStringKeys.Dialog.WarningTitle,
            _ => UiStringKeys.Dialog.InformationTitle,
        }];
    }

    /// <summary>The notice.</summary>
    public EngineNotice Notice { get; }

    /// <summary>The notice's position in the engine's stream, for its automation id.</summary>
    public long Sequence => Notice.Sequence;

    /// <summary>When it was raised (local time).</summary>
    public string TimeText { get; }

    /// <summary>The drive; empty for a notice about the application as a whole.</summary>
    public string DriveText { get; }

    /// <summary>What happened.</summary>
    public string Text { get; }

    /// <summary>The mark: a cross for an error, a triangle for a warning, none for information.</summary>
    public StatusTone Tone { get; }

    /// <summary>The severity in words, next to the mark ("Error", "Warning", "Information"): not told by the mark alone.</summary>
    public string SeverityText { get; }

    /// <summary>What a screen reader announces for the row: time, severity, drive and text.</summary>
    /// <returns>The row's texts.</returns>
    public override string ToString() => DriveText.Length > 0
        ? TimeText + " " + SeverityText + " " + DriveText + " " + Text
        : TimeText + " " + SeverityText + " " + Text;
}

/// <summary>
/// The Activity tab: the transfers in progress with progress and speed; the files with changes that are not
/// uploaded yet, with retry, discard, save a copy and the decisions of a conflict; the engine's recent notices;
/// and the programs' operations on the drives as they finish (time, drive, program, operation, file, size,
/// duration, result) with filters by drive and program, on / off, clear and a log file, and the open files of
/// monitored drives with their read / write marks. Live data comes from one activity subscription and the
/// session's notices while the page is open.
/// </summary>
internal sealed partial class MonitorViewModel : FlyoutPageBase, IActivityObserver
{
    /// <summary>The most operations the list keeps; the oldest go first.</summary>
    public const int MaxActivityRows = 1_000;

    /// <summary>How many recent notices the Notices tab reads when the page opens.</summary>
    public const int RecentNotices = 40;

    /// <summary>The most notices the Notices tab keeps while it is open; the oldest go first.</summary>
    public const int MaxNoticeRows = INotificationSource.HistoryLength;

    private readonly IEngineSession _session;
    private readonly ILocalizer _localizer;
    private readonly IDialogService _dialogs;
    private readonly ISystemLauncher _launcher;
    private readonly IUiDispatcher _ui;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly List<ActivityRow> _all = [];
    private readonly Dictionary<(Guid, long), TransferRow> _transfers = [];
    private readonly Dictionary<(Guid, long), PendingUploadRow> _uploads = [];
    private readonly HashSet<(long, DateTimeOffset)> _notices = [];
    private IAsyncDisposable? _subscription;
    private ITimer? _openFilesRefreshTimer;
    private int _refreshingOpenFiles;
    private long _openGeneration;
    private long _sequence;

    /// <summary>Creates the monitor.</summary>
    /// <param name="request">The request (the part to show first).</param>
    /// <param name="session">The engine session.</param>
    /// <param name="localizer">The texts.</param>
    /// <param name="dialogs">The shell's dialogs.</param>
    /// <param name="launcher">Reveals files.</param>
    /// <param name="ui">The user-interface thread.</param>
    /// <param name="timeProvider">The clock (local times).</param>
    /// <param name="logger">Logging.</param>
    public MonitorViewModel(
        FlyoutRequest request,
        IEngineSession session,
        ILocalizer localizer,
        IDialogService dialogs,
        ISystemLauncher launcher,
        IUiDispatcher ui,
        TimeProvider timeProvider,
        ILogger<MonitorViewModel> logger)
        : base(FlyoutKind.Monitor, SettingsStringKeys.Tools.ProcessMonitor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(ui);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _session = session;
        _localizer = localizer;
        _dialogs = dialogs;
        _launcher = launcher;
        _ui = ui;
        _time = timeProvider;
        _logger = logger;
        View = request.MonitorView;
        TabIndex = (int)request.MonitorView;
        DriveFilters = BuildDriveFilters();
        ProcessFilters = [new Choice<string>(string.Empty, l => l[UiStringKeys.Monitor.FilterAllPrograms], localizer)];
        UpdateTexts();
    }

    /// <summary>The part shown first.</summary>
    public MonitorView View { get; }

    /// <summary>The selected tab, as <see cref="MonitorView"/>: 0 programs (activity), 1 transfers, 2 pending uploads, 3 notices.</summary>
    [ObservableProperty]
    public partial int TabIndex { get; set; }

    /// <summary>The operations that pass the filters, newest first.</summary>
    public ObservableCollection<ActivityRow> Activity { get; } = [];

    /// <summary>The open files of monitored drives, most recently active first.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<OpenFileRow> OpenFiles { get; private set; } = [];

    /// <summary>The transfers in progress.</summary>
    public ObservableCollection<TransferRow> Transfers { get; } = [];

    /// <summary>The files with changes not uploaded yet.</summary>
    public ObservableCollection<PendingUploadRow> PendingUploads { get; } = [];

    /// <summary>The engine's recent notices, newest first (the ones the engine does not mean to be shown are left out).</summary>
    public ObservableCollection<NoticeRow> Notices { get; } = [];

    /// <summary>The drive filter's choices: every drive (empty id) and each drive.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<Choice<Guid>> DriveFilters { get; private set; }

    /// <summary>The program filter's choices: every program (empty) and each program seen.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<Choice<string>> ProcessFilters { get; private set; }

    /// <summary>The drive filter; <see cref="Guid.Empty"/> for every drive.</summary>
    [ObservableProperty]
    public partial Guid DriveFilter { get; set; }

    /// <summary>The program filter (image name); empty for every program.</summary>
    [ObservableProperty]
    public partial string ProcessFilter { get; set; } = string.Empty;

    /// <summary>True while operations are recorded; off pauses the list (UIS-060's on / off switch).</summary>
    [ObservableProperty]
    public partial bool IsMonitoring { get; set; } = true;

    /// <summary>The hint over the operations: paused, no drive monitored, or empty; empty when there are rows.</summary>
    [ObservableProperty]
    public partial string ActivityHint { get; private set; } = string.Empty;

    /// <summary>The line about operations that were too many to show; empty for none.</summary>
    [ObservableProperty]
    public partial string DroppedText { get; private set; } = string.Empty;

    /// <summary>The summary over the pending uploads; empty when there are none.</summary>
    [ObservableProperty]
    public partial string UploadsSummary { get; private set; } = string.Empty;

    /// <summary>The result line of the last action (saved log, saved copy, refused action).</summary>
    [ObservableProperty]
    public partial string StatusText { get; private set; } = string.Empty;

    /// <summary>True when a monitored drive is mounted (the engine records operations).</summary>
    [ObservableProperty]
    public partial bool IsAnyDriveMonitored { get; private set; }

    /// <summary>The number of operations dropped by the engine because a batch was full.</summary>
    public int DroppedCount { get; private set; }

    /// <summary>Completes when the subscription was set up (for tests).</summary>
    public Task Subscribed { get; private set; } = Task.CompletedTask;

    /// <summary>Completes when the recent notices were read after the page opened (for tests).</summary>
    public Task NoticesLoaded { get; private set; } = Task.CompletedTask;

    /// <inheritdoc />
    void IActivityObserver.OnActivity(ActivityBatch batch)
    {
        long generation = Interlocked.Read(ref _openGeneration);
        _ui.Post(() =>
        {
            if (IsOpen && generation == Interlocked.Read(ref _openGeneration))
            {
                Apply(batch);
            }
        });
    }

    /// <summary>Takes one batch of the subscription. Called on the user-interface thread.</summary>
    /// <param name="batch">The batch.</param>
    public void Apply(ActivityBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (batch.Snapshots.Count > 0 || batch.IsInitial)
        {
            ApplySnapshots(batch.Snapshots);
        }

        if (IsMonitoring)
        {
            DroppedCount += batch.DroppedFileOperations;
            foreach (FileActivity activity in batch.FileOperations)
            {
                AddActivity(activity);
            }
        }

        foreach (TransferInfo transfer in batch.Transfers)
        {
            ApplyTransfer(transfer);
        }

        foreach (PendingUpload upload in batch.PendingUploads)
        {
            ApplyUpload(upload);
        }

        UpdateTexts();
    }

    /// <inheritdoc />
    protected override void Opened()
    {
        Interlocked.Increment(ref _openGeneration);
        _session.DriveChanged += OnDrivesChanged;
        _session.DrivesReloaded += OnDrivesReloaded;
        _session.NoticeRaised += OnNoticeRaised;
        _localizer.Changed += OnLanguageChanged;
        Subscribed = SubscribeAsync();
        NoticesLoaded = LoadNoticesAsync();
        // A close of the last handle need not produce another activity batch. Re-read the live handle set
        // so closed files leave the monitor even when no file operation follows.
        _openFilesRefreshTimer = _time.CreateTimer(_ => _ui.Post(() => _ = RefreshOpenFilesAsync()),
            null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    }

    /// <inheritdoc />
    protected override void Closed()
    {
        Interlocked.Increment(ref _openGeneration);
        _openFilesRefreshTimer?.Dispose();
        _openFilesRefreshTimer = null;
        _session.DriveChanged -= OnDrivesChanged;
        _session.DrivesReloaded -= OnDrivesReloaded;
        _session.NoticeRaised -= OnNoticeRaised;
        _localizer.Changed -= OnLanguageChanged;
        IAsyncDisposable? subscription = _subscription;
        _subscription = null;
        if (subscription is not null)
        {
            _ = UnsubscribeAsync(subscription);
        }
    }

    private async Task RefreshOpenFilesAsync()
    {
        if (!IsOpen || _session.Engine is not { } engine || Interlocked.Exchange(ref _refreshingOpenFiles, 1) != 0)
            return;

        long generation = Interlocked.Read(ref _openGeneration);
        try
        {
            IReadOnlyList<DriveActivitySnapshot> snapshots = await engine.Activity.GetSnapshotsAsync(null, CancellationToken.None).ConfigureAwait(true);
            if (IsOpen && generation == Interlocked.Read(ref _openGeneration))
            {
                ApplySnapshots(snapshots);
                UpdateTexts();
            }
        }
        catch (EngineException exception)
        {
            _logger.LogDebug(exception, "The monitor could not refresh the open file list.");
        }
        finally
        {
            Interlocked.Exchange(ref _refreshingOpenFiles, 0);
        }
    }

    partial void OnDriveFilterChanged(Guid value) => Rebuild();

    partial void OnProcessFilterChanged(string value) => Rebuild();

    partial void OnIsMonitoringChanged(bool value)
    {
        _logger.LogInformation("Process monitor {State}.", value ? "on" : "paused");
        UpdateTexts();
    }

    /// <summary>Empties the list of operations.</summary>
    [RelayCommand]
    private void Clear()
    {
        _all.Clear();
        Activity.Clear();
        DroppedCount = 0;
        UpdateTexts();
    }

    /// <summary>Writes the operations that pass the filters to a text file the user picks.</summary>
    /// <returns>A task.</returns>
    [RelayCommand]
    private async Task SaveLogAsync()
    {
        string? path = _dialogs.PickSaveFile(new FileDialogRequest
        {
            Title = _localizer[UiStringKeys.Monitor.LogDialogTitle],
            FileName = "drivio-monitor-" + _time.GetLocalNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".txt",
            Filters = [new FileFilter(_localizer[UiStringKeys.Monitor.LogFilter], ["*.txt"])],
            DefaultExtension = "txt",
        });
        if (path is null)
        {
            return;
        }

        try
        {
            await File.WriteAllTextAsync(path, BuildLog(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)).ConfigureAwait(true);
            StatusText = _localizer.Format(UiStringKeys.Monitor.LogSaved, path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "The monitor log could not be written.");
            StatusText = _localizer[TransferErrorText(exception)];
        }
    }

    /// <summary>The operations that pass the filters as tab-separated lines with a heading line.</summary>
    /// <returns>The text.</returns>
    public string BuildLog()
    {
        var text = new StringBuilder();
        text.AppendJoin('\t',
            _localizer[UiStringKeys.Monitor.ColumnTime],
            _localizer[UiStringKeys.Monitor.ColumnDrive],
            _localizer[UiStringKeys.Monitor.ColumnProcess],
            _localizer[UiStringKeys.Monitor.ColumnOperation],
            _localizer[UiStringKeys.Monitor.ColumnFile],
            _localizer[UiStringKeys.Monitor.ColumnSize],
            _localizer[UiStringKeys.Monitor.ColumnDuration],
            _localizer[UiStringKeys.Monitor.ColumnResult]).AppendLine();
        foreach (ActivityRow row in Activity.Reverse())
        {
            text.AppendJoin('\t', row.TimeText, row.DriveText, row.ProcessText, row.OperationText, row.PathText, row.SizeText, row.DurationText, row.ResultText).AppendLine();
        }

        return text.ToString();
    }

    /// <summary>Shows a file of an operation in File Explorer.</summary>
    /// <param name="row">The operation.</param>
    [RelayCommand]
    private void RevealActivity(ActivityRow? row)
    {
        if (row is not null)
        {
            Reveal(row.Activity.DriveId, row.Activity.TargetPath ?? row.Activity.Path);
        }
    }

    /// <summary>Shows an open file in File Explorer.</summary>
    /// <param name="row">The open file.</param>
    [RelayCommand]
    private void RevealOpenFile(OpenFileRow? row)
    {
        if (row is not null)
        {
            Reveal(row.DriveId, row.Path);
        }
    }

    /// <summary>Cancels a transfer (a cancelled upload stays as a failed pending upload).</summary>
    /// <param name="row">The transfer.</param>
    /// <returns>A task.</returns>
    [RelayCommand]
    private async Task CancelTransferAsync(TransferRow? row)
    {
        if (row is null || _session.Engine is not { } engine)
        {
            return;
        }

        await RunActionAsync(() => engine.Activity.CancelTransferAsync(row.DriveId, row.TransferId, CancellationToken.None)).ConfigureAwait(true);
    }

    /// <summary>Starts a new round of attempts for a pending upload.</summary>
    /// <param name="row">The upload.</param>
    /// <returns>A task.</returns>
    [RelayCommand]
    public Task RetryAsync(PendingUploadRow? row) => RetryWithAsync(row, null);

    /// <summary>Resolves a conflict by replacing the version in the storage.</summary>
    /// <param name="row">The upload.</param>
    /// <returns>A task.</returns>
    [RelayCommand]
    private Task KeepMineAsync(PendingUploadRow? row) => RetryWithAsync(row, UploadConflictPolicy.Overwrite);

    /// <summary>Resolves a conflict by uploading under a second name.</summary>
    /// <param name="row">The upload.</param>
    /// <returns>A task.</returns>
    [RelayCommand]
    private Task KeepBothAsync(PendingUploadRow? row) => RetryWithAsync(row, UploadConflictPolicy.KeepBoth);

    /// <summary>Starts a new round of attempts for every failed upload.</summary>
    /// <returns>A task.</returns>
    [RelayCommand]
    public async Task RetryAllAsync()
    {
        if (_session.Engine is not { } engine)
        {
            return;
        }

        try
        {
            ActivityBatchResult result = await engine.Activity.RetryAllUploadsAsync(null, CancellationToken.None).ConfigureAwait(true);
            _logger.LogInformation("Retry all uploads: {Started} started, {Skipped} skipped.", result.Started, result.Skipped);
            StatusText = result.Error is { } error ? _localizer.GetText(error) : string.Empty;
        }
        catch (EngineException exception)
        {
            _session.ReportUnreachable(exception);
        }
    }

    /// <summary>Throws the unsent changes of a pending upload away after a confirmation.</summary>
    /// <param name="row">The upload.</param>
    /// <returns>A task.</returns>
    [RelayCommand]
    public async Task DiscardAsync(PendingUploadRow? row)
    {
        if (row is null || _session.Engine is not { } engine)
        {
            return;
        }

        bool confirmed = await _dialogs.ConfirmAsync(
            _localizer[UiStringKeys.Uploads.DiscardConfirmTitle],
            _localizer.Format(UiStringKeys.Uploads.DiscardConfirmText, row.PathText),
            _localizer[UiStringKeys.Uploads.DiscardConfirmTitle]).ConfigureAwait(true);
        if (!confirmed)
        {
            return;
        }

        await RunActionAsync(() => engine.Activity.DiscardUploadAsync(row.DriveId, row.UploadId, CancellationToken.None)).ConfigureAwait(true);
    }

    /// <summary>Writes the staged content of a pending upload to a local file the user picks.</summary>
    /// <param name="row">The upload.</param>
    /// <returns>A task.</returns>
    [RelayCommand]
    public async Task SaveCopyAsync(PendingUploadRow? row)
    {
        if (row is null || _session.Engine is not { } engine)
        {
            return;
        }

        string? path = _dialogs.PickSaveFile(new FileDialogRequest
        {
            Title = _localizer[UiStringKeys.Uploads.SaveCopyTitle],
            FileName = row.FileName,
            Filters = [new FileFilter(_localizer[UiStringKeys.Common.FilterAllFiles], ["*.*"])],
        });
        if (path is null)
        {
            return;
        }

        if (await RunActionAsync(() => engine.Activity.SaveUploadCopyAsync(row.DriveId, row.UploadId, path, CancellationToken.None)).ConfigureAwait(true))
        {
            StatusText = _localizer.Format(UiStringKeys.Uploads.SaveCopyDone, path);
        }
    }

    private async Task RetryWithAsync(PendingUploadRow? row, UploadConflictPolicy? policy)
    {
        if (row is null || _session.Engine is not { } engine)
        {
            return;
        }

        await RunActionAsync(() => engine.Activity.RetryUploadAsync(row.DriveId, row.UploadId, policy, CancellationToken.None)).ConfigureAwait(true);
    }

    private async Task<bool> RunActionAsync(Func<ValueTask<ActivityActionResult>> action)
    {
        try
        {
            ActivityActionResult result = await action().ConfigureAwait(true);
            StatusText = result.Error is { } error
                ? _localizer.GetText(error)
                : result.Status == VfsStatus.Success ? string.Empty : _localizer[result.Status.GetMessageKey()];
            return result.Succeeded;
        }
        catch (EngineException exception)
        {
            _session.ReportUnreachable(exception);
            return false;
        }
    }

    private async Task SubscribeAsync()
    {
        if (_session.Engine is not { } engine)
        {
            return;
        }

        long generation = Interlocked.Read(ref _openGeneration);
        try
        {
            IAsyncDisposable subscription = await engine.Activity.SubscribeAsync(
                new ActivitySubscription { Streams = ActivityStreams.All, IncludeCurrentState = true },
                this,
                CancellationToken.None).ConfigureAwait(true);
            if (generation != Interlocked.Read(ref _openGeneration))
            {
                await UnsubscribeAsync(subscription).ConfigureAwait(true);
                return;
            }

            _subscription = subscription;
        }
        catch (EngineException exception)
        {
            _session.ReportUnreachable(exception);
        }
    }

    private async Task UnsubscribeAsync(IAsyncDisposable subscription)
    {
        try
        {
            await subscription.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is EngineException or ObjectDisposedException or OperationCanceledException)
        {
            _logger.LogDebug(exception, "The activity subscription did not end cleanly.");
        }
    }

    private async Task LoadNoticesAsync()
    {
        if (_session.Engine is not { } engine)
        {
            return;
        }

        long generation = Interlocked.Read(ref _openGeneration);
        try
        {
            IReadOnlyList<EngineNotice> recent = await engine.Notifications.GetRecentAsync(0, RecentNotices, CancellationToken.None).ConfigureAwait(true);
            if (IsOpen && generation == Interlocked.Read(ref _openGeneration))
            {
                foreach (EngineNotice notice in recent)
                {
                    AddNotice(notice);
                }
            }
        }
        catch (EngineException exception)
        {
            _session.ReportUnreachable(exception);
        }
    }

    private void OnNoticeRaised(object? sender, EngineNotice notice)
    {
        if (IsOpen && notice is not null)
        {
            AddNotice(notice);
        }
    }

    /// <summary>Lists a notice once, in its place among the others (newest first); requests to the user interface are left out.</summary>
    /// <param name="notice">The notice.</param>
    private void AddNotice(EngineNotice notice)
    {
        if (notice.Presentation == NoticePresentation.Silent || !_notices.Add((notice.Sequence, notice.TimestampUtc)))
        {
            return;
        }

        string drive = notice.DriveId is { } id ? DriveText(id) : string.Empty;
        var row = new NoticeRow(notice, drive, _localizer, _time.LocalTimeZone);
        int index = 0;
        while (index < Notices.Count && IsNewer(Notices[index].Notice, notice))
        {
            index++;
        }

        Notices.Insert(index, row);
        while (Notices.Count > MaxNoticeRows)
        {
            NoticeRow oldest = Notices[^1];
            Notices.RemoveAt(Notices.Count - 1);
            _notices.Remove((oldest.Notice.Sequence, oldest.Notice.TimestampUtc));
        }

        static bool IsNewer(EngineNotice listed, EngineNotice added) =>
            listed.TimestampUtc != added.TimestampUtc ? listed.TimestampUtc > added.TimestampUtc : listed.Sequence > added.Sequence;
    }

    private void ApplySnapshots(IReadOnlyList<DriveActivitySnapshot> snapshots)
    {
        IsAnyDriveMonitored = snapshots.Any(snapshot => snapshot.MonitoringEnabled);
        OpenFiles =
        [
            .. snapshots.SelectMany(snapshot => snapshot.Files.Select(file => new OpenFileRow(
                snapshot.DriveId,
                file.Path,
                VfsPath.GetName(file.Path) is { Length: > 0 } name ? name : file.Path,
                (file.IsReading ? "R" : string.Empty) + (file.IsWriting ? "W" : string.Empty),
                _localizer.JoinList(file.Processes.Select(process => _localizer.Format(UiStringKeys.Monitor.ProcessEntry, process.ProcessName ?? _localizer[UiStringKeys.Common.Unknown], process.ProcessId))),
                DriveText(snapshot.DriveId)))),
        ];
    }

    private void AddActivity(FileActivity activity)
    {
        var row = new ActivityRow(activity, DriveText(activity.DriveId), _localizer, _time.LocalTimeZone, ++_sequence);
        _all.Add(row);
        if (_all.Count > MaxActivityRows)
        {
            ActivityRow oldest = _all[0];
            _all.RemoveAt(0);
            Activity.Remove(oldest);
        }

        if (activity.ProcessName is { Length: > 0 } process
            && !ProcessFilters.Any(choice => string.Equals(choice.Value, process, StringComparison.OrdinalIgnoreCase)))
        {
            string selected = ProcessFilter;
            ProcessFilters = [.. ProcessFilters, new Choice<string>(process, _ => process, _localizer)];
            ProcessFilter = selected;
            OnPropertyChanged(nameof(ProcessFilter));
        }

        if (Matches(row))
        {
            Activity.Insert(0, row);
        }
    }

    private void ApplyTransfer(TransferInfo transfer)
    {
        var key = (transfer.DriveId, transfer.TransferId);
        if (transfer.IsFinished)
        {
            if (_transfers.Remove(key, out TransferRow? finished))
            {
                Transfers.Remove(finished);
            }

            return;
        }

        if (!_transfers.TryGetValue(key, out TransferRow? row))
        {
            row = new TransferRow(transfer);
            _transfers[key] = row;
            Transfers.Add(row);
        }

        row.Update(transfer, DriveText(transfer.DriveId), _localizer);
    }

    private void ApplyUpload(PendingUpload upload)
    {
        var key = (upload.DriveId, upload.UploadId);
        if (upload.IsFinished)
        {
            if (_uploads.Remove(key, out PendingUploadRow? finished))
            {
                PendingUploads.Remove(finished);
            }

            return;
        }

        if (!_uploads.TryGetValue(key, out PendingUploadRow? row))
        {
            row = new PendingUploadRow(upload);
            _uploads[key] = row;
            PendingUploads.Add(row);
        }

        row.Update(upload, DriveText(upload.DriveId), _localizer, _time.LocalTimeZone);
    }

    private bool Matches(ActivityRow row) =>
        (DriveFilter == Guid.Empty || row.Activity.DriveId == DriveFilter)
        && (ProcessFilter.Length == 0 || string.Equals(row.Activity.ProcessName, ProcessFilter, StringComparison.OrdinalIgnoreCase));

    private void Rebuild()
    {
        Activity.Clear();
        for (int index = _all.Count - 1; index >= 0; index--)
        {
            if (Matches(_all[index]))
            {
                Activity.Add(_all[index]);
            }
        }

        UpdateTexts();
    }

    private void Reveal(Guid driveId, string path)
    {
        DriveSnapshot? drive = _session.Drives.FirstOrDefault(candidate => candidate.Definition.Id == driveId);
        if (drive?.Status.Mount?.RootPath is not { Length: > 0 } root)
        {
            return;
        }

        string relative = path.TrimStart('\\', '/').Replace('/', '\\');
        _launcher.RevealFile(Path.Combine(root, relative));
    }

    private string DriveText(Guid driveId)
    {
        DriveSnapshot? drive = _session.Drives.FirstOrDefault(candidate => candidate.Definition.Id == driveId);
        if (drive is null)
        {
            return _localizer[UiStringKeys.Common.Unknown];
        }

        char? letter = drive.Status.Mount?.Letter ?? drive.Definition.Mount.Letter;
        return letter is { } value
            ? _localizer.Format(UiStringKeys.Common.NameWithDetail, drive.Definition.Name, value + ":")
            : drive.Definition.Name;
    }

    private IReadOnlyList<Choice<Guid>> BuildDriveFilters() =>
    [
        new Choice<Guid>(Guid.Empty, l => l[UiStringKeys.Monitor.FilterAllDrives], _localizer),
        .. _session.Drives.Select(drive => new Choice<Guid>(drive.Definition.Id, _ => DriveText(drive.Definition.Id), _localizer)),
    ];

    private void UpdateTexts()
    {
        ActivityHint = !IsMonitoring
            ? _localizer[UiStringKeys.Monitor.Paused]
            : Activity.Count > 0 || OpenFiles.Count > 0
                ? string.Empty
                : IsAnyDriveMonitored ? _localizer[UiStringKeys.Monitor.Empty] : _localizer[UiStringKeys.Monitor.Disabled];
        DroppedText = DroppedCount > 0 ? _localizer.Format(UiStringKeys.Monitor.Dropped, DroppedCount) : string.Empty;
        UploadsSummary = PendingUploads.Count > 0
            ? _localizer.Format(UiStringKeys.Uploads.Summary, PendingUploads.Count, _localizer.FormatSize(PendingUploads.Sum(row => row.Upload?.LocalSize ?? 0)))
            : string.Empty;
    }

    private void OnDrivesChanged(object? sender, DriveChange e) => RefreshDrives();

    private void OnDrivesReloaded(object? sender, EventArgs e) => RefreshDrives();

    private void RefreshDrives()
    {
        if (DriveFilters.Skip(1).Select(choice => choice.Value).SequenceEqual(_session.Drives.Select(drive => drive.Definition.Id)))
        {
            // The same drives: only their names or letters may have changed.
            foreach (Choice<Guid> choice in DriveFilters)
            {
                choice.Refresh(_localizer);
            }

            return;
        }

        Guid selected = DriveFilter;
        DriveFilters = BuildDriveFilters();
        DriveFilter = DriveFilters.Any(choice => choice.Value == selected) ? selected : Guid.Empty;
        OnPropertyChanged(nameof(DriveFilter));
    }

    private void OnLanguageChanged(object? sender, LocalizerChangedEventArgs e) => _ui.Post(() =>
    {
        if (!IsOpen)
        {
            return;
        }

        foreach (Choice<Guid> choice in DriveFilters)
        {
            choice.Refresh(_localizer);
        }

        foreach (Choice<string> choice in ProcessFilters)
        {
            choice.Refresh(_localizer);
        }

        UpdateTexts();
    });

    private static string TransferErrorText(Exception exception) => exception is UnauthorizedAccessException
        ? Drivio.Core.Transfer.TransferStringKeys.Errors.FileAccessDenied
        : Drivio.Core.Transfer.TransferStringKeys.Errors.FileUnreadable;
}
