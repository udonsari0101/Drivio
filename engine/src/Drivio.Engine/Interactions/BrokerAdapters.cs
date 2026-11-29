using Microsoft.Extensions.Logging;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Settings;
using Drivio.Core.Storage;

namespace Drivio.Engine.Runtime;

/// <summary>A question of the engine that nobody answered in time. The connect that asked fails with "prompt time-out".</summary>
internal sealed class InteractionTimeoutException : StorageException
{
    public InteractionTimeoutException(string what)
        : base(StorageErrorKind.Timeout, what + " was not answered in time.")
    {
        IsTransient = false;
    }
}

/// <summary>Who an interaction is about: the drive (or draft) and its storage kind.</summary>
/// <param name="DriveId">The drive or draft.</param>
/// <param name="DriveName">The drive's name, for titles.</param>
/// <param name="StorageKey">The storage kind, for icons.</param>
internal sealed record InteractionSubject(Guid DriveId, string? DriveName, string? StorageKey);

/// <summary>Maps the end of an interaction to the outcome the provider-facing contracts expect.</summary>
internal static class InteractionOutcomes
{
    /// <summary>Throws for every end that is not an answer and not a cancellation by the user.</summary>
    public static void ThrowIfNotAnswered(InteractionEnd end, string what, CancellationToken cancellationToken)
    {
        switch (end.Reason)
        {
            case InteractionEndReason.Answered:
            case InteractionEndReason.UserCancelled:
                return;
            case InteractionEndReason.TimedOut:
                throw new InteractionTimeoutException(what);
            case InteractionEndReason.OperationCancelled:
                cancellationToken.ThrowIfCancellationRequested();
                throw new OperationCanceledException(what + " was withdrawn.");
            default:
                throw StorageException.InteractionRequired(what);
        }
    }
}

/// <summary>The in-app prompts of one drive, carried out by the clients through the broker.</summary>
internal sealed class BrokerUserPrompt : IUserPrompt
{
    private readonly InteractionBroker _broker;
    private readonly InteractionSubject _subject;

    public BrokerUserPrompt(InteractionBroker broker, InteractionSubject subject)
    {
        _broker = broker;
        _subject = subject;
    }

    public async Task<UserPromptResponse?> PromptAsync(UserPromptRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        InteractionEnd end = await _broker.AskAsync(NewRequest(InteractionKind.Prompt) with { Prompt = request }, InteractionLimits.PromptTimeout, cancellationToken).ConfigureAwait(false);
        InteractionOutcomes.ThrowIfNotAnswered(end, "A prompt", cancellationToken);
        return end.Reason == InteractionEndReason.Answered ? end.Response?.Prompt : null;
    }

    public async Task<TrustDecision> ConfirmHostKeyAsync(HostKeyPrompt prompt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        InteractionEnd end = await _broker.AskAsync(NewRequest(InteractionKind.HostKey) with { HostKey = prompt }, InteractionLimits.PromptTimeout, cancellationToken).ConfigureAwait(false);
        InteractionOutcomes.ThrowIfNotAnswered(end, "A host-key question", cancellationToken);
        return end.Response?.Trust ?? TrustDecision.Reject;
    }

    public async Task<TrustDecision> ConfirmCertificateAsync(CertificatePrompt prompt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        InteractionEnd end = await _broker.AskAsync(NewRequest(InteractionKind.Certificate) with { Certificate = prompt }, InteractionLimits.PromptTimeout, cancellationToken).ConfigureAwait(false);
        InteractionOutcomes.ThrowIfNotAnswered(end, "A certificate question", cancellationToken);
        return end.Response?.Trust ?? TrustDecision.Reject;
    }

    private InteractionRequest NewRequest(InteractionKind kind) => new()
    {
        Id = Guid.NewGuid(),
        Kind = kind,
        DriveId = _subject.DriveId,
        DriveName = _subject.DriveName,
        StorageKey = _subject.StorageKey,
    };
}

/// <summary>
/// The interactive side of signing in for one drive: the system browser with a loopback redirect, the
/// embedded sign-in window of a client, and the in-app prompts.
/// </summary>
internal sealed class BrokerAuthorizer : IInteractiveAuthorizer
{
    private readonly InteractionBroker _broker;
    private readonly InteractionSubject _subject;
    private readonly Func<AppSettings> _settings;
    private readonly ILogger _logger;
    private readonly Func<string, string?>? _text;

    /// <param name="broker">The interaction broker.</param>
    /// <param name="subject">The drive or draft the sign-in is for.</param>
    /// <param name="settings">The settings in force (the browser to use).</param>
    /// <param name="logger">The logger.</param>
    /// <param name="text">Looks the landing page's keys up in the user's language; <see langword="null"/> for English.</param>
    public BrokerAuthorizer(InteractionBroker broker, InteractionSubject subject, Func<AppSettings> settings, ILogger logger, Func<string, string?>? text = null)
    {
        _broker = broker;
        _subject = subject;
        _settings = settings;
        _logger = logger;
        _text = text;
        Prompt = new BrokerUserPrompt(broker, subject);
    }

    public IUserPrompt Prompt { get; }

    public async Task<AuthorizationCallback> AuthorizeInBrowserAsync(BrowserAuthorizationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        using var listener = LoopbackListener.Start(request.Loopback, _logger, _text, request.ExpectedState);
        Uri page = request.BuildAuthorizationUri(listener.RedirectUri);
        BrowserSettings browser = _settings().Browser;

        var interaction = new InteractionRequest
        {
            Id = Guid.NewGuid(),
            Kind = InteractionKind.BrowserSignIn,
            DriveId = _subject.DriveId,
            DriveName = _subject.DriveName,
            StorageKey = _subject.StorageKey,
            BrowserSignIn = new BrowserSignInRequest
            {
                AuthorizationUri = page,
                BrowserId = string.IsNullOrWhiteSpace(browser.BrowserId) ? BrowserSettings.DefaultBrowserId : browser.BrowserId,
                UsePrivateWindow = browser.UsePrivateWindow,
                ServiceName = request.ServiceName,
            },
        };

        using BrowserInteraction? signIn = _broker.StartBrowser(interaction, request.Loopback.Timeout, cancellationToken, out InteractionEnd? refusal);
        if (signIn is null)
        {
            InteractionOutcomes.ThrowIfNotAnswered(refusal!, "A browser sign-in", cancellationToken);
            throw StorageException.InteractionRequired("A browser sign-in");
        }

        using var listening = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<AuthorizationCallback> callback = listener.WaitForCallbackAsync(listening.Token);
        try
        {
            Task first = await Task.WhenAny(callback, signIn.Ended, signIn.Opened).ConfigureAwait(false);
            if (first == signIn.Opened && signIn.Opened.Result.Outcome is not InteractionOutcome.Completed)
            {
                // The browser could not be started; the interaction has ended with it.
                InteractionEnd failed = await signIn.Ended.ConfigureAwait(false);
                ThrowForEnd(failed, cancellationToken);
            }

            first = await Task.WhenAny(callback, signIn.Ended).ConfigureAwait(false);
            if (first == callback)
            {
                AuthorizationCallback result = await callback.ConfigureAwait(false);
                if (request.ExpectedState is { } expected && !string.Equals(result.State, expected, StringComparison.Ordinal))
                {
                    signIn.Abort();
                    throw new StorageException(StorageErrorKind.AuthenticationRequired, "The sign-in answer did not carry the expected state value.");
                }

                signIn.Complete();
                return result;
            }

            ThrowForEnd(await signIn.Ended.ConfigureAwait(false), cancellationToken);
            throw StorageException.InteractionRequired("A browser sign-in");
        }
        finally
        {
            await listening.CancelAsync().ConfigureAwait(false);
            try
            {
                await callback.ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is OperationCanceledException or StorageException or IOException or System.Net.Sockets.SocketException or ObjectDisposedException)
            {
                // The listener stopped; nothing more is expected from it.
            }
        }
    }

    public async Task<EmbeddedBrowserResult> AuthorizeInEmbeddedBrowserAsync(EmbeddedBrowserRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var interaction = new InteractionRequest
        {
            Id = Guid.NewGuid(),
            Kind = InteractionKind.EmbeddedSignIn,
            DriveId = _subject.DriveId,
            DriveName = _subject.DriveName,
            StorageKey = _subject.StorageKey,
            EmbeddedSignIn = request,
        };

        InteractionEnd end = await _broker.AskAsync(interaction, request.Timeout, cancellationToken).ConfigureAwait(false);
        switch (end.Reason)
        {
            case InteractionEndReason.Answered when end.Response?.EmbeddedSignIn is { } result:
                return result;
            case InteractionEndReason.UserCancelled:
                throw StorageException.AuthenticationCanceled();
            case InteractionEndReason.NoHandler when end.Response?.Outcome == InteractionOutcome.Unavailable:
                throw StorageException.NotSupported("The embedded sign-in window");
            default:
                InteractionOutcomes.ThrowIfNotAnswered(end, "An embedded sign-in", cancellationToken);
                throw StorageException.AuthenticationCanceled();
        }
    }

    private static void ThrowForEnd(InteractionEnd end, CancellationToken cancellationToken)
    {
        if (end.Reason == InteractionEndReason.UserCancelled)
        {
            throw StorageException.AuthenticationCanceled();
        }

        if (end.Reason == InteractionEndReason.Failed)
        {
            throw new StorageException(StorageErrorKind.InteractionRequired, "The sign-in page could not be opened.")
            {
                DetailKey = end.Response?.FailureKey,
            };
        }

        InteractionOutcomes.ThrowIfNotAnswered(end, "A browser sign-in", cancellationToken);
    }
}

/// <summary>Asks the user about programs that a drive's access policy leaves open; refuses when nobody answers.</summary>
internal sealed class BrokerProcessAccessPrompt : IProcessAccessPrompt
{
    private readonly InteractionBroker _broker;
    private readonly InteractionSubject _subject;
    private readonly ILogger _logger;

    public BrokerProcessAccessPrompt(InteractionBroker broker, InteractionSubject subject, ILogger logger)
    {
        _broker = broker;
        _subject = subject;
        _logger = logger;
    }

    public async ValueTask<ProcessAccessDecision> AskAsync(ProcessAccessRequest request, CancellationToken cancellationToken)
    {
        try
        {
            InteractionEnd end = await _broker.AskAsync(
                new InteractionRequest
                {
                    Id = Guid.NewGuid(),
                    Kind = InteractionKind.ProcessAccess,
                    DriveId = _subject.DriveId,
                    DriveName = _subject.DriveName,
                    StorageKey = _subject.StorageKey,
                    ProcessAccess = request,
                },
                InteractionLimits.ProcessAccessTimeout,
                cancellationToken).ConfigureAwait(false);
            return end.Reason == InteractionEndReason.Answered && end.Response?.ProcessAccess is { } decision
                ? decision
                : ProcessAccessDecision.Refuse;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "A process-access question failed; the program is refused.");
            return ProcessAccessDecision.Refuse;
        }
    }
}
