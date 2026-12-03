using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Drivio.Core.Drives;

namespace Drivio.App.Shell;

/// <summary>
/// The tone of a status mark (docs/UI.md, "Status marks"): the only colours that carry meaning. A tone is always
/// shown with a shape and a word next to it, never by colour alone.
/// </summary>
public enum StatusTone
{
    /// <summary>Nothing to report (not connected): no mark at all; the word stands alone in the secondary colour.</summary>
    None = 0,

    /// <summary>Something is in progress (connecting, signing in, saving, reconnecting): a small ring that turns, in TextSecondary.</summary>
    Busy = 1,

    /// <summary>Connected, running: a filled dot in Success.</summary>
    Success = 2,

    /// <summary>Needs attention (sign-in required, capacity at 80 %): a warning triangle in Warning.</summary>
    Warning = 3,

    /// <summary>Failed, unavailable, invalid: a cross in Danger.</summary>
    Danger = 4,
}

/// <summary>The tone of a drive's state (docs/UI.md, "Status marks"), shared by the drive table, the details and the tray menu.</summary>
public static class StatusTones
{
    /// <summary>The tone of a drive.</summary>
    /// <param name="drive">The drive.</param>
    /// <returns>
    /// Success when connected; Busy while connecting, waiting for sign-in, saving uploads, disconnecting or
    /// reconnecting; Warning when a sign-in is required; Danger for an error or a storage kind this build does not
    /// know; None when not connected.
    /// </returns>
    public static StatusTone ForDrive(DriveSnapshot drive)
    {
        ArgumentNullException.ThrowIfNull(drive);
        return drive.Status.State switch
        {
            DriveState.Connected => StatusTone.Success,
            DriveState.Connecting or DriveState.WaitingForSignIn or DriveState.SavingPendingUploads
                or DriveState.Disconnecting or DriveState.Reconnecting => StatusTone.Busy,
            DriveState.SignInRequired => StatusTone.Warning,
            DriveState.Error => StatusTone.Danger,
            _ => drive.Definition.FindDescriptor() is null ? StatusTone.Danger : StatusTone.None,
        };
    }
}

/// <summary>The sort mark of a table column's header (style <c>Drivio.Table.Header</c>).</summary>
public enum SortGlyph
{
    /// <summary>The table is not sorted by the column: no mark.</summary>
    None = 0,

    /// <summary>Sorted by the column, ascending: a small triangle pointing up.</summary>
    Ascending = 1,

    /// <summary>Sorted by the column, descending: a small triangle pointing down.</summary>
    Descending = 2,
}

/// <summary>
/// Sorting by a table's column headers (style <c>Drivio.Table</c>, docs/UI.md "Drives"): set
/// <c>shell:TableSort.Command</c> on the ListView, <c>shell:TableSort.Key</c> on each sortable GridViewColumn, and
/// <c>shell:TableSort.Direction</c> on the column the table is sorted by. A click on the header of a column with a
/// key runs the command with the key as its parameter (when it can execute); the header draws the direction's
/// mark after its label. The view model decides the order (third click back to manual order, and so on).
/// </summary>
public static class TableSort
{
    /// <summary>The command run with a column's key when its header is clicked (on the ListView).</summary>
    public static readonly DependencyProperty CommandProperty = DependencyProperty.RegisterAttached(
        "Command", typeof(ICommand), typeof(TableSort), new FrameworkPropertyMetadata(null, OnCommandChanged));

    /// <summary>The key of a sortable column (on the GridViewColumn); <see langword="null"/> for a column that does not sort.</summary>
    public static readonly DependencyProperty KeyProperty = DependencyProperty.RegisterAttached(
        "Key", typeof(string), typeof(TableSort), new FrameworkPropertyMetadata(null));

    /// <summary>
    /// The sort mark of a column (on the GridViewColumn). The headers of the column take the same value (the header
    /// style tracks its column), so that the header's template draws the mark with plain property triggers.
    /// </summary>
    public static readonly DependencyProperty DirectionProperty = DependencyProperty.RegisterAttached(
        "Direction", typeof(SortGlyph), typeof(TableSort), new FrameworkPropertyMetadata(SortGlyph.None, OnDirectionChanged));

    /// <summary>Set by the header style (<c>Drivio.Table.Header</c>): the header mirrors its column's <see cref="DirectionProperty"/>.</summary>
    public static readonly DependencyProperty TracksColumnProperty = DependencyProperty.RegisterAttached(
        "TracksColumn", typeof(bool), typeof(TableSort), new FrameworkPropertyMetadata(false, OnTracksColumnChanged));

    /// <summary>The automation id of a column's header (on the GridViewColumn), for example <c>Drive_Column_Name</c>; <see langword="null"/> for none.</summary>
    public static readonly DependencyProperty HeaderIdProperty = DependencyProperty.RegisterAttached(
        "HeaderId", typeof(string), typeof(TableSort), new FrameworkPropertyMetadata(null));

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<GridViewColumn, List<WeakReference<GridViewColumnHeader>>> Headers = [];

    /// <summary>Gets the automation id of a column's header.</summary>
    /// <param name="element">The GridViewColumn.</param>
    /// <returns>The id.</returns>
    public static string? GetHeaderId(DependencyObject element) => (string?)element.GetValue(HeaderIdProperty);

    /// <summary>Sets the automation id of a column's header.</summary>
    /// <param name="element">The GridViewColumn.</param>
    /// <param name="value">The id.</param>
    public static void SetHeaderId(DependencyObject element, string? value) => element.SetValue(HeaderIdProperty, value);

    /// <summary>Gets the command of a table.</summary>
    /// <param name="element">The ListView.</param>
    /// <returns>The command.</returns>
    public static ICommand? GetCommand(DependencyObject element) => (ICommand?)element.GetValue(CommandProperty);

    /// <summary>Sets the command of a table.</summary>
    /// <param name="element">The ListView.</param>
    /// <param name="value">The command.</param>
    public static void SetCommand(DependencyObject element, ICommand? value) => element.SetValue(CommandProperty, value);

    /// <summary>Gets the key of a column.</summary>
    /// <param name="element">The GridViewColumn.</param>
    /// <returns>The key.</returns>
    public static string? GetKey(DependencyObject element) => (string?)element.GetValue(KeyProperty);

    /// <summary>Sets the key of a column.</summary>
    /// <param name="element">The GridViewColumn.</param>
    /// <param name="value">The key.</param>
    public static void SetKey(DependencyObject element, string? value) => element.SetValue(KeyProperty, value);

    /// <summary>Gets the sort mark of a column.</summary>
    /// <param name="element">The GridViewColumn.</param>
    /// <returns>The mark.</returns>
    public static SortGlyph GetDirection(DependencyObject element) => (SortGlyph)element.GetValue(DirectionProperty);

    /// <summary>Sets the sort mark of a column.</summary>
    /// <param name="element">The GridViewColumn.</param>
    /// <param name="value">The mark.</param>
    public static void SetDirection(DependencyObject element, SortGlyph value) => element.SetValue(DirectionProperty, value);

    /// <summary>Gets whether a header mirrors its column's sort mark.</summary>
    /// <param name="element">The header.</param>
    /// <returns>True when it does.</returns>
    public static bool GetTracksColumn(DependencyObject element) => (bool)element.GetValue(TracksColumnProperty);

    /// <summary>Sets whether a header mirrors its column's sort mark.</summary>
    /// <param name="element">The header.</param>
    /// <param name="value">True to mirror it.</param>
    public static void SetTracksColumn(DependencyObject element, bool value) => element.SetValue(TracksColumnProperty, value);

    private static void OnTracksColumnChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not GridViewColumnHeader header || e.NewValue is not true)
        {
            return;
        }

        header.Loaded -= OnHeaderLoaded;
        header.Loaded += OnHeaderLoaded;
        header.ToolTipOpening -= OnHeaderToolTipOpening;
        header.ToolTipOpening += OnHeaderToolTipOpening;
        if (header.IsLoaded)
        {
            Track(header);
        }
    }

    private static void OnHeaderLoaded(object sender, RoutedEventArgs e) => Track((GridViewColumnHeader)sender);

    /// <summary>The header's tool-tip (its label) only shows while the label is cut off by its column.</summary>
    private static void OnHeaderToolTipOpening(object sender, ToolTipEventArgs e)
    {
        if (sender is GridViewColumnHeader header && !IsLabelTrimmed(header))
        {
            e.Handled = true;
        }
    }

    /// <summary>Tells whether a header's label is cut off: its text needs more width than its column leaves it.</summary>
    /// <param name="header">The header.</param>
    /// <returns><see langword="true"/> when the label ends in an ellipsis.</returns>
    internal static bool IsLabelTrimmed(GridViewColumnHeader header)
    {
        ArgumentNullException.ThrowIfNull(header);
        if (FindText(header) is not { Text.Length: > 0 } label)
        {
            return false;
        }

        var text = new System.Windows.Media.FormattedText(
            label.Text,
            System.Globalization.CultureInfo.CurrentUICulture,
            label.FlowDirection,
            new System.Windows.Media.Typeface(label.FontFamily, label.FontStyle, label.FontWeight, label.FontStretch),
            label.FontSize,
            System.Windows.Media.Brushes.Black,
            System.Windows.Media.VisualTreeHelper.GetDpi(label).PixelsPerDip);
        return text.WidthIncludingTrailingWhitespace > label.ActualWidth + 0.5;
    }

    private static TextBlock? FindText(DependencyObject root)
    {
        int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int index = 0; index < count; index++)
        {
            DependencyObject child = System.Windows.Media.VisualTreeHelper.GetChild(root, index);
            if (child is TextBlock text)
            {
                return text;
            }

            if (FindText(child) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static void Track(GridViewColumnHeader header)
    {
        if (header.Column is not { } column)
        {
            return;
        }

        List<WeakReference<GridViewColumnHeader>> headers = Headers.GetOrCreateValue(column);
        headers.RemoveAll(reference => !reference.TryGetTarget(out GridViewColumnHeader? live) || ReferenceEquals(live, header));
        headers.Add(new WeakReference<GridViewColumnHeader>(header));
        header.SetCurrentValue(DirectionProperty, GetDirection(column));
        if (GetHeaderId(column) is { Length: > 0 } id)
        {
            System.Windows.Automation.AutomationProperties.SetAutomationId(header, id);
        }
    }

    private static void OnDirectionChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not GridViewColumn column || !Headers.TryGetValue(column, out List<WeakReference<GridViewColumnHeader>>? headers))
        {
            return;
        }

        headers.RemoveAll(reference => !reference.TryGetTarget(out _));
        foreach (WeakReference<GridViewColumnHeader> reference in headers)
        {
            if (reference.TryGetTarget(out GridViewColumnHeader? header) && ReferenceEquals(header.Column, column))
            {
                header.SetCurrentValue(DirectionProperty, e.NewValue);
            }
        }
    }

    private static void OnCommandChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not UIElement table)
        {
            return;
        }

        table.RemoveHandler(ButtonBase.ClickEvent, (RoutedEventHandler)OnHeaderClick);
        if (e.NewValue is not null)
        {
            table.AddHandler(ButtonBase.ClickEvent, (RoutedEventHandler)OnHeaderClick);
        }
    }

    private static void OnHeaderClick(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader { Role: GridViewColumnHeaderRole.Normal, Column: { } column }
            || sender is not DependencyObject table
            || GetKey(column) is not { Length: > 0 } key
            || GetCommand(table) is not { } command)
        {
            return;
        }

        if (command.CanExecute(key))
        {
            command.Execute(key);
        }

        e.Handled = true;
    }
}

/// <summary>
/// The status mark of a tone (style <c>Drivio.StatusMark</c>, 12 x 12): nothing for <see cref="StatusTone.None"/>
/// (collapsed, so that the word starts where a mark would), a filled dot, a turning ring, a warning triangle or a
/// cross. Decorative: the word next to it carries the meaning for assistive technology; not focusable.
/// </summary>
public class StatusMark : Control
{
    /// <summary>The tone.</summary>
    public static readonly DependencyProperty ToneProperty = DependencyProperty.Register(
        nameof(Tone), typeof(StatusTone), typeof(StatusMark), new FrameworkPropertyMetadata(StatusTone.None));

    static StatusMark()
    {
        FocusableProperty.OverrideMetadata(typeof(StatusMark), new FrameworkPropertyMetadata(false));
        IsTabStopProperty.OverrideMetadata(typeof(StatusMark), new FrameworkPropertyMetadata(false));
    }

    /// <summary>The tone.</summary>
    public StatusTone Tone
    {
        get => (StatusTone)GetValue(ToneProperty);
        set => SetValue(ToneProperty, value);
    }
}

/// <summary>
/// An item of the tab strip (style <c>Drivio.TextTab</c>): a radio button whose checked state is driven only by
/// its binding (the current destination), never by a click. A click runs the command, which may be refused
/// (a page with unsaved changes stays), so the tab never shows a destination the window did not reach. Screen
/// readers announce it as a selectable item with its selected state.
/// </summary>
public class NavigationTab : RadioButton
{
    static NavigationTab()
    {
        // Tabs are one stop in the tab order: the arrow keys move between them, Space or Enter activates one.
        KeyboardNavigation.AcceptsReturnProperty.OverrideMetadata(typeof(NavigationTab), new FrameworkPropertyMetadata(true));
    }

    /// <inheritdoc />
    protected override void OnToggle()
    {
        // The binding of IsChecked decides; a click only runs the command.
    }
}

/// <summary>
/// Marks a text box as a search box (set by the <c>Drivio.SearchBox</c> style): Escape clears its text before it
/// closes anything (docs/UI.md, keyboard map), and its magnifier and placeholder are drawn by the style.
/// </summary>
public static class SearchBoxAssist
{
    /// <summary>True for a search box.</summary>
    public static readonly DependencyProperty IsSearchBoxProperty = DependencyProperty.RegisterAttached(
        "IsSearchBox", typeof(bool), typeof(SearchBoxAssist), new FrameworkPropertyMetadata(false));

    /// <summary>Gets whether a text box is a search box.</summary>
    /// <param name="element">The text box.</param>
    /// <returns>True for a search box.</returns>
    public static bool GetIsSearchBox(DependencyObject element) => (bool)element.GetValue(IsSearchBoxProperty);

    /// <summary>Sets whether a text box is a search box.</summary>
    /// <param name="element">The text box.</param>
    /// <param name="value">True for a search box.</param>
    public static void SetIsSearchBox(DependencyObject element, bool value) => element.SetValue(IsSearchBoxProperty, value);
}

/// <summary>
/// The severity mark of an in-window dialog (docs/UI.md, "Dialogs and prompts": a mark precedes the title). The
/// dialog template of Themes/Shell.xaml (<c>Drivio.Dialog.Template</c>) draws an information mark, a warning
/// triangle or an error cross before the title. The value is inherited: the dialog service sets it on the window
/// while a message dialog is open (and restores the previous value afterwards), or on a dialog it builds itself.
/// <see langword="null"/> (the default) draws no mark (input, sign-in and progress dialogs).
/// </summary>
public static class DialogAssist
{
    /// <summary>The optional check box of the active message dialog.</summary>
    public static readonly DependencyProperty CheckBoxProperty = DependencyProperty.RegisterAttached(
        "CheckBox", typeof(Dialogs.DialogCheckBox), typeof(DialogAssist), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits));

    /// <summary>Gets the active message's check box.</summary>
    public static Dialogs.DialogCheckBox? GetCheckBox(DependencyObject element) => (Dialogs.DialogCheckBox?)element.GetValue(CheckBoxProperty);

    /// <summary>Sets the active message's check box.</summary>
    public static void SetCheckBox(DependencyObject element, Dialogs.DialogCheckBox? value) => element.SetValue(CheckBoxProperty, value);

    /// <summary>The severity of the dialog(s) under the element; <see langword="null"/> for none.</summary>
    public static readonly DependencyProperty SeverityProperty = DependencyProperty.RegisterAttached(
        "Severity", typeof(Dialogs.DialogSeverity?), typeof(DialogAssist), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits));

    /// <summary>Gets the severity.</summary>
    /// <param name="element">The element.</param>
    /// <returns>The severity; <see langword="null"/> for none.</returns>
    public static Dialogs.DialogSeverity? GetSeverity(DependencyObject element) => (Dialogs.DialogSeverity?)element.GetValue(SeverityProperty);

    /// <summary>Sets the severity.</summary>
    /// <param name="element">The element.</param>
    /// <param name="value">The severity; <see langword="null"/> for none.</param>
    public static void SetSeverity(DependencyObject element, Dialogs.DialogSeverity? value) => element.SetValue(SeverityProperty, value);

    /// <summary>
    /// Which button of the dialog(s) under the element cancels (Cancel, Reject, Deny, No): it is placed last in the
    /// button row. Inherited like <see cref="SeverityProperty"/>; the default is the secondary (negative) button.
    /// </summary>
    public static readonly DependencyProperty CancelButtonProperty = DependencyProperty.RegisterAttached(
        "CancelButton", typeof(Dialogs.DialogButton), typeof(DialogAssist), new FrameworkPropertyMetadata(Dialogs.DialogButton.Secondary, FrameworkPropertyMetadataOptions.Inherits));

    /// <summary>Gets the button that cancels.</summary>
    /// <param name="element">The element.</param>
    /// <returns>The button.</returns>
    public static Dialogs.DialogButton GetCancelButton(DependencyObject element) => (Dialogs.DialogButton)element.GetValue(CancelButtonProperty);

    /// <summary>Sets the button that cancels.</summary>
    /// <param name="element">The element.</param>
    /// <param name="value">The button.</param>
    public static void SetCancelButton(DependencyObject element, Dialogs.DialogButton value) => element.SetValue(CancelButtonProperty, value);

    /// <summary>
    /// Lays out the button row of a kit dialog (message, input, sign-in, progress) as docs/UI.md asks once it is
    /// loaded: buttons 28 DIP high with 8 DIP between them, on the trailing side, the primary action first and the
    /// button that cancels (<see cref="CancelButtonProperty"/>) last, in a row only as high as its buttons (the kit
    /// reserves 85 DIP and stretches the buttons to it). Set by the <c>Drivio.Dialog</c> style; a dialog without the
    /// kit's buttons is left alone.
    /// </summary>
    public static readonly DependencyProperty ArrangesButtonsProperty = DependencyProperty.RegisterAttached(
        "ArrangesButtons", typeof(bool), typeof(DialogAssist), new PropertyMetadata(false, OnArrangesButtonsChanged));

    /// <summary>The names of the kit dialogs' buttons, in the kit's order.</summary>
    private static readonly string[] KitButtonNames =
        ["PART_AffirmativeButton", "PART_NegativeButton", "PART_FirstAuxiliaryButton", "PART_SecondAuxiliaryButton"];

    /// <summary>Gets whether the element's button row is laid out.</summary>
    /// <param name="element">The element.</param>
    /// <returns><see langword="true"/> when it is.</returns>
    public static bool GetArrangesButtons(DependencyObject element) => (bool)element.GetValue(ArrangesButtonsProperty);

    /// <summary>Sets whether the element's button row is laid out.</summary>
    /// <param name="element">The element.</param>
    /// <param name="value"><see langword="true"/> to lay it out.</param>
    public static void SetArrangesButtons(DependencyObject element, bool value) => element.SetValue(ArrangesButtonsProperty, value);

    /// <summary>Lays out the kit's button row of a dialog (see <see cref="ArrangesButtonsProperty"/>).</summary>
    /// <param name="dialog">The dialog.</param>
    /// <returns><see langword="true"/> when the dialog has the kit's button row.</returns>
    internal static bool ArrangeButtons(FrameworkElement dialog)
    {
        List<Button> buttons = [];
        foreach (string name in KitButtonNames)
        {
            if (dialog.FindName(name) is Button button)
            {
                buttons.Add(button);
            }
        }

        if (buttons.Count == 0 || System.Windows.Media.VisualTreeHelper.GetParent(buttons[0]) is not Panel row
            || buttons.Any(button => !ReferenceEquals(System.Windows.Media.VisualTreeHelper.GetParent(button), row)))
        {
            return false;
        }

        string? cancelName = GetCancelButton(dialog) switch
        {
            Dialogs.DialogButton.Secondary => KitButtonNames[1],
            Dialogs.DialogButton.Auxiliary1 => KitButtonNames[2],
            Dialogs.DialogButton.Auxiliary2 => KitButtonNames[3],
            _ => null,
        };
        if (buttons.FirstOrDefault(button => button.Name == cancelName) is { } cancel && !ReferenceEquals(row.Children[^1], cancel))
        {
            row.Children.Remove(cancel);
            row.Children.Add(cancel);
        }

        row.Height = double.NaN;
        row.MinHeight = 0;
        row.Margin = new Thickness(0, 20, 0, 16);
        row.HorizontalAlignment = HorizontalAlignment.Right;
        row.VerticalAlignment = VerticalAlignment.Bottom;
        // The primary button stays first and is always shown, so every later button keeps 8 DIP to the one before.
        int index = 0;
        foreach (Button button in row.Children.OfType<Button>())
        {
            button.Height = 28;
            button.VerticalAlignment = VerticalAlignment.Center;
            button.Margin = index++ == 0 ? new Thickness(0) : new Thickness(8, 0, 0, 0);
            KeepButtonStyle(button);
            ButtonStyleDescriptor.RemoveValueChanged(button, OnKitButtonStyleChanged);
            ButtonStyleDescriptor.AddValueChanged(button, OnKitButtonStyleChanged);
        }

        return true;
    }

    /// <summary>The kit's style key of the primary (filled) dialog button.</summary>
    internal const string PrimaryButtonStyleKey = "MahApps.Styles.Button.Dialogs.Accent";

    /// <summary>The kit's style key of the other dialog buttons.</summary>
    internal const string ButtonStyleKey = "MahApps.Styles.Button.Dialogs";

    private static readonly System.ComponentModel.DependencyPropertyDescriptor ButtonStyleDescriptor =
        System.ComponentModel.DependencyPropertyDescriptor.FromProperty(FrameworkElement.StyleProperty, typeof(Button));

    /// <summary>
    /// The primary (affirmative) button of a kit dialog is the one filled button, whichever button has the focus;
    /// every other button is a standard button (docs/UI.md: the accent for the one filled button). The kit fills the
    /// button that gets the focus, so a destructive question that focuses Cancel would fill Cancel and empty Remove;
    /// this puts the fill back on the primary action, and Cancel shows its focus with the focus ring only.
    /// </summary>
    /// <param name="button">A button of the kit's button row.</param>
    private static void KeepButtonStyle(Button button)
    {
        string key = button.Name == KitButtonNames[0] ? PrimaryButtonStyleKey : ButtonStyleKey;
        if (button.TryFindResource(key) is Style style && !ReferenceEquals(button.Style, style))
        {
            button.SetResourceReference(FrameworkElement.StyleProperty, key);
        }
    }

    private static void OnKitButtonStyleChanged(object? sender, EventArgs e)
    {
        if (sender is Button button)
        {
            if (!button.IsLoaded && System.Windows.Media.VisualTreeHelper.GetParent(button) is null)
            {
                ButtonStyleDescriptor.RemoveValueChanged(button, OnKitButtonStyleChanged);
                return;
            }

            KeepButtonStyle(button);
        }
    }

    private static void OnArrangesButtonsChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not FrameworkElement dialog)
        {
            return;
        }

        dialog.Loaded -= OnDialogLoaded;
        dialog.Unloaded -= OnDialogUnloaded;
        if (e.NewValue is true)
        {
            dialog.Loaded += OnDialogLoaded;
            dialog.Unloaded += OnDialogUnloaded;
            if (dialog.IsLoaded)
            {
                ArrangeButtons(dialog);
            }
        }
    }

    private static void OnDialogLoaded(object sender, RoutedEventArgs e) => ArrangeButtons((FrameworkElement)sender);

    // The style watch holds the buttons; it ends when the dialog goes.
    private static void OnDialogUnloaded(object sender, RoutedEventArgs e)
    {
        foreach (string name in KitButtonNames)
        {
            if (((FrameworkElement)sender).FindName(name) is Button button)
            {
                ButtonStyleDescriptor.RemoveValueChanged(button, OnKitButtonStyleChanged);
            }
        }
    }
}

/// <summary>
/// The host of one page in the content area (pages replace flyouts). Opaque, it covers the Drives content while
/// its page is open, and it is collapsed while it has no page. Its frame (template <c>Drivio.PageFrame</c> or
/// <c>Drivio.PageFrame.Plain</c>) takes the ids of its parts from the host's automation id (<c>Page_DriveForm</c>
/// gives <c>Page_DriveForm_Back</c> and <c>Page_DriveForm_Title</c>), so that two hosts never share one.
/// </summary>
/// <remarks>
/// When a page appears, the keyboard focus moves into it (<see cref="PageFocus"/>); when it goes, the host raises
/// <see cref="PageClosed"/> so that the window can put the focus back where the user was.
/// </remarks>
public class PageHost : ContentControl
{
    static PageHost()
    {
        FocusableProperty.OverrideMetadata(typeof(PageHost), new FrameworkPropertyMetadata(false));
        IsTabStopProperty.OverrideMetadata(typeof(PageHost), new FrameworkPropertyMetadata(false));
    }

    /// <summary>Raised after the host's page went away (its content became <see langword="null"/>).</summary>
    public event EventHandler? PageClosed;

    /// <inheritdoc />
    protected override void OnContentChanged(object oldContent, object newContent)
    {
        base.OnContentChanged(oldContent, newContent);
        if (newContent is not null)
        {
            // After the page's template is built and laid out, before the user's next key.
            Dispatcher.BeginInvoke(() => PageFocus.FocusInitial(this), System.Windows.Threading.DispatcherPriority.Input);
        }
        else if (oldContent is not null)
        {
            PageClosed?.Invoke(this, EventArgs.Empty);
        }
    }
}
