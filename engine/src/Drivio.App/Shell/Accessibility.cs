using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Drivio.App.Shell;

/// <summary>How a live region is announced (<see cref="LiveRegion"/>).</summary>
public enum LiveRegionMode
{
    /// <summary>Not a live region.</summary>
    Off = 0,

    /// <summary>Announced when the reader is idle (status lines, results).</summary>
    Polite = 1,

    /// <summary>Announced at once (errors).</summary>
    Assertive = 2,
}

/// <summary>
/// A live region that is really announced. WPF reads <see cref="AutomationProperties.LiveSettingProperty"/> but a
/// screen reader hears a change only when the element's automation peer raises
/// <see cref="AutomationEvents.LiveRegionChanged"/>, which nothing does by itself. Set
/// <c>shell:LiveRegion.Mode="Polite"</c> (or <c>Assertive</c> for errors) on a TextBlock or a ContentControl (a link
/// whose caption changes): it sets the live setting and raises the event whenever the text or the content changes
/// while the element is shown.
/// </summary>
public static class LiveRegion
{
    /// <summary>The announcement mode.</summary>
    public static readonly DependencyProperty ModeProperty = DependencyProperty.RegisterAttached(
        "Mode", typeof(LiveRegionMode), typeof(LiveRegion), new FrameworkPropertyMetadata(LiveRegionMode.Off, OnModeChanged));

    private static readonly DependencyPropertyDescriptor TextDescriptor =
        DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock));

    private static readonly DependencyPropertyDescriptor ContentDescriptor =
        DependencyPropertyDescriptor.FromProperty(ContentControl.ContentProperty, typeof(ContentControl));

    /// <summary>Gets the mode.</summary>
    /// <param name="element">The element.</param>
    /// <returns>The mode.</returns>
    public static LiveRegionMode GetMode(DependencyObject element) => (LiveRegionMode)element.GetValue(ModeProperty);

    /// <summary>Sets the mode.</summary>
    /// <param name="element">The element.</param>
    /// <param name="value">The mode.</param>
    public static void SetMode(DependencyObject element, LiveRegionMode value) => element.SetValue(ModeProperty, value);

    /// <summary>Raises the live-region event of an element (when a reader listens).</summary>
    /// <param name="element">The element.</param>
    /// <returns><see langword="true"/> when the event was raised.</returns>
    internal static bool Announce(UIElement element)
    {
        if (!element.IsVisible || !AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
        {
            return false;
        }

        AutomationPeer? peer = UIElementAutomationPeer.FromElement(element) ?? UIElementAutomationPeer.CreatePeerForElement(element);
        if (peer is null)
        {
            return false;
        }

        peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        return true;
    }

    private static void OnModeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
        {
            return;
        }

        var mode = (LiveRegionMode)e.NewValue;
        AutomationProperties.SetLiveSetting(element, mode switch
        {
            LiveRegionMode.Polite => AutomationLiveSetting.Polite,
            LiveRegionMode.Assertive => AutomationLiveSetting.Assertive,
            _ => AutomationLiveSetting.Off,
        });

        DependencyPropertyDescriptor? descriptor = element switch
        {
            TextBlock => TextDescriptor,
            ContentControl => ContentDescriptor,
            _ => null,
        };
        if (descriptor is null)
        {
            return;
        }

        element.Loaded -= OnLoaded;
        element.Unloaded -= OnUnloaded;
        descriptor.RemoveValueChanged(element, OnValueChanged);
        if (mode == LiveRegionMode.Off)
        {
            return;
        }

        // Only while loaded: the descriptor holds the element strongly until it is removed again.
        element.Loaded += OnLoaded;
        element.Unloaded += OnUnloaded;
        if (element.IsLoaded)
        {
            descriptor.AddValueChanged(element, OnValueChanged);
        }
    }

    private static void OnLoaded(object sender, RoutedEventArgs e)
    {
        DependencyPropertyDescriptor descriptor = sender is TextBlock ? TextDescriptor : ContentDescriptor;
        descriptor.RemoveValueChanged(sender, OnValueChanged);
        descriptor.AddValueChanged(sender, OnValueChanged);
    }

    private static void OnUnloaded(object sender, RoutedEventArgs e) =>
        (sender is TextBlock ? TextDescriptor : ContentDescriptor).RemoveValueChanged(sender, OnValueChanged);

    private static void OnValueChanged(object? sender, EventArgs e)
    {
        if (sender is UIElement element && GetMode(element) != LiveRegionMode.Off)
        {
            // After the layout, so that the reader reads the new text (and a line that just appeared is shown).
            element.Dispatcher.BeginInvoke(() => Announce(element), DispatcherPriority.Background);
        }
    }
}

/// <summary>
/// Where the keyboard focus goes when a page opens in place of the Drives content (docs/UI.md: keyboard users land
/// in the page, not nowhere). Mark the element that should take it with <c>shell:PageFocus.IsInitial="True"</c>: a
/// list gets the focus on its selected item (or on itself), any other element on its first control in the tab order.
/// A page without a mark starts at its first control. The page host (<see cref="PageHost"/>) applies it when its
/// page appears, unless the focus is already inside the page.
/// </summary>
public static class PageFocus
{
    /// <summary>True for the element that takes the focus when its page opens.</summary>
    public static readonly DependencyProperty IsInitialProperty = DependencyProperty.RegisterAttached(
        "IsInitial", typeof(bool), typeof(PageFocus), new FrameworkPropertyMetadata(false));

    /// <summary>Gets whether the element takes the focus when its page opens.</summary>
    /// <param name="element">The element.</param>
    /// <returns>True when it does.</returns>
    public static bool GetIsInitial(DependencyObject element) => (bool)element.GetValue(IsInitialProperty);

    /// <summary>Sets whether the element takes the focus when its page opens.</summary>
    /// <param name="element">The element.</param>
    /// <param name="value">True when it does.</param>
    public static void SetIsInitial(DependencyObject element, bool value) => element.SetValue(IsInitialProperty, value);

    /// <summary>Moves the keyboard focus into a page that just appeared (see <see cref="PageFocus"/>).</summary>
    /// <param name="page">The page's host.</param>
    /// <returns><see langword="true"/> when the focus is inside the page afterwards.</returns>
    internal static bool FocusInitial(FrameworkElement page)
    {
        if (!page.IsVisible || page.IsKeyboardFocusWithin)
        {
            return page.IsKeyboardFocusWithin;
        }

        if (FindInitial(page) is { } initial && Focus(initial))
        {
            return true;
        }

        return page.MoveFocus(new TraversalRequest(FocusNavigationDirection.First)) && page.IsKeyboardFocusWithin;
    }

    /// <summary>Focuses an element: a list on its selected item or itself, a control itself, a panel its first control.</summary>
    /// <param name="element">The element.</param>
    /// <returns><see langword="true"/> when the focus moved into it.</returns>
    internal static bool Focus(FrameworkElement element)
    {
        if (element is Selector selector && selector.IsEnabled)
        {
            if (selector.SelectedItem is { } item && selector.ItemContainerGenerator.ContainerFromItem(item) is UIElement { IsVisible: true } container
                && Keyboard.Focus(container) == container)
            {
                return true;
            }

            if (selector is ListBox && selector.Items.Count > 0 && selector.ItemContainerGenerator.ContainerFromIndex(0) is UIElement { IsVisible: true, Focusable: true } first
                && Keyboard.Focus(first) == first)
            {
                return true;
            }
        }

        if (element is Control { Focusable: true, IsTabStop: true, IsEnabled: true } control && control.IsVisible)
        {
            return Keyboard.Focus(control) == control;
        }

        return element.MoveFocus(new TraversalRequest(FocusNavigationDirection.First)) && element.IsKeyboardFocusWithin;
    }

    /// <summary>
    /// True for a part that takes the place of its page for a while (the browser sign-in wait): when it appears, the
    /// keyboard focus moves into it (its <see cref="IsInitialProperty"/> element, or its first control); when it goes
    /// and the focus went with it, the focus returns into the page (<see cref="FocusInitial"/> of its page host).
    /// </summary>
    public static readonly DependencyProperty FocusOnShowProperty = DependencyProperty.RegisterAttached(
        "FocusOnShow", typeof(bool), typeof(PageFocus), new FrameworkPropertyMetadata(false, OnFocusOnShowChanged));

    /// <summary>Gets whether the part takes the focus when it appears.</summary>
    /// <param name="element">The element.</param>
    /// <returns>True when it does.</returns>
    public static bool GetFocusOnShow(DependencyObject element) => (bool)element.GetValue(FocusOnShowProperty);

    /// <summary>Sets whether the part takes the focus when it appears.</summary>
    /// <param name="element">The element.</param>
    /// <param name="value">True when it does.</param>
    public static void SetFocusOnShow(DependencyObject element, bool value) => element.SetValue(FocusOnShowProperty, value);

    private static void OnFocusOnShowChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
        {
            return;
        }

        element.IsVisibleChanged -= OnShowChanged;
        element.IsKeyboardFocusWithinChanged -= OnShownFocusChanged;
        if (e.NewValue is true)
        {
            element.IsVisibleChanged += OnShowChanged;
            element.IsKeyboardFocusWithinChanged += OnShownFocusChanged;
        }
    }

    private static void OnShowChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        var element = (FrameworkElement)sender;
        if (e.NewValue is not true)
        {
            return;
        }

        element.Dispatcher.BeginInvoke(
            () =>
            {
                // It appeared: the focus moves into it.
                if (element.IsVisible && !element.IsKeyboardFocusWithin && !(FindInitial(element) is { } initial && Focus(initial)))
                {
                    element.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
                }
            },
            DispatcherPriority.Input);
    }

    private static void OnShownFocusChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        var element = (FrameworkElement)sender;
        if (e.NewValue is true || element.IsVisible)
        {
            return;
        }

        // It went away with the focus (which fell to the window): the focus returns into the page.
        element.Dispatcher.BeginInvoke(
            () =>
            {
                if (!element.IsVisible && FindHost(element) is { IsKeyboardFocusWithin: false } host)
                {
                    FocusInitial(host);
                }
            },
            DispatcherPriority.Input);
    }

    private static PageHost? FindHost(DependencyObject element)
    {
        for (DependencyObject? current = element; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is PageHost host)
            {
                return host;
            }
        }

        return null;
    }

    private static FrameworkElement? FindInitial(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int index = 0; index < count; index++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, index);
            if (child is UIElement { IsVisible: false })
            {
                continue;
            }

            if (child is FrameworkElement element && GetIsInitial(element))
            {
                return element;
            }

            if (FindInitial(child) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
