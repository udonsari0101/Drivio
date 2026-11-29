using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Drivio.App.Lock;

/// <summary>
/// Attached behaviour of a PIN box: <c>lock:PinInput.Pin="{Binding Pin}"</c> binds the box's content both ways,
/// <c>lock:PinInput.IsDigitsOnly="True"</c> ignores every typed or pasted character other than 0-9 and switches
/// the input method off, and <c>lock:PinInput.FocusWhenVisible="True"</c> moves the keyboard focus into the box
/// whenever it becomes visible and enabled. The PIN is confidential and never logged.
/// </summary>
internal static class PinInput
{
    /// <summary>
    /// The bound PIN (or password). The default is <see langword="null"/>, so that the first value a binding
    /// delivers - an empty text included - attaches the box.
    /// </summary>
    public static readonly DependencyProperty PinProperty = DependencyProperty.RegisterAttached(
        "Pin",
        typeof(string),
        typeof(PinInput),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnPinChanged));

    /// <summary>Whether only digits can be entered.</summary>
    public static readonly DependencyProperty IsDigitsOnlyProperty = DependencyProperty.RegisterAttached(
        "IsDigitsOnly", typeof(bool), typeof(PinInput), new PropertyMetadata(false, OnIsDigitsOnlyChanged));

    /// <summary>Whether the box takes the focus when it becomes visible or enabled.</summary>
    public static readonly DependencyProperty FocusWhenVisibleProperty = DependencyProperty.RegisterAttached(
        "FocusWhenVisible", typeof(bool), typeof(PinInput), new PropertyMetadata(false, OnFocusWhenVisibleChanged));

    private static readonly DependencyProperty IsUpdatingProperty = DependencyProperty.RegisterAttached(
        "IsUpdating", typeof(bool), typeof(PinInput), new PropertyMetadata(false));

    private static readonly DependencyProperty IsHookedProperty = DependencyProperty.RegisterAttached(
        "IsHooked", typeof(bool), typeof(PinInput), new PropertyMetadata(false));

    /// <summary>Gets the bound PIN.</summary>
    /// <param name="element">The box.</param>
    /// <returns>The PIN.</returns>
    public static string GetPin(DependencyObject element) => element.GetValue(PinProperty) as string ?? string.Empty;

    /// <summary>Sets the bound PIN.</summary>
    /// <param name="element">The box.</param>
    /// <param name="value">The PIN.</param>
    public static void SetPin(DependencyObject element, string value) => element.SetValue(PinProperty, value);

    /// <summary>Gets the digits-only switch.</summary>
    /// <param name="element">The box.</param>
    /// <returns>The value.</returns>
    public static bool GetIsDigitsOnly(DependencyObject element) => (bool)element.GetValue(IsDigitsOnlyProperty);

    /// <summary>Sets the digits-only switch.</summary>
    /// <param name="element">The box.</param>
    /// <param name="value">The value.</param>
    public static void SetIsDigitsOnly(DependencyObject element, bool value) => element.SetValue(IsDigitsOnlyProperty, value);

    /// <summary>Gets the focus switch.</summary>
    /// <param name="element">The box.</param>
    /// <returns>The value.</returns>
    public static bool GetFocusWhenVisible(DependencyObject element) => (bool)element.GetValue(FocusWhenVisibleProperty);

    /// <summary>Sets the focus switch.</summary>
    /// <param name="element">The box.</param>
    /// <param name="value">The value.</param>
    public static void SetFocusWhenVisible(DependencyObject element, bool value) => element.SetValue(FocusWhenVisibleProperty, value);

    /// <summary>Tells whether a typed or pasted text may go into a PIN box: digits only.</summary>
    /// <param name="text">The text.</param>
    /// <returns><see langword="true"/> when every character is a digit 0-9.</returns>
    public static bool IsDigits(string? text) => !string.IsNullOrEmpty(text) && text.All(char.IsAsciiDigit);

    private static void OnPinChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not PasswordBox box)
        {
            return;
        }

        Hook(box);
        string value = e.NewValue as string ?? string.Empty;
        if (!(bool)box.GetValue(IsUpdatingProperty) && box.Password != value)
        {
            box.Password = value;
        }
    }

    private static void OnIsDigitsOnlyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not PasswordBox box)
        {
            return;
        }

        Hook(box);
        InputMethod.SetIsInputMethodEnabled(box, !(bool)e.NewValue);
    }

    private static void OnFocusWhenVisibleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement element)
        {
            return;
        }

        element.IsVisibleChanged -= OnVisibilityOrEnabledChanged;
        element.IsEnabledChanged -= OnVisibilityOrEnabledChanged;
        if ((bool)e.NewValue)
        {
            element.IsVisibleChanged += OnVisibilityOrEnabledChanged;
            element.IsEnabledChanged += OnVisibilityOrEnabledChanged;
        }
    }

    private static void OnVisibilityOrEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is UIElement { IsVisible: true, IsEnabled: true } element)
        {
            element.Dispatcher.BeginInvoke(DispatcherPriority.Input, () => element.Focus());
        }
    }

    private static void Hook(PasswordBox box)
    {
        if ((bool)box.GetValue(IsHookedProperty))
        {
            return;
        }

        box.SetValue(IsHookedProperty, true);
        box.PasswordChanged += OnBoxPasswordChanged;
        box.PreviewTextInput += OnPreviewTextInput;
        DataObject.AddPastingHandler(box, OnPasting);
    }

    private static void OnBoxPasswordChanged(object sender, RoutedEventArgs e)
    {
        var box = (PasswordBox)sender;
        box.SetValue(IsUpdatingProperty, true);
        try
        {
            SetPin(box, box.Password);
        }
        finally
        {
            box.SetValue(IsUpdatingProperty, false);
        }
    }

    private static void OnPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (sender is PasswordBox box && GetIsDigitsOnly(box) && !IsDigits(e.Text))
        {
            e.Handled = true;
        }
    }

    private static void OnPasting(object sender, DataObjectPastingEventArgs e)
    {
        if (sender is PasswordBox box && GetIsDigitsOnly(box)
            && (!e.DataObject.GetDataPresent(typeof(string)) || !IsDigits(e.DataObject.GetData(typeof(string)) as string)))
        {
            e.CancelCommand();
        }
    }
}
