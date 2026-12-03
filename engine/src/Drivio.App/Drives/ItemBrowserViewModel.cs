using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Drivio.App.Engine;
using Drivio.App.Shell.Dialogs;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Storage;
using Drivio.Localization;

namespace Drivio.App.Drives;

internal enum ItemBrowserMode { Files, Trash, Revisions }

internal enum ItemBrowserActionKind
{
    Menu, TrashRestore, TrashRestoreToFolder, TrashDelete, TrashEmpty,
    RevisionDownload, RevisionRestore, RevisionDelete, RevisionDeleteAll, RevisionCustom, ObjectRetention,
    ShareLinkOptions, ManageShareLinks,
}

internal sealed record ItemBrowserEntry(string Name, string Detail, string Path, bool IsFolder, object? Tag = null)
{
    public string? DateText { get; init; }
    public string? SizeText { get; init; }
    public string? RevisionStatus { get; init; }
}

internal sealed record ItemBrowserColumn(string Title, string Member, int Width);

internal sealed record ItemBrowserAction(string Title, ItemBrowserActionKind Kind, ItemMenuEntry? MenuEntry = null,
    RevisionCustomAction? CustomAction = null, ShareLinkSupport? LinkOptions = null);

/// <summary>Lists the mounted file-system view. The item service has no directory enumeration API.</summary>
internal interface IItemBrowserFileSource
{
    Task<IReadOnlyList<ItemBrowserEntry>> ListAsync(string folder, CancellationToken cancellationToken);
}

internal sealed class MountedItemBrowserFileSource : IItemBrowserFileSource
{
    public Task<IReadOnlyList<ItemBrowserEntry>> ListAsync(string folder, CancellationToken cancellationToken) => Task.Run<IReadOnlyList<ItemBrowserEntry>>(() =>
    {
        var entries = new List<ItemBrowserEntry>();
        foreach (FileSystemInfo item in new DirectoryInfo(folder).EnumerateFileSystemInfos())
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool isFolder = (item.Attributes & FileAttributes.Directory) != 0;
            string detail = isFolder ? string.Empty : item is FileInfo file ? file.Length.ToString("N0") : string.Empty;
            entries.Add(new ItemBrowserEntry(item.Name, detail, item.FullName, isFolder));
        }

        return [.. entries.OrderByDescending(item => item.IsFolder).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)];
    }, cancellationToken);
}

/// <summary>The App's item browser and action list for one mounted drive.</summary>
internal sealed partial class ItemBrowserViewModel : ObservableObject
{
    private const int MaxPages = 20;
    private readonly IEngineSession _session;
    private readonly IItemBrowserFileSource _files;
    private readonly IDialogService _dialogs;
    private readonly IDriveShell _shell;
    private readonly IItemShareLinkInteraction _shareLinks;
    private readonly ILocalizer _text;
    private readonly string _root;
    private readonly Guid _driveId;
    private readonly Func<ItemOperationKind, IReadOnlyList<string>, string, int>? _explorerTransfer;
    private readonly string _driveName;
    private readonly bool _supportsObjectRetention;
    private string? _revisionPath;
    private RevisionSupport _revisionSupport = new();
    private TrashActions _trashActions;
    private int _actionRequest;
    private int _progressVersion;
    private CancellationTokenSource? _actionCancellation;
    private IProgress<ItemOperationProgress>? _actionProgress;
    private IReadOnlyList<ItemBrowserEntry> _selectedEntries = [];
    private bool _settingSelection;

    public ItemBrowserViewModel(DriveSnapshot drive, IEngineSession session, IItemBrowserFileSource files,
        IDialogService dialogs, IDriveShell shell, ILocalizer text, IItemShareLinkInteraction? shareLinks = null,
        Func<ItemOperationKind, IReadOnlyList<string>, string, int>? explorerTransfer = null)
    {
        ArgumentNullException.ThrowIfNull(drive);
        _session = session;
        _files = files;
        _dialogs = dialogs;
        _shell = shell;
        _shareLinks = shareLinks ?? new ItemShareLinkInteraction(null, text);
        _text = text;
        _driveId = drive.Definition.Id;
        _explorerTransfer = explorerTransfer;
        _root = drive.Status.Mount?.RootPath ?? throw new ArgumentException("A mounted drive is needed.", nameof(drive));
        _driveName = drive.Definition.DisplayLabel;
        _supportsObjectRetention = (drive.Definition.FindDescriptor()?.TypicalCapabilities & ProviderCapabilities.ObjectRetention) != 0;
        CurrentPath = _root;
        Title = _driveName;
    }

    private readonly BrowserEntries _entries = [];
    public ObservableCollection<ItemBrowserEntry> Entries => _entries;

    public ObservableCollection<ItemBrowserAction> Actions { get; } = [];

    public IReadOnlyList<ItemBrowserColumn> Columns => Mode switch
    {
        ItemBrowserMode.Trash =>
        [
            Column(UiStringKeys.Items.TrashColumnName, nameof(ItemBrowserEntry.Name), 145),
            Column(UiStringKeys.Items.TrashColumnLocation, nameof(ItemBrowserEntry.Detail), 145),
            Column(UiStringKeys.Items.TrashColumnDeleted, nameof(ItemBrowserEntry.DateText), 145),
            Column(UiStringKeys.Items.TrashColumnSize, nameof(ItemBrowserEntry.SizeText), 80),
        ],
        ItemBrowserMode.Revisions => GetRevisionColumns(),
        _ =>
        [
            Column(UiStringKeys.Items.TrashColumnName, nameof(ItemBrowserEntry.Name), 250),
            Column(UiStringKeys.Common.Details, nameof(ItemBrowserEntry.Detail), 240),
        ],
    };

    [ObservableProperty]
    public partial string CurrentPath { get; private set; }

    [ObservableProperty]
    public partial string Title { get; private set; }

    [ObservableProperty]
    public partial string? StatusText { get; private set; }

    [ObservableProperty]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    public partial bool IsActionRunning { get; private set; }

    [ObservableProperty]
    public partial bool CanCancelAction { get; private set; }

    [ObservableProperty]
    public partial string? ProgressText { get; private set; }

    [ObservableProperty]
    public partial int ProgressPercent { get; private set; }

    [ObservableProperty]
    public partial bool IsProgressIndeterminate { get; private set; } = true;

    [ObservableProperty]
    public partial ItemBrowserMode Mode { get; private set; }

    [ObservableProperty]
    public partial ItemBrowserEntry? SelectedEntry { get; set; }

    public bool IsFileMode => Mode == ItemBrowserMode.Files;

    partial void OnModeChanged(ItemBrowserMode value)
    {
        OnPropertyChanged(nameof(IsFileMode));
        OnPropertyChanged(nameof(Columns));
    }

    partial void OnSelectedEntryChanged(ItemBrowserEntry? value)
    {
        if (_settingSelection)
            return;
        _selectedEntries = value is null ? [] : [value];
        _ = LoadActionsAsync();
    }

    internal void SetSelectedEntries(IReadOnlyList<ItemBrowserEntry> entries)
    {
        _selectedEntries = [.. entries];
        _settingSelection = true;
        try
        {
            SelectedEntry = entries.FirstOrDefault();
        }
        finally
        {
            _settingSelection = false;
        }

        _ = LoadActionsAsync();
    }

    [RelayCommand]
    public async Task ReloadAsync(CancellationToken cancellationToken = default)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        _actionRequest++;
        _selectedEntries = [];
        SelectedEntry = null;
        Entries.Clear();
        Actions.Clear();
        StatusText = null;
        try
        {
            switch (Mode)
            {
                case ItemBrowserMode.Trash:
                    await LoadTrashAsync().ConfigureAwait(true);
                    break;
                case ItemBrowserMode.Revisions:
                    await LoadRevisionsAsync().ConfigureAwait(true);
                    break;
                default:
                    IReadOnlyList<ItemBrowserEntry> items = await _files.ListAsync(CurrentPath, cancellationToken).ConfigureAwait(true);
                    cancellationToken.ThrowIfCancellationRequested();
                    _entries.ReplaceWith(items);

                    Title = _driveName;
                    break;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (EngineException exception)
        {
            _session.ReportUnreachable(exception);
            StatusText = _text[UiStringKeys.Explorer.Unreachable];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            StatusText = exception.Message;
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(Columns));
        }

        await LoadActionsAsync().ConfigureAwait(true);
    }

    private sealed class BrowserEntries : ObservableCollection<ItemBrowserEntry>
    {
        public void ReplaceWith(IReadOnlyList<ItemBrowserEntry> entries)
        {
            CheckReentrancy();
            Items.Clear();
            foreach (ItemBrowserEntry entry in entries)
                Items.Add(entry);

            OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new System.Collections.Specialized.NotifyCollectionChangedEventArgs(
                System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
        }
    }

    [RelayCommand]
    private async Task OpenSelectedAsync()
    {
        if (Mode != ItemBrowserMode.Files || SelectedEntry is not { IsFolder: true } selected || IsBusy)
        {
            return;
        }

        CurrentPath = selected.Path;
        await ReloadAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task BackAsync()
    {
        if (IsBusy)
        {
            return;
        }

        if (Mode != ItemBrowserMode.Files)
        {
            Mode = ItemBrowserMode.Files;
        }
        else if (!string.Equals(Path.TrimEndingDirectorySeparator(CurrentPath), Path.TrimEndingDirectorySeparator(_root), StringComparison.OrdinalIgnoreCase))
        {
            string? parent = Directory.GetParent(CurrentPath)?.FullName;
            if (parent is not null && IsWithinRoot(parent))
            {
                CurrentPath = parent;
            }
        }

        await ReloadAsync().ConfigureAwait(true);
    }

    private bool IsWithinRoot(string path)
    {
        string relative = Path.GetRelativePath(_root, path);
        return relative == "." || (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal));
    }

    private async Task LoadTrashAsync()
    {
        if (_session.Engine?.Items is not { } items)
        {
            return;
        }

        _trashActions = TrashActions.None;
        string? token = null;
        for (int page = 0; page < MaxPages; page++)
        {
            EngineResult<TrashListing> result = await items.ListTrashAsync(new TrashListRequest { Path = _root, ContinuationToken = token }, CancellationToken.None).ConfigureAwait(true);
            if (!result.Succeeded || result.Value is not { } listing)
            {
                StatusText = _text.GetText(result.Error!);
                break;
            }

            _trashActions = listing.Actions;
            foreach (TrashItem item in listing.Items)
            {
                Entries.Add(new ItemBrowserEntry(item.Name, item.OriginalPath ?? string.Empty, _root, item.IsFolder, item)
                {
                    DateText = FormatDate(item.TrashedUtc),
                    SizeText = FormatSize(item.Size),
                });
            }

            token = listing.ContinuationToken;
            if (token is null)
            {
                break;
            }
        }

        Title = _text.Format(EngineStringKeys.Items.TrashTitle, _driveName);
        StatusText ??= Entries.Count == 0 ? _text[UiStringKeys.Items.TrashEmpty] : null;
    }

    private async Task LoadRevisionsAsync()
    {
        if (_session.Engine?.Items is not { } items || _revisionPath is null)
        {
            return;
        }

        _revisionSupport = new RevisionSupport();
        string? token = null;
        for (int page = 0; page < MaxPages; page++)
        {
            EngineResult<RevisionListing> result = await items.ListRevisionsAsync(_revisionPath, token, CancellationToken.None).ConfigureAwait(true);
            if (!result.Succeeded || result.Value is not { } listing)
            {
                StatusText = _text.GetText(result.Error!);
                break;
            }

            _revisionSupport = listing.Support;
            foreach (Revision revision in listing.Revisions)
            {
                Entries.Add(new ItemBrowserEntry(revision.Label ?? revision.Id, string.Empty, _revisionPath, false, revision)
                {
                    DateText = FormatDate(revision.ModifiedUtc),
                    SizeText = FormatSize(revision.Size),
                    RevisionStatus = GetRevisionStatus(revision),
                });
            }

            token = listing.ContinuationToken;
            if (token is null)
            {
                break;
            }
        }

        Title = _text.Format(EngineStringKeys.Items.RevisionsTitle, Path.GetFileName(_revisionPath));
        StatusText ??= Entries.Count == 0 ? _text[UiStringKeys.Items.RevisionsEmpty] : null;
    }

    private IReadOnlyList<ItemBrowserColumn> GetRevisionColumns()
    {
        var columns = new List<ItemBrowserColumn>
        {
            Column(UiStringKeys.Items.RevisionsColumnName, nameof(ItemBrowserEntry.Name), 120),
            Column(UiStringKeys.Items.RevisionsColumnModified, nameof(ItemBrowserEntry.DateText), 150),
            Column(UiStringKeys.Items.RevisionsColumnSize, nameof(ItemBrowserEntry.SizeText), 80),
            Column(UiStringKeys.Items.RevisionsColumnState, nameof(ItemBrowserEntry.RevisionStatus), 150),
        };
        Revision[] revisions = [.. Entries.Select(entry => entry.Tag).OfType<Revision>()];
        if (revisions.Any(revision => !string.IsNullOrEmpty(revision.Author)))
            columns.Add(Column(UiStringKeys.Items.RevisionsColumnAuthor, RevisionMember(nameof(Revision.Author)), 150));
        if (revisions.Any(revision => !string.IsNullOrEmpty(revision.Label) && revision.Label != revision.Id))
            columns.Add(Column(UiStringKeys.Items.RevisionsColumnId, RevisionMember(nameof(Revision.Id)), 150));
        if (revisions.Any(revision => !string.IsNullOrEmpty(revision.Version)))
            columns.Add(Column(UiStringKeys.Items.RevisionsColumnETag, RevisionMember(nameof(Revision.Version)), 150));
        if (revisions.Any(revision => !string.IsNullOrEmpty(revision.Comment)))
            columns.Add(Column(UiStringKeys.Items.RevisionsColumnComment, RevisionMember(nameof(Revision.Comment)), 180));
        return columns;
    }

    private ItemBrowserColumn Column(string key, string member, int width) => new(_text[key], member, width);

    private static string RevisionMember(string member) => nameof(ItemBrowserEntry.Tag) + "." + member;

    private string? FormatDate(DateTimeOffset? utc) => utc?.ToLocalTime().ToString("g", _text.Culture);

    private string? FormatSize(long? size) => size is { } bytes ? _text.FormatSize(bytes) : null;

    private string? GetRevisionStatus(Revision revision)
    {
        string? status = revision.State switch
        {
            RevisionState.Current => _text[UiStringKeys.Items.RevisionsCurrent],
            RevisionState.Deleted => _text[UiStringKeys.Items.RevisionsDeleted],
            _ => null,
        };
        if (!revision.IsPinned)
            return status;
        string pinned = _text[UiStringKeys.Items.RevisionsPinned];
        return status is null ? pinned : status + ", " + pinned;
    }

    internal async Task LoadActionsAsync()
    {
        int request = ++_actionRequest;
        IReadOnlyList<ItemBrowserEntry> selectionEntries = _selectedEntries;
        ItemBrowserEntry? selected = selectionEntries.Count == 1 ? selectionEntries[0] : null;
        Actions.Clear();
        if (IsBusy)
        {
            return;
        }

        var actions = new List<ItemBrowserAction>();
        if (Mode == ItemBrowserMode.Trash)
        {
            if (selectionEntries.Count > 0 && selectionEntries.All(entry => entry.Tag is TrashItem))
            {
                if ((_trashActions & TrashActions.Restore) != 0)
                    actions.Add(new ItemBrowserAction(_text[UiStringKeys.Items.TrashRestore], ItemBrowserActionKind.TrashRestore));
                if ((_trashActions & TrashActions.RestoreElsewhere) != 0)
                    actions.Add(new ItemBrowserAction(_text[UiStringKeys.Items.TrashRestoreToFolder], ItemBrowserActionKind.TrashRestoreToFolder));
                if ((_trashActions & TrashActions.DeleteItem) != 0)
                    actions.Add(new ItemBrowserAction(_text[UiStringKeys.Common.Delete], ItemBrowserActionKind.TrashDelete));
            }

            if ((_trashActions & TrashActions.Empty) != 0)
                actions.Add(new ItemBrowserAction(_text[EngineStringKeys.Items.EmptyTrash], ItemBrowserActionKind.TrashEmpty));
        }
        else if (Mode == ItemBrowserMode.Revisions)
        {
            if (selected?.Tag is Revision revision)
            {
                RevisionActions allowed = revision.Actions & _revisionSupport.Actions;
                if ((allowed & RevisionActions.Download) != 0)
                    actions.Add(new ItemBrowserAction(_text[UiStringKeys.Items.RevisionsSaveAs], ItemBrowserActionKind.RevisionDownload));
                if ((allowed & RevisionActions.Restore) != 0 && !revision.IsCurrent)
                    actions.Add(new ItemBrowserAction(_text[UiStringKeys.Items.RevisionsRestore], ItemBrowserActionKind.RevisionRestore));
                if ((allowed & RevisionActions.Delete) != 0)
                    actions.Add(new ItemBrowserAction(_text[UiStringKeys.Common.Delete], ItemBrowserActionKind.RevisionDelete));
                foreach (RevisionCustomAction custom in _revisionSupport.CustomActions.Where(custom => (allowed & custom.Flag) != 0))
                    actions.Add(new ItemBrowserAction(_text[custom.LabelKey], ItemBrowserActionKind.RevisionCustom, CustomAction: custom));
                if (_supportsObjectRetention)
                    actions.Add(new ItemBrowserAction(_text[UiStringKeys.Items.ObjectRetentionTitle], ItemBrowserActionKind.ObjectRetention));
            }

            if ((_revisionSupport.Actions & RevisionActions.DeleteAll) != 0)
                actions.Add(new ItemBrowserAction(_text[UiStringKeys.Items.RevisionsDeleteEarlier], ItemBrowserActionKind.RevisionDeleteAll));
        }
        else if (_session.Engine?.Items is { } items)
        {
            int fileCount = selectionEntries.Count(entry => !entry.IsFolder);
            int folderCount = selectionEntries.Count - fileCount;
            var query = selectionEntries.Count == 0
                ? new ItemMenuRequest { TargetFolder = CurrentPath, IsBackground = true }
                : new ItemMenuRequest { Paths = [.. selectionEntries.Select(entry => entry.Path)], TargetFolder = CurrentPath,
                    TotalCount = selectionEntries.Count, FileCount = fileCount, FolderCount = folderCount };
            try
            {
                CommandTargets selection = SelectionTargets(selectionEntries,
                    string.Equals(Path.TrimEndingDirectorySeparator(CurrentPath), Path.TrimEndingDirectorySeparator(_root), StringComparison.OrdinalIgnoreCase));
                if (selected is { IsFolder: false })
                {
                    if (string.Equals(Path.GetExtension(selected.Name), ".url", StringComparison.OrdinalIgnoreCase))
                        selection |= CommandTargets.UrlFile;
                    ItemStateResult state = await items.GetStateAsync(new ItemStateRequest
                    {
                        Paths = [selected.Path],
                        Parts = ItemStateParts.Basic,
                    }, CancellationToken.None).ConfigureAwait(true);
                    if (state.Items.FirstOrDefault()?.IsNativeDocument == true)
                        selection |= CommandTargets.NativeDocument;
                }

                ItemMenuResult menu = await items.GetMenuAsync(query, CancellationToken.None).ConfigureAwait(true);
                if (request != _actionRequest)
                    return;
                if (menu.Error is not null)
                {
                    StatusText = _text.GetText(menu.Error);
                }
                else
                {
                    foreach (ItemMenuEntry entry in menu.Entries)
                        AddMenuActions(actions, entry, selection);

                    if (selectionEntries.Count == 1 && menu.Drive is { IsReadOnly: false, ShareLinks: { } support })
                    {
                        if (support.CreateLinks && HasShareLinkOptions(support)
                            && actions.Any(action => action.MenuEntry?.Verb == ItemMenuVerb.CreateShareLink))
                        {
                            actions.Add(new ItemBrowserAction(_text[UiStringKeys.Items.LinkOptions], ItemBrowserActionKind.ShareLinkOptions,
                                LinkOptions: support));
                        }

                        if (support.ReadLinks && support.RevokeLinks && actions.Any(action => action.MenuEntry?.Verb == ItemMenuVerb.CopyLink))
                            actions.Add(new ItemBrowserAction(_text[UiStringKeys.Items.LinkManage], ItemBrowserActionKind.ManageShareLinks));
                    }
                }
            }
            catch (EngineException exception)
            {
                if (request == _actionRequest)
                    _session.ReportUnreachable(exception);
            }
            if (_supportsObjectRetention && selectionEntries.Count == 1 && selected is { IsFolder: false })
                actions.Add(new ItemBrowserAction(_text[UiStringKeys.Items.ObjectRetentionTitle], ItemBrowserActionKind.ObjectRetention));
        }

        if (request != _actionRequest)
        {
            return;
        }

        foreach (ItemBrowserAction action in actions)
            Actions.Add(action);
    }

    internal static CommandTargets SelectionTargets(IReadOnlyList<ItemBrowserEntry> entries, bool isRootBackground)
    {
        if (entries.Count == 0)
            return isRootBackground ? CommandTargets.RootFolder : CommandTargets.SingleFolder;
        if (entries.Count == 1)
        {
            ItemBrowserEntry entry = entries[0];
            CommandTargets result = entry.IsFolder ? CommandTargets.SingleFolder : CommandTargets.SingleFile;
            if (!entry.IsFolder && string.Equals(Path.GetExtension(entry.Name), ".url", StringComparison.OrdinalIgnoreCase))
                result |= CommandTargets.UrlFile;
            return result;
        }

        int files = entries.Count(entry => !entry.IsFolder);
        return files == entries.Count ? CommandTargets.MultipleFiles
            : files == 0 ? CommandTargets.MultipleFolders : CommandTargets.Mixed;
    }

    private void AddMenuActions(List<ItemBrowserAction> actions, ItemMenuEntry entry, CommandTargets selection, string prefix = "")
    {
        if (entry.Kind == ItemMenuEntryKind.Group)
        {
            string label = entry.Title ?? (entry.TitleKey is { } groupKey ? _text[groupKey] : string.Empty);
            foreach (ItemMenuEntry child in entry.Children)
                AddMenuActions(actions, child, selection, prefix + label + " / ");
            return;
        }

        if (entry.Kind != ItemMenuEntryKind.Command || entry.Verb is ItemMenuVerb.DisconnectDrive or ItemMenuVerb.ConnectDrive)
            return;

        if ((entry.Targets & selection) == 0)
            return;

        string title = entry.Title ?? (entry.TitleKey is { } key ? _text[key] : entry.Verb.ToString());
        actions.Add(new ItemBrowserAction(prefix + title, ItemBrowserActionKind.Menu, entry));
    }
}
