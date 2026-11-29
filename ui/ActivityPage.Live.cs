using System.Globalization;
using Avalonia.Threading;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Localization;

namespace Drivio.Desktop;

internal sealed partial class ActivityPage
{
    private const int OperationLimit = 500;
    private readonly Dictionary<(Guid Drive, long Id), TransferInfo> _transfers = [];
    private readonly Dictionary<(Guid Drive, long Id), PendingUpload> _uploads = [];
    private readonly Queue<(long Sequence, FileActivity Entry)> _operations = new();
    private readonly DispatcherTimer _snapshotTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private IDrivioEngine? _streamEngine;
    private IDrivioEngine? _historyEngine;
    private CancellationTokenSource? _streamScope;
    private Task _streamTask = Task.CompletedTask;
    private IReadOnlyList<DriveActivitySnapshot> _snapshots = [];
    private bool _snapshotLoading;
    private bool _active;
    private long _snapshotVersion;
    private long _sequence;
    private int _dropped;

    public void SetActive(bool active)
    {
        IDrivioEngine? engine = active ? _owner.Engine : null;
        bool locked = _owner.Engine?.Lock.Status.IsLocked == true;
        if (locked)
        {
            _operations.Clear();
            _dropped = 0;
        }
        if (_active == active && ReferenceEquals(engine, _streamEngine)) return;
        _active = active;
        _snapshotTimer.Stop();
        CancellationTokenSource? previous = _streamScope;
        _streamScope = null;
        _streamEngine = engine;
        if (previous is not null)
        {
            previous.Cancel();
            previous.Dispose();
        }

        _transfers.Clear();
        _uploads.Clear();
        _snapshots = [];
        if (active && (!ReferenceEquals(_historyEngine, engine) || _owner.IsDemo))
        {
            _operations.Clear();
            _dropped = 0;
        }
        _snapshotVersion++;
        ForgetRenderedRows();
        if (!active) return;

        _historyEngine = engine;
        if (engine is not null)
        {
            _streamScope = new CancellationTokenSource();
            _streamTask = ListenAsync(_streamTask, engine, _streamScope.Token);
            _snapshotTimer.Start();
        }
        else if (_owner.IsDemo)
        {
            SeedDemo();
        }
    }

    public async Task CloseAsync()
    {
        SetActive(false);
        await _streamTask;
    }

    /// <summary>Exercises a pending upload added, changed and removed after its table is attached.</summary>
    public int AddUploadForSmoke(PendingUploadState state)
    {
        Guid drive = _drives.FirstOrDefault()?.Definition.Id ?? Guid.Empty;
        ApplyBatch(new ActivityBatch
        {
            PendingUploads =
            [
                new PendingUpload
                {
                    DriveId = drive, UploadId = 2, State = state,
                    Path = @"\Library.pdf", RemoteName = "Library.pdf", LocalSize = 4096,
                },
            ],
        });
        return _uploadTable.List.Items.Count;
    }

    private async Task ListenAsync(Task previous, IDrivioEngine engine, CancellationToken token)
    {
        try
        {
            await previous;
            token.ThrowIfCancellationRequested();
            var observer = new Observer(batch =>
                Dispatcher.UIThread.Post(() =>
                {
                    if (!token.IsCancellationRequested) ApplyBatch(batch);
                }));
            await using IAsyncDisposable stream = await engine.Activity.SubscribeAsync(
                new ActivitySubscription { Streams = ActivityStreams.All, IncludeCurrentState = true }, observer, token);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (!token.IsCancellationRequested)
                _owner.ShowOperationError(error is EngineException engineError
                    ? _owner.Localizer.GetText(engineError.Error)
                    : _owner.U("The activity stream is unavailable. Reopen Activity to try again.",
                        "활동 스트림을 사용할 수 없습니다. 활동 화면을 다시 열어 보십시오."));
        }
    }

    private void ApplyBatch(ActivityBatch batch)
    {
        if (batch.IsInitial || batch.Snapshots.Count > 0)
        {
            _snapshots = batch.Snapshots;
            _snapshotVersion++;
            _programDirty = true;
        }

        if (_monitorSwitch.IsChecked == true)
        {
            _dropped += batch.DroppedFileOperations;
            foreach (FileActivity entry in batch.FileOperations)
            {
                _operations.Enqueue((++_sequence, entry));
                if (_operations.Count > OperationLimit) _operations.Dequeue();
            }
            _programDirty |= batch.FileOperations.Count > 0 || batch.DroppedFileOperations > 0;
        }

        foreach (TransferInfo transfer in batch.Transfers)
        {
            var key = (transfer.DriveId, transfer.TransferId);
            if (transfer.IsFinished) _transfers.Remove(key);
            else _transfers[key] = transfer;
        }
        foreach (PendingUpload upload in batch.PendingUploads)
        {
            var key = (upload.DriveId, upload.UploadId);
            if (upload.IsFinished) _uploads.Remove(key);
            else _uploads[key] = upload;
        }
        UpdateLiveTables();
    }

    private async void RefreshOpenFiles(object? sender, EventArgs args)
    {
        if (_section != Section.Programs || _snapshotLoading
            || _streamEngine is not { } engine || _streamScope is not { } scope) return;
        CancellationToken token = scope.Token;
        long version = _snapshotVersion;
        _snapshotLoading = true;
        try
        {
            IReadOnlyList<DriveActivitySnapshot> snapshots = await engine.Activity.GetSnapshotsAsync(null, token);
            if (token.IsCancellationRequested || version != _snapshotVersion) return;
            _snapshots = snapshots;
            _programDirty = true;
            UpdateLiveTables();
        }
        catch (Exception error) when (error is OperationCanceledException or EngineException or ObjectDisposedException)
        {
            // The subscription is authoritative. A failed supplemental poll is tried again at the next tick.
        }
        finally
        {
            _snapshotLoading = false;
        }
    }

    private void SeedDemo()
    {
        Guid drive = _drives.FirstOrDefault()?.Definition.Id ?? Guid.Empty;
        DateTimeOffset now = DateTimeOffset.Now;
        ApplyBatch(new ActivityBatch
        {
            IsInitial = true,
            Transfers =
            [
                new TransferInfo
                {
                    DriveId = drive, TransferId = 1, Direction = TransferDirection.Download,
                    State = TransferState.Running, Path = @"\Quarterly report.pdf",
                    TransferredBytes = 2_621_440, TotalBytes = 5_242_880, BytesPerSecond = 1_310_720,
                },
            ],
            PendingUploads =
            [
                new PendingUpload
                {
                    DriveId = drive, UploadId = 1, State = PendingUploadState.Conflict,
                    Path = @"\Forecast.xlsx", RemoteName = "Forecast.xlsx", LocalSize = 122_880, LocalModifiedTime = now.AddMinutes(-3),
                },
            ],
            Snapshots =
            [
                new DriveActivitySnapshot
                {
                    DriveId = drive, Timestamp = now, MonitoringEnabled = true,
                    Files =
                    [
                        new OpenFileActivity
                        {
                            Path = @"\Quarterly report.pdf", IsReading = true,
                            Processes = [new FileProcessUse(1234, "viewer.exe", true, false)],
                        },
                    ],
                },
            ],
            FileOperations =
            [
                new FileActivity
                {
                    DriveId = drive, Timestamp = now, Operation = FileOperationKind.Read,
                    Path = @"\Quarterly report.pdf", ProcessId = 1234, ProcessName = "viewer.exe",
                    Bytes = 131_072, Duration = TimeSpan.FromMilliseconds(64),
                },
            ],
        });
    }

    private string DriveName(Guid id)
    {
        var drive = _drives.FirstOrDefault(item => item.Definition.Id == id);
        if (drive is null) return _owner.T(UiStringKeys.Common.Unknown, _owner.U("Unknown", "알 수 없음"));
        char? letter = drive.Status.Mount?.Letter ?? drive.Definition.Mount.Letter;
        return letter is char value
            ? _owner.TF(UiStringKeys.Common.NameWithDetail, "{0} ({1})", drive.Definition.Name, value + ":")
            : drive.Definition.Name;
    }

    private static string ActivityKey(Guid drive, long id) =>
        drive.ToString("N", CultureInfo.InvariantCulture) + "_" + id.ToString(CultureInfo.InvariantCulture);

    private sealed class Observer(Action<ActivityBatch> receive) : IActivityObserver
    {
        public void OnActivity(ActivityBatch batch) => receive(batch);
    }
}
