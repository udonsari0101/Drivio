using Drivio.Core.Engine;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.OAuth.Loopback;

/// <summary>
/// Opens a sign-in page in the user's browser on behalf of <see cref="LoopbackInteractiveAuthorizer"/>. In the
/// engine this is the interaction layer: it raises a <see cref="InteractionKind.BrowserSignIn"/> interaction
/// with the request (browser choice and private mode are already filled in from the settings), and the user
/// interface opens the browser.
/// </summary>
public interface ISignInBrowserLauncher
{
    /// <summary>
    /// Asks for the page to be opened and returns as soon as the browser was started (or could not be).
    /// </summary>
    /// <remarks>
    /// The sign-in itself then happens in the browser while the authorizer waits for the redirect. The
    /// implementation keeps its "waiting for sign-in" state until <see cref="BrowserSignInWait.Completion"/>
    /// finishes, and forwards the user's "more time" to <see cref="BrowserSignInWait.TryExtend"/> and "cancel"
    /// to <see cref="BrowserSignInWait.Cancel"/>.
    /// </remarks>
    /// <param name="request">The page, the browser and the private-window choice.</param>
    /// <param name="wait">The running wait.</param>
    /// <param name="cancellationToken">Signalled when the sign-in is abandoned (cancelled by its caller, timed out, cancelled by the user).</param>
    /// <returns>Whether the browser was started; when not, the string key of the reason.</returns>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.InteractionRequired"/> when nobody can show anything (no client with a
    /// handler, no desktop session); <see cref="StorageErrorKind.AuthenticationCanceled"/> when the user
    /// declined to open the page.
    /// </exception>
    ValueTask<BrowserSignInResult> OpenAsync(BrowserSignInRequest request, BrowserSignInWait wait, CancellationToken cancellationToken);
}

/// <summary>
/// The embedded-browser sign-in style (a browser window of the application). It lives in the user interface;
/// the engine reaches it through its interaction layer. <see cref="LoopbackInteractiveAuthorizer"/> forwards
/// <see cref="IInteractiveAuthorizer.AuthorizeInEmbeddedBrowserAsync"/> here.
/// </summary>
public interface IEmbeddedBrowserAuthorizer
{
    /// <summary>Shows the window and returns when the flow reached a completion address.</summary>
    /// <param name="request">Where to start, when to stop, which cookies to hand back.</param>
    /// <param name="cancellationToken">Closes the window.</param>
    /// <returns>What came back, or <c>null</c> when the user closed the window.</returns>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.NotSupported"/> when no embedded browser is available; <see cref="StorageErrorKind.InteractionRequired"/> when nothing can be shown.</exception>
    Task<EmbeddedBrowserResult?> AuthorizeAsync(EmbeddedBrowserRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// The prompt channel when nobody can be asked (an unattended connection): every question fails with
/// <see cref="StorageErrorKind.InteractionRequired"/>.
/// </summary>
public sealed class UnavailableUserPrompt : IUserPrompt
{
    /// <summary>The single instance.</summary>
    public static UnavailableUserPrompt Instance { get; } = new();

    private UnavailableUserPrompt()
    {
    }

    /// <inheritdoc />
    public Task<UserPromptResponse?> PromptAsync(UserPromptRequest request, CancellationToken cancellationToken) =>
        Task.FromException<UserPromptResponse?>(StorageException.InteractionRequired("an answer to a sign-in question"));

    /// <inheritdoc />
    public Task<TrustDecision> ConfirmHostKeyAsync(HostKeyPrompt prompt, CancellationToken cancellationToken) =>
        Task.FromException<TrustDecision>(StorageException.InteractionRequired("a decision about a host key"));

    /// <inheritdoc />
    public Task<TrustDecision> ConfirmCertificateAsync(CertificatePrompt prompt, CancellationToken cancellationToken) =>
        Task.FromException<TrustDecision>(StorageException.InteractionRequired("a decision about a certificate"));
}
