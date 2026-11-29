using System.Windows;
using System.Windows.Controls;

namespace Drivio.App.Settings;

/// <summary>
/// The category list beside the settings form (docs/UI.md, "Settings"): choosing a category scrolls the form to
/// that section; scrolling the form selects the category whose section is at the top. Set
/// <c>settings:SettingsIndex.Viewer="{Binding ElementName=Scroll}"</c> on the list; its items are the page's
/// <see cref="SettingsSection"/>s, and each section of the form carries <see cref="SectionScroll"/>'s name.
/// </summary>
internal static class SettingsIndex
{
    /// <summary>The scroll viewer of the form the list belongs to.</summary>
    public static readonly DependencyProperty ViewerProperty = DependencyProperty.RegisterAttached(
        "Viewer", typeof(ScrollViewer), typeof(SettingsIndex), new PropertyMetadata(null, OnViewerChanged));

    private static readonly DependencyProperty LinkProperty = DependencyProperty.RegisterAttached(
        "Link", typeof(Link), typeof(SettingsIndex), new PropertyMetadata(null));

    /// <summary>Gets the scroll viewer.</summary>
    /// <param name="element">The list.</param>
    /// <returns>The scroll viewer.</returns>
    public static ScrollViewer? GetViewer(DependencyObject element) => (ScrollViewer?)element.GetValue(ViewerProperty);

    /// <summary>Sets the scroll viewer.</summary>
    /// <param name="element">The list.</param>
    /// <param name="value">The scroll viewer.</param>
    public static void SetViewer(DependencyObject element, ScrollViewer? value) => element.SetValue(ViewerProperty, value);

    /// <summary>
    /// The section the form shows at its top: the last one whose top is at most <paramref name="slack"/> below the
    /// top of the view. At the end of the scroll range the current section stays chosen while its top is in view
    /// (the last sections cannot reach the top).
    /// </summary>
    /// <param name="tops">The sections' tops relative to the top of the view, in page order.</param>
    /// <param name="current">The index of the section chosen now; -1 for none.</param>
    /// <param name="viewportHeight">The height of the view.</param>
    /// <param name="atEnd">True when the view is scrolled to the end.</param>
    /// <param name="slack">How far below the top a section's top may be and still count as at the top.</param>
    /// <returns>The index of the section to choose; -1 when there are no sections.</returns>
    public static int Choose(IReadOnlyList<double> tops, int current, double viewportHeight, bool atEnd, double slack = 24)
    {
        ArgumentNullException.ThrowIfNull(tops);
        if (tops.Count == 0)
        {
            return -1;
        }

        if (atEnd && current >= 0 && current < tops.Count && tops[current] >= -1 && tops[current] < viewportHeight)
        {
            return current;
        }

        int chosen = 0;
        for (int index = 0; index < tops.Count; index++)
        {
            if (!double.IsNaN(tops[index]) && tops[index] <= slack)
            {
                chosen = index;
            }
        }

        return chosen;
    }

    private static void OnViewerChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ListBox list)
        {
            return;
        }

        (list.GetValue(LinkProperty) as Link)?.Detach();
        list.ClearValue(LinkProperty);
        if (e.NewValue is ScrollViewer viewer)
        {
            list.SetValue(LinkProperty, new Link(list, viewer));
        }
    }

    /// <summary>The two-way link between one list and one form.</summary>
    private sealed class Link
    {
        private readonly ListBox _list;
        private readonly ScrollViewer _viewer;
        private bool _syncing;

        public Link(ListBox list, ScrollViewer viewer)
        {
            _list = list;
            _viewer = viewer;
            _list.SelectionChanged += OnSelectionChanged;
            _list.PreviewKeyDown += OnListKeyDown;
            _viewer.ScrollChanged += OnScrollChanged;
            if (_viewer.IsLoaded)
            {
                SelectInitial();
            }
            else
            {
                _viewer.Loaded += OnViewerLoaded;
            }
        }

        public void Detach()
        {
            _list.SelectionChanged -= OnSelectionChanged;
            _list.PreviewKeyDown -= OnListKeyDown;
            _viewer.ScrollChanged -= OnScrollChanged;
            _viewer.Loaded -= OnViewerLoaded;
        }

        /// <summary>
        /// Tab (or Enter) from the category list goes into the chosen category's section, not to the first section
        /// of the form: focusing the General section's first control would scroll back to the top and choose General
        /// again, so a keyboard user could never reach Proxy or Diagnostics from the list.
        /// </summary>
        private void OnListKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            bool forward = e.Key == System.Windows.Input.Key.Tab && System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.None;
            bool enter = e.Key == System.Windows.Input.Key.Enter && System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.None;
            if ((forward || enter) && FocusSection(_list.SelectedItem as SettingsSection))
            {
                e.Handled = true;
            }
        }

        /// <summary>Moves the keyboard focus to the first control of a section of the form.</summary>
        /// <param name="section">The section.</param>
        /// <returns><see langword="true"/> when the focus moved.</returns>
        internal bool FocusSection(SettingsSection? section)
        {
            if (section is null || SectionScroll.Find(_viewer, section.Name) is not FrameworkElement { IsVisible: true } element)
            {
                return false;
            }

            return element.MoveFocus(new System.Windows.Input.TraversalRequest(System.Windows.Input.FocusNavigationDirection.First))
                && element.IsKeyboardFocusWithin;
        }

        private void OnViewerLoaded(object sender, RoutedEventArgs e)
        {
            _viewer.Loaded -= OnViewerLoaded;
            SelectInitial();
        }

        // The section the page was opened for (SectionScroll brings it into view), otherwise the first.
        private void SelectInitial()
        {
            string? target = SectionScroll.GetTarget(_viewer);
            object? section = _list.Items.OfType<SettingsSection>().FirstOrDefault(item => string.Equals(item.Name, target, StringComparison.Ordinal))
                ?? _list.Items.OfType<SettingsSection>().FirstOrDefault();
            Select(section);
        }

        private void Select(object? section)
        {
            if (ReferenceEquals(_list.SelectedItem, section))
            {
                return;
            }

            _syncing = true;
            try
            {
                _list.SelectedItem = section;
            }
            finally
            {
                _syncing = false;
            }
        }

        private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_syncing || _list.SelectedItem is not SettingsSection section)
            {
                return;
            }

            if (SectionScroll.Find(_viewer, section.Name) is FrameworkElement element && element.IsVisible)
            {
                Point offset = element.TransformToAncestor(_viewer).Transform(new Point(0, 0));
                double target = Math.Clamp(_viewer.VerticalOffset + offset.Y - _viewer.Padding.Top, 0, _viewer.ScrollableHeight);
                _viewer.ScrollToVerticalOffset(target);
            }
        }

        private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (e.VerticalChange == 0 || !ReferenceEquals(e.OriginalSource, _viewer))
            {
                return;
            }

            var sections = _list.Items.OfType<SettingsSection>().Where(section => section.IsShown).ToList();
            var tops = new List<double>(sections.Count);
            foreach (SettingsSection section in sections)
            {
                tops.Add(SectionScroll.Find(_viewer, section.Name) is FrameworkElement { IsVisible: true } element
                    ? element.TransformToAncestor(_viewer).Transform(new Point(0, 0)).Y - _viewer.Padding.Top
                    : double.NaN);
            }

            int current = _list.SelectedItem is SettingsSection selected ? sections.IndexOf(selected) : -1;
            bool atEnd = _viewer.VerticalOffset >= _viewer.ScrollableHeight - 1;
            int chosen = Choose(tops, current, _viewer.ViewportHeight, atEnd);
            if (chosen >= 0)
            {
                Select(sections[chosen]);
            }
        }
    }
}
