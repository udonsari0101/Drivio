using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;
using Drivio.Providers.Swift.Http;
using Drivio.Providers.Swift.Protocol;

namespace Drivio.Providers.Swift.Keystone;

/// <summary>
/// The Keystone v2 sign-in: <c>POST {identity}/tokens</c> with the tenant id and the password credentials,
/// answered by a token, its expiry, the service catalogue and the user.
/// </summary>
/// <remarks>
/// The token's expiry is taken over as a lifetime (<c>expires</c> minus <c>issued_at</c>) measured from the
/// moment the answer arrived, so a clock difference between this computer and the identity service does
/// not make the token look expired (or valid) too early. Transient failures of the identity service are
/// tried once more after a second (section 15: two attempts, one second apart); a refused password is never
/// repeated.
/// </remarks>
internal static class KeystoneClient
{
    /// <summary>Signs in and returns the token with its catalogue.</summary>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.AuthenticationRequired"/> (credentials refused), <see cref="StorageErrorKind.InvalidConfiguration"/>
    /// (the identity service refused the request as malformed), or a connection-level kind.
    /// </exception>
    public static async Task<KeystoneToken> AuthenticateAsync(
        SwiftTransport transport,
        SwiftSettings settings,
        TimeProvider clock,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                KeystoneToken token = await RequestAsync(transport, settings, clock, cancellationToken).ConfigureAwait(false);
                SwiftLog.SignedIn(logger, settings.TokensUri.Host, token.Lifetime);
                return token;
            }
            catch (StorageException exception) when (attempt < SwiftConstants.AuthenticationAttempts
                && exception.Kind is StorageErrorKind.Offline or StorageErrorKind.Timeout or StorageErrorKind.Transient or StorageErrorKind.Throttled)
            {
                SwiftLog.SignInRetry(logger, exception.Kind.ToString());
                TimeSpan delay = exception.RetryAfter is { } wait && wait > SwiftConstants.AuthenticationRetryDelay && wait < TimeSpan.FromSeconds(10)
                    ? wait
                    : SwiftConstants.AuthenticationRetryDelay;
                await Task.Delay(delay, clock, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task<KeystoneToken> RequestAsync(SwiftTransport transport, SwiftSettings settings, TimeProvider clock, CancellationToken cancellationToken)
    {
        const string Operation = "Signing in to the identity service";
        var body = new KeystoneTokenRequest
        {
            Auth = new KeystoneAuth
            {
                TenantId = settings.TenantId,
                PasswordCredentials = new KeystonePasswordCredentials { UserName = settings.UserName, Password = settings.Password },
            },
        };

        // A body with a known length: identity services behind some front ends refuse chunked request bodies.
        using var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body, SwiftJsonContext.Default.KeystoneTokenRequest));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, settings.TokensUri) { Content = content };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var watchdog = new InactivityWatchdog(transport.RequestTimeout, cancellationToken);
        HttpResponseMessage response;
        try
        {
            response = await transport.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, watchdog.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (watchdog.Expired)
        {
            throw StorageException.Timeout(Operation, exception);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or System.Net.Sockets.SocketException or System.Security.Authentication.AuthenticationException)
        {
            throw SwiftErrors.FromTransport(exception, Operation, null);
        }

        using (response)
        {
            DateTimeOffset received = clock.GetUtcNow();
            if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.NonAuthoritativeInformation or HttpStatusCode.Created))
            {
                throw await ErrorAsync(response, Operation, cancellationToken).ConfigureAwait(false);
            }

            KeystoneTokenResponse? parsed;
            try
            {
                using var stream = new TimedReadStream(response, await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), transport.RequestTimeout, 0, null);
                parsed = await JsonSerializer.DeserializeAsync(stream, SwiftJsonContext.Default.KeystoneTokenResponse, cancellationToken).ConfigureAwait(false);
            }
            catch (JsonException exception)
            {
                throw new StorageException(StorageErrorKind.NotSupported, "The identity service answered with something that is not a Keystone v2 token.", exception);
            }

            return Build(parsed, received);
        }
    }

    private static KeystoneToken Build(KeystoneTokenResponse? parsed, DateTimeOffset received)
    {
        KeystoneTokenInfo? token = parsed?.Access?.Token;
        if (token?.Id is not { Length: > 0 } id)
        {
            throw new StorageException(StorageErrorKind.NotSupported, "The identity service answered without a token.");
        }

        DateTimeOffset? expires = SwiftMetadata.ParseIdentityTime(token.Expires);
        DateTimeOffset? issued = SwiftMetadata.ParseIdentityTime(token.IssuedAt);
        TimeSpan lifetime;
        if (expires is { } end && issued is { } start && end > start)
        {
            lifetime = end - start;
        }
        else if (expires is { } absolute && absolute > received)
        {
            lifetime = absolute - received;
        }
        else
        {
            // No usable expiry: assume one hour, the shortest lifetime identity services commonly issue.
            lifetime = TimeSpan.FromHours(1);
        }

        DateTimeOffset expiresAt = received + lifetime;
        TimeSpan lead = lifetime > SwiftConstants.TokenRefreshLead * 2 ? SwiftConstants.TokenRefreshLead : lifetime / 2;

        var stores = new List<SwiftEndpoint>();
        foreach (KeystoneService service in parsed!.Access!.ServiceCatalog ?? [])
        {
            if (!string.Equals(service.Type, SwiftConstants.ObjectStoreType, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (KeystoneEndpoint endpoint in service.Endpoints ?? [])
            {
                if (endpoint.PublicUrl is { Length: > 0 } url
                    && Uri.TryCreate(url.Trim().TrimEnd('/'), UriKind.Absolute, out Uri? uri)
                    && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
                    && string.IsNullOrEmpty(uri.Query))
                {
                    string region = string.IsNullOrWhiteSpace(endpoint.Region) ? string.Empty : endpoint.Region.Trim();
                    if (!stores.Exists(existing => string.Equals(existing.Region, region, StringComparison.Ordinal)))
                    {
                        stores.Add(new SwiftEndpoint(region, uri));
                    }
                }
            }
        }

        KeystoneUser? user = parsed.Access.User;
        return new KeystoneToken
        {
            Id = id,
            ExpiresAt = expiresAt,
            RenewAt = expiresAt - lead,
            Lifetime = lifetime,
            ObjectStores = stores,
            TenantId = token.Tenant?.Id,
            TenantName = token.Tenant?.Name,
            UserId = user?.Id,
            UserName = user?.UserName ?? user?.Name,
        };
    }

    private static async Task<StorageException> ErrorAsync(HttpResponseMessage response, string operation, CancellationToken cancellationToken)
    {
        StorageException mapped = await SwiftErrors.FromResponseAsync(response, operation, null, SwiftErrorContext.Identity, cancellationToken).ConfigureAwait(false);
        string? message = mapped.ProviderMessage;
        if (message is not null && message.StartsWith('{'))
        {
            try
            {
                KeystoneErrorResponse? error = JsonSerializer.Deserialize(message, SwiftJsonContext.Default.KeystoneErrorResponse);
                if (error?.Error?.Message is { Length: > 0 } text)
                {
                    message = SwiftErrors.Clean(text);
                }
            }
            catch (JsonException)
            {
                // The body was cut short or is not Keystone's error shape; keep the raw text.
            }
        }

        return new StorageException(mapped.Kind, mapped.Message)
        {
            ProviderCode = mapped.ProviderCode,
            ProviderMessage = message,
            RetryAfter = mapped.RetryAfter,
            SettingKey = mapped.SettingKey,
        };
    }
}
