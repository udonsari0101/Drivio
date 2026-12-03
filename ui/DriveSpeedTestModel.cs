using System.IO;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Storage;
using Drivio.Localization;

namespace Drivio.Ui;

internal enum SpeedTestFileUnit
{
    KiB = 1024,
    MiB = 1024 * 1024,
    GiB = 1024 * 1024 * 1024,
}

internal sealed class DriveSpeedTestModel(DriveSnapshot drive, IDriveItemService items, ILocalizer text,
    Action<EngineException>? onEngineError = null)
{
    private Guid _runId;
    private int _fileCount;
    private long _fileSizeBytes;
    private bool _trashDisabled;
    private string? _folderPath = "/";
    private bool _running;
    private bool _cancelling;
    private bool _cancelRequested;
    private bool _retryingCleanup;
    private bool _cleanupFinished;
    private string? _failure;
    private DriveSpeedTestProgress? _progress;
    private DriveSpeedTestResult? _result;

    public event EventHandler? Changed;
    public SpeedTestTrace UploadTrace { get; } = new();
    public SpeedTestTrace DownloadTrace { get; } = new();

    public static string Title(ILocalizer localizer) => IsKorean(localizer) ? "속도 테스트" : "Speed test";

    public bool RequiresTrashConfirmation => DriveSpeedTestRequest.RequiresServerTrashConfirmation(drive.Definition);
    public string MountRoot { get; } = drive.Status.Mount?.RootPath ?? drive.Definition.Mount.GetMountPointText();
    public string FolderLabel => Local("Test folder", "테스트 폴더");
    public string Browse => Local("Browse…", "찾아보기…");
    public string FolderHint => Local("Choose a folder on this drive.", "이 드라이브 안의 폴더를 선택하세요.");
    public string PickerUnavailable => Local("Enter the folder path directly.", "폴더 경로를 직접 입력하세요.");
    public string? PendingFolder => NeedsCleanup && _folderPath is not null
        ? Path.Combine(MountRoot, _folderPath[1..].Replace('/', Path.DirectorySeparatorChar)) : null;
    public bool TrashDisabled => _trashDisabled;
    public bool Busy => _running || _cancelling || _retryingCleanup;
    public bool CanStart => !Busy && !NeedsCleanup && ValidPlan && _folderPath is not null && TrashConfirmed;
    public bool CanCancel => _running && !_cancelRequested && _progress?.Phase != DriveSpeedTestPhase.CleaningUp;
    public bool NeedsCleanup => _result?.CleanupError is not null;
    public bool CanRetryCleanup => !Busy && NeedsCleanup && TrashConfirmed;
    public bool Indeterminate => _retryingCleanup
        || _running && (_progress is null || _progress.Phase is DriveSpeedTestPhase.Preparing or DriveSpeedTestPhase.CleaningUp);
    public double Progress => _progress is { TotalBytes: > 0 } progress
        ? Math.Clamp((double)progress.BytesCompleted / progress.TotalBytes, 0, 1) : 0;

    private bool ValidPlan => _fileCount is >= 1 and <= DriveSpeedTestRequest.MaxFileCount
        && _fileSizeBytes is >= DriveSpeedTestRequest.MinFileSizeBytes and <= DriveSpeedTestRequest.MaxFileSizeBytes
        && _fileSizeBytes <= DriveSpeedTestRequest.MaxTotalBytes / _fileCount;
    private bool TrashConfirmed => !RequiresTrashConfirmation || _trashDisabled;

    public string Introduction => Local(
        "Drivio uploads temporary test files, downloads them, then permanently deletes them.",
        "Drivio가 시험 파일을 업로드하고 다운로드한 뒤 영구 삭제합니다.");
    public string TrashConfirmation => Local(
        "The server’s recycle bin is disabled for the selected test folder.",
        "선택한 테스트 폴더에 적용되는 서버 휴지통이 꺼져 있습니다.");
    public string SmallFiles => Local("Small files", "작은 파일 여러 개");
    public string LargeFiles => Local("Large files", "큰 파일 여러 개");
    public string FileCount => Local("Number of files", "파일 개수");
    public string FileSize => Local("Size per file", "파일당 크기");
    public string FileUnit => Local("Size unit", "크기 단위");
    public string Start => Local("Start test", "테스트 시작");
    public string RetryCleanup => Local("Retry deletion", "삭제 다시 시도");
    public string Cancel => text[UiStringKeys.Common.Cancel];
    public string Close => text[UiStringKeys.Common.Close];

    public string Plan => ValidPlan
        ? Format(Local("{0} per file · {1} total each way", "파일당 {0} · 방향별 총 {1}"),
            text.FormatSize(_fileSizeBytes), text.FormatSize(_fileCount * _fileSizeBytes))
        : Format(Local("Enter 1–{0} files, {1}–{2} each, up to {3} total.",
            "파일은 1–{0}개, 하나당 {1}–{2}, 합계는 {3} 이내로 입력하세요."),
            DriveSpeedTestRequest.MaxFileCount, text.FormatSize(DriveSpeedTestRequest.MinFileSizeBytes),
            text.FormatSize(DriveSpeedTestRequest.MaxFileSizeBytes), text.FormatSize(DriveSpeedTestRequest.MaxTotalBytes));

    public string Status
    {
        get
        {
            if (_retryingCleanup || _progress?.Phase == DriveSpeedTestPhase.CleaningUp && _running)
                return Local("Permanently deleting test files…", "시험 파일을 영구 삭제하는 중…");

            if (_running)
            {
                if (_cancelRequested) return Local("Stopping the test…", "테스트를 중단하는 중…");
                if (_progress is not { Phase: DriveSpeedTestPhase.Uploading or DriveSpeedTestPhase.Downloading } progress)
                    return Local("Preparing the test…", "테스트를 준비하는 중…");
                string pattern = progress.Phase == DriveSpeedTestPhase.Uploading
                    ? Local("Uploading {0} / {1} · {2}/{3} files", "업로드 {0} / {1} · 파일 {2}/{3}개")
                    : Local("Downloading {0} / {1} · {2}/{3} files", "다운로드 {0} / {1} · 파일 {2}/{3}개");
                return Format(pattern, text.FormatSize(progress.BytesCompleted), text.FormatSize(progress.TotalBytes),
                    progress.FilesCompleted, progress.TotalFiles);
            }

            if (_result?.CleanupError is not null)
                return Format(Local("Deletion is incomplete for test files named {0}…", "{0}… 이름으로 시작하는 시험 파일의 삭제가 완료되지 않았습니다."),
                    _result.TemporaryLocation ?? Local("Drivio test", "Drivio 시험"));
            if (_result?.Cancelled == true) return Local("Test stopped. Results include data transferred before stopping.", "테스트를 중단했습니다. 중단할 때까지 전송한 결과입니다.");
            if (_cleanupFinished) return Local("Remaining test files were permanently deleted.", "남은 시험 파일을 영구 삭제했습니다.");
            return _result is { Error: null, Upload: not null, Download: not null }
                ? Local("Test completed. The test files were permanently deleted.", "테스트가 끝났으며 시험 파일을 영구 삭제했습니다.")
                : string.Empty;
        }
    }

    public string Message => _folderPath is null ? FolderHint : _failure
        ?? (_result?.CleanupError is { } cleanup ? text.GetText(cleanup) : null)
        ?? (_result?.Error is { } error ? text.GetText(error) : string.Empty);

    public string UploadResult => DirectionResult(UploadTrace, _result?.Upload, Local("Upload", "업로드"));
    public string DownloadResult => DirectionResult(DownloadTrace, _result?.Download, Local("Download", "다운로드"));

    public string SpaceResult
    {
        get
        {
            if (_result is not { } result || result.Upload is null && result.SpaceBefore is null && result.SpaceAfter is null
                && !result.Cancelled && result.CleanupError is null && !_cleanupFinished)
                return string.Empty;
            (string Label, long? Before, long? After)[] readings =
            [
                (Local("Free", "여유"), result.SpaceBefore?.FreeBytes, result.SpaceAfter?.FreeBytes),
                (Local("Used", "사용"), result.SpaceBefore?.UsedBytes, result.SpaceAfter?.UsedBytes),
                (Local("Trash", "휴지통"), result.SpaceBefore?.TrashBytes, result.SpaceAfter?.TrashBytes),
            ];
            string[] rows = readings.Where(reading => reading.Before is not null || reading.After is not null)
                .Select(reading => Format("{0} {1} → {2}", reading.Label, Size(reading.Before), Size(reading.After))).ToArray();
            if (rows.Length == 0)
                return Local("Storage space and trash usage are unavailable.", "저장공간과 휴지통 사용량은 확인할 수 없습니다.");

            return string.Join(Environment.NewLine,
                Local("Server-reported storage before the test → after cleanup", "서버가 보고한 저장공간 · 테스트 전 → 정리 후"),
                string.Join(Environment.NewLine, rows),
                Local("The server’s reported capacity can take time to update.", "서버가 보고하는 용량은 늦게 갱신될 수 있습니다."));
        }
    }

    public void Configure(int fileCount, long fileSize, SpeedTestFileUnit unit, bool trashDisabled)
    {
        _fileCount = fileCount;
        _fileSizeBytes = fileSize is > 0 and <= int.MaxValue ? fileSize * (long)unit : 0;
        _trashDisabled = trashDisabled;
        Notify();
    }

    public void SelectFolder(string path)
    {
        if (Busy || NeedsCleanup) return;
        _folderPath = null;
        _trashDisabled = false;
        _failure = null;
        if (Path.IsPathFullyQualified(path) && Path.IsPathFullyQualified(MountRoot))
        {
            try
            {
                string relative = Path.GetRelativePath(MountRoot, path).Replace(Path.DirectorySeparatorChar, '/');
                string candidate = relative == "." ? "/" : "/" + relative.TrimEnd('/');
                if (!Path.IsPathRooted(relative) && DriveSpeedTestRequest.IsValidFolderPath(candidate))
                    _folderPath = candidate;
            }
            catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { }
        }
        Notify();
    }

    public void ReportPickerFailure()
    {
        _failure = PickerUnavailable;
        Notify();
    }

    public async Task RunAsync()
    {
        if (!CanStart)
            return;

        _runId = Guid.NewGuid();
        _running = true;
        _cancelRequested = false;
        _cleanupFinished = false;
        _failure = null;
        _progress = null;
        _result = null;
        UploadTrace.Clear();
        DownloadTrace.Clear();
        Notify();

        var request = new DriveSpeedTestRequest
        {
            DriveId = drive.Definition.Id,
            RunId = _runId,
            FileCount = _fileCount,
            FileSizeBytes = _fileSizeBytes,
            ServerTrashDisabled = _trashDisabled,
            FolderPath = _folderPath!,
        };
        var progress = new Progress<DriveSpeedTestProgress>(value =>
        {
            if (_running && _runId == request.RunId)
            {
                _progress = value;
                if (value.Phase == DriveSpeedTestPhase.Uploading) UploadTrace.Add(value);
                if (value.Phase == DriveSpeedTestPhase.Downloading) DownloadTrace.Add(value);
                Notify();
            }
        });
        try
        {
            _result = await items.RunSpeedTestAsync(request, progress, CancellationToken.None);
            if (_result.CleanupError is not null && (_result.CleanupFolderPath ?? "/") != _folderPath)
            {
                _folderPath = _result.CleanupFolderPath ?? "/";
                _trashDisabled = false;
            }
        }
        catch (EngineException exception)
        {
            _failure = text.GetText(exception.Error);
            onEngineError?.Invoke(exception);
        }
        finally
        {
            _running = false;
            Notify();
        }
    }

    public async Task CancelAsync()
    {
        if (!CanCancel)
            return;

        _cancelRequested = _cancelling = true;
        Notify();
        try
        {
            EngineResult result = await items.CancelSpeedTestAsync(Control(_runId), CancellationToken.None);
            if (_running && result.Error is { } error)
            {
                _cancelRequested = false;
                _failure = text.GetText(error);
            }
        }
        catch (EngineException exception)
        {
            if (_running)
            {
                _cancelRequested = false;
                _failure = text.GetText(exception.Error);
            }
            onEngineError?.Invoke(exception);
        }
        finally
        {
            _cancelling = false;
            Notify();
        }
    }

    public async Task RetryCleanupAsync()
    {
        if (!CanRetryCleanup || _result is not { } previous)
            return;

        _retryingCleanup = true;
        _failure = null;
        Notify();
        try
        {
            DriveSpeedTestResult result = await items.RetrySpeedTestCleanupAsync(Control(previous.CleanupRunId ?? _runId), CancellationToken.None);
            EngineError? error = result.CleanupError ?? result.Error;
            bool recoveredAnotherRun = previous.CleanupRunId is { } oldRun && oldRun != _runId;
            _cleanupFinished = error is null;
            _result = previous with
            {
                Error = _cleanupFinished && recoveredAnotherRun ? null : previous.Error,
                CleanupError = error,
                CleanupRunId = error is null ? null : result.CleanupRunId ?? previous.CleanupRunId,
                TemporaryLocation = error is null ? null : result.TemporaryLocation ?? previous.TemporaryLocation,
                SpaceBefore = previous.SpaceBefore ?? result.SpaceBefore,
                SpaceAfter = result.SpaceAfter,
            };
        }
        catch (EngineException exception)
        {
            _failure = text.GetText(exception.Error);
            onEngineError?.Invoke(exception);
        }
        finally
        {
            _retryingCleanup = false;
            Notify();
        }
    }

    private DriveSpeedTestControlRequest Control(Guid runId) => new()
    {
        DriveId = drive.Definition.Id,
        RunId = runId,
        ServerTrashDisabled = _trashDisabled,
    };

    private string DirectionResult(SpeedTestTrace trace, DriveSpeedTestMeasurement? result, string label)
    {
        var value = result ?? trace.Measurement;
        if (value is null)
        {
            if (_running && trace.LatestRate is { } rate)
                return Format("{0}  {1}", label, text.FormatSpeed((long)rate));
            if (_running || _result?.Cancelled == true)
                return label + "  " + (_result?.Cancelled == true ? Local("Not measured", "미측정") : Local("Waiting…", "대기 중…"));
            return string.Empty;
        }
        return Format(Local("{0} average  {1} · {2} · {3}", "{0} 평균  {1} · {2} · {3}"), label, text.FormatSpeed((long)value.BytesPerSecond),
            text.FormatSize(value.Bytes), text.FormatDuration(value.Elapsed));
    }

    private string Size(long? value) => value is { } bytes ? text.FormatSize(bytes) : Local("Not reported", "정보 없음");
    private string Format(string format, params object?[] values) => string.Format(text.Culture, format, values);
    private static bool IsKorean(ILocalizer text) => text.Culture.TwoLetterISOLanguageName == "ko";
    private string Local(string english, string korean) => IsKorean(text) ? korean : english;
    private void Notify() => Changed?.Invoke(this, EventArgs.Empty);
}

/// <summary>The last minute of engine-timed samples for one direction. The trace stays visible after the transfer stops.</summary>
internal sealed class SpeedTestTrace
{
    private readonly List<(double Time, double Rate)> _samples = [];
    public double? LatestRate => _samples.Count == 0 ? null : _samples[^1].Rate;
    public DriveSpeedTestMeasurement? Measurement { get; private set; }
    public IReadOnlyList<(double X, double Y)> Points { get; private set; } = [];

    public void Clear()
    {
        _samples.Clear();
        Measurement = null;
        Points = [];
    }

    public void Add(DriveSpeedTestProgress progress)
    {
        Measurement ??= progress.Measurement;
        if (progress.BytesPerSecond is not (>= 0 and < long.MaxValue) || progress.Elapsed <= TimeSpan.Zero) return;
        double time = progress.Elapsed.TotalSeconds;
        if (_samples.Count > 0 && time <= _samples[^1].Time) return;
        if (_samples.Count == 0) _samples.Add((0, 0));
        _samples.Add((time, progress.BytesPerSecond.Value));
        double start = Math.Max(0, time - 60);
        _samples.RemoveAll(sample => sample.Time < start);
        double peak = Math.Max(1, _samples.Max(sample => sample.Rate));
        Points = _samples.Select(sample => ((sample.Time - start) / (time - start), 1 - sample.Rate / peak)).ToArray();
    }
}
