using System.Windows;
using System.Windows.Controls;

namespace Drivio.App.Shell;

/// <summary>
/// <c>shell:PasswordBoxAssist.Password="{Binding Pin, Mode=TwoWay}"</c>: binds a password box's content to a
/// view-model property (the box itself does not expose a bindable property). The value is confidential and
/// never logged.
/// </summary>
/// <remarks>
/// What the user types is observed for every password box that has a value for <see cref="PasswordProperty"/>
/// (a binding, a template value or a local value), from the box's first change on. Subscribing only when the
/// bound value first changed missed the usual case: a model whose password starts empty gives the property its
/// default value, which raises no change, so the box never told the model what was typed.
/// </remarks>
internal static class PasswordBoxAssist
{
    /// <summary>The bound password.</summary>
    public static readonly DependencyProperty PasswordProperty = DependencyProperty.RegisterAttached(
        "Password",
        typeof(string),
        typeof(PasswordBoxAssist),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnPasswordChanged));

    /// <summary>
    /// <c>shell:PasswordBoxAssist.NamesRevealedText="True"</c> (the show-password style): the box's template shows the
    /// password in a text box of its own while it is revealed; that text box takes the box's accessible name and help
    /// text, so that a screen reader names the field by its label in both states.
    /// </summary>
    public static readonly DependencyProperty NamesRevealedTextProperty = DependencyProperty.RegisterAttached(
        "NamesRevealedText", typeof(bool), typeof(PasswordBoxAssist), new PropertyMetadata(false, OnNamesRevealedTextChanged));

    /// <summary>The name of the text box of the kit's show-password template.</summary>
    internal const string RevealedPartName = "RevealedPassword";

    private static readonly DependencyProperty IsUpdatingProperty = DependencyProperty.RegisterAttached(
        "IsUpdating", typeof(bool), typeof(PasswordBoxAssist), new PropertyMetadata(false));

    static PasswordBoxAssist()
    {
        EventManager.RegisterClassHandler(typeof(PasswordBox), PasswordBox.PasswordChangedEvent, new RoutedEventHandler(OnBoxPasswordChanged));
    }

    /// <summary>Gets the bound password.</summary>
    /// <param name="element">The password box.</param>
    /// <returns>The password.</returns>
    public static string GetPassword(DependencyObject element) => (string)element.GetValue(PasswordProperty);

    /// <summary>Sets the bound password.</summary>
    /// <param name="element">The password box.</param>
    /// <param name="value">The password.</param>
    public static void SetPassword(DependencyObject element, string value) => element.SetValue(PasswordProperty, value);

    /// <summary>Gets whether the revealed text takes the box's accessible name.</summary>
    /// <param name="element">The password box.</param>
    /// <returns>The value.</returns>
    public static bool GetNamesRevealedText(DependencyObject element) => (bool)element.GetValue(NamesRevealedTextProperty);

    /// <summary>Sets whether the revealed text takes the box's accessible name.</summary>
    /// <param name="element">The password box.</param>
    /// <param name="value">The value.</param>
    public static void SetNamesRevealedText(DependencyObject element, bool value) => element.SetValue(NamesRevealedTextProperty, value);

    private static void OnNamesRevealedTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not PasswordBox box)
        {
            return;
        }

        box.Loaded -= OnRevealBoxLoaded;
        if (e.NewValue is true)
        {
            box.Loaded += OnRevealBoxLoaded;
            if (box.IsLoaded)
            {
                NameRevealedText(box);
            }
        }
    }

    private static void OnRevealBoxLoaded(object sender, RoutedEventArgs e) => NameRevealedText((PasswordBox)sender);

    private static void NameRevealedText(PasswordBox box)
    {
        box.ApplyTemplate();
        if (box.Template?.FindName(RevealedPartName, box) is not TextBox revealed)
        {
            return;
        }

        foreach (DependencyProperty property in new[] { System.Windows.Automation.AutomationProperties.NameProperty, System.Windows.Automation.AutomationProperties.HelpTextProperty })
        {
            revealed.SetBinding(property, new System.Windows.Data.Binding { Path = new PropertyPath(property), Source = box, Mode = System.Windows.Data.BindingMode.OneWay });
        }
    }

    private static void OnPasswordChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not PasswordBox box || (bool)box.GetValue(IsUpdatingProperty))
        {
            return;
        }

        string value = e.NewValue as string ?? string.Empty;
        if (string.Equals(box.Password, value, StringComparison.Ordinal))
        {
            return;
        }

        box.SetValue(IsUpdatingProperty, true);
        try
        {
            box.Password = value;
        }
        finally
        {
            box.SetValue(IsUpdatingProperty, false);
        }
    }

    private static void OnBoxPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not PasswordBox box
            || !ReferenceEquals(e.OriginalSource, box)
            || (bool)box.GetValue(IsUpdatingProperty)
            || DependencyPropertyHelper.GetValueSource(box, PasswordProperty).BaseValueSource == BaseValueSource.Default)
        {
            return;
        }

        box.SetValue(IsUpdatingProperty, true);
        try
        {
            // The current value, so that a binding (also one set by a template) stays in force and carries the
            // text to its source.
            box.SetCurrentValue(PasswordProperty, box.Password);
        }
        finally
        {
            box.SetValue(IsUpdatingProperty, false);
        }
    }
}
