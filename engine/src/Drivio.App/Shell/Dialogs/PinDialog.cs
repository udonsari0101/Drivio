using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using MahApps.Metro.Controls;
using MahApps.Metro.Controls.Dialogs;
using Drivio.Core.Security;
using Drivio.Localization;

namespace Drivio.App.Shell.Dialogs;

/// <summary>
/// An in-window dialog that asks for a PIN: digits only (typing and pasting other characters is ignored),
/// an optional second box that must match, a message line for problems, OK and Cancel.
/// </summary>
internal sealed class PinDialog : CustomDialog
{
    private readonly PinRequest _request;
    private readonly PasswordBox _first;
    private readonly PasswordBox? _second;
    private readonly TextBlock _problem;
    private readonly TaskCompletionSource<string?> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Creates the dialog.</summary>
    /// <param name="request">What to ask.</param>
    /// <param name="localizer">The texts of the buttons.</param>
    /// <param name="settings">The dialog settings.</param>
    public PinDialog(PinRequest request, ILocalizer localizer, MetroDialogSettings settings)
        : base(settings)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(localizer);
        _request = request;
        Title = request.Title;
        AutomationProperties.SetAutomationId(this, "Dialog_Pin");

        // The product's dialog frame (Themes/Shell.xaml): a centred box with 6 DIP corners; no severity mark.
        SetResourceReference(StyleProperty, "Drivio.Dialog");

        var panel = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        panel.Children.Add(new TextBlock { Text = request.Message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        _first = CreateBox("Dialog_Pin_Entry", localizer[SecurityStringKeys.Pin.New]);
        panel.Children.Add(_first);
        if (request.Confirm)
        {
            _second = CreateBox("Dialog_Pin_Confirm", localizer[SecurityStringKeys.Pin.Confirm]);
            _second.Margin = new Thickness(0, 8, 0, 0);
            panel.Children.Add(_second);
        }

        _problem = new TextBlock
        {
            Margin = new Thickness(0, 8, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        _problem.SetResourceReference(TextBlock.ForegroundProperty, "Drivio.Brushes.Danger");
        AutomationProperties.SetAutomationId(_problem, "Dialog_Pin_Problem");
        panel.Children.Add(_problem);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var ok = new Button
        {
            Content = localizer[UiStringKeys.Common.Ok],
            IsDefault = true,
            Style = (Style)Application.Current.FindResource("Drivio.PrimaryButton"),
        };
        AutomationProperties.SetAutomationId(ok, "Dialog_Pin_Ok");
        ok.Click += (_, _) => Accept();
        var cancel = new Button
        {
            Content = localizer[UiStringKeys.Common.Cancel],
            IsCancel = true,
            Margin = new Thickness(8, 0, 0, 0),
            Style = (Style)Application.Current.FindResource("Drivio.Button"),
        };
        AutomationProperties.SetAutomationId(cancel, "Dialog_Pin_Cancel");
        cancel.Click += (_, _) => Cancel();
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        Content = panel;

        Loaded += (_, _) => _first.Focus();
    }

    /// <summary>Waits for OK (the PIN) or Cancel (<see langword="null"/>).</summary>
    /// <returns>The PIN or <see langword="null"/>.</returns>
    public Task<string?> WaitForResultAsync() => _result.Task;

    /// <summary>Closes the dialog as cancelled (the user, or the application).</summary>
    public void Cancel() => _result.TrySetResult(null);

    /// <summary>Tells whether a typed text may go into a PIN box: digits only.</summary>
    /// <param name="text">The text.</param>
    /// <returns><see langword="true"/> when every character is a digit 0-9.</returns>
    public static bool IsDigits(string? text) => !string.IsNullOrEmpty(text) && text.All(char.IsAsciiDigit);

    private void Accept()
    {
        string pin = _first.Password;
        string? confirmation = _second?.Password;
        string? problem = _request.Validate?.Invoke(pin, confirmation);
        if (problem is not null)
        {
            _problem.Text = problem;
            return;
        }

        _result.TrySetResult(pin);
    }

    private static PasswordBox CreateBox(string automationId, string label)
    {
        var box = new PasswordBox { MaxLength = PinPolicy.MaxLength, FontSize = 16, MinWidth = 180, HorizontalAlignment = HorizontalAlignment.Left };
        TextBoxHelper.SetWatermark(box, label);
        AutomationProperties.SetAutomationId(box, automationId);
        AutomationProperties.SetName(box, label);
        InputMethod.SetIsInputMethodEnabled(box, false);
        box.PreviewTextInput += (_, e) => e.Handled = !IsDigits(e.Text);
        DataObject.AddPastingHandler(box, (_, e) =>
        {
            if (!e.DataObject.GetDataPresent(typeof(string)) || !IsDigits(e.DataObject.GetData(typeof(string)) as string))
            {
                e.CancelCommand();
            }
        });
        return box;
    }
}
