using System.Text;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Storage;
using Drivio.Ipc;
using Drivio.Ipc.Messages;
using Drivio.ShellExtension.Interop;

namespace Drivio.ShellExtension.Shell;

/// <summary>
/// Carries out the entry the user chose (EXP-004, EXP-006, EXP-008, EXP-009): asks what has to be asked,
/// sends the request on the drive's pipe, shows progress with cancel, and reports the outcome. Runs on the
/// calling thread; the handlers call it on a thread of their own so that Explorer is never held up.
/// </summary>
internal static class VerbRunner
{
    /// <summary>The most failed items an outcome lists by name.</summary>
    private const int MaxListedFailures = 10;

    /// <summary>Runs an entry.</summary>
    /// <param name="item">The entry.</param>
    /// <param name="selection">The selection it was chosen for.</param>
    /// <param name="owner">The window that owns dialogs.</param>
    /// <param name="ui">The user interface.</param>
    /// <returns><see cref="Win32.S_OK"/> when the entry ran (or the user cancelled a question); a failure code otherwise.</returns>
    public static int Run(MenuItem item, Selection selection, nint owner, IShellUi ui)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(ui);
        if (item.Operation is { } builtin)
        {
            return RunOperation(builtin, selection, owner, ui);
        }

        string pipe = selection.PipeName;
        string path = selection.Items.Count > 0 ? selection.Items[0] : selection.Folder ?? string.Empty;
        string folder = selection.Mode == SelectionMode.Background || selection.Items.Count == 0 ? selection.Folder ?? path : path;
        ItemMenuEntry? entry = item.Entry;
        switch (item.Verb)
        {
            case ItemMenuVerb.QuickDelete:
                return RunOperation(ItemOperationKind.Delete, selection, owner, ui);
            case ItemMenuVerb.QuickDownload:
                return RunOperation(ItemOperationKind.Download, selection, owner, ui);
            case ItemMenuVerb.RefreshFolder:
            {
                ShellCallResult<EngineResult> result = ShellPipeClient.Call(pipe, ShellMethods.RefreshFolder, new PathRequest(folder), ShellPipeClient.PlainCallTimeout);
                if (Report(result, ui, owner, value => value.Error))
                {
                    ui.FolderChanged(folder);
                    return Win32.S_OK;
                }

                return Win32.E_FAIL;
            }

            case ItemMenuVerb.ViewTrash:
                ui.ShowTrash(owner, pipe, folder);
                return Win32.S_OK;
            case ItemMenuVerb.EmptyTrash:
                return EmptyTrash(pipe, folder, owner, ui);
            case ItemMenuVerb.ShowRevisions:
                ui.ShowRevisions(owner, pipe, path);
                return Win32.S_OK;
            case ItemMenuVerb.CopyLink:
            case ItemMenuVerb.OpenLink:
                return RunLink(item.Verb, entry, pipe, path, owner, ui);
            case ItemMenuVerb.CreateShareLink:
            {
                ShellCallResult<EngineResult<ShareLink>> result = ShellPipeClient.Call(pipe, ShellMethods.CreateShareLink, new CreateShareLinkRequest(path), ShellPipeClient.PlainCallTimeout);
                if (!Report(result, ui, owner, value => value.Error) || result.Value!.Value is not { } link)
                {
                    return Win32.E_FAIL;
                }

                ui.CopyText(owner, link.Url.AbsoluteUri);
                ui.ShowInformation(owner, Texts.Get("ui.items.link.created", "The share link was created.") + Environment.NewLine + link.Url.AbsoluteUri);
                return Win32.S_OK;
            }

            case ItemMenuVerb.Lock:
                return Simple(ShellPipeClient.Call(pipe, ShellMethods.Lock, new LockItemRequest(path), ShellPipeClient.PlainCallTimeout), ui, owner, value => value.Error, folder);
            case ItemMenuVerb.Unlock:
                return Simple(ShellPipeClient.Call(pipe, ShellMethods.Unlock, new UnlockItemRequest(path), ShellPipeClient.PlainCallTimeout), ui, owner, value => value.Error, folder);
            case ItemMenuVerb.CheckOut:
            case ItemMenuVerb.CheckIn:
            case ItemMenuVerb.UndoCheckOut:
            {
                CheckOutActionKind action = item.Verb switch
                {
                    ItemMenuVerb.CheckOut => CheckOutActionKind.CheckOut,
                    ItemMenuVerb.CheckIn => CheckOutActionKind.CheckIn,
                    _ => CheckOutActionKind.Undo,
                };
                return Simple(
                    ShellPipeClient.Call(pipe, ShellMethods.RunCheckOutAction, new CheckOutActionRequest { Path = path, Action = action }, ShellPipeClient.PlainCallTimeout),
                    ui, owner, value => value.Error, folder);
            }

            case ItemMenuVerb.ProviderCommand:
            case ItemMenuVerb.ProviderDownload:
                return entry is null ? Win32.E_INVALIDARG : RunCommand(entry, selection, owner, ui);
            case ItemMenuVerb.DisconnectDrive:
                return Simple(ShellPipeClient.Call(pipe, ShellMethods.DisconnectDrive, new ShellDisconnectRequest(), ShellPipeClient.PlainCallTimeout), ui, owner, value => value.Error, null);
            case ItemMenuVerb.ConnectDrive:
                return Simple(ShellPipeClient.Call(pipe, ShellMethods.ConnectDrive, new ShellConnectRequest(), ShellPipeClient.PlainCallTimeout), ui, owner, value => value.Error, null);
            default:
                return Win32.E_INVALIDARG;
        }
    }

    /// <summary>Runs a quick copy, move, delete, download or upload with the progress dialog (EXP-006, EXP-008).</summary>
    public static int RunOperation(ItemOperationKind kind, Selection selection, nint owner, IShellUi ui)
    {
        IReadOnlyList<string> sources = selection.Items;
        string? destination = kind switch
        {
            ItemOperationKind.Delete => null,
            ItemOperationKind.Download when selection.Mode != SelectionMode.DragDrop => ui.ChooseFolder(owner),
            _ => selection.Folder,
        };

        if (kind != ItemOperationKind.Delete && destination is null)
        {
            return Win32.S_OK; // The user cancelled the choice of the target folder.
        }

        if (sources.Count > 0 && destination is not null && MenuModel.UsesExplorerTransfer(selection, kind))
            return TransferWithExplorer(ui, owner, kind, sources, destination);

        if (sources.Count == 0 || !MenuModel.FitsOneRequest([.. sources, destination ?? string.Empty]))
        {
            ui.ShowError(owner, Texts.Get(EngineStringKeys.Items.TooManyItems, "Too many items are selected for one operation."));
            return Win32.E_FAIL;
        }

        if (kind == ItemOperationKind.Delete
            && !ui.Confirm(owner, Texts.Get("ui.items.quick.delete.confirm", "Delete the {0} selected items in the storage?", sources.Count)))
        {
            return Win32.S_OK;
        }

        bool interactive = kind is ItemOperationKind.Copy or ItemOperationKind.Move
            && selection.Marker.Capabilities.CanDeferExplorerConflicts
            && selection.Marker.Capabilities.ConflictPolicy == QuickOperationConflictPolicy.Ask;
        var request = new ItemOperationRequest
        {
            DeferExplorerConflicts = interactive,
            Conflict = interactive ? BulkConflictPolicy.Skip : null,
            Kind = kind,
            Sources = sources,
            Destination = destination,
            Origin = DriveCommandOrigin.Shell,
        };

        ShellCallResult<ItemOperationResult> result;
        bool cancelled;
        using (IOperationUi progress = ui.BeginOperation(owner, kind, sources[0], destination))
        {
            result = ShellPipeClient.CallWithProgress(selection.PipeName, ShellMethods.RunOperation, request, progress.Report, () => progress.IsCancelled);
            cancelled = progress.IsCancelled;
        }

        foreach (string changed in ChangedFolders(kind, sources, destination))
        {
            ui.FolderChanged(changed);
        }

        int status = ReportOperation(result, ui, owner);
        if (!interactive || cancelled || result.Failure != ShellCallFailure.None || result.Value is not { State: ItemOperationState.Completed, Error: null } completed)
            return status;
        var remaining = completed.GetExplorerSources(sources);
        if (remaining is null)
        {
            ui.ShowError(owner, DescribeFailure(ShellCallFailure.Broken, null));
            return Win32.E_FAIL;
        }
        if (remaining.Count == 0)
            return status;
        var current = MarkerReader.Read(destination, refresh: true);
        if (current?.DriveId != selection.Marker.DriveId || current.PipeName != selection.PipeName)
        {
            ui.ShowError(owner, DescribeFailure(ShellCallFailure.Unreachable, null));
            return Win32.E_FAIL;
        }
        int native = TransferWithExplorer(ui, owner, kind, remaining, destination!);
        return native == Win32.S_OK ? status : native;
    }

    private static int TransferWithExplorer(IShellUi ui, nint owner, ItemOperationKind kind, IReadOnlyList<string> sources, string destination)
    {
        int hr = ui.TransferWithExplorer(owner, kind, sources, destination);
        if (hr < 0)
            ui.ShowError(owner, Texts.Get("ui.explorer.failed", "The action could not be completed ({0}).", $"0x{hr:X8}"));
        return hr;
    }

    /// <summary>Shows the outcome of an operation: nothing when everything went well or the user cancelled, otherwise the failure or a summary with the failed items.</summary>
    internal static int ReportOperation(ShellCallResult<ItemOperationResult> result, IShellUi ui, nint owner)
    {
        if (result.Failure == ShellCallFailure.Cancelled)
        {
            return Win32.S_OK;
        }

        if (result.Value is not { } value)
        {
            ui.ShowError(owner, DescribeFailure(result.Failure, result.Error));
            return Win32.E_FAIL;
        }

        if (value.State == ItemOperationState.Cancelled)
        {
            return Win32.S_OK;
        }

        if (value.Error is { } error)
        {
            ui.ShowError(owner, Describe(error));
            return Win32.E_FAIL;
        }

        if (value.Failed > 0)
        {
            var text = new StringBuilder(Texts.Get(
                "ui.explorer.operation.summary",
                "{0} of {1} items were processed; {2} failed, {3} were skipped.",
                value.Succeeded, value.Total, value.Failed, value.Skipped));
            foreach (ItemFailure failure in value.Failures.Take(MaxListedFailures))
            {
                text.AppendLine().Append(Path.GetFileName(failure.Path.TrimEnd('\\'))).Append(": ").Append(Describe(failure.Error));
            }

            ui.ShowError(owner, text.ToString());
            return Win32.S_FALSE;
        }

        if (!string.IsNullOrEmpty(value.Message))
        {
            ui.ShowInformation(owner, value.Message);
        }

        return Win32.S_OK;
    }

    private static IEnumerable<string> ChangedFolders(ItemOperationKind kind, IReadOnlyList<string> sources, string? destination)
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (destination is not null && kind != ItemOperationKind.Delete)
        {
            folders.Add(destination);
        }

        if (kind is ItemOperationKind.Move or ItemOperationKind.Delete)
        {
            foreach (string source in sources)
            {
                if (ShellPath.Parent(source) is { } parent)
                {
                    folders.Add(parent);
                }
            }
        }

        return folders;
    }

    private static int EmptyTrash(string pipe, string folder, nint owner, IShellUi ui)
    {
        ShellCallResult<EngineResult<TrashListing>> listing = ShellPipeClient.Call(pipe, ShellMethods.ListTrash, new TrashListRequest { Path = folder }, ShellPipeClient.PlainCallTimeout);
        string count = listing.Value?.Value is { } page
            ? page.Items.Count.ToString(System.Globalization.CultureInfo.CurrentCulture) + (page.ContinuationToken is null ? string.Empty : "+")
            : "?";
        if (!ui.Confirm(owner, Texts.Get("ui.items.trash.empty.confirm", "Permanently delete all {0} items in the trash of this storage?", count)))
        {
            return Win32.S_OK;
        }

        ShellCallResult<ItemOperationResult> result;
        using (IOperationUi progress = ui.BeginOperation(owner, ItemOperationKind.Delete, null, null))
        {
            result = ShellPipeClient.CallWithProgress(
                pipe, ShellMethods.RunTrashAction, new TrashActionRequest { Path = folder, Action = TrashActionKind.Empty }, progress.Report, () => progress.IsCancelled);
        }

        return ReportOperation(result, ui, owner);
    }

    private static int RunLink(ItemMenuVerb verb, ItemMenuEntry? entry, string pipe, string path, nint owner, IShellUi ui)
    {
        Uri? link = entry?.Link;
        if (link is null)
        {
            ShellCallResult<EngineResult<ItemLinks>> result = ShellPipeClient.Call(pipe, ShellMethods.GetLinks, new PathRequest(path), ShellPipeClient.PlainCallTimeout);
            if (!Report(result, ui, owner, value => value.Error))
            {
                return Win32.E_FAIL;
            }

            ItemLinks? links = result.Value!.Value;
            link = links?.WebUrl ?? (verb == ItemMenuVerb.CopyLink ? links?.ShareLinks.FirstOrDefault()?.Url : null);
        }

        if (link is null || !link.IsAbsoluteUri || link.Scheme is not ("https" or "http"))
        {
            ui.ShowError(owner, Texts.Get("ui.explorer.link.none", "The storage has no web address for this item."));
            return Win32.E_FAIL;
        }

        if (verb == ItemMenuVerb.CopyLink)
        {
            return ui.CopyText(owner, link.AbsoluteUri) ? Win32.S_OK : Win32.E_FAIL;
        }

        ui.OpenUrl(owner, link);
        return Win32.S_OK;
    }

    private static int RunCommand(ItemMenuEntry entry, Selection selection, nint owner, IShellUi ui)
    {
        CommandPromptAnswer? answer = null;
        if (entry.Prompt is { } prompt)
        {
            answer = ui.AskPrompt(owner, prompt);
            if (answer is null || answer.Button == CommandPromptButton.Cancel)
            {
                return Win32.S_OK;
            }
        }

        string? destination = null;
        if (entry.Verb == ItemMenuVerb.ProviderDownload)
        {
            destination = ui.ChooseSaveFile(owner, entry.SuggestedFileName ?? Path.GetFileName(selection.Items.FirstOrDefault() ?? "download"));
            if (destination is null)
            {
                return Win32.S_OK;
            }
        }

        IReadOnlyList<string> paths = selection.Items.Count > 0 ? selection.Items : [selection.Folder ?? string.Empty];
        var request = new ItemCommandRequest
        {
            CommandKey = entry.CommandKey ?? string.Empty,
            Parameter = entry.Parameter,
            Paths = paths,
            Answer = answer,
            DestinationPath = destination,
        };

        ShellCallResult<ItemCommandResult> result;
        if (entry.Execution == CommandExecution.WithProgress || destination is not null)
        {
            using IOperationUi progress = ui.BeginOperation(owner, ItemOperationKind.Download, paths[0], destination);
            result = ShellPipeClient.CallWithProgress(selection.PipeName, ShellMethods.InvokeCommand, request, progress.Report, () => progress.IsCancelled);
        }
        else
        {
            result = ShellPipeClient.Call(selection.PipeName, ShellMethods.InvokeCommand, request, ShellPipeClient.PlainCallTimeout);
        }

        if (!Report(result, ui, owner, value => value.Error))
        {
            return result.Failure == ShellCallFailure.Cancelled ? Win32.S_OK : Win32.E_FAIL;
        }

        ItemCommandResult value = result.Value!;
        foreach (string changed in value.ChangedFolders)
        {
            ui.FolderChanged(changed);
        }

        string? message = value.Message ?? (value.MessageKey is { } key ? Texts.Find(key) : null);
        if (value.Link is { } link && link.IsAbsoluteUri)
        {
            ui.CopyText(owner, link.AbsoluteUri);
            message = (message is null ? string.Empty : message + Environment.NewLine)
                + Texts.Get("ui.items.link.copied", "The link was copied to the clipboard.") + Environment.NewLine + link.AbsoluteUri;
        }

        if (!string.IsNullOrEmpty(message))
        {
            ui.ShowInformation(owner, message);
        }

        return Win32.S_OK;
    }

    private static int Simple<T>(ShellCallResult<T> result, IShellUi ui, nint owner, Func<T, EngineError?> errorOf, string? changedFolder)
        where T : class
    {
        if (!Report(result, ui, owner, errorOf))
        {
            return result.Failure == ShellCallFailure.Cancelled ? Win32.S_OK : Win32.E_FAIL;
        }

        if (changedFolder is not null)
        {
            ui.FolderChanged(ShellPath.Parent(changedFolder) ?? changedFolder);
        }

        return Win32.S_OK;
    }

    /// <summary>Shows the failure of a call, if any.</summary>
    /// <returns>True when the call succeeded.</returns>
    private static bool Report<T>(ShellCallResult<T> result, IShellUi ui, nint owner, Func<T, EngineError?> errorOf)
        where T : class
    {
        if (result.Value is { } value)
        {
            if (errorOf(value) is { } error)
            {
                ui.ShowError(owner, Describe(error));
                return false;
            }

            return true;
        }

        if (result.Failure != ShellCallFailure.Cancelled)
        {
            ui.ShowError(owner, DescribeFailure(result.Failure, result.Error));
        }

        return false;
    }

    /// <summary>The text of an engine error in the user's language.</summary>
    public static string Describe(EngineError error)
    {
        object?[] arguments = [.. error.Arguments];
        string? template = Texts.Find(error.MessageKey);
        if (template is not null)
        {
            return Texts.Format(template, arguments);
        }

        return string.IsNullOrWhiteSpace(error.Message)
            ? Texts.Get("ui.explorer.failed", "The action could not be completed ({0}).", error.Kind)
            : error.Message;
    }

    /// <summary>The text of a call that produced no answer.</summary>
    public static string DescribeFailure(ShellCallFailure failure, IpcError? error)
    {
        if (error is not null)
        {
            if (error.EngineError is { } engineError)
            {
                return Describe(engineError);
            }

            return Texts.Find(error.MessageKey) is { } template
                ? Texts.Format(template, [.. error.Arguments])
                : Texts.Get("ui.explorer.failed", "The action could not be completed ({0}).", error.Code);
        }

        return failure switch
        {
            ShellCallFailure.Unreachable => Texts.Get("ui.explorer.unreachable", "The drive does not answer. It may have been disconnected."),
            ShellCallFailure.TimedOut => Texts.Get("ui.explorer.timed.out", "The drive did not answer in time."),
            _ => Texts.Get("ui.explorer.broken", "The connection to the drive was lost."),
        };
    }
}
