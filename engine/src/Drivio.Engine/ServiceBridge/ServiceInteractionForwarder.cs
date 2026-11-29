using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Settings;
using Drivio.Engine.Platform;
using Drivio.Engine.Runtime;

namespace Drivio.Engine.ServiceBridge;

/// <summary>
/// Carries out, in the user's own session, what the service's engine of the user's public drives needs done
/// in front of the user: questions (prompts, host keys, certificates, program access, the embedded sign-in
/// window) are raised on the per-user engine's own interaction broker - so that every window of the user
/// shows them exactly like the engine's own - and a browser sign-in page is opened in the user's browser.
/// </summary>
/// <remarks>
/// The service waits for the browser's redirect itself: its listener is on the loopback address of the
/// machine, which the browser of every session reaches. Nothing the user answers is logged.
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed class ServiceInteractionForwarder : IInteractionHandler
{
    private readonly IInteractionBroker _broker;
    private readonly IEngineSettingsService _settings;
    private readonly Func<ProcessStartInfo, bool> _launchBrowser;
    private readonly ILogger _logger;

    /// <summary>Creates the forwarder.</summary>
    /// <param name="broker">The per-user engine's broker.</param>
    /// <param name="settings">The per-user engine's browser inventory.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="launchBrowser">Starts a prepared browser command; <see langword="null"/> for the operating-system launcher.</param>
    public ServiceInteractionForwarder(IInteractionBroker broker, IEngineSettingsService settings, ILogger logger, Func<ProcessStartInfo, bool>? launchBrowser = null)
    {
        ArgumentNullException.ThrowIfNull(broker);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(logger);
        _broker = broker;
        _settings = settings;
        _logger = logger;
        _launchBrowser = launchBrowser ?? LaunchBrowser;
    }

    /// <inheritdoc />
    public async ValueTask<BrowserSignInResult> OpenSignInBrowserAsync(InteractionRequest interaction, BrowserSignInRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        InstalledBrowser? browser = null;
        bool systemDefault = string.Equals(request.BrowserId, BrowserSettings.DefaultBrowserId, StringComparison.OrdinalIgnoreCase);
        if (!systemDefault || request.UsePrivateWindow)
        {
            try
            {
                IReadOnlyList<InstalledBrowser> browsers = await _settings.GetInstalledBrowsersAsync(cancellationToken).ConfigureAwait(false);
                browser = BrowserSignInLaunch.Select(request.BrowserId, request.UsePrivateWindow, browsers);
            }
            catch (EngineException exception)
            {
                _logger.LogWarning(exception, "The installed browsers could not be read for a public drive sign-in.");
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
            bool opened = _launchBrowser(start);
            if (opened)
            {
                return new BrowserSignInResult(true);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            _logger.LogWarning(exception, "The sign-in page of a public drive could not be opened.");
        }

        return new BrowserSignInResult(false, EngineStringKeys.Interactions.BrowserNotStarted);
    }

    /// <inheritdoc />
    public async ValueTask<EmbeddedBrowserResult?> ShowEmbeddedSignInAsync(InteractionRequest interaction, EmbeddedBrowserRequest request, CancellationToken cancellationToken)
    {
        InteractionResponse response = await AskAsync(interaction, InteractionLimits.PromptTimeout, cancellationToken).ConfigureAwait(false);
        return response.Outcome == InteractionOutcome.Completed ? response.EmbeddedSignIn : Refuse<EmbeddedBrowserResult?>(response, null);
    }

    /// <inheritdoc />
    public async ValueTask<UserPromptResponse?> PromptAsync(InteractionRequest interaction, UserPromptRequest request, CancellationToken cancellationToken)
    {
        InteractionResponse response = await AskAsync(interaction, InteractionLimits.PromptTimeout, cancellationToken).ConfigureAwait(false);
        return response.Outcome == InteractionOutcome.Completed ? response.Prompt : Refuse<UserPromptResponse?>(response, null);
    }

    /// <inheritdoc />
    public async ValueTask<TrustDecision> ConfirmHostKeyAsync(InteractionRequest interaction, HostKeyPrompt prompt, CancellationToken cancellationToken)
    {
        InteractionResponse response = await AskAsync(interaction, InteractionLimits.PromptTimeout, cancellationToken).ConfigureAwait(false);
        return response.Outcome == InteractionOutcome.Completed ? response.Trust ?? TrustDecision.Reject : Refuse(response, TrustDecision.Reject);
    }

    /// <inheritdoc />
    public async ValueTask<TrustDecision> ConfirmCertificateAsync(InteractionRequest interaction, CertificatePrompt prompt, CancellationToken cancellationToken)
    {
        InteractionResponse response = await AskAsync(interaction, InteractionLimits.PromptTimeout, cancellationToken).ConfigureAwait(false);
        return response.Outcome == InteractionOutcome.Completed ? response.Trust ?? TrustDecision.Reject : Refuse(response, TrustDecision.Reject);
    }

    /// <inheritdoc />
    public async ValueTask<ProcessAccessDecision> AskProcessAccessAsync(InteractionRequest interaction, ProcessAccessRequest request, CancellationToken cancellationToken)
    {
        InteractionResponse response = await AskAsync(interaction, InteractionLimits.ProcessAccessTimeout, cancellationToken).ConfigureAwait(false);
        return response.Outcome == InteractionOutcome.Completed
            ? response.ProcessAccess ?? ProcessAccessDecision.Refuse
            : Refuse(response, ProcessAccessDecision.Refuse);
    }

    /// <summary>Raises a question on the broker and turns how it ended into the answer the service expects.</summary>
    private async Task<InteractionResponse> AskAsync(InteractionRequest interaction, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(interaction);
        if (_broker is not InteractionBroker broker)
        {
            throw new NotSupportedException("This engine cannot raise questions for the service.");
        }

        // The question gets an id of this engine; the answer goes back under the service's id.
        InteractionEnd end = await broker.AskAsync(interaction with { Id = Guid.NewGuid() }, timeout, cancellationToken).ConfigureAwait(false);
        return end.Reason switch
        {
            InteractionEndReason.Answered when end.Response is { } response => response with { Id = interaction.Id },
            InteractionEndReason.UserCancelled or InteractionEndReason.TimedOut or InteractionEndReason.OperationCancelled => InteractionResponse.Cancelled(interaction.Id),
            InteractionEndReason.Failed => new InteractionResponse { Id = interaction.Id, Outcome = InteractionOutcome.Failed, FailureKey = EngineStringKeys.Interactions.Failed },
            _ => InteractionResponse.Unavailable(interaction.Id, EngineStringKeys.Interactions.Unsupported),
        };
    }

    private static T Refuse<T>(InteractionResponse response, T cancelledValue) => response.Outcome switch
    {
        InteractionOutcome.Cancelled => cancelledValue,
        InteractionOutcome.Unavailable => throw new NotSupportedException("Nobody in the user's session can carry out the interaction."),
        _ => throw new InvalidOperationException("The interaction failed in the user's session."),
    };

    private static bool LaunchBrowser(ProcessStartInfo start)
    {
        if (start.FileName is not { Length: > 0 })
        {
            return false;
        }

        using Process? process = Process.Start(start);
        return process is not null;
    }
}
