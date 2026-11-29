using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth.Http;

namespace Drivio.Providers.OAuth;

/// <summary>Tunables of an <see cref="OAuthSession"/>.</summary>
public sealed record OAuthSessionOptions
{
    /// <summary>The defaults.</summary>
    public static OAuthSessionOptions Default { get; } = new();

    /// <summary>The HTTP pipeline's tunables.</summary>
    public ProviderHttpOptions Http { get; init; } = ProviderHttpOptions.Default;

    /// <summary>The token manager's time rules; <see cref="OAuthTokenManagerOptions.ServiceName"/> is set from the service.</summary>
    public OAuthTokenManagerOptions Tokens { get; init; } = new();
}

/// <summary>
/// Everything a provider of a browser sign-in service needs for one connection: the drive's tokens, kept
/// valid by an <see cref="OAuthTokenManager"/>, and HTTP clients over one transport with the drive's proxy
/// and time limits - one that attaches the token (<see cref="Http"/>) and one that does not
/// (<see cref="AnonymousHttp"/>).
/// </summary>
/// <remarks>
/// A provider creates the session in its constructor (no I/O), calls <see cref="ConnectAsync"/> from
/// <see cref="IStorageProvider.ConnectAsync"/>, forwards <see cref="IStorageProvider.RefreshSessionAsync"/> to
/// <see cref="RefreshSessionAsync"/>, and disposes the session with itself. A missing application registration
/// does not prevent the session from being created; it surfaces as the "registration required" failure of
/// <see cref="StorageException.RegistrationRequired"/> when a refresh needs it. Thread-safe.
/// </remarks>
public sealed class OAuthSession : IAsyncDisposable
{
    private readonly ISecretAccessor _secrets;
    private readonly SocketsHttpHandler _transport;
    private readonly HttpClient _tokenHttp;
    private int _disposed;

    private OAuthSession(
        OAuthServiceDescription service,
        OAuthClientRegistration? registration,
        OAuthTokenClient? tokenClient,
        OAuthTokenManager tokens,
        ISecretAccessor secrets,
        SocketsHttpHandler transport,
        HttpClient tokenHttp,
        HttpClient http,
        HttpClient anonymousHttp,
        ILogger logger)
    {
        Service = service;
        Registration = registration;
        TokenClient = tokenClient;
        Tokens = tokens;
        _secrets = secrets;
        _transport = transport;
        _tokenHttp = tokenHttp;
        Http = http;
        AnonymousHttp = anonymousHttp;
        Logger = logger;
    }

    /// <summary>The service.</summary>
    public OAuthServiceDescription Service { get; }

    /// <summary>The user's registration; <c>null</c> when it is missing (refreshes then fail with "registration required").</summary>
    public OAuthClientRegistration? Registration { get; }

    /// <summary>The token endpoint client; <c>null</c> when the registration is missing.</summary>
    public OAuthTokenClient? TokenClient { get; }

    /// <summary>The drive's tokens.</summary>
    public OAuthTokenManager Tokens { get; }

    /// <summary>The client for the service's API: attaches the access token in the service's scheme (<see cref="OAuthServiceDescription.AuthorizationScheme"/>), refreshes it, honours rate limits.</summary>
    public HttpClient Http { get; }

    /// <summary>The client for addresses that must not see the token (pre-signed transfer addresses), with the same proxy and time limits.</summary>
    public HttpClient AnonymousHttp { get; }

    /// <summary>The session's logger (category <c>&lt;family&gt;.oauth</c>), for the provider's own sign-in related messages.</summary>
    public ILogger Logger { get; }

    /// <summary>Creates the session for one connection. Performs no I/O.</summary>
    /// <param name="context">The drive's context: secrets, proxy, time limits, clock, registration, logging.</param>
    /// <param name="service">The service.</param>
    /// <param name="options">Tunables; <c>null</c> for the defaults.</param>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidConfiguration"/> for a proxy kind HTTP cannot use.</exception>
    public static OAuthSession Create(ProviderContext context, OAuthServiceDescription service, OAuthSessionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(service);
        options ??= OAuthSessionOptions.Default;
        ILogger logger = context.CreateLogger(context.Family + ".oauth");

        SocketsHttpHandler transport = ProviderHttp.CreateTransport(context, options.Http);
        HttpClient? tokenHttp = null;
        HttpClient? http = null;
        OAuthTokenManager? tokens = null;
        try
        {
            // The token endpoint gets the time limits but neither the token nor the rate-limit retries: its failures are mapped by the token client.
            tokenHttp = ProviderHttp.CreateClient(context, ProviderHttp.CreatePipeline(context, transport, null, options.Http with { MaxRetryAfterAttempts = 0 }));

            OAuthClientRegistration? registration = null;
            StorageException? registrationError = null;
            try
            {
                registration = OAuthClientRegistration.Resolve(context, service);
            }
            catch (StorageException exception) when (OAuthErrors.IsRegistrationRequired(exception))
            {
                // Kept for later: a stored token works without the registration until it has to be refreshed.
                registrationError = exception;
            }

            OAuthTokenClient? tokenClient = registration is null ? null : new OAuthTokenClient(service, registration, tokenHttp, context.Clock, logger);
            IOAuthTokenRefresher refresher = tokenClient is not null ? tokenClient : new MissingRegistration(registrationError!);
            tokens = new OAuthTokenManager(
                context.Secrets,
                refresher,
                context.Clock,
                logger,
                options.Tokens with { ServiceName = service.ServiceName });

            ProviderHttpOptions authorized = options.Http.AuthorizationScheme is null
                ? options.Http with { AuthorizationScheme = service.AuthorizationScheme }
                : options.Http;
            http = ProviderHttp.CreateClient(context, ProviderHttp.CreatePipeline(context, transport, tokens, authorized));
            HttpClient anonymous = ProviderHttp.CreateClient(context, ProviderHttp.CreatePipeline(context, transport, null, options.Http));
            return new OAuthSession(service, registration, tokenClient, tokens, context.Secrets, transport, tokenHttp, http, anonymous, logger);
        }
        catch
        {
            http?.Dispose();
            tokenHttp?.Dispose();
            if (tokens is not null)
            {
                tokens.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }

            transport.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The connect step: fails at once when no tokens are stored, refreshes an expired access token, and
    /// starts the background refresh.
    /// </summary>
    /// <param name="cancellationToken">Cancels the refresh.</param>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.AuthenticationRequired"/> (nothing stored, or the refresh token is no longer
    /// accepted), <see cref="StorageErrorKind.InvalidConfiguration"/> (registration required or refused), or a
    /// connection-level kind.
    /// </exception>
    public async Task<OAuthToken> ConnectAsync(CancellationToken cancellationToken)
    {
        OAuthToken token = await Tokens.GetTokenAsync(cancellationToken).ConfigureAwait(false);
        Tokens.StartProactiveRefresh();
        return token;
    }

    /// <summary>The implementation of <see cref="IStorageProvider.RefreshSessionAsync"/> (called periodically, after resume from sleep and when the network returns): refreshes when due, or always with <paramref name="force"/>.</summary>
    /// <param name="force">Refresh even when the token is not close to expiry.</param>
    /// <param name="cancellationToken">Cancels the refresh.</param>
    /// <exception cref="StorageException">As <see cref="ConnectAsync"/>.</exception>
    public async Task RefreshSessionAsync(bool force, CancellationToken cancellationToken)
    {
        await Tokens.RefreshAsync(force, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Revokes the tokens at the service where it can, and removes them from the drive.</summary>
    /// <param name="cancellationToken">Cancels the revocation; the tokens are removed locally first.</param>
    /// <returns>Whether the service confirmed the revocation.</returns>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.Unknown"/> when the secrets cannot be written.</exception>
    public Task<bool> SignOutAsync(CancellationToken cancellationToken) =>
        OAuthSignIn.SignOutCoreAsync(Tokens.Current, Service, TokenClient, _secrets, Logger, cancellationToken);

    /// <summary>Stops the background refresh and releases the connections.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await Tokens.DisposeAsync().ConfigureAwait(false);
        Http.Dispose();
        AnonymousHttp.Dispose();
        _tokenHttp.Dispose();
        _transport.Dispose();
    }

    /// <summary>Stands in for the token endpoint while the registration is missing.</summary>
    private sealed class MissingRegistration(StorageException error) : IOAuthTokenRefresher
    {
        public Task<OAuthTokenResponse> RefreshAsync(string refreshToken, CancellationToken cancellationToken) =>
            Task.FromException<OAuthTokenResponse>(new StorageException(error.Kind, error.Message)
            {
                SettingKey = error.SettingKey,
                ProviderCode = error.ProviderCode,
                DetailKey = error.DetailKey,
            });
    }
}
