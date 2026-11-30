using Drivio.Core.FileSystem;

namespace Drivio.Engine.Runtime;

/// <summary>
/// The engine's observer of one drive's volume: forwards operations, transfers and pending uploads to the
/// activity service, notifications to the notice source, and marks the drive row for a counter refresh.
/// Returns at once from every call, as the volume requires.
/// </summary>
internal sealed class DriveVolumeObserver : IVolumeObserver
{
    private readonly DriveRuntime _drive;
    private readonly EngineContext _engine;

    public DriveVolumeObserver(DriveRuntime drive, EngineContext engine)
    {
        _drive = drive;
        _engine = engine;
    }

    public void OnFileActivity(FileActivity activity) => _engine.Activity.OnFileActivity(activity);

    public void OnTransferChanged(TransferInfo transfer)
    {
        _engine.Activity.OnTransferChanged(transfer);
        _drive.MarkCountersDirty();
        if (transfer.Direction == TransferDirection.Upload && transfer.State == TransferState.Completed)
        {
            // The used space changed on the storage; read the figures again shortly (CR-126).
            _drive.ScheduleSpaceRefresh();
        }
    }

    public void OnPendingUploadChanged(PendingUpload upload)
    {
        _engine.Activity.OnPendingUploadChanged(upload);
        _drive.MarkCountersDirty();
    }

    public void OnIoIndicatorsChanged(Guid driveId, bool isReading, bool isWriting) => _drive.SetIndicators(isReading, isWriting);

    public void OnSpaceChanged(VolumeSpace space) =>
        ThreadPool.QueueUserWorkItem(static drive => drive.ApplyCapacitySnapshot(), _drive, preferLocal: false);

    public void OnNotification(EngineNotification notification)
    {
        // Connection problems arrive through the connection listener; the notice is still shown.
        _engine.Notices.RaiseVolume(notification);
        if (notification.Kind == EngineNotificationKind.VolumeLabelChanged
            && notification.Arguments.TryGetValue(FileSystemStringKeys.Arguments.Label, out string? label))
        {
            ThreadPool.QueueUserWorkItem(static state => state.drive.OnLabelChanged(state.label), (drive: _drive, label), preferLocal: false);
        }
    }
}
