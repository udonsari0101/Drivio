using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Drivio.Core.Security;

namespace Drivio.Desktop;

/// <summary>
/// The lock page (docs/UI.md "Lock and engine states"): a centred column with "Drivio is locked", the user, the
/// reason, the PIN box (Enter unlocks), Unlock and the message line. No clock and no icons.
/// It replaces every page while the workspace is locked.
/// </summary>
internal sealed class LockPage
{
    private readonly MainWindow _owner;
    private readonly TextBlock _title = Ui.Text(string.Empty, "title");
    private readonly TextBlock _user = Ui.Text(string.Empty);
    private readonly TextBlock _reason = Ui.Text(string.Empty, "secondary");
    private readonly TextBlock _pinLabel = Ui.Text(string.Empty);
    private readonly TextBox _pin = new() { PasswordChar = '●', MaxLength = 12, Width = 200 };
    private readonly Button _unlock;
    private readonly TextBlock _message = Ui.Text(string.Empty, "secondary");

    public LockPage(MainWindow owner)
    {
        _owner = owner;
        foreach (TextBlock text in new[] { _title, _user, _reason, _message }) text.TextAlignment = TextAlignment.Center;
        AutomationProperties.SetHeadingLevel(_title, 1);
        AutomationProperties.SetAutomationId(_title, "Lock_Title");
        AutomationProperties.SetAutomationId(_user, "Lock_User");
        AutomationProperties.SetAutomationId(_reason, "Lock_Reason");
        AutomationProperties.SetAutomationId(_pin, "Lock_Pin");
        AutomationProperties.SetAutomationId(_message, "Lock_Message");
        AutomationProperties.SetLiveSetting(_message, AutomationLiveSetting.Polite);
        _unlock = Ui.Button("Lock_Unlock", string.Empty, "primary");
        _unlock.Click += (_, _) => _ = UnlockAsync();
        _pin.AddHandler(InputElement.KeyDownEvent, (_, args) =>
        {
            if (args.Key != Key.Enter) return;
            args.Handled = true;
            _ = UnlockAsync();
        }, RoutingStrategies.Tunnel);
        _pin.TextChanged += (_, _) => _unlock.IsEnabled = _pin.IsEnabled && !string.IsNullOrEmpty(_pin.Text);

        var entry = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children = { _pin, _unlock },
        };
        var pinBlock = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center, Children = { _pinLabel, entry } };
        var body = new StackPanel
        {
            Spacing = 6,
            MaxWidth = 420,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(24),
            Children = { _title, _user, _reason, new Border { Height = 10 }, pinBlock, _message },
        };
        Root = body;
        AutomationProperties.SetAutomationId(Root, "Lock_Screen");
        Root.AttachedToVisualTree += (_, _) =>
            Dispatcher.UIThread.Post(() => _pin.Focus(NavigationMethod.Tab), DispatcherPriority.Background);
    }

    public Control Root { get; }

    /// <param name="user">The user shown under the heading; the signed-in user when <see langword="null"/> (the demo
    /// shows a sample name instead, so that its screenshots carry no real account).</param>
    public void Update(AppLockStatus? status, bool idle, string? user = null)
    {
        _title.Text = _owner.T("ui.lock.title", _owner.U("Drivio is locked", "Drivio가 잠겼습니다"));
        _user.Text = user ?? Environment.UserName;
        _reason.Text = status?.Reason switch
        {
            LockReason.Idle => _owner.T("lock.reason.idle", _owner.U("Locked after a period without input.", "입력이 없어 잠겼습니다.")),
            LockReason.Startup => _owner.T("lock.reason.startup", _owner.U("Drivio started locked.", "Drivio가 잠긴 상태로 시작했습니다.")),
            LockReason.PinSet => _owner.T("lock.reason.pin.set", _owner.U("Locked because a PIN was just set.", "PIN을 설정해서 잠겼습니다.")),
            LockReason.Manual => _owner.T("lock.reason.manual", _owner.U("Locked by you.", "직접 잠갔습니다.")),
            _ => string.Empty,
        };
        _reason.IsVisible = _reason.Text.Length > 0;
        _pinLabel.Text = _owner.T("ui.lock.pin.label", "PIN");
        AutomationProperties.SetName(_pin, _pinLabel.Text);
        Ui.SetButton(_unlock, _owner.T("lock.command.unlock", _owner.U("Unlock", "잠금 해제")));
        _unlock.IsDefault = true;
        _pin.IsEnabled = idle;
        _unlock.IsEnabled = idle && !string.IsNullOrEmpty(_pin.Text);
        if (string.IsNullOrEmpty(_message.Text)) ShowMessage(null, false);
    }

    private void ShowMessage(string? text, bool warning)
    {
        _message.Text = text ?? _owner.T("lock.screen.enter.pin", _owner.U("Enter your PIN to unlock", "잠금을 해제하려면 PIN을 입력하십시오"));
        Ui.SetTone(_message, warning ? StatusTone.Warning : StatusTone.Neutral);
    }

    private async Task UnlockAsync()
    {
        if (string.IsNullOrEmpty(_pin.Text) || !_unlock.IsEnabled) return;
        string pin = _pin.Text;
        _pin.Clear();
        ShowMessage(_owner.T("lock.screen.checking", _owner.U("Checking the PIN…", "PIN 확인 중…")), false);
        (string? message, bool warning) = await _owner.UnlockAsync(pin);
        ShowMessage(message, warning);
        if (TopLevel.GetTopLevel(Root) is not null) _pin.Focus(NavigationMethod.Tab);
    }
}
