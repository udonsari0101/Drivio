using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Drivio.App.Localization;
using Drivio.App.Shell;

namespace Drivio.App.Drives;

/// <summary>
/// The text of a string key when one is given, otherwise a literal text (values: key, literal, revision of the
/// texts). Used for captions that are either translated keys or untranslated samples (placeholders, choice labels).
/// </summary>
internal sealed class TextOrKeyConverter : IMultiValueConverter
{
    /// <summary>The shared instance.</summary>
    public static TextOrKeyConverter Instance { get; } = new();

    /// <inheritdoc />
    public object Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Length > 0 && values[0] is string { Length: > 0 } key)
        {
            return LocalizationSource.Current[key];
        }

        return values.Length > 1 && values[1] is string literal ? literal : string.Empty;
    }

    /// <inheritdoc />
    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Collapsed for <see langword="null"/>, an empty text, <see langword="false"/> or zero; visible otherwise. The parameter <c>invert</c> turns it round.</summary>
internal sealed class PresenceToVisibilityConverter : IValueConverter
{
    /// <summary>The shared instance.</summary>
    public static PresenceToVisibilityConverter Instance { get; } = new();

    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool present = value switch
        {
            null => false,
            string text => text.Length > 0,
            bool flag => flag,
            int number => number != 0,
            System.Collections.ICollection collection => collection.Count > 0,
            _ => true,
        };
        if (parameter is string mode && string.Equals(mode, "invert", StringComparison.OrdinalIgnoreCase))
        {
            present = !present;
        }

        return present ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>True when the bound value equals the parameter (an enumeration member's name); used by radio buttons and glyph triggers.</summary>
internal sealed class EqualsConverter : IValueConverter
{
    /// <summary>The shared instance.</summary>
    public static EqualsConverter Instance { get; } = new();

    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is not null && parameter is not null && string.Equals(value.ToString(), parameter.ToString(), StringComparison.Ordinal);

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>
/// A horizontal panel for the fields of one form row: inputs that keep their natural width (port, number, check
/// box) are measured first, the inputs marked <see cref="StretchProperty"/> share the rest of the row.
/// </summary>
internal sealed class FormRowPanel : Panel
{
    /// <summary>Whether a child takes a share of the remaining width.</summary>
    public static readonly DependencyProperty StretchProperty = DependencyProperty.RegisterAttached(
        "Stretch", typeof(bool), typeof(FormRowPanel), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsParentMeasure));

    /// <summary>The gap between two children.</summary>
    public const double Gap = 6;

    /// <summary>Gets whether a child stretches.</summary>
    /// <param name="element">The child.</param>
    /// <returns>The value.</returns>
    public static bool GetStretch(DependencyObject element) => (bool)element.GetValue(StretchProperty);

    /// <summary>Sets whether a child stretches.</summary>
    /// <param name="element">The child.</param>
    /// <param name="value">The value.</param>
    public static void SetStretch(DependencyObject element, bool value) => element.SetValue(StretchProperty, value);

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        double width = 0;
        double height = 0;
        int stretching = 0;
        int visible = 0;
        foreach (UIElement child in InternalChildren)
        {
            if (child.Visibility == Visibility.Collapsed)
            {
                continue;
            }

            visible++;
            if (GetStretch(child))
            {
                stretching++;
                continue;
            }

            child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            width += child.DesiredSize.Width;
            height = Math.Max(height, child.DesiredSize.Height);
        }

        double gaps = Math.Max(0, visible - 1) * Gap;
        double rest = double.IsInfinity(availableSize.Width) ? 200 * stretching : Math.Max(0, availableSize.Width - width - gaps);
        foreach (UIElement child in InternalChildren)
        {
            if (child.Visibility != Visibility.Collapsed && GetStretch(child))
            {
                child.Measure(new Size(rest / stretching, availableSize.Height));
                height = Math.Max(height, child.DesiredSize.Height);
            }
        }

        return new Size(double.IsInfinity(availableSize.Width) ? width + gaps + rest : availableSize.Width, height);
    }

    /// <inheritdoc />
    protected override Size ArrangeOverride(Size finalSize)
    {
        double fixedWidth = 0;
        int stretching = 0;
        int visible = 0;
        foreach (UIElement child in InternalChildren)
        {
            if (child.Visibility == Visibility.Collapsed)
            {
                continue;
            }

            visible++;
            if (GetStretch(child))
            {
                stretching++;
            }
            else
            {
                fixedWidth += child.DesiredSize.Width;
            }
        }

        double gaps = Math.Max(0, visible - 1) * Gap;
        double share = stretching == 0 ? 0 : Math.Max(0, finalSize.Width - fixedWidth - gaps) / stretching;
        double x = 0;
        bool rightToLeft = FlowDirection == FlowDirection.RightToLeft;
        foreach (UIElement child in InternalChildren)
        {
            if (child.Visibility == Visibility.Collapsed)
            {
                continue;
            }

            double width = GetStretch(child) ? share : child.DesiredSize.Width;
            child.Arrange(new Rect(rightToLeft ? x : x, 0, width, finalSize.Height));
            x += width + Gap;
        }

        return finalSize;
    }
}

/// <summary>Typing filters of number boxes (UIS-007: digits only on port, capacity, bandwidth boxes).</summary>
internal static class NumericInput
{
    /// <summary>Digits only (<c>Integer</c>), digits and a decimal point (<c>Decimal</c>), or no filter.</summary>
    public static readonly DependencyProperty ModeProperty = DependencyProperty.RegisterAttached(
        "Mode", typeof(string), typeof(NumericInput), new PropertyMetadata(null, OnModeChanged));

    /// <summary>Gets the mode.</summary>
    /// <param name="element">The box.</param>
    /// <returns>The mode.</returns>
    public static string? GetMode(DependencyObject element) => (string?)element.GetValue(ModeProperty);

    /// <summary>Sets the mode.</summary>
    /// <param name="element">The box.</param>
    /// <param name="value">The mode.</param>
    public static void SetMode(DependencyObject element, string? value) => element.SetValue(ModeProperty, value);

    /// <summary>Tells whether a text may be typed into a box of a mode.</summary>
    /// <param name="mode">The mode.</param>
    /// <param name="text">The typed or pasted text.</param>
    /// <returns><see langword="true"/> when every character is allowed.</returns>
    public static bool IsAllowed(string? mode, string text) => mode switch
    {
        "Integer" => text.All(char.IsAsciiDigit),
        "Decimal" => text.All(c => char.IsAsciiDigit(c) || c == '.'),
        "Signed" => text.All(c => char.IsAsciiDigit(c) || c == '-'),
        _ => true,
    };

    private static void OnModeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBox box)
        {
            return;
        }

        box.PreviewTextInput -= OnPreviewTextInput;
        DataObject.RemovePastingHandler(box, OnPasting);
        if (e.NewValue is string { Length: > 0 })
        {
            box.PreviewTextInput += OnPreviewTextInput;
            DataObject.AddPastingHandler(box, OnPasting);
        }
    }

    private static void OnPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (!IsAllowed(GetMode((DependencyObject)sender), e.Text))
        {
            e.Handled = true;
        }
    }

    private static void OnPasting(object sender, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetData(DataFormats.UnicodeText) is not string text || !IsAllowed(GetMode((DependencyObject)sender), text.Trim()))
        {
            e.CancelCommand();
        }
    }
}

/// <summary>
/// Behaviours of the drive table (docs/UI.md, "Drives"): the row double-click (D-15), drag-and-drop reordering
/// with an insertion marker (DRV-024), the selection copied into the view model, the row keys (Enter, F2, Delete,
/// Alt+Enter), the sort marks of the column headers, the Name column that takes the room the others leave, the
/// compact layout with its details page (width, Escape, focus), and a button that opens its context menu.
/// </summary>
internal static class DriveListBehavior
{
    /// <summary>Turns the row keys on for a list bound to the drive list: Enter (default action), F2 (edit), Delete (remove), Alt+Enter (details).</summary>
    public static readonly DependencyProperty KeyboardProperty = DependencyProperty.RegisterAttached(
        "Keyboard", typeof(bool), typeof(DriveListBehavior), new PropertyMetadata(false, OnKeyboardChanged));

    /// <summary>Keeps the sort marks of a table's column headers (<see cref="TableSort"/>) in line with the drive list's sort.</summary>
    public static readonly DependencyProperty SortMarksProperty = DependencyProperty.RegisterAttached(
        "SortMarks", typeof(bool), typeof(DriveListBehavior), new PropertyMetadata(false, OnSortMarksChanged));

    /// <summary>Gives a table's first column the width the other columns leave.</summary>
    public static readonly DependencyProperty FillColumnProperty = DependencyProperty.RegisterAttached(
        "FillColumn", typeof(bool), typeof(DriveListBehavior), new PropertyMetadata(false, OnFillColumnChanged));

    /// <summary>
    /// On the root of the Drives content: tells the drive list whether the window is narrower than the compact
    /// width, closes the details page with Escape, and moves the keyboard focus into the details page when it
    /// opens and back to the selected row when it closes.
    /// </summary>
    public static readonly DependencyProperty LayoutProperty = DependencyProperty.RegisterAttached(
        "Layout", typeof(bool), typeof(DriveListBehavior), new PropertyMetadata(false, OnLayoutChanged));

    /// <summary>The smallest width of the first column.</summary>
    public const double MinimumFillWidth = 120;

    /// <summary>
    /// The room the first column leaves free: the table header's padding column (at least 2 DIP) and the rounding of
    /// five columns to device pixels at 125 % to 200 %, so that no horizontal scroll bar appears.
    /// </summary>
    public const double FillSlack = 5;

    /// <summary>
    /// The room a column header needs besides its label (Drivio.Table.Header): the padding on both sides (10 + 10),
    /// the sort mark with its gap (5 + 7) and 2 DIP for rounding.
    /// </summary>
    public const double HeaderChrome = 34;

    /// <summary>The font size of a column header's label (docs/UI.md: column headers 12).</summary>
    public const double HeaderFontSize = 12;

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<GridViewColumn, object> ObservedHeaders = [];

    private static readonly DependencyProperty ModelHandlerProperty = DependencyProperty.RegisterAttached(
        "ModelHandler", typeof(EventHandler<System.ComponentModel.PropertyChangedEventArgs>), typeof(DriveListBehavior), new PropertyMetadata(null));

    private static readonly DependencyProperty ObservedModelProperty = DependencyProperty.RegisterAttached(
        "ObservedModel", typeof(DriveListViewModel), typeof(DriveListBehavior), new PropertyMetadata(null));

    /// <summary>Gets whether the row keys are on.</summary>
    /// <param name="element">The list.</param>
    /// <returns>The value.</returns>
    public static bool GetKeyboard(DependencyObject element) => (bool)element.GetValue(KeyboardProperty);

    /// <summary>Sets whether the row keys are on.</summary>
    /// <param name="element">The list.</param>
    /// <param name="value">The value.</param>
    public static void SetKeyboard(DependencyObject element, bool value) => element.SetValue(KeyboardProperty, value);

    /// <summary>Gets whether the sort marks follow the drive list.</summary>
    /// <param name="element">The table.</param>
    /// <returns>The value.</returns>
    public static bool GetSortMarks(DependencyObject element) => (bool)element.GetValue(SortMarksProperty);

    /// <summary>Sets whether the sort marks follow the drive list.</summary>
    /// <param name="element">The table.</param>
    /// <param name="value">The value.</param>
    public static void SetSortMarks(DependencyObject element, bool value) => element.SetValue(SortMarksProperty, value);

    /// <summary>Gets whether the first column fills the table.</summary>
    /// <param name="element">The table.</param>
    /// <returns>The value.</returns>
    public static bool GetFillColumn(DependencyObject element) => (bool)element.GetValue(FillColumnProperty);

    /// <summary>Sets whether the first column fills the table.</summary>
    /// <param name="element">The table.</param>
    /// <param name="value">The value.</param>
    public static void SetFillColumn(DependencyObject element, bool value) => element.SetValue(FillColumnProperty, value);

    /// <summary>Gets whether the element is the root of the Drives content.</summary>
    /// <param name="element">The element.</param>
    /// <returns>The value.</returns>
    public static bool GetLayout(DependencyObject element) => (bool)element.GetValue(LayoutProperty);

    /// <summary>Sets whether the element is the root of the Drives content.</summary>
    /// <param name="element">The element.</param>
    /// <param name="value">The value.</param>
    public static void SetLayout(DependencyObject element, bool value) => element.SetValue(LayoutProperty, value);

    /// <summary>The command of a row key; <see langword="null"/> for keys the table leaves alone.</summary>
    /// <param name="model">The drive list.</param>
    /// <param name="key">The key (the system key for Alt combinations).</param>
    /// <param name="modifiers">The modifier keys held.</param>
    /// <returns>The command, run with the focused row.</returns>
    public static ICommand? GetRowKeyCommand(DriveListViewModel model, Key key, ModifierKeys modifiers) => (key, modifiers) switch
    {
        (Key.Enter, ModifierKeys.None) => model.DefaultActionCommand,
        (Key.F2, ModifierKeys.None) => model.EditCommand,
        (Key.Delete, ModifierKeys.None) => model.RemoveSelectionCommand,
        (Key.Enter, ModifierKeys.Alt) => model.ShowDetailsCommand,
        _ => null,
    };

    /// <summary>The width of a table's first column so that the columns fill the table.</summary>
    /// <param name="viewportWidth">The width the rows have (without a vertical scroll bar).</param>
    /// <param name="otherColumns">The widths of the other columns.</param>
    /// <param name="rowIndent">The rows' leading padding.</param>
    /// <returns>The width, at least <see cref="MinimumFillWidth"/>.</returns>
    public static double GetFillWidth(double viewportWidth, double otherColumns, double rowIndent) =>
        Math.Max(MinimumFillWidth, Math.Floor(viewportWidth - otherColumns - rowIndent - FillSlack));

    private static void OnKeyboardChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ListBox list)
        {
            return;
        }

        list.PreviewKeyDown -= OnRowKeyDown;
        if (e.NewValue is true)
        {
            list.PreviewKeyDown += OnRowKeyDown;
        }
    }

    private static void OnRowKeyDown(object sender, KeyEventArgs e)
    {
        var list = (ListBox)sender;
        if (list.DataContext is not DriveListViewModel model
            || e.OriginalSource is not DependencyObject source
            || ItemsControl.ContainerFromElement(list, source) is not ListBoxItem { DataContext: DriveRowViewModel row }
            || GetRowKeyCommand(model, e.Key == Key.System ? e.SystemKey : e.Key, Keyboard.Modifiers) is not { } command)
        {
            return;
        }

        // Handled even when the command cannot run, so that the window does not take Enter for a page's primary button.
        e.Handled = true;
        if (command.CanExecute(row))
        {
            command.Execute(row);
        }
    }

    private static void OnSortMarksChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ListView list)
        {
            return;
        }

        list.DataContextChanged -= OnSortMarksContextChanged;
        list.Loaded -= OnSortMarksLoaded;
        if (e.NewValue is true)
        {
            list.DataContextChanged += OnSortMarksContextChanged;
            list.Loaded += OnSortMarksLoaded;
            Observe(list, list.DataContext as DriveListViewModel, (_, args) =>
            {
                if (args.PropertyName is nameof(DriveListViewModel.SortField) or nameof(DriveListViewModel.SortDirection) or null or "")
                {
                    UpdateSortMarks(list);
                }
            });
            UpdateSortMarks(list);
        }
    }

    private static void OnSortMarksContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        var list = (ListView)sender;
        Observe(list, e.NewValue as DriveListViewModel, null);
        UpdateSortMarks(list);
    }

    private static void OnSortMarksLoaded(object sender, RoutedEventArgs e) => UpdateSortMarks((ListView)sender);

    private static void UpdateSortMarks(ListView list)
    {
        if (list.View is not GridView grid || list.DataContext is not DriveListViewModel model)
        {
            return;
        }

        foreach (GridViewColumn column in grid.Columns)
        {
            if (TableSort.GetKey(column) is { Length: > 0 } key)
            {
                TableSort.SetDirection(column, model.GetSortGlyph(key));
            }
        }
    }

    /// <summary>Follows one drive list's property changes without keeping the element alive (weak event).</summary>
    /// <param name="element">The element that listens.</param>
    /// <param name="model">The drive list; <see langword="null"/> to stop.</param>
    /// <param name="handler">The handler; <see langword="null"/> to keep the element's current one.</param>
    private static void Observe(FrameworkElement element, DriveListViewModel? model, EventHandler<System.ComponentModel.PropertyChangedEventArgs>? handler)
    {
        handler ??= element.GetValue(ModelHandlerProperty) as EventHandler<System.ComponentModel.PropertyChangedEventArgs>;
        if (handler is null)
        {
            return;
        }

        if (element.GetValue(ObservedModelProperty) is DriveListViewModel previous)
        {
            System.ComponentModel.PropertyChangedEventManager.RemoveHandler(previous, handler, string.Empty);
        }

        element.SetValue(ModelHandlerProperty, handler);
        element.SetValue(ObservedModelProperty, model);
        if (model is not null)
        {
            System.ComponentModel.PropertyChangedEventManager.AddHandler(model, handler, string.Empty);
        }
    }

    private static void OnFillColumnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ListView list)
        {
            return;
        }

        list.SizeChanged -= OnFillSizeChanged;
        list.RemoveHandler(ScrollViewer.ScrollChangedEvent, (ScrollChangedEventHandler)OnFillScrollChanged);
        if (e.NewValue is true)
        {
            list.SizeChanged += OnFillSizeChanged;
            list.AddHandler(ScrollViewer.ScrollChangedEvent, (ScrollChangedEventHandler)OnFillScrollChanged);
        }
    }

    private static void OnFillSizeChanged(object sender, SizeChangedEventArgs e) => FillFirstColumn((ListView)sender);

    private static void OnFillScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // A vertical scroll bar came or went: the rows have another width.
        if (e.ViewportWidthChange != 0)
        {
            FillFirstColumn((ListView)sender);
        }
    }

    private static void FillFirstColumn(ListView list)
    {
        if (list.View is not GridView { Columns.Count: > 1 } grid || list.ActualWidth <= 0)
        {
            return;
        }

        ScrollViewer? scroller = FindDescendant<ScrollViewer>(list);
        double viewport = scroller is { ViewportWidth: > 0 } && scroller.ComputedVerticalScrollBarVisibility == Visibility.Visible
            ? list.ActualWidth - SystemParameters.VerticalScrollBarWidth
            : list.ActualWidth;
        // A column is never narrower than its header's label (a long translation: "محرك الأقراص", "Speicherort").
        foreach (GridViewColumn column in grid.Columns.Skip(1))
        {
            ObserveHeader(list, column);
            double needed = GetHeaderWidth(list, column);
            if (!double.IsNaN(column.Width) && column.Width < needed)
            {
                column.Width = needed;
            }
        }

        double others = grid.Columns.Skip(1).Sum(column => double.IsNaN(column.Width) ? column.ActualWidth : column.Width);
        double indent = 0;
        for (Style? style = list.ItemContainerStyle; style is not null; style = style.BasedOn)
        {
            if (style.Setters.OfType<Setter>().FirstOrDefault(setter => setter.Property == Control.PaddingProperty)?.Value is Thickness padding)
            {
                indent = padding.Left + padding.Right;
                break;
            }
        }

        double width = GetFillWidth(viewport - list.BorderThickness.Left - list.BorderThickness.Right, others, indent);
        if (Math.Abs(grid.Columns[0].Width - width) >= 1)
        {
            grid.Columns[0].Width = width;
        }
    }

    /// <summary>The width a column needs to show its header's label whole: the label in the header's face, and <see cref="HeaderChrome"/>.</summary>
    /// <param name="list">The table.</param>
    /// <param name="column">The column.</param>
    /// <returns>The width in device-independent units; 0 for a column without a text header.</returns>
    internal static double GetHeaderWidth(ListView list, GridViewColumn column)
    {
        ArgumentNullException.ThrowIfNull(list);
        ArgumentNullException.ThrowIfNull(column);
        if (column.Header is not string { Length: > 0 } label)
        {
            return 0;
        }

        FontFamily family = list.TryFindResource("Drivio.Fonts.Family") as FontFamily ?? list.FontFamily;
        var text = new FormattedText(
            label,
            CultureInfo.CurrentUICulture,
            list.FlowDirection,
            new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
            HeaderFontSize,
            Brushes.Black,
            VisualTreeHelper.GetDpi(list).PixelsPerDip);
        return Math.Ceiling(text.WidthIncludingTrailingWhitespace + HeaderChrome);
    }

    /// <summary>Fits the columns again when a header's label changes (the language was switched).</summary>
    private static void ObserveHeader(ListView list, GridViewColumn column)
    {
        if (ObservedHeaders.TryGetValue(column, out _))
        {
            return;
        }

        ObservedHeaders.Add(column, list);
        System.ComponentModel.DependencyPropertyDescriptor.FromProperty(GridViewColumn.HeaderProperty, typeof(GridViewColumn))
            .AddValueChanged(column, (_, _) => list.Dispatcher.BeginInvoke(() => FillFirstColumn(list), System.Windows.Threading.DispatcherPriority.Background));
    }

    private static void OnLayoutChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement root)
        {
            return;
        }

        root.SizeChanged -= OnLayoutSizeChanged;
        root.Loaded -= OnLayoutLoaded;
        root.KeyDown -= OnLayoutKeyDown;
        root.DataContextChanged -= OnLayoutContextChanged;
        if (e.NewValue is true)
        {
            root.SizeChanged += OnLayoutSizeChanged;
            root.Loaded += OnLayoutLoaded;
            root.KeyDown += OnLayoutKeyDown;
            root.DataContextChanged += OnLayoutContextChanged;
            Observe(root, root.DataContext as DriveListViewModel, (sender, args) =>
            {
                if (args.PropertyName == nameof(DriveListViewModel.IsDetailsPage) && sender is DriveListViewModel model)
                {
                    MoveFocus(root, model);
                }
            });
        }
    }

    private static void OnLayoutContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        var root = (FrameworkElement)sender;
        Observe(root, e.NewValue as DriveListViewModel, null);
        UpdateCompact(root);
    }

    private static void OnLayoutLoaded(object sender, RoutedEventArgs e) => UpdateCompact((FrameworkElement)sender);

    private static void OnLayoutSizeChanged(object sender, SizeChangedEventArgs e) => UpdateCompact((FrameworkElement)sender);

    private static void UpdateCompact(FrameworkElement root)
    {
        if (root.DataContext is not DriveListViewModel model || !root.IsLoaded)
        {
            return;
        }

        // The window's width decides (docs/UI.md: below 860 DIP of window width), as for the window's own layout.
        double width = Window.GetWindow(root) is { ActualWidth: > 0 } window ? window.ActualWidth : root.ActualWidth;
        model.IsCompact = width > 0 && width < ShellLayout.CompactWidth;
    }

    private static void OnLayoutKeyDown(object sender, KeyEventArgs e)
    {
        // Escape reaches the drive list only when the window did not use it (no page open, no search to clear).
        if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None
            && sender is FrameworkElement { DataContext: DriveListViewModel { IsDetailsPage: true } model })
        {
            model.CloseDetailsCommand.Execute(null);
            e.Handled = true;
        }
    }

    private static void MoveFocus(FrameworkElement root, DriveListViewModel model)
    {
        bool page = model.IsDetailsPage;
        root.Dispatcher.BeginInvoke(
            () =>
            {
                if (!root.IsVisible)
                {
                    return;
                }

                if (page)
                {
                    // Into the details page: its link back to the list comes first.
                    if (FindByAutomationId<ButtonBase>(root, "DriveDetail_Back") is { IsVisible: true } back)
                    {
                        Keyboard.Focus(back);
                    }

                    return;
                }

                // Back to the table: the selected row, or the table itself.
                if (FindDescendant<ListView>(root) is { IsVisible: true } list)
                {
                    if (model.SelectedRow is { } row && list.ItemContainerGenerator.ContainerFromItem(row) is ListBoxItem item)
                    {
                        Keyboard.Focus(item);
                    }
                    else
                    {
                        Keyboard.Focus(list);
                    }
                }
            },
            System.Windows.Threading.DispatcherPriority.Input);
    }

    private static T? FindDescendant<T>(DependencyObject root)
        where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int index = 0; index < count; index++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, index);
            if (child is T match)
            {
                return match;
            }

            if (FindDescendant<T>(child) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static T? FindByAutomationId<T>(DependencyObject root, string automationId)
        where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int index = 0; index < count; index++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, index);
            if (child is T match && System.Windows.Automation.AutomationProperties.GetAutomationId(child) == automationId)
            {
                return match;
            }

            if (FindByAutomationId<T>(child, automationId) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>The command run with a row's view model when the row is double-clicked.</summary>
    public static readonly DependencyProperty DoubleClickCommandProperty = DependencyProperty.RegisterAttached(
        "DoubleClickCommand", typeof(ICommand), typeof(DriveListBehavior), new PropertyMetadata(null, OnDoubleClickCommandChanged));

    /// <summary>Turns drag-and-drop reordering of a list bound to the drive list on.</summary>
    public static readonly DependencyProperty ReorderProperty = DependencyProperty.RegisterAttached(
        "Reorder", typeof(bool), typeof(DriveListBehavior), new PropertyMetadata(false, OnReorderChanged));

    /// <summary>Copies the ListBox's extended selection into its drive list view model.</summary>
    public static readonly DependencyProperty TrackSelectionProperty = DependencyProperty.RegisterAttached(
        "TrackSelection", typeof(bool), typeof(DriveListBehavior), new PropertyMetadata(false, OnTrackSelectionChanged));

    /// <summary>Opens the button's context menu below it when the button is clicked.</summary>
    public static readonly DependencyProperty OpensMenuProperty = DependencyProperty.RegisterAttached(
        "OpensMenu", typeof(bool), typeof(DriveListBehavior), new PropertyMetadata(false, OnOpensMenuChanged));

    private static readonly DependencyProperty DragStartProperty = DependencyProperty.RegisterAttached(
        "DragStart", typeof(Point?), typeof(DriveListBehavior), new PropertyMetadata(null));

    private static readonly DependencyProperty AdornerProperty = DependencyProperty.RegisterAttached(
        "Adorner", typeof(InsertionAdorner), typeof(DriveListBehavior), new PropertyMetadata(null));

    /// <summary>Gets the double-click command.</summary>
    /// <param name="element">The list.</param>
    /// <returns>The command.</returns>
    public static ICommand? GetDoubleClickCommand(DependencyObject element) => (ICommand?)element.GetValue(DoubleClickCommandProperty);

    /// <summary>Sets the double-click command.</summary>
    /// <param name="element">The list.</param>
    /// <param name="value">The command.</param>
    public static void SetDoubleClickCommand(DependencyObject element, ICommand? value) => element.SetValue(DoubleClickCommandProperty, value);

    /// <summary>Gets whether reordering is on.</summary>
    /// <param name="element">The list.</param>
    /// <returns>The value.</returns>
    public static bool GetReorder(DependencyObject element) => (bool)element.GetValue(ReorderProperty);

    /// <summary>Sets whether reordering is on.</summary>
    /// <param name="element">The list.</param>
    /// <param name="value">The value.</param>
    public static void SetReorder(DependencyObject element, bool value) => element.SetValue(ReorderProperty, value);

    public static bool GetTrackSelection(DependencyObject element) => (bool)element.GetValue(TrackSelectionProperty);

    public static void SetTrackSelection(DependencyObject element, bool value) => element.SetValue(TrackSelectionProperty, value);

    private static void OnTrackSelectionChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ListBox list)
            return;

        list.SelectionChanged -= OnSelectionChanged;
        if (e.NewValue is true)
            list.SelectionChanged += OnSelectionChanged;
    }

    private static void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox { DataContext: DriveListViewModel viewModel } list)
            viewModel.SetSelectedRows([.. list.SelectedItems.OfType<DriveRowViewModel>()]);
    }

    /// <summary>Gets whether the button opens its menu.</summary>
    /// <param name="element">The button.</param>
    /// <returns>The value.</returns>
    public static bool GetOpensMenu(DependencyObject element) => (bool)element.GetValue(OpensMenuProperty);

    /// <summary>Sets whether the button opens its menu.</summary>
    /// <param name="element">The button.</param>
    /// <param name="value">The value.</param>
    public static void SetOpensMenu(DependencyObject element, bool value) => element.SetValue(OpensMenuProperty, value);

    /// <summary>The position a row is dropped at: before the row under the pointer when the pointer is in its upper half, after it otherwise.</summary>
    /// <param name="itemTop">The top of the row under the pointer.</param>
    /// <param name="itemHeight">Its height.</param>
    /// <param name="pointerY">The pointer's position.</param>
    /// <param name="itemIndex">The row's index.</param>
    /// <returns>The insertion index (0 to the number of rows).</returns>
    public static int GetInsertionIndex(double itemTop, double itemHeight, double pointerY, int itemIndex) =>
        pointerY < itemTop + (itemHeight / 2) ? itemIndex : itemIndex + 1;

    private static void OnDoubleClickCommandChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ListBox list)
        {
            return;
        }

        list.PreviewMouseDown -= OnRowDoubleClick;
        if (e.NewValue is not null)
        {
            list.PreviewMouseDown += OnRowDoubleClick;
        }
    }

    private static void OnRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var list = (ListBox)sender;
        if (e.ChangedButton != MouseButton.Left || e.ClickCount != 2
            || e.OriginalSource is not DependencyObject source || FindAncestor<ButtonBase>(source) is not null)
        {
            return;
        }

        if (ItemsControl.ContainerFromElement(list, source) is ListBoxItem { DataContext: { } row }
            && GetDoubleClickCommand(list) is { } command && command.CanExecute(row))
        {
            command.Execute(row);
            e.Handled = true;
        }
    }

    private static void OnReorderChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ListBox list)
        {
            return;
        }

        list.PreviewMouseLeftButtonDown -= OnPreviewMouseDown;
        list.PreviewMouseMove -= OnPreviewMouseMove;
        list.DragOver -= OnDragOver;
        list.DragLeave -= OnDragLeave;
        list.Drop -= OnDrop;
        list.AllowDrop = e.NewValue is true;
        if (e.NewValue is true)
        {
            list.PreviewMouseLeftButtonDown += OnPreviewMouseDown;
            list.PreviewMouseMove += OnPreviewMouseMove;
            list.DragOver += OnDragOver;
            list.DragLeave += OnDragLeave;
            list.Drop += OnDrop;
        }
    }

    private static void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        var list = (ListBox)sender;
        bool onRow = e.OriginalSource is DependencyObject source && FindAncestor<ButtonBase>(source) is null
            && ItemsControl.ContainerFromElement(list, source) is ListBoxItem;
        list.SetValue(DragStartProperty, onRow ? e.GetPosition(list) : null);
    }

    private static void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        var list = (ListBox)sender;
        if (e.LeftButton != MouseButtonState.Pressed || list.GetValue(DragStartProperty) is not Point start
            || list.DataContext is not DriveListViewModel { CanReorder: true })
        {
            return;
        }

        Point position = e.GetPosition(list);
        if (Math.Abs(position.X - start.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(position.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        list.SetValue(DragStartProperty, null);
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(list, source) is ListBoxItem { DataContext: DriveRowViewModel row })
        {
            DragDrop.DoDragDrop(list, new DataObject(typeof(DriveRowViewModel), row), DragDropEffects.Move);
            RemoveAdorner(list);
        }
    }

    private static void OnDragOver(object sender, DragEventArgs e)
    {
        var list = (ListBox)sender;
        if (!e.Data.GetDataPresent(typeof(DriveRowViewModel)) || !TryGetInsertion(list, e, out int index, out double lineY))
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        e.Effects = DragDropEffects.Move;
        ShowAdorner(list, lineY);
        e.Handled = true;
        _ = index;
    }

    private static void OnDragLeave(object sender, DragEventArgs e) => RemoveAdorner((ListBox)sender);

    private static async void OnDrop(object sender, DragEventArgs e)
    {
        var list = (ListBox)sender;
        RemoveAdorner(list);
        if (e.Data.GetData(typeof(DriveRowViewModel)) is not DriveRowViewModel row || list.DataContext is not DriveListViewModel model
            || !TryGetInsertion(list, e, out int index, out _))
        {
            return;
        }

        e.Handled = true;
        try
        {
            await model.MoveRowAsync(row, index).ConfigureAwait(true);
        }
        catch (InvalidOperationException exception)
        {
            // The list changed under the drag (a drive was removed); the next change brings the engine's order back.
            System.Diagnostics.Trace.TraceWarning("The dragged drive could not be moved: {0}", exception.Message);
        }
    }

    private static bool TryGetInsertion(ListBox list, DragEventArgs e, out int index, out double lineY)
    {
        index = list.Items.Count;
        lineY = 0;
        Point pointer = e.GetPosition(list);
        for (int i = 0; i < list.Items.Count; i++)
        {
            if (list.ItemContainerGenerator.ContainerFromIndex(i) is not ListBoxItem item || !item.IsVisible)
            {
                continue;
            }

            Point top = item.TranslatePoint(new Point(0, 0), list);
            double height = item.ActualHeight;
            if (pointer.Y <= top.Y + height || i == list.Items.Count - 1)
            {
                index = GetInsertionIndex(top.Y, height, pointer.Y, i);
                lineY = index == i ? top.Y - 3 : top.Y + height + 3;
                return true;
            }
        }

        return list.Items.Count > 0;
    }

    private static void ShowAdorner(ListBox list, double y)
    {
        if (AdornerLayer.GetAdornerLayer(list) is not { } layer)
        {
            return;
        }

        if (list.GetValue(AdornerProperty) is not InsertionAdorner adorner)
        {
            adorner = new InsertionAdorner(list);
            layer.Add(adorner);
            list.SetValue(AdornerProperty, adorner);
        }

        adorner.LineY = y;
    }

    private static void RemoveAdorner(ListBox list)
    {
        if (list.GetValue(AdornerProperty) is InsertionAdorner adorner)
        {
            AdornerLayer.GetAdornerLayer(list)?.Remove(adorner);
            list.SetValue(AdornerProperty, null);
        }
    }

    private static void OnOpensMenuChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ButtonBase button)
        {
            return;
        }

        button.Click -= OnMenuButtonClick;
        if (e.NewValue is true)
        {
            button.Click += OnMenuButtonClick;
        }
    }

    private static void OnMenuButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { ContextMenu: { } menu } button)
        {
            menu.PlacementTarget = button;
            menu.Placement = PlacementMode.Bottom;
            menu.DataContext = button.DataContext;
            menu.IsOpen = true;
        }
    }

    private static T? FindAncestor<T>(DependencyObject? element)
        where T : DependencyObject
    {
        while (element is not null)
        {
            if (element is T match)
            {
                return match;
            }

            element = element is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);
        }

        return null;
    }

    /// <summary>The insertion marker: a line across the list where the dragged row will land.</summary>
    private sealed class InsertionAdorner(UIElement element) : Adorner(element)
    {
        private double _lineY;

        public double LineY
        {
            get => _lineY;
            set
            {
                _lineY = value;
                InvalidateVisual();
            }
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            Brush brush = AdornedElement is FrameworkElement owner && owner.TryFindResource("Drivio.Brushes.Accent") is Brush accent
                ? accent
                : SystemColors.HighlightBrush;
            var pen = new Pen(brush, 2);
            double width = AdornedElement.RenderSize.Width;
            drawingContext.DrawLine(pen, new Point(8, _lineY), new Point(width - 8, _lineY));
            drawingContext.DrawEllipse(brush, null, new Point(8, _lineY), 3, 3);
        }
    }
}

/// <summary>Moves the keyboard focus to the first input of the drive form when the form asks for it (a tile was chosen, DRV-002).</summary>
internal static class FormFocus
{
    /// <summary>Marks the element whose first focusable input receives the focus; set to the form's view model.</summary>
    public static readonly DependencyProperty FormProperty = DependencyProperty.RegisterAttached(
        "Form", typeof(DriveFormViewModel), typeof(FormFocus), new PropertyMetadata(null, OnFormChanged));

    /// <summary>Gets the form.</summary>
    /// <param name="element">The element.</param>
    /// <returns>The form.</returns>
    public static DriveFormViewModel? GetForm(DependencyObject element) => (DriveFormViewModel?)element.GetValue(FormProperty);

    /// <summary>Sets the form.</summary>
    /// <param name="element">The element.</param>
    /// <param name="value">The form.</param>
    public static void SetForm(DependencyObject element, DriveFormViewModel? value) => element.SetValue(FormProperty, value);

    private static void OnFormChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
        {
            return;
        }

        if (e.OldValue is DriveFormViewModel old)
        {
            WeakEventManager<DriveFormViewModel, EventArgs>.RemoveHandler(old, nameof(DriveFormViewModel.FocusFirstFieldRequested), Handler(element));
        }

        if (e.NewValue is DriveFormViewModel form)
        {
            WeakEventManager<DriveFormViewModel, EventArgs>.AddHandler(form, nameof(DriveFormViewModel.FocusFirstFieldRequested), Handler(element));
        }
    }

    private static readonly DependencyProperty HandlerProperty = DependencyProperty.RegisterAttached(
        "Handler", typeof(EventHandler<EventArgs>), typeof(FormFocus), new PropertyMetadata(null));

    private static EventHandler<EventArgs> Handler(FrameworkElement element)
    {
        if (element.GetValue(HandlerProperty) is EventHandler<EventArgs> existing)
        {
            return existing;
        }

        EventHandler<EventArgs> handler = (_, _) => element.Dispatcher.BeginInvoke(() => FocusFirst(element), System.Windows.Threading.DispatcherPriority.Input);
        element.SetValue(HandlerProperty, handler);
        return handler;
    }

    private static void FocusFirst(DependencyObject root)
    {
        if (FindFirstInput(root) is { } input)
        {
            input.Focus();
        }
    }

    private static UIElement? FindFirstInput(DependencyObject element)
    {
        int count = VisualTreeHelper.GetChildrenCount(element);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(element, i);
            if (child is UIElement { IsVisible: true, IsEnabled: true, Focusable: true } input && child is TextBoxBase or PasswordBox or ComboBox)
            {
                return input;
            }

            if (FindFirstInput(child) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
