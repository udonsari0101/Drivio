using System.Text.Json.Serialization;
using Drivio.Core.Drives;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Storage;

namespace Drivio.Core.Engine;

/// <summary>What the engine asks a client to do in front of the user.</summary>
/// <remarks>The numeric values are stable.</remarks>
[JsonConverter(typeof(JsonStringEnumConverter<InteractionKind>))]
public enum InteractionKind
{
    /// <summary>Open a sign-in page in the user's browser (<see cref="InteractionRequest.BrowserSignIn"/>). The engine waits for the browser's redirect itself.</summary>
    BrowserSignIn = 0,

    /// <summary>Show a browser window of the application and let the user sign in there (<see cref="InteractionRequest.EmbeddedSignIn"/>).</summary>
    EmbeddedSignIn = 1,

    /// <summary>Ask for one or more values: a one-time code, a key passphrase, credentials, the server's own questions (<see cref="InteractionRequest.Prompt"/>).</summary>
    Prompt = 2,

    /// <summary>Ask whether to trust the host key of an SSH server (<see cref="InteractionRequest.HostKey"/>).</summary>
    HostKey = 3,

    /// <summary>Ask whether to trust a server certificate that failed validation (<see cref="InteractionRequest.Certificate"/>).</summary>
    Certificate = 4,

    /// <summary>Ask whether a program may use a drive whose access is restricted to listed programs (<see cref="InteractionRequest.ProcessAccess"/>).</summary>
    ProcessAccess = 5,
}

/// <summary>A sign-in page to open in the user's browser.</summary>
/// <remarks>
/// The engine has started a listener for the redirect and built the page address; all the client does is
/// open the address in the browser the settings name and tell the engine whether that worked. The sign-in
/// then happens in the browser. The interaction stays alive - shown by the client as "waiting for sign-in"
/// with the options to cancel and to extend the wait - until the engine reports its end.
/// </remarks>
public sealed record BrowserSignInRequest
{
    /// <summary>The page to open. It contains no secret of the product; it may identify the account being signed in.</summary>
    public required Uri AuthorizationUri { get; init; }

    /// <summary>The id of the browser to use (<c>InstalledBrowser.Id</c>), or <c>default</c> for the system's default browser.</summary>
    public string BrowserId { get; init; } = "default";

    /// <summary>Require a private window; opening an ordinary window is not an acceptable fallback.</summary>
    public bool UsePrivateWindow { get; init; }

    /// <summary>The name of the service being signed in to, for the waiting text. Not translated; <see langword="null"/> for a generic text.</summary>
    public string? ServiceName { get; init; }
}

/// <summary>Whether the sign-in page could be opened.</summary>
/// <param name="Opened">True when the browser was started with the page.</param>
/// <param name="FailureKey">String key of the reason when it was not (<see cref="EngineStringKeys.Interactions"/>); otherwise <see langword="null"/>.</param>
public sealed record BrowserSignInResult(bool Opened, string? FailureKey = null);

/// <summary>
/// One request of the engine to be carried out in front of the user. Immutable and serialisable; exactly the
/// member that belongs to <see cref="Kind"/> is present.
/// </summary>
public sealed record InteractionRequest
{
    /// <summary>Identifies the interaction until it has ended.</summary>
    public required Guid Id { get; init; }

    /// <summary>What is asked for.</summary>
    public required InteractionKind Kind { get; init; }

    /// <summary>The drive (or draft) the interaction is for; <see langword="null"/> when it concerns no single drive.</summary>
    public Guid? DriveId { get; init; }

    /// <summary>The drive's name, for the title of what is shown; <see langword="null"/> when unknown.</summary>
    public string? DriveName { get; init; }

    /// <summary>The catalogue key of the drive's storage kind, for the icon of what is shown; <see langword="null"/> when unknown.</summary>
    public string? StorageKey { get; init; }

    /// <summary>When the engine raised the request (UTC).</summary>
    public DateTimeOffset CreatedUtc { get; init; }

    /// <summary>When the engine gives up waiting (UTC); the client shows the remaining time. <see langword="null"/> when there is no limit.</summary>
    public DateTimeOffset? ExpiresUtc { get; init; }

    /// <summary>The page to open, for <see cref="InteractionKind.BrowserSignIn"/>.</summary>
    public BrowserSignInRequest? BrowserSignIn { get; init; }

    /// <summary>The window to show, for <see cref="InteractionKind.EmbeddedSignIn"/>.</summary>
    public EmbeddedBrowserRequest? EmbeddedSignIn { get; init; }

    /// <summary>The values to ask for, for <see cref="InteractionKind.Prompt"/>.</summary>
    public UserPromptRequest? Prompt { get; init; }

    /// <summary>The host key to decide about, for <see cref="InteractionKind.HostKey"/>.</summary>
    public HostKeyPrompt? HostKey { get; init; }

    /// <summary>The certificate to decide about, for <see cref="InteractionKind.Certificate"/>.</summary>
    public CertificatePrompt? Certificate { get; init; }

    /// <summary>The program and the access it wants, for <see cref="InteractionKind.ProcessAccess"/>.</summary>
    public ProcessAccessRequest? ProcessAccess { get; init; }
}

/// <summary>How a client's handling of an interaction ended.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<InteractionOutcome>))]
public enum InteractionOutcome
{
    /// <summary>The client did what was asked; the member of <see cref="InteractionResponse"/> that belongs to the kind holds the answer.</summary>
    Completed = 0,

    /// <summary>The user closed the window or pressed "cancel".</summary>
    Cancelled = 1,

    /// <summary>This client cannot do what is asked (no embedded browser, no window to show a question in). The engine tries another handler, or fails the operation with "interaction required".</summary>
    Unavailable = 2,

    /// <summary>The client tried and failed for a technical reason (<see cref="InteractionResponse.FailureKey"/>).</summary>
    Failed = 3,
}

/// <summary>
/// A client's answer to an <see cref="InteractionRequest"/>. This is one of the few records that carry
/// secrets (prompt answers, session cookies); it travels from the client to the engine only.
/// </summary>
public sealed record InteractionResponse
{
    /// <summary>The interaction answered.</summary>
    public required Guid Id { get; init; }

    /// <summary>How it ended.</summary>
    public required InteractionOutcome Outcome { get; init; }

    /// <summary>Whether the page was opened, for <see cref="InteractionKind.BrowserSignIn"/>.</summary>
    public BrowserSignInResult? BrowserSignIn { get; init; }

    /// <summary>What came back from the window, for <see cref="InteractionKind.EmbeddedSignIn"/>. Confidential.</summary>
    public EmbeddedBrowserResult? EmbeddedSignIn { get; init; }

    /// <summary>The user's answers, for <see cref="InteractionKind.Prompt"/>. Confidential.</summary>
    public UserPromptResponse? Prompt { get; init; }

    /// <summary>The user's decision, for <see cref="InteractionKind.HostKey"/> and <see cref="InteractionKind.Certificate"/>.</summary>
    public TrustDecision? Trust { get; init; }

    /// <summary>The user's decision, for <see cref="InteractionKind.ProcessAccess"/>.</summary>
    public ProcessAccessDecision? ProcessAccess { get; init; }

    /// <summary>String key of the reason, for <see cref="InteractionOutcome.Failed"/> and <see cref="InteractionOutcome.Unavailable"/>; otherwise <see langword="null"/>.</summary>
    public string? FailureKey { get; init; }

    /// <summary>Hides the answers.</summary>
    /// <returns>A text that names only the interaction and its outcome.</returns>
    public override string ToString() => $"InteractionResponse {{ Id = {Id}, Outcome = {Outcome} }}";

    /// <summary>The answer "the user cancelled".</summary>
    /// <param name="id">The interaction.</param>
    /// <returns>The response.</returns>
    public static InteractionResponse Cancelled(Guid id) => new() { Id = id, Outcome = InteractionOutcome.Cancelled };

    /// <summary>The answer "this client cannot do that".</summary>
    /// <param name="id">The interaction.</param>
    /// <param name="failureKey">String key of the reason; may be <see langword="null"/>.</param>
    /// <returns>The response.</returns>
    public static InteractionResponse Unavailable(Guid id, string? failureKey = null) =>
        new() { Id = id, Outcome = InteractionOutcome.Unavailable, FailureKey = failureKey };
}

/// <summary>Where an interaction stands.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<InteractionState>))]
public enum InteractionState
{
    /// <summary>Raised; waiting for a handler to take it or to answer.</summary>
    Pending = 0,

    /// <summary>A browser sign-in whose page was opened: the engine waits for the user to finish in the browser.</summary>
    WaitingForBrowser = 1,

    /// <summary>Answered; the operation that asked continues. Final.</summary>
    Completed = 2,

    /// <summary>Cancelled by the user or by a client. Final.</summary>
    Cancelled = 3,

    /// <summary>Nobody answered before <see cref="InteractionRequest.ExpiresUtc"/>. Final.</summary>
    TimedOut = 4,

    /// <summary>The engine no longer needs the answer: the operation that asked was cancelled, the application was locked, or the engine is stopping. A client closes what it shows for it. Final.</summary>
    Withdrawn = 5,
}

/// <summary>The state of one interaction, as announced to every client.</summary>
/// <param name="Request">The request (with its current <see cref="InteractionRequest.ExpiresUtc"/>).</param>
/// <param name="State">Where it stands.</param>
/// <param name="HandlerClientId">The client that is handling it; <see langword="null"/> while none is.</param>
public sealed record InteractionStatus(InteractionRequest Request, InteractionState State, Guid? HandlerClientId = null)
{
    /// <summary>True for the final states.</summary>
    [JsonIgnore]
    public bool IsFinished => State is InteractionState.Completed or InteractionState.Cancelled
        or InteractionState.TimedOut or InteractionState.Withdrawn;
}

/// <summary>What a client registers to carry out interactions.</summary>
/// <remarks>
/// Implemented by the user interface. Every method is called on an arbitrary thread; the implementation
/// moves to its own user-interface thread. The cancellation token is signalled when the engine withdraws the
/// interaction: the implementation closes what it shows and may return anything. An implementation that
/// cannot do what a method asks throws <see cref="NotSupportedException"/>, which is reported to the engine
/// as <see cref="InteractionOutcome.Unavailable"/>; a user who cancels is reported by returning
/// <see langword="null"/> (or <see cref="TrustDecision.Reject"/>, or a refusing
/// <see cref="ProcessAccessDecision"/>), or by throwing <see cref="OperationCanceledException"/>. Nothing the
/// user typed is logged.
/// </remarks>
public interface IInteractionHandler
{
    /// <summary>Opens a sign-in page in the browser the request names and returns as soon as the browser was started.</summary>
    /// <param name="interaction">The interaction, for titles and for the waiting state.</param>
    /// <param name="request">The page and the browser.</param>
    /// <param name="cancellationToken">Signalled when the engine withdraws the interaction.</param>
    /// <returns>Whether the browser was started.</returns>
    ValueTask<BrowserSignInResult> OpenSignInBrowserAsync(InteractionRequest interaction, BrowserSignInRequest request, CancellationToken cancellationToken);

    /// <summary>Shows a browser window of the application and returns when the sign-in reached a completion address.</summary>
    /// <param name="interaction">The interaction.</param>
    /// <param name="request">Where to start, when to stop, which cookies to hand back.</param>
    /// <param name="cancellationToken">Signalled when the engine withdraws the interaction; closes the window.</param>
    /// <returns>What came back, or <see langword="null"/> when the user closed the window.</returns>
    ValueTask<EmbeddedBrowserResult?> ShowEmbeddedSignInAsync(InteractionRequest interaction, EmbeddedBrowserRequest request, CancellationToken cancellationToken);

    /// <summary>Asks the user for one or more values.</summary>
    /// <param name="interaction">The interaction.</param>
    /// <param name="request">What to ask.</param>
    /// <param name="cancellationToken">Signalled when the engine withdraws the interaction; closes the prompt.</param>
    /// <returns>The answers, or <see langword="null"/> when the user cancelled.</returns>
    ValueTask<UserPromptResponse?> PromptAsync(InteractionRequest interaction, UserPromptRequest request, CancellationToken cancellationToken);

    /// <summary>Asks the user whether to trust an SSH host key.</summary>
    /// <param name="interaction">The interaction.</param>
    /// <param name="prompt">The key and why it needs a decision.</param>
    /// <param name="cancellationToken">Signalled when the engine withdraws the interaction.</param>
    /// <returns>The decision; a closed prompt counts as <see cref="TrustDecision.Reject"/>.</returns>
    ValueTask<TrustDecision> ConfirmHostKeyAsync(InteractionRequest interaction, HostKeyPrompt prompt, CancellationToken cancellationToken);

    /// <summary>Asks the user whether to trust a server certificate that failed validation.</summary>
    /// <param name="interaction">The interaction.</param>
    /// <param name="prompt">The certificate and what is wrong with it.</param>
    /// <param name="cancellationToken">Signalled when the engine withdraws the interaction.</param>
    /// <returns>The decision; a closed prompt counts as <see cref="TrustDecision.Reject"/>.</returns>
    ValueTask<TrustDecision> ConfirmCertificateAsync(InteractionRequest interaction, CertificatePrompt prompt, CancellationToken cancellationToken);

    /// <summary>Asks the user whether a program may use a restricted drive.</summary>
    /// <param name="interaction">The interaction.</param>
    /// <param name="request">The program and the access it wants.</param>
    /// <param name="cancellationToken">Signalled when the engine withdraws the interaction.</param>
    /// <returns>The decision; a closed prompt counts as <see cref="ProcessAccessDecision.Refuse"/>.</returns>
    ValueTask<ProcessAccessDecision> AskProcessAccessAsync(InteractionRequest interaction, ProcessAccessRequest request, CancellationToken cancellationToken);
}

/// <summary>Time limits of interactions. This product's own choices.</summary>
public static class InteractionLimits
{
    /// <summary>How long the engine waits for the answer to a question (prompt, host key, certificate): 5 minutes. Equal to <see cref="DriveStateMachine.SignInTimeout"/>.</summary>
    public static TimeSpan PromptTimeout => DriveStateMachine.SignInTimeout;

    /// <summary>How long the engine waits for the answer to a process-access question before it refuses the program: 60 seconds. The program that asked is blocked meanwhile.</summary>
    public static TimeSpan ProcessAccessTimeout => TimeSpan.FromSeconds(60);

    /// <summary>The longest single extension of a waiting browser sign-in: 10 minutes.</summary>
    public static TimeSpan MaxExtension => TimeSpan.FromMinutes(10);

    /// <summary>The longest a browser sign-in can be kept waiting in total, extensions included: 30 minutes.</summary>
    public static TimeSpan MaxBrowserSignInWait => TimeSpan.FromMinutes(30);
}

/// <summary>
/// Turns interaction requests into calls of an <see cref="IInteractionHandler"/> and its answers into
/// responses. Pure apart from the handler it calls; used by engines that call a handler directly and by
/// control-channel clients that receive requests as events.
/// </summary>
public static class InteractionDispatcher
{
    /// <summary>Carries one interaction out with a handler.</summary>
    /// <param name="handler">The handler; must not be <see langword="null"/>.</param>
    /// <param name="request">The request; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Signalled when the engine withdraws the interaction.</param>
    /// <returns>
    /// The response. Never throws for what the handler does: <see cref="NotSupportedException"/> becomes
    /// <see cref="InteractionOutcome.Unavailable"/>, cancellation becomes
    /// <see cref="InteractionOutcome.Cancelled"/>, any other exception becomes
    /// <see cref="InteractionOutcome.Failed"/> with <see cref="EngineStringKeys.Interactions.Failed"/>. A
    /// request whose member for its kind is missing, or whose kind this build does not know, is answered
    /// <see cref="InteractionOutcome.Unavailable"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static async ValueTask<InteractionResponse> DispatchAsync(
        IInteractionHandler handler, InteractionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(request);

        try
        {
            switch (request.Kind)
            {
                case InteractionKind.BrowserSignIn when request.BrowserSignIn is { } browser:
                {
                    BrowserSignInResult result = await handler.OpenSignInBrowserAsync(request, browser, cancellationToken).ConfigureAwait(false);
                    return new InteractionResponse
                    {
                        Id = request.Id,
                        Outcome = result.Opened ? InteractionOutcome.Completed : InteractionOutcome.Failed,
                        BrowserSignIn = result,
                        FailureKey = result.Opened ? null : result.FailureKey ?? EngineStringKeys.Interactions.BrowserNotStarted,
                    };
                }

                case InteractionKind.EmbeddedSignIn when request.EmbeddedSignIn is { } embedded:
                {
                    EmbeddedBrowserResult? result = await handler.ShowEmbeddedSignInAsync(request, embedded, cancellationToken).ConfigureAwait(false);
                    return result is null
                        ? InteractionResponse.Cancelled(request.Id)
                        : new InteractionResponse { Id = request.Id, Outcome = InteractionOutcome.Completed, EmbeddedSignIn = result };
                }

                case InteractionKind.Prompt when request.Prompt is { } prompt:
                {
                    UserPromptResponse? result = await handler.PromptAsync(request, prompt, cancellationToken).ConfigureAwait(false);
                    return result is null
                        ? InteractionResponse.Cancelled(request.Id)
                        : new InteractionResponse { Id = request.Id, Outcome = InteractionOutcome.Completed, Prompt = result };
                }

                case InteractionKind.HostKey when request.HostKey is { } hostKey:
                {
                    TrustDecision decision = await handler.ConfirmHostKeyAsync(request, hostKey, cancellationToken).ConfigureAwait(false);
                    return new InteractionResponse { Id = request.Id, Outcome = InteractionOutcome.Completed, Trust = decision };
                }

                case InteractionKind.Certificate when request.Certificate is { } certificate:
                {
                    TrustDecision decision = await handler.ConfirmCertificateAsync(request, certificate, cancellationToken).ConfigureAwait(false);
                    return new InteractionResponse { Id = request.Id, Outcome = InteractionOutcome.Completed, Trust = decision };
                }

                case InteractionKind.ProcessAccess when request.ProcessAccess is { } access:
                {
                    ProcessAccessDecision decision = await handler.AskProcessAccessAsync(request, access, cancellationToken).ConfigureAwait(false);
                    return new InteractionResponse { Id = request.Id, Outcome = InteractionOutcome.Completed, ProcessAccess = decision };
                }

                default:
                    return InteractionResponse.Unavailable(request.Id, EngineStringKeys.Interactions.Unsupported);
            }
        }
        catch (OperationCanceledException)
        {
            return InteractionResponse.Cancelled(request.Id);
        }
        catch (NotSupportedException)
        {
            return InteractionResponse.Unavailable(request.Id, EngineStringKeys.Interactions.Unsupported);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new InteractionResponse
            {
                Id = request.Id,
                Outcome = InteractionOutcome.Failed,
                FailureKey = EngineStringKeys.Interactions.Failed,
            };
        }
    }
}

/// <summary>
/// The way the engine gets something done in front of the user on behalf of a storage provider or a drive:
/// opening the sign-in browser, showing an embedded sign-in window, asking for a one-time code, a passphrase
/// or credentials, confirming a host key or a certificate, asking whether a program may use a restricted
/// drive.
/// </summary>
/// <remarks>
/// <para><b>Flow.</b> The engine raises an <see cref="InteractionRequest"/> and waits. A client that
/// registered a handler carries it out and answers; the operation that asked (a connect, a sign-in, a file
/// open) continues with the answer. Inside the engine this broker is what stands behind the provider-facing
/// <see cref="IInteractiveAuthorizer"/>, <see cref="IUserPrompt"/> and <see cref="IProcessAccessPrompt"/>.</para>
/// <para><b>Routing.</b> Requests go to one handler at a time: the handler of the client that started the
/// operation when it has one, otherwise the handler registered last. A handler that answers
/// <see cref="InteractionOutcome.Unavailable"/> passes the request on to the next one. With no handler at
/// all - nobody is at the screen - the request is not raised: the operation fails at once with
/// <see cref="StorageErrorKind.InteractionRequired"/> and a drive that needs the user goes to
/// <see cref="DriveState.SignInRequired"/>.</para>
/// <para><b>Ending.</b> Every interaction ends exactly once, in one of the final states of
/// <see cref="InteractionState"/>, announced to all clients through <see cref="InteractionChanged"/>. It
/// ends unanswered when its time limit passes (the operation fails with
/// <see cref="EngineErrorKind.PromptTimeout"/>), when the operation that asked is cancelled, when the
/// handling client detaches (the request then returns to <see cref="InteractionState.Pending"/> for another
/// handler, or is withdrawn), and when the application is locked: answering a question is a guarded
/// operation (<see cref="GuardedOperation.AnswerPrompt"/>) and pending questions are withdrawn.</para>
/// <para><b>Secrets.</b> Requests never contain a secret. Answers may (codes, passwords, session cookies);
/// they travel from the client to the engine only and are never logged.</para>
/// <para><b>Threading and errors.</b> Thread-safe. Handlers and <see cref="InteractionChanged"/> are called
/// on arbitrary threads. Outcomes are returned, not thrown. See <see cref="IDrivioEngine"/> for the
/// exceptions common to all members.</para>
/// </remarks>
public interface IInteractionBroker
{
    /// <summary>
    /// Raised for every change of an interaction's state, also for clients without a handler - so that every
    /// window can show "waiting for sign-in in the browser" on the drive concerned and close what it shows
    /// when the interaction ends.
    /// </summary>
    event EventHandler<EngineEventArgs<InteractionStatus>>? InteractionChanged;

    /// <summary>Registers a handler: from now on this client carries interactions out.</summary>
    /// <remarks>
    /// Interactions that are pending without a handler at that moment are handed to the new handler at once.
    /// A client registers at most one handler; registering again replaces it.
    /// </remarks>
    /// <param name="handler">The handler; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The registration; dispose it to stop handling. Interactions the handler was working on return to <see cref="InteractionState.Pending"/> or are withdrawn.</returns>
    ValueTask<IAsyncDisposable> RegisterHandlerAsync(IInteractionHandler handler, CancellationToken cancellationToken);

    /// <summary>Returns the interactions that have not ended.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Their states, oldest first; empty when there are none. Never <see langword="null"/>.</returns>
    ValueTask<IReadOnlyList<InteractionStatus>> GetPendingAsync(CancellationToken cancellationToken);

    /// <summary>Cancels an interaction on the user's behalf - the "cancel" of the waiting-for-sign-in state. The operation that asked fails as cancelled and shows no error.</summary>
    /// <param name="interactionId">The interaction.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Success, also when the interaction has already ended or never existed.</returns>
    ValueTask<EngineResult> CancelAsync(Guid interactionId, CancellationToken cancellationToken);

    /// <summary>Gives the user more time for a browser sign-in that is waiting.</summary>
    /// <param name="interactionId">The interaction.</param>
    /// <param name="extension">The time to add from now; capped at <see cref="InteractionLimits.MaxExtension"/> and by <see cref="InteractionLimits.MaxBrowserSignInWait"/> in total.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>
    /// The interaction's state with its new <see cref="InteractionRequest.ExpiresUtc"/>, or an error:
    /// <see cref="EngineErrorKind.NotSupported"/> for an interaction that is not a waiting browser sign-in or
    /// has ended, <see cref="EngineErrorKind.AppLocked"/>.
    /// </returns>
    ValueTask<EngineResult<InteractionStatus>> ExtendAsync(Guid interactionId, TimeSpan extension, CancellationToken cancellationToken);
}
