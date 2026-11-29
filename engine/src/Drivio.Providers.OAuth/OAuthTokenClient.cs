using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth.Http;

namespace Drivio.Providers.OAuth;

/// <summary>Refreshes an access token; the seam between <see cref="OAuthTokenManager"/> and the token endpoint.</summary>
public interface IOAuthTokenRefresher
{
    /// <summary>Exchanges a refresh token for new tokens.</summary>
    /// <param name="refreshToken">The refresh token.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The new tokens; the refresh token of the result is the new one, or <paramref name="refreshToken"/> when the service keeps it.</returns>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.AuthenticationRequired"/> when the refresh token is no longer accepted,
    /// <see cref="StorageErrorKind.InvalidConfiguration"/> when the registration is missing or refused, or a
    /// connection-level kind.
    /// </exception>
    Task<OAuthTokenResponse> RefreshAsync(string refreshToken, CancellationToken cancellationToken);
}

/// <summary>
/// The client side of one service's authorisation server: builds the consent address, exchanges an
/// authorisation code, refreshes and revokes tokens. Stateless apart from its configuration; thread-safe.
/// </summary>
/// <remarks>
/// Every failure is a <see cref="StorageException"/> mapped by <see cref="OAuthErrors.FromTokenEndpoint"/>; the
/// service's error text is kept as <see cref="StorageException.ProviderMessage"/> with every value this client
/// sent (code, verifier, tokens, secret) removed. Nothing confidential is logged.
/// </remarks>
public sealed class OAuthTokenClient : IOAuthTokenRefresher
{
    /// <summary>The largest token answer that is read.</summary>
    public const int MaxResponseBytes = 1024 * 1024;

    private static readonly MediaTypeWithQualityHeaderValue Json = new("application/json");

    private readonly HttpClient _http;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;

    /// <summary>Creates the client.</summary>
    /// <param name="service">The service.</param>
    /// <param name="registration">The user's registration.</param>
    /// <param name="http">
    /// The HTTP client for the token endpoint, normally from <see cref="ProviderHttp.CreateClient(ProviderContext, OAuthTokenManager?, ProviderHttpOptions?)"/> (proxy and
    /// time limits of the drive) without the bearer handler. Not disposed by this class.
    /// </param>
    /// <param name="clock">The clock token lifetimes are measured with.</param>
    /// <param name="logger">The logger; <c>null</c> for none.</param>
    public OAuthTokenClient(OAuthServiceDescription service, OAuthClientRegistration registration, HttpClient http, TimeProvider? clock = null, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentNullException.ThrowIfNull(http);
        Service = service;
        Registration = registration;
        _http = http;
        _clock = clock ?? TimeProvider.System;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>The service.</summary>
    public OAuthServiceDescription Service { get; }

    /// <summary>The registration the client acts as.</summary>
    public OAuthClientRegistration Registration { get; }

    /// <summary>
    /// Builds the consent page address of the authorisation-code flow (RFC 6749 section 4.1.1, with RFC 7636).
    /// </summary>
    /// <param name="redirectUri">The loopback redirect address the listener is bound to.</param>
    /// <param name="state">The <c>state</c> value the callback must carry.</param>
    /// <param name="pkce">The PKCE pair; <c>null</c> for services without PKCE.</param>
    /// <param name="scopes">The scopes; <c>null</c> for the service's default; empty for no <c>scope</c> parameter.</param>
    /// <param name="extraParameters">
    /// Further parameters (a login hint, another prompt); they override the service's own extra parameters but
    /// never the parameters of the flow itself.
    /// </param>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidConfiguration"/> for an unusable tenant.</exception>
    public Uri BuildAuthorizationUri(
        Uri redirectUri,
        string state,
        PkcePair? pkce,
        IReadOnlyList<string>? scopes = null,
        IReadOnlyDictionary<string, string>? extraParameters = null)
    {
        ArgumentNullException.ThrowIfNull(redirectUri);
        ArgumentException.ThrowIfNullOrEmpty(state);

        var parameters = new List<KeyValuePair<string, string>>
        {
            new("response_type", "code"),
            new("client_id", Registration.ClientId),
            new("redirect_uri", redirectUri.AbsoluteUri),
        };

        IReadOnlyList<string> effectiveScopes = scopes ?? Service.DefaultScopes;
        if (effectiveScopes.Count > 0)
        {
            parameters.Add(new("scope", string.Join(Service.ScopeSeparator, effectiveScopes)));
        }

        parameters.Add(new("state", state));
        if (pkce is not null)
        {
            parameters.Add(new("code_challenge", pkce.Challenge));
            parameters.Add(new("code_challenge_method", PkcePair.Method));
        }

        var reserved = new HashSet<string>(parameters.Select(pair => pair.Key), StringComparer.Ordinal);
        var extras = new Dictionary<string, string>(Service.ExtraAuthorizationParameters, StringComparer.Ordinal);
        if (extraParameters is not null)
        {
            foreach (KeyValuePair<string, string> pair in extraParameters)
            {
                extras[pair.Key] = pair.Value;
            }
        }

        foreach (KeyValuePair<string, string> pair in extras)
        {
            if (!reserved.Contains(pair.Key) && !string.IsNullOrEmpty(pair.Key))
            {
                parameters.Add(pair);
            }
        }

        Uri endpoint = Service.GetAuthorizationEndpoint(Registration);
        var builder = new StringBuilder(endpoint.AbsoluteUri);
        builder.Append(string.IsNullOrEmpty(endpoint.Query) ? '?' : '&');
        AppendQuery(builder, parameters);
        return new Uri(builder.ToString());
    }

    /// <summary>Exchanges an authorisation code for tokens (RFC 6749 section 4.1.3).</summary>
    /// <param name="code">The code from the callback.</param>
    /// <param name="redirectUri">The redirect address the code was issued for.</param>
    /// <param name="pkce">The PKCE pair of the authorisation request; <c>null</c> when none was sent.</param>
    /// <param name="tokenEndpoint">The endpoint to use (<see cref="OAuthServiceDescription.ResolveTokenEndpoint"/>); <c>null</c> for the service's.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <exception cref="StorageException">See the class remarks.</exception>
    public Task<OAuthTokenResponse> ExchangeCodeAsync(
        string code,
        Uri redirectUri,
        PkcePair? pkce,
        Uri? tokenEndpoint = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(code);
        ArgumentNullException.ThrowIfNull(redirectUri);

        var form = new List<KeyValuePair<string, string>>
        {
            new("grant_type", "authorization_code"),
            new("code", code),
            new("redirect_uri", redirectUri.AbsoluteUri),
        };

        if (pkce is not null)
        {
            form.Add(new("code_verifier", pkce.Verifier));
        }

        return SendTokenRequestAsync(
            OAuthTokenRequestKind.CodeExchange,
            tokenEndpoint ?? Service.GetTokenEndpoint(Registration),
            form,
            previousRefreshToken: null,
            [code, pkce?.Verifier],
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<OAuthTokenResponse> RefreshAsync(string refreshToken, CancellationToken cancellationToken)
        => RefreshForScopesAsync(refreshToken, null, cancellationToken);

    /// <summary>
    /// Exchanges a refresh token for an access token to one explicitly named resource. Microsoft Entra
    /// supports this for resources to which the same client and user have consented; callers must keep
    /// the resulting access token separate from tokens for other audiences.
    /// </summary>
    public Task<OAuthTokenResponse> RefreshForScopesAsync(
        string refreshToken,
        IReadOnlyList<string>? scopes,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(refreshToken);
        var form = new List<KeyValuePair<string, string>>
        {
            new("grant_type", "refresh_token"),
            new("refresh_token", refreshToken),
        };

        if (scopes is { Count: > 0 })
        {
            form.Add(new("scope", string.Join(Service.ScopeSeparator, scopes)));
        }

        return SendTokenRequestAsync(
            OAuthTokenRequestKind.Refresh,
            Service.GetTokenEndpoint(Registration),
            form,
            refreshToken,
            [refreshToken],
            cancellationToken);
    }

    /// <summary>
    /// Revokes a token at the service (RFC 7009, or the service's own shape): the refresh token where the
    /// service ends the whole grant with it, otherwise the access token.
    /// </summary>
    /// <param name="token">The tokens of the drive.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns><c>true</c> when the service confirmed the revocation; <c>false</c> when it reported the token as already invalid.</returns>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.NotSupported"/> when the service has no revocation endpoint; otherwise see the class remarks.
    /// </exception>
    public async Task<bool> RevokeAsync(OAuthToken token, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(token);
        OAuthRevocation revocation = Service.Revocation ?? throw StorageException.NotSupported("token revocation");
        Log.TokenRequest(_logger, Service.ServiceName, OAuthTokenRequestKind.Revocation);

        using var request = new HttpRequestMessage(HttpMethod.Post, revocation.Endpoint);
        request.Headers.Accept.Add(Json);
        request.Options.Set(ProviderHttpRequestOptions.Anonymous, true);
        string? sent;
        if (revocation.Style == OAuthRevocationStyle.BearerHeader)
        {
            if (string.IsNullOrEmpty(token.AccessToken))
            {
                return false;
            }

            sent = token.AccessToken;
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
        }
        else
        {
            bool useRefresh = revocation.PrefersRefreshToken && token.RefreshToken is not null;
            sent = useRefresh ? token.RefreshToken : token.AccessToken;
            if (string.IsNullOrEmpty(sent))
            {
                return false;
            }

            var form = new List<KeyValuePair<string, string>> { new(revocation.TokenParameter, sent) };
            if (revocation.SendsTypeHint)
            {
                form.Add(new("token_type_hint", useRefresh ? "refresh_token" : "access_token"));
            }

            if (revocation.SendsClientCredentials)
            {
                AddClientAuthentication(request, form);
            }

            request.Content = new FormUrlEncodedContent(form);
        }

        using HttpResponseMessage response = await SendAsync(request, OAuthTokenRequestKind.Revocation, cancellationToken).ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
        {
            return true;
        }

        (string? error, string? description, TimeSpan? retryAfter) = await ReadFailureAsync(response, cancellationToken).ConfigureAwait(false);
        if (error is "invalid_token" or "invalid_grant"
            || (revocation.Style == OAuthRevocationStyle.BearerHeader && response.StatusCode == HttpStatusCode.Unauthorized))
        {
            // The token is already invalid: what revocation is for has happened.
            return false;
        }

        StorageException failure = OAuthErrors.FromTokenEndpoint(
            OAuthTokenRequestKind.Revocation,
            (int)response.StatusCode,
            error,
            OAuthErrors.Redact(description, sent, token.AccessToken, token.RefreshToken, Registration.ClientSecret),
            retryAfter,
            Service);
        Log.TokenRequestFailed(_logger, OAuthTokenRequestKind.Revocation, Service.ServiceName, failure.Kind, failure.ProviderCode);
        throw failure;
    }

    private async Task<OAuthTokenResponse> SendTokenRequestAsync(
        OAuthTokenRequestKind kind,
        Uri endpoint,
        List<KeyValuePair<string, string>> form,
        string? previousRefreshToken,
        string?[] confidential,
        CancellationToken cancellationToken)
    {
        Log.TokenRequest(_logger, Service.ServiceName, kind);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Accept.Add(Json);
        request.Options.Set(ProviderHttpRequestOptions.Anonymous, true);
        AddClientAuthentication(request, form);
        request.Content = new FormUrlEncodedContent(form);

        DateTimeOffset requestedAt = _clock.GetUtcNow();
        using HttpResponseMessage response = await SendAsync(request, kind, cancellationToken).ConfigureAwait(false);
        byte[] body = await ReadBodyAsync(response.Content, cancellationToken).ConfigureAwait(false);

        using JsonDocument? document = TryParse(body);
        JsonElement root = document?.RootElement ?? default;
        (string? error, string? description) = document is null ? (null, null) : OAuthTokenParser.ReadError(root);
        if (!response.IsSuccessStatusCode || error is not null)
        {
            string?[] secrets = [.. confidential, Registration.ClientSecret];
            StorageException failure = OAuthErrors.FromTokenEndpoint(
                kind,
                (int)response.StatusCode,
                error,
                OAuthErrors.Redact(description, secrets),
                RequestTimeoutHandler.GetRetryAfter(response, _clock),
                Service);
            Log.TokenRequestFailed(_logger, kind, Service.ServiceName, failure.Kind, failure.ProviderCode);
            throw failure;
        }

        OAuthTokenResponse? parsed = document is null
            ? null
            : OAuthTokenParser.Parse(root, requestedAt, response.Headers.Date, previousRefreshToken);
        if (parsed is null)
        {
            StorageException failure = OAuthTokenParser.MalformedAnswer(kind, Service);
            Log.TokenRequestFailed(_logger, kind, Service.ServiceName, failure.Kind, failure.ProviderCode);
            throw failure;
        }

        return parsed;
    }

    /// <summary>Sends a request and turns transport failures that reach this far into storage failures.</summary>
    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, OAuthTokenRequestKind kind, CancellationToken cancellationToken)
    {
        string operation = kind + " at " + Service.ServiceName;
        try
        {
            return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw StorageException.Timeout(operation, exception);
        }
        catch (HttpRequestException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw RequestTimeoutHandler.MapTransportFailure(exception, operation);
        }
    }

    private void AddClientAuthentication(HttpRequestMessage request, List<KeyValuePair<string, string>> form)
    {
        string? secret = Registration.ClientSecret;
        if (secret is not null && Service.ClientAuthentication == OAuthClientAuthentication.BasicHeader)
        {
            string pair = Uri.EscapeDataString(Registration.ClientId) + ":" + Uri.EscapeDataString(secret);
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(pair)));
            return;
        }

        form.Add(new("client_id", Registration.ClientId));
        if (secret is not null)
        {
            form.Add(new("client_secret", secret));
        }
    }

    private async Task<(string? Error, string? Description, TimeSpan? RetryAfter)> ReadFailureAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        byte[] body = await ReadBodyAsync(response.Content, cancellationToken).ConfigureAwait(false);
        using JsonDocument? document = TryParse(body);
        (string? error, string? description) = document is null ? (null, null) : OAuthTokenParser.ReadError(document.RootElement);
        return (error, description, RequestTimeoutHandler.GetRetryAfter(response, _clock));
    }

    private static async Task<byte[]> ReadBodyAsync(HttpContent content, CancellationToken cancellationToken)
    {
        Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            using var buffer = new MemoryStream();
            byte[] chunk = new byte[16 * 1024];
            while (true)
            {
                int read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    return buffer.ToArray();
                }

                if (buffer.Length + read > MaxResponseBytes)
                {
                    throw new StorageException(StorageErrorKind.Transient, "The answer of the authorisation server is larger than any token answer.")
                    {
                        ProviderCode = "response.too.large",
                    };
                }

                buffer.Write(chunk, 0, read);
            }
        }
    }

    private static JsonDocument? TryParse(byte[] body)
    {
        if (body.Length == 0)
        {
            return null;
        }

        var reader = new Utf8JsonReader(body);
        try
        {
            return JsonDocument.TryParseValue(ref reader, out JsonDocument? document) ? document : null;
        }
        catch (JsonException)
        {
            // Not JSON (an HTML error page of a proxy or load balancer): the status code decides.
            return null;
        }
    }

    private static void AppendQuery(StringBuilder builder, List<KeyValuePair<string, string>> parameters)
    {
        for (int index = 0; index < parameters.Count; index++)
        {
            if (index > 0)
            {
                builder.Append('&');
            }

            builder.Append(Uri.EscapeDataString(parameters[index].Key)).Append('=').Append(Uri.EscapeDataString(parameters[index].Value));
        }
    }
}
