using Avalonia.Controls;
using Avalonia.Threading;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;

namespace Drivio.Desktop;

/// <summary>Keeps provider prompts out of process arguments, files, and browser logs.</summary>
internal sealed class DesktopInteractions(MainWindow owner) : IInteractionHandler
{
    public async ValueTask<BrowserSignInResult> OpenSignInBrowserAsync(InteractionRequest interaction,
        BrowserSignInRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.Equals(request.BrowserId, "default", StringComparison.OrdinalIgnoreCase) || request.UsePrivateWindow)
            throw new NotSupportedException();
        Uri address = request.AuthorizationUri;
        if (!address.IsAbsoluteUri || address.UserInfo.Length != 0 ||
            (address.Scheme != Uri.UriSchemeHttps && !(address.Scheme == Uri.UriSchemeHttp && address.IsLoopback)))
        {
            return new BrowserSignInResult(false);
        }

        bool opened = await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await owner.Launcher.LaunchUriAsync(address);
        });
        return new BrowserSignInResult(opened);
    }

    public ValueTask<EmbeddedBrowserResult?> ShowEmbeddedSignInAsync(InteractionRequest interaction,
        EmbeddedBrowserRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    public async ValueTask<UserPromptResponse?> PromptAsync(InteractionRequest interaction,
        UserPromptRequest request, CancellationToken cancellationToken)
        => await Dispatcher.UIThread.InvokeAsync(() => ShowPromptAsync(request, cancellationToken));

    private async Task<UserPromptResponse?> ShowPromptAsync(UserPromptRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var body = new StackPanel { Spacing = 10 };
        if (request.MessageKey is { } description) body.Children.Add(Ui.Text(owner.T(description, description)));
        if (!string.IsNullOrWhiteSpace(request.Subject)) body.Children.Add(Ui.Text(request.Subject, "secondary"));
        if (!string.IsNullOrWhiteSpace(request.ServerMessage)) body.Children.Add(Ui.Text(request.ServerMessage, "secondary"));
        var fields = new Dictionary<string, (UserPromptField Field, TextBox Box)>();
        foreach (UserPromptField field in request.Fields)
        {
            bool privateInput = field.IsSecret || field.Kind is ProviderFieldKind.Password or ProviderFieldKind.OneTimeCode;
            string label = field.Label ?? owner.T(field.LabelKey, field.Key);
            var box = new TextBox { Text = privateInput ? null : field.InitialValue, PasswordChar = privateInput ? '●' : '\0' };
            Avalonia.Automation.AutomationProperties.SetAutomationId(box, "Prompt_" + field.Key);
            body.Children.Add(Ui.Labelled(label, box));
            fields.Add(field.Key, (field, box));
        }

        var remember = new CheckBox { Content = owner.U("Remember in the engine's protected store", "엔진의 보호 저장소에 기억"), IsVisible = request.AllowRemember };
        Avalonia.Automation.AutomationProperties.SetAutomationId(remember, "Prompt_Remember");
        var message = Ui.Text(string.Empty, "danger");
        message.IsVisible = false;
        Avalonia.Automation.AutomationProperties.SetLiveSetting(message, Avalonia.Automation.AutomationLiveSetting.Assertive);
        body.Children.Add(remember);
        body.Children.Add(message);
        var submit = Ui.Button("Prompt_Continue", owner.T("ui.common.continue", owner.U("Continue", "계속")), "primary dialog");
        submit.IsDefault = true;
        var cancel = Ui.Button("Prompt_Cancel", owner.T("ui.common.cancel", owner.U("Cancel", "취소")), "dialog");
        cancel.IsCancel = true;
        var dialog = BasicDialog.Create(owner, owner.T(request.TitleKey, owner.U("Storage sign-in", "저장소 로그인")), StatusTone.Info, body, submit, cancel);
        submit.Click += (_, _) =>
        {
            var missing = fields.Values.FirstOrDefault(item => item.Field.Required && string.IsNullOrEmpty(item.Box.Text));
            if (missing.Box is not null)
            {
                message.Text = owner.U("Fill in the required fields.", "필수 항목을 입력하십시오.");
                message.IsVisible = true;
                _ = missing.Box.Focus();
                return;
            }
            var answers = fields.ToDictionary(item => item.Key, item => item.Value.Box.Text ?? string.Empty, StringComparer.Ordinal);
            dialog.Close(new UserPromptResponse(answers, request.AllowRemember && remember.IsChecked == true));
        };
        cancel.Click += (_, _) => dialog.Close(null);
        dialog.Opened += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (fields.Values.Select(item => item.Box).FirstOrDefault() is { } first) first.Focus();
            else submit.Focus();
        });
        using var registration = token.Register(() =>
            Dispatcher.UIThread.Post(() => { if (dialog.IsVisible) dialog.Close(null); }));
        try
        {
            return await dialog.ShowDialog<UserPromptResponse?>(owner);
        }
        finally
        {
            foreach (var item in fields.Values) item.Box.Clear();
        }
    }

    public async ValueTask<TrustDecision> ConfirmHostKeyAsync(InteractionRequest interaction, HostKeyPrompt prompt,
        CancellationToken cancellationToken)
    {
        bool changed = prompt.Problem == HostKeyProblem.Changed;
        string change = changed
            ? owner.U("The host key differs from the saved key.", "서버 키가 저장된 키와 다릅니다.")
            : owner.U("Verify the fingerprint with the server administrator.", "서버 관리자와 지문을 확인하십시오.");
        string detail = $"{prompt.Host}:{prompt.Port}\n{prompt.Algorithm}\n{prompt.Sha256Fingerprint}";
        if (!string.IsNullOrWhiteSpace(prompt.StoredFingerprint)) detail += $"\n{owner.U("Saved", "저장됨")} · {prompt.StoredFingerprint}";
        return await ConfirmTrustAsync(owner.U("SSH host key", "SSH 호스트 키"), change, detail,
            changed ? StatusTone.Danger : StatusTone.Warning, cancellationToken);
    }

    public ValueTask<TrustDecision> ConfirmCertificateAsync(InteractionRequest interaction, CertificatePrompt prompt,
        CancellationToken cancellationToken) =>
        ConfirmTrustAsync(owner.U("Certificate verification", "인증서 확인"),
            owner.U("Verify the certificate fingerprint before continuing.", "계속하기 전에 인증서 지문을 확인하십시오."),
            $"{prompt.ServerName}\n{prompt.Problems}\n{prompt.Thumbprint}", StatusTone.Warning, cancellationToken);

    private async ValueTask<TrustDecision> ConfirmTrustAsync(string title, string text, string detail, StatusTone severity, CancellationToken token)
    {
        bool accepted = await Dispatcher.UIThread.InvokeAsync(() =>
            BasicDialog.ConfirmAsync(owner, title, text, owner.U("Trust once", "이번에만 신뢰"), token, severity, safeDefault: true, monoDetail: detail));
        return accepted ? TrustDecision.AcceptOnce : TrustDecision.Reject;
    }

    public ValueTask<ProcessAccessDecision> AskProcessAccessAsync(InteractionRequest interaction,
        ProcessAccessRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
}
