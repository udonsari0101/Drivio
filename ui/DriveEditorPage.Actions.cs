using Avalonia.Controls;
using Avalonia.Threading;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Localization;

namespace Drivio.Desktop;

internal sealed partial class DriveEditorPage
{
    private readonly Button _apply;
    private readonly Button _toggle;
    private DriveStatus? _editStatus;
    private bool _driveAvailable = true;
    private long _statusRevision;

    internal bool EditActionsForTest => _existing is not null && _apply.IsVisible && _toggle.IsVisible
        && _save.IsEnabled && !_apply.IsEnabled && _toggle.IsEnabled;

    private string ConnectedHint() => _owner.T("ui.driveform.connected.hint",
        _owner.U("Disconnect the drive to change its settings.", "설정을 변경하려면 드라이브 연결을 해제하십시오."));

    private void MarkChanged()
    {
        _changed = true;
        if (_existing is not null) UpdateEditButtons();
    }

    private void UpdateEditButtons()
    {
        bool edit = _existing is not null;
        bool idle = _operation is null;
        bool editable = idle && !ViewOnly && _driveAvailable;
        _connectionForm.IsEnabled = _mountForm.IsEnabled = _optionsForm.IsEnabled = editable;
        bool draftValid = !_changed || (editable && ReadDraft(out _, out _) is not null);
        _save.IsEnabled = idle && (!edit || !_changed || draftValid);
        _apply.IsVisible = _toggle.IsVisible = edit;
        _apply.IsEnabled = edit && editable && _changed && draftValid;
        if (!edit || _editStatus is not { } status) return;

        bool connected = status.State is DriveState.Connected or DriveState.Reconnecting;
        bool cancellable = !connected && status.AllowedCommands.HasFlag(DriveCommands.Cancel);
        string title = connected
            ? _owner.T(DriveStringKeys.Commands.Disconnect, _owner.U("Disconnect", "연결 해제"))
            : cancellable ? _owner.T("ui.common.cancel", _owner.U("Cancel", "취소"))
            : _owner.T(DriveStringKeys.Commands.Connect, _owner.U("Connect", "연결"));
        Ui.SetButton(_toggle, title);
        _toggle.IsEnabled = idle && _driveAvailable && (connected
            ? status.AllowedCommands.HasFlag(DriveCommands.Disconnect)
            : cancellable || (draftValid && status.AllowedCommands.HasFlag(DriveCommands.Connect)));
    }

    private async Task LoadEditStatusAsync()
    {
        if (_engine is null || _existing is null || _closed) return;
        long revision = _statusRevision;
        try
        {
            DriveSnapshot? snapshot = await _engine.Drives.GetDriveAsync(_existing.Id, _owner.LockToken);
            if (!_closed && revision == _statusRevision) UpdateEditStatus(snapshot?.Status);
        }
        catch (OperationCanceledException)
        {
            // The workspace was locked or closed.
        }
        catch (EngineException exception)
        {
            if (!_closed) ShowStatus(_owner.Localizer.GetText(exception.Error), StatusTone.Danger);
        }
    }

    private void HandleDriveChanged(object? sender, EngineEventArgs<DriveChange> args)
    {
        DriveChange change = args.Data;
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed || _existing is null) return;
            if (change.Kind == DriveChangeKind.Reset)
            {
                _ = LoadEditStatusAsync();
                return;
            }
            if (change.DriveId != _existing.Id) return;
            if (change.Kind == DriveChangeKind.Removed) UpdateEditStatus(null);
            else if (change.Drive is { } drive) UpdateEditStatus(drive.Status);
        });
    }

    private void UpdateEditStatus(DriveStatus? status)
    {
        _statusRevision++;
        bool wasLocked = ViewOnly;
        _driveAvailable = status is not null;
        _editStatus = status;
        if (status is null)
        {
            ShowStatus(_owner.U("This drive has been removed.", "이 드라이브가 삭제되었습니다."), StatusTone.Warning);
        }
        else if (_operation is null && wasLocked != ViewOnly)
        {
            ShowStatus(ViewOnly ? ConnectedHint() : null, StatusTone.Neutral);
        }
        ShowStep();
    }

    private async Task<DriveOperationResult> StoreAsync(DriveDraft draft, CancellationToken token)
    {
        IDriveManager drives = _engine!.Drives;
        if (_existing is null) return await drives.AddAsync(draft.Definition, draft.Secrets, null, token);

        // An explicit disconnect restores editability. Keep Refuse as a guard if another client reconnects the drive.
        DriveOperationResult outcome = await drives.UpdateAsync(draft.Definition with { ModifiedUtc = DateTimeOffset.UtcNow },
            draft.Secrets, null, token);
        if (!outcome.Succeeded || _closed) return outcome;
        _existing = outcome.Drive?.Definition ?? draft.Definition;
        if (outcome.Drive is { } stored) _editStatus = stored.Status;
        ClearSecrets();
        _changed = false;
        return outcome;
    }

    private async Task ToggleConnectionAsync()
    {
        if (_closed || _operation is not null || _existing is null || _editStatus is not { } status || !_toggle.IsEnabled) return;
        if (_engine is null)
        {
            ShowStatus(_owner.U("Demo preview: drive operations are disabled.", "데모 미리보기에서는 드라이브를 조작할 수 없습니다."), StatusTone.Neutral);
            return;
        }
        DriveState previous = status.State;
        Guid id = _existing.Id;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_owner.LockToken);
        _operation = operation;
        ShowStep();
        try
        {
            if (previous is DriveState.Connected or DriveState.Reconnecting)
            {
                await DisconnectEditDriveAsync(id, operation.Token);
            }
            else if (status.AllowedCommands.HasFlag(DriveCommands.Cancel))
            {
                EngineResult result = await _engine.Drives.CancelAsync(id, operation.Token);
                if (result.Error is { IsSilent: false } error) ShowStatus(ErrorText(error, null), StatusTone.Danger);
            }
            else
            {
                if (_changed && !await SaveBeforeConnectingAsync(operation.Token)) return;
                ShowStatus(_owner.T("drive.state.connecting", _owner.U("Connecting…", "연결 중…")), StatusTone.Busy);
                DriveOperationResult result = await _engine.Drives.ConnectAsync(id, DriveConnectOptions.Default, operation.Token);
                PresentConnectionResult(result);
            }
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            ShowStatus(_owner.T("status.cancelled", _owner.U("The operation was cancelled.", "작업이 취소되었습니다.")), StatusTone.Neutral);
        }
        catch (EngineException exception)
        {
            ShowStatus(_owner.Localizer.GetText(exception.Error), StatusTone.Danger);
        }
        catch (KeyFileException)
        {
            ShowStatus(_owner.U("Choose a readable local private-key file up to 64 KiB.", "읽을 수 있는 64 KiB 이하의 로컬 개인 키 파일을 선택하십시오."), StatusTone.Danger);
        }
        finally
        {
            _operation = null;
            if (!_closed)
            {
                ShowStep();
                _ = LoadEditStatusAsync();
            }
        }
    }

    private async Task<bool> SaveBeforeConnectingAsync(CancellationToken token)
    {
        _problems.Clear();
        if (ReadDraft(out string? invalid, out EditorStep? invalidStep) is not { } draft)
        {
            if (invalidStep is { } step) _problems.Add(step);
            ShowStatus(invalid, StatusTone.Danger);
            return false;
        }
        DriveOperationResult outcome = await StoreAsync(await AddKeyFileSecretsAsync(draft, token), token);
        if (!outcome.Succeeded)
        {
            MarkProblems(outcome.Validation);
            ShowStatus(ErrorText(outcome.Error, outcome.Validation), StatusTone.Danger);
        }
        return outcome.Succeeded;
    }

    private async Task DisconnectEditDriveAsync(Guid id, CancellationToken token)
    {
        IDriveManager drives = _engine!.Drives;
        DisconnectCheck check = await drives.CanDisconnectAsync([id], token);
        bool force = check.Drives.FirstOrDefault(item => item.DriveId == id) is { HasNoOpenFiles: false };
        if (force && !await ConfirmForcedDisconnectAsync(check.Drives.First(item => item.DriveId == id), token)) return;

        ShowStatus(_owner.T("drive.state.disconnecting", _owner.U("Disconnecting…", "연결 해제 중…")), StatusTone.Busy);
        DriveOperationResult result = await drives.DisconnectAsync(id, new DriveDisconnectOptions { Force = force }, token);
        if (!force && result is { Error.Kind: EngineErrorKind.DriveInUse, InUse: { } open })
        {
            if (!await ConfirmForcedDisconnectAsync(open, token))
            {
                ShowStatus(ConnectedHint(), StatusTone.Neutral);
                return;
            }
            result = await drives.DisconnectAsync(id, new DriveDisconnectOptions { Force = true }, token);
        }
        PresentConnectionResult(result);
    }

    private Task<bool> ConfirmForcedDisconnectAsync(DriveDisconnectCheck check, CancellationToken token)
    {
        var lines = new List<string> { check.Name };
        foreach (ProcessOpenFiles process in check.Processes)
        {
            string files = string.Join(", ", process.Files.Take(3).Select(file => file.WindowsPath ?? file.Path));
            lines.Add($"{process.ProcessName} ({process.ProcessId}) — {files}{(process.Files.Count > 3 ? "…" : string.Empty)}");
        }
        if (check.PendingUploads > 0)
            lines.Add(_owner.TF("ui.drives.disconnect.confirm.pending", _owner.U("{0} files are waiting to be uploaded.", "파일 {0}개가 업로드를 기다리고 있습니다."), check.PendingUploads));
        if (lines.Count == 1)
            lines.Add(_owner.U("The drive is still in use. Open files may become inaccessible if you disconnect anyway.",
                "드라이브를 사용 중입니다. 그래도 연결을 해제하면 열려 있는 파일에 접근하지 못할 수 있습니다."));
        return BasicDialog.ConfirmAsync(_owner,
            _owner.T("ui.drives.disconnect.confirm.title", _owner.U("Disconnect drive", "드라이브 연결 해제")),
            string.Join(Environment.NewLine, lines),
            _owner.T("ui.drives.disconnect.confirm.action", _owner.U("Disconnect anyway", "그래도 연결 해제")),
            token, StatusTone.Warning, safeDefault: true);
    }

    private void PresentConnectionResult(DriveOperationResult result)
    {
        if (_closed) return;
        if (result.Drive is { } drive) UpdateEditStatus(drive.Status);
        if (result.Error is { IsSilent: false } error)
            ShowStatus(ErrorText(error, result.Validation), StatusTone.Danger);
        else
            ShowStatus(ViewOnly ? ConnectedHint() : null, StatusTone.Neutral);
    }
}
