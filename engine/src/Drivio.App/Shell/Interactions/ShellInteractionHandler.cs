using System.Diagnostics;
using System.IO;
using Microsoft.Extensions.Logging;
using Drivio.App.Engine;
using Drivio.App.Shell.Dialogs;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Settings;
using Drivio.Engine.Platform;
using Drivio.Localization;

namespace Drivio.App.Shell.Interactions;

/// <summary>
/// Shows what the engine asks of the user: questions, trust decisions, access requests. The drives package may
/// register a richer implementation; the shell's default uses the generic dialogs.
/// </summary>
internal interface IInteractionPresenter
{
    /// <summary>Asks for one or more values.</summary>
    /// <param name="interaction">The interaction.</param>
    /// <param name="request">What to ask.</param>
    /// <param name="cancellationToken">Signalled when the engine withdraws the question.</param>
    /// <returns>The answers, or <see langword="null"/> when the user cancelled.</returns>
    Task<UserPromptResponse?> PromptAsync(InteractionRequest interaction, UserPromptRequest request, CancellationToken cancellationToken);

    /// <summary>Asks whether to trust an SSH host key.</summary>
    /// <param name="interaction">The interaction.</param>
    /// <param name="prompt">The key.</param>
    /// <param name="cancellationToken">Signalled when the engine withdraws the question.</param>
    /// <returns>The decision.</returns>
    Task<TrustDecision> ConfirmHostKeyAsync(InteractionRequest interaction, HostKeyPrompt prompt, CancellationToken cancellationToken);

    /// <summary>Asks whether to trust a server certificate.</summary>
    /// <param name="interaction">The interaction.</param>
    /// <param name="prompt">The certificate.</param>
    /// <param name="cancellationToken">Signalled when the engine withdraws the question.</param>
    /// <returns>The decision.</returns>
    Task<TrustDecision> ConfirmCertificateAsync(InteractionRequest interaction, CertificatePrompt prompt, CancellationToken cancellationToken);

    /// <summary>Asks whether a program may use a restricted drive.</summary>
    /// <param name="interaction">The interaction.</param>
    /// <param name="request">The program.</param>
    /// <param name="cancellationToken">Signalled when the engine withdraws the question.</param>
    /// <returns>The decision.</returns>
    Task<ProcessAccessDecision> AskProcessAccessAsync(InteractionRequest interaction, ProcessAccessRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// The interaction handler this window registers with the engine: opens the sign-in browser with the user's
/// browser choice and private-mode preference, and hands questions to the presenter on the user-interface
/// thread. The embedded sign-in window is not part of this build: it answers "unavailable", and the engine
/// falls back to another handler or to the browser sign-in.
/// </summary>
internal sealed class ShellInteractionHandler : IInteractionHandler
{
    private readonly IUiDispatcher _ui;
    private readonly Func<IInteractionPresenter> _presenter;
    private readonly Func<IEngineSettingsService?> _settings;
    private readonly Func<ProcessStartInfo, bool> _launchBrowser;
    private readonly ILogger _logger;

    /// <summary>Creates the handler.</summary>
    /// <param name="ui">The user-interface thread.</param>
    /// <param name="presenter">The presenter of questions.</param>
    /// <param name="settings">The engine's settings (the installed browsers); <see langword="null"/> while there is no engine.</param>
    /// <param name="logger">Logging; nothing the user types is logged.</param>
    /// <param name="launchBrowser">Starts the browser; <see langword="null"/> for the operating-system launcher.</param>
    public ShellInteractionHandler(IUiDispatcher ui, Func<IInteractionPresenter> presenter, Func<IEngineSettingsService?> settings, ILogger logger, Func<ProcessStartInfo, bool>? launchBrowser = null)
    {
        ArgumentNullException.ThrowIfNull(ui);
        ArgumentNullException.ThrowIfNull(presenter);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(logger);
        _ui = ui;
        _presenter = presenter;
        _settings = settings;
        _logger = logger;
        _launchBrowser = launchBrowser ?? LaunchBrowser;
    }

    /// <inheritdoc />
    public async ValueTask<BrowserSignInResult> OpenSignInBrowserAsync(InteractionRequest interaction, BrowserSignInRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        InstalledBrowser? browser = null;
        bool defaultBrowser = string.Equals(request.BrowserId, BrowserSettings.DefaultBrowserId, StringComparison.OrdinalIgnoreCase);
        if ((!defaultBrowser || request.UsePrivateWindow) && _settings() is { } settings)
        {
            try
            {
                IReadOnlyList<InstalledBrowser> browsers = await settings.GetInstalledBrowsersAsync(cancellationToken).ConfigureAwait(false);
                browser = BrowserSignInLaunch.Select(request.BrowserId, request.UsePrivateWindow, browsers);
            }
            catch (EngineException exception)
            {
                _logger.LogWarning(exception, "The installed browsers could not be read for sign-in.");
            }
        }

        ProcessStartInfo? start = BrowserSignInLaunch.Create(request, browser);
        if (start is null)
        {
            return new BrowserSignInResult(false, request.UsePrivateWindow && request.AuthorizationUri.IsAbsoluteUri
                && request.AuthorizationUri.Scheme is ("http" or "https")
                ? EngineStringKeys.Interactions.PrivateBrowserUnavailable
                : EngineStringKeys.Interactions.BrowserNotStarted);
        }

        try
        {
            if (!_launchBrowser(start))
            {
                return new BrowserSignInResult(false, EngineStringKeys.Interactions.BrowserNotStarted);
            }

            _logger.LogInformation("Sign-in page opened in {Browser}.", browser?.Name ?? "the default browser");
            return new BrowserSignInResult(true);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            _logger.LogWarning(exception, "The browser could not be started.");
            return new BrowserSignInResult(false, EngineStringKeys.Interactions.BrowserNotStarted);
        }
    }

    /// <inheritdoc />
    public ValueTask<EmbeddedBrowserResult?> ShowEmbeddedSignInAsync(InteractionRequest interaction, EmbeddedBrowserRequest request, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This window has no embedded sign-in browser.");

    /// <inheritdoc />
    public ValueTask<UserPromptResponse?> PromptAsync(InteractionRequest interaction, UserPromptRequest request, CancellationToken cancellationToken) =>
        new(OnUiAsync(() => _presenter().PromptAsync(interaction, request, cancellationToken)));

    /// <inheritdoc />
    public ValueTask<TrustDecision> ConfirmHostKeyAsync(InteractionRequest interaction, HostKeyPrompt prompt, CancellationToken cancellationToken) =>
        new(OnUiAsync(() => _presenter().ConfirmHostKeyAsync(interaction, prompt, cancellationToken)));

    /// <inheritdoc />
    public ValueTask<TrustDecision> ConfirmCertificateAsync(InteractionRequest interaction, CertificatePrompt prompt, CancellationToken cancellationToken) =>
        new(OnUiAsync(() => _presenter().ConfirmCertificateAsync(interaction, prompt, cancellationToken)));

    /// <inheritdoc />
    public ValueTask<ProcessAccessDecision> AskProcessAccessAsync(InteractionRequest interaction, ProcessAccessRequest request, CancellationToken cancellationToken) =>
        new(OnUiAsync(() => _presenter().AskProcessAccessAsync(interaction, request, cancellationToken)));

    private async Task<T> OnUiAsync<T>(Func<Task<T>> show)
    {
        Task<T>? shown = null;
        await _ui.InvokeAsync(() => shown = show()).ConfigureAwait(false);
        return await shown!.ConfigureAwait(false);
    }

    private static bool LaunchBrowser(ProcessStartInfo start)
    {
        using Process? process = Process.Start(start);
        return process is not null;
    }
}

/// <summary>The shell's default presenter of the engine's questions, over the generic dialogs.</summary>
internal sealed class DialogInteractionPresenter : IInteractionPresenter
{
    private readonly IDialogService _dialogs;
    private readonly ILocalizer _localizer;

    /// <summary>Creates the presenter.</summary>
    /// <param name="dialogs">The dialogs.</param>
    /// <param name="localizer">The texts.</param>
    public DialogInteractionPresenter(IDialogService dialogs, ILocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(localizer);
        _dialogs = dialogs;
        _localizer = localizer;
    }

    /// <inheritdoc />
    public async Task<UserPromptResponse?> PromptAsync(InteractionRequest interaction, UserPromptRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(interaction);
        ArgumentNullException.ThrowIfNull(request);
        string title = request.TitleKey is { } titleKey ? _localizer[titleKey] : _localizer[EngineStringKeys.Interactions.TitlePrompt];
        string message = Describe(interaction, request.MessageKey is { } messageKey ? _localizer[messageKey] : string.Empty, request.ServerMessage);
        var answers = new Dictionary<string, string>(StringComparer.Ordinal);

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
            }).ConfigureAwait(true);
            if (credentials is null)
            {
                return null;
            }

            if (account is not null)
            {
                answers[account.Key] = credentials.Account;
            }

            answers[secret.Key] = credentials.Secret;
            return new UserPromptResponse(answers);
        }

        foreach (UserPromptField field in request.Fields)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string caption = field.Label ?? (field.LabelKey is { } key ? _localizer[key] : field.Key);
            string? value = await _dialogs.ShowInputAsync(new InputRequest
            {
                Title = title,
                Message = message.Length == 0 ? caption : message + Environment.NewLine + caption,
                InitialText = field.InitialValue,
                IsSecret = field.IsSecret,
            }).ConfigureAwait(true);
            if (value is null)
            {
                return null;
            }

            answers[field.Key] = value;
        }

        return new UserPromptResponse(answers);
    }

    /// <inheritdoc />
    public async Task<TrustDecision> ConfirmHostKeyAsync(InteractionRequest interaction, HostKeyPrompt prompt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        var lines = new List<string>
        {
            _localizer[UiStringKeys.Prompt.Host] + ": " + prompt.Host + ":" + prompt.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _localizer[UiStringKeys.Prompt.HostkeyAlgorithm] + ": " + prompt.Algorithm,
            _localizer[UiStringKeys.Prompt.HostkeyFingerprint] + ": " + prompt.Sha256Fingerprint,
        };
        if (prompt.StoredFingerprint is { } stored)
        {
            lines.Add(_localizer[UiStringKeys.Prompt.HostkeyStoredFingerprint] + ": " + stored);
        }

        return await AskTrustAsync(_localizer[EngineStringKeys.Interactions.TitleHostKey], Describe(interaction, string.Join(Environment.NewLine, lines), null)).ConfigureAwait(true);
    }

    /// <inheritdoc />
    public async Task<TrustDecision> ConfirmCertificateAsync(InteractionRequest interaction, CertificatePrompt prompt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        var lines = new List<string>
        {
            _localizer[UiStringKeys.Prompt.Host] + ": " + prompt.ServerName,
            _localizer[UiStringKeys.Prompt.CertificateSubject] + ": " + (prompt.CommonName ?? string.Empty),
            _localizer[UiStringKeys.Prompt.CertificateIssuer] + ": " + (prompt.Issuer ?? string.Empty),
            _localizer[UiStringKeys.Prompt.CertificateFingerprint] + ": " + prompt.Thumbprint,
        };
        return await AskTrustAsync(_localizer[EngineStringKeys.Interactions.TitleCertificate], Describe(interaction, string.Join(Environment.NewLine, lines), null)).ConfigureAwait(true);
    }

    /// <inheritdoc />
    public async Task<ProcessAccessDecision> AskProcessAccessAsync(InteractionRequest interaction, ProcessAccessRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        DialogButton choice = await _dialogs.ShowMessageAsync(new MessageRequest
        {
            Title = _localizer[EngineStringKeys.Interactions.TitleProcessAccess],
            Message = Describe(interaction, _localizer[UiStringKeys.Prompt.ProcessText], null),
            Severity = DialogSeverity.Question,
            PrimaryText = _localizer[UiStringKeys.Prompt.ProcessAllowOnce],
            SecondaryText = _localizer[UiStringKeys.Prompt.ProcessDeny],
        }).ConfigureAwait(true);
        return choice == DialogButton.Primary
            ? new ProcessAccessDecision { Allow = true, Read = true, Write = true, OnlyThisProcess = true }
            : ProcessAccessDecision.Refuse;
    }

    private async Task<TrustDecision> AskTrustAsync(string title, string message)
    {
        DialogButton choice = await _dialogs.ShowMessageAsync(new MessageRequest
        {
            Title = title,
            Message = message,
            Severity = DialogSeverity.Warning,
            PrimaryText = _localizer[EngineStringKeys.Interactions.TrustAlways],
            Auxiliary1Text = _localizer[EngineStringKeys.Interactions.TrustOnce],
            SecondaryText = _localizer[EngineStringKeys.Interactions.TrustReject],
            DefaultButton = DialogButton.Secondary,
        }).ConfigureAwait(true);
        return choice switch
        {
            DialogButton.Primary => TrustDecision.AcceptAndRemember,
            DialogButton.Auxiliary1 => TrustDecision.AcceptOnce,
            _ => TrustDecision.Reject,
        };
    }

    private string Describe(InteractionRequest interaction, string body, string? serverMessage)
    {
        var parts = new List<string>();
        if (interaction.DriveName is { Length: > 0 } drive)
        {
            parts.Add(_localizer[UiStringKeys.Prompt.Drive] + ": " + drive);
        }

        if (body.Length > 0)
        {
            parts.Add(body);
        }

        if (serverMessage is { Length: > 0 })
        {
            parts.Add(serverMessage);
        }

        return string.Join(Environment.NewLine, parts);
    }
}
