using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Drivio.Core.Storage;

namespace Drivio.Core.Providers;

/// <summary>
/// The interactive side of signing in, offered by the application to provider factories. It covers the three
/// sign-in styles of the catalogue: consent in the system browser with a loopback redirect, sign-in inside an
/// embedded browser window, and in-app prompts (<see cref="Prompt"/>).
/// </summary>
/// <remarks>
/// <para>
/// The implementation lives in the process that owns the drives; windows and the browser are shown in the
/// user's session. All members may be called from any thread and return when the user finished, gave up or
/// the time limit passed.
/// </para>
/// <para>
/// Outcomes: the user closing the window or the waiting dialog is a <see cref="StorageException"/> of kind
/// <see cref="StorageErrorKind.AuthenticationCanceled"/>; the time limit passing is
/// <see cref="StorageErrorKind.Timeout"/>; no desktop session to show anything in is
/// <see cref="StorageErrorKind.InteractionRequired"/>; the caller's token being cancelled is an
/// <see cref="OperationCanceledException"/>. Nothing the user typed and nothing that came back from the
/// service is logged.
/// </para>
/// </remarks>
public interface IInteractiveAuthorizer
{
    /// <summary>
    /// Opens the user's browser on the service's consent page and waits for the redirect on a local loopback
    /// listener (the native-application pattern, used with PKCE).
    /// </summary>
    /// <remarks>
    /// The authorizer starts the listener, passes the address it listens on to
    /// <see cref="BrowserAuthorizationRequest.BuildAuthorizationUri"/>, opens the returned page in the browser
    /// chosen in the settings (optionally in a private window), answers the redirect with a small "you can
    /// close this page" document and stops the listener - always, also on failure. When
    /// <see cref="BrowserAuthorizationRequest.ExpectedState"/> is set and the callback's <c>state</c> differs,
    /// the call fails with <see cref="StorageErrorKind.AuthenticationRequired"/>. An <c>error</c> parameter in
    /// the callback is not interpreted: it is returned to the caller.
    /// </remarks>
    /// <param name="request">What to open and where to listen.</param>
    /// <param name="cancellationToken">Cancels the wait and releases the listener.</param>
    /// <returns>The redirect address that was used and the query parameters that came back.</returns>
    Task<AuthorizationCallback> AuthorizeInBrowserAsync(BrowserAuthorizationRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Shows a browser window that belongs to the application and lets the user sign in there. For services
    /// whose sign-in cannot end in a redirect to the local computer or that hand over a session only as cookies.
    /// </summary>
    /// <remarks>
    /// The window navigates to <see cref="EmbeddedBrowserRequest.StartUri"/> and closes itself as soon as it is
    /// about to navigate to an address that starts with one of
    /// <see cref="EmbeddedBrowserRequest.CompletionUriPrefixes"/>. That last address is not loaded. The window
    /// uses a browsing profile of its own that is cleared before use when
    /// <see cref="EmbeddedBrowserRequest.ClearSession"/> is set.
    /// </remarks>
    /// <param name="request">Where to start, when to stop, which cookies to hand back.</param>
    /// <param name="cancellationToken">Closes the window.</param>
    /// <returns>The address that ended the flow, its parameters and the requested cookies.</returns>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.NotSupported"/> when no embedded browser is available on this machine.</exception>
    Task<EmbeddedBrowserResult> AuthorizeInEmbeddedBrowserAsync(EmbeddedBrowserRequest request, CancellationToken cancellationToken);

    /// <summary>In-app prompts for a one-time or two-factor code, a key passphrase, credentials, or a trust decision.</summary>
    IUserPrompt Prompt { get; }
}

/// <summary>Where the loopback listener of a browser sign-in listens.</summary>
public sealed record LoopbackOptions
{
    /// <summary>The defaults: <c>127.0.0.1</c>, a free port, path "/", five minutes.</summary>
    public static LoopbackOptions Default { get; } = new();

    /// <summary>Fixed port, for services that compare the redirect address including the port with the registered one; <c>null</c> picks a free port.</summary>
    public int? Port { get; init; }

    /// <summary><c>127.0.0.1</c> or <c>localhost</c>, as the service's registration requires. Never a routable address.</summary>
    public string Host { get; init; } = "127.0.0.1";

    /// <summary>Path of the redirect address, starting with '/'.</summary>
    public string Path { get; init; } = "/";

    /// <summary>How long to wait for the user before giving up with <see cref="StorageErrorKind.Timeout"/>.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(5);
}

/// <summary>A sign-in in the system browser.</summary>
public sealed record BrowserAuthorizationRequest
{
    /// <summary>
    /// Receives the redirect address the listener is bound to (scheme http, the chosen host, port and path)
    /// and returns the consent page to open. Called exactly once, before the browser starts. Must not block.
    /// </summary>
    public required Func<Uri, Uri> BuildAuthorizationUri { get; init; }

    /// <summary>Where to listen.</summary>
    public LoopbackOptions Loopback { get; init; } = LoopbackOptions.Default;

    /// <summary>The <c>state</c> value the callback must carry; <c>null</c> to skip the check (the caller then verifies it).</summary>
    public string? ExpectedState { get; init; }

    /// <summary>Name of the service being signed in to, for the waiting dialog. Not translated; <c>null</c> for a generic text.</summary>
    public string? ServiceName { get; init; }
}

/// <summary>What came back from a browser sign-in.</summary>
/// <param name="RedirectUri">The redirect address that was listened on and given to the service; needed again for the token request.</param>
/// <param name="Parameters">The query parameters of the callback, decoded; keys are case-sensitive.</param>
public sealed record AuthorizationCallback(Uri RedirectUri, IReadOnlyDictionary<string, string> Parameters)
{
    /// <summary>The <c>code</c> parameter, or <c>null</c>.</summary>
    public string? Code => Get("code");

    /// <summary>The <c>state</c> parameter, or <c>null</c>.</summary>
    public string? State => Get("state");

    /// <summary>The <c>error</c> parameter the service sent instead of a code, or <c>null</c>.</summary>
    public string? Error => Get("error");

    /// <summary>The <c>error_description</c> parameter, or <c>null</c>.</summary>
    public string? ErrorDescription => Get("error_description");

    /// <summary>The parameter with the given name, or <c>null</c>.</summary>
    public string? Get(string name) => Parameters.TryGetValue(name, out string? value) ? value : null;

    /// <summary>Names the redirect address only; parameters may carry an authorisation code.</summary>
    public override string ToString() => $"AuthorizationCallback {{ RedirectUri = {RedirectUri}, Parameters = {Parameters.Count} }}";
}

/// <summary>A sign-in inside an embedded browser window.</summary>
public sealed record EmbeddedBrowserRequest
{
    /// <summary>The page the window opens.</summary>
    public required Uri StartUri { get; init; }

    /// <summary>The flow ends when the window is about to navigate to an address that starts with one of these (ordinal, case-insensitive). Not empty.</summary>
    public required IReadOnlyList<string> CompletionUriPrefixes { get; init; }

    /// <summary>Addresses whose cookies are returned in <see cref="EmbeddedBrowserResult.Cookies"/> when the flow ends; empty for none.</summary>
    public IReadOnlyList<Uri> CookieUris { get; init; } = [];

    /// <summary>Start from an empty browsing profile, so that no earlier account is signed in.</summary>
    public bool ClearSession { get; init; } = true;

    /// <summary>User-agent text for the window; <c>null</c> for the embedded browser's own.</summary>
    public string? UserAgent { get; init; }

    /// <summary>Name of the service, for the window title. Not translated.</summary>
    public string? ServiceName { get; init; }

    /// <summary>How long to wait for the user.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);
}

/// <summary>A cookie handed back from an embedded browser sign-in. Session cookies are credentials.</summary>
/// <param name="Name">Cookie name.</param>
/// <param name="Value">Cookie value.</param>
/// <param name="Domain">Domain the cookie belongs to.</param>
/// <param name="Path">Path the cookie applies to.</param>
/// <param name="ExpiresUtc">Expiry (UTC), or <c>null</c> for a session cookie.</param>
public sealed record AuthCookie(string Name, string Value, string Domain, string Path, DateTimeOffset? ExpiresUtc)
{
    /// <summary>Hides the value.</summary>
    public override string ToString() => $"AuthCookie {{ Name = {Name}, Domain = {Domain}, Path = {Path} }}";
}

/// <summary>What came back from an embedded browser sign-in.</summary>
/// <param name="FinalUri">The address that matched a completion prefix.</param>
/// <param name="Parameters">Query and fragment parameters of <paramref name="FinalUri"/>, decoded; fragment values win over query values of the same name.</param>
/// <param name="Cookies">The cookies of the requested addresses; empty when none were requested.</param>
public sealed record EmbeddedBrowserResult(Uri FinalUri, IReadOnlyDictionary<string, string> Parameters, IReadOnlyList<AuthCookie> Cookies)
{
    /// <summary>The parameter with the given name, or <c>null</c>.</summary>
    public string? Get(string name) => Parameters.TryGetValue(name, out string? value) ? value : null;

    /// <summary>Names counts only; the content is confidential.</summary>
    public override string ToString() => $"EmbeddedBrowserResult {{ Parameters = {Parameters.Count}, Cookies = {Cookies.Count} }}";
}

/// <summary>
/// A PKCE verifier and its S256 challenge (RFC 7636) for a browser sign-in. Pure apart from the random source.
/// </summary>
/// <param name="Verifier">The secret kept by the client and sent with the token request; 43 characters of the URL-safe Base64 alphabet.</param>
/// <param name="Challenge">The URL-safe Base64 SHA-256 digest of <paramref name="Verifier"/>, sent with the authorisation request.</param>
public sealed record PkcePair(string Verifier, string Challenge)
{
    /// <summary>The challenge method to send with the authorisation request.</summary>
    public const string Method = "S256";

    /// <summary>Creates a pair from 32 cryptographically random bytes.</summary>
    public static PkcePair Create() => FromVerifier(Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32)));

    /// <summary>Computes the challenge of a given verifier. Deterministic.</summary>
    /// <param name="verifier">43 to 128 characters from the unreserved URL set.</param>
    public static PkcePair FromVerifier(string verifier)
    {
        ArgumentException.ThrowIfNullOrEmpty(verifier);
        byte[] digest = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        return new PkcePair(verifier, Base64Url.EncodeToString(digest));
    }

    /// <summary>A random value for the <c>state</c> parameter: 22 characters of the URL-safe Base64 alphabet.</summary>
    public static string CreateState() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16));

    /// <summary>Hides the verifier.</summary>
    public override string ToString() => $"PkcePair {{ Challenge = {Challenge} }}";
}
