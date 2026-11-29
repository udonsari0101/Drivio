using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.OAuth.Http;

/// <summary>
/// Attaches the drive's access token to every request, refreshing it first when it is about to expire, and
/// answers a 401 of the service by refreshing the token and sending the request once more.
/// </summary>
/// <remarks>
/// <para>Requests that already carry an <c>Authorization</c> header or are marked
/// <see cref="ProviderHttpRequestOptions.Anonymous"/> pass untouched. A second 401 and a 401 without a refresh
/// token are returned to the caller as they are. A refresh token the service no longer accepts surfaces as
/// <see cref="StorageErrorKind.AuthenticationRequired"/>.</para>
/// <para>A 401 for a request whose body cannot be sent again (<see cref="ProviderHttpRequestOptions.CanResend"/>)
/// still replaces the rejected token, so that the next attempt goes out with a valid one, and is then reported
/// as <see cref="StorageErrorKind.Transient"/> (<see cref="StorageException.ProviderCode"/> <c>401</c>): the
/// caller's retry policy repeats the request with a fresh body instead of treating the drive as signed out.</para>
/// <para>The token travels in the scheme the service documents (<see cref="OAuthServiceDescription.AuthorizationScheme"/>,
/// passed in by <see cref="OAuthSession"/>); with the default <c>Bearer</c> a token whose <c>token_type</c> names
/// another scheme is sent with that scheme.</para>
/// </remarks>
public sealed class OAuthBearerHandler : DelegatingHandler
{
    private readonly OAuthTokenManager _tokens;
    private readonly ILogger _logger;
    private readonly string? _scheme;

    /// <summary>Creates the handler.</summary>
    /// <param name="tokens">The drive's token manager.</param>
    /// <param name="logger">The logger; <c>null</c> for none.</param>
    /// <param name="authorizationScheme">
    /// The scheme of the <c>Authorization</c> header (<see cref="OAuthServiceDescription.AuthorizationScheme"/>);
    /// <c>null</c> or <c>Bearer</c> for the scheme of the token's type (RFC 6750 <c>Bearer</c> for bearer tokens).
    /// </param>
    public OAuthBearerHandler(OAuthTokenManager tokens, ILogger? logger = null, string? authorizationScheme = null)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        if (authorizationScheme is not null && !IsToken(authorizationScheme))
        {
            throw new ArgumentException("The authorisation scheme must be a single HTTP token.", nameof(authorizationScheme));
        }

        _tokens = tokens;
        _logger = logger ?? NullLogger.Instance;
        _scheme = authorizationScheme is null || string.Equals(authorizationScheme, OAuthServiceDescription.BearerScheme, StringComparison.OrdinalIgnoreCase)
            ? null
            : authorizationScheme;
    }

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Headers.Authorization is not null || ProviderHttpRequestOptions.IsAnonymous(request))
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        OAuthToken token = await _tokens.GetTokenAsync(cancellationToken).ConfigureAwait(false);
        Authorize(request, token);
        HttpResponseMessage response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Unauthorized || !_tokens.CanRefresh)
        {
            return response;
        }

        string operation = RequestTimeoutHandler.Describe(request);
        response.Dispose();
        if (!ProviderHttpRequestOptions.CanResend(request))
        {
            // The body was read once and cannot go out again: replace the token for the next attempt and let the caller repeat.
            Log.UnauthorizedNotResent(_logger, operation);
            await _tokens.RefreshAfterRejectionAsync(token.AccessToken, cancellationToken).ConfigureAwait(false);
            throw new StorageException(
                StorageErrorKind.Transient,
                $"{operation} was refused with HTTP 401 while its body cannot be sent again; the access token was renewed and the request can be repeated.")
            {
                ProviderCode = "401",
            };
        }

        Log.UnauthorizedRetry(_logger, operation);
        OAuthToken refreshed = await _tokens.RefreshAfterRejectionAsync(token.AccessToken, cancellationToken).ConfigureAwait(false);
        Authorize(request, refreshed);
        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private void Authorize(HttpRequestMessage request, OAuthToken token)
    {
        string scheme = _scheme
            ?? (string.Equals(token.TokenType, OAuthServiceDescription.BearerScheme, StringComparison.OrdinalIgnoreCase) || !IsToken(token.TokenType)
                ? OAuthServiceDescription.BearerScheme
                : token.TokenType);
        request.Headers.Authorization = new AuthenticationHeaderValue(scheme, token.AccessToken);
    }

    /// <summary>An HTTP token (RFC 9110 section 5.6.2): what an authentication scheme may consist of.</summary>
    internal static bool IsToken(string value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        foreach (char c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c) && "!#$%&'*+-.^_`|~".IndexOf(c, StringComparison.Ordinal) < 0)
            {
                return false;
            }
        }

        return true;
    }
}
