using Drivio.Localization;

namespace Drivio.Desktop;

internal sealed partial class MainWindow
{
    internal Task RunPageOperationAsync(Func<CancellationToken, Task> action, string label) =>
        IsLocked ? Task.CompletedTask : RunAsync(action, label);

    internal void ShowOperationError(string message) => SetMessage(message, error: true);

    internal void ShowOperationProgress(string message) => SetMessage(message, canCancel: true, busy: true);

    internal string GetDriveDisplayName(Guid id) =>
        _drives.FirstOrDefault(drive => drive.Definition.Id == id)?.Definition.Name
        ?? T(UiStringKeys.Common.Unknown, U("Unknown", "알 수 없음"));

    internal Task RefreshPageOperationStateAsync() => IsLocked ? Task.CompletedTask : RefreshAsync(_lifetime.Token);

    private void RenderPendingUploads(bool locked, bool idle)
    {
        int pending = locked ? 0 : _drives.Sum(drive => drive.Status.Transfers.PendingUploads);
        StatusUploads.IsVisible = pending > 0;
        StatusUploads.IsEnabled = idle && pending > 0;
        if (pending > 0)
            Ui.SetButton(StatusUploads, TF(UiStringKeys.Navigation.StatusUploads,
                U("{0} uploads pending", "업로드 {0}개 대기 중"), pending));
    }

    private void ShowPendingUploads()
    {
        if (!Idle || IsLocked) return;
        ShowPage(Page.Activity);
        if (_page == Page.Activity) _activityPage.ShowPendingUploads();
    }
}
