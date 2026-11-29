using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;

namespace Drivio.Desktop;

/// <summary>
/// Plain dialogs (docs/UI.md "Dialogs and prompts"): a severity mark before the title, the text, then the buttons on
/// the trailing side of a chrome-toned footer, the primary action first and Cancel last. Destructive and trust
/// decisions put the default and the focus on the safe choice. The platform draws the title bar and the shadow.
/// </summary>
internal static class BasicDialog
{
    /// <summary>
    /// Asks to confirm <paramref name="action"/>. Returns true for the action, false for Cancel, Esc, closing the
    /// window or <paramref name="cancellationToken"/> (lock).
    /// </summary>
    public static async Task<bool> ConfirmAsync(MainWindow owner, string title, string explanation, string action,
        CancellationToken cancellationToken = default, StatusTone severity = StatusTone.Warning, bool safeDefault = true,
        string? monoDetail = null)
    {
        var confirm = Ui.Button("Dialog_Confirm", action, "primary dialog");
        var cancel = Ui.Button("Dialog_Cancel", owner.T("ui.common.cancel", owner.U("Cancel", "취소")), "dialog");
        cancel.IsCancel = true;
        if (safeDefault) cancel.IsDefault = true;
        else confirm.IsDefault = true;

        var body = new StackPanel { Spacing = 10 };
        var text = Ui.Text(explanation);
        AutomationProperties.SetAutomationId(text, "Dialog_Text");
        body.Children.Add(text);
        if (!string.IsNullOrWhiteSpace(monoDetail))
        {
            var detail = new SelectableTextBlock { Text = monoDetail, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Classes = { "mono" } };
            AutomationProperties.SetAutomationId(detail, "Dialog_Detail");
            body.Children.Add(detail);
        }
        var dialog = Create(owner, title, severity, body, confirm, cancel);
        confirm.Click += (_, _) => dialog.Close(true);
        cancel.Click += (_, _) => dialog.Close(false);
        dialog.Opened += (_, _) => Dispatcher.UIThread.Post(() => (safeDefault ? cancel : confirm).Focus(NavigationMethod.Tab));
        cancellationToken.ThrowIfCancellationRequested();
        using var registration = cancellationToken.Register(() =>
            Dispatcher.UIThread.Post(() => { if (dialog.IsVisible) dialog.Close(false); }));
        return await dialog.ShowDialog<bool>(owner);
    }

    /// <summary>
    /// A dialog window owned by the main window: heading with its severity mark, the body, and the footer buttons in
    /// the given order (primary first, Cancel last). The caller wires the buttons and closes the dialog.
    /// </summary>
    public static Window Create(MainWindow owner, string title, StatusTone? severity, Control body, params Button[] buttons)
    {
        var heading = Ui.Text(title, "heading");
        AutomationProperties.SetHeadingLevel(heading, 1);
        AutomationProperties.SetAutomationId(heading, "Dialog_Title");
        var head = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("Auto,*"), ColumnSpacing = 8 };
        if (severity is { } tone and not StatusTone.Neutral)
        {
            var mark = new StatusMark(16) { Tone = tone, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) };
            head.Children.Add(mark);
        }
        head.Children.Add(heading);
        Grid.SetColumn(heading, 1);

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        foreach (Button button in buttons) footer.Children.Add(button);
        var footerBand = new Border { Classes = { "footer" }, Padding = new Thickness(16, 12), Child = footer };

        var scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = new StackPanel { Spacing = 12, Margin = new Thickness(20, 18, 20, 20), Children = { head, body } },
        };
        var root = new Grid { RowDefinitions = RowDefinitions.Parse("*,Auto"), Children = { scroll, footerBand } };
        Grid.SetRow(footerBand, 1);

        var window = new Window
        {
            Title = "Drivio",
            CanMinimize = false,
            CanMaximize = false,
            Width = 460,
            MaxHeight = Math.Max(350, owner.Bounds.Height - 45),
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            FlowDirection = owner.FlowDirection,
            RequestedThemeVariant = owner.ActualThemeVariant,
            FontFamily = owner.FontFamily,
            Icon = owner.Icon,
            Content = root,
        };
        AutomationProperties.SetAutomationId(window, "Dialog");
        AutomationProperties.SetName(window, title);
        return window;
    }
}
