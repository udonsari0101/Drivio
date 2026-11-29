using System.Globalization;
using Drivio.Core.Engine;
using Drivio.Core.Storage;
using Drivio.Ipc;
using Drivio.Ipc.Messages;
using Drivio.ShellExtension.Shell;

namespace Drivio.ShellExtension.Ui;

/// <summary>
/// The version history of a file (EXP-010): the versions newest first with time, size, author and state;
/// "save a copy" (with the storage's name template), "make current" (after a confirmation), "delete" and
/// the storage's own actions, each enabled from the version's action flags.
/// </summary>
internal sealed class RevisionsModel(string pipeName, string path) : ListWindowModel
{
    private const int DownloadId = 200;
    private const int RestoreId = 201;
    private const int DeleteId = 202;
    private const int CustomFirstId = 203;
    private const int MaxPages = 20;
    private RevisionSupport _support = new();
    private string _fileName = Path.GetFileName(path);

    /// <inheritdoc />
    public override string Title => Texts.Get(EngineStringKeys.Items.RevisionsTitle, "Version history - {0}", _fileName);

    /// <inheritdoc />
    public override IReadOnlyList<(string Header, int Width)> Columns { get; } =
    [
        (Texts.Get("ui.items.revisions.column.modified", "Modified"), 170),
        (Texts.Get("ui.items.revisions.column.size", "Size"), 100),
        (Texts.Get("ui.items.revisions.column.author", "Modified by"), 170),
        (string.Empty, 130),
    ];

    /// <inheritdoc />
    public override IReadOnlyList<ListButton> Buttons
    {
        get
        {
            var buttons = new List<ListButton>
            {
                new(DownloadId, Texts.Get("ui.items.revisions.save.as", "Save a copy…")),
                new(RestoreId, Texts.Get("ui.items.revisions.restore", "Make current")),
                new(DeleteId, Texts.Get("ui.common.delete", "Delete")),
            };
            for (int index = 0; index < _support.CustomActions.Count && index < 2; index++)
            {
                RevisionCustomAction action = _support.CustomActions[index];
                buttons.Add(new ListButton(CustomFirstId + index, Texts.Find(action.LabelKey) ?? action.Key));
            }

            return buttons;
        }
    }

    /// <summary>Loads the first page once before the window is built, so that the storage's own buttons are known.</summary>
    public void Prepare() => Load();

    /// <inheritdoc />
    public override (IReadOnlyList<ListRow> Rows, string? Status) Load()
    {
        var rows = new List<ListRow>();
        string? token = null;
        for (int page = 0; page < MaxPages; page++)
        {
            ShellCallResult<EngineResult<RevisionListing>> result = ShellPipeClient.Call(
                pipeName, ShellMethods.ListRevisions, new ListRevisionsRequest(path, token), ShellPipeClient.PlainCallTimeout);
            if (result.Value is not { } value || value.Error is not null || value.Value is not { } listing)
            {
                string error = result.Value?.Error is { } engineError ? VerbRunner.Describe(engineError) : VerbRunner.DescribeFailure(result.Failure, result.Error);
                return (rows, error);
            }

            _support = listing.Support;
            _fileName = listing.FileName;
            foreach (Revision revision in listing.Revisions)
            {
                rows.Add(new ListRow(
                [
                    revision.ModifiedUtc?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) ?? string.Empty,
                    revision.Size is { } size ? Sizes.Format(size) : string.Empty,
                    revision.Author ?? string.Empty,
                    revision.IsCurrent ? Texts.Get("ui.items.revisions.current", "Current version") : revision.Label ?? string.Empty,
                ], revision));
            }

            token = listing.ContinuationToken;
            if (token is null)
            {
                break;
            }
        }

        return (rows, rows.Count == 0 ? Texts.Get("ui.items.revisions.empty", "The storage keeps no earlier versions of this file.") : null);
    }

    /// <inheritdoc />
    public override bool IsEnabled(int buttonId, IReadOnlyList<ListRow> selected)
    {
        if (selected.Count != 1 || selected[0].Tag is not Revision revision)
        {
            return false;
        }

        RevisionActions allowed = revision.Actions & _support.Actions;
        return buttonId switch
        {
            DownloadId => (allowed & RevisionActions.Download) != 0,
            RestoreId => (allowed & RevisionActions.Restore) != 0 && !revision.IsCurrent,
            DeleteId => (allowed & RevisionActions.Delete) != 0,
            _ => buttonId - CustomFirstId < _support.CustomActions.Count && (revision.Actions & _support.CustomActions[buttonId - CustomFirstId].Flag) != 0,
        };
    }

    /// <inheritdoc />
    public override bool Run(int buttonId, IReadOnlyList<ListRow> selected, nint window, IShellUi ui)
    {
        var revision = (Revision)selected[0].Tag;
        RevisionActionRequest request;
        switch (buttonId)
        {
            case DownloadId:
                string? target = ui.ChooseSaveFile(window, _support.FormatDownloadName(_fileName, revision));
                if (target is null)
                {
                    return false;
                }

                request = new RevisionActionRequest { Path = path, Action = RevisionActionKind.Download, RevisionId = revision.Id, DestinationPath = target };
                break;
            case RestoreId:
                if (!ui.Confirm(window, Texts.Get(EngineStringKeys.Items.RevisionsConfirmRestore, "Make this version the current one?")))
                {
                    return false;
                }

                request = new RevisionActionRequest { Path = path, Action = RevisionActionKind.Restore, RevisionId = revision.Id };
                break;
            case DeleteId:
                if (!ui.Confirm(window, Texts.Get("ui.explorer.revisions.confirm.delete", "Delete this version?")))
                {
                    return false;
                }

                request = new RevisionActionRequest { Path = path, Action = RevisionActionKind.Delete, RevisionId = revision.Id };
                break;
            default:
                RevisionCustomAction action = _support.CustomActions[buttonId - CustomFirstId];
                request = new RevisionActionRequest { Path = path, Action = RevisionActionKind.Custom, RevisionId = revision.Id, CustomActionKey = action.Key };
                break;
        }

        ShellCallResult<ItemOperationResult> result;
        using (IOperationUi progress = ui.BeginOperation(window, ItemOperationKind.Download, path, request.DestinationPath))
        {
            result = ShellPipeClient.CallWithProgress(pipeName, ShellMethods.RunRevisionAction, request, progress.Report, () => progress.IsCancelled);
        }

        VerbRunner.ReportOperation(result, ui, window);
        return request.Action != RevisionActionKind.Download;
    }
}

/// <summary>The trash of a drive: name, original place, time of deletion and size; restore, delete for good, empty.</summary>
internal sealed class TrashModel(string pipeName, string path) : ListWindowModel
{
    private const int RestoreId = 200;
    private const int DeleteId = 201;
    private const int EmptyId = 202;
    private const int MaxPages = 20;
    private TrashActions _actions = TrashActions.List | TrashActions.Restore | TrashActions.DeleteItem | TrashActions.Empty;

    /// <inheritdoc />
    public override string Title => Texts.Get(EngineStringKeys.Items.TrashTitle, "Trash - {0}", path);

    /// <inheritdoc />
    public override bool MultipleSelection => true;

    /// <inheritdoc />
    public override IReadOnlyList<(string Header, int Width)> Columns { get; } =
    [
        (Texts.Get("ui.items.trash.column.name", "Name"), 200),
        (Texts.Get("ui.items.trash.column.location", "Original location"), 200),
        (Texts.Get("ui.items.trash.column.deleted", "Deleted"), 140),
        (Texts.Get("ui.items.trash.column.size", "Size"), 80),
    ];

    /// <inheritdoc />
    public override IReadOnlyList<ListButton> Buttons { get; } =
    [
        new(RestoreId, Texts.Get("ui.items.trash.restore", "Restore")),
        new(DeleteId, Texts.Get("ui.common.delete", "Delete")),
        new(EmptyId, Texts.Get(EngineStringKeys.Items.EmptyTrash, "Empty trash")),
    ];

    /// <inheritdoc />
    public override (IReadOnlyList<ListRow> Rows, string? Status) Load()
    {
        var rows = new List<ListRow>();
        string? token = null;
        for (int page = 0; page < MaxPages; page++)
        {
            ShellCallResult<EngineResult<TrashListing>> result = ShellPipeClient.Call(
                pipeName, ShellMethods.ListTrash, new TrashListRequest { Path = path, ContinuationToken = token }, ShellPipeClient.PlainCallTimeout);
            if (result.Value is not { } value || value.Error is not null || value.Value is not { } listing)
            {
                string error = result.Value?.Error is { } engineError ? VerbRunner.Describe(engineError) : VerbRunner.DescribeFailure(result.Failure, result.Error);
                return (rows, error);
            }

            _actions = listing.Actions;
            foreach (TrashItem item in listing.Items)
            {
                rows.Add(new ListRow(
                [
                    item.Name,
                    item.OriginalPath ?? string.Empty,
                    item.TrashedUtc?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) ?? string.Empty,
                    item.Size is { } size && !item.IsFolder ? Sizes.Format(size) : string.Empty,
                ], item));
            }

            token = listing.ContinuationToken;
            if (token is null)
            {
                break;
            }
        }

        return (rows, rows.Count == 0 ? Texts.Get("ui.items.trash.empty", "The trash is empty.") : null);
    }

    /// <inheritdoc />
    public override bool IsEnabled(int buttonId, IReadOnlyList<ListRow> selected) => buttonId switch
    {
        RestoreId => selected.Count > 0 && (_actions & TrashActions.Restore) != 0,
        DeleteId => selected.Count > 0 && (_actions & TrashActions.DeleteItem) != 0,
        EmptyId => (_actions & TrashActions.Empty) != 0,
        _ => false,
    };

    /// <inheritdoc />
    public override bool Run(int buttonId, IReadOnlyList<ListRow> selected, nint window, IShellUi ui)
    {
        TrashActionKind action = buttonId switch
        {
            RestoreId => TrashActionKind.Restore,
            DeleteId => TrashActionKind.Delete,
            _ => TrashActionKind.Empty,
        };

        if (action == TrashActionKind.Delete
            && !ui.Confirm(window, Texts.Get("ui.items.trash.delete.confirm", "Permanently delete the {0} selected items?", selected.Count)))
        {
            return false;
        }

        if (action == TrashActionKind.Empty
            && !ui.Confirm(window, Texts.Get("ui.items.trash.empty.confirm", "Permanently delete all {0} items in the trash of this storage?", "")))
        {
            return false;
        }

        var request = new TrashActionRequest
        {
            Path = path,
            Action = action,
            ItemIds = action == TrashActionKind.Empty ? [] : [.. selected.Select(row => ((TrashItem)row.Tag).Id)],
        };

        ShellCallResult<ItemOperationResult> result;
        using (IOperationUi progress = ui.BeginOperation(window, action == TrashActionKind.Restore ? ItemOperationKind.Move : ItemOperationKind.Delete, null, null))
        {
            result = ShellPipeClient.CallWithProgress(pipeName, ShellMethods.RunTrashAction, request, progress.Report, () => progress.IsCancelled);
        }

        VerbRunner.ReportOperation(result, ui, window);
        return true;
    }
}

/// <summary>Sizes for people.</summary>
internal static class Sizes
{
    /// <summary>Formats a size in bytes with the largest fitting unit.</summary>
    public static string Format(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? bytes.ToString("N0", CultureInfo.CurrentCulture) + " " + units[0]
            : value.ToString("0.#", CultureInfo.CurrentCulture) + " " + units[unit];
    }
}
