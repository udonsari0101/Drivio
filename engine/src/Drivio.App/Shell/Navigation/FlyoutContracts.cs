using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using Drivio.Core.Engine;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Settings;

namespace Drivio.App.Shell.Navigation;

/// <summary>The panels that slide in from the right edge of the main window. At most one is visible at a time.</summary>
public enum FlyoutKind
{
    /// <summary>The add-drive form (with the storage gallery).</summary>
    AddDrive = 0,

    /// <summary>The properties of a stored drive.</summary>
    EditDrive = 1,

    /// <summary>The cloud folder picker of a remote-folder field; opened from the add or edit form and returns to it.</summary>
    FolderPicker = 2,

    /// <summary>The settings page (light surface).</summary>
    Settings = 3,

    /// <summary>The tools panel: export, import, process monitor, pending uploads, lock, about. Replaces an account panel.</summary>
    Tools = 4,

    /// <summary>The process monitor with transfers and pending uploads.</summary>
    Monitor = 5,
}

/// <summary>The part of the process monitor to show first.</summary>
public enum MonitorView
{
    /// <summary>The live file activity.</summary>
    Activity = 0,

    /// <summary>The transfers in progress.</summary>
    Transfers = 1,

    /// <summary>The pending uploads with retry, discard and save-a-copy.</summary>
    PendingUploads = 2,

    /// <summary>The engine's recent notices (time, severity, drive, text).</summary>
    Notices = 3,
}

/// <summary>What the cloud folder picker is asked to browse.</summary>
public sealed record FolderPickerRequest
{
    /// <summary>The drive as it stands in the form; the picker browses with its values and secrets.</summary>
    public required DriveDraft Draft { get; init; }

    /// <summary>The key of the remote-folder field the choice is for.</summary>
    public required string FieldKey { get; init; }

    /// <summary>The source tabs of the field; empty for a single unnamed source.</summary>
    public IReadOnlyList<RemoteFolderSource> Sources { get; init; } = [];

    /// <summary>The folder chosen so far; <see langword="null"/> for none.</summary>
    public RemoteFolderLink? Current { get; init; }
}

/// <summary>One request to open a flyout: the kind and what it is opened for.</summary>
/// <param name="Kind">The flyout.</param>
public sealed record FlyoutRequest(FlyoutKind Kind)
{
    /// <summary>The drive, for <see cref="FlyoutKind.EditDrive"/>.</summary>
    public Guid? DriveId { get; init; }

    /// <summary>The storage kind to preselect, for <see cref="FlyoutKind.AddDrive"/>; <see langword="null"/> for none.</summary>
    public string? StorageKey { get; init; }

    /// <summary>What to browse, for <see cref="FlyoutKind.FolderPicker"/>.</summary>
    public FolderPickerRequest? FolderPicker { get; init; }

    /// <summary>The settings sections to bring into view, for <see cref="FlyoutKind.Settings"/>; <see cref="SettingsSections.None"/> for the top.</summary>
    public SettingsSections SettingsSection { get; init; }

    /// <summary>The part to show first, for <see cref="FlyoutKind.Monitor"/>.</summary>
    public MonitorView MonitorView { get; init; }

    /// <summary>The operation of the application lock that opening this flyout belongs to.</summary>
    /// <returns>The guarded operation; while the application is locked a flyout whose operation is refused cannot open.</returns>
    public GuardedOperation GetGuardedOperation() => Kind switch
    {
        FlyoutKind.AddDrive => GuardedOperation.AddDrive,
        FlyoutKind.EditDrive or FlyoutKind.FolderPicker => GuardedOperation.EditDrive,
        FlyoutKind.Settings => GuardedOperation.ViewSettings,
        FlyoutKind.Monitor => GuardedOperation.ViewProcessMonitor,
        _ => GuardedOperation.ChangeSettings,
    };
}

/// <summary>
/// The view model of a flyout. The shell shows it through a data template that the package owning the
/// flyout registers; the shell supplies the frame (back button, title, width, light or dark surface).
/// </summary>
/// <remarks>View-model first: a page is created, tested and closed without a window.</remarks>
public interface IFlyoutPage
{
    /// <summary>Which flyout this page is.</summary>
    FlyoutKind Kind { get; }

    /// <summary>The string key of the title shown next to the back button.</summary>
    string TitleKey { get; }

    /// <summary>A title text that replaces <see cref="TitleKey"/> (the edit form shows the storage's name); <see langword="null"/> to use the key.</summary>
    string? TitleText { get; }

    /// <summary>The command of the page's primary button, run by the Enter key; <see langword="null"/> for none.</summary>
    ICommand? PrimaryCommand { get; }

    /// <summary>
    /// Opens the help of the page; <see langword="null"/> when there is none. The flyout frame draws a Help button
    /// at the top right only while this is set (UIS-033, UIS-050).
    /// </summary>
    ICommand? HelpCommand => null;

    /// <summary>Asks whether the page may close now (a form with unsaved changes asks the user). Called on the user-interface thread.</summary>
    /// <param name="cancellationToken">Cancels the question.</param>
    /// <returns><see langword="true"/> when the page may close.</returns>
    ValueTask<bool> CanCloseAsync(CancellationToken cancellationToken);

    /// <summary>Called on the user-interface thread when the page became the visible flyout.</summary>
    void OnOpened();

    /// <summary>Called on the user-interface thread when the page was closed for good. The page releases subscriptions here.</summary>
    void OnClosed();
}

/// <summary>
/// A page whose frame shows one secondary line under the breadcrumb (the wizard: what the current step asks for).
/// The frame binds <see cref="HeaderHint"/> by name; a page without it shows no line.
/// </summary>
public interface IPageHeader
{
    /// <summary>The line under the title; <see langword="null"/> or empty for none. Raise PropertyChanged when it changes.</summary>
    string? HeaderHint { get; }
}

/// <summary>A folder picker page: completes with the folder the user accepted, or with <see langword="null"/>.</summary>
public interface IFolderPickerPage : IFlyoutPage
{
    /// <summary>Completes when the user accepted a folder (its link) or cancelled (<see langword="null"/>).</summary>
    Task<RemoteFolderLink?> Completion { get; }
}

/// <summary>Creates the page of one or more flyout kinds. Each screen package registers providers for its flyouts.</summary>
public interface IFlyoutPageProvider
{
    /// <summary>Tells whether this provider creates pages of a kind.</summary>
    /// <param name="kind">The kind.</param>
    /// <returns><see langword="true"/> when <see cref="Create"/> serves the kind.</returns>
    bool Supports(FlyoutKind kind);

    /// <summary>Creates a page.</summary>
    /// <param name="request">What to open.</param>
    /// <returns>The page, not opened yet.</returns>
    IFlyoutPage Create(FlyoutRequest request);
}

/// <summary>A convenient base for flyout pages.</summary>
public abstract partial class FlyoutPageBase : ObservableObject, IFlyoutPage
{
    /// <summary>Creates the page.</summary>
    /// <param name="kind">Which flyout it is.</param>
    /// <param name="titleKey">The string key of its title.</param>
    protected FlyoutPageBase(FlyoutKind kind, string titleKey)
    {
        ArgumentNullException.ThrowIfNull(titleKey);
        Kind = kind;
        TitleKey = titleKey;
    }

    /// <inheritdoc />
    public FlyoutKind Kind { get; }

    /// <inheritdoc />
    public string TitleKey { get; }

    /// <inheritdoc />
    [ObservableProperty]
    public partial string? TitleText { get; protected set; }

    /// <inheritdoc />
    public virtual ICommand? PrimaryCommand => null;

    /// <inheritdoc />
    /// <remarks>Set by the navigation when the help of this build has a page for the flyout's topic.</remarks>
    [ObservableProperty]
    public partial ICommand? HelpCommand { get; internal set; }

    /// <summary>True between <see cref="OnOpened"/> and <see cref="OnClosed"/>.</summary>
    public bool IsOpen { get; private set; }

    /// <inheritdoc />
    public virtual ValueTask<bool> CanCloseAsync(CancellationToken cancellationToken) => ValueTask.FromResult(true);

    /// <inheritdoc />
    public void OnOpened()
    {
        IsOpen = true;
        Opened();
    }

    /// <inheritdoc />
    public void OnClosed()
    {
        IsOpen = false;
        Closed();
    }

    /// <summary>Override to start work when the page becomes visible.</summary>
    protected virtual void Opened()
    {
    }

    /// <summary>Override to release subscriptions when the page closed.</summary>
    protected virtual void Closed()
    {
    }
}
