using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth.Http;

namespace Drivio.Providers.OAuth;

/// <summary>Choices of one browser sign-in.</summary>
public sealed record OAuthSignInOptions
{
    /// <summary>The defaults: the service's scopes for the drive, its extra parameters, five minutes, tokens stored.</summary>
    public static OAuthSignInOptions Default { get; } = new();

    /// <summary>The scopes to ask for; <c>null</c> for <see cref="OAuthServiceDescription.GetScopes"/> of the drive's read-only state.</summary>
    public IReadOnlyList<string>? Scopes { get; init; }

    /// <summary>Further authorisation parameters; they override the service's extra parameters.</summary>
    public IReadOnlyDictionary<string, string>? ExtraParameters { get; init; }

    /// <summary>The account to propose on the consent page (<c>login_hint</c>); <c>null</c> for none. Not a secret, but personal: never logged.</summary>
    public string? LoginHint { get; init; }

    /// <summary>How long to wait for the user; <c>null</c> for <see cref="DriveStateMachine.SignInTimeout"/> (extendable by the user).</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>Store the tokens in the drive's secrets (replacing earlier ones). <c>false</c> leaves storing to the caller.</summary>
    public bool StoreTokens { get; init; } = true;
}

/// <summary>What a browser sign-in yielded. Confidential: <see cref="Token"/> holds the tokens.</summary>
public sealed record OAuthSignInResult
{
    /// <summary>The tokens (already stored when <see cref="OAuthSignInOptions.StoreTokens"/> was set).</summary>
    public required OAuthToken Token { get; init; }

    /// <summary>The lifetime the service gave the access token; <c>null</c> when it did not say.</summary>
    public TimeSpan? Lifetime { get; init; }

    /// <summary>The redirect address that was used.</summary>
    public required Uri RedirectUri { get; init; }

    /// <summary>The token endpoint the code was exchanged at (a regional host for some services).</summary>
    public required Uri TokenEndpoint { get; init; }

    /// <summary>The callback's parameters other than <c>code</c>, <c>state</c> and the error members (a service's data-centre or host hints).</summary>
    public IReadOnlyDictionary<string, string> CallbackParameters { get; init; } = ReadOnlyDictionary<string, string>.Empty;

    /// <summary>The non-token members of the token answer (<see cref="OAuthTokenResponse.Properties"/>).</summary>
    public IReadOnlyDictionary<string, string> TokenProperties { get; init; } = ReadOnlyDictionary<string, string>.Empty;

    /// <summary>Hides the tokens.</summary>
    public override string ToString() => $"OAuthSignInResult {{ Lifetime = {Lifetime}, CallbackParameters = {CallbackParameters.Count} }}";
}

/// <summary>
/// The browser sign-in of a provider factory (<see cref="IProviderFactory.AuthorizeAsync"/>) and the sign-out:
/// the authorisation-code flow with PKCE and state over a loopback redirect, the code exchange, and storing the
/// tokens through the drive's secrets.
/// </summary>
public static class OAuthSignIn
{
    private static readonly HashSet<string> FlowParameters = new(StringComparer.Ordinal)
    {
        "code", "state", "error", "error_description", "error_uri", "iss",
    };

    /// <summary>
    /// Runs the browser sign-in for a drive: takes the user's registration, opens the consent page through the
    /// application's <paramref name="authorizer"/>, verifies the callback, exchanges the code and stores the
    /// tokens, replacing earlier ones.
    /// </summary>
    /// <param name="context">The drive (or the draft being added).</param>
    /// <param name="authorizer">The application's interactive side.</param>
    /// <param name="service">The service to sign in to.</param>
    /// <param name="options">Choices; <c>null</c> for the defaults.</param>
    /// <param name="cancellationToken">Cancels the sign-in and releases the listener.</param>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.InvalidConfiguration"/> (registration required - see
    /// <see cref="StorageException.RegistrationRequired"/> - or refused, or its fixed port held by another program),
    /// <see cref="StorageErrorKind.AuthenticationCanceled"/> (the user declined or closed the wait),
    /// <see cref="StorageErrorKind.Timeout"/>, <see cref="StorageErrorKind.AuthenticationRequired"/> (state
    /// mismatch, code refused), <see cref="StorageErrorKind.InteractionRequired"/>, or a connection-level kind.
    /// </exception>
    public static async Task<OAuthSignInResult> AuthorizeAsync(
        ProviderContext context,
        IInteractiveAuthorizer authorizer,
        OAuthServiceDescription service,
        OAuthSignInOptions? options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(authorizer);
        ArgumentNullException.ThrowIfNull(service);
        options ??= OAuthSignInOptions.Default;
        ILogger logger = context.CreateLogger(context.Family + ".oauth");

        OAuthClientRegistration registration = OAuthClientRegistration.Resolve(context, service);
        LoopbackOptions loopback = service.GetLoopbackOptions(registration, options.Timeout ?? DriveStateMachine.SignInTimeout);
        PkcePair? pkce = service.UsesPkce ? PkcePair.Create() : null;
        string state = PkcePair.CreateState();
        IReadOnlyList<string> scopes = options.Scopes ?? service.GetScopes(context.ReadOnly);

        var extras = new Dictionary<string, string>(StringComparer.Ordinal);
        if (options.ExtraParameters is not null)
        {
            foreach (KeyValuePair<string, string> pair in options.ExtraParameters)
            {
                extras[pair.Key] = pair.Value;
            }
        }

        if (!string.IsNullOrWhiteSpace(options.LoginHint))
        {
            extras["login_hint"] = options.LoginHint.Trim();
        }

        using HttpClient http = ProviderHttp.CreateClient(context, tokens: null, ProviderHttpOptions.Default with { MaxRetryAfterAttempts = 0 });
        var client = new OAuthTokenClient(service, registration, http, context.Clock, logger);

        // Fails early, before the listener starts, when the registration's tenant is unusable.
        _ = service.GetAuthorizationEndpoint(registration);

        var request = new BrowserAuthorizationRequest
        {
            BuildAuthorizationUri = redirect => client.BuildAuthorizationUri(redirect, state, pkce, scopes, extras),
            Loopback = loopback,
            ExpectedState = state,
            ServiceName = service.ServiceName,
        };

        AuthorizationCallback callback;
        try
        {
            callback = await authorizer.AuthorizeInBrowserAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (string.Equals(exception.ProviderCode, OAuthErrors.PortInUseCode, StringComparison.Ordinal))
        {
            throw new StorageException(exception.Kind, exception.Message, exception)
            {
                ProviderCode = exception.ProviderCode,
                SettingKey = AppSecretKeys.ForApplication(service.ApplicationKey, ApplicationFieldKeys.RedirectPort),
            };
        }

        if (callback.Error is { } error)
        {
            throw OAuthErrors.FromAuthorizationError(error, callback.ErrorDescription, service);
        }

        // The authorizer checks the state already; this flow does not depend on another implementation doing so.
        if (callback.State is not { } returnedState
            || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(returnedState), Encoding.UTF8.GetBytes(state)))
        {
            throw new StorageException(StorageErrorKind.AuthenticationRequired, "The sign-in answer does not belong to this sign-in; it was discarded.")
            {
                ProviderCode = OAuthErrors.StateMismatchCode,
            };
        }

        if (callback.Code is not { Length: > 0 } code)
        {
            throw new StorageException(StorageErrorKind.AuthenticationRequired, $"{service.ServiceName} returned no authorisation code.")
            {
                ProviderCode = "code.missing",
            };
        }

        Uri tokenEndpoint = service.ResolveTokenEndpoint(registration, callback);
        OAuthTokenResponse response = await client.ExchangeCodeAsync(code, callback.RedirectUri, pkce, tokenEndpoint, cancellationToken).ConfigureAwait(false);

        if (service.IssuesRefreshTokens && response.Token.RefreshToken is null && response.Token.ExpiresUtc is not null)
        {
            Log.NoRefreshToken(logger, service.ServiceName);
        }

        if (options.StoreTokens)
        {
            OAuthTokenStore.Replace(context.Secrets, response.Token);
        }

        Log.SignedIn(logger, service.ServiceName, (long?)response.Lifetime?.TotalSeconds, response.Token.RefreshToken is not null);

        var callbackParameters = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> pair in callback.Parameters)
        {
            if (!FlowParameters.Contains(pair.Key))
            {
                callbackParameters[pair.Key] = pair.Value;
            }
        }

        return new OAuthSignInResult
        {
            Token = response.Token,
            Lifetime = response.Lifetime,
            RedirectUri = callback.RedirectUri,
            TokenEndpoint = tokenEndpoint,
            CallbackParameters = callbackParameters.AsReadOnly(),
            TokenProperties = response.Properties,
        };
    }

    /// <summary>
    /// Signs a drive out: removes its tokens and revokes them at the service where the service can, and the
    /// registration is available. The tokens are removed first, so that a failed revocation never leaves them behind.
    /// </summary>
    /// <param name="context">The drive.</param>
    /// <param name="service">The service.</param>
    /// <param name="cancellationToken">Cancels the revocation.</param>
    /// <returns>Whether the service confirmed the revocation.</returns>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.Unknown"/> when the secrets cannot be written.</exception>
    public static async Task<bool> SignOutAsync(ProviderContext context, OAuthServiceDescription service, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(service);
        ILogger logger = context.CreateLogger(context.Family + ".oauth");
        OAuthToken? token = OAuthToken.Load(context.Secrets);

        OAuthClientRegistration? registration = null;
        if (token is not null && service.Revocation is not null)
        {
            try
            {
                registration = OAuthClientRegistration.Resolve(context, service);
            }
            catch (StorageException exception) when (OAuthErrors.IsRegistrationRequired(exception))
            {
                // Without a registration the service cannot be asked; the local tokens are still removed below.
                Log.RevocationFailed(logger, service.ServiceName, exception.Kind, exception.ProviderCode);
            }
        }

        if (registration is null)
        {
            return await SignOutCoreAsync(token, service, null, context.Secrets, logger, cancellationToken).ConfigureAwait(false);
        }

        using HttpClient http = ProviderHttp.CreateClient(context, tokens: null, ProviderHttpOptions.Default with { MaxRetryAfterAttempts = 0 });
        var client = new OAuthTokenClient(service, registration, http, context.Clock, logger);
        return await SignOutCoreAsync(token, service, client, context.Secrets, logger, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<bool> SignOutCoreAsync(
        OAuthToken? token,
        OAuthServiceDescription service,
        OAuthTokenClient? client,
        ISecretAccessor secrets,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        OAuthTokenStore.Clear(secrets);
        bool revoked = false;
        if (token is not null && client is not null && service.Revocation is not null)
        {
            try
            {
                revoked = await client.RevokeAsync(token, cancellationToken).ConfigureAwait(false);
            }
            catch (StorageException exception)
            {
                // Reported through the result and the log: the drive is signed out locally either way.
                Log.RevocationFailed(logger, service.ServiceName, exception.Kind, exception.ProviderCode);
            }
        }

        Log.SignedOut(logger, service.ServiceName, revoked);
        return revoked;
    }
}
