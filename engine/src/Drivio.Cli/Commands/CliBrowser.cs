using System.Diagnostics;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;

namespace Drivio.Cli;

internal sealed class CliBrowser(Guid driveId) : IInteractionHandler
{
    public ValueTask<BrowserSignInResult> OpenSignInBrowserAsync(InteractionRequest interaction, BrowserSignInRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (interaction.DriveId is { } id && id != driveId || request.UsePrivateWindow || request.BrowserId != "default")
            throw new NotSupportedException();
        Uri url = request.AuthorizationUri;
        if (!url.IsAbsoluteUri || url.UserInfo.Length != 0 || (url.Scheme != "https" && !(url.Scheme == "http" && url.IsLoopback)))
            return ValueTask.FromResult(new BrowserSignInResult(false));
        using var browser = Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true });
        return ValueTask.FromResult(new BrowserSignInResult(true));
    }

    public ValueTask<EmbeddedBrowserResult?> ShowEmbeddedSignInAsync(InteractionRequest interaction, EmbeddedBrowserRequest request, CancellationToken token) => throw new NotSupportedException();
    public async ValueTask<UserPromptResponse?> PromptAsync(InteractionRequest interaction, UserPromptRequest request, CancellationToken token)
    {
        RequireTerminal(interaction);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in request.Fields)
        {
            string? answer = await ReadHiddenAsync(field.Label ?? field.Key, token);
            if (answer is null) return null;
            values[field.Key] = answer;
        }
        return new UserPromptResponse(values);
    }

    internal static async Task<string?> ReadHiddenAsync(string prompt, CancellationToken token)
    {
        if (Console.IsInputRedirected) throw new ArgumentException("A terminal is required for a hidden prompt.");
        Console.Error.Write(prompt + ": ");
        var answer = new System.Text.StringBuilder();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (!Console.KeyAvailable) { await Task.Delay(50, token); continue; }
            var key = Console.ReadKey(intercept: true);
            if (key.Key is ConsoleKey.Escape or ConsoleKey.Enter)
            {
                Console.Error.WriteLine();
                return key.Key == ConsoleKey.Enter ? answer.ToString() : null;
            }
            if (key.Key == ConsoleKey.Backspace) { if (answer.Length > 0) answer.Length--; }
            else if (!char.IsControl(key.KeyChar)) answer.Append(key.KeyChar);
        }
    }

    private void RequireTerminal(InteractionRequest request)
    {
        if (Console.IsInputRedirected || request.DriveId is { } id && id != driveId) throw new NotSupportedException();
    }

    private async ValueTask<TrustDecision> ConfirmAsync(InteractionRequest interaction, string identity, CancellationToken token)
    {
        RequireTerminal(interaction);
        Console.Error.WriteLine(identity);
        Console.Error.Write("After verifying the fingerprint, type 'once' or 'remember' to trust: ");
        return (await Console.In.ReadLineAsync(token))?.Trim() switch
        {
            "once" => TrustDecision.AcceptOnce, "remember" => TrustDecision.AcceptAndRemember, _ => TrustDecision.Reject,
        };
    }
    public ValueTask<TrustDecision> ConfirmHostKeyAsync(InteractionRequest interaction, HostKeyPrompt request, CancellationToken token) =>
        ConfirmAsync(interaction, $"{request.Host}:{request.Port} {request.Problem} {request.Algorithm} {request.Sha256Fingerprint}", token);
    public ValueTask<TrustDecision> ConfirmCertificateAsync(InteractionRequest interaction, CertificatePrompt request, CancellationToken token) =>
        ConfirmAsync(interaction, $"{request.ServerName} {request.Problems} {request.Thumbprint}", token);
    public ValueTask<ProcessAccessDecision> AskProcessAccessAsync(InteractionRequest interaction, ProcessAccessRequest request, CancellationToken token) => throw new NotSupportedException();
}
