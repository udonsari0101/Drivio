using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Drivio.Core.Capabilities;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Settings;
using Drivio.Localization;

namespace Drivio.Desktop;

/// <summary>The steps of the add/edit wizard (docs/UI.md "Add and edit drive"); Options is optional.</summary>
internal enum EditorStep
{
    Storage,
    Connection,
    Mount,
    Options,
}

/// <summary>
/// The add and edit drive wizard, shown in place of the Drives content under the Drives tab (docs/UI.md "Add and edit
/// drive"): breadcrumb header ("Drives › Add drive", "Drives › Edit Team share") and step hint, the step list, one
/// step at a time, and the footer with the step counter, Back, Next or Save, and Cancel. Storage is one searchable list
/// grouped by what the user needs to have ready; Connection holds the storage's fields (scheme, host and port on one
/// row, user name and password on one row, alternate addresses last); Mount asks questions (Name, Where, Show it as,
/// Who can use it, When to connect, Access); the optional Options step holds the storage's advanced fields. Edit opens
/// at Connection and has OK, Apply, Connect or Disconnect, and Cancel. Its inputs become editable after disconnecting.
/// The demo keeps Save and Test enabled and answers them with a status line.
/// </summary>
/// <remarks>
/// Every control lives as long as the wizard: a step that is not shown keeps its values. What is saved depends only on
/// rule state - the provider rules for provider fields (<see cref="FieldInput.Saves"/>) and the mount rules
/// (<see cref="BootApplies"/>, <see cref="ShareApplies"/>, <see cref="ShareFieldsApply"/>) - never on which step is
/// visible or which choice is disabled for layout, so the same values are saved as by the single-page editor before the
/// redesign (docs/UI-INVENTORY.md 13 J 43). The engine calls are unchanged: Drives.TestAsync, Drives.AddAsync and
/// Drives.UpdateAsync with the same draft, key-file secrets read here (64 KiB, buffer zeroed), secrets cleared on close.
/// </remarks>
internal sealed partial class DriveEditorPage
{
    private const double FormMaxWidth = 600;
    private const double InputMaxWidth = 360;
    private const double StorageListMaxWidth = 520;

    private readonly MainWindow _owner;
    private readonly IDrivioEngine? _engine;
    private readonly MachineFacts? _initialFacts;
    private DriveDefinition? _existing;
    private readonly Guid _draftId;
    private readonly EditorStep[] _steps;
    private bool ViewOnly => _editStatus is { } status && !DriveFacts.IsStable(status.State);
    private readonly bool _windows = OperatingSystem.IsWindows();

    private readonly Button _crumb;
    /// <summary>The breadcrumb separator: the chevron glyph of the Windows client, chosen by the flow direction (a glyph
    /// is never mirrored).</summary>
    private readonly Glyph _crumbArrow = new("ChevronRight", 16) { Classes = { "secondary" } };
    private readonly TextBlock _title = Ui.Text(string.Empty, "title", wrap: false);
    private readonly TextBlock _hint = Ui.Text(string.Empty, "caption");
    private readonly ListBox _stepList = new() { Classes = { "steps" }, SelectionMode = SelectionMode.Single };
    private readonly Dictionary<EditorStep, StepItem> _stepItems = new();
    private readonly FormColumn _storagePanel = new(StorageListMaxWidth + 48);
    private readonly ScrollViewer _connectionPanel = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly ScrollViewer _mountPanel = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly ScrollViewer _optionsPanel = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly TextBlock _counter = Ui.Text(string.Empty, "caption", wrap: false);
    private readonly TextBlock _status = Ui.Text(string.Empty, "caption");
    private readonly Button _previous;
    private readonly Button _next;
    private readonly Button _save;
    private readonly Button _cancel;

    // Storage step: search, one list grouped by what the user needs, the note of the chosen storage.
    private readonly TextBox _gallerySearch = new() { Classes = { "search" } };
    private readonly ListBox _gallery = new() { Classes = { "list" }, SelectionMode = SelectionMode.Single };
    private readonly TextBlock _galleryEmpty = Ui.Text(string.Empty, "secondary");
    private readonly TextBlock _storageNote = Ui.Text(string.Empty, "secondary");
    private readonly Dictionary<string, ListBoxItem> _tiles = new(StringComparer.Ordinal);
    private readonly Dictionary<StorageNeed, (ListBoxItem Item, TextBlock Label)> _groups = new();
    private readonly IReadOnlyList<StorageChoice> _catalogue;

    // Connection step.
    private readonly TextBlock _connectionNote = Ui.Text(string.Empty, "secondary");
    private readonly StackPanel _connectionFields = new() { Spacing = 12 };
    private StackPanel _connectionForm = new();
    private readonly TextBlock _noFields = Ui.Text(string.Empty, "secondary");
    private readonly Button _test;
    private readonly TextBlock _testStatus = Ui.Text(string.Empty);

    // Mount step: one question per block.
    private readonly TextBlock _nameQuestion = Question();
    private readonly TextBox _name = new();
    private readonly TextBlock _whereQuestion = Question();
    private readonly RadioButton _useLetter = new() { GroupName = "DriveForm_Target" };
    private readonly RadioButton _useFolder = new() { GroupName = "DriveForm_Target" };
    private readonly ComboBox _letter = new() { Width = 140, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBox _folderPath = new();
    private readonly Button _folderBrowse;
    private readonly TextBlock _appearanceQuestion = Question();
    private readonly RadioButton _appearanceNetwork = new() { GroupName = "DriveForm_Appearance" };
    private readonly RadioButton _appearanceLocal = new() { GroupName = "DriveForm_Appearance" };
    private readonly TextBlock _whoQuestion = Question();
    private readonly RadioButton _private = new() { GroupName = "DriveForm_Scope" };
    private readonly RadioButton _public = new() { GroupName = "DriveForm_Scope" };
    private readonly CheckBox _share = new();
    private readonly TextBox _shareName = new() { Width = 180, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock _whenQuestion = Question();
    private readonly CheckBox _connect = new();
    private readonly CheckBox _boot = new();
    private readonly TextBlock _accessQuestion = Question();
    private readonly CheckBox _readOnly = new();
    private readonly Button _moreOptions;
    private readonly List<Control> _windowsOnly = [];
    private StackPanel _mountForm = new();

    // Options step: the storage's advanced fields.
    private readonly TextBlock _optionsQuestion = Question();
    private readonly StackPanel _optionFields = new() { Spacing = 12 };
    private DriveEditorAdvancedOptions _advanced = null!;
    private StackPanel _optionsForm = new();

    private readonly Dictionary<string, FieldInput> _fields = new(StringComparer.Ordinal);
    private readonly List<FieldLine> _lines = [];
    private readonly HashSet<EditorStep> _problems = [];
    private ProviderDescriptor? _descriptor;
    private EditorStep _step;
    private CancellationTokenSource? _operation;
    private bool _localDiskChoice;
    private bool _updating;
    private bool _changed;
    private bool _nameEdited;
    private bool _closed;
    private bool _syncing;

    /// <param name="facts">The engine's machine facts, for the storage list under the machine policy
    /// (<see cref="DriveFacts.StorageChoices"/>); <see langword="null"/> in the demo.</param>
    /// <param name="readOnly">Edit of a connected drive: every value is shown, nothing can be changed or saved.</param>
    public DriveEditorPage(MainWindow owner, IDrivioEngine? engine, DriveDefinition? existing, MachineFacts? facts, bool readOnly = false)
    {
        _owner = owner;
        _engine = engine;
        _initialFacts = facts;
        _existing = existing;
        if (existing is not null)
            _editStatus = new() { DriveId = existing.Id, State = readOnly ? DriveState.Connected : DriveState.Disconnected };
        _draftId = existing?.Id ?? Guid.NewGuid();
        _steps =
        [
            .. existing is null ? new[] { EditorStep.Storage } : Array.Empty<EditorStep>(),
            EditorStep.Connection, EditorStep.Mount,
            .. facts?.Policy?.ShowAdvancedOptions == false ? Array.Empty<EditorStep>() : new[] { EditorStep.Options },
        ];
        // The storage list as the machine policy allows it: hidden categories and kinds left out, disabled kinds shown
        // unavailable, nothing at all when the policy hides the whole gallery (as the WPF client).
        _catalogue = existing is null ? DriveFacts.StorageChoices(facts) : [];

        // Header: "Drives › Add drive" with "Drives" as the link back, and the step's hint line.
        _crumb = Ui.Button("Page_DriveForm_Back", string.Empty, "link");
        _crumb.FontSize = 16;
        _crumb.Click += (_, _) => _ = RequestCloseAsync();
        AutomationProperties.SetHeadingLevel(_title, 1);
        AutomationProperties.SetAutomationId(_title, "Page_DriveForm_Title");
        AutomationProperties.SetAutomationId(_hint, "DriveForm_Hint");
        var crumbs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { _crumb, _crumbArrow, _title } };
        var header = new StackPanel { Spacing = 2, Margin = new Thickness(20, 12, 20, 12), Children = { crumbs, _hint } };

        // Step list.
        AutomationProperties.SetAutomationId(_stepList, "DriveForm_Steps");
        for (int i = 0; i < _steps.Length; i++)
        {
            var item = new StepItem(_steps[i], i + 1, numbered: existing is null);
            _stepItems[_steps[i]] = item;
            _stepList.Items.Add(item.Item);
        }
        _stepList.SelectionChanged += (_, _) =>
        {
            if (_syncing || _stepList.SelectedItem is not ListBoxItem { Tag: EditorStep step }) return;
            if (!GoTo(step)) SyncStepSelection();
        };
        var stepPane = new Border { Classes = { "pane", "endline" }, Padding = new Thickness(0, 14), Child = _stepList };

        // Footer: step counter, status line, then Back, Next / Save (filled) and Cancel.
        _previous = Ui.Button("DriveForm_Previous", string.Empty, "dialog");
        _next = Ui.Button("DriveForm_Next", string.Empty, "dialog");
        _save = Ui.Button("DriveForm_Primary", string.Empty, "primary dialog");
        _cancel = Ui.Button("DriveForm_Cancel", string.Empty, "dialog");
        _apply = Ui.Button("DriveForm_Apply", _owner.T("ui.common.apply", _owner.U("Apply", "적용")), "dialog");
        _toggle = Ui.Button("DriveForm_Toggle", string.Empty, "dialog");
        _previous.Click += (_, _) => Move(-1);
        _next.Click += (_, _) => Move(+1);
        _save.Click += async (_, _) => await ExecuteAsync(test: false);
        _cancel.Click += (_, _) => _ = RequestCloseAsync();
        _apply.Click += async (_, _) => await ExecuteAsync(test: false, closeAfterSave: false);
        _toggle.Click += async (_, _) => await ToggleConnectionAsync();
        AutomationProperties.SetAutomationId(_counter, "DriveForm_StepCounter");
        AutomationProperties.SetAutomationId(_status, "DriveForm_Status");
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        _status.MaxLines = 3;
        _status.TextTrimming = TextTrimming.CharacterEllipsis;
        _counter.VerticalAlignment = _status.VerticalAlignment = VerticalAlignment.Center;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center, Children = { _previous, _next, _save, _apply, _toggle, _cancel } };
        var footerGrid = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("Auto,*,Auto"), ColumnSpacing = 16, MinHeight = 52, Margin = new Thickness(16, 8), Children = { _counter, _status, buttons } };
        Grid.SetColumn(_status, 1);
        Grid.SetColumn(buttons, 2);
        var footer = new Border { Classes = { "topline" }, Child = footerGrid };

        BuildStoragePanel();
        _test = Ui.Button("DriveForm_Test", string.Empty);
        _test.HorizontalAlignment = HorizontalAlignment.Left;
        _test.Click += async (_, _) => await ExecuteAsync(test: true);
        BuildConnectionPanel();
        _folderBrowse = Ui.Button("DriveForm_FolderBrowse", string.Empty);
        _moreOptions = Ui.Button("DriveForm_MoreOptions", string.Empty, "link");
        _moreOptions.Click += (_, _) => GoTo(EditorStep.Options);
        BuildMountPanel();
        BuildOptionsPanel();

        var panels = new Grid { Children = { _storagePanel, _connectionPanel, _mountPanel, _optionsPanel } };
        var body = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("176,*"), Children = { stepPane, panels } };
        Grid.SetColumn(panels, 1);

        var headerBorder = new Border { Classes = { "hline" } };
        var root = new Grid { RowDefinitions = RowDefinitions.Parse("Auto,Auto,*,Auto"), Children = { header, headerBorder, body, footer } };
        Grid.SetRow(headerBorder, 1);
        Grid.SetRow(body, 2);
        Grid.SetRow(footer, 3);
        AutomationProperties.SetAutomationId(root, "Page_DriveForm");
        root.AddHandler(InputElement.KeyDownEvent, HandleKey, RoutingStrategies.Bubble);
        _wizard = root;
        Root = new Grid { Children = { _wizard, _folderHost } };

        // Initial values: the existing drive, or the defaults of a new one (as before the redesign).
        _name.Text = existing?.Name;
        _nameEdited = existing is not null;
        bool folder = !_windows || existing?.Mount.Target == MountTargetKind.Folder;
        _useFolder.IsChecked = folder;
        _useLetter.IsChecked = !folder;
        _folderPath.Text = existing?.Mount.Target == MountTargetKind.Folder ? existing.Mount.FolderPath : null;
        Choice<char?>[] letters = [new(null, _owner.T("ui.drives.row.letter.automatic", _owner.U("Automatic", "자동"))), .. Enumerable.Range('A', 26).Select(c => new Choice<char?>((char)c, $"{(char)c}:"))];
        _letter.ItemsSource = letters;
        _letter.SelectedItem = letters.FirstOrDefault(item => existing?.Mount.Target != MountTargetKind.Folder && item.Value == existing?.Mount.Letter) ?? letters[0];
        _localDiskChoice = existing?.Mount.Appearance == MountAppearance.LocalDisk;
        _appearanceLocal.IsChecked = _localDiskChoice;
        _appearanceNetwork.IsChecked = !_localDiskChoice;
        bool isPublic = existing?.Mount.Scope == MountScope.Public;
        _public.IsChecked = isPublic;
        _private.IsChecked = !isPublic;
        _boot.IsChecked = existing?.Behavior.ConnectAtBoot ?? false;
        _share.IsChecked = existing?.Mount.LanShare is not null;
        _shareName.Text = existing?.Mount.LanShare?.ShareName;
        _connect.IsChecked = existing?.Behavior.ConnectAtStart ?? false;
        _readOnly.IsChecked = existing?.Behavior.ReadOnly ?? false;
        WireMountChanges();

        if (existing is not null)
        {
            _descriptor = existing.FindDescriptor() ?? StorageCatalog.All.FirstOrDefault(item => item.Key == existing.StorageKey);
            BuildProviderFields();
            _step = EditorStep.Connection;
        }
        else
        {
            _step = EditorStep.Storage;
        }
        UpdateTexts();
        RebuildGallery();
        UpdateMountOptions();
        UpdateNotes();
        if (ViewOnly) ShowStatus(ConnectedHint(), StatusTone.Neutral);
        if (_engine is not null && existing is not null) _engine.Drives.DriveChanged += HandleDriveChanged;
        ShowStep();
        _changed = false;
    }

    public Control Root { get; }

    public bool IsBusy => _operation is not null;

    /// <summary>For the smoke run: the wizard of the demo (no engine) has its fields, and Save and Test stay enabled.</summary>
    internal bool PreviewInitialized => _engine is null && (_descriptor is null || _fields.Count > 0)
        && (ViewOnly ? !_test.IsEnabled : _save.IsEnabled || !_save.IsVisible);

    internal bool IsReadOnly => ViewOnly;

    /// <summary>For the smoke run: the row of the Connection or Options form that holds a field; -1 when none.</summary>
    internal int RowOfFieldForTest(string key) =>
        _fields.TryGetValue(key, out FieldInput? input) ? _lines.FindIndex(line => line.Contains(input)) : -1;

    /// <summary>For the smoke run: the labels of Back, Next and the breadcrumb glyph.</summary>
    internal (string? Back, string? Next, string Crumb) ArrowsForTest => (_previous.Content as string, _next.Content as string, _crumbArrow.Icon);

    /// <summary>For the smoke run: the footer buttons that are shown.</summary>
    internal (bool Back, bool Next, bool Save, bool Counter) FooterForTest => (_previous.IsVisible, _next.IsVisible, _save.IsVisible, _counter.IsVisible);

    internal EditorStep CurrentStep => _step;

    internal IReadOnlyList<EditorStep> Steps => _steps;

    internal bool IsStepShown(EditorStep step) => step switch
    {
        EditorStep.Storage => _storagePanel.IsVisible,
        EditorStep.Connection => _connectionPanel.IsVisible,
        EditorStep.Mount => _mountPanel.IsVisible,
        _ => _optionsPanel.IsVisible,
    };

    internal IEnumerable<string> FieldKeys => _fields.Keys;

    internal void DisposePreview() => ClearSecrets();

    public void FocusFirst()
    {
        Dispatcher.UIThread.Post(FocusStep, DispatcherPriority.Background);
        _ = LoadEditStatusAsync();
    }

    // ----- Smoke-run hooks: drive the wizard like a user would, without an engine. -----

    internal bool ChooseStorageForTest(string key)
    {
        if (!_tiles.TryGetValue(key, out ListBoxItem? tile)) return false;
        if (!_gallery.Items.Contains(tile)) SetGallerySearch(string.Empty);
        _gallery.SelectedItem = tile;
        return _descriptor?.Key == key;
    }

    /// <summary>The storage keys under a group heading of the storage list, in list order, after the current search.</summary>
    internal IReadOnlyList<string> GroupForTest(StorageNeed need)
    {
        var keys = new List<string>();
        bool inside = false;
        foreach (ListBoxItem item in _gallery.Items.OfType<ListBoxItem>())
        {
            if (item.Tag is StorageNeed group) inside = group == need;
            else if (inside && item.Tag is ProviderDescriptor descriptor) keys.Add(descriptor.Key);
        }
        return keys;
    }

    internal int VisibleGroupCountForTest => _gallery.Items.OfType<ListBoxItem>().Count(item => item.Tag is StorageNeed);

    /// <summary>True when every entry of the storage list is laid out (attached and measured).</summary>
    internal bool GalleryRealizedForTest => _gallery.Items.OfType<ListBoxItem>()
        .All(item => Avalonia.VisualTree.VisualExtensions.GetVisualParent(item) is not null && item.Bounds.Height > 0);

    internal void SetGallerySearchForTest(string text) => SetGallerySearch(text);

    /// <summary>For the smoke run: Esc in the storage search with text clears the search and keeps the wizard open.</summary>
    internal bool EscapeClearsSearchForTest()
    {
        SetGallerySearch("dav");
        _gallerySearch.Focus(NavigationMethod.Tab);
        _gallerySearch.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape, KeyModifiers = KeyModifiers.None, Source = _gallerySearch });
        return string.IsNullOrEmpty(_gallerySearch.Text) && !_closed;
    }

    /// <summary>For the smoke run: the storage list's group headings are headings for assistive technology, not options.</summary>
    internal bool GroupHeadingsForTest => _groups.Values.All(group =>
        ControlAutomationPeer.CreatePeerForElement(group.Item) is { } peer && peer is not ISelectionItemProvider
        && peer.GetAutomationControlType() == AutomationControlType.Text && peer.IsEnabled() && !peer.IsKeyboardFocusable()
        && peer.GetHeadingLevel() == 2 && peer.GetName() == group.Label.Text);

    /// <summary>For the smoke run: the accessible name of a step of the step list.</summary>
    internal string StepNameForTest(EditorStep step) => AutomationProperties.GetName(_stepItems[step].Item) ?? string.Empty;

    internal bool GoToForTest(EditorStep step) => GoTo(step);

    internal bool SetFieldForTest(string key, string value)
    {
        if (!_fields.TryGetValue(key, out FieldInput? input)) return false;
        input.Write(value);
        OnFieldEdited(key);
        return true;
    }

    internal (bool Visible, bool Enabled, bool Advanced)? FieldStateForTest(string key) =>
        _fields.TryGetValue(key, out FieldInput? input) ? (input.RuleVisible, input.RuleEnabled && !input.Field.IsReadOnly, input.Advanced) : null;

    internal void SetFolderForTest(string path)
    {
        _useFolder.IsChecked = true;
        _useLetter.IsChecked = false;
        _folderPath.Text = path;
        UpdateMountOptions();
    }

    internal void SetScopeForTest(bool everyone, bool share, string? shareName)
    {
        _public.IsChecked = everyone;
        _private.IsChecked = !everyone;
        _share.IsChecked = share;
        _shareName.Text = shareName;
        UpdateMountOptions();
    }

    internal bool OptionsShowFieldsForTest => _optionFields.Children.OfType<Control>().Any(line => line.IsVisible);

    internal DriveDraft? ReadDraftForTest() => ReadDraft(out _, out _);
    internal void SetAdvancedDownloadForTest(int value) => _advanced.SetDownloadForTest(value);

    // ----- Layout -----

    private static TextBlock Question()
    {
        var heading = new TextBlock { Classes = { "question" }, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetHeadingLevel(heading, 2);
        return heading;
    }

    /// <summary>A question of the Mount step: its heading in secondary text, then its choices as 28 DIP rows.</summary>
    private static StackPanel QuestionBlock(string id, TextBlock heading, params Control[] choices)
    {
        var block = new StackPanel { Spacing = 0, Children = { heading } };
        foreach (Control choice in choices) block.Children.Add(choice);
        AutomationProperties.SetAutomationId(block, id);
        return block;
    }

    private void BuildStoragePanel()
    {
        AutomationProperties.SetAutomationId(_gallerySearch, "DriveForm_GallerySearch");
        _gallerySearch.InnerLeftContent = new Glyph("Magnify", 14) { Classes = { "secondary" }, Margin = new Thickness(6, 0, 2, 0) };
        // A fixed width, so that the box does not shrink to the typed text (it is left-aligned).
        _gallerySearch.Width = 300;
        _gallerySearch.HorizontalAlignment = HorizontalAlignment.Left;
        _gallerySearch.TextChanged += (_, _) => { if (!_syncing) RebuildGallery(); };

        // Group headings (not selectable) and one row per storage type: glyph and name, and for a name that appears
        // twice (OneDrive, Dropbox for home and for work) the audience as secondary text so the rows can be told apart.
        foreach (StorageNeed need in Enum.GetValues<StorageNeed>())
        {
            var label = Ui.Text(string.Empty, "caption", wrap: false);
            var heading = new StackPanel { Spacing = 4, Children = { label, Ui.HLine() } };
            // Not selectable and not reached by the arrow keys; announced as a heading, not as an unavailable option.
            var item = new ListHeadingItem { Tag = need, Content = heading, Classes = { "group" } };
            AutomationProperties.SetAutomationId(item, "DriveForm_Group_" + need);
            _groups[need] = (item, label);
        }
        var duplicates = _catalogue.GroupBy(choice => choice.Descriptor.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        AutomationProperties.SetAutomationId(_gallery, "DriveForm_Gallery");
        // The rows are their own containers and are re-added by every search; a plain StackPanel keeps them realized.
        _gallery.ItemsPanel = new Avalonia.Controls.Templates.FuncTemplate<Panel?>(() => new StackPanel());
        foreach (StorageChoice choice in _catalogue)
        {
            ProviderDescriptor descriptor = choice.Descriptor;
            var name = Ui.Text(descriptor.DisplayName, null, wrap: false);
            name.VerticalAlignment = VerticalAlignment.Center;
            string? audience = duplicates.Contains(descriptor.DisplayName) ? CategoryName(descriptor.Category) : null;
            var detail = Ui.Text(audience ?? string.Empty, "caption", wrap: false);
            detail.VerticalAlignment = VerticalAlignment.Center;
            detail.IsVisible = audience is not null;
            var mark = new StorageIconBadge(16);
            mark.Update(descriptor.Key);
            var row = new Grid
            {
                ColumnDefinitions = ColumnDefinitions.Parse("Auto,Auto,*"),
                ColumnSpacing = 8,
                Children = { mark, name, detail },
            };
            Grid.SetColumn(name, 1);
            Grid.SetColumn(detail, 2);
            var tile = new ListBoxItem { Tag = descriptor, Content = row };
            AutomationProperties.SetAutomationId(tile, "DriveForm_Tile_" + descriptor.Key);
            AutomationProperties.SetName(tile, audience is null ? descriptor.DisplayName : $"{descriptor.DisplayName}, {audience}");
            if (choice.Unavailable is { } unavailable)
            {
                // A kind the machine policy disables stays in the list, greyed, with the reason as its tool-tip.
                tile.IsEnabled = false;
                tile.Classes.Add("unavailable");
                string reason = UnavailableText(unavailable);
                ToolTip.SetTip(tile, reason);
                ToolTip.SetShowOnDisabled(tile, true);
                AutomationProperties.SetHelpText(tile, reason);
            }
            tile.DoubleTapped += (_, args) =>
            {
                args.Handled = true;
                ChooseStorage(descriptor);
                Move(+1);
            };
            _tiles[descriptor.Key] = tile;
        }
        _gallery.SelectionChanged += (_, _) =>
        {
            if (_syncing || _gallery.SelectedItem is not ListBoxItem { Tag: ProviderDescriptor descriptor } tile) return;
            if (tile.IsEnabled) ChooseStorage(descriptor);
            else RebuildGallery(); // a storage the policy disables is never chosen; the selection goes back to the chosen one
        };
        _galleryEmpty.Margin = new Thickness(8, 6);
        _galleryEmpty.IsVisible = false;
        AutomationProperties.SetAutomationId(_galleryEmpty, "DriveForm_GalleryEmpty");
        AutomationProperties.SetAutomationId(_storageNote, "DriveForm_StorageNote");
        _storageNote.Margin = new Thickness(0, 10, 0, 0);

        var listArea = new Grid { Margin = new Thickness(0, 12, 0, 0), Children = { _gallery, _galleryEmpty } };
        var grid = new Grid { RowDefinitions = RowDefinitions.Parse("Auto,*,Auto"), Margin = new Thickness(24, 16, 24, 12), Children = { _gallerySearch, listArea, _storageNote } };
        Grid.SetRow(listArea, 1);
        Grid.SetRow(_storageNote, 2);
        _storagePanel.Child = grid;
        AutomationProperties.SetAutomationId(_storagePanel, "DriveForm_Storage");
    }

    private void BuildConnectionPanel()
    {
        var guide = Ui.Button("DriveForm_StorageGuide", _owner.T("ui.common.help", _owner.U("Help", "도움말")), "link");
        guide.HorizontalAlignment = HorizontalAlignment.Left;
        guide.Click += async (_, _) =>
        {
            if (GuideStorageKey is { } storageKey) await _owner.OpenStorageGuideAsync(storageKey);
        };
        AutomationProperties.SetAutomationId(_testStatus, "DriveForm_TestStatus");
        AutomationProperties.SetLiveSetting(_testStatus, AutomationLiveSetting.Polite);
        _testStatus.IsVisible = false;
        AutomationProperties.SetAutomationId(_connectionNote, "DriveForm_ConnectionNote");
        _connectionForm = new StackPanel
        {
            Spacing = 12,
            Margin = new Thickness(24, 16, 24, 24),
            Children =
            {
                _connectionNote,
                guide,
                _connectionFields,
                _noFields,
                BuildAddressPreview(),
                BuildTunnelControls(),
                _sharedItemsWarning,
                new StackPanel { Spacing = 6, Margin = new Thickness(0, 6, 0, 0), Children = { _test, _testStatus } },
            },
        };
        _connectionPanel.Content = new FormColumn(FormMaxWidth + 48) { Child = _connectionForm };
        AutomationProperties.SetAutomationId(_connectionPanel, "DriveForm_Connection");
        AutomationProperties.SetAutomationId(_sharedItemsWarning, "DriveForm_SharedItemsWarning");
        _sharedItemsWarning.Text = _owner.T("ui.driveform.shared.items.warning",
            _owner.U("Some Microsoft shared items may be missing.", "일부 Microsoft 공유 항목이 표시되지 않을 수 있습니다."));
        Ui.SetTone(_sharedItemsWarning, StatusTone.Warning);
    }

    internal string? GuideStorageKey => _descriptor?.Key;

    private void BuildMountPanel()
    {
        AutomationProperties.SetAutomationId(_name, "DriveForm_Name");
        AutomationProperties.SetAutomationId(_useLetter, "DriveForm_UseLetter");
        AutomationProperties.SetAutomationId(_useFolder, "DriveForm_UseFolder");
        AutomationProperties.SetAutomationId(_letter, "DriveForm_Letter");
        AutomationProperties.SetAutomationId(_folderPath, "DriveForm_Folder");
        AutomationProperties.SetAutomationId(_appearanceNetwork, "DriveForm_AppearanceNetwork");
        AutomationProperties.SetAutomationId(_appearanceLocal, "DriveForm_LocalDisk");
        AutomationProperties.SetAutomationId(_private, "DriveForm_Private");
        AutomationProperties.SetAutomationId(_public, "DriveForm_Public");
        AutomationProperties.SetAutomationId(_share, "DriveForm_LanShare");
        AutomationProperties.SetAutomationId(_shareName, "DriveForm_LanShareName");
        AutomationProperties.SetAutomationId(_connect, "DriveForm_ConnectAtStart");
        AutomationProperties.SetAutomationId(_boot, "DriveForm_ConnectAtBoot");
        AutomationProperties.SetAutomationId(_readOnly, "DriveForm_ReadOnly");
        foreach (Control choice in new Control[] { _appearanceNetwork, _appearanceLocal, _share, _shareName, _boot })
            ToolTip.SetShowOnDisabled(choice, true);
        _folderBrowse.Click += async (_, _) => await BrowseMountFolderAsync();

        // Name.
        var name = QuestionBlock("DriveForm_Question_Name", _nameQuestion, new FormColumn(InputMaxWidth) { Child = _name });

        // Where: drive letter or folder on Windows; a folder elsewhere.
        Control where;
        if (_windows)
        {
            var grid = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("Auto,*,Auto"), RowDefinitions = RowDefinitions.Parse("Auto,Auto"), ColumnSpacing = 12, RowSpacing = 4 };
            grid.Children.Add(_useLetter);
            grid.Children.Add(_letter);
            grid.Children.Add(_useFolder);
            grid.Children.Add(_folderPath);
            grid.Children.Add(_folderBrowse);
            Grid.SetColumn(_letter, 1);
            Grid.SetRow(_useFolder, 1);
            Grid.SetRow(_folderPath, 1);
            Grid.SetColumn(_folderPath, 1);
            Grid.SetRow(_folderBrowse, 1);
            Grid.SetColumn(_folderBrowse, 2);
            _folderPath.VerticalAlignment = _folderBrowse.VerticalAlignment = _letter.VerticalAlignment = VerticalAlignment.Center;
            where = QuestionBlock("DriveForm_Question_Where", _whereQuestion, new FormColumn(FormMaxWidth) { Child = grid });
        }
        else
        {
            var row = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("*,Auto"), ColumnSpacing = 8, Children = { _folderPath, _folderBrowse } };
            Grid.SetColumn(_folderBrowse, 1);
            where = QuestionBlock("DriveForm_Question_Where", _whereQuestion, new FormColumn(FormMaxWidth) { Child = row });
        }

        // Show it as, Who can use it (Windows only). The LAN share sits under "Everyone".
        var appearance = QuestionBlock("DriveForm_Question_Appearance", _appearanceQuestion, _appearanceNetwork, _appearanceLocal);
        var shareRow = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("Auto,Auto"), ColumnSpacing = 8, Margin = new Thickness(28, 0, 0, 0), Children = { _share, _shareName } };
        Grid.SetColumn(_shareName, 1);
        _shareName.VerticalAlignment = VerticalAlignment.Center;
        var who = QuestionBlock("DriveForm_Question_Who", _whoQuestion, _private, _public, shareRow);
        _windowsOnly.Add(appearance);
        _windowsOnly.Add(who);
        _windowsOnly.Add(_boot);

        // When to connect, Access.
        var when = QuestionBlock("DriveForm_Question_When", _whenQuestion, _connect, _boot);
        var access = QuestionBlock("DriveForm_Question_Access", _accessQuestion, _readOnly);
        foreach (Control control in _windowsOnly) control.IsVisible = _windows;

        _mountForm = new StackPanel
        {
            Spacing = 18,
            Margin = new Thickness(24, 16, 24, 24),
            Children = { name, where, appearance, who, when, access, _moreOptions },
        };
        _mountPanel.Content = new FormColumn(FormMaxWidth + 48) { Child = _mountForm };
        AutomationProperties.SetAutomationId(_mountPanel, "DriveForm_Mount");
    }

    private void BuildOptionsPanel()
    {
        AutomationProperties.SetAutomationId(_optionFields, "DriveForm_AdvancedOptions");
        _advanced = new DriveEditorAdvancedOptions(_owner, _existing?.Advanced ?? new DriveAdvancedOptions
        {
            QuickOperationConflict = _engine?.Settings.Current.QuickOperations.ConflictPolicy ?? QuickOperationConflictPolicy.Overwrite,
        }, MarkChanged);
        var providerOptions = new StackPanel { Spacing = 8, Children = { _optionsQuestion, _optionFields } };
        _optionsForm = new StackPanel
        {
            Spacing = 18,
            Margin = new Thickness(24, 16, 24, 24),
            Children = { _advanced.Root, providerOptions },
        };
        _optionsPanel.Content = new FormColumn(FormMaxWidth + 48) { Child = _optionsForm };
        AutomationProperties.SetAutomationId(_optionsPanel, "DriveForm_Options");
    }

    private void WireMountChanges()
    {
        TrackTextInput(_name, () =>
        {
            if (_updating) return;
            _nameEdited = true;
            MarkChanged();
        });
        foreach (ToggleButton toggle in new ToggleButton[] { _useLetter, _useFolder, _private, _public, _share, _connect, _readOnly, _boot })
        {
            toggle.IsCheckedChanged += (_, _) =>
            {
                if (_updating) return;
                UpdateMountOptions();
                UpdateTunnelSuggestion();
                MarkChanged();
            };
        }
        foreach (RadioButton choice in new[] { _appearanceNetwork, _appearanceLocal })
        {
            choice.IsCheckedChanged += (_, _) =>
            {
                if (_updating || UsesFolder) return;
                _localDiskChoice = _appearanceLocal.IsChecked == true;
                UpdateMountOptions();
                MarkChanged();
            };
        }
        _letter.SelectionChanged += (_, _) => { if (!_updating) MarkChanged(); };
        TrackTextInput(_folderPath, () => { if (!_updating) MarkChanged(); });
        TrackTextInput(_shareName, () => { if (!_updating) MarkChanged(); });
    }

    // Respond while the programmatic-update guard is in force. TextChanged is dispatched later.
    internal static void TrackTextInput(TextBox input, Action changed)
    {
        input.PropertyChanged += (_, args) =>
        {
            if (args.Property == TextBox.TextProperty) changed();
        };
    }

    /// <summary>All visible texts; the wizard is rebuilt for every open, so this runs once.</summary>
    private void UpdateTexts()
    {
        string drives = _owner.T("ui.nav.drives", _owner.U("Drives", "드라이브"));
        Ui.SetButton(_crumb, drives);
        ToolTip.SetTip(_crumb, _owner.T("ui.common.back.tooltip", _owner.U("Back (Esc)", "뒤로 (Esc)")));
        bool rtl = _owner.FlowDirection == FlowDirection.RightToLeft;
        _crumbArrow.Icon = rtl ? "ChevronLeft" : "ChevronRight";
        _title.Text = _existing is null
            ? _owner.T("ui.driveform.add.title", _owner.U("Add drive", "드라이브 추가"))
            : _owner.TF("ui.driveform.edit.title", _owner.U("Edit {0}", "{0} 편집"), _existing.Name);
        ToolTip.SetTip(_title, _title.Text);
        AutomationProperties.SetName(_stepList, _owner.T("ui.driveform.steps.label", _owner.U("Steps", "단계")));
        foreach ((EditorStep step, StepItem item) in _stepItems) item.SetLabel(StepName(step));

        // The logical characters "‹" and "›": in a right-to-left layout the bidirectional algorithm mirrors them, so
        // Back points right and Next left there (choosing the mirrored character here would mirror it twice).
        Ui.SetButton(_previous, "‹ " + _owner.T("ui.common.back", _owner.U("Back", "이전")));
        AutomationProperties.SetName(_previous, _owner.T("ui.common.back", _owner.U("Back", "이전")));
        Ui.SetButton(_next, _owner.T("ui.driveform.next", _owner.U("Next", "다음")) + " ›");
        AutomationProperties.SetName(_next, _owner.T("ui.driveform.next", _owner.U("Next", "다음")));
        Ui.SetButton(_save, _existing is null ? _owner.T("ui.common.save", _owner.U("Save", "저장")) : _owner.T("ui.common.ok", "OK"));
        Ui.SetButton(_cancel, _owner.T("ui.common.cancel", _owner.U("Cancel", "취소")));

        // Storage.
        _gallerySearch.PlaceholderText = _owner.T("ui.driveform.gallery.search", _owner.U("Search storage types", "저장소 유형 검색"));
        AutomationProperties.SetName(_gallerySearch, _gallerySearch.PlaceholderText);
        AutomationProperties.SetName(_gallery, _owner.T("field.drive.storage", _owner.U("Storage type", "저장소 유형")));
        foreach ((StorageNeed need, (ListBoxItem item, TextBlock label)) in _groups)
        {
            label.Text = GroupName(need);
            AutomationProperties.SetName(item, label.Text);
        }

        // Connection.
        _noFields.Text = _owner.U("This storage needs no connection settings.", "이 저장소는 연결 설정이 필요 없습니다.");
        Ui.SetButton(_test, _owner.U("Test connection", "연결 테스트"));

        // Mount: the questions and their choices.
        _nameQuestion.Text = _owner.T("field.drive.name", _owner.U("Drive name", "드라이브 이름"));
        AutomationProperties.SetName(_name, _nameQuestion.Text);
        if (_windows) _name.PlaceholderText = _owner.T("field.drive.name.placeholder", string.Empty);
        _whereQuestion.Text = _owner.T("ui.driveform.mount.where", _owner.U("Where", "위치"));
        _useLetter.Content = _owner.T("ui.driveform.mount.letter", _owner.U("Drive letter", "드라이브 문자"));
        AutomationProperties.SetName(_letter, _owner.T("field.mount.letter", _owner.U("Drive letter", "드라이브 문자")));
        _useFolder.Content = _owner.T("ui.driveform.mount.folder", _owner.U("Folder", "폴더"));
        AutomationProperties.SetName(_folderPath, _owner.T("field.mount.folder", _owner.U("Mount folder", "마운트 폴더")));
        _folderPath.PlaceholderText = _windows ? @"C:\Mounts\Example" : "/home/example/Mounts/Example";
        Ui.SetButton(_folderBrowse, _owner.T("ui.common.browse", _owner.U("Browse…", "찾아보기…")));
        AutomationProperties.SetName(_folderBrowse, $"{_folderBrowse.Content}: {_owner.T("field.mount.folder", _owner.U("Mount folder", "마운트 폴더"))}");
        _appearanceQuestion.Text = _owner.T("ui.driveform.mount.appearance", _owner.U("Show it as", "표시 형식"));
        _appearanceNetwork.Content = _owner.T("ui.driveform.mount.network", _owner.U("Network drive", "네트워크 드라이브"));
        _appearanceLocal.Content = _owner.T("ui.driveform.mount.local", _owner.T("field.option.local.disk", _owner.U("Local disk", "로컬 디스크")));
        _whoQuestion.Text = _owner.T("ui.driveform.mount.who", _owner.U("Who can use it", "사용할 수 있는 사람"));
        _private.Content = _owner.T("ui.driveform.mount.only.me", _owner.U("Only me", "나만"));
        _public.Content = _owner.T("ui.driveform.mount.everyone", _owner.U("Everyone who uses this computer", "이 컴퓨터를 사용하는 모든 사람"));
        _share.Content = _owner.T("ui.driveform.mount.lan", _owner.U("Also share it on the local network as", "로컬 네트워크에도 다음 이름으로 공유"));
        // Named after the check box it completes ("Also share it on the local network as"), as in the Windows client.
        AutomationProperties.SetName(_shareName, _owner.T("ui.driveform.mount.lan", _owner.U("Also share it on the local network as", "로컬 네트워크에도 다음 이름으로 공유")));
        _whenQuestion.Text = _owner.T("ui.driveform.mount.when", _owner.U("When to connect", "연결 시점"));
        _connect.Content = _owner.T("field.option.connect.at.start", _owner.U("Connect automatically when Drivio starts", "Drivio 시작 시 자동으로 연결"));
        _boot.Content = _owner.T("field.option.connect.at.boot", _owner.U("Connect when Windows starts", "Windows 시작 시 연결"));
        _accessQuestion.Text = _owner.T("ui.driveform.mount.access", _owner.U("Access", "액세스"));
        _readOnly.Content = _owner.T("field.option.read.only", _owner.U("Read-only", "읽기 전용"));
        string more = _owner.T("ui.driveform.more.options", _owner.U("More options", "추가 옵션"));
        Ui.SetButton(_moreOptions, more + " ›");
        AutomationProperties.SetName(_moreOptions, more);

    }

    private string GroupName(StorageNeed need) => need switch
    {
        StorageNeed.Browser => _owner.T("ui.driveform.group.browser", _owner.U("Sign in with a browser", "브라우저로 로그인")),
        StorageNeed.Account => _owner.T("ui.driveform.group.account", _owner.U("Email or account and password", "이메일 또는 계정과 비밀번호")),
        StorageNeed.Server => _owner.T("ui.driveform.group.server", _owner.U("Server address", "서버 주소")),
        _ => _owner.T("ui.driveform.group.keys", _owner.U("Access keys", "액세스 키")),
    };

    private string CategoryName(ProviderCategory category) => category switch
    {
        ProviderCategory.Personal => _owner.T("category.personal", _owner.U("Personal", "개인")),
        ProviderCategory.Business => _owner.T("category.business", _owner.U("Business", "비즈니스")),
        ProviderCategory.Enterprise => _owner.T("category.enterprise", _owner.U("Enterprise", "엔터프라이즈")),
        _ => _owner.T("category.nas", "NAS"),
    };

    /// <summary>"Unavailable: reason" for a storage the machine policy disables (the WPF gallery's tool-tip).</summary>
    private string UnavailableText(CapabilityAnswer answer)
    {
        string reason = answer.ReasonKey is not { } key
            ? string.Empty
            : answer.Argument is { } argument ? _owner.TF(key, "{0}", argument) : _owner.T(key, string.Empty);
        return _owner.TF("ui.driveform.gallery.unavailable.tooltip", _owner.U("Unavailable: {0}", "사용할 수 없음: {0}"), reason);
    }

    private string StepName(EditorStep step) => step switch
    {
        EditorStep.Storage => _owner.T("ui.driveform.step.storage", _owner.U("Storage", "저장소")),
        EditorStep.Connection => _owner.T("ui.driveform.step.connection", _owner.U("Connection", "연결 정보")),
        EditorStep.Mount => _owner.T("ui.driveform.step.mount", _owner.U("Mount", "마운트")),
        _ => _owner.T("ui.driveform.step.options", _owner.U("Options", "옵션")),
    };

    private string StepHint(EditorStep step) => step switch
    {
        EditorStep.Storage => _owner.T("ui.driveform.step.storage.hint", _owner.U("Choose where the files are stored.", "파일이 저장되는 위치를 선택하십시오.")),
        EditorStep.Connection => _owner.T("ui.driveform.step.connection.hint", _owner.U("Enter how Drivio reaches the storage.", "Drivio가 저장소에 연결하는 방법을 입력하십시오.")),
        EditorStep.Mount => _owner.T("ui.driveform.step.mount.hint", _owner.U("Choose how the drive appears on this computer.", "이 컴퓨터에 드라이브가 표시되는 방식을 선택하십시오.")),
        // Not ui.driveform.step.options.hint: that text names the WPF client's transfer, file and program options,
        // which this shell does not have (its Options step holds the storage's own advanced fields only).
        _ => _owner.U("Further settings of this storage. You can skip this step.", "이 저장소의 추가 설정입니다. 이 단계는 건너뛰어도 됩니다."),
    };

    /// <summary>"optional" in parentheses, whatever the catalogue text carries.</summary>
    private string OptionalText()
    {
        string text = _owner.T("ui.driveform.step.optional", _owner.U("optional", "선택")).Trim().Trim('(', ')', '（', '）').Trim();
        return $"({text})";
    }

    // ----- Steps -----

    private int StepIndex => Array.IndexOf(_steps, _step);

    /// <summary>The steps the counter counts: every step but the optional Options step.</summary>
    private int RequiredCount => _steps.Count(step => step != EditorStep.Options);

    private bool CanEnter(EditorStep step) => step == EditorStep.Storage || _descriptor is not null;

    private bool GoTo(EditorStep step)
    {
        if (_closed || !_steps.Contains(step) || !CanEnter(step)) return false;
        if (_step != step)
        {
            _step = step;
            ShowStep();
            FocusFirst();
        }
        return true;
    }

    private void Move(int delta)
    {
        int index = StepIndex + delta;
        if (index < 0 || index >= _steps.Length) return;
        GoTo(_steps[index]);
    }

    private void ShowStep()
    {
        _storagePanel.IsVisible = _step == EditorStep.Storage;
        _connectionPanel.IsVisible = _step == EditorStep.Connection;
        _mountPanel.IsVisible = _step == EditorStep.Mount;
        _optionsPanel.IsVisible = _step == EditorStep.Options;
        _hint.Text = StepHint(_step);
        _counter.IsVisible = _existing is null && _step != EditorStep.Options;
        // Without the counter the status line starts where the counter stood, instead of after an empty column.
        Grid.SetColumn(_status, _counter.IsVisible ? 1 : 0);
        Grid.SetColumnSpan(_status, _counter.IsVisible ? 1 : 2);
        _counter.Text = _owner.TF("ui.driveform.step.counter", _owner.U("Step {0} of {1}", "{0}/{1}단계"), Math.Min(StepIndex + 1, RequiredCount), RequiredCount);
        SyncStepSelection();
        for (int i = 0; i < _steps.Length; i++)
        {
            EditorStep step = _steps[i];
            StepItem item = _stepItems[step];
            bool done = _existing is null && i < StepIndex && CanEnter(step) && step != EditorStep.Options;
            // The chosen storage on its own secondary line under "Storage"; "(optional)" after "Options" when adding.
            string? suffix = step == EditorStep.Options && _existing is null ? OptionalText() : null;
            string? detail = step == EditorStep.Storage ? _descriptor?.DisplayName : null;
            item.Update(done, _problems.Contains(step), suffix, detail,
                _owner.T("ui.driveform.step.problem", _owner.U("Check this step", "이 단계를 확인하십시오")),
                _owner.T("transfer.import.step.completed", _owner.U("Done", "완료")));
            item.Item.IsEnabled = CanEnter(step);
        }

        // Adding: Back · Next (filled) up to Connection, then Back · Save (filled) · Cancel; "More options" leads from
        // Mount to the optional step. Editing: OK (filled), Apply, connection toggle and Cancel.
        bool add = _existing is null;
        bool idle = _operation is null;
        bool beforeMount = _step is EditorStep.Storage or EditorStep.Connection;
        _previous.IsVisible = add;
        _previous.IsEnabled = StepIndex > 0 && idle;
        _next.IsVisible = add && beforeMount;
        _next.IsEnabled = idle && (_step != EditorStep.Storage || _descriptor is not null);
        _next.Classes.Set("primary", add);
        _save.IsVisible = !add || !beforeMount;
        _test.IsEnabled = idle && !ViewOnly;
        _moreOptions.IsVisible = add && _steps.Contains(EditorStep.Options);
        _moreOptions.IsEnabled = _descriptor is not null;
        _cancel.IsEnabled = true;
        UpdateEditButtons();
    }

    private void SyncStepSelection()
    {
        _syncing = true;
        try
        {
            _stepList.SelectedItem = _stepItems[_step].Item;
        }
        finally
        {
            _syncing = false;
        }
    }

    private void FocusStep()
    {
        if (_closed || TopLevel.GetTopLevel(Root) is null) return;
        switch (_step)
        {
            case EditorStep.Storage:
                if (_gallery.SelectedItem is ListBoxItem tile) tile.Focus(NavigationMethod.Tab);
                else _gallerySearch.Focus(NavigationMethod.Tab);
                break;
            case EditorStep.Connection:
                // The first input, not the scheme switch in front of the server address.
                Control? first = _fields.Values.Where(input => !input.Advanced && input.RuleVisible && input.Control.IsEnabled && input.Scheme is null)
                    .Select(input => input.Control).FirstOrDefault();
                (first ?? _test).Focus(NavigationMethod.Tab);
                break;
            case EditorStep.Mount:
                _name.Focus(NavigationMethod.Tab);
                break;
            default:
                Control? option = _fields.Values.Where(input => input.Advanced && input.RuleVisible && input.Control.IsEnabled)
                    .Select(input => input.Control).FirstOrDefault();
                (option ?? (_save.IsEffectivelyEnabled ? _save : _previous)).Focus(NavigationMethod.Tab);
                break;
        }
    }

    private void HandleKey(object? sender, KeyEventArgs args)
    {
        if (args.Handled || _closed) return;
        if (args.Key == Key.Escape && args.KeyModifiers == KeyModifiers.None)
        {
            args.Handled = true;
            // docs/UI.md keyboard map: Esc clears the focused search first; only then does it close the wizard.
            if (_gallerySearch.IsKeyboardFocusWithin && !string.IsNullOrEmpty(_gallerySearch.Text)) SetGallerySearch(string.Empty);
            else _ = RequestCloseAsync();
        }
        else if (args.Key == Key.Enter && args.KeyModifiers == KeyModifiers.None)
        {
            if (args.Source is TextBox { AcceptsReturn: true } || args.Source is Button) return;
            args.Handled = true;
            // Enter in the storage search with nothing chosen yet takes the first match.
            if (_step == EditorStep.Storage && _descriptor is null
                && _gallery.Items.OfType<ListBoxItem>().FirstOrDefault(item => item.Tag is ProviderDescriptor && item.IsEnabled) is { } firstMatch)
            {
                _gallery.SelectedItem = firstMatch;
            }
            if (_next.IsVisible && _next.IsEffectivelyEnabled) Move(+1);
            else if (_save.IsVisible && _save.IsEffectivelyEnabled) _ = ExecuteAsync(test: false);
        }
    }

    // ----- Storage step -----

    private void SetGallerySearch(string text)
    {
        _syncing = true;
        _gallerySearch.Text = text;
        _syncing = false;
        RebuildGallery();
    }

    /// <summary>
    /// Fills the storage list: for each group with a match, its heading and its rows in catalogue order. The search
    /// matches the name, the key and the audience across all groups.
    /// </summary>
    private void RebuildGallery()
    {
        string search = _gallerySearch.Text?.Trim() ?? string.Empty;
        var wanted = new List<ListBoxItem>();
        foreach (StorageNeed need in Enum.GetValues<StorageNeed>())
        {
            var rows = _catalogue
                .Where(choice => DriveFacts.Need(choice.Descriptor) == need && Matches(choice.Descriptor))
                .Select(choice => _tiles[choice.Descriptor.Key])
                .ToList();
            if (rows.Count == 0) continue;
            ListBoxItem heading = _groups[need].Item;
            heading.Classes.Set("first", wanted.Count == 0);
            wanted.Add(heading);
            wanted.AddRange(rows);
        }
        _syncing = true;
        try
        {
            if (!_gallery.Items.Cast<object>().SequenceEqual(wanted))
            {
                _gallery.Items.Clear();
                foreach (ListBoxItem item in wanted) _gallery.Items.Add(item);
            }
            _gallery.SelectedItem = _descriptor is not null && _tiles.TryGetValue(_descriptor.Key, out ListBoxItem? current) && wanted.Contains(current) ? current : null;
        }
        finally
        {
            _syncing = false;
        }
        _galleryEmpty.IsVisible = wanted.Count == 0;
        // An empty list means the machine policy left nothing to add (it hides the gallery, or every category).
        _galleryEmpty.Text = _catalogue.Count == 0
            ? _owner.T("ui.driveform.gallery.disabled.by.policy", _owner.U("The administrator of this computer has turned off adding drives.", "이 컴퓨터의 관리자가 드라이브 추가를 사용하지 않도록 설정했습니다."))
            : _owner.T("ui.driveform.gallery.no.match", _owner.U("No storage type matches the search.", "검색과 일치하는 저장소 유형이 없습니다."));
        _gallerySearch.IsVisible = _catalogue.Count > 0;

        bool Matches(ProviderDescriptor descriptor) => search.Length == 0
            || descriptor.DisplayName.Contains(search, StringComparison.CurrentCultureIgnoreCase)
            || descriptor.Key.Contains(search, StringComparison.OrdinalIgnoreCase)
            || GroupName(DriveFacts.Need(descriptor)).Contains(search, StringComparison.CurrentCultureIgnoreCase);
    }

    /// <summary>
    /// A storage was chosen. Choosing another one builds its fields and clears every provider value and secret (as the
    /// provider selector did before); choosing the same one again keeps everything, so Back never resets the form.
    /// </summary>
    private void ChooseStorage(ProviderDescriptor descriptor)
    {
        if (_existing is not null || _descriptor?.Key == descriptor.Key) return;
        _learnedSettings.Clear();
        _descriptor = descriptor;
        _changed = true;
        _problems.Clear();
        BuildProviderFields();
        if (!_nameEdited)
        {
            _updating = true;
            _name.Text = descriptor.DriveName;
            _updating = false;
        }
        UpdateNotes();
        _testStatus.IsVisible = false;
        ShowStatus(null, null);
        ShowStep();
    }

    /// <summary>The note of the chosen storage, under the storage list and above the connection fields.</summary>
    private void UpdateNotes()
    {
        string note = _descriptor?.UsesBrowserSignIn == true
            ? _owner.T("storage.note.browser.signin", _owner.U("You sign in with your browser when the drive connects.", "드라이브가 연결될 때 브라우저로 로그인합니다."))
            : string.Empty;
        _storageNote.Text = note;
        _storageNote.IsVisible = note.Length > 0;
        _connectionNote.Text = note;
        _connectionNote.IsVisible = note.Length > 0;
        _optionsQuestion.Text = _descriptor?.DisplayName ?? string.Empty;
    }

    // ----- Provider fields -----

    private void BuildProviderFields()
    {
        ClearSecrets();
        _fields.Clear();
        _lines.Clear();
        _connectionFields.Children.Clear();
        _optionFields.Children.Clear();
        if (_descriptor is not { } descriptor)
        {
            _noFields.IsVisible = true;
            _optionsQuestion.IsVisible = false;
            return;
        }
        _advanced.ApplyCapabilities(_engine?.Lifetime.Status.Facts ?? _initialFacts, descriptor.Key, _engine?.Settings.Current);
        var defaults = ProviderForm.GetDefaults(descriptor.Fields);
        _updating = true;
        FieldLine? line = null;
        // Catalogue order, except that alternate addresses follow the primary address fields (layout only). The
        // storage's advanced fields go to the optional Options step; that changes only where they are shown.
        foreach (ProviderField field in descriptor.Fields.Where(field => field.IsPersisted)
                     .OrderBy(field => field.Kind == ProviderFieldKind.AddressList ? 1 : 0))
        {
            bool advanced = field.IsAdvanced || field.Group == ProviderFieldGroup.Advanced;
            string? initial = !field.IsSecret && _existing?.Settings.TryGetValue(field.Key, out string? saved) == true
                ? saved : defaults.GetValueOrDefault(field.Key);
            if (field.IsSecret) initial = null;
            bool isExistingValue = !field.IsSecret && _existing?.Settings.ContainsKey(field.Key) == true;
            FieldInput input = CreateInput(field, initial, advanced, isExistingValue);
            input.IsSchemeSwitch = field.Key == Drivio.Core.Providers.FieldKeys.Secure && DriveFacts.Scheme(descriptor.Family, true) is not null;
            // Related fields share a row, as in the Windows client: the secure switch (drawn as its scheme, "https://"),
            // host and port; a user name and the password after it. Any other check box keeps a row of its own, so
            // that it lines up with the other check boxes and is never squeezed by its neighbours.
            bool joins = line is not null && line.Advanced == advanced && field.Kind != ProviderFieldKind.Boolean
                && ((field.JoinsPreviousRow && !line.HasPlainCheckBox) || line.TakesPassword(field));
            if (!joins)
            {
                line?.Finish();
                line = new FieldLine(advanced);
                _lines.Add(line);
                (advanced ? _optionFields : _connectionFields).Children.Add(line.Grid);
            }
            else if (line!.SchemeSwitch is { Scheme: null } secure)
            {
                secure.ShowAsScheme(_owner.T(secure.Field.LabelKey, secure.Field.Key));
            }
            line!.Add(input);
            _fields.Add(field.Key, input);
        }
        line?.Finish();
        _updating = false;
        RefreshFieldStates();
    }

    /// <summary>The scheme after the secure switch follows the switch ("https://" or "http://").</summary>
    private void UpdateSchemes()
    {
        if (_descriptor is not { } descriptor) return;
        foreach (FieldInput input in _fields.Values)
        {
            if (input is { Scheme: { } scheme, Control: CheckBox box })
                scheme.Text = DriveFacts.Scheme(descriptor.Family, box.IsChecked == true) ?? string.Empty;
        }
    }

    private FieldInput CreateInput(ProviderField field, string? initial, bool advanced, bool edited)
    {
        string label = _owner.T(field.LabelKey, field.Key);
        Control control;
        switch (field.Kind)
        {
            case ProviderFieldKind.Boolean:
                var box = new CheckBox { Content = label, IsChecked = string.Equals(initial, "true", StringComparison.OrdinalIgnoreCase) };
                box.IsCheckedChanged += (_, _) => OnFieldEdited(field.Key);
                control = box;
                break;
            case ProviderFieldKind.Choice:
                var choices = field.Choices.Select(choice => new Choice<string>(choice.Value,
                    choice.Label ?? _owner.T(choice.LabelKey, choice.Value))).ToArray();
                var select = new ComboBox
                {
                    ItemsSource = choices,
                    SelectedItem = choices.FirstOrDefault(choice => choice.Value == initial),
                    MinWidth = field.JoinsPreviousRow ? 110 : 200,
                    MaxWidth = InputMaxWidth,
                    HorizontalAlignment = HorizontalAlignment.Left,
                };
                select.SelectionChanged += (_, _) => OnFieldEdited(field.Key);
                control = select;
                break;
            case ProviderFieldKind.AddressList:
                control = new AlternateAddressInput(_owner, field, initial, () => OnFieldEdited(field.Key));
                break;
            case ProviderFieldKind.RemoteFolder:
                control = new RemoteFolderInput(initial)
                {
                    PlaceholderText = _owner.T(field.PlaceholderKey, field.Example ?? string.Empty),
                };
                break;
            default:
                var text = new TextBox
                {
                    Text = initial,
                    PasswordChar = field.IsSecret ? '●' : '\0',
                    AcceptsReturn = field.Kind == ProviderFieldKind.Multiline,
                    TextWrapping = field.Kind == ProviderFieldKind.Multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
                    MinHeight = field.Kind == ProviderFieldKind.Multiline ? 72 : 28,
                    PlaceholderText = _owner.T(field.PlaceholderKey, field.Example ?? string.Empty),
                    MaxLength = field.MaxLength ?? 0,
                    IsReadOnly = field.IsReadOnly,
                };
                if (field.Kind == ProviderFieldKind.Number)
                {
                    text.Width = 100;
                    text.HorizontalAlignment = HorizontalAlignment.Left;
                }
                TrackTextInput(text, () => OnFieldEdited(field.Key));
                control = text;
                break;
        }
        AutomationProperties.SetAutomationId(control, "Field_" + field.Key);

        var cell = new StackPanel { Spacing = 4 };
        if (control is CheckBox)
        {
            cell.Children.Add(control);
        }
        else
        {
            AutomationProperties.SetName(control, label);
            cell.Children.Add(Ui.Text(label));
            Control inputRow = control;
            if (control is TextBox path && !field.IsReadOnly && field.Kind is ProviderFieldKind.FilePath or ProviderFieldKind.FolderPath or ProviderFieldKind.KeyFile)
            {
                var browse = Ui.Button("Field_" + field.Key + "_Browse", _owner.T("ui.common.browse", _owner.U("Browse…", "찾아보기…")));
                AutomationProperties.SetName(browse, $"{browse.Content}: {label}");
                browse.Click += async (_, _) => await BrowseAsync(field, path);
                var row = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("*,Auto"), ColumnSpacing = 8, Children = { control, browse } };
                Grid.SetColumn(browse, 1);
                inputRow = row;
            }
            else if (control is RemoteFolderInput folder && !field.IsReadOnly)
            {
                var choose = Ui.Button("Field_" + field.Key + "_Choose", _owner.T("ui.driveform.folder.choose", _owner.U("Choose a folder", "폴더 선택")));
                choose.Click += async (_, _) => await OpenFolderPickerAsync(field, folder, choose);
                var row = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("*,Auto"), ColumnSpacing = 8, Children = { folder, choose } };
                Grid.SetColumn(choose, 1);
                inputRow = row;
            }
            else if (UnitText(field.Unit) is { Length: > 0 } unit)
            {
                var unitText = Ui.Text(unit, "secondary", wrap: false);
                unitText.VerticalAlignment = VerticalAlignment.Center;
                inputRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { control, unitText } };
            }
            cell.Children.Add(inputRow);
            // The remote path's placeholder is its only explanation ("Empty = top folder of the server"): a caption
            // under the field instead, so that it stays readable once something is typed.
            if (control is TextBox remotePath && field.Key == Drivio.Core.Providers.FieldKeys.Path && !string.IsNullOrEmpty(remotePath.PlaceholderText))
            {
                cell.Children.Add(Ui.Text(remotePath.PlaceholderText, "caption"));
                remotePath.PlaceholderText = null;
            }
        }
        if (field.DescriptionKey is { } explanation && _owner.T(explanation, string.Empty) is { Length: > 0 } description)
            cell.Children.Add(Ui.Text(description, "caption"));
        if (field.Kind is ProviderFieldKind.RemoteChoice)
        {
            cell.Children.Add(Ui.Text(_owner.U("Use the stored identifier or leave the provider default.",
                "저장된 식별자를 사용하거나 공급자 기본값을 유지하십시오."), "caption"));
        }
        return new FieldInput(field, control, cell, advanced, edited);
    }

    private string UnitText(FieldUnit unit) => unit switch
    {
        FieldUnit.Seconds => _owner.T("unit.seconds", "s"),
        FieldUnit.Minutes => _owner.T("unit.minutes", "min"),
        FieldUnit.Megabytes => _owner.T("unit.megabytes", "MB"),
        FieldUnit.Gigabytes => _owner.T("unit.gigabytes", "GB"),
        FieldUnit.MegabytesPerSecond => _owner.T("unit.megabytes.per.second", "MB/s"),
        FieldUnit.Count => _owner.T("unit.count", "×"),
        _ => string.Empty,
    };

    private void OnFieldEdited(string key)
    {
        if (_updating || !_fields.TryGetValue(key, out FieldInput? input)) return;
        input.Edited = true;
        RefreshFieldStates();
        MarkChanged();
    }

    /// <summary>
    /// Applies the provider rules (ProviderForm.ApplyDefaults and GetStates) to the rule state of every field, then
    /// lays the rows out from it. The rule state, not the layout, decides what is saved.
    /// </summary>
    private void RefreshFieldStates()
    {
        if (_descriptor is not { } descriptor) return;
        var supplied = _fields.Values.Where(input => input.Edited)
            .ToDictionary(input => input.Field.Key, input => input.Read(), StringComparer.Ordinal);
        Dictionary<string, string> effective = ProviderForm.ApplyDefaults(descriptor.Fields, supplied);
        _updating = true;
        try
        {
            foreach (ProviderFieldState state in ProviderForm.GetStates(descriptor.Fields, effective))
            {
                if (!_fields.TryGetValue(state.Field.Key, out FieldInput? input)) continue;
                if (!input.Edited && !state.Field.IsSecret)
                    input.Write(effective.GetValueOrDefault(state.Field.Key));
                input.RuleVisible = state.IsVisible;
                input.RuleEnabled = state.IsEnabled;
                input.Row.IsVisible = state.IsVisible;
                input.Row.IsEnabled = state.IsEnabled;
                input.Control.IsEnabled = state.IsEnabled && !state.Field.IsReadOnly;
            }
        }
        finally
        {
            _updating = false;
        }
        foreach (FieldLine line in _lines) line.Refresh();
        UpdateSchemes();
        UpdateAddressPreview(effective);
        UpdateTunnelChoices();
        UpdateTunnelSuggestion();
        _sharedItemsWarning.IsVisible = descriptor.Family == ProviderFamilies.MicrosoftGraph
            && (effective.GetValueOrDefault(Drivio.Core.Providers.FieldKeys.Location) == SubKindKeys.Shared
                || descriptor.Preset.GetValue(PresetKeys.FixedSubKind) == SubKindKeys.Shared);
        _noFields.IsVisible = !_fields.Values.Any(input => !input.Advanced && input.RuleVisible);
        _optionsQuestion.IsVisible = _fields.Values.Any(input => input.Advanced && input.RuleVisible);
    }

    // ----- Mount step -----

    /// <summary>A folder mount: always off Windows, otherwise the "Folder" choice.</summary>
    private bool UsesFolder => !_windows || _useFolder.IsChecked == true;

    /// <summary>Rule state of "Connect when Windows starts" (stored only while it applies, as before).</summary>
    private bool BootApplies => _windows && _public.IsChecked == true;

    /// <summary>Rule state of the LAN share choice: an Everyone drive that appears as a local disk (a folder always does).</summary>
    private bool ShareApplies => BootApplies && (UsesFolder || _localDiskChoice);

    /// <summary>Rule state of the LAN share and its name (stored only while it applies, as before).</summary>
    private bool ShareFieldsApply => ShareApplies && _share.IsChecked == true;

    /// <summary>
    /// Enables the mount choices from the rule state. A folder always appears as a local disk, so "Show it as" shows
    /// Local disk and is disabled while Folder is chosen; the Network or Local choice for a drive letter is kept apart
    /// (<see cref="_localDiskChoice"/>) and comes back when Drive letter is chosen again. Disabled choices give their
    /// reason as a tool-tip.
    /// </summary>
    private void UpdateMountOptions()
    {
        bool folder = UsesFolder;
        _letter.IsEnabled = !folder;
        _folderPath.IsEnabled = _folderBrowse.IsEnabled = folder;

        bool updating = _updating;
        _updating = true;
        try
        {
            _appearanceLocal.IsChecked = folder || _localDiskChoice;
            _appearanceNetwork.IsChecked = !folder && !_localDiskChoice;
        }
        finally
        {
            _updating = updating;
        }
        _appearanceNetwork.IsEnabled = _appearanceLocal.IsEnabled = !folder;
        string folderReason = _owner.U("A folder mount always appears as a local disk.", "폴더 마운트는 항상 로컬 디스크로 표시됩니다.");
        ToolTip.SetTip(_appearanceNetwork, folder ? folderReason : null);
        ToolTip.SetTip(_appearanceLocal, folder ? folderReason : null);

        _boot.IsEnabled = BootApplies;
        ToolTip.SetTip(_boot, BootApplies ? null
            : _owner.T("validation.drive.boot.requires.public", _owner.U("Connecting when Windows starts only works for a public drive.", "Windows 시작 시 연결은 공용 드라이브에서만 동작합니다.")));
        _share.IsEnabled = ShareApplies;
        ToolTip.SetTip(_share, ShareApplies ? null
            : _owner.T("validation.drive.lan.share.requires.public.local.disk", _owner.U("Sharing on the network needs a public drive shown as a local disk.", "네트워크에 공유하려면 로컬 디스크로 표시되는 공용 드라이브여야 합니다.")));
        _shareName.IsEnabled = ShareFieldsApply;
        ToolTip.SetTip(_shareName, ShareFieldsApply ? null : ToolTip.GetTip(_share));
    }

    private async Task BrowseMountFolderAsync()
    {
        if (_operation is not null) return;
        try
        {
            var folders = await _owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = _owner.T("ui.driveform.mount.folder.dialog.title", _owner.U("Choose an empty folder for the drive", "드라이브용 빈 폴더 선택")),
            });
            if (folders.FirstOrDefault()?.TryGetLocalPath() is { } folder) _folderPath.Text = folder;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            ShowStatus(_owner.U("Could not open the folder picker. Enter the local path directly.", "폴더 선택기를 열지 못했습니다. 로컬 경로를 직접 입력하십시오."), StatusTone.Danger);
        }
    }

    private async Task BrowseAsync(ProviderField field, TextBox input)
    {
        if (_operation is not null) return;
        try
        {
            if (field.Kind == ProviderFieldKind.FolderPath)
            {
                var folders = await _owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                {
                    Title = _owner.T("ui.folderpicker.title", _owner.U("Choose a folder", "폴더 선택")),
                });
                if (folders.FirstOrDefault()?.TryGetLocalPath() is { } folder) input.Text = folder;
                return;
            }

            bool keyFile = field.Kind == ProviderFieldKind.KeyFile;
            var files = await _owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = keyFile ? _owner.T("ui.driveform.keyfile.dialog.title", _owner.U("Choose a private key file", "개인 키 파일 선택"))
                    : _owner.U("Choose a file", "파일 선택"),
                FileTypeFilter = field.FileExtensions.Count > 0
                    ? [new FilePickerFileType(keyFile ? _owner.T("ui.driveform.keyfile.filter", _owner.U("Private key files", "개인 키 파일"))
                            : _owner.U("Supported files", "지원되는 파일"))
                        { Patterns = field.FileExtensions.Select(extension => $"*{extension}").ToArray() }, FilePickerFileTypes.All]
                    : [FilePickerFileTypes.All],
            });
            if (files.FirstOrDefault()?.TryGetLocalPath() is { } file) input.Text = file;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            ShowStatus(_owner.U("Could not open the file picker. Enter the local path directly.", "파일 선택기를 열지 못했습니다. 로컬 경로를 직접 입력하십시오."), StatusTone.Danger);
        }
    }

    // ----- Draft, test and save (engine calls unchanged) -----

    /// <summary>
    /// Builds the draft exactly as the single-page editor did. Provider settings come from fields whose rule state is
    /// visible and enabled, whichever step shows them; an empty value removes the key; secrets only when non-empty.
    /// "Connect when Windows starts" and the LAN share are stored only while their rules apply.
    /// </summary>
    private DriveDraft? ReadDraft(out string? error, out EditorStep? errorStep, bool connectionOnly = false)
    {
        error = null;
        errorStep = null;
        if (_descriptor is not { } descriptor || string.IsNullOrWhiteSpace(_name.Text))
        {
            error = _owner.U("Choose a storage provider and enter a drive name.", "저장소 공급자를 선택하고 드라이브 이름을 입력하십시오.");
            errorStep = _descriptor is null && _steps.Contains(EditorStep.Storage) ? EditorStep.Storage : EditorStep.Mount;
            return null;
        }
        bool folder = UsesFolder;
        string path = folder ? _folderPath.Text?.Trim() ?? string.Empty : string.Empty;
        char? letter = folder ? null : (_letter.SelectedItem as Choice<char?>)?.Value;
        if (!connectionOnly && folder && (!Path.IsPathFullyQualified(path) || !AppSettingsValidator.IsLocalAbsolutePath(path)))
        {
            error = _owner.T("validation.drive.folder.invalid", _owner.U("Enter the full path of a folder on a local disk.", "로컬 디스크에 있는 폴더의 전체 경로를 입력하십시오."));
            errorStep = EditorStep.Mount;
            return null;
        }
        string? shareName = ShareFieldsApply ? _shareName.Text?.Trim() : null;
        if (!connectionOnly && ShareFieldsApply && string.IsNullOrEmpty(shareName))
        {
            error = _owner.U("Enter a network share name.", "네트워크 공유 이름을 입력하십시오.");
            errorStep = EditorStep.Mount;
            return null;
        }

        DriveDefinition baseline = _existing ?? DriveDefinition.CreateNew(
            descriptor, _name.Text.Trim(), DateTimeOffset.UtcNow, _draftId, _engine?.Settings.Current);
        if (UsesWireGuard && (!HasWireGuardProfile || baseline.Behavior.SignInOnEachConnection))
        {
            error = baseline.Behavior.SignInOnEachConnection
                ? _owner.T(UiStringKeys.DriveForm.WireGuardRemember, "Turn off sign-in on every connection to use WireGuard.")
                : _owner.T(UiStringKeys.DriveForm.WireGuardMissing, "Select a WireGuard .conf file.");
            errorStep = EditorStep.Connection;
            return null;
        }
        DriveAdvancedOptions advanced = baseline.Advanced;
        if (!connectionOnly && _steps.Contains(EditorStep.Options) && !_advanced.TryApply(baseline.Advanced, out advanced, out error))
        {
            errorStep = EditorStep.Options;
            return null;
        }
        var settings = new Dictionary<string, string>(baseline.Settings, StringComparer.Ordinal);
        foreach ((string key, string value) in _learnedSettings) settings[key] = value;
        var secrets = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach ((string key, FieldInput input) in _fields)
        {
            if (!input.Saves)
            {
                if (!input.Field.IsReadOnly && !input.Field.IsSecret) settings.Remove(key);
                continue;
            }
            string value = input.Read();
            if (input.Field.IsSecret)
            {
                if (value.Length > 0) secrets[key] = value;
            }
            else if (value.Length > 0) settings[key] = value;
            else settings.Remove(key);
        }

        var definition = baseline with
        {
            Name = _name.Text.Trim(),
            Settings = settings.AsReadOnly(),
            Advanced = advanced,
            Network = ApplyTunnelRoute(baseline.Network, secrets),
            Mount = baseline.Mount with
            {
                Target = folder ? MountTargetKind.Folder : MountTargetKind.DriveLetter,
                FolderPath = folder ? path : baseline.Mount.FolderPath,
                Letter = folder ? baseline.Mount.Letter : letter,
                Scope = _public.IsChecked == true ? MountScope.Public : MountScope.Private,
                Appearance = folder || _localDiskChoice ? MountAppearance.LocalDisk : MountAppearance.NetworkDrive,
                LanShare = shareName is null ? null : (baseline.Mount.LanShare ?? new DriveLanShare { ShareName = shareName }) with { ShareName = shareName },
            },
            Behavior = baseline.Behavior with
            {
                ConnectAtStart = _connect.IsChecked == true,
                ConnectAtBoot = BootApplies && _boot.IsChecked == true,
                ReadOnly = _readOnly.IsChecked == true,
            },
        };
        return new DriveDraft { Definition = definition, IsNew = _existing is null, Secrets = new DriveSecrets { Values = secrets.AsReadOnly() } };
    }

    private async Task ExecuteAsync(bool test, bool closeAfterSave = true)
    {
        if (_operation is not null || _closed || (ViewOnly && (test || _changed))) return;
        if (!test && _existing is not null && !_changed && closeAfterSave)
        {
            Close(saved: false);
            return;
        }
        _problems.Clear();
        if (ReadDraft(out string? invalid, out EditorStep? invalidStep) is not { } draft)
        {
            if (invalidStep is { } step) _problems.Add(step);
            if (test) ShowTestStatus(invalid, StatusTone.Danger);
            else ShowStatus(invalid, StatusTone.Danger);
            if (!test && invalidStep is { } target) GoTo(target);
            ShowStep();
            return;
        }
        if (_engine is null)
        {
            // The demo: the draft is valid; nothing is tested or saved.
            string demo = _owner.U("Demo preview: nothing was tested or saved.", "데모 미리보기이므로 테스트하거나 저장하지 않았습니다.");
            if (test) ShowTestStatus(demo, StatusTone.Neutral);
            else ShowStatus(demo, StatusTone.Neutral);
            ShowStep();
            return;
        }
        using var operation = new CancellationTokenSource();
        _operation = operation;
        if (test) ShowTestStatus(_owner.U("Testing connection…", "연결 테스트 중…"), StatusTone.Busy);
        else ShowStatus(_existing is null ? _owner.U("Saving drive…", "드라이브 저장 중…")
            : _owner.T("drive.activity.editing", _owner.U("Saving changes…", "변경 내용을 저장하는 중…")), StatusTone.Busy);
        ShowStep();
        bool saved = false;
        try
        {
            draft = await AddKeyFileSecretsAsync(draft, operation.Token);
            if (test)
            {
                var outcome = await _engine.Drives.TestAsync(draft, operation.Token);
                if (outcome.Succeeded) ShowTestStatus(_owner.U("Connection test completed.", "연결 테스트를 마쳤습니다."), StatusTone.Success);
                else
                {
                    MarkProblems(outcome.Validation);
                    ShowTestStatus(ErrorText(outcome.Error, outcome.Validation), StatusTone.Danger);
                }
            }
            else
            {
                DriveOperationResult outcome = await StoreAsync(draft, operation.Token);
                saved = outcome.Succeeded;
                if (saved && !closeAfterSave)
                {
                    ShowStatus(_owner.U("Changes saved.", "변경 내용을 저장했습니다."), StatusTone.Success);
                }
                else if (!saved)
                {
                    MarkProblems(outcome.Validation);
                    ShowStatus(ErrorText(outcome.Error, outcome.Validation), StatusTone.Danger);
                }
            }
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            string cancelled = _owner.T("status.cancelled", _owner.U("The operation was cancelled.", "작업이 취소되었습니다."));
            if (test) ShowTestStatus(cancelled, StatusTone.Neutral);
            else ShowStatus(cancelled, StatusTone.Neutral);
        }
        catch (EngineException exception)
        {
            string message = _owner.Localizer.GetText(exception.Error);
            if (test) ShowTestStatus(message, StatusTone.Danger);
            else ShowStatus(message, StatusTone.Danger);
        }
        catch (KeyFileException)
        {
            string message = _owner.U("Choose a readable local private-key file up to 64 KiB.", "읽을 수 있는 64 KiB 이하의 로컬 개인 키 파일을 선택하십시오.");
            _problems.Add(EditorStep.Connection);
            if (test) ShowTestStatus(message, StatusTone.Danger);
            else ShowStatus(message, StatusTone.Danger);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            string message = _owner.U("The engine could not complete the operation.", "엔진에서 작업을 완료하지 못했습니다.");
            if (test) ShowTestStatus(message, StatusTone.Danger);
            else ShowStatus(message, StatusTone.Danger);
        }
        finally
        {
            _operation = null;
            if (!_closed) ShowStep();
        }
        if (saved && closeAfterSave) Close(saved: true);
    }

    /// <summary>Marks the steps that hold the fields named by a failed validation.</summary>
    private void MarkProblems(DriveValidationResult? validation)
    {
        if (validation is not { IsValid: false }) return;
        foreach (var issue in validation.Errors)
        {
            string? key = issue.Key;
            string? fieldKey = key?.StartsWith(DriveOptionKeys.SettingPrefix, StringComparison.Ordinal) == true
                ? key[DriveOptionKeys.SettingPrefix.Length..] : key;
            if (fieldKey is not null && _fields.TryGetValue(fieldKey, out FieldInput? input))
                _problems.Add(input.Advanced ? EditorStep.Options : EditorStep.Connection);
            else if (key?.StartsWith(DriveOptionKeys.SettingPrefix, StringComparison.Ordinal) == true
                || key?.StartsWith("proxy.", StringComparison.Ordinal) == true || key == DriveOptionKeys.UseProxy)
                _problems.Add(EditorStep.Connection);
            else if (key?.StartsWith("adv.", StringComparison.Ordinal) == true && _steps.Contains(EditorStep.Options))
                _problems.Add(EditorStep.Options);
            else _problems.Add(EditorStep.Mount);
        }
    }

    private async Task<DriveDraft> AddKeyFileSecretsAsync(DriveDraft draft, CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, string?>(draft.Secrets.Values, StringComparer.Ordinal);
        foreach (FieldInput input in _fields.Values)
        {
            if (input.Field.ContentSecretKey is not { } secretKey || !input.Saves)
                continue;

            string path = input.Read();
            if (_existing?.Settings.TryGetValue(input.Field.Key, out string? previous) == true && path == previous)
                continue;
            if (path.Length == 0)
            {
                if (_existing?.Settings.ContainsKey(input.Field.Key) == true) values[secretKey] = null;
                continue;
            }
            if (!Path.IsPathFullyQualified(path)) throw new KeyFileException();

            byte[] buffer = new byte[(64 * 1024) + 1];
            try
            {
                await using FileStream stream = File.OpenRead(path);
                if (stream.Length >= buffer.Length) throw new KeyFileException();
                int size = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, cancellationToken);
                if (size == 0 || size >= buffer.Length) throw new KeyFileException();
                values[secretKey] = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                    .GetString(buffer, 0, size).TrimStart('\uFEFF');
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.DecoderFallbackException)
            {
                throw new KeyFileException();
            }
            finally
            {
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(buffer);
            }
        }
        return draft with { Secrets = new DriveSecrets { Values = values.AsReadOnly() } };
    }

    private sealed class KeyFileException : Exception;

    private string ErrorText(EngineError? error, DriveValidationResult? validation)
    {
        if (validation is { IsValid: false })
        {
            return string.Join("\n", validation.Errors.Take(3).Select(issue =>
                _owner.T(issue.MessageKey, issue.Key)));
        }

        return error is null ? _owner.U("The request did not complete.", "요청이 완료되지 않았습니다.") : _owner.Localizer.GetText(error);
    }

    private void ShowStatus(string? text, StatusTone? tone)
    {
        _status.Text = text;
        ToolTip.SetTip(_status, string.IsNullOrEmpty(text) ? null : text);
        Ui.SetTone(_status, tone is StatusTone.Danger ? StatusTone.Danger : StatusTone.Neutral);
    }

    private void ShowTestStatus(string? text, StatusTone tone)
    {
        _testStatus.Text = text;
        _testStatus.IsVisible = !string.IsNullOrEmpty(text);
        Ui.SetTone(_testStatus, tone switch
        {
            StatusTone.Danger => StatusTone.Danger,
            StatusTone.Success => StatusTone.Success,
            _ => StatusTone.Neutral,
        });
    }

    // ----- Closing -----

    /// <summary>
    /// Cancel, Esc and the "Drives" link: a running test or save is cancelled first and the wizard stays open (as the
    /// editor window did); otherwise it asks before discarding changes, then closes.
    /// </summary>
    public async Task RequestCloseAsync()
    {
        if (_closed) return;
        if (_folderPicker is not null)
        {
            ReturnFromFolderPicker();
            return;
        }
        if (_operation is not null)
        {
            _operation.Cancel();
            return;
        }
        if (_changed)
        {
            bool discard;
            try
            {
                discard = await BasicDialog.ConfirmAsync(_owner,
                    _owner.T("ui.driveform.discard.confirm.title", _owner.U("Discard changes?", "변경 내용을 버리시겠습니까?")),
                    _owner.T("ui.driveform.discard.confirm.text", _owner.U("The changes to this drive have not been saved.", "이 드라이브의 변경 내용이 저장되지 않았습니다.")),
                    _owner.T("ui.driveform.discard.confirm.action", _owner.U("Discard", "버리기")),
                    _owner.LockToken, StatusTone.Warning, safeDefault: true);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            if (!discard || _closed) return;
        }
        Close(saved: false);
    }

    /// <summary>Lock: closes at once without asking; a running request is cancelled; secrets are cleared.</summary>
    public void CloseForLock()
    {
        _operation?.Cancel();
        Close(saved: false);
    }

    private void Close(bool saved)
    {
        if (_closed) return;
        _closed = true;
        ReturnFromFolderPicker();
        if (_engine is not null && _existing is not null) _engine.Drives.DriveChanged -= HandleDriveChanged;
        if (!saved && _existing is null && _folderSignedIn) _ = DiscardFolderDraftAsync();
        ClearSecrets();
        _owner.OnEditorClosed(this, saved);
    }

    private void ClearSecrets()
    {
        bool updating = _updating;
        _updating = true;
        foreach (FieldInput input in _fields.Values)
        {
            if (!input.Field.IsSecret || input.Control is not TextBox text) continue;
            text.Clear();
            input.Edited = false;
        }
        _updating = updating;
    }

    // ----- Parts -----

    /// <summary>One provider field: its control, its layout cell, and its rule state (what the provider rules say).</summary>
    private sealed class FieldInput(ProviderField field, Control control, StackPanel row, bool advanced, bool edited)
    {
        public ProviderField Field { get; } = field;
        public Control Control { get; } = control;
        public StackPanel Row { get; } = row;
        public bool Advanced { get; } = advanced;
        public bool Edited { get; set; } = edited;
        public bool RuleVisible { get; set; } = true;
        public bool RuleEnabled { get; set; } = true;

        /// <summary>The "secure connection" switch of a storage whose address has a scheme.</summary>
        public bool IsSchemeSwitch { get; set; }

        /// <summary>The scheme shown after the switch once it leads the address row; null while it is a plain check box.</summary>
        public TextBlock? Scheme { get; private set; }

        /// <summary>
        /// Draws the switch as it leads the address row: the box without its caption (the caption is its tool-tip and
        /// accessible name), the scheme it selects in the monospace face, and a blank line above it, so that the box
        /// lines up with the inputs under their labels.
        /// </summary>
        public void ShowAsScheme(string label)
        {
            if (Control is not CheckBox box || Scheme is not null) return;
            box.Content = null;
            box.Padding = new Thickness(0);
            box.MinWidth = 0;
            ToolTip.SetTip(box, label);
            AutomationProperties.SetName(box, label);
            Scheme = new TextBlock { Classes = { "mono" }, VerticalAlignment = VerticalAlignment.Center, FlowDirection = FlowDirection.LeftToRight };
            var blank = new TextBlock { Text = "\u00A0" };
            AutomationProperties.SetAccessibilityView(blank, AccessibilityView.Raw);
            Row.Children.Clear();
            Row.Children.Add(blank);
            Row.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { box, Scheme } });
        }

        /// <summary>Saved when the provider rules show and enable it, like a visible and enabled row before.</summary>
        public bool Saves => RuleVisible && RuleEnabled && !Field.IsReadOnly;

        public string Read() => Control switch
        {
            CheckBox check => check.IsChecked == true ? "true" : "false",
            ComboBox combo when combo.SelectedItem is Choice<string> choice => choice.Value,
            RemoteFolderInput folder => folder.Encoded,
            AlternateAddressInput addresses => addresses.Read(),
            TextBox text => Field.IsSecret ? text.Text ?? string.Empty : text.Text?.Trim() ?? string.Empty,
            _ => string.Empty,
        };

        public void Write(string? value)
        {
            switch (Control)
            {
                case CheckBox check:
                    check.IsChecked = string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
                    break;
                case ComboBox combo when combo.ItemsSource is IEnumerable<Choice<string>> choices:
                    combo.SelectedItem = choices.FirstOrDefault(choice => choice.Value == value);
                    break;
                case RemoteFolderInput folder:
                    folder.Write(value);
                    break;
                case AlternateAddressInput addresses:
                    addresses.Write(value);
                    break;
                case TextBox text:
                    text.Text = value;
                    break;
            }
        }
    }

    /// <summary>One row of the form: a field, or related fields side by side (scheme, host, port).</summary>
    private sealed class FieldLine(bool advanced)
    {
        private readonly List<(FieldInput Input, GridLength Width)> _cells = [];

        public Grid Grid { get; } = new();

        public bool Advanced { get; } = advanced;

        /// <summary>A check box other than the secure switch that leads an address row.</summary>
        public bool HasPlainCheckBox => _cells.Any(cell => cell.Input.Field.Kind == ProviderFieldKind.Boolean && !cell.Input.IsSchemeSwitch);

        /// <summary>The secure switch when it is the row's only cell so far.</summary>
        public FieldInput? SchemeSwitch => _cells is [{ Input.IsSchemeSwitch: true } only] ? only.Input : null;

        public bool Contains(FieldInput input) => _cells.Any(cell => ReferenceEquals(cell.Input, input));

        /// <summary>
        /// A user name alone on its row takes the password that follows it (docs/UI.md: user and password on one row),
        /// as the Windows client pairs them.
        /// </summary>
        public bool TakesPassword(ProviderField field) =>
            field is { Kind: ProviderFieldKind.Password, Group: ProviderFieldGroup.SignIn, JoinsPreviousRow: false }
            && _cells is [{ Input.Field: { Kind: ProviderFieldKind.Text, IsSecret: false, Group: ProviderFieldGroup.SignIn } }];

        public void Add(FieldInput input)
        {
            GridLength width = input.Field.Kind is ProviderFieldKind.Number or ProviderFieldKind.Choice or ProviderFieldKind.Boolean
                ? GridLength.Auto
                : new GridLength(1, GridUnitType.Star);
            Grid.ColumnDefinitions.Add(new ColumnDefinition(width));
            Grid.Children.Add(input.Row);
            Grid.SetColumn(input.Row, _cells.Count);
            input.Row.VerticalAlignment = VerticalAlignment.Top;
            _cells.Add((input, width));
        }

        public void Finish()
        {
            if (_cells.Count != 1) return;
            _cells[0] = (_cells[0].Input, new GridLength(1, GridUnitType.Star));
            Grid.ColumnDefinitions[0].Width = _cells[0].Width;
        }

        public void Refresh()
        {
            bool any = false;
            for (int i = 0; i < _cells.Count; i++)
            {
                (FieldInput input, GridLength width) = _cells[i];
                bool visible = input.RuleVisible;
                Grid.ColumnDefinitions[i].Width = visible ? width : new GridLength(0);
                input.Row.Margin = new Thickness(visible && any ? 10 : 0, 0, 0, 0);
                any |= visible;
            }
            Grid.IsVisible = any;
        }
    }

    /// <summary>
    /// One entry of the step list: the accent bar of the current step; when adding, the number in a circle (a grey
    /// check once finished); a warning mark on a problem; the name with an inline suffix ("(optional)"); and under it a
    /// secondary line that may wrap (the chosen storage). The edit wizard's entries are unnumbered tabs.
    /// </summary>
    private sealed class StepItem
    {
        private readonly int _number;
        private readonly bool _numbered;
        private readonly Border _circle = new() { Classes = { "step-number" }, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _digit = new();
        private readonly Glyph _check = new("Check", 12) { HorizontalAlignment = HorizontalAlignment.Center };
        private readonly Glyph _warning = new("AlertOutline", 16) { Classes = { "warning" }, HorizontalAlignment = HorizontalAlignment.Center };
        private readonly Panel _mark;
        private readonly Grid _grid;
        private readonly TextBlock _label = new() { VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _suffix = new() { Classes = { "caption" }, VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.Normal };
        private readonly TextBlock _detail = new WrappingText { Classes = { "caption" }, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.Normal };
        private string _name = string.Empty;

        public StepItem(EditorStep step, int number, bool numbered)
        {
            _number = number;
            _numbered = numbered;
            _digit.Text = number.ToString(CultureInfo.CurrentCulture);
            _circle.Child = new Panel { Children = { _digit, _check } };
            _mark = new Panel { Width = 18, Height = 18, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 7, 0, 0), Children = { _circle, _warning } };
            var name = new WrapPanel { ItemSpacing = 6, Children = { _label, _suffix } };
            var text = new StackPanel { Margin = new Thickness(0, 7), VerticalAlignment = VerticalAlignment.Center, Children = { name, _detail } };
            _grid = new Grid
            {
                ColumnDefinitions = ColumnDefinitions.Parse("Auto,*"),
                ColumnSpacing = 10,
                Margin = new Thickness(18, 0, 12, 0),
                Children = { _mark, text },
            };
            Grid.SetColumn(text, 1);
            Item = new ListBoxItem { Tag = step, Content = new Panel { Children = { new Border { Classes = { "step-bar" } }, _grid } } };
            AutomationProperties.SetAutomationId(Item, "DriveForm_Step_" + step);
        }

        public ListBoxItem Item { get; }

        public void SetLabel(string name)
        {
            _name = name;
            _label.Text = name;
        }

        /// <param name="doneText">"Done": said with the name of a finished step, whose check mark is drawn only.</param>
        public void Update(bool done, bool problem, string? suffix, string? detail, string problemText, string doneText)
        {
            _circle.Classes.Set("done", done && !problem);
            _check.IsVisible = done && !problem;
            _digit.IsVisible = !(done && !problem);
            _circle.IsVisible = _numbered && !problem;
            _warning.IsVisible = problem;
            _mark.IsVisible = _numbered || problem;
            _grid.ColumnSpacing = _mark.IsVisible ? 10 : 0;
            _suffix.Text = suffix;
            _suffix.IsVisible = !string.IsNullOrEmpty(suffix);
            _detail.Text = detail;
            _detail.IsVisible = !string.IsNullOrEmpty(detail);
            ToolTip.SetTip(Item, problem ? problemText : null);
            string name = _numbered ? string.Create(CultureInfo.CurrentCulture, $"{_number} {_name}") : _name;
            if (!string.IsNullOrEmpty(suffix)) name = $"{name} {suffix}";
            // The marks are drawn only, so the name says what they show ("1 Storage, Done, WebDAV"; "3 Mount, Check this step").
            string?[] parts = [name, done && !problem ? doneText : null, problem ? problemText : detail];
            AutomationProperties.SetName(Item, string.Join(", ", parts.Where(part => !string.IsNullOrEmpty(part))));
        }
    }
}
