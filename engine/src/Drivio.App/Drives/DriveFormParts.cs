using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using MahApps.Metro.IconPacks;
using Drivio.Core.Capabilities;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Policy;
using Drivio.Core.Providers;
using Drivio.Core.Settings;
using Drivio.Localization;

namespace Drivio.App.Drives;

/// <summary>One entry of the storage list: a storage kind with its generic glyph (STO-001) and its group.</summary>
internal sealed partial class StorageTileViewModel : ObservableObject
{
    /// <summary>Creates the tile.</summary>
    /// <param name="descriptor">The storage kind.</param>
    /// <param name="availability">Whether the kind can be used in this build.</param>
    /// <param name="unavailableText">The tool-tip of a tile that cannot be used; <see langword="null"/> otherwise.</param>
    public StorageTileViewModel(ProviderDescriptor descriptor, CapabilityAnswer availability, string? unavailableText)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        Descriptor = descriptor;
        IsAvailable = availability.IsAvailable;
        UnavailableText = unavailableText;
        Group = StorageGroups.Info(StorageGroups.Of(descriptor));
    }

    /// <summary>The storage kind.</summary>
    public ProviderDescriptor Descriptor { get; }

    /// <summary>The group of the storage list the kind is listed in (what the user needs to have ready).</summary>
    public StorageGroupInfo Group { get; }

    /// <summary>The storage key.</summary>
    public string Key => Descriptor.Key;

    /// <summary>The name on the tile (not translated).</summary>
    public string Name => Descriptor.DisplayName;

    /// <summary>The generic glyph.</summary>
    public PackIconMaterialKind Glyph => DrivePresentation.GetStorageGlyph(Descriptor);

    /// <summary>The tile's automation id: <c>DriveForm_Tile_&lt;key&gt;</c>.</summary>
    public string AutomationId => "DriveForm_Tile_" + Key;

    /// <summary>
    /// The string key of a detail after the name, for a name that the list shows more than once (OneDrive for
    /// personal and for business accounts): the catalogue category; <see langword="null"/> for a unique name.
    /// </summary>
    public string? DetailKey { get; internal set; }

    /// <summary>What a screen reader announces for the entry: the name, with the detail when there is one.</summary>
    public string AccessibleName => DetailKey is null
        ? Name
        : Drivio.App.Localization.LocalizationSource.Current.Localizer.Format(UiStringKeys.Common.NameWithDetail, Name, Drivio.App.Localization.LocalizationSource.Current.Localizer[DetailKey]);

    /// <summary>The visible label: what a screen reader announces for the item (never the type name).</summary>
    /// <returns>The storage kind's name, with its detail when the name is not unique.</returns>
    public override string ToString() => AccessibleName;

    /// <summary>True when the kind can be used in this build.</summary>
    public bool IsAvailable { get; }

    /// <summary>The tool-tip of a tile that cannot be used (the capability profile's reason); <see langword="null"/> otherwise.</summary>
    public string? UnavailableText { get; }
}

/// <summary>
/// One catalogue category of the storage gallery with its tiles in catalogue order. The categories are no longer
/// shown as tabs (the list is grouped by <see cref="StorageGroup"/>); they remain the unit of the administrator
/// policy that hides a category's storages, and the order in which tiles are listed.
/// </summary>
internal sealed partial class GalleryTabViewModel : ObservableObject
{
    /// <summary>Creates the tab.</summary>
    /// <param name="category">The category.</param>
    /// <param name="tiles">The tiles in gallery order.</param>
    public GalleryTabViewModel(ProviderCategory category, IReadOnlyList<StorageTileViewModel> tiles)
    {
        Category = category;
        Tiles = tiles;
    }

    /// <summary>The category.</summary>
    public ProviderCategory Category { get; }

    /// <summary>The caption's string key.</summary>
    public string TextKey => ProviderStringKeys.Category(Category);

    /// <summary>The tab's glyph.</summary>
    public PackIconMaterialKind Glyph => DrivePresentation.GetCategoryGlyph(Category);

    /// <summary>The tab's automation id.</summary>
    public string AutomationId => "DriveForm_Tab_" + Category;

    /// <summary>The visible label: what a screen reader announces for the item (never the type name).</summary>
    /// <returns>The category's name in the language in force.</returns>
    public override string ToString() => Drivio.App.Localization.LocalizationSource.Current.Localizer[TextKey];

    /// <summary>The tiles in gallery order.</summary>
    public IReadOnlyList<StorageTileViewModel> Tiles { get; }

    /// <summary>The height of the tile box: four rows at least, growing with the tiles (three per row, 24 high).</summary>
    public double BoxHeight => Math.Max(4, (Tiles.Count + 2) / 3) * 24 + 4;

    /// <summary>True when this tab is shown.</summary>
    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

/// <summary>One optional category filter of the storage list; a null category shows every policy-visible kind.</summary>
internal sealed class GalleryCategoryFilter
{
    public GalleryCategoryFilter(ProviderCategory? category, string textKey)
    {
        Category = category;
        TextKey = textKey;
    }

    /// <summary>The catalogue category, or null for All.</summary>
    public ProviderCategory? Category { get; }

    /// <summary>The localized caption's key.</summary>
    public string TextKey { get; }

    /// <summary>The category name in the current interface language.</summary>
    public override string ToString() => Drivio.App.Localization.LocalizationSource.Current.Localizer[TextKey];
}

/// <summary>
/// The storage list of the add form's Storage step (STO-001, UIS-031): one searchable list grouped by what the user
/// needs to have ready (<see cref="StorageGroups"/>), in catalogue order within a group. Kinds the gallery does not
/// offer (hidden, legacy, retired, not implementable) are not shown; kinds no registered provider serves are left
/// out as the catalogue prescribes, and shown disabled with the reason only while the engine has not reported its
/// machine facts. The administrator policy still hides whole catalogue categories (<see cref="Tabs"/>).
/// </summary>
internal sealed partial class GalleryViewModel : ObservableObject
{
    private readonly Action<StorageTileViewModel?> _selected;
    private readonly IReadOnlyList<StorageTileViewModel> _ordered;

    /// <summary>Creates the gallery.</summary>
    /// <param name="profile">The capability profile of the engine's machine.</param>
    /// <param name="localizer">The texts.</param>
    /// <param name="selected">Called when the chosen tile changes.</param>
    public GalleryViewModel(ICapabilityProfile profile, ILocalizer localizer, Action<StorageTileViewModel?> selected)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(selected);
        _selected = selected;
        bool factsKnown = profile.Facts.GatheredUtc is not null || profile.Facts.ImplementedStorageKeys.Count > 0;
        MachinePolicy policy = profile.Facts.Policy ?? MachinePolicy.None;

        // An administrator policy may hide the whole gallery, hide individual tabs, hide the NAS vendor presets
        // and - as the one "show-more" switch - reveal the implementable hidden/legacy kinds.
        IEnumerable<ProviderCategory> categories = policy.HideAllStorageTabs
            ? []
            : Enum.GetValues<ProviderCategory>().Where(category => IsCategoryShown(category, policy));
        Tabs =
        [
            .. categories.Select(category => new GalleryTabViewModel(
                category,
                [.. BuildTiles(category, profile, localizer, factsKnown, policy)])),
        ];
        EmptyText = policy.HideAllStorageTabs ? localizer[UiStringKeys.DriveForm.GalleryDisabledByPolicy] : null;

        // The list: grouped by what the user needs, catalogue order (category, then gallery order) inside a group,
        // except that the server group starts with the protocols and NAS presets (WebDAV, SFTP, FTP, ...).
        _ordered = [.. Tabs.SelectMany(tab => tab.Tiles).Select((tile, index) => (tile, index))
            .OrderBy(entry => entry.tile.Group.Group)
            .ThenBy(entry => entry.tile.Group.Group == StorageGroup.Server && entry.tile.Descriptor.Category != ProviderCategory.Nas)
            .ThenBy(entry => entry.index)
            .Select(entry => entry.tile)];

        // A name the list holds more than once is told apart by its catalogue category.
        foreach (IGrouping<string, StorageTileViewModel> same in _ordered.GroupBy(tile => tile.Name, StringComparer.CurrentCultureIgnoreCase).Where(group => group.Count() > 1))
        {
            foreach (StorageTileViewModel tile in same)
            {
                tile.DetailKey = ProviderStringKeys.Category(tile.Descriptor.Category);
            }
        }
        CategoryFilters = [new(null, UiStringKeys.Drives.FilterAll), .. Tabs.Select(tab => new GalleryCategoryFilter(tab.Category, tab.TextKey))];
        SelectedCategoryFilter = CategoryFilters[0];
    }

    /// <summary>The catalogue categories the administrator policy shows: Personal, Business, Enterprise, NAS, in that order; empty when the policy hides the whole gallery.</summary>
    public IReadOnlyList<GalleryTabViewModel> Tabs { get; }

    /// <summary>All followed by the catalogue categories allowed by machine policy.</summary>
    public IReadOnlyList<GalleryCategoryFilter> CategoryFilters { get; }

    /// <summary>The category shown in the list; All is selected initially and does not alter the chosen storage.</summary>
    [ObservableProperty]
    public partial GalleryCategoryFilter? SelectedCategoryFilter { get; set; }

    /// <summary>
    /// The entries of the storage list as shown: every tile that matches <see cref="SearchText"/>, ordered by group
    /// (Browser, Account, Server, Keys) and by catalogue order inside a group. The view groups them by
    /// <see cref="StorageTileViewModel.Group"/>.
    /// </summary>
    public System.Collections.ObjectModel.ObservableCollection<StorageTileViewModel> Tiles { get; } = [];

    /// <summary>The search text of the storage list: matches the storage's name, key and group heading, across groups.</summary>
    [ObservableProperty]
    public partial string SearchText { get; set; } = string.Empty;

    /// <summary>True when the search leaves no entry to show (the list says so instead).</summary>
    [ObservableProperty]
    public partial bool HasNoMatch { get; private set; }

    /// <summary>
    /// The selection of the list control: the chosen tile while the search shows it, otherwise <see langword="null"/>.
    /// The list clears its selection when the chosen tile is filtered out; that does not unchoose the storage.
    /// </summary>
    public StorageTileViewModel? ListSelection
    {
        get => SelectedTile is { } tile && Tiles.Contains(tile) ? tile : null;
        set
        {
            if (value is not null)
            {
                SelectedTile = value;
            }

            OnPropertyChanged();
        }
    }

    /// <summary>The empty-state message when the administrator policy hides the whole gallery; <see langword="null"/> when the gallery has tabs.</summary>
    public string? EmptyText { get; }

    /// <summary>True when the gallery has no tab (the administrator policy hid the whole add-drive gallery).</summary>
    public bool IsEmpty => Tabs.Count == 0;

    /// <summary>The tab shown.</summary>
    [ObservableProperty]
    public partial GalleryTabViewModel? SelectedTab { get; set; }

    /// <summary>The chosen tile.</summary>
    [ObservableProperty]
    public partial StorageTileViewModel? SelectedTile { get; set; }

    /// <summary>Every tile of every tab.</summary>
    public IEnumerable<StorageTileViewModel> AllTiles => Tabs.SelectMany(tab => tab.Tiles);

    /// <summary>Shows a tab and chooses its first usable tile (the first tile of a tab is preselected).</summary>
    /// <param name="tab">The tab.</param>
    public void SelectTab(GalleryTabViewModel tab)
    {
        ArgumentNullException.ThrowIfNull(tab);
        SelectedTab = tab;
        if (SelectedTile is null || !tab.Tiles.Contains(SelectedTile))
        {
            SelectedTile = tab.Tiles.FirstOrDefault(tile => tile.IsAvailable);
        }
    }

    /// <summary>Chooses the tile of a storage kind and shows its tab.</summary>
    /// <param name="storageKey">The storage key.</param>
    /// <returns><see langword="true"/> when the gallery has a usable tile of that kind.</returns>
    public bool SelectStorage(string storageKey)
    {
        StorageTileViewModel? tile = AllTiles.FirstOrDefault(candidate => candidate.Key == storageKey && candidate.IsAvailable);
        if (tile is null)
        {
            return false;
        }

        SelectedTab = Tabs.First(tab => tab.Tiles.Contains(tile));
        SelectedTile = tile;
        return true;
    }

    /// <summary>Shows the first tab that has a usable tile (Personal when every kind is implemented) and chooses its first tile. Does nothing when the policy hides every tab.</summary>
    public void SelectDefault()
    {
        GalleryTabViewModel? tab = Tabs.FirstOrDefault(candidate => candidate.Tiles.Any(tile => tile.IsAvailable)) ?? Tabs.FirstOrDefault();
        if (tab is not null)
        {
            SelectTab(tab);
        }
    }

    partial void OnSelectedTabChanged(GalleryTabViewModel? value)
    {
        foreach (GalleryTabViewModel tab in Tabs)
        {
            tab.IsSelected = ReferenceEquals(tab, value);
        }

        if (value is not null && (SelectedTile is null || !value.Tiles.Contains(SelectedTile)))
        {
            SelectedTile = value.Tiles.FirstOrDefault(tile => tile.IsAvailable);
        }
    }

    partial void OnSelectedTileChanged(StorageTileViewModel? oldValue, StorageTileViewModel? newValue)
    {
        if (newValue is { IsAvailable: false })
        {
            SelectedTile = oldValue;
            return;
        }

        OnPropertyChanged(nameof(ListSelection));
        _selected(newValue);
    }

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    partial void OnSelectedCategoryFilterChanged(GalleryCategoryFilter? value) => ApplyFilter();

    private void ApplyFilter()
    {
        string[] words = (SearchText ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        ProviderCategory? category = SelectedCategoryFilter?.Category;
        StorageTileViewModel[] shown = [.. _ordered.Where(tile =>
            (category is null || tile.Descriptor.Category == category) && words.All(word => Matches(tile, word)))];
        if (!shown.SequenceEqual(Tiles))
        {
            // Rebuilt in order so that the view creates its groups in list order again.
            Tiles.Clear();
            foreach (StorageTileViewModel tile in shown)
            {
                Tiles.Add(tile);
            }
        }

        HasNoMatch = Tiles.Count == 0 && _ordered.Count > 0;
        OnPropertyChanged(nameof(ListSelection));
    }

    private static bool Matches(StorageTileViewModel tile, string word) =>
        tile.AccessibleName.Contains(word, StringComparison.CurrentCultureIgnoreCase)
        || tile.Key.Contains(word, StringComparison.OrdinalIgnoreCase)
        || tile.Group.ToString().Contains(word, StringComparison.CurrentCultureIgnoreCase);

    private static bool IsCategoryShown(ProviderCategory category, MachinePolicy policy) => category switch
    {
        ProviderCategory.Personal => policy.ShowPersonalTab,
        ProviderCategory.Business => policy.ShowBusinessTab,
        ProviderCategory.Enterprise => policy.ShowEnterpriseTab,
        ProviderCategory.Nas => policy.ShowNasTab,
        _ => true,
    };

    private static IEnumerable<StorageTileViewModel> BuildTiles(
        ProviderCategory category, ICapabilityProfile profile, ILocalizer localizer, bool factsKnown, MachinePolicy policy)
    {
        foreach (ProviderDescriptor descriptor in GalleryDescriptors(category, policy))
        {
            StorageKindPolicy? kindPolicy = policy.ForStorage(descriptor.Key);
            if (kindPolicy?.Hidden == true)
            {
                continue;
            }

            // The NAS vendor presets (brand presets of the WebDAV entry) can be hidden by policy.
            if (category == ProviderCategory.Nas && !policy.ShowNasVendorPresets && descriptor.Preset.ServerBrand is not null)
            {
                continue;
            }

            CapabilityAnswer usable = profile.CanUseStorage(descriptor.Key);
            if (usable.IsAvailable)
            {
                yield return new StorageTileViewModel(descriptor, usable, null);
            }
            else if (!factsKnown || kindPolicy?.Disabled == true)
            {
                string reason = usable.Argument is { } argument ? localizer.Format(usable.ReasonKey!, argument) : localizer[usable.ReasonKey!];
                yield return new StorageTileViewModel(descriptor, usable, localizer.Format(UiStringKeys.DriveForm.GalleryUnavailableTooltip, reason));
            }
        }
    }

    /// <summary>
    /// The catalogue entries of a tab to build tiles from: the ordinary gallery entries, plus - when the policy
    /// shows retired kinds - the implementable hidden and legacy entries (never non-implementable or retired
    /// ones).
    /// </summary>
    private static IEnumerable<ProviderDescriptor> GalleryDescriptors(ProviderCategory category, MachinePolicy policy)
    {
        foreach (ProviderDescriptor descriptor in StorageCatalog.GetGallery(category))
        {
            yield return descriptor;
        }

        if (policy.ShowRetiredKinds)
        {
            foreach (ProviderDescriptor descriptor in StorageCatalog.GetByCategory(category))
            {
                if (descriptor.IsImplementable && descriptor.Visibility is ProviderVisibility.Hidden or ProviderVisibility.Legacy)
                {
                    yield return descriptor;
                }
            }
        }
    }
}

/// <summary>One entry of the drive-letter list: a letter with what holds it (DRV-004).</summary>
/// <param name="Letter">The letter; <see langword="null"/> for "choose a free letter at each connection".</param>
/// <param name="Text">The entry's text: <c>R:</c> with the occupant's description.</param>
/// <param name="IsSelectable">False for letters something else holds (listed, but not choosable).</param>
internal sealed record DriveLetterOption(char? Letter, string Text, bool IsSelectable)
{
    /// <summary>The entry's text: what UI Automation announces for the entry (not the record's member list).</summary>
    /// <returns><see cref="Text"/>.</returns>
    public override string ToString() => Text;

    /// <summary>Builds the letter list from the engine's description of the letters.</summary>
    /// <param name="letters">The engine's 26 entries.</param>
    /// <param name="localizer">The texts.</param>
    /// <returns>The entries: automatic first, then the offered letters from Z down to D.</returns>
    public static IReadOnlyList<DriveLetterOption> FromEngine(IReadOnlyList<DriveLetterDescription> letters, ILocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(letters);
        ArgumentNullException.ThrowIfNull(localizer);
        var options = new List<DriveLetterOption> { Automatic(localizer) };
        foreach (DriveLetterDescription letter in letters.Where(letter => letter.IsOffered).OrderByDescending(letter => letter.Letter))
        {
            string text = letter.Letter + ":";
            if (letter.UseLabelKey is { } useKey)
            {
                text += " " + localizer.Format(useKey, letter.DriveName ?? string.Empty);
            }

            string? detail = letter.VolumeLabel ?? letter.RemotePath;
            if (!string.IsNullOrWhiteSpace(detail) && letter.MountedDriveId is null && letter.ReservedByDriveId is null)
            {
                text += " " + detail.Trim();
            }

            options.Add(new DriveLetterOption(letter.Letter, text, letter.IsSelectable));
        }

        return options;
    }

    /// <summary>Builds the letter list without an engine: the offered letters, those named by other drives marked as reserved.</summary>
    /// <param name="drives">Every drive.</param>
    /// <param name="forDriveId">The drive being edited; <see langword="null"/> for a new one.</param>
    /// <param name="localizer">The texts.</param>
    /// <returns>The entries.</returns>
    public static IReadOnlyList<DriveLetterOption> FromDefinitions(IReadOnlyList<DriveDefinition> drives, Guid? forDriveId, ILocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(drives);
        ArgumentNullException.ThrowIfNull(localizer);
        var reserved = new HashSet<char>(DriveLetters.GetNamedLetters(drives, forDriveId));
        var options = new List<DriveLetterOption> { Automatic(localizer) };
        foreach (char letter in DriveLetters.Offered)
        {
            bool taken = reserved.Contains(letter);
            options.Add(new DriveLetterOption(letter, taken ? letter + ": " + localizer[EngineStringKeys.LetterReserved] : letter + ":", !taken));
        }

        return options;
    }

    private static DriveLetterOption Automatic(ILocalizer localizer) => new(null, localizer[DriveStringKeys.Choices.LetterAutomatic], true);
}

/// <summary>One choice of the refresh interval (OPT-005, OPT-006): automatic, or a fixed number of seconds.</summary>
/// <param name="Seconds">The interval; <see langword="null"/> for automatic.</param>
/// <param name="Text">The entry's text.</param>
internal sealed record RefreshIntervalOption(int? Seconds, string Text)
{
    /// <summary>The visible label: what a screen reader announces for the item (never the type name).</summary>
    /// <returns><see cref="Text"/>.</returns>
    public override string ToString() => Text;
}

/// <summary>One choice of the conflict rule of quick copy and move.</summary>
internal sealed partial class ConflictOptionViewModel : ObservableObject
{
    private readonly AdvancedOptionsViewModel _owner;

    /// <summary>Creates the choice.</summary>
    /// <param name="policy">The rule.</param>
    /// <param name="owner">The advanced options.</param>
    public ConflictOptionViewModel(QuickOperationConflictPolicy policy, AdvancedOptionsViewModel owner)
    {
        Policy = policy;
        _owner = owner;
    }

    /// <summary>The rule.</summary>
    public QuickOperationConflictPolicy Policy { get; }

    /// <summary>The caption's string key.</summary>
    public string TextKey => SettingsStringKeys.ConflictPolicyLabel(Policy);

    /// <summary>The automation id of the radio button.</summary>
    public string AutomationId => "DriveForm_Advanced_Conflict_" + Policy;

    /// <summary>The visible label: what a screen reader announces for the item (never the type name).</summary>
    /// <returns>The policy's caption in the language in force.</returns>
    public override string ToString() => Drivio.App.Localization.LocalizationSource.Current.Localizer[TextKey];

    /// <summary>True when this rule is chosen.</summary>
    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    partial void OnIsSelectedChanged(bool value)
    {
        if (value)
        {
            _owner.Conflict = Policy;
        }
    }
}

/// <summary>
/// The advanced options block (section 4, OPT-001 .. OPT-009): capacity, speed caps, file preview, instant
/// properties, background refresh with its interval, keep modified dates, process monitoring, process access,
/// quick operations with the conflict rule. Options the machine or the storage cannot honour are disabled with the capability
/// profile's reason as tool-tip; the capacity box is hidden for storages that report their capacity.
/// </summary>
internal sealed partial class AdvancedOptionsViewModel : ObservableObject, System.ComponentModel.INotifyDataErrorInfo
{
    private readonly ILocalizer _localizer;
    private readonly Action _edited;
    private bool _loading;

    /// <summary>Creates the block.</summary>
    /// <param name="localizer">The texts.</param>
    /// <param name="edited">Called when the user changes an option.</param>
    public AdvancedOptionsViewModel(ILocalizer localizer, Action edited)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(edited);
        _localizer = localizer;
        _edited = edited;
        _loading = true;
        try
        {
            ConflictOptions = [.. Enum.GetValues<QuickOperationConflictPolicy>().Select(policy => new ConflictOptionViewModel(policy, this))];
            RefreshIntervals = BuildIntervals(localizer);
            ProcessAccess = new ProcessAccessPolicyViewModel(Edited);
            SelectedRefreshInterval = RefreshIntervals[0];
            ConflictOptions[0].IsSelected = true;
        }
        finally
        {
            _loading = false;
        }
    }

    /// <summary>The declared total capacity in GB as typed; empty for "not set".</summary>
    [ObservableProperty]
    public partial string CapacityText { get; set; } = string.Empty;

    /// <summary>True when the storage kind does not report its capacity, so that one can be declared.</summary>
    [ObservableProperty]
    public partial bool ShowsCapacity { get; private set; } = true;

    /// <summary>Cap the download speed.</summary>
    [ObservableProperty]
    public partial bool LimitDownload { get; set; }

    /// <summary>The download cap in MB/s as typed.</summary>
    [ObservableProperty]
    public partial string DownloadText { get; set; } = string.Empty;

    /// <summary>Cap the upload speed.</summary>
    [ObservableProperty]
    public partial bool LimitUpload { get; set; }

    /// <summary>The upload cap in MB/s as typed.</summary>
    [ObservableProperty]
    public partial string UploadText { get; set; } = string.Empty;

    /// <summary>True when speed caps can be applied on this machine.</summary>
    [ObservableProperty]
    public partial bool CanLimitBandwidth { get; private set; } = true;

    /// <summary>Why speed caps cannot be applied; <see langword="null"/> when they can.</summary>
    [ObservableProperty]
    public partial string? BandwidthReason { get; private set; }

    /// <summary>Allow file previews (OPT-003).</summary>
    [ObservableProperty]
    public partial bool AllowPreviews { get; set; } = true;

    /// <summary>False when an administrator locked file preview.</summary>
    [ObservableProperty]
    public partial bool CanEditAllowPreviews { get; private set; } = true;

    /// <summary>Get file properties instantly (OPT-004).</summary>
    [ObservableProperty]
    public partial bool InstantProperties { get; set; }

    /// <summary>False when an administrator locked instant properties.</summary>
    [ObservableProperty]
    public partial bool CanEditInstantProperties { get; private set; } = true;

    /// <summary>Update storage changes in the background (OPT-005).</summary>
    [ObservableProperty]
    public partial bool AsyncRefresh { get; set; } = true;

    /// <summary>False when an administrator locked asynchronous refresh.</summary>
    [ObservableProperty]
    public partial bool CanEditAsyncRefresh { get; private set; } = true;

    /// <summary>The refresh-interval choices: automatic, then the fixed intervals.</summary>
    public IReadOnlyList<RefreshIntervalOption> RefreshIntervals { get; }

    /// <summary>The chosen refresh interval.</summary>
    [ObservableProperty]
    public partial RefreshIntervalOption? SelectedRefreshInterval { get; set; }

    /// <summary>True when the storage kind offers the refresh-interval list (Enterprise and NAS kinds).</summary>
    [ObservableProperty]
    public partial bool ShowsRefreshInterval { get; private set; }

    /// <summary>Keep the modified date (OPT-007).</summary>
    [ObservableProperty]
    public partial bool KeepModified { get; set; }

    /// <summary>True when the storage can store modification times.</summary>
    [ObservableProperty]
    public partial bool CanKeepModified { get; private set; } = true;

    /// <summary>Why modification times cannot be kept; <see langword="null"/> when they can.</summary>
    [ObservableProperty]
    public partial string? KeepModifiedReason { get; private set; }

    /// <summary>Monitor processes that access files (OPT-008).</summary>
    [ObservableProperty]
    public partial bool MonitorProcesses { get; set; }

    /// <summary>True when process monitoring is part of this engine.</summary>
    [ObservableProperty]
    public partial bool CanMonitorProcesses { get; private set; } = true;

    /// <summary>Why process monitoring is not possible; <see langword="null"/> when it is.</summary>
    [ObservableProperty]
    public partial string? MonitorReason { get; private set; }

    /// <summary>The per-drive program access rules.</summary>
    public ProcessAccessPolicyViewModel ProcessAccess { get; }

    /// <summary>True when this build can enforce per-process access rules.</summary>
    [ObservableProperty]
    public partial bool CanRestrictProcesses { get; private set; } = true;

    /// <summary>Why process access rules cannot be enforced; <see langword="null"/> when they can.</summary>
    [ObservableProperty]
    public partial string? ProcessAccessReason { get; private set; }

    /// <summary>Keep remote metadata and complete listings across connections.</summary>
    [ObservableProperty]
    public partial bool PersistMetadata { get; set; }

    /// <summary>True when this build can retain remote metadata across connections.</summary>
    [ObservableProperty]
    public partial bool CanPersistMetadata { get; private set; } = true;

    /// <summary>Why persistent metadata is unavailable.</summary>
    [ObservableProperty]
    public partial string? PersistMetadataReason { get; private set; }

    /// <summary>Upload changed files after the writer closes them.</summary>
    [ObservableProperty]
    public partial bool DeferredUpload { get; set; }

    /// <summary>True when this build can defer uploads.</summary>
    [ObservableProperty]
    public partial bool CanDeferredUpload { get; private set; } = true;

    /// <summary>Why deferred upload is unavailable.</summary>
    [ObservableProperty]
    public partial string? DeferredUploadReason { get; private set; }

    /// <summary>Quick copy, move and delete inside the storage (OPT-009).</summary>
    [ObservableProperty]
    public partial bool QuickOperations { get; set; }

    /// <summary>True when quick operations are possible for this storage on this machine.</summary>
    [ObservableProperty]
    public partial bool CanQuickOperations { get; private set; } = true;

    /// <summary>Why quick operations are not possible; <see langword="null"/> when they are.</summary>
    [ObservableProperty]
    public partial string? QuickOperationsReason { get; private set; }

    /// <summary>The conflict rule of quick copy and move.</summary>
    [ObservableProperty]
    public partial QuickOperationConflictPolicy Conflict { get; set; }

    /// <summary>The conflict rules as radio buttons.</summary>
    public IReadOnlyList<ConflictOptionViewModel> ConflictOptions { get; }

    /// <summary>The validation message of the capacity box.</summary>
    [ObservableProperty]
    public partial string? CapacityError { get; private set; }

    /// <summary>The validation message of the download cap.</summary>
    [ObservableProperty]
    public partial string? DownloadError { get; private set; }

    /// <summary>The validation message of the upload cap.</summary>
    [ObservableProperty]
    public partial string? UploadError { get; private set; }

    /// <summary>The icon configuration shown in the editor.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasIconOverride), nameof(LightIconName), nameof(DarkIconName))]
    public partial DriveIconOptions Icon { get; private set; } = new();

    public bool HasIconOverride => Icon.Mode != DriveIconMode.FollowApplication || Icon.IconPath is not null || Icon.DarkIconPath is not null;

    public string? LightIconName => Icon.Mode == DriveIconMode.Custom ? Path.GetFileName(Icon.IconPath) : null;

    public string? DarkIconName => Icon.Mode == DriveIconMode.Custom ? Path.GetFileName(Icon.DarkIconPath) : null;

    internal void SetIcon(string path, bool dark)
    {
        Icon = dark
            ? Icon with { Mode = DriveIconMode.Custom, DarkIconPath = path }
            : Icon with { Mode = DriveIconMode.Custom, IconPath = path, IconIndex = 0 };
    }

    internal void ResetIcon() => Icon = new DriveIconOptions();

    partial void OnIconChanged(DriveIconOptions value) => Edited();

    /// <summary>Takes the options of a drive.</summary>
    /// <param name="options">The options.</param>
    public void Load(DriveAdvancedOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _loading = true;
        try
        {
            CapacityText = options.CapacityGigabytes?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
            LimitDownload = options.Bandwidth.LimitDownload;
            DownloadText = options.Bandwidth.DownloadMegabytesPerSecond > 0 ? options.Bandwidth.DownloadMegabytesPerSecond.ToString(CultureInfo.InvariantCulture) : string.Empty;
            LimitUpload = options.Bandwidth.LimitUpload;
            UploadText = options.Bandwidth.UploadMegabytesPerSecond > 0 ? options.Bandwidth.UploadMegabytesPerSecond.ToString(CultureInfo.InvariantCulture) : string.Empty;
            AllowPreviews = options.AllowPreviews;
            InstantProperties = options.InstantFileProperties;
            AsyncRefresh = options.AsynchronousRefresh;
            SelectedRefreshInterval = RefreshIntervals.FirstOrDefault(option => option.Seconds == options.RefreshIntervalSeconds)
                ?? AddInterval(options.RefreshIntervalSeconds);
            KeepModified = options.KeepModifiedTime;
            MonitorProcesses = options.MonitorProcessAccess;
            ProcessAccess.Load(options.ProcessAccess);
            PersistMetadata = options.Tuning.PersistMetadata;
            DeferredUpload = options.UploadMode == UploadMode.Deferred;
            QuickOperations = options.QuickOperations;
            Conflict = options.QuickOperationConflict;
            Icon = options.Icon;
        }
        finally
        {
            _loading = false;
        }
    }

    /// <summary>Applies what the machine and the storage kind can do.</summary>
    /// <param name="profile">The capability profile.</param>
    /// <param name="storageKey">The storage kind.</param>
    /// <param name="settings">The application settings in force; <see langword="null"/> when not known.</param>
    public void ApplyCapabilities(ICapabilityProfile profile, string storageKey, AppSettings? settings)
    {
        ArgumentNullException.ThrowIfNull(profile);
        StorageKindPolicy? policy = profile.Facts.Policy?.ForStorage(storageKey);
        CapabilityAnswer capacity = profile.Can(AppFeature.CapacityOverride, storageKey);
        ShowsCapacity = capacity.IsAvailable;
        ShowsRefreshInterval = profile.Can(AppFeature.RefreshInterval, storageKey).IsAvailable;

        CapabilityAnswer bandwidth = profile.Can(AppFeature.BandwidthLimit, storageKey);
        CanLimitBandwidth = bandwidth.IsAvailable;
        BandwidthReason = Reason(bandwidth);

        CapabilityAnswer keep = profile.Can(AppFeature.KeepModifiedTime, storageKey);
        CanKeepModified = keep.IsAvailable;
        KeepModifiedReason = Reason(keep);

        CapabilityAnswer monitor = profile.Can(AppFeature.ProcessMonitoring, storageKey);
        CanMonitorProcesses = monitor.IsAvailable;
        MonitorReason = Reason(monitor);

        CapabilityAnswer processAccess = profile.Can(AppFeature.ProcessAccessRestriction, storageKey);
        CanRestrictProcesses = processAccess.IsAvailable;
        ProcessAccessReason = Reason(processAccess);

        CapabilityAnswer metadata = profile.Can(AppFeature.PersistentMetadata, storageKey);
        CanPersistMetadata = metadata.IsAvailable;
        PersistMetadataReason = Reason(metadata);

        CapabilityAnswer deferred = profile.Can(AppFeature.DeferredUpload, storageKey);
        CanDeferredUpload = deferred.IsAvailable;
        DeferredUploadReason = Reason(deferred);

        CapabilityAnswer quick = profile.Can(AppFeature.QuickOperations, storageKey);
        if (quick.IsAvailable && settings is { QuickOperations.Enabled: false })
        {
            quick = CapabilityAnswer.Unavailable(CapabilityReason.QuickOperationsDisabled);
        }

        CanQuickOperations = quick.IsAvailable;
        QuickOperationsReason = Reason(quick);

        CanEditAllowPreviews = policy?.ForceAllowPreviews is null;
        if (policy?.ForceAllowPreviews is { } previews)
            AllowPreviews = previews;

        CanEditInstantProperties = policy?.ForceInstantFileProperties is null;
        if (policy?.ForceInstantFileProperties is { } instant)
            InstantProperties = instant;

        CanEditAsyncRefresh = policy?.ForceAsynchronousRefresh is null;
        if (policy?.ForceAsynchronousRefresh is { } refresh)
            AsyncRefresh = refresh;

        if (policy?.ForceKeepModifiedTime is { } modified)
        {
            KeepModified = modified;
            CanKeepModified = false;
            KeepModifiedReason = _localizer[CapabilityStringKeys.Reasons.DisabledByPolicy];
        }

        if (policy?.ForceMonitorProcessAccess is { } monitorProcesses)
        {
            MonitorProcesses = monitorProcesses;
            CanMonitorProcesses = false;
            MonitorReason = _localizer[CapabilityStringKeys.Reasons.DisabledByPolicy];
        }

        if (policy?.ForceQuickOperations is { } quickOperations)
        {
            QuickOperations = quickOperations;
            CanQuickOperations = false;
            QuickOperationsReason = _localizer[CapabilityStringKeys.Reasons.DisabledByPolicy];
        }
    }

    /// <summary>Applies the options to a drive's advanced options.</summary>
    /// <param name="original">The options to start from (members without a control are kept).</param>
    /// <returns>The new options.</returns>
    public DriveAdvancedOptions Apply(DriveAdvancedOptions original)
    {
        ArgumentNullException.ThrowIfNull(original);
        return original with
        {
            CapacityGigabytes = ShowsCapacity ? ParseNullable(CapacityText) : original.CapacityGigabytes,
            Bandwidth = original.Bandwidth with
            {
                LimitDownload = LimitDownload,
                DownloadMegabytesPerSecond = ParseNullable(DownloadText) ?? 0,
                LimitUpload = LimitUpload,
                UploadMegabytesPerSecond = ParseNullable(UploadText) ?? 0,
            },
            AllowPreviews = AllowPreviews,
            InstantFileProperties = InstantProperties,
            AsynchronousRefresh = AsyncRefresh,
            RefreshIntervalSeconds = ShowsRefreshInterval ? SelectedRefreshInterval?.Seconds : original.RefreshIntervalSeconds,
            KeepModifiedTime = KeepModified,
            MonitorProcessAccess = MonitorProcesses,
            ProcessAccess = CanRestrictProcesses ? ProcessAccess.Apply() : original.ProcessAccess,
            Tuning = CanPersistMetadata ? original.Tuning with { PersistMetadata = PersistMetadata } : original.Tuning,
            UploadMode = CanDeferredUpload ? (DeferredUpload ? UploadMode.Deferred : UploadMode.Synchronous) : original.UploadMode,
            QuickOperations = QuickOperations,
            QuickOperationConflict = Conflict,
            Icon = Icon,
        };
    }

    /// <summary>Shows the validator's findings for the advanced options.</summary>
    /// <param name="validation">The findings.</param>
    public void ApplyValidation(DriveValidationResult validation)
    {
        ArgumentNullException.ThrowIfNull(validation);
        CapacityError = Message(validation.GetIssue(DriveOptionKeys.Capacity)) ?? NumberError(CapacityText);
        DownloadError = Message(validation.GetIssue(DriveOptionKeys.DownloadLimit) ?? validation.GetIssue(DriveOptionKeys.DownloadLimitOn)) ?? NumberError(DownloadText);
        UploadError = Message(validation.GetIssue(DriveOptionKeys.UploadLimit) ?? validation.GetIssue(DriveOptionKeys.UploadLimitOn)) ?? NumberError(UploadText);
        ProcessAccess.ApplyValidation(Message(validation.GetIssue(DriveOptionKeys.ProcessAccess)));
    }

    /// <summary>True when one of the advanced boxes has a message.</summary>
    public bool HasErrors => CapacityError is not null || DownloadError is not null || UploadError is not null || ProcessAccess.Error is not null;

    /// <inheritdoc />
    public event EventHandler<System.ComponentModel.DataErrorsChangedEventArgs>? ErrorsChanged;

    /// <inheritdoc />
    public System.Collections.IEnumerable GetErrors(string? propertyName)
    {
        string? error = propertyName switch
        {
            nameof(CapacityText) => CapacityError,
            nameof(DownloadText) => DownloadError,
            nameof(UploadText) => UploadError,
            _ => null,
        };
        return error is null ? Array.Empty<string>() : new[] { error };
    }

    partial void OnCapacityErrorChanged(string? value) => ErrorsChanged?.Invoke(this, new System.ComponentModel.DataErrorsChangedEventArgs(nameof(CapacityText)));

    partial void OnDownloadErrorChanged(string? value) => ErrorsChanged?.Invoke(this, new System.ComponentModel.DataErrorsChangedEventArgs(nameof(DownloadText)));

    partial void OnUploadErrorChanged(string? value) => ErrorsChanged?.Invoke(this, new System.ComponentModel.DataErrorsChangedEventArgs(nameof(UploadText)));

    partial void OnCapacityTextChanged(string value) => Edited();

    partial void OnLimitDownloadChanged(bool value) => Edited();

    partial void OnDownloadTextChanged(string value) => Edited();

    partial void OnLimitUploadChanged(bool value) => Edited();

    partial void OnUploadTextChanged(string value) => Edited();

    partial void OnAllowPreviewsChanged(bool value) => Edited();

    partial void OnInstantPropertiesChanged(bool value) => Edited();

    partial void OnAsyncRefreshChanged(bool value) => Edited();

    partial void OnSelectedRefreshIntervalChanged(RefreshIntervalOption? value) => Edited();

    partial void OnKeepModifiedChanged(bool value) => Edited();

    partial void OnMonitorProcessesChanged(bool value) => Edited();

    partial void OnPersistMetadataChanged(bool value) => Edited();

    partial void OnDeferredUploadChanged(bool value) => Edited();

    partial void OnQuickOperationsChanged(bool value) => Edited();

    partial void OnConflictChanged(QuickOperationConflictPolicy value)
    {
        foreach (ConflictOptionViewModel option in ConflictOptions)
        {
            option.IsSelected = option.Policy == value;
        }

        Edited();
    }

    private static IReadOnlyList<RefreshIntervalOption> BuildIntervals(ILocalizer localizer)
    {
        var options = new List<RefreshIntervalOption> { new(null, localizer[SettingsStringKeys.Durations.Automatic]) };
        foreach (int seconds in EngineLimits.ChangePollIntervalChoicesSeconds)
        {
            options.Add(new RefreshIntervalOption(seconds, seconds.ToString(CultureInfo.InvariantCulture)));
        }

        return options;
    }

    private static int? ParseNullable(string text) =>
        int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int value) ? value : null;

    private RefreshIntervalOption AddInterval(int? seconds)
    {
        // A stored interval that is not one of the offered choices stays selectable as it is.
        var option = new RefreshIntervalOption(seconds, seconds?.ToString(CultureInfo.InvariantCulture) ?? _localizer[SettingsStringKeys.Durations.Automatic]);
        ((List<RefreshIntervalOption>)RefreshIntervals).Add(option);
        return option;
    }

    private void Edited()
    {
        if (!_loading)
        {
            _edited();
        }
    }

    private string? Reason(CapabilityAnswer answer) => answer.IsAvailable
        ? null
        : answer.Argument is { } argument ? _localizer.Format(answer.ReasonKey!, argument) : _localizer[answer.ReasonKey!];

    private string? Message(DriveValidationError? issue) =>
        issue is { Severity: DriveValidationSeverity.Error } ? _localizer.Format(issue.MessageKey, issue.Arguments) : null;

    private string? NumberError(string text) =>
        text.Trim().Length > 0 && ParseNullable(text) is null ? _localizer[ProviderStringKeys.Validation.InvalidNumber] : null;
}
