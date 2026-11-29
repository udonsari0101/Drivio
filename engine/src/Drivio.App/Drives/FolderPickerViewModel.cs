using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Drivio.App.Shell.Navigation;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Localization;

namespace Drivio.App.Drives;

/// <summary>One source tab of the folder picker (My Drive, Shared with me, ..., a pasted link).</summary>
internal sealed partial class FolderSourceViewModel : ObservableObject
{
    /// <summary>Creates the tab.</summary>
    /// <param name="source">The source; <see langword="null"/> for the single unnamed source of a field without tabs.</param>
    public FolderSourceViewModel(RemoteFolderSource? source)
    {
        Source = source;
    }

    /// <summary>The source; <see langword="null"/> for a field without tabs.</summary>
    public RemoteFolderSource? Source { get; }

    /// <summary>The source's key, as passed to the engine (empty for a field without tabs).</summary>
    public string Key => Source?.Key ?? string.Empty;

    /// <summary>The caption's string key; <see langword="null"/> for a field without tabs.</summary>
    public string? LabelKey => Source?.LabelKey;

    /// <summary>True for the tab that takes a pasted folder link instead of a list.</summary>
    public bool AcceptsLink => Source?.AcceptsLink == true;

    /// <summary>The tab's automation id.</summary>
    public string AutomationId => "FolderPicker_Tab_" + (Key.Length == 0 ? "Default" : Key);

    /// <summary>The visible label: what a screen reader announces for the item (never the type name).</summary>
    /// <returns>The source's caption in the language in force; empty for the single unnamed source.</returns>
    public override string ToString() => LabelKey is { } key ? Drivio.App.Localization.LocalizationSource.Current.Localizer[key] : string.Empty;

    /// <summary>True when the tab is shown.</summary>
    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

/// <summary>One folder of the picker's list: name, owner, date (UIS-036).</summary>
internal sealed class FolderEntryViewModel
{
    /// <summary>Creates the row.</summary>
    /// <param name="entry">The folder.</param>
    /// <param name="localizer">The texts (dates in the culture of the texts).</param>
    public FolderEntryViewModel(RemoteFolderEntry entry, ILocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(localizer);
        Entry = entry;
        ModifiedText = entry.ModifiedUtc?.ToLocalTime().ToString("g", localizer.Culture) ?? string.Empty;
    }

    /// <summary>The folder.</summary>
    public RemoteFolderEntry Entry { get; }

    /// <summary>The folder's name.</summary>
    public string Name => Entry.Link.Name.Length > 0 ? Entry.Link.Name : Entry.Link.Id;

    /// <summary>The owner as the service reports it.</summary>
    public string Owner => Entry.Owner ?? string.Empty;

    /// <summary>The modification time in the culture of the texts.</summary>
    public string ModifiedText { get; }

    /// <summary>True when the folder can be entered.</summary>
    public bool CanEnter => Entry.CanEnter;

    /// <summary>True when the folder can be chosen.</summary>
    public bool CanSelect => Entry.CanSelect;

    /// <summary>The visible label: what a screen reader announces for the item (never the type name).</summary>
    /// <returns>The folder's name.</returns>
    public override string ToString() => Name;
}

/// <summary>One step of the breadcrumb: the top level of the source, or a folder.</summary>
/// <param name="Folder">The folder; <see langword="null"/> for the top level.</param>
/// <param name="Text">The step's caption.</param>
/// <param name="Index">The step's position (for its automation id).</param>
internal sealed record FolderCrumbViewModel(RemoteFolderLink? Folder, string Text, int Index)
{
    /// <summary>The visible label: what a screen reader announces for the item (never the type name).</summary>
    /// <returns><see cref="Text"/>.</returns>
    public override string ToString() => Text;

    /// <summary>The automation id of the step's button.</summary>
    public string AutomationId => string.Create(CultureInfo.InvariantCulture, $"FolderPicker_Crumb_{Index}");
}

/// <summary>
/// The cloud folder picker of a remote-folder field (UIS-036): source tabs, a breadcrumb, the folder list loaded
/// one level at a time through the engine's browse call (with paging), a link tab that resolves a pasted folder
/// link, sign-in when the storage asks for it, and OK (disabled until a folder is chosen) and Cancel. It is
/// opened over the add or edit form and returns to it with the chosen folder.
/// </summary>
internal sealed partial class FolderPickerViewModel : FlyoutPageBase, IFolderPickerPage
{
    private readonly DriveScreenServices _services;
    private readonly ILogger _logger;
    private readonly TaskCompletionSource<RemoteFolderLink?> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<RemoteFolderLink> _path = [];
    private CancellationTokenSource? _load;
    private string? _continuation;
    private DriveDraft _draft;

    /// <summary>Creates the picker.</summary>
    /// <param name="request">What to browse.</param>
    /// <param name="services">The drive screens' services.</param>
    public FolderPickerViewModel(FolderPickerRequest request, DriveScreenServices services)
        : base(FlyoutKind.FolderPicker, UiStringKeys.FolderPicker.Title)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(services);
        Request = request;
        _services = services;
        _logger = services.LoggerFactory.CreateLogger<FolderPickerViewModel>();
        _draft = request.Draft;
        Sources = request.Sources.Count == 0
            ? [new FolderSourceViewModel(null)]
            : [.. request.Sources.Select(source => new FolderSourceViewModel(source))];
        HasTabs = request.Sources.Count > 0;
        FolderSourceViewModel first = request.Current?.Source is { } currentSource
            ? Sources.FirstOrDefault(source => source.Key == currentSource) ?? Sources[0]
            : Sources.FirstOrDefault(source => !source.AcceptsLink) ?? Sources[0];
        SelectedSource = first;
        Selected = request.Current;
        Crumbs.Add(new FolderCrumbViewModel(null, services.Localizer[UiStringKeys.FolderPicker.Root], 0));
        Folders.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasOwners));
    }

    /// <summary>True when a folder of the level has an owner: only then does the list show the Owner column.</summary>
    public bool HasOwners => Folders.Any(folder => folder.Owner.Length > 0);

    /// <summary>What the picker browses.</summary>
    public FolderPickerRequest Request { get; }

    /// <inheritdoc />
    public Task<RemoteFolderLink?> Completion => _completion.Task;

    /// <summary>The source tabs (one unnamed source when the field has none).</summary>
    public IReadOnlyList<FolderSourceViewModel> Sources { get; }

    /// <summary>True when the field has named sources, shown as tabs.</summary>
    public bool HasTabs { get; }

    /// <summary>The tab shown.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLinkMode))]
    [NotifyPropertyChangedFor(nameof(SharedItemsWarning))]
    public partial FolderSourceViewModel? SelectedSource { get; set; }

    /// <summary>True on the link tab: a box for a pasted folder link instead of a list.</summary>
    public bool IsLinkMode => SelectedSource?.AcceptsLink == true;

    /// <summary>Warns when the current folder source uses the retiring Microsoft shared-items listing.</summary>
    public string? SharedItemsWarning => GraphSharedItemsWarning.IsSharedSource(Request.Draft.Definition.StorageKey, SelectedSource?.Key)
        ? _services.Localizer[UiStringKeys.DriveForm.SharedItemsWarning]
        : null;

    /// <summary>The breadcrumb, top level first.</summary>
    public ObservableCollection<FolderCrumbViewModel> Crumbs { get; } = [];

    /// <summary>The folders of the current level.</summary>
    public ObservableCollection<FolderEntryViewModel> Folders { get; } = [];

    /// <summary>The highlighted folder of the list.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenFolderCommand))]
    public partial FolderEntryViewModel? SelectedEntry { get; set; }

    /// <summary>The folder that OK accepts: the highlighted one, else the folder shown, else what the field had.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedText), nameof(WebAddress))]
    [NotifyCanExecuteChangedFor(nameof(AcceptCommand), nameof(OpenWebCommand))]
    public partial RemoteFolderLink? Selected { get; private set; }

    /// <summary>"Selected: name".</summary>
    public string? SelectedText => Selected is { } folder
        ? _services.Localizer.Format(UiStringKeys.FolderPicker.Selected, folder.Name.Length > 0 ? folder.Name : folder.Id)
        : null;

    /// <summary>The chosen folder's web address, when known.</summary>
    public string? WebAddress => Selected?.WebUrl;

    /// <summary>The link typed or pasted on the link tab.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ResolveLinkCommand))]
    public partial string LinkText { get; set; } = string.Empty;

    /// <summary>True while a level loads or a link resolves.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ReloadCommand), nameof(LoadMoreCommand), nameof(ResolveLinkCommand), nameof(UpCommand), nameof(OpenFolderCommand))]
    public partial bool IsLoading { get; private set; }

    /// <summary>True when the level has more folders to load.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoadMoreCommand))]
    public partial bool HasMore { get; private set; }

    /// <summary>A note under the list: loading, empty, the failure, or the count.</summary>
    [ObservableProperty]
    public partial string? StatusText { get; private set; }

    /// <summary>True when <see cref="StatusText"/> reports a failure.</summary>
    [ObservableProperty]
    public partial bool IsStatusError { get; private set; }

    /// <summary>True when the storage wants a sign-in before it lists folders.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SignInCommand))]
    public partial bool NeedsSignIn { get; private set; }

    /// <inheritdoc />
    public override System.Windows.Input.ICommand? PrimaryCommand => AcceptCommand;

    /// <summary>The key of the tab shown; <see langword="null"/> for a field without named sources.</summary>
    private string? SourceKeyOrNull => SelectedSource is { Key.Length: > 0 } source ? source.Key : null;

    /// <summary>The folder shown (the last breadcrumb step); <see langword="null"/> for the top level.</summary>
    public RemoteFolderLink? CurrentFolder => _path.Count == 0 ? null : _path[^1];

    /// <inheritdoc />
    protected override void Opened()
    {
        if (Folders.Count == 0 && !IsLinkMode)
        {
            _ = LoadAsync(append: false);
        }
    }

    /// <inheritdoc />
    protected override void Closed()
    {
        _load?.Cancel();
        _completion.TrySetResult(null);
    }

    partial void OnSelectedSourceChanged(FolderSourceViewModel? value)
    {
        foreach (FolderSourceViewModel source in Sources)
        {
            source.IsSelected = ReferenceEquals(source, value);
        }

        _path.Clear();
        ResetCrumbs();
        Folders.Clear();
        SelectedEntry = null;
        HasMore = false;
        StatusText = null;
        IsStatusError = false;
        if (IsOpen && value is { AcceptsLink: false })
        {
            _ = LoadAsync(append: false);
        }
    }

    partial void OnSelectedEntryChanged(FolderEntryViewModel? value)
    {
        Selected = value is { CanSelect: true } ? value.Entry.Link : CurrentFolder ?? Selected;
    }

    /// <summary>Loads the level again.</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanReload))]
    private Task ReloadAsync() => LoadAsync(append: false);

    private bool CanReload() => !IsLoading && !IsLinkMode;

    /// <summary>Loads the next page of the level.</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanLoadMore))]
    private Task LoadMoreAsync() => LoadAsync(append: true);

    private bool CanLoadMore() => !IsLoading && HasMore;

    /// <summary>Enters a folder (double-click or Enter on a row).</summary>
    /// <param name="entry">The folder; <see langword="null"/> for the highlighted one.</param>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanOpenFolder))]
    private Task OpenFolderAsync(FolderEntryViewModel? entry)
    {
        entry ??= SelectedEntry;
        if (entry is not { CanEnter: true })
        {
            return Task.CompletedTask;
        }

        _path.Add(entry.Entry.Link);
        Crumbs.Add(new FolderCrumbViewModel(entry.Entry.Link, entry.Name, Crumbs.Count));
        if (entry.CanSelect)
        {
            Selected = entry.Entry.Link;
        }

        return LoadAsync(append: false);
    }

    private bool CanOpenFolder(FolderEntryViewModel? entry) => !IsLoading && (entry ?? SelectedEntry) is { CanEnter: true };

    /// <summary>Goes up one level (Backspace).</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanGoUp))]
    private Task UpAsync() => GoToCrumbAsync(Crumbs.Count >= 2 ? Crumbs[^2] : null);

    private bool CanGoUp() => !IsLoading && _path.Count > 0;

    /// <summary>Goes to a step of the breadcrumb.</summary>
    /// <param name="crumb">The step.</param>
    /// <returns>A task.</returns>
    [RelayCommand]
    private Task GoToCrumbAsync(FolderCrumbViewModel? crumb)
    {
        if (crumb is null || crumb.Index >= Crumbs.Count - 1)
        {
            return Task.CompletedTask;
        }

        while (Crumbs.Count > crumb.Index + 1)
        {
            Crumbs.RemoveAt(Crumbs.Count - 1);
            _path.RemoveAt(_path.Count - 1);
        }

        UpCommand.NotifyCanExecuteChanged();
        Selected = CurrentFolder ?? Selected;
        return LoadAsync(append: false);
    }

    /// <summary>Resolves the pasted folder link.</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanResolveLink))]
    private async Task ResolveLinkAsync()
    {
        if (_services.Session.Engine is not { } engine)
        {
            return;
        }

        using CancellationTokenSource load = BeginLoad();
        try
        {
            StatusText = _services.Localizer[UiStringKeys.Common.Loading];
            EngineResult<RemoteFolderLink> result = await engine.Drives.ResolveFolderLinkAsync(_draft, Request.FieldKey, LinkText.Trim(), load.Token).ConfigureAwait(true);
            if (result.Succeeded && result.Value is { } link)
            {
                Selected = link with { Source = link.Source ?? SourceKeyOrNull };
                StatusText = null;
                IsStatusError = false;
            }
            else
            {
                StatusText = result.Error is { StorageKind: StorageErrorKind.InvalidConfiguration } invalid && !DriveCommandRunner.IsRegistrationRequired(invalid)
                    ? _services.Localizer[UiStringKeys.FolderPicker.LinkInvalid]
                    : _services.Localizer.Format(UiStringKeys.FolderPicker.Failed, _services.Localizer.GetText(result.Error!));
                IsStatusError = true;
                NeedsSignIn = result.Error?.RequiresSignIn == true;
            }
        }
        catch (EngineException exception)
        {
            _services.Session.ReportUnreachable(exception);
        }
        catch (OperationCanceledException)
        {
            // Closed or superseded.
        }
        finally
        {
            EndLoad(load);
        }
    }

    private bool CanResolveLink() => !IsLoading && LinkText.Trim().Length > 0;

    /// <summary>Signs in to the storage and loads the level again.</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanSignIn))]
    private async Task SignInAsync()
    {
        if (_services.Session.Engine is not { } engine)
        {
            return;
        }

        using CancellationTokenSource load = BeginLoad();
        try
        {
            StatusText = _services.Localizer[UiStringKeys.FolderPicker.SigninText];
            DriveAuthorizationResult result = await engine.Drives.AuthorizeAsync(_draft, load.Token).ConfigureAwait(true);
            if (!result.Succeeded)
            {
                StatusText = result.Error is { IsSilent: false } error ? _services.Localizer.GetText(error) : null;
                IsStatusError = StatusText is not null;
                return;
            }

            if (result.Definition is { } definition)
            {
                _draft = _draft with { Definition = definition };
            }

            NeedsSignIn = false;
        }
        catch (EngineException exception)
        {
            _services.Session.ReportUnreachable(exception);
            return;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            EndLoad(load);
        }

        await LoadAsync(append: false).ConfigureAwait(true);
    }

    private bool CanSignIn() => NeedsSignIn && !IsLoading;

    /// <summary>Opens the chosen folder's web address in the browser.</summary>
    [RelayCommand(CanExecute = nameof(CanOpenWeb))]
    private void OpenWeb()
    {
        if (WebAddress is { } address && Uri.TryCreate(address, UriKind.Absolute, out Uri? uri))
        {
            _services.Shell.OpenAddress(uri);
        }
    }

    private bool CanOpenWeb() => WebAddress is not null;

    /// <summary>OK: accepts the chosen folder and returns to the form.</summary>
    [RelayCommand(CanExecute = nameof(CanAccept))]
    private void Accept()
    {
        if (Selected is { } folder)
        {
            _completion.TrySetResult(folder.Source is null && SourceKeyOrNull is { } key ? folder with { Source = key } : folder);
        }
    }

    private bool CanAccept() => Selected is not null;

    /// <summary>Cancel: returns to the form without a folder.</summary>
    [RelayCommand]
    private void Cancel() => _completion.TrySetResult(null);

    private async Task LoadAsync(bool append)
    {
        if (_services.Session.Engine is not { } engine || IsLinkMode)
        {
            return;
        }

        using CancellationTokenSource load = BeginLoad();
        try
        {
            if (!append)
            {
                Folders.Clear();
                _continuation = null;
                SelectedEntry = null;
            }

            StatusText = _services.Localizer[UiStringKeys.FolderPicker.Loading];
            IsStatusError = false;
            var request = new RemoteFolderRequest
            {
                FieldKey = Request.FieldKey,
                Source = SelectedSource?.Key ?? string.Empty,
                Folder = CurrentFolder,
                ContinuationToken = append ? _continuation : null,
            };
            EngineResult<RemoteFolderPage> result = await engine.Drives.BrowseFoldersAsync(_draft, request, load.Token).ConfigureAwait(true);
            if (!result.Succeeded)
            {
                EngineError error = result.Error!;
                NeedsSignIn = error.RequiresSignIn;
                StatusText = NeedsSignIn
                    ? _services.Localizer[UiStringKeys.FolderPicker.SigninText]
                    : _services.Localizer.Format(UiStringKeys.FolderPicker.Failed, _services.Localizer.GetText(error));
                IsStatusError = !NeedsSignIn;
                HasMore = false;
                return;
            }

            NeedsSignIn = false;
            foreach (RemoteFolderEntry entry in result.Value!.Folders)
            {
                Folders.Add(new FolderEntryViewModel(entry, _services.Localizer));
            }

            _continuation = result.Value.ContinuationToken;
            HasMore = _continuation is not null;
            StatusText = Folders.Count == 0
                ? _services.Localizer[UiStringKeys.FolderPicker.Empty]
                : _services.Localizer.Format(UiStringKeys.FolderPicker.Count, Folders.Count);
        }
        catch (EngineException exception)
        {
            _services.Session.ReportUnreachable(exception);
        }
        catch (OperationCanceledException)
        {
            // Closed, or superseded by another load.
        }
        finally
        {
            EndLoad(load);
            UpCommand.NotifyCanExecuteChanged();
        }
    }

    private CancellationTokenSource BeginLoad()
    {
        _load?.Cancel();
        var load = new CancellationTokenSource();
        _load = load;
        IsLoading = true;
        return load;
    }

    private void EndLoad(CancellationTokenSource load)
    {
        if (ReferenceEquals(_load, load))
        {
            _load = null;
            IsLoading = false;
        }
        else
        {
            _logger.LogDebug("A superseded folder load ended.");
        }
    }

    private void ResetCrumbs()
    {
        while (Crumbs.Count > 1)
        {
            Crumbs.RemoveAt(Crumbs.Count - 1);
        }
    }
}
