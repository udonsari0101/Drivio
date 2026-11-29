using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Drivio.App.Engine;
using Drivio.App.Localization;
using Drivio.App.Shell;
using Drivio.Core.Capabilities;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Localization;
using Drivio.Ui;

namespace Drivio.App.Drives;

/// <summary>One entry of the sort menu (DRV-025): a field or a direction, checkable.</summary>
internal sealed partial class SortOptionViewModel : ObservableObject
{
    /// <summary>Creates an entry.</summary>
    /// <param name="textKey">The caption's string key.</param>
    /// <param name="automationId">The automation id of the menu item.</param>
    /// <param name="field">The field it selects; <see langword="null"/> for a direction entry.</param>
    /// <param name="direction">The direction it selects; <see langword="null"/> for a field entry.</param>
    public SortOptionViewModel(string textKey, string automationId, DriveSortField? field, SortDirection? direction)
    {
        TextKey = textKey;
        AutomationId = automationId;
        Field = field;
        Direction = direction;
    }

    /// <summary>The caption's string key.</summary>
    public string TextKey { get; }

    /// <summary>The automation id of the menu item.</summary>
    public string AutomationId { get; }

    /// <summary>The visible label: what a screen reader announces for the item (never the type name).</summary>
    /// <returns>The option's caption in the language in force.</returns>
    public override string ToString() => Drivio.App.Localization.LocalizationSource.Current.Localizer[TextKey];

    /// <summary>The field it selects; <see langword="null"/> for a direction entry.</summary>
    public DriveSortField? Field { get; }

    /// <summary>The direction it selects; <see langword="null"/> for a field entry.</summary>
    public SortDirection? Direction { get; }

    /// <summary>True when the entry is the one in force.</summary>
    [ObservableProperty]
    public partial bool IsChecked { get; set; }

    /// <summary>False for the direction entries while the list is in manual order.</summary>
    [ObservableProperty]
    public partial bool IsEnabled { get; set; } = true;
}

/// <summary>What the details panel of the drive list shows (docs/UI.md, "Drives").</summary>
public enum DriveDetailMode
{
    /// <summary>Nothing is selected: one secondary line.</summary>
    None = 0,

    /// <summary>One drive is selected: its details.</summary>
    Single = 1,

    /// <summary>Several drives are selected: their number and the bulk commands.</summary>
    Multiple = 2,
}

/// <summary>
/// The drive list (DRV-022 .. DRV-025, UIS-020 .. UIS-024; docs/UI.md "Drives"): one row per drive, updated live
/// from the engine's events; the table's sorting by column header (persisted in the settings; the sort menu's
/// index-based <see cref="SortFields"/> and <see cref="SortDirections"/> stay for the settings and the tests);
/// the command bar's status filter and search (<see cref="View"/> filters the same row objects); the details
/// panel of the selected drive, of several drives, or of none, and in the compact layout as a page of its own;
/// the drive commands with their questions, the row menu, the keyboard (Enter, F2, Delete, Alt+Enter) and the
/// double-click (D-15); reordering by drag and drop in the manual order while nothing filters the list. The
/// empty state belongs to the shell.
/// </summary>
internal sealed partial class DriveListViewModel : ObservableObject, IDriveListContent, IDisposable
{
    /// <summary>The value of <see cref="CopiedTarget"/> after the mount point was copied.</summary>
    public const string MountPointTarget = "MountPoint";

    /// <summary>The value of <see cref="CopiedTarget"/> after the address was copied.</summary>
    public const string AddressTarget = "Address";

    private static readonly TimeSpan CopiedFeedback = TimeSpan.FromSeconds(2);

    private readonly DriveScreenServices _services;
    private readonly DriveCommandRunner _runner;
    private readonly IItemBrowserLauncher _itemBrowser;
    private readonly ILogger _logger;
    private AppSettings? _settings;
    private ICapabilityProfile _profile;
    private IReadOnlyList<DriveRowViewModel> _selectedRows = [];
    private System.Windows.Data.ListCollectionView? _view;
    private bool _selectionTouched;
    private int _copyGeneration;
    private bool _disposed;

    /// <summary>Creates the list and fills it from the session's snapshot.</summary>
    /// <param name="services">The drive screens' services.</param>
    /// <param name="runner">The drive commands.</param>
    public DriveListViewModel(DriveScreenServices services, DriveCommandRunner runner, IItemBrowserLauncher itemBrowser)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(itemBrowser);
        _services = services;
        _runner = runner;
        _itemBrowser = itemBrowser;
        _logger = services.LoggerFactory.CreateLogger<DriveListViewModel>();
        _profile = new CapabilityProfile(services.Session.Status.Facts);

        SortFields =
        [
            new SortOptionViewModel(SettingsStringKeys.DriveList.SortManual, "Drive_Sort_Manual", DriveSortField.Manual, null),
            new SortOptionViewModel(SettingsStringKeys.DriveList.SortByName, "Drive_Sort_Name", DriveSortField.Name, null),
            new SortOptionViewModel(SettingsStringKeys.DriveList.SortByMountPoint, "Drive_Sort_MountPoint", DriveSortField.MountPoint, null),
            new SortOptionViewModel(SettingsStringKeys.DriveList.SortByStorageType, "Drive_Sort_StorageType", DriveSortField.StorageType, null),
            new SortOptionViewModel(SettingsStringKeys.DriveList.SortByState, "Drive_Sort_State", DriveSortField.State, null),
        ];
        SortDirections =
        [
            new SortOptionViewModel(SettingsStringKeys.DriveList.Ascending, "Drive_Sort_Ascending", null, SortDirection.Ascending),
            new SortOptionViewModel(SettingsStringKeys.DriveList.Descending, "Drive_Sort_Descending", null, SortDirection.Descending),
        ];
        UpdateSortChecks();

        IEngineSession session = services.Session;
        session.DriveChanged += OnDriveChanged;
        session.DrivesReloaded += OnDrivesReloaded;
        session.StatusChanged += OnStatusChanged;
        session.LockChanged += OnLockChanged;
        session.ConnectionChanged += OnConnectionChanged;
        session.SettingsChanged += OnSettingsChanged;
        LocalizationSource.Current.Changed += OnLanguageChanged;
        Synchronize();
        _ = LoadSettingsAsync();
    }

    /// <summary>The rows in the order of the engine or of the sort in force.</summary>
    public ObservableCollection<DriveRowViewModel> Rows { get; } = [];

    /// <summary>
    /// The table's rows: a view over the same row objects as <see cref="Rows"/>, filtered by
    /// <see cref="SearchText"/> and <see cref="Filter"/>. Created on first use (by the table, on the
    /// user-interface thread).
    /// </summary>
    public System.ComponentModel.ICollectionView View => _view ??= CreateView();

    /// <summary>The active row, also used for keyboard actions while several rows are selected.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailRow), nameof(DetailMode))]
    public partial DriveRowViewModel? SelectedRow { get; set; }

    /// <summary>The sort field in force.</summary>
    [ObservableProperty]
    public partial DriveSortField SortField { get; private set; } = DriveSortField.Manual;

    /// <summary>The sort direction in force.</summary>
    [ObservableProperty]
    public partial SortDirection SortDirection { get; private set; } = SortDirection.Ascending;

    /// <summary>The field entries of the sort menu.</summary>
    public IReadOnlyList<SortOptionViewModel> SortFields { get; }

    /// <summary>The direction entries of the sort menu.</summary>
    public IReadOnlyList<SortOptionViewModel> SortDirections { get; }

    /// <summary>The search of the command bar: matches name, storage, mount point, account and remote path.</summary>
    [ObservableProperty]
    public partial string SearchText { get; set; } = string.Empty;

    /// <summary>The status filter of the command bar.</summary>
    [ObservableProperty]
    public partial DriveListFilter Filter { get; set; } = DriveListFilter.All;

    /// <summary>True while a search or a status filter limits the table.</summary>
    public bool IsFiltered => SearchText.Trim().Length > 0 || Filter != DriveListFilter.All;

    /// <summary>True when drives exist but none passes the search and the filter: the table says so and offers to clear both.</summary>
    public bool HasNoMatch => IsFiltered && Rows.Count > 0 && !Rows.Any(Matches);

    /// <summary>The rows the table shows, in order (the same objects as <see cref="Rows"/>).</summary>
    public IReadOnlyList<DriveRowViewModel> VisibleRows => [.. Rows.Where(Matches)];

    /// <summary>True when rows can be dragged to a new position: manual order, engine ready, nothing filtered.</summary>
    public bool CanReorder => SortField == DriveSortField.Manual && IsReady && Rows.Count > 1 && _selectedRows.Count <= 1 && !IsFiltered;

    /// <summary>True when several rows are selected: the details panel offers the bulk commands.</summary>
    public bool HasMultipleSelection => _selectedRows.Count > 1;

    /// <summary>The number of selected rows.</summary>
    public int SelectedCount => _selectedRows.Count;

    /// <summary>The heading of the details while several drives are selected ("3 drives selected").</summary>
    public string SelectedCountText => _services.Localizer.Format(UiStringKeys.Drives.SelectedCount, _selectedRows.Count);

    /// <summary>What the details panel shows.</summary>
    public DriveDetailMode DetailMode => _selectedRows.Count > 1
        ? DriveDetailMode.Multiple
        : SelectedRow is not null ? DriveDetailMode.Single : DriveDetailMode.None;

    /// <summary>The drive whose details are shown; <see langword="null"/> while none or several are selected.</summary>
    public DriveRowViewModel? DetailRow => DetailMode == DriveDetailMode.Single ? SelectedRow : null;

    /// <summary>True while the window is narrower than the compact width: the details panel is hidden (set by the view).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTableShown), nameof(IsDetailsShown), nameof(IsDetailsPage))]
    public partial bool IsCompact { get; set; }

    /// <summary>True while the details are shown in place of the table (compact layout, Alt+Enter or the row menu's Details).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTableShown), nameof(IsDetailsShown), nameof(IsDetailsPage))]
    public partial bool IsDetailsPageOpen { get; private set; }

    /// <summary>True while the table is shown (always, except for the details page of the compact layout).</summary>
    public bool IsTableShown => !IsDetailsPage;

    /// <summary>True while the details are shown: as the panel beside the table, or as the compact layout's page.</summary>
    public bool IsDetailsShown => !IsCompact || IsDetailsPageOpen;

    /// <summary>True while the details fill the content area in place of the table, with a link back to the list.</summary>
    public bool IsDetailsPage => IsCompact && IsDetailsPageOpen;

    /// <summary>Which value of the details was copied a moment ago (<see cref="MountPointTarget"/>, <see cref="AddressTarget"/>), for the link's "Copied".</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CopyMountPointName), nameof(CopyAddressName))]
    public partial string? CopiedTarget { get; private set; }

    /// <summary>The accessible name of the mount point's Copy link: its caption and what it copies ("Copy (Mount point)").</summary>
    public string CopyMountPointName => CopyName(MountPointTarget, UiStringKeys.Drives.DetailMountPoint);

    /// <summary>The accessible name of the address's Copy link: its caption and what it copies ("Copy (Remote location)").</summary>
    public string CopyAddressName => CopyName(AddressTarget, UiStringKeys.Drives.DetailRemote);

    /// <summary>Writes a text to the clipboard; replaced by tests.</summary>
    internal static Func<string, bool> ClipboardWriter { get; set; } = WriteToClipboard;

    public bool CanConnectSelected => IsReady && _selectedRows.Any(row => row is { CanToggle: true, ToggleAction: DriveToggleAction.Connect });

    public bool CanDisconnectSelected => IsReady && _selectedRows.Any(row => row is { CanToggle: true, ToggleAction: DriveToggleAction.Disconnect });

    public bool CanRemoveSelected => IsReady && _selectedRows.Any(row => row.CanRemove);

    /// <summary>Copies the table's extended selection into the screen model.</summary>
    public void SetSelectedRows(IReadOnlyList<DriveRowViewModel> rows)
    {
        _selectedRows = [.. rows.Where(Rows.Contains).Distinct()];
        if (_selectedRows.Count > 0)
        {
            _selectionTouched = true;
        }

        OnPropertyChanged(nameof(HasMultipleSelection));
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(SelectedCountText));
        OnPropertyChanged(nameof(DetailMode));
        OnPropertyChanged(nameof(DetailRow));
        OnPropertyChanged(nameof(CanConnectSelected));
        OnPropertyChanged(nameof(CanDisconnectSelected));
        OnPropertyChanged(nameof(CanRemoveSelected));
        OnPropertyChanged(nameof(CanReorder));
    }

    /// <summary>The sort mark of a column header of the table.</summary>
    /// <param name="columnKey">The column's key (<see cref="DrivePresentation.NameColumn"/> ...).</param>
    /// <returns>The mark: the direction for the column the table is sorted by, none for the others and in the manual order.</returns>
    public SortGlyph GetSortGlyph(string? columnKey) =>
        DrivePresentation.GetSortField(columnKey) is { } field && field == SortField && field != DriveSortField.Manual
            ? SortDirection == SortDirection.Descending ? SortGlyph.Descending : SortGlyph.Ascending
            : SortGlyph.None;

    /// <summary>Tells whether the table shows a row: it passes the status filter and the search.</summary>
    /// <param name="row">The row.</param>
    /// <returns><see langword="true"/> when the row is shown.</returns>
    public bool Matches(DriveRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return DrivePresentation.MatchesFilter(Filter, row.IsConnected, row.NeedsAttention)
            && DrivePresentation.MatchesSearch(
                SearchText,
                _services.Localizer.Culture,
                row.Name, row.StorageText, row.DriveCellText, row.MountPointText, row.AccountText, row.RemotePath);
    }

    partial void OnSelectedRowChanged(DriveRowViewModel? value)
    {
        if (value is not null)
        {
            _selectionTouched = true;
        }

        CopiedTarget = null;
        if (value is null)
        {
            IsDetailsPageOpen = false;
        }
    }

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    partial void OnFilterChanged(DriveListFilter value) => ApplyFilter();

    partial void OnIsCompactChanged(bool value)
    {
        if (!value)
        {
            IsDetailsPageOpen = false;
        }
    }

    /// <summary>True while the engine accepts commands (started and not locked).</summary>
    public bool IsReady => _services.Session.Engine is not null
        && _services.Session.Status.IsStarted
        && !_services.Session.LockStatus.IsLocked;

    public string SpeedTestLabel => DriveSpeedTestModel.Title(_services.Localizer) + "…";

    /// <summary>The visible label of the drive list: what a screen reader announces for a part that shows it (never the type name).</summary>
    /// <returns>The list's accessible name ("Drives").</returns>
    public override string ToString() => _services.Localizer[UiStringKeys.Accessibility.DriveList];

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        IEngineSession session = _services.Session;
        session.DriveChanged -= OnDriveChanged;
        session.DrivesReloaded -= OnDrivesReloaded;
        session.StatusChanged -= OnStatusChanged;
        session.LockChanged -= OnLockChanged;
        session.ConnectionChanged -= OnConnectionChanged;
        session.SettingsChanged -= OnSettingsChanged;
        LocalizationSource.Current.Changed -= OnLanguageChanged;
    }

    /// <summary>Brings the rows in line with the session's drives: updates rows in place, adds new ones, removes gone ones and applies the order.</summary>
    public void Synchronize()
    {
        DriveRowContext context = CreateContext();
        IReadOnlyList<DriveSnapshot> ordered = DrivePresentation.Sort(_services.Session.Drives, SortField, SortDirection, _services.Localizer.Culture);
        DriveRowViewModel? kept = SelectedRow;
        int selectedIndex = kept is null ? -1 : VisibleRows.ToList().IndexOf(kept);
        var existing = Rows.ToDictionary(row => row.Id);
        var target = new List<DriveRowViewModel>(ordered.Count);
        foreach (DriveSnapshot drive in ordered)
        {
            if (existing.TryGetValue(drive.Definition.Id, out DriveRowViewModel? row))
            {
                row.Update(drive, context);
            }
            else
            {
                row = new DriveRowViewModel(drive, context);
            }

            target.Add(row);
        }

        for (int index = 0; index < target.Count; index++)
        {
            DriveRowViewModel wanted = target[index];
            int current = Rows.IndexOf(wanted);
            if (current == index)
            {
                continue;
            }

            if (current >= 0)
            {
                Rows.Move(current, index);
            }
            else
            {
                Rows.Insert(index, wanted);
            }
        }

        while (Rows.Count > target.Count)
        {
            Rows.RemoveAt(Rows.Count - 1);
        }

        if (IsFiltered)
        {
            // A drive that changed state may have left or joined the filter.
            _view?.Refresh();
        }

        if (_selectedRows.Any(row => !Rows.Contains(row) || !Matches(row)))
            SetSelectedRows([.. _selectedRows.Where(row => Rows.Contains(row) && Matches(row))]);

        IReadOnlyList<DriveRowViewModel> visible = VisibleRows;
        if (kept is not null && visible.Contains(kept))
        {
            // A refreshed view may have dropped the table's selection: the selected drive stays selected.
            SelectedRow = kept;
        }
        else if (kept is not null)
        {
            // The selected drive went away (removed, or filtered out): its neighbour takes its place.
            SelectedRow = visible.Count == 0 ? null : visible[Math.Clamp(selectedIndex, 0, visible.Count - 1)];
        }
        else if (SelectedRow is null && !_selectionTouched && visible.Count > 0)
        {
            // The first time drives are shown, the first one is selected, so that the details are not empty.
            SelectedRow = visible[0];
        }

        OnPropertyChanged(nameof(CanReorder));
        OnPropertyChanged(nameof(IsReady));
        OnPropertyChanged(nameof(HasNoMatch));
        OnPropertyChanged(nameof(CanConnectSelected));
        OnPropertyChanged(nameof(CanDisconnectSelected));
        OnPropertyChanged(nameof(CanRemoveSelected));
        OnPropertyChanged(nameof(SelectedCountText));
    }

    /// <summary>
    /// Moves a row to a new position (drag and drop in the manual order, DRV-024) and stores the new order. The
    /// list shows the new order at once; a refused reorder brings the engine's order back.
    /// </summary>
    /// <param name="row">The row that was dragged.</param>
    /// <param name="targetIndex">The position it was dropped at, in the list before the move (0 = top, <see cref="Rows"/>.Count = bottom).</param>
    /// <returns><see langword="true"/> when the order changed and was stored.</returns>
    public async Task<bool> MoveRowAsync(DriveRowViewModel row, int targetIndex)
    {
        ArgumentNullException.ThrowIfNull(row);
        int from = Rows.IndexOf(row);
        if (from < 0 || !CanReorder || _services.Session.Engine is not { } engine)
        {
            return false;
        }

        int to = Math.Clamp(targetIndex > from ? targetIndex - 1 : targetIndex, 0, Rows.Count - 1);
        if (to == from)
        {
            return false;
        }

        Rows.Move(from, to);
        Guid[] order = [.. Rows.Select(candidate => candidate.Id)];
        try
        {
            EngineResult result = await engine.Drives.ReorderAsync(order, CancellationToken.None).ConfigureAwait(true);
            if (!result.Succeeded)
            {
                _logger.LogWarning("The new drive order was not stored: {Kind}.", result.Error!.Kind);
                Synchronize();
                return false;
            }

            return true;
        }
        catch (EngineException exception)
        {
            _services.Session.ReportUnreachable(exception);
            Synchronize();
            return false;
        }
    }

    /// <summary>Connects, disconnects or cancels, as the row's first button shows (DRV-008, UIS-022).</summary>
    /// <param name="row">The row.</param>
    /// <returns>A task.</returns>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleAsync(DriveRowViewModel? row)
    {
        if (row is null || !row.CanToggle)
        {
            return;
        }

        switch (row.ToggleAction)
        {
            case DriveToggleAction.Cancel:
                await _runner.CancelAsync(row.Id).ConfigureAwait(true);
                break;
            case DriveToggleAction.Disconnect:
                await RunAsync(row, () => _runner.DisconnectAsync(row.Id)).ConfigureAwait(true);
                break;
            default:
                await ConnectRowAsync(row).ConfigureAwait(true);
                break;
        }
    }

    private Task ConnectRowAsync(DriveRowViewModel row, bool? openFileManager = null) =>
        RunAsync(row, () => row.Snapshot.Status.State == DriveState.SignInRequired
            ? _runner.SignInAsync(row.Id, openFileManager)
            : _runner.ConnectAsync(row.Id, openFileManager: openFileManager));

    /// <summary>Opens the drive's properties (DRV-012).</summary>
    /// <param name="row">The row.</param>
    /// <returns>A task.</returns>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task EditAsync(DriveRowViewModel? row)
    {
        if (row is not { CanEdit: true })
        {
            return;
        }

        SelectedRow = row;
        await _services.Navigation.OpenEditDriveAsync(row.Id).ConfigureAwait(true);
    }

    /// <summary>Opens the mounted drive in the file manager (DRV-014).</summary>
    /// <param name="row">The row.</param>
    /// <returns>A task.</returns>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task OpenAsync(DriveRowViewModel? row)
    {
        if (row is not { CanOpen: true })
        {
            return;
        }

        await _runner.OpenAsync(row.Snapshot).ConfigureAwait(true);
    }

    /// <summary>Browses a mounted drive and opens its item operations.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task MoreActionsAsync(DriveRowViewModel? row)
    {
        if (row is not { CanOpen: true } || !IsReady)
            return;

        SelectedRow = row;
        await RunAsync(row, () => _itemBrowser.OpenAsync(row.Snapshot)).ConfigureAwait(true);
    }

    [RelayCommand]
    private Task SpeedTestAsync(DriveRowViewModel? row)
    {
        if (row is not { CanSpeedTest: true } || !IsReady || _services.Session.Engine is not { } engine)
            return Task.CompletedTask;

        SelectedRow = row;
        return RunAsync(row, () =>
        {
            new DriveSpeedTestDialog(row.Snapshot, engine.Items, _services.Session, _services.Localizer).ShowDialog();
            return Task.CompletedTask;
        });
    }

    /// <summary>Removes the drive after the confirmation that names it (DRV-013).</summary>
    /// <param name="row">The row.</param>
    /// <returns>A task.</returns>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task RemoveAsync(DriveRowViewModel? row)
    {
        if (row is not { CanRemove: true })
        {
            return;
        }

        await RunAsync(row, () => _runner.RemoveAsync(row.Snapshot)).ConfigureAwait(true);
    }

    /// <summary>Connects selected disconnected drives in list order.</summary>
    [RelayCommand]
    private async Task ConnectSelectedAsync()
    {
        foreach (DriveRowViewModel row in _selectedRows.ToArray())
        {
            if (row is { CanToggle: true, ToggleAction: DriveToggleAction.Connect })
                await ToggleAsync(row).ConfigureAwait(true);
        }
    }

    /// <summary>Disconnects selected connected drives in list order.</summary>
    [RelayCommand]
    private async Task DisconnectSelectedAsync()
    {
        foreach (DriveRowViewModel row in _selectedRows.ToArray())
        {
            if (row is { CanToggle: true, ToggleAction: DriveToggleAction.Disconnect })
                await ToggleAsync(row).ConfigureAwait(true);
        }
    }

    /// <summary>Asks for confirmation and removes each selected drive.</summary>
    [RelayCommand]
    private async Task RemoveSelectedAsync()
    {
        foreach (DriveRowViewModel row in _selectedRows.ToArray())
        {
            if (row.CanRemove)
                await RemoveAsync(row).ConfigureAwait(true);
        }
    }

    /// <summary>Enter on a row opens a connected drive or connects according to the general settings.</summary>
    /// <param name="row">The row.</param>
    /// <returns>A task.</returns>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task DefaultActionAsync(DriveRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        if (row.CanOpen)
        {
            await OpenAsync(row).ConfigureAwait(true);
        }
        else if (row is { ToggleAction: DriveToggleAction.Connect, CanToggle: true })
        {
            await ToggleAsync(row).ConfigureAwait(true);
        }
    }

    /// <summary>Double-click opens the mount, connecting first when necessary.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task OpenRowAsync(DriveRowViewModel? row) => row switch
    {
        { CanOpen: true } => OpenAsync(row),
        { ToggleAction: DriveToggleAction.Connect, CanToggle: true } => ConnectRowAsync(row, openFileManager: true),
        _ => Task.CompletedTask,
    };

    /// <summary>
    /// The Delete key: removes the selected drives, each after its own confirmation, or the given drive when only
    /// one is selected.
    /// </summary>
    /// <param name="row">The focused row.</param>
    /// <returns>A task.</returns>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RemoveSelectionAsync(DriveRowViewModel? row) =>
        _selectedRows.Count > 1 ? RemoveSelectedAsync() : RemoveAsync(row ?? SelectedRow);

    /// <summary>
    /// Shows the details of a drive: selects it, and in the compact layout opens the details in place of the table
    /// (Alt+Enter, the row menu's Details). A row of a multi-selection keeps the selection: the details then show
    /// the selected drives with their Connect, Disconnect and Remove (the compact layout's way to them).
    /// </summary>
    /// <param name="row">The drive.</param>
    [RelayCommand]
    private void ShowDetails(DriveRowViewModel? row)
    {
        row ??= SelectedRow;
        if (row is null || !Rows.Contains(row))
        {
            return;
        }

        if (!(HasMultipleSelection && _selectedRows.Contains(row)))
        {
            SelectedRow = row;
            SetSelectedRows([row]);
        }

        if (IsCompact)
        {
            IsDetailsPageOpen = true;
        }
    }

    /// <summary>Returns from the compact layout's details to the table ("‹ Drives", Escape).</summary>
    [RelayCommand]
    private void CloseDetails() => IsDetailsPageOpen = false;

    /// <summary>Empties the search and sets the filter back to every drive (the no-match line's link).</summary>
    [RelayCommand]
    private void ClearFilter()
    {
        SearchText = string.Empty;
        Filter = DriveListFilter.All;
    }

    /// <summary>
    /// Sorts by a column header (docs/UI.md, "Drives"): a new column sorts ascending, the same column again
    /// descending, a third time returns to the manual order. Persisted like the sort menu's choice.
    /// </summary>
    /// <param name="columnKey">The column's key (<see cref="DrivePresentation.NameColumn"/> ...).</param>
    /// <returns>A task.</returns>
    [RelayCommand]
    private Task SortByColumnAsync(string? columnKey)
    {
        if (DrivePresentation.GetSortField(columnKey) is not { } clicked)
        {
            return Task.CompletedTask;
        }

        (DriveSortField field, SortDirection direction) = DrivePresentation.NextSort(SortField, SortDirection, clicked);
        return ApplySortAsync(field, direction);
    }

    /// <summary>Carries out an action offered under a failed drive's error in the details (the connection-error dialog's choices).</summary>
    /// <param name="action">The action.</param>
    /// <returns>A task.</returns>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ErrorActionAsync(DriveErrorActionViewModel? action)
    {
        if (action is not { IsEnabled: true } || !Rows.Contains(action.Row))
        {
            return;
        }

        DriveRowViewModel row = action.Row;
        switch (action.Choice)
        {
            case ConnectionErrorChoice.Retry or ConnectionErrorChoice.SignIn:
                await RunAsync(row, () => _runner.RunChoiceAsync(row.Id, action.Choice)).ConfigureAwait(true);
                break;
            case ConnectionErrorChoice.Edit:
                await EditAsync(row).ConfigureAwait(true);
                break;
            default:
                await _runner.RunChoiceAsync(row.Id, action.Choice).ConfigureAwait(true);
                break;
        }
    }

    /// <summary>Copies the mount point or the address of the drive in the details to the clipboard.</summary>
    /// <param name="target"><see cref="MountPointTarget"/> or <see cref="AddressTarget"/>.</param>
    [RelayCommand]
    private void Copy(string? target)
    {
        if (DetailRow is not { } row)
        {
            return;
        }

        string text = target == AddressTarget ? row.AddressText : row.MountPointText;
        if (text.Length == 0 || !ClipboardWriter(text))
        {
            return;
        }

        CopiedTarget = target;
        _ = ForgetCopiedAsync(++_copyGeneration);
    }

    /// <summary>Chooses the sort field (persisted in the settings).</summary>
    /// <param name="field">The field.</param>
    /// <returns>A task.</returns>
    [RelayCommand]
    private Task SortByAsync(DriveSortField field) => ApplySortAsync(field, SortDirection);

    /// <summary>Chooses the sort direction (persisted in the settings).</summary>
    /// <param name="direction">The direction.</param>
    /// <returns>A task.</returns>
    [RelayCommand]
    private Task SetSortDirectionAsync(SortDirection direction) => ApplySortAsync(SortField, direction);

    private async Task ApplySortAsync(DriveSortField field, SortDirection direction)
    {
        if (field == SortField && direction == SortDirection)
        {
            return;
        }

        SortField = field;
        SortDirection = direction;
        UpdateSortChecks();
        Synchronize();

        if (_services.Session.Engine is not { } engine)
        {
            return;
        }

        try
        {
            AppSettings settings = _settings ?? await engine.Settings.GetAsync(CancellationToken.None).ConfigureAwait(true);
            AppSettings changed = settings with { DriveList = new DriveListSettings { SortField = field, Direction = direction } };
            SettingsUpdateResult result = await engine.Settings.UpdateSectionsAsync(changed, SettingsSections.DriveList, CancellationToken.None).ConfigureAwait(true);
            if (result.Succeeded)
            {
                _settings = changed;
            }
            else
            {
                _logger.LogWarning("The sort order of the drive list was not stored: {Outcome}.", result.Outcome);
            }
        }
        catch (EngineException exception)
        {
            _services.Session.ReportUnreachable(exception);
        }
    }

    private async Task RunAsync(DriveRowViewModel row, Func<Task> work)
    {
        row.IsCommandRunning = true;
        try
        {
            await work().ConfigureAwait(true);
        }
        finally
        {
            row.IsCommandRunning = false;
        }
    }

    private async Task LoadSettingsAsync()
    {
        if (_services.Session.Engine is not { } engine || _services.Session.ConnectionState != EngineConnectionState.Connected)
        {
            return;
        }

        try
        {
            AppSettings settings = await engine.Settings.GetAsync(CancellationToken.None).ConfigureAwait(true);
            ApplySettings(settings);
        }
        catch (EngineException exception)
        {
            _logger.LogInformation(exception, "The drive list's sort order could not be read; the manual order is shown.");
        }
        catch (OperationCanceledException)
        {
            // The engine went away while answering; the next connection reads the settings again.
        }
    }

    private void ApplySettings(AppSettings settings)
    {
        _settings = settings;
        if (settings.DriveList.SortField == SortField && settings.DriveList.Direction == SortDirection)
        {
            return;
        }

        SortField = settings.DriveList.SortField;
        SortDirection = settings.DriveList.Direction;
        UpdateSortChecks();
        Synchronize();
    }

    private void UpdateSortChecks()
    {
        foreach (SortOptionViewModel option in SortFields)
        {
            option.IsChecked = option.Field == SortField;
        }

        foreach (SortOptionViewModel option in SortDirections)
        {
            option.IsChecked = option.Direction == SortDirection;
            option.IsEnabled = SortField != DriveSortField.Manual;
        }

        OnPropertyChanged(nameof(CanReorder));
    }

    private void ApplyFilter()
    {
        DriveRowViewModel? kept = SelectedRow;
        _view?.Refresh();
        if (_selectedRows.Any(row => !Matches(row)))
        {
            SetSelectedRows([.. _selectedRows.Where(Matches)]);
        }

        // The selected drive stays selected while it matches; otherwise the first match is shown in the details.
        SelectedRow = kept is not null && Matches(kept) ? kept : VisibleRows.FirstOrDefault();
        OnPropertyChanged(nameof(IsFiltered));
        OnPropertyChanged(nameof(HasNoMatch));
        OnPropertyChanged(nameof(CanReorder));
    }

    private string CopyName(string target, string labelKey) => _services.Localizer.Format(
        UiStringKeys.Common.NameWithDetail,
        _services.Localizer[CopiedTarget == target ? UiStringKeys.Drives.DetailCopied : UiStringKeys.Drives.DetailCopy],
        _services.Localizer[labelKey]);

    private System.Windows.Data.ListCollectionView CreateView() =>
        new(Rows) { Filter = item => item is DriveRowViewModel row && Matches(row) };

    private async Task ForgetCopiedAsync(int generation)
    {
        await Task.Delay(CopiedFeedback, _services.Time).ConfigureAwait(true);
        if (generation == _copyGeneration)
        {
            CopiedTarget = null;
        }
    }

    private static bool WriteToClipboard(string text)
    {
        try
        {
            System.Windows.Clipboard.SetDataObject(text, copy: true);
            return true;
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            // Another program holds the clipboard; nothing was copied and the link keeps its caption.
            return false;
        }
    }

    private DriveRowContext CreateContext() => new(
        _services.Localizer,
        _profile,
        [.. _services.Session.Drives.Select(drive => drive.Definition)],
        IsReady,
        _services.Time.GetUtcNow());

    private void OnDriveChanged(object? sender, DriveChange change)
    {
        // Status does not change the manual order, drive names or storage types.
        if (change is { Kind: DriveChangeKind.StatusChanged, Drive: { } drive }
            && (SortField is DriveSortField.Manual or DriveSortField.Name or DriveSortField.StorageType) && !IsFiltered
            && Rows.FirstOrDefault(row => row.Id == change.DriveId) is { } changed)
        {
            changed.Update(drive, CreateContext());
            if (_selectedRows.Contains(changed))
            {
                OnPropertyChanged(nameof(CanConnectSelected));
                OnPropertyChanged(nameof(CanDisconnectSelected));
                OnPropertyChanged(nameof(CanRemoveSelected));
            }

            return;
        }

        Synchronize();
    }

    private void OnDrivesReloaded(object? sender, EventArgs e) => Synchronize();

    private void OnStatusChanged(object? sender, EngineStatus status)
    {
        _profile = new CapabilityProfile(status.Facts);
        Synchronize();
    }

    private void OnLockChanged(object? sender, AppLockChangedEventArgs e) => Synchronize();

    private void OnConnectionChanged(object? sender, EventArgs e)
    {
        _profile = new CapabilityProfile(_services.Session.Status.Facts);
        Synchronize();
        if (_services.Session.ConnectionState == EngineConnectionState.Connected)
        {
            _ = LoadSettingsAsync();
        }
    }

    private void OnSettingsChanged(object? sender, AppSettingsChangedEventArgs e)
    {
        if (e is not null)
        {
            ApplySettings(e.Current);
        }
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        Synchronize();
        OnPropertyChanged(nameof(CopyMountPointName));
        OnPropertyChanged(nameof(CopyAddressName));
        OnPropertyChanged(nameof(SpeedTestLabel));
    }
}
