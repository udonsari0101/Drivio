using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Drivio.App.Drives;
using Drivio.App.Shell.Help;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Settings;

namespace Drivio.App.Shell.Navigation;

/// <summary>
/// Opens and closes the flyouts of the main window. The one seam through which screens navigate; every
/// member runs on the user-interface thread.
/// </summary>
/// <remarks>
/// <para><b>Exclusivity.</b> Exactly one flyout is visible at a time. Opening a flyout first closes the visible
/// one, which may refuse (a form with unsaved changes whose user chose to stay); the open then does not
/// happen and the method returns <see langword="false"/>.</para>
/// <para><b>Folder picker.</b> The picker is opened by the add or edit form and returns to it: the form stays
/// alive underneath while the picker is visible, and becomes visible again with its state when the picker
/// closes.</para>
/// <para><b>Lock.</b> While the application is locked, flyouts whose operation the lock refuses
/// (<see cref="FlyoutRequest.GetGuardedOperation"/>) do not open; locking closes every flyout without asking.</para>
/// </remarks>
public interface INavigationService
{
    /// <summary>The visible flyout page; <see langword="null"/> when none is open.</summary>
    IFlyoutPage? Current { get; }

    /// <summary>The kind of the visible flyout; <see langword="null"/> when none is open.</summary>
    FlyoutKind? CurrentKind { get; }

    /// <summary>True while a flyout is visible.</summary>
    bool IsFlyoutOpen { get; }

    /// <summary>Raised after <see cref="Current"/> changed.</summary>
    event EventHandler? CurrentChanged;

    /// <summary>Opens the add-drive form.</summary>
    /// <param name="storageKey">The storage kind to preselect; <see langword="null"/> for none.</param>
    /// <returns><see langword="true"/> when the form is visible.</returns>
    Task<bool> OpenAddDriveAsync(string? storageKey = null);

    /// <summary>Opens the properties of a drive.</summary>
    /// <param name="driveId">The drive.</param>
    /// <returns><see langword="true"/> when the form is visible.</returns>
    Task<bool> OpenEditDriveAsync(Guid driveId);

    /// <summary>Opens the settings.</summary>
    /// <param name="section">The sections to bring into view; <see cref="SettingsSections.None"/> for the top.</param>
    /// <returns><see langword="true"/> when the settings are visible.</returns>
    Task<bool> OpenSettingsAsync(SettingsSections section = SettingsSections.None);

    /// <summary>Opens the tools panel.</summary>
    /// <returns><see langword="true"/> when the panel is visible.</returns>
    Task<bool> OpenToolsAsync();

    /// <summary>Opens the process monitor.</summary>
    /// <param name="view">The part to show first.</param>
    /// <returns><see langword="true"/> when the monitor is visible.</returns>
    Task<bool> OpenMonitorAsync(MonitorView view = MonitorView.Activity);

    /// <summary>Opens the cloud folder picker over the add or edit form and waits for the user's choice.</summary>
    /// <param name="request">What to browse.</param>
    /// <param name="cancellationToken">Closes the picker.</param>
    /// <returns>The folder the user accepted; <see langword="null"/> when the user cancelled or the picker could not open.</returns>
    Task<RemoteFolderLink?> OpenFolderPickerAsync(FolderPickerRequest request, CancellationToken cancellationToken = default);

    /// <summary>Closes the visible flyout (the back button, Escape). A picker returns to its form.</summary>
    /// <returns><see langword="true"/> when no flyout is visible any more, or the form under a picker is visible again.</returns>
    Task<bool> CloseAsync();

    /// <summary>Closes every flyout without asking (the application locks, the window hides for good).</summary>
    void CloseAll();
}

/// <summary>The navigation of the main window, view-model first.</summary>
internal sealed partial class NavigationService : ObservableObject, INavigationService
{
    private readonly IReadOnlyList<IFlyoutPageProvider> _providers;
    private readonly Func<GuardedOperation, bool> _isAllowed;
    private readonly ILogger _logger;
    private readonly IHelpService _help;
    private readonly Stack<IFlyoutPage> _suspended = new();
    private IFolderPickerPage? _picker;
    private TaskCompletionSource<RemoteFolderLink?>? _pickerResult;
    private bool _busy;

    /// <summary>Creates the service.</summary>
    /// <param name="providers">The page providers of the screen packages.</param>
    /// <param name="isAllowed">Tells whether the lock allows an operation right now.</param>
    /// <param name="logger">Logging.</param>
    public NavigationService(IEnumerable<IFlyoutPageProvider> providers, Func<GuardedOperation, bool> isAllowed, ILogger logger, IHelpService? help = null)
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(isAllowed);
        ArgumentNullException.ThrowIfNull(logger);
        _providers = [.. providers];
        _isAllowed = isAllowed;
        _logger = logger;
        _help = help ?? NoHelpService.Instance;
    }

    /// <summary>The help of this build (the tab strip's Help button opens the visible page's topic with it).</summary>
    internal IHelpService Help => _help;

    /// <inheritdoc />
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentKind), nameof(IsFlyoutOpen))]
    public partial IFlyoutPage? Current { get; private set; }

    /// <inheritdoc />
    public FlyoutKind? CurrentKind => Current?.Kind;

    /// <inheritdoc />
    public bool IsFlyoutOpen => Current is not null;

    /// <inheritdoc />
    public event EventHandler? CurrentChanged;

    /// <inheritdoc />
    public Task<bool> OpenAddDriveAsync(string? storageKey = null) =>
        OpenAsync(new FlyoutRequest(FlyoutKind.AddDrive) { StorageKey = storageKey });

    /// <inheritdoc />
    public Task<bool> OpenEditDriveAsync(Guid driveId) =>
        OpenAsync(new FlyoutRequest(FlyoutKind.EditDrive) { DriveId = driveId });

    /// <inheritdoc />
    public Task<bool> OpenSettingsAsync(SettingsSections section = SettingsSections.None) =>
        OpenAsync(new FlyoutRequest(FlyoutKind.Settings) { SettingsSection = section });

    /// <inheritdoc />
    public Task<bool> OpenToolsAsync() => OpenAsync(new FlyoutRequest(FlyoutKind.Tools));

    /// <inheritdoc />
    public Task<bool> OpenMonitorAsync(MonitorView view = MonitorView.Activity) =>
        OpenAsync(new FlyoutRequest(FlyoutKind.Monitor) { MonitorView = view });

    /// <summary>Opens a flyout for a request.</summary>
    /// <param name="request">What to open.</param>
    /// <returns><see langword="true"/> when the flyout is visible.</returns>
    public async Task<bool> OpenAsync(FlyoutRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Kind == FlyoutKind.FolderPicker)
        {
            throw new ArgumentException("The folder picker opens through OpenFolderPickerAsync.", nameof(request));
        }

        if (_busy)
        {
            return false;
        }

        if (!_isAllowed(request.GetGuardedOperation()))
        {
            _logger.LogInformation("The flyout {Kind} does not open: the application is locked.", request.Kind);
            return false;
        }

        IFlyoutPageProvider? provider = FindProvider(request.Kind);
        if (provider is null)
        {
            _logger.LogWarning("No screen provides the flyout {Kind}.", request.Kind);
            return false;
        }

        _busy = true;
        try
        {
            if (Current is not null && !await CloseAllLayersAsync().ConfigureAwait(true))
            {
                return false;
            }

            IFlyoutPage page = provider.Create(request);
            Show(page);
            return true;
        }
        finally
        {
            _busy = false;
        }
    }

    /// <inheritdoc />
    public async Task<RemoteFolderLink?> OpenFolderPickerAsync(FolderPickerRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Current is not { Kind: FlyoutKind.AddDrive or FlyoutKind.EditDrive } form || _picker is not null)
        {
            _logger.LogWarning("The folder picker opens only over the add or edit form.");
            return null;
        }

        IFlyoutPageProvider? provider = FindProvider(FlyoutKind.FolderPicker);
        if (provider is null || provider.Create(new FlyoutRequest(FlyoutKind.FolderPicker) { FolderPicker = request }) is not IFolderPickerPage picker)
        {
            _logger.LogWarning("No screen provides the folder picker.");
            return null;
        }

        var result = new TaskCompletionSource<RemoteFolderLink?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pickerResult = result;
        _picker = picker;
        _suspended.Push(form);
        Show(picker);

        TaskScheduler scheduler = SynchronizationContext.Current is null
            ? TaskScheduler.Current
            : TaskScheduler.FromCurrentSynchronizationContext();
        _ = picker.Completion.ContinueWith(
            completed => ClosePicker(picker, completed.IsCompletedSuccessfully ? completed.Result : null),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            scheduler);

        await using (cancellationToken.Register(() => ClosePicker(picker, null), useSynchronizationContext: true))
        {
            return await result.Task.ConfigureAwait(true);
        }
    }

    /// <inheritdoc />
    public async Task<bool> CloseAsync()
    {
        if (Current is null)
        {
            return true;
        }

        if (_picker is { } picker && ReferenceEquals(Current, picker))
        {
            ClosePicker(picker, null);
            return true;
        }

        if (_busy)
        {
            return false;
        }

        _busy = true;
        try
        {
            return await CloseAllLayersAsync().ConfigureAwait(true);
        }
        finally
        {
            _busy = false;
        }
    }

    /// <inheritdoc />
    public void CloseAll()
    {
        if (_picker is { } picker)
        {
            ClosePicker(picker, null);
        }

        IFlyoutPage? current = Current;
        if (current is not null)
        {
            Hide(current);
        }
    }

    private IFlyoutPageProvider? FindProvider(FlyoutKind kind) => _providers.FirstOrDefault(provider => provider.Supports(kind));

    private async Task<bool> CloseAllLayersAsync()
    {
        if (_picker is { } picker)
        {
            ClosePicker(picker, null);
        }

        IFlyoutPage? current = Current;
        if (current is null)
        {
            return true;
        }

        bool mayClose;
        try
        {
            mayClose = await current.CanCloseAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            mayClose = false;
        }

        if (!mayClose || !ReferenceEquals(Current, current))
        {
            return false;
        }

        Hide(current);
        return true;
    }

    private void ClosePicker(IFolderPickerPage picker, RemoteFolderLink? choice)
    {
        TaskCompletionSource<RemoteFolderLink?>? result = _pickerResult;
        if (!ReferenceEquals(_picker, picker))
        {
            return;
        }

        _picker = null;
        _pickerResult = null;
        picker.OnClosed();
        IFlyoutPage? form = _suspended.Count > 0 ? _suspended.Pop() : null;
        Current = form;
        CurrentChanged?.Invoke(this, EventArgs.Empty);
        result?.TrySetResult(choice);
    }

    private void Show(IFlyoutPage page)
    {
        // The frame's Help button appears only when the help of this build has a page for the flyout.
        string topic = HelpTopics.ForFlyout(page.Kind);
        if (page is FlyoutPageBase { HelpCommand: null } withHelp && _help.TryGetTopic(topic, out _))
        {
            withHelp.HelpCommand = page is DriveFormViewModel form
                ? new RelayCommand(() => _help.Open(form.Descriptor is { } descriptor
                    ? HelpTopics.ForStorage(descriptor.Key) : topic))
                : new RelayCommand(() => _help.Open(topic));
        }

        Current = page;
        page.OnOpened();
        CurrentChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Hide(IFlyoutPage page)
    {
        Current = null;
        page.OnClosed();
        while (_suspended.Count > 0)
        {
            _suspended.Pop().OnClosed();
        }

        CurrentChanged?.Invoke(this, EventArgs.Empty);
    }
}
