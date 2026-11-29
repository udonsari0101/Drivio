using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Drivio.Core.Storage;
using Drivio.Localization;

namespace Drivio.App.Drives;

/// <summary>
/// Collects every part of a provider text prompt before its command can run: the message, the input, the
/// optional check box, then OK (filled) and Cancel on the trailing side. Colours, font and reading direction
/// follow the window it belongs to (docs/UI.md, "Dialogs and prompts").
/// </summary>
internal static class ItemCommandPromptDialog
{
    public static CommandPromptAnswer? Show(ProviderCommandPrompt prompt, ILocalizer text)
    {
        Window? owner = Application.Current?.Windows.OfType<ItemBrowserDialog>().FirstOrDefault(browser => browser.IsActive)
            ?? Application.Current?.MainWindow;
        var window = new Window
        {
            Title = text[prompt.TitleKey],
            Width = 460,
            SizeToContent = SizeToContent.Height,
            MinHeight = 190,
            MaxHeight = 560,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            Owner = owner,
            FontSize = 13,
            UseLayoutRounding = true,
        };
        AutomationProperties.SetAutomationId(window, "ItemCommand_Dialog");
        window.SetResourceReference(Control.BackgroundProperty, "Drivio.Brushes.Canvas");
        window.SetResourceReference(Control.ForegroundProperty, "Drivio.Brushes.Text");
        window.SetResourceReference(Control.FontFamilyProperty, "Drivio.Fonts.Family");
        if (owner is not null)
        {
            window.FlowDirection = owner.FlowDirection;
            window.Language = owner.Language;
        }

        var content = new StackPanel { Margin = new Thickness(20, 16, 20, 16) };
        content.Children.Add(new TextBlock { Text = text[prompt.MessageKey], TextWrapping = TextWrapping.Wrap });
        var input = new TextBox
        {
            Text = (prompt.InitialText ?? string.Empty)[..Math.Min(prompt.InitialText?.Length ?? 0, Math.Max(1, prompt.MaxInputLength))],
            Margin = new Thickness(0, 12, 0, 8),
            MaxLength = Math.Max(1, prompt.MaxInputLength),
            MinHeight = prompt.InputLines > 1 ? Math.Min(prompt.InputLines, 12) * 22 : 28,
            AcceptsReturn = prompt.InputLines > 1,
            TextWrapping = prompt.InputLines > 1 ? TextWrapping.Wrap : TextWrapping.NoWrap,
            VerticalScrollBarVisibility = prompt.InputLines > 1 ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled,
        };
        AutomationProperties.SetAutomationId(input, "ItemCommand_Text");
        content.Children.Add(input);
        CheckBox? check = null;
        if (prompt.Style == CommandPromptStyle.TextWithCheckBox)
        {
            check = new CheckBox
            {
                Content = prompt.CheckBoxLabelKey is { } key ? text[key] : string.Empty,
                IsChecked = prompt.CheckBoxDefault,
                Margin = new Thickness(0, 2, 0, 12),
            };
            AutomationProperties.SetAutomationId(check, "ItemCommand_Check");
            content.Children.Add(check);
        }

        CommandPromptAnswer? answer = null;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var cancel = new Button { Content = text[UiStringKeys.Common.Cancel], MinWidth = 80, Margin = new Thickness(8, 0, 0, 0), IsCancel = true,
            IsDefault = prompt.DefaultButton == CommandPromptButton.Cancel };
        var ok = new Button { Content = text[UiStringKeys.Common.Ok], MinWidth = 80,
            IsDefault = prompt.DefaultButton != CommandPromptButton.Cancel };
        ok.SetResourceReference(FrameworkElement.StyleProperty, "Drivio.PrimaryButton");
        cancel.SetResourceReference(FrameworkElement.StyleProperty, "Drivio.Button");
        AutomationProperties.SetAutomationId(ok, "ItemCommand_Ok");
        AutomationProperties.SetAutomationId(cancel, "ItemCommand_Cancel");
        ok.Click += (_, _) =>
        {
            if (prompt.InputRequired && string.IsNullOrWhiteSpace(input.Text))
            {
                input.Focus();
                return;
            }

            answer = new CommandPromptAnswer(CommandPromptButton.Ok, input.Text, check?.IsChecked == true);
            window.DialogResult = true;
        };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        content.Children.Add(buttons);
        window.Content = content;
        window.Loaded += (_, _) => input.Focus();
        return window.ShowDialog() == true ? answer : null;
    }
}
