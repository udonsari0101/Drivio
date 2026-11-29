using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using MahApps.Metro.Behaviors;
using Drivio.App.Localization;
using Drivio.Localization;

namespace Drivio.App.Shell;

/// <summary>
/// Makes the reveal button in MahApps' password template a click toggle. The template itself reveals only
/// while pressed; local visibility values keep the result after the click without copying the whole template.
/// </summary>
internal static class PasswordRevealToggle
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(PasswordRevealToggle), new PropertyMetadata(false, OnEnabledChanged));

    private static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached(
        "State", typeof(RevealState), typeof(PasswordRevealToggle), new PropertyMetadata(null));

    public static bool GetEnabled(DependencyObject element) => (bool)element.GetValue(EnabledProperty);

    public static void SetEnabled(DependencyObject element, bool enabled) => element.SetValue(EnabledProperty, enabled);

    /// <summary>Enables click-to-reveal on already loaded MahApps password templates in a dialog.</summary>
    internal static void EnableExistingRevealButtons(DependencyObject root)
    {
        if (root is PasswordBox box)
        {
            box.ApplyTemplate();
            if (box.Template?.FindName("PART_RevealButton", box) is Button)
            {
                SetEnabled(box, true);
            }
        }

        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            EnableExistingRevealButtons(VisualTreeHelper.GetChild(root, index));
        }
    }

    private static void OnEnabledChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        if (element is not PasswordBox box)
        {
            return;
        }

        box.Loaded -= OnLoaded;
        box.Unloaded -= OnUnloaded;
        box.DataContextChanged -= OnDataContextChanged;
        if (args.NewValue is true)
        {
            box.Loaded += OnLoaded;
            box.Unloaded += OnUnloaded;
            box.DataContextChanged += OnDataContextChanged;
            if (box.IsLoaded)
            {
                Connect(box);
            }
        }
        else
        {
            Disconnect(box);
        }
    }

    private static void OnLoaded(object sender, RoutedEventArgs args) => Connect((PasswordBox)sender);

    private static void OnUnloaded(object sender, RoutedEventArgs args) => Disconnect((PasswordBox)sender);

    private static void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (((PasswordBox)sender).GetValue(StateProperty) is RevealState state)
        {
            state.SetRevealed(false, moveFocus: false);
        }
    }

    private static void Connect(PasswordBox box)
    {
        box.ApplyTemplate();
        if (box.Template?.FindName("PART_RevealButton", box) is not Button button
            || box.Template.FindName("RevealedPassword", box) is not TextBox revealed
            || box.Template.FindName("PART_ContentHost", box) is not UIElement masked)
        {
            return;
        }

        if (box.GetValue(StateProperty) is RevealState current)
        {
            if (ReferenceEquals(current.Button, button))
            {
                return;
            }

            Disconnect(box);
        }

        var state = new RevealState(box, button, revealed, masked);
        box.SetValue(StateProperty, state);
        state.Connect();
    }

    private static void Disconnect(PasswordBox box)
    {
        if (box.GetValue(StateProperty) is RevealState state)
        {
            state.Disconnect();
            box.ClearValue(StateProperty);
        }
    }

    private sealed class RevealState(PasswordBox box, Button button, TextBox revealed, UIElement masked)
    {
        private readonly LocalizationSource _strings = LocalizationSource.Current;
        private bool _isRevealed;

        public Button Button => button;

        public void Connect()
        {
            // The template's TemplateBinding is one-way. A two-way binding to the same MahApps password value
            // keeps editing the visible text connected to the PasswordBox and its existing view-model bindings.
            revealed.SetBinding(TextBox.TextProperty, new Binding
            {
                Source = box,
                Path = new PropertyPath(PasswordBoxBindingBehavior.PasswordProperty),
                Mode = BindingMode.TwoWay,
                UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
            });
            button.Focusable = true;
            button.IsTabStop = true;
            button.Click += OnClick;
            revealed.TextChanged += OnRevealedTextChanged;
            box.PasswordChanged += OnPasswordChanged;
            box.IsEnabledChanged += OnIsEnabledChanged;
            box.IsVisibleChanged += OnIsVisibleChanged;
            _strings.Changed += OnStringsChanged;
            SetRevealed(false, moveFocus: false);
        }

        public void Disconnect()
        {
            SetRevealed(false, moveFocus: false);
            button.Click -= OnClick;
            revealed.TextChanged -= OnRevealedTextChanged;
            box.PasswordChanged -= OnPasswordChanged;
            box.IsEnabledChanged -= OnIsEnabledChanged;
            box.IsVisibleChanged -= OnIsVisibleChanged;
            _strings.Changed -= OnStringsChanged;
            BindingOperations.ClearBinding(revealed, TextBox.TextProperty);
            revealed.Text = string.Empty;
        }

        public void SetRevealed(bool value, bool moveFocus)
        {
            _isRevealed = value;
            masked.Visibility = value ? Visibility.Hidden : Visibility.Visible;
            revealed.Visibility = value ? Visibility.Visible : Visibility.Hidden;
            UpdateButtonLabel();
            if (moveFocus)
            {
                if (value)
                {
                    revealed.Focus();
                }
                else
                {
                    box.Focus();
                }
            }
        }

        private void OnClick(object sender, RoutedEventArgs args) => SetRevealed(!_isRevealed, moveFocus: true);

        private void OnRevealedTextChanged(object sender, TextChangedEventArgs args)
        {
            if (!_isRevealed || args.Changes.Count == 0)
            {
                return;
            }

            // MahApps mirrors the edit into PasswordBox.Password and then copies that box's selection back
            // to this text box. Restore the caret after that synchronization so insertion in the middle works.
            TextChange change = args.Changes.Last();
            int caret = change.Offset + change.AddedLength;
            revealed.Dispatcher.BeginInvoke(() =>
            {
                if (_isRevealed && revealed.IsLoaded)
                {
                    revealed.CaretIndex = Math.Clamp(caret, 0, revealed.Text.Length);
                }
            }, DispatcherPriority.Input);
        }

        private void OnPasswordChanged(object sender, RoutedEventArgs args)
        {
            if (_isRevealed && box.Password.Length == 0)
            {
                SetRevealed(false, moveFocus: true);
            }
        }

        private void OnIsEnabledChanged(object sender, DependencyPropertyChangedEventArgs args)
        {
            if (args.NewValue is false)
            {
                SetRevealed(false, moveFocus: false);
            }
        }

        private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs args)
        {
            if (args.NewValue is false)
            {
                SetRevealed(false, moveFocus: false);
            }
        }

        private void OnStringsChanged(object? sender, EventArgs args) => UpdateButtonLabel();

        private void UpdateButtonLabel()
        {
            string key = _isRevealed ? UiStringKeys.Common.HidePasswordTooltip : UiStringKeys.Common.ShowPasswordTooltip;
            string text = _strings[key];
            button.ToolTip = text;
            AutomationProperties.SetName(button, text);
        }
    }
}
