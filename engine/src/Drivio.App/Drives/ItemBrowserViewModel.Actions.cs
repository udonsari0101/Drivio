using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using CommunityToolkit.Mvvm.Input;
using Drivio.App.Shell.Dialogs;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Security;
using Drivio.Core.Storage;
using Drivio.Localization;

namespace Drivio.App.Drives;

internal sealed partial class ItemBrowserViewModel
{
    private CancellationToken ActionCancellationToken => _actionCancellation?.Token ?? CancellationToken.None;

    private IReadOnlyList<string> SelectedPathsOr(string fallback) => _selectedEntries.Count == 0
        ? [fallback] : [.. _selectedEntries.Select(entry => entry.Path)];

    [RelayCommand]
    private void CancelAction()
    {
        if (_actionCancellation is not { IsCancellationRequested: false } cancellation)
            return;

        CanCancelAction = false;
        ProgressText = _text[UiStringKeys.Dialog.ProgressCancelling];
        cancellation.Cancel();
    }

    [RelayCommand]
    private async Task RunActionAsync(ItemBrowserAction? action)
    {
        if (action is null || IsBusy || !Actions.Any(current => ReferenceEquals(current, action))
            || _session.Engine?.Items is not { } items)
            return;

        using var cancellation = new CancellationTokenSource();
        int actionRequest = _actionRequest;
        _actionCancellation = cancellation;
        int progressVersion = ++_progressVersion;
        _actionProgress = new ActionProgress(this, progressVersion);
        ProgressText = null;
        ProgressPercent = 0;
        IsProgressIndeterminate = true;
        CanCancelAction = true;
        IsActionRunning = true;
        IsBusy = true;
        bool reload = false;
        try
        {
            reload = action.Kind switch
            {
                ItemBrowserActionKind.Menu when action.MenuEntry is { } menu => await RunMenuAsync(items, menu).ConfigureAwait(true),
                ItemBrowserActionKind.TrashRestore => await RunTrashAsync(items, TrashActionKind.Restore).ConfigureAwait(true),
                ItemBrowserActionKind.TrashRestoreToFolder => await RunTrashAsync(items, TrashActionKind.Restore, elsewhere: true).ConfigureAwait(true),
                ItemBrowserActionKind.TrashDelete => await RunTrashAsync(items, TrashActionKind.Delete).ConfigureAwait(true),
                ItemBrowserActionKind.TrashEmpty => await RunTrashAsync(items, TrashActionKind.Empty).ConfigureAwait(true),
                ItemBrowserActionKind.RevisionDownload => await RunRevisionAsync(items, RevisionActionKind.Download).ConfigureAwait(true),
                ItemBrowserActionKind.RevisionRestore => await RunRevisionAsync(items, RevisionActionKind.Restore).ConfigureAwait(true),
                ItemBrowserActionKind.RevisionDelete => await RunRevisionAsync(items, RevisionActionKind.Delete).ConfigureAwait(true),
                ItemBrowserActionKind.RevisionDeleteAll => await RunRevisionAsync(items, RevisionActionKind.DeleteAll).ConfigureAwait(true),
                ItemBrowserActionKind.RevisionCustom when action.CustomAction is { } custom => await RunRevisionAsync(items, RevisionActionKind.Custom, custom.Key).ConfigureAwait(true),
                ItemBrowserActionKind.ObjectRetention => await ShowObjectRetentionAsync(items).ConfigureAwait(true),
                ItemBrowserActionKind.ShareLinkOptions when action.LinkOptions is { } support =>
                    await CreateShareLinkWithOptionsAsync(items, support).ConfigureAwait(true),
                ItemBrowserActionKind.ManageShareLinks => await ManageShareLinksAsync(items).ConfigureAwait(true),
                _ => false,
            };
        }
        catch (EngineException exception)
        {
            _session.ReportUnreachable(exception);
            StatusText = _text[UiStringKeys.Explorer.Unreachable];
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            StatusText = _text["error.engine.cancelled"];
        }
        finally
        {
            ++_progressVersion;
            _actionProgress = null;
            _actionCancellation = null;
            CanCancelAction = false;
            IsActionRunning = false;
            IsProgressIndeterminate = true;
            IsBusy = false;
        }

        if (reload)
            await ReloadAsync().ConfigureAwait(true);
        else if (actionRequest != _actionRequest)
            await LoadActionsAsync().ConfigureAwait(true);
    }

    private void UpdateActionProgress(int version, ItemOperationProgress progress)
    {
        if (version != _progressVersion || !IsActionRunning)
            return;

        long done = progress.BytesTotal > 0 ? progress.BytesDone : progress.ItemsDone;
        long total = progress.BytesTotal > 0 ? progress.BytesTotal : progress.ItemsTotal;
        IsProgressIndeterminate = total <= 0;
        ProgressPercent = total <= 0 ? 0 : (int)Math.Clamp(done * 100.0 / total, 0, 100);
        ProgressText = progress.ItemsTotal > 0
            ? _text.Format(UiStringKeys.Items.QuickProgress, progress.ItemsDone, progress.ItemsTotal)
            : progress.CurrentSource is { } source ? Path.GetFileName(source) : null;
    }

    private sealed class ActionProgress(ItemBrowserViewModel owner, int version) : IProgress<ItemOperationProgress>
    {
        public void Report(ItemOperationProgress value)
        {
            System.Windows.Threading.Dispatcher? dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is not null && !dispatcher.CheckAccess())
                _ = dispatcher.BeginInvoke(() => owner.UpdateActionProgress(version, value));
            else
                owner.UpdateActionProgress(version, value);
        }
    }

    private async Task<bool> RunMenuAsync(IDriveItemService items, ItemMenuEntry menu)
    {
        string path = SelectedEntry?.Path ?? CurrentPath;
        switch (menu.Verb)
        {
            case ItemMenuVerb.ViewTrash:
                Mode = ItemBrowserMode.Trash;
                return true;
            case ItemMenuVerb.ShowRevisions:
                _revisionPath = path;
                Mode = ItemBrowserMode.Revisions;
                return true;
            case ItemMenuVerb.RefreshFolder:
                return await ReportAsync(await items.RefreshFolderAsync(path, ActionCancellationToken).ConfigureAwait(true)).ConfigureAwait(true);
            case ItemMenuVerb.CopyLink:
            case ItemMenuVerb.OpenLink:
            {
                Uri? link = menu.Link;
                if (link is null)
                {
                    EngineResult<ItemLinks> result = await items.GetLinksAsync(path, ActionCancellationToken).ConfigureAwait(true);
                    if (!await ReportAsync(result.Error).ConfigureAwait(true))
                        return false;
                    link = result.Value?.WebUrl ?? (menu.Verb == ItemMenuVerb.CopyLink ? result.Value?.ShareLinks.FirstOrDefault()?.Url : null);
                }

                if (link is not { IsAbsoluteUri: true } || link.Scheme is not ("http" or "https"))
                {
                    StatusText = _text[UiStringKeys.Explorer.LinkNone];
                    return false;
                }

                if (menu.Verb == ItemMenuVerb.OpenLink)
                    _shell.OpenAddress(link);
                else
                    CopyShareLink(link, UiStringKeys.Items.LinkCopied);

                return false;
            }
            case ItemMenuVerb.CreateShareLink:
                return await CreateShareLinkAsync(items, path, null).ConfigureAwait(true);
            case ItemMenuVerb.QuickCopy:
            case ItemMenuVerb.QuickMove:
            case ItemMenuVerb.QuickDelete:
            case ItemMenuVerb.QuickDownload:
                return await RunQuickAsync(items, menu.Verb, path).ConfigureAwait(true);
            case ItemMenuVerb.EmptyTrash:
                return await RunTrashAsync(items, TrashActionKind.Empty).ConfigureAwait(true);
            case ItemMenuVerb.Lock:
                return await ReportAsync((await items.LockAsync(path, null, ActionCancellationToken).ConfigureAwait(true)).Error).ConfigureAwait(true);
            case ItemMenuVerb.Unlock:
                return await ReportAsync((await items.UnlockAsync(path, false, ActionCancellationToken).ConfigureAwait(true)).Error).ConfigureAwait(true);
            case ItemMenuVerb.CheckOut:
            case ItemMenuVerb.CheckIn:
            case ItemMenuVerb.UndoCheckOut:
            {
                CheckOutActionKind kind = menu.Verb switch
                {
                    ItemMenuVerb.CheckOut => CheckOutActionKind.CheckOut,
                    ItemMenuVerb.CheckIn => CheckOutActionKind.CheckIn,
                    _ => CheckOutActionKind.Undo,
                };
                return await ReportAsync((await items.RunCheckOutActionAsync(
                    new CheckOutActionRequest { Path = path, Action = kind }, ActionCancellationToken).ConfigureAwait(true)).Error).ConfigureAwait(true);
            }
            case ItemMenuVerb.ProviderCommand:
            case ItemMenuVerb.ProviderDownload:
                return await RunProviderCommandAsync(items, menu, path).ConfigureAwait(true);
            default:
                return false;
        }
    }

    private async Task<bool> ShowObjectRetentionAsync(IDriveItemService items)
    {
        string? path = Mode == ItemBrowserMode.Revisions ? _revisionPath : SelectedEntry?.Path;
        if (path is null)
            return false;

        string? versionId = Mode == ItemBrowserMode.Revisions ? (SelectedEntry?.Tag as Revision)?.Id : null;
        EngineResult<ObjectRetentionInfo> result = await items.GetObjectRetentionAsync(path, versionId, ActionCancellationToken).ConfigureAwait(true);
        if (!await ReportAsync(result.Error).ConfigureAwait(true) || result.Value is null)
            return false;

        await _dialogs.ShowMessageAsync(new MessageRequest
        {
            Title = _text[UiStringKeys.Items.ObjectRetentionTitle],
            Message = ObjectRetentionText.Format(result.Value, _text),
            Severity = DialogSeverity.Information,
        }).ConfigureAwait(true);
        return false;
    }

    private async Task<bool> RunQuickAsync(IDriveItemService items, ItemMenuVerb verb, string path)
    {
        IReadOnlyList<string> sources = SelectedPathsOr(path);
        ItemOperationKind kind = verb switch
        {
            ItemMenuVerb.QuickCopy => ItemOperationKind.Copy,
            ItemMenuVerb.QuickMove => ItemOperationKind.Move,
            ItemMenuVerb.QuickDelete => ItemOperationKind.Delete,
            _ => ItemOperationKind.Download,
        };
        if (kind == ItemOperationKind.Delete && !await _dialogs.ConfirmAsync(
                _text[EngineStringKeys.Items.QuickDelete], _text.Format(UiStringKeys.Items.QuickDeleteConfirm, sources.Count)).ConfigureAwait(true))
            return false;

        string? destination = kind == ItemOperationKind.Delete ? null : _dialogs.PickFolder(new FileDialogRequest
        {
            Title = _text[EngineStringKeys.MenuVerbTitle(verb) ?? EngineStringKeys.Items.QuickCopy],
            InitialDirectory = kind == ItemOperationKind.Download ? null : _root,
        });
        if (kind != ItemOperationKind.Delete && destination is null)
            return false;

        var token = ActionCancellationToken;
        if (kind is ItemOperationKind.Copy or ItemOperationKind.Move)
        {
            var current = _session.Drives.FirstOrDefault(drive => drive.Definition.Id == _driveId);
            if (current?.Status.Mount is null)
                return await ReportAsync(EngineError.Create(EngineErrorKind.NotConnected)).ConfigureAwait(true);
            if (current.Definition.Advanced.QuickOperationConflict == QuickOperationConflictPolicy.Ask)
                return await RunExplorerTransferAsync(items, kind, sources, destination!, token).ConfigureAwait(true);
        }

        var request = new ItemOperationRequest
        {
            Kind = kind,
            Sources = sources,
            Destination = destination,
        };
        ItemOperationResult result = await items.RunOperationAsync(request, _actionProgress, token).ConfigureAwait(true);
        if (result.State == ItemOperationState.Cancelled && result.Succeeded > 0)
            return true;
        return await ReportOperationAsync(result).ConfigureAwait(true);
    }

    // The app lock guards the item browser even though any process can use a mounted drive. Ask the
    // engine about the complete selection after the folder picker closes and before handing it to Windows.
    private async Task<bool> RunExplorerTransferAsync(IDriveItemService items, ItemOperationKind kind,
        IReadOnlyList<string> sources, string folder, CancellationToken token)
    {
        var invalid = EngineError.Create(EngineErrorKind.NotSupported, driveId: _driveId);
        if (_explorerTransfer is null || sources.Count == 0 || sources.Sum(path => (long)path.Length) + folder.Length > IDriveItemService.MaxPathListLength)
            return await ReportAsync(invalid).ConfigureAwait(true);

        string[] paths = [.. sources, folder];
        try
        {
            if (paths.Any(path => !Path.IsPathFullyQualified(path)))
                return await ReportAsync(invalid).ConfigureAwait(true);
            for (int i = 0; i < paths.Length; i++)
                paths[i] = Path.GetFullPath(paths[i]);
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException)
        {
            return await ReportAsync(invalid).ConfigureAwait(true);
        }

        ItemStateResult state = await items.GetStateAsync(new ItemStateRequest { Paths = paths, Parts = ItemStateParts.Basic }, token).ConfigureAwait(true);
        if (state.Error is { } errorResult)
            return await ReportAsync(errorResult).ConfigureAwait(true);
        if (state.Drive is not { } drive || drive.DriveId != _driveId || state.Items.Count != paths.Length
            || !drive.Roots.Any(root => string.Equals(Path.TrimEndingDirectorySeparator(root), Path.TrimEndingDirectorySeparator(_root), StringComparison.OrdinalIgnoreCase))
            || drive.IsReadOnly || !(kind == ItemOperationKind.Move ? drive.CanMove : drive.CanCopyInternal))
            return await ReportAsync(invalid).ConfigureAwait(true);
        for (int i = 0; i < paths.Length; i++)
        {
            ItemState entry = state.Items[i];
            if (entry.Error is { } error)
                return await ReportAsync(error).ConfigureAwait(true);
            if (!entry.Exists || !string.Equals(entry.Path, paths[i], StringComparison.Ordinal)
                || (i == paths.Length - 1 ? !entry.IsFolder : entry.IsRoot))
                return await ReportAsync(invalid).ConfigureAwait(true);
        }
        token.ThrowIfCancellationRequested();
        if (!AppLockPolicy.IsAllowed(_session.LockStatus.State, GuardedOperation.ItemOperations))
            return await ReportAsync(EngineError.Create(EngineErrorKind.AppLocked)).ConfigureAwait(true);
        if (drive.ConflictPolicy != QuickOperationConflictPolicy.Ask)
            return await ReportOperationAsync(await items.RunOperationAsync(new ItemOperationRequest
            {
                Kind = kind, Sources = paths[..^1], Destination = paths[^1],
            }, _actionProgress, token).ConfigureAwait(true)).ConfigureAwait(true);

        IReadOnlyList<string> remaining = paths[..^1];
        if (drive.CanDeferExplorerConflicts)
        {
            var completed = await items.RunOperationAsync(new ItemOperationRequest
            {
                Kind = kind, Sources = remaining, Destination = paths[^1],
                Conflict = BulkConflictPolicy.Skip, DeferExplorerConflicts = true,
            }, _actionProgress, token).ConfigureAwait(true);
            if (completed.Error is not null || completed.State != ItemOperationState.Completed)
                return await ReportOperationAsync(completed).ConfigureAwait(true);
            if (completed.Failed > 0)
                await ReportOperationAsync(completed).ConfigureAwait(true);
            var deferred = completed.GetExplorerSources(remaining);
            if (deferred is null)
                return await ReportAsync(invalid).ConfigureAwait(true);
            if (deferred.Count == 0)
                return true;
            token.ThrowIfCancellationRequested();
            var current = await items.GetStateAsync(new ItemStateRequest { Paths = [paths[^1]], Parts = ItemStateParts.Basic }, token).ConfigureAwait(true);
            if (current.Error is { } handoffError)
                return await ReportAsync(handoffError).ConfigureAwait(true);
            if (current.Drive?.DriveId != _driveId || current.Drive.IsReadOnly
                || current.Items.Count != 1 || current.Items[0] is not { Exists: true, IsFolder: true, Error: null })
                return await ReportAsync(invalid).ConfigureAwait(true);
            if (!AppLockPolicy.IsAllowed(_session.LockStatus.State, GuardedOperation.ItemOperations))
                return await ReportAsync(EngineError.Create(EngineErrorKind.AppLocked)).ConfigureAwait(true);
            remaining = deferred;
        }
        // Queue the remaining selection together for Windows' native comparison and conflict dialog.
        IsActionRunning = false;
        CanCancelAction = false;
        int hr = _explorerTransfer(kind, remaining, paths[^1]);
        if (hr < 0)
        {
            string message = Marshal.GetExceptionForHR(hr, new IntPtr(-1))?.Message ?? $"0x{hr:X8}";
            await _dialogs.ShowMessageAsync(new MessageRequest { Message = message, Severity = DialogSeverity.Error }).ConfigureAwait(true);
        }
        // An abort or error can follow a successful transfer of earlier items. Refresh the listing in all cases.
        return true;
    }

    private async Task<bool> RunTrashAsync(IDriveItemService items, TrashActionKind kind, bool elsewhere = false)
    {
        IReadOnlyList<TrashItem> selectedItems = [.. _selectedEntries.Select(entry => entry.Tag).OfType<TrashItem>()];
        if (kind != TrashActionKind.Empty && selectedItems.Count == 0)
            return false;

        string? restoreTo = elsewhere ? _dialogs.PickFolder(new FileDialogRequest
        {
            Title = _text[UiStringKeys.Items.TrashRestoreToFolder],
            InitialDirectory = _root,
        }) : null;
        if (elsewhere && restoreTo is null)
            return false;
        if (kind is TrashActionKind.Delete or TrashActionKind.Empty)
        {
            string key = kind == TrashActionKind.Empty ? UiStringKeys.Items.TrashEmptyConfirm : UiStringKeys.Items.TrashDeleteConfirm;
            int count = Entries.Count;
            if (kind == TrashActionKind.Empty && Mode != ItemBrowserMode.Trash)
            {
                EngineResult<TrashListing> listed = await items.ListTrashAsync(new TrashListRequest { Path = _root }, ActionCancellationToken).ConfigureAwait(true);
                if (!await ReportAsync(listed.Error).ConfigureAwait(true))
                    return false;
                count = listed.Value?.Items.Count ?? 0;
            }

            if (!await _dialogs.ConfirmAsync(_text.Format(EngineStringKeys.Items.TrashTitle, _driveName),
                    _text.Format(key, kind == TrashActionKind.Empty ? count : selectedItems.Count)).ConfigureAwait(true))
                return false;
        }

        ItemOperationResult result = await items.RunTrashActionAsync(new TrashActionRequest
        {
            Path = _root,
            Action = kind,
            ItemIds = kind == TrashActionKind.Empty ? [] : [.. selectedItems.Select(item => item.Id)],
            RestoreTo = restoreTo,
        }, _actionProgress, ActionCancellationToken).ConfigureAwait(true);
        return await ReportOperationAsync(result).ConfigureAwait(true);
    }

    private async Task<bool> RunRevisionAsync(IDriveItemService items, RevisionActionKind kind, string? customKey = null)
    {
        Revision? revision = SelectedEntry?.Tag as Revision;
        string? path = _revisionPath;
        if (kind != RevisionActionKind.DeleteAll && revision is null || path is null)
            return false;
        if (kind is RevisionActionKind.Restore or RevisionActionKind.Delete or RevisionActionKind.DeleteAll)
        {
            string question = _text[kind switch
            {
                RevisionActionKind.Restore => EngineStringKeys.Items.RevisionsConfirmRestore,
                RevisionActionKind.DeleteAll => UiStringKeys.Items.RevisionsDeleteEarlierConfirm,
                _ => UiStringKeys.Explorer.RevisionsConfirmDelete,
            }];
            if (!await _dialogs.ConfirmAsync(Title, question).ConfigureAwait(true))
                return false;
        }

        string? destination = kind == RevisionActionKind.Download
            ? _dialogs.PickSaveFile(new FileDialogRequest
            {
                Title = _text[UiStringKeys.Items.RevisionsSaveAs],
                FileName = _revisionSupport.FormatDownloadName(Path.GetFileName(path), revision!),
            })
            : null;
        if (kind == RevisionActionKind.Download && destination is null)
            return false;

        ItemOperationResult result = await items.RunRevisionActionAsync(new RevisionActionRequest
        {
            Path = path,
            Action = kind,
            RevisionId = kind == RevisionActionKind.DeleteAll ? null : revision?.Id,
            DestinationPath = destination,
            CustomActionKey = customKey,
        }, _actionProgress, ActionCancellationToken).ConfigureAwait(true);
        bool succeeded = await ReportOperationAsync(result).ConfigureAwait(true);
        return kind != RevisionActionKind.Download && succeeded;
    }

    private async Task<bool> RunProviderCommandAsync(IDriveItemService items, ItemMenuEntry menu, string path)
    {
        if (menu.CommandKey is null)
            return false;
        IReadOnlyList<string> paths = SelectedPathsOr(path);
        CommandPromptAnswer? answer = null;
        if (menu.Prompt is { } prompt)
        {
            answer = await AskPromptAsync(prompt).ConfigureAwait(true);
            if (answer is null)
                return false;
        }

        string? destination = menu.Verb == ItemMenuVerb.ProviderDownload
            ? _dialogs.PickSaveFile(new FileDialogRequest
            {
                Title = menu.Title ?? (menu.TitleKey is { } key ? _text[key] : menu.CommandKey),
                FileName = menu.SuggestedFileName,
            })
            : null;
        if (menu.Verb == ItemMenuVerb.ProviderDownload && destination is null)
            return false;

        ItemCommandResult result = await items.InvokeCommandAsync(new ItemCommandRequest
        {
            CommandKey = menu.CommandKey,
            Parameter = menu.Parameter,
            Paths = paths,
            Answer = answer,
            DestinationPath = destination,
        }, _actionProgress, ActionCancellationToken).ConfigureAwait(true);
        if (!await ReportAsync(result.Error).ConfigureAwait(true))
            return false;
        if (result.Link is { IsAbsoluteUri: true } link && link.Scheme is "http" or "https")
            Clipboard.SetText(link.AbsoluteUri);
        StatusText = result.Message ?? (result.MessageKey is { } messageKey ? _text[messageKey] : result.SavedPath);
        return result.ChangedFolders.Count > 0;
    }

    private async Task<CommandPromptAnswer?> AskPromptAsync(ProviderCommandPrompt prompt)
    {
        string title = _text[prompt.TitleKey];
        string message = _text[prompt.MessageKey];
        if (prompt.Style is CommandPromptStyle.Text or CommandPromptStyle.TextWithCheckBox)
        {
            // The dedicated prompt window is used when a checkbox or input rules are required.
            return ItemCommandPromptDialog.Show(prompt, _text);
        }

        var request = new MessageRequest
        {
            Title = title,
            Message = message,
            Severity = DialogSeverity.Question,
            PrimaryText = prompt.Style == CommandPromptStyle.OkCancel ? _text[UiStringKeys.Common.Ok] : _text[UiStringKeys.Common.Yes],
            SecondaryText = prompt.Style == CommandPromptStyle.OkCancel ? _text[UiStringKeys.Common.Cancel] : _text[UiStringKeys.Common.No],
            Auxiliary1Text = prompt.Style == CommandPromptStyle.YesNoCancel ? _text[UiStringKeys.Common.Cancel] : null,
            CancelButton = prompt.Style == CommandPromptStyle.YesNoCancel ? DialogButton.Auxiliary1 : DialogButton.Secondary,
            DefaultButton = prompt.DefaultButton switch
            {
                CommandPromptButton.No when prompt.Style != CommandPromptStyle.OkCancel => DialogButton.Secondary,
                CommandPromptButton.Cancel when prompt.Style == CommandPromptStyle.YesNoCancel => DialogButton.Auxiliary1,
                CommandPromptButton.Cancel when prompt.Style == CommandPromptStyle.OkCancel => DialogButton.Secondary,
                _ => DialogButton.Primary,
            },
        };
        DialogButton button = await _dialogs.ShowMessageAsync(request).ConfigureAwait(true);
        return button switch
        {
            DialogButton.Primary => new CommandPromptAnswer(prompt.Style == CommandPromptStyle.OkCancel ? CommandPromptButton.Ok : CommandPromptButton.Yes),
            DialogButton.Secondary when prompt.Style != CommandPromptStyle.OkCancel => new CommandPromptAnswer(CommandPromptButton.No),
            _ => null,
        };
    }

    private async Task<bool> ReportOperationAsync(ItemOperationResult result)
    {
        if (result.State == ItemOperationState.Cancelled)
            return false;
        if (!await ReportAsync(result.Error).ConfigureAwait(true))
            return false;
        if (result.Failed > 0)
        {
            string message = _text.Format(UiStringKeys.Explorer.OperationSummary,
                result.Succeeded, result.Total, result.Failed, result.Skipped);
            await _dialogs.ShowMessageAsync(new MessageRequest { Message = message, Severity = DialogSeverity.Warning }).ConfigureAwait(true);
            return result.Succeeded > 0;
        }

        StatusText = result.Message ?? result.SavedPath;
        return result.IsCompleteSuccess;
    }

    private async Task<bool> ReportAsync(EngineResult result) => await ReportAsync(result.Error).ConfigureAwait(true);

    private async Task<bool> ReportAsync(Drivio.Core.Drives.EngineError? error)
    {
        if (error is null)
            return true;
        StatusText = _text.GetText(error);
        if (!error.IsSilent)
            await _dialogs.ShowMessageAsync(new MessageRequest { Message = StatusText, Severity = DialogSeverity.Error }).ConfigureAwait(true);
        return false;
    }
}
