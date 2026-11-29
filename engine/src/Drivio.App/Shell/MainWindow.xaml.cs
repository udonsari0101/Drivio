using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using MahApps.Metro.Controls;
using Drivio.App.Shell.Navigation;

namespace Drivio.App.Shell;

/// <summary>
/// The main window (docs/UI.md): a resizable Metro window (default 1040 x 680, minimum 640 x 480, with minimise
/// and maximise) with the tab strip, the content area and the status bar. Pages open in place of the Drives
/// content and the engine and lock states replace both. Closing hides it to the notification area; only an exit
/// closes it.
/// </summary>
internal partial class MainWindow : MetroWindow
{
    /// <summary>The automation id of the drive list's search box (Ctrl+F).</summary>
    public const string DriveSearchAutomationId = "Drive_Search";

    /// <summary>The product mark for the title bar.</summary>
    public static readonly ImageSource MarkImage = ProductMark.Image;

    private bool _allowClose;

    /// <summary>Creates the window.</summary>
    public MainWindow()
    {
        InitializeComponent();
        Width = ShellLayout.DefaultWidth;
        Height = ShellLayout.DefaultHeight;
        MinWidth = ShellLayout.MinWidth;
        MinHeight = ShellLayout.MinHeight;
        TitleBarHeight = (int)ShellLayout.TitleBarHeight;
        Icon = AppIcon.WindowIcon;
        PreviewKeyDown += OnPreviewKeyDown;
        KeyDown += OnKeyDown;
        SizeChanged += (_, _) => UpdateCompact();
        DataContextChanged += (_, _) => UpdateCompact();
        foreach (PageHost host in PageHosts)
        {
            host.PageClosed += OnPageClosed;
        }
    }

    /// <summary>
    /// Puts the keyboard focus back on the Drives content once the last page closed (Esc, Cancel, the Drives tab or
    /// crumb): the selected row of the drive table, the table, or the empty state's Add drive link. The focus stays
    /// where it is when it is already on something visible outside the pages (another page opened, a tab was used).
    /// </summary>
    /// <returns><see langword="true"/> when the focus is on the Drives content afterwards.</returns>
    internal bool RestoreDrivesFocus()
    {
        if (PageHosts.Any(host => host.Content is not null) || !ContentRoot.IsVisible)
        {
            return false;
        }

        if (Keyboard.FocusedElement is UIElement { IsVisible: true } focused && IsAncestorOf(focused) && !PageLayer.IsAncestorOf(focused))
        {
            return false;
        }

        if (FindVisible<ListView>(DriveListHost, "Drive_List") is { } table)
        {
            return PageFocus.Focus(table);
        }

        if (EmptyAddButton.IsVisible)
        {
            return Keyboard.Focus(EmptyAddButton) == EmptyAddButton;
        }

        return AddButton.IsVisible && Keyboard.Focus(AddButton) == AddButton;
    }

    private void OnPageClosed(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(() => RestoreDrivesFocus(), System.Windows.Threading.DispatcherPriority.Input);

    private static T? FindVisible<T>(DependencyObject root, string automationId)
        where T : FrameworkElement
    {
        if (root is UIElement { IsVisible: false })
        {
            return null;
        }

        if (root is T match && AutomationProperties.GetAutomationId(match) == automationId)
        {
            return match;
        }

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int index = 0; index < count; index++)
        {
            if (FindVisible<T>(VisualTreeHelper.GetChild(root, index), automationId) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>The view model.</summary>
    public MainWindowViewModel? ViewModel => DataContext as MainWindowViewModel;

    /// <summary>Every page host, in the order of the page kinds.</summary>
    internal IReadOnlyList<PageHost> PageHosts => [DriveFormPageHost, FolderPickerPageHost, SettingsPageHost, ToolsPageHost, MonitorPageHost];

    /// <summary>The host that shows the pages of a kind.</summary>
    /// <param name="kind">The page kind.</param>
    /// <returns>Its host.</returns>
    internal PageHost GetPageHost(FlyoutKind kind) => kind switch
    {
        FlyoutKind.AddDrive or FlyoutKind.EditDrive => DriveFormPageHost,
        FlyoutKind.FolderPicker => FolderPickerPageHost,
        FlyoutKind.Settings => SettingsPageHost,
        FlyoutKind.Tools => ToolsPageHost,
        _ => MonitorPageHost,
    };

    /// <summary>Lets the next close really close the window (exit).</summary>
    public void AllowClose() => _allowClose = true;

    /// <inheritdoc />
    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose)
        {
            // The close button of the title bar and Alt+F4 hide the window; the drives stay connected.
            e.Cancel = true;
            Hide();
            return;
        }

        base.OnClosing(e);
    }

    /// <summary>Finds the visible drive search box (created by the drive list) and moves the keyboard focus into it.</summary>
    /// <returns><see langword="true"/> when the box was found and focused.</returns>
    internal bool FocusDriveSearch()
    {
        if (FindVisibleTextBox(ContentRoot, DriveSearchAutomationId) is not { } box)
        {
            return false;
        }

        box.Focus();
        Keyboard.Focus(box);
        box.SelectAll();
        return true;
    }

    /// <summary>Clears a search box that has text (Escape in a search box).</summary>
    /// <param name="focused">The element with the keyboard focus.</param>
    /// <returns><see langword="true"/> when it was a search box with text, now empty.</returns>
    internal static bool TryClearSearch(object? focused)
    {
        if (focused is not TextBox { Text.Length: > 0 } search || !IsSearchBox(search))
        {
            return false;
        }

        search.SetCurrentValue(TextBox.TextProperty, string.Empty);
        search.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        return true;
    }

    private void UpdateCompact()
    {
        if (ViewModel is { } viewModel)
        {
            double width = ActualWidth > 0 ? ActualWidth : Width;
            viewModel.IsCompact = !double.IsNaN(width) && width < ShellLayout.CompactWidth;
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Handle the drive-letter field before its template can consume Enter. An open list still owns the key
        // so it can commit the highlighted letter. Other controls keep their normal bubbling Enter behavior.
        bool handleInPreview = e.Key != Key.Enter
            || FindVisible<ComboBox>(DriveFormPageHost, "DriveForm_Letter") is
                { IsEnabled: true, IsKeyboardFocusWithin: true, IsDropDownOpen: false };
        if (handleInPreview && HandleShellKey(e.Key == Key.System ? e.SystemKey : e.Key, Keyboard.Modifiers, Keyboard.FocusedElement))
        {
            e.Handled = true;
        }
    }

    /// <summary>
    /// Runs the window's shortcut for a key (docs/UI.md "Keyboard map"): Ctrl+F moves into the drive search while the
    /// Drives screen is in front; Escape clears a focused search box that has text, otherwise closes the open page
    /// (and with nothing open, leaves the key to the screen, for example the compact details); the other shortcuts
    /// go to the view model. An open in-window dialog keeps every key for itself.
    /// </summary>
    /// <param name="key">The key (the real key of a system key).</param>
    /// <param name="modifiers">The modifier keys held.</param>
    /// <param name="focused">The element with the keyboard focus.</param>
    /// <returns><see langword="true"/> when the window used the key.</returns>
    internal bool HandleShellKey(Key key, ModifierKeys modifiers, object? focused)
    {
        if (ViewModel is not { } viewModel)
        {
            return false;
        }

        ShellKeyCommand command = ShellKeyMap.Map(key, modifiers);
        if (command == ShellKeyCommand.None || IsAnyDialogOpen)
        {
            // An in-window dialog answers its own keys; the shell's shortcuts wait until it is closed.
            return false;
        }

        if (command == ShellKeyCommand.CloseFlyout)
        {
            if (focused is ComboBox { IsDropDownOpen: true })
            {
                // Escape closes the open list first.
                return false;
            }

            if (TryClearSearch(focused))
            {
                // Escape clears the focused search before it closes anything.
                return true;
            }
        }

        if (command == ShellKeyCommand.FocusSearch)
        {
            // Ctrl+F searches the drives while the Drives page is in front; pages keep the key for themselves.
            return !viewModel.IsFlyoutOpen && FocusDriveSearch();
        }

        return viewModel.HandleKey(command);
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        // Enter arrives here only when the focused control did not use it (a button presses itself, a
        // multi-line box breaks the line): then it runs the visible page's primary button.
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None && ViewModel is { } viewModel
            && !IsAnyDialogOpen
            && Keyboard.FocusedElement is not ButtonBase
            && viewModel.HandleKey(ShellKeyCommand.Primary))
        {
            e.Handled = true;
        }
    }

    private static bool IsSearchBox(TextBox box) =>
        SearchBoxAssist.GetIsSearchBox(box)
        || AutomationProperties.GetAutomationId(box).EndsWith("_Search", StringComparison.Ordinal);

    private static TextBox? FindVisibleTextBox(DependencyObject root, string automationId)
    {
        if (root is UIElement { IsVisible: false })
        {
            return null;
        }

        if (root is TextBox box && AutomationProperties.GetAutomationId(box) == automationId && box.IsEnabled)
        {
            return box;
        }

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int index = 0; index < count; index++)
        {
            if (FindVisibleTextBox(VisualTreeHelper.GetChild(root, index), automationId) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
