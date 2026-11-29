using System.Globalization;
using Microsoft.Extensions.Logging;
using Drivio.App.Shell.Dialogs;
using Drivio.App.Shell.Interactions;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Localization;

namespace Drivio.App.Drives;

/// <summary>
/// Shows what the engine asks while a drive signs in or connects (UIS-035, STO-006, STO-008, STO-009): the
/// one-time code, the key passphrase, credentials, the server's own questions, the SSH host-key decision with
/// both fingerprints and the stored one, the certificate decision with subject, issuer, validity, algorithms,
/// fingerprint and the problems found, and a program's access request. Everything goes through the shell's
/// dialogs; nothing the user types is logged.
/// </summary>
internal sealed class DriveInteractionPresenter : IInteractionPresenter
{
    private readonly IDialogService _dialogs;
    private readonly ILocalizer _localizer;
    private readonly ILogger _logger;

    /// <summary>Creates the presenter.</summary>
    /// <param name="dialogs">The dialogs.</param>
    /// <param name="localizer">The texts.</param>
    /// <param name="logger">Logging (never the answers).</param>
    public DriveInteractionPresenter(IDialogService dialogs, ILocalizer localizer, ILogger<DriveInteractionPresenter> logger)
    {
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(logger);
        _dialogs = dialogs;
        _localizer = localizer;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<UserPromptResponse?> PromptAsync(InteractionRequest interaction, UserPromptRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(interaction);
        ArgumentNullException.ThrowIfNull(request);
        if (cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        string title = _localizer[request.TitleKey ?? DefaultTitle(request.Kind)];
        string message = Describe(interaction, request);
        var answers = new Dictionary<string, string>(StringComparer.Ordinal);
        _logger.LogInformation("The engine asks for {Kind} ({Count} values).", request.Kind, request.Fields.Count);

        UserPromptField? account = request.Fields.FirstOrDefault(field => !field.IsSecret);
        UserPromptField? secret = request.Fields.FirstOrDefault(field => field.IsSecret);
        if (request.Kind == UserPromptKind.Credentials && secret is not null && request.Fields.Count <= 2)
        {
            CredentialsResult? credentials = await _dialogs.ShowCredentialsAsync(new CredentialsRequest
            {
                Title = title,
                Message = message,
                InitialAccount = account?.InitialValue,
                SecretOnly = account is null,
                RememberText = request.AllowRemember ? _localizer[ProviderStringKeys.Prompts.Remember] : null,
            }, cancellationToken).ConfigureAwait(true);
            if (credentials is null || cancellationToken.IsCancellationRequested)
            {
                return null;
            }

            if (account is not null)
            {
                answers[account.Key] = credentials.Account;
            }

            answers[secret.Key] = credentials.Secret;
            return new UserPromptResponse(answers, request.AllowRemember && credentials.Remember);
        }

        foreach (UserPromptField field in request.Fields)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return null;
            }

            string caption = field.Label ?? _localizer[field.LabelKey ?? DefaultFieldLabel(request.Kind, field)];
            string? value = await _dialogs.ShowInputAsync(new InputRequest
            {
                Title = title,
                Message = message.Length == 0 ? caption : message + Environment.NewLine + Environment.NewLine + caption,
                InitialText = field.IsSecret ? null : field.InitialValue,
                IsSecret = field.IsSecret || field.Kind == ProviderFieldKind.Password,
            }, cancellationToken).ConfigureAwait(true);
            if (value is null || cancellationToken.IsCancellationRequested)
            {
                return null;
            }

            if (field.Required && value.Length == 0)
            {
                return null;
            }

            answers[field.Key] = field.Kind == ProviderFieldKind.OneTimeCode ? value.Trim().Replace(" ", string.Empty, StringComparison.Ordinal) : value;
        }

        return new UserPromptResponse(answers);
    }

    /// <inheritdoc />
    public async Task<TrustDecision> ConfirmHostKeyAsync(InteractionRequest interaction, HostKeyPrompt prompt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(interaction);
        ArgumentNullException.ThrowIfNull(prompt);
        if (cancellationToken.IsCancellationRequested)
        {
            return TrustDecision.Reject;
        }

        var lines = new List<string>
        {
            _localizer[prompt.Problem == HostKeyProblem.Changed ? ProviderStringKeys.Prompts.HostKeyChanged : ProviderStringKeys.Prompts.HostKeyUnknown],
            string.Empty,
            Line(UiStringKeys.Prompt.Host, prompt.Host + ":" + prompt.Port.ToString(CultureInfo.InvariantCulture)),
            Line(UiStringKeys.Prompt.HostkeyAlgorithm, prompt.Algorithm),
        };
        if (prompt.KeySizeBits is { } bits)
        {
            lines.Add(Line(UiStringKeys.Prompt.HostkeySize, _localizer.Format(UiStringKeys.Prompt.HostkeySizeValue, bits)));
        }

        lines.Add(Line(UiStringKeys.Prompt.HostkeyFingerprint, prompt.Sha256Fingerprint));
        if (prompt.Md5Fingerprint is { Length: > 0 } md5)
        {
            lines.Add(Line(UiStringKeys.Prompt.HostkeyFingerprint, "MD5:" + md5));
        }

        if (prompt.StoredFingerprint is { Length: > 0 } stored)
        {
            lines.Add(Line(UiStringKeys.Prompt.HostkeyStoredFingerprint, stored));
        }

        _logger.LogInformation("The engine asks to trust a host key ({Problem}).", prompt.Problem);
        return await AskTrustAsync(
            _localizer[ProviderStringKeys.Prompts.HostKeyTitle],
            WithDrive(interaction, string.Join(Environment.NewLine, lines)),
            prompt.Problem == HostKeyProblem.Changed ? DialogSeverity.Error : DialogSeverity.Warning,
            cancellationToken).ConfigureAwait(true);
    }

    /// <inheritdoc />
    public async Task<TrustDecision> ConfirmCertificateAsync(InteractionRequest interaction, CertificatePrompt prompt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(interaction);
        ArgumentNullException.ThrowIfNull(prompt);
        if (cancellationToken.IsCancellationRequested)
        {
            return TrustDecision.Reject;
        }

        var lines = new List<string> { _localizer[ProviderStringKeys.Prompts.CertificateMessage], string.Empty };
        List<string> problems = DescribeProblems(prompt.Problems);
        if (problems.Count > 0)
        {
            lines.Add(_localizer[UiStringKeys.Prompt.CertificateProblems] + ":");
            lines.AddRange(problems.Select(problem => "  - " + problem));
            lines.Add(string.Empty);
        }

        lines.Add(Line(UiStringKeys.Prompt.Host, prompt.ServerName));
        lines.Add(Line(UiStringKeys.Prompt.CertificateSubject, prompt.CommonName ?? string.Empty));
        lines.Add(Line(UiStringKeys.Prompt.CertificateIssuer, prompt.Issuer ?? string.Empty));
        if (prompt.NotBefore is { } from)
        {
            lines.Add(Line(UiStringKeys.Prompt.CertificateValidFrom, from.ToLocalTime().ToString("g", _localizer.Culture)));
        }

        if (prompt.NotAfter is { } to)
        {
            lines.Add(Line(UiStringKeys.Prompt.CertificateValidTo, to.ToLocalTime().ToString("g", _localizer.Culture)));
        }

        if (prompt.HashAlgorithm is { Length: > 0 } hash)
        {
            lines.Add(Line(UiStringKeys.Prompt.CertificateSignatureAlgorithm, hash));
        }

        if (prompt.KeyAlgorithm is { Length: > 0 } key)
        {
            lines.Add(Line(UiStringKeys.Prompt.CertificateKeyAlgorithm, key));
        }

        lines.Add(Line(UiStringKeys.Prompt.CertificateFingerprint, prompt.Thumbprint));
        _logger.LogInformation("The engine asks to trust a certificate ({Problems}).", prompt.Problems);
        return await AskTrustAsync(
            _localizer[ProviderStringKeys.Prompts.CertificateTitle],
            WithDrive(interaction, string.Join(Environment.NewLine, lines)),
            DialogSeverity.Warning,
            cancellationToken).ConfigureAwait(true);
    }

    /// <inheritdoc />
    public async Task<ProcessAccessDecision> AskProcessAccessAsync(InteractionRequest interaction, ProcessAccessRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(interaction);
        ArgumentNullException.ThrowIfNull(request);
        if (cancellationToken.IsCancellationRequested)
        {
            return ProcessAccessDecision.Refuse;
        }

        string program = request.Process.ImageName ?? request.Process.ProcessId.ToString(CultureInfo.InvariantCulture);
        var lines = new List<string>
        {
            _localizer.Format(UiStringKeys.Prompt.ProcessText, program, interaction.DriveName ?? string.Empty),
        };
        if (request.Process.ImagePath is { Length: > 0 } path)
        {
            lines.Add(Line(UiStringKeys.Prompt.ProcessPath, path));
        }

        DialogButton choice = await _dialogs.ShowMessageAsync(new MessageRequest
        {
            Title = _localizer[EngineStringKeys.Interactions.TitleProcessAccess],
            Message = string.Join(Environment.NewLine, lines),
            Severity = DialogSeverity.Question,
            PrimaryText = _localizer[UiStringKeys.Prompt.ProcessAllowOnce],
            Auxiliary1Text = _localizer[UiStringKeys.Prompt.ProcessAllowAlways],
            Auxiliary2Text = _localizer[UiStringKeys.Prompt.ProcessAllowRead],
            SecondaryText = _localizer[UiStringKeys.Prompt.ProcessDeny],
            DefaultButton = DialogButton.Secondary,
        }, cancellationToken).ConfigureAwait(true);
        if (cancellationToken.IsCancellationRequested)
        {
            return ProcessAccessDecision.Refuse;
        }

        return choice switch
        {
            DialogButton.Primary => new ProcessAccessDecision { Allow = true, Read = true, Write = true, OnlyThisProcess = true },
            DialogButton.Auxiliary1 => new ProcessAccessDecision { Allow = true, Read = true, Write = true, OnlyThisProcess = false },
            DialogButton.Auxiliary2 => new ProcessAccessDecision { Allow = true, Read = true, Write = false, OnlyThisProcess = true },
            _ => ProcessAccessDecision.Refuse,
        };
    }

    private async Task<TrustDecision> AskTrustAsync(string title, string message, DialogSeverity severity, CancellationToken cancellationToken)
    {
        DialogButton choice = await _dialogs.ShowMessageAsync(new MessageRequest
        {
            Title = title,
            Message = message,
            Severity = severity,
            PrimaryText = _localizer[ProviderStringKeys.Prompts.TrustAcceptAndRemember],
            Auxiliary1Text = _localizer[ProviderStringKeys.Prompts.TrustAcceptOnce],
            SecondaryText = _localizer[ProviderStringKeys.Prompts.TrustReject],
            DefaultButton = DialogButton.Secondary,
        }, cancellationToken).ConfigureAwait(true);
        if (cancellationToken.IsCancellationRequested)
        {
            return TrustDecision.Reject;
        }

        return choice switch
        {
            DialogButton.Primary => TrustDecision.AcceptAndRemember,
            DialogButton.Auxiliary1 => TrustDecision.AcceptOnce,
            _ => TrustDecision.Reject,
        };
    }

    private static string DefaultTitle(UserPromptKind kind) => kind switch
    {
        UserPromptKind.OneTimeCode => ProviderStringKeys.Prompts.OneTimeCodeTitle,
        UserPromptKind.Passphrase => ProviderStringKeys.Prompts.PassphraseTitle,
        UserPromptKind.Credentials => ProviderStringKeys.Prompts.CredentialsTitle,
        _ => ProviderStringKeys.Prompts.ServerQuestionsTitle,
    };

    private static string? DefaultMessage(UserPromptKind kind) => kind switch
    {
        UserPromptKind.OneTimeCode => ProviderStringKeys.Prompts.OneTimeCodeMessage,
        UserPromptKind.Passphrase => ProviderStringKeys.Prompts.PassphraseMessage,
        UserPromptKind.Credentials => ProviderStringKeys.Prompts.CredentialsMessage,
        _ => null,
    };

    private static string DefaultFieldLabel(UserPromptKind kind, UserPromptField field) => kind switch
    {
        UserPromptKind.OneTimeCode => ProviderStringKeys.Prompts.FieldCode,
        UserPromptKind.Passphrase => ProviderStringKeys.Prompts.FieldPassphrase,
        _ => field.IsSecret ? ProviderStringKeys.Prompts.FieldPassword : ProviderStringKeys.Prompts.FieldUserName,
    };

    private string Describe(InteractionRequest interaction, UserPromptRequest request)
    {
        var parts = new List<string>();
        if (request.Attempt > 1)
        {
            parts.Add(_localizer[ProviderStringKeys.Prompts.Rejected]);
        }

        if ((request.MessageKey ?? DefaultMessage(request.Kind)) is { } messageKey)
        {
            parts.Add(_localizer[messageKey]);
        }

        if (request.ServerMessage is { Length: > 0 } serverMessage)
        {
            parts.Add(serverMessage);
        }

        if (request.Subject is { Length: > 0 } subject)
        {
            parts.Add(Line(UiStringKeys.Prompt.Host, subject));
        }

        return WithDrive(interaction, string.Join(Environment.NewLine, parts));
    }

    private string WithDrive(InteractionRequest interaction, string body)
    {
        if (interaction.DriveName is not { Length: > 0 } drive)
        {
            return body;
        }

        string head = _localizer.Format(UiStringKeys.Prompt.Drive, drive);
        return body.Length == 0 ? head : head + Environment.NewLine + body;
    }

    private List<string> DescribeProblems(CertificateProblems problems)
    {
        var lines = new List<string>();
        if (problems.HasFlag(CertificateProblems.UntrustedRoot))
        {
            lines.Add(_localizer[ProviderStringKeys.Prompts.CertificateUntrustedRoot]);
        }

        if (problems.HasFlag(CertificateProblems.NameMismatch))
        {
            lines.Add(_localizer[ProviderStringKeys.Prompts.CertificateNameMismatch]);
        }

        if (problems.HasFlag(CertificateProblems.Expired))
        {
            lines.Add(_localizer[ProviderStringKeys.Prompts.CertificateExpired]);
        }

        if (problems.HasFlag(CertificateProblems.Revoked))
        {
            lines.Add(_localizer[ProviderStringKeys.Prompts.CertificateRevoked]);
        }

        return lines;
    }

    private string Line(string captionKey, string value) => _localizer[captionKey] + ": " + value;
}
