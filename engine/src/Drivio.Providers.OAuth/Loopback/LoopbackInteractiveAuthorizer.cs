using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Drivio.Core.Engine;
using Drivio.Core.Providers;
using Drivio.Core.Settings;
using Drivio.Core.Storage;

namespace Drivio.Providers.OAuth.Loopback;

/// <summary>What a <see cref="LoopbackInteractiveAuthorizer"/> is built from besides its launcher.</summary>
public sealed record LoopbackAuthorizerOptions
{
    /// <summary>The current browser settings (which browser, private window or not), read at each sign-in; <c>null</c> for the system's default browser in a normal window.</summary>
    public Func<BrowserSettings>? BrowserSettings { get; init; }

    /// <summary>Looks a string key up in the user's language, for the landing page (<see cref="SignInLandingPage"/>); <c>null</c> for built-in English.</summary>
    public Func<string, string?>? Text { get; init; }

    /// <summary>The in-app prompt channel; <c>null</c> for one that fails every question with "interaction required".</summary>
    public IUserPrompt? Prompt { get; init; }

    /// <summary>The embedded-browser sign-in of the user interface; <c>null</c> when there is none (such sign-ins then fail with "not supported").</summary>
    public IEmbeddedBrowserAuthorizer? EmbeddedBrowser { get; init; }

    /// <summary>The logger factory.</summary>
    public ILoggerFactory LoggerFactory { get; init; } = NullLoggerFactory.Instance;

    /// <summary>The clock of the sign-in time limits.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>How long one connection to the loopback listener may take to send its request.</summary>
    public TimeSpan ConnectionTimeout { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// The engine-side implementation of <see cref="IInteractiveAuthorizer"/> for the system-browser style:
/// starts the loopback listener, builds the consent address, asks the interaction layer to open it in the
/// browser the settings name (optionally in a private window), waits for the redirect, answers it with the
/// landing page and always releases the listener. The embedded-browser and prompt styles are forwarded to the
/// interfaces given in the options.
/// </summary>
/// <remarks>
/// Outcomes, as the contract defines them: the user cancelling the wait is
/// <see cref="StorageErrorKind.AuthenticationCanceled"/>; the time limit (extendable through
/// <see cref="BrowserSignInWait.TryExtend"/>) is <see cref="StorageErrorKind.Timeout"/>; a callback with another
/// <c>state</c> is <see cref="StorageErrorKind.AuthenticationRequired"/>; the caller's cancellation is an
/// <see cref="OperationCanceledException"/>; an <c>error</c> in the callback is returned, not interpreted.
/// Nothing that came back from the browser is logged. Thread-safe; sign-ins may run concurrently.
/// </remarks>
public sealed class LoopbackInteractiveAuthorizer : IInteractiveAuthorizer
{
    private readonly ISignInBrowserLauncher _launcher;
    private readonly LoopbackAuthorizerOptions _options;
    private readonly ILogger _logger;

    /// <summary>Creates the authorizer.</summary>
    /// <param name="launcher">Opens the consent page in the browser (in the engine: the interaction layer).</param>
    /// <param name="options">Browser settings, texts, prompt and embedded-browser channels; <c>null</c> for the defaults.</param>
    public LoopbackInteractiveAuthorizer(ISignInBrowserLauncher launcher, LoopbackAuthorizerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(launcher);
        _launcher = launcher;
        _options = options ?? new LoopbackAuthorizerOptions();
        _logger = _options.LoggerFactory.CreateLogger<LoopbackInteractiveAuthorizer>();
    }

    /// <inheritdoc />
    public IUserPrompt Prompt => _options.Prompt ?? UnavailableUserPrompt.Instance;

    /// <inheritdoc />
    public async Task<AuthorizationCallback> AuthorizeInBrowserAsync(BrowserAuthorizationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.BuildAuthorizationUri);
        cancellationToken.ThrowIfCancellationRequested();
        LoopbackOptions loopback = request.Loopback ?? LoopbackOptions.Default;
        if (loopback.Timeout <= TimeSpan.Zero)
        {
            throw new ArgumentException("The sign-in time limit must be positive.", nameof(request));
        }

        string service = request.ServiceName ?? "the service";
        LoopbackRedirectListener listener = LoopbackRedirectListener.Start(loopback, _options.ConnectionTimeout, _logger);
        await using (listener.ConfigureAwait(false))
        {
            Uri redirect = listener.RedirectUri;
            Uri page = request.BuildAuthorizationUri(redirect)
                ?? throw new InvalidOperationException("The sign-in request built no consent page address.");
            if (!page.IsAbsoluteUri || (page.Scheme != Uri.UriSchemeHttps && page.Scheme != Uri.UriSchemeHttp))
            {
                throw new InvalidOperationException("The consent page address must be an absolute http or https address.");
            }

            var wait = new BrowserSignInWait(_options.Clock, loopback.Timeout);
            var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, wait.CancelledToken, wait.DeadlineToken);
            Task<IReadOnlyDictionary<string, string>> callback = listener.WaitForCallbackAsync(
                parameters => Classify(parameters, request.ExpectedState),
                Render,
                waiting.Token);

            BrowserSignInOutcome outcome = BrowserSignInOutcome.Failed;
            try
            {
                BrowserSettings browser = _options.BrowserSettings?.Invoke() ?? new BrowserSettings();
                var browserRequest = new BrowserSignInRequest
                {
                    AuthorizationUri = page,
                    BrowserId = string.IsNullOrWhiteSpace(browser.BrowserId) ? BrowserSettings.DefaultBrowserId : browser.BrowserId,
                    UsePrivateWindow = browser.UsePrivateWindow,
                    ServiceName = request.ServiceName,
                };

                BrowserSignInResult opened = await _launcher.OpenAsync(browserRequest, wait, waiting.Token).ConfigureAwait(false);
                if (!opened.Opened)
                {
                    Log.BrowserNotOpened(_logger, service, opened.FailureKey);
                    throw new StorageException(StorageErrorKind.InteractionRequired, $"The sign-in page of {service} could not be opened in the browser.")
                    {
                        ProviderCode = opened.FailureKey ?? EngineStringKeys.Interactions.BrowserNotStarted,
                    };
                }

                Log.WaitingForBrowser(_logger, service, (wait.ExpiresUtc - _options.Clock.GetUtcNow()).TotalSeconds, listener.Port);
                IReadOnlyDictionary<string, string> parameters = await callback.ConfigureAwait(false);
                if (request.ExpectedState is { } expected && !StateMatches(parameters, expected))
                {
                    throw new StorageException(StorageErrorKind.AuthenticationRequired, "The sign-in answer does not belong to this sign-in; it was discarded.")
                    {
                        ProviderCode = OAuthErrors.StateMismatchCode,
                    };
                }

                outcome = BrowserSignInOutcome.Completed;
                return new AuthorizationCallback(redirect, parameters);
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                if (wait.DeadlineToken.IsCancellationRequested && !wait.CancelledToken.IsCancellationRequested)
                {
                    outcome = BrowserSignInOutcome.TimedOut;
                    throw StorageException.Timeout($"The browser sign-in of {service}", exception);
                }

                // The user cancelled the wait, or the interaction layer closed it on the user's behalf.
                outcome = BrowserSignInOutcome.Cancelled;
                throw StorageException.AuthenticationCanceled();
            }
            catch (OperationCanceledException)
            {
                outcome = BrowserSignInOutcome.Withdrawn;
                throw;
            }
            catch (StorageException exception) when (exception.Kind == StorageErrorKind.AuthenticationCanceled)
            {
                outcome = BrowserSignInOutcome.Cancelled;
                throw;
            }
            finally
            {
                await waiting.CancelAsync().ConfigureAwait(false);
                await ((Task)callback).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                waiting.Dispose();
                wait.Complete(outcome);
                Log.BrowserSignInEnded(_logger, service, outcome);
            }
        }
    }

    /// <inheritdoc />
    public async Task<EmbeddedBrowserResult> AuthorizeInEmbeddedBrowserAsync(EmbeddedBrowserRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        IEmbeddedBrowserAuthorizer embedded = _options.EmbeddedBrowser
            ?? throw StorageException.NotSupported("sign-in in an embedded browser window");
        if (request.Timeout <= TimeSpan.Zero)
        {
            throw new ArgumentException("The sign-in time limit must be positive.", nameof(request));
        }

        using var deadline = new CancellationTokenSource(request.Timeout, _options.Clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            EmbeddedBrowserResult? result = await embedded.AuthorizeAsync(request, linked.Token).ConfigureAwait(false);
            return result ?? throw StorageException.AuthenticationCanceled();
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            if (deadline.IsCancellationRequested)
            {
                throw StorageException.Timeout("The sign-in in the embedded browser window", exception);
            }

            throw StorageException.AuthenticationCanceled();
        }
    }

    private static SignInPageOutcome Classify(IReadOnlyDictionary<string, string> parameters, string? expectedState)
    {
        if (expectedState is not null && !StateMatches(parameters, expectedState))
        {
            return SignInPageOutcome.Failure;
        }

        return parameters.ContainsKey("error") || !parameters.TryGetValue("code", out string? code) || code.Length == 0
            ? SignInPageOutcome.Failure
            : SignInPageOutcome.Success;
    }

    private static bool StateMatches(IReadOnlyDictionary<string, string> parameters, string expected) =>
        parameters.TryGetValue("state", out string? state)
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(state), Encoding.UTF8.GetBytes(expected));

    private string Render(SignInPageOutcome outcome)
    {
        try
        {
            return SignInLandingPage.Render(outcome, _options.Text);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.LandingTextFailed(_logger, exception);
            return SignInLandingPage.Render(outcome);
        }
    }
}
