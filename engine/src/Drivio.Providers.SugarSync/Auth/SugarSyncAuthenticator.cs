using System.Globalization;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Storage;
using Drivio.Providers.SugarSync.Http;
using Drivio.Providers.SugarSync.Xml;

namespace Drivio.Providers.SugarSync.Auth;

/// <summary>An access token: the value sent as <c>Authorization</c> header, when to renew it and whose it is.</summary>
/// <param name="Value">The token, exactly as the service handed it out. Confidential.</param>
/// <param name="ExpiresAt">When the service stops accepting it (local clock).</param>
/// <param name="RenewAt">When it is renewed ahead of its expiry (the refresh lead of section 15).</param>
/// <param name="UserPath">The path of the user resource the token belongs to.</param>
internal sealed record SugarSyncAccessToken(string Value, DateTimeOffset ExpiresAt, DateTimeOffset RenewAt, string UserPath)
{
    /// <summary>Hides the token.</summary>
    public override string ToString() => $"SugarSyncAccessToken {{ ExpiresAt = {ExpiresAt:O} }}";
}

/// <summary>
/// Signs in to the service and keeps the access token of one provider instance usable.
/// </summary>
/// <remarks>
/// <para>
/// The service's sign-in has two steps. The account's e-mail address and password, together with the
/// application id and the developer keys of the user's registration, buy a refresh token
/// (<c>POST /app-authorization</c>, the token is the <c>Location</c> of the answer). The refresh token with the
/// developer keys buys an access token (<c>POST /authorization</c>, again the <c>Location</c>), which every
/// request carries as its <c>Authorization</c> header until it expires. The refresh token is kept in the
/// drive's secrets (<see cref="SugarSyncSession"/>), so that later connections need no password.
/// </para>
/// <para>
/// The access token is renewed before it expires and after the service rejected it, one renewal at a time
/// however many requests ask. When the refresh token is refused the password is used again; when the
/// password is missing or refused the user is asked through the prompt channel during a connect, and the drive
/// needs a new sign-in otherwise (<see cref="StorageErrorKind.AuthenticationRequired"/>).
/// </para>
/// </remarks>
internal sealed class SugarSyncAuthenticator : IDisposable
{
    private readonly SugarSyncHttp _http;
    private readonly ProviderContext _context;
    private readonly SugarSyncRegistration _registration;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private SugarSyncAccessToken? _token;
    private string? _refreshToken;
    private string? _promptedUser;
    private string? _promptedPassword;

    public SugarSyncAuthenticator(SugarSyncHttp http, ProviderContext context, SugarSyncRegistration registration, ILogger logger)
    {
        _http = http;
        _context = context;
        _registration = registration;
        _logger = logger;
    }

    /// <summary>The token of the last sign-in; <c>null</c> before the first.</summary>
    public SugarSyncAccessToken? Current => Volatile.Read(ref _token);

    /// <summary>
    /// The prompt for credentials while a connect or an interactive sign-in runs; <c>null</c> otherwise, so
    /// that a background request never opens a dialog.
    /// </summary>
    public IUserPrompt? InteractivePrompt { get; set; }

    /// <summary>A token that is not within the refresh lead of its expiry; signs in when there is none.</summary>
    public ValueTask<SugarSyncAccessToken> GetTokenAsync(CancellationToken cancellationToken)
    {
        SugarSyncAccessToken? current = Current;
        if (current is not null && _http.Clock.GetUtcNow() < current.RenewAt)
        {
            return ValueTask.FromResult(current);
        }

        return new ValueTask<SugarSyncAccessToken>(RenewAsync(current, force: false, fresh: false, cancellationToken));
    }

    /// <summary>
    /// Makes sure a usable token exists for a connect: a saved access token that is still valid is taken over,
    /// otherwise one is requested.
    /// </summary>
    public Task<SugarSyncAccessToken> EnsureSignedInAsync(CancellationToken cancellationToken) =>
        RenewAsync(Current, force: false, fresh: false, cancellationToken);

    /// <summary>Signs in afresh with the password, ignoring any saved session (an explicit sign-in).</summary>
    public Task<SugarSyncAccessToken> SignInWithPasswordAsync(CancellationToken cancellationToken) =>
        RenewAsync(Current, force: true, fresh: true, cancellationToken);

    /// <summary>Requests a new access token now, whatever the current one (a forced refresh).</summary>
    public Task<SugarSyncAccessToken> RefreshAsync(CancellationToken cancellationToken) =>
        RenewAsync(Current, force: true, fresh: false, cancellationToken);

    /// <summary>
    /// Replaces a token the service rejected. When another request renewed it meanwhile, the newer token is
    /// returned without asking the service.
    /// </summary>
    public Task<SugarSyncAccessToken> RenewAfterRejectionAsync(SugarSyncAccessToken rejected, CancellationToken cancellationToken)
    {
        SugarSyncLog.AccessTokenRejected(_logger);
        return RenewAsync(rejected, force: true, fresh: false, cancellationToken);
    }

    public void Dispose() => _gate.Dispose();

    private async Task<SugarSyncAccessToken> RenewAsync(SugarSyncAccessToken? stale, bool force, bool fresh, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SugarSyncAccessToken? current = Current;
            DateTimeOffset now = _http.Clock.GetUtcNow();
            if (!fresh && current is not null && !ReferenceEquals(current, stale) && now < current.RenewAt)
            {
                // Renewed by another request while this one waited.
                return current;
            }

            if (!force && current is not null && now < current.RenewAt)
            {
                return current;
            }

            try
            {
                SugarSyncAccessToken token = await SignInAsync(force, fresh, cancellationToken).ConfigureAwait(false);
                Volatile.Write(ref _token, token);
                return token;
            }
            catch (StorageException exception) when (!force && current is not null && _http.Clock.GetUtcNow() < current.ExpiresAt
                && exception.Kind is StorageErrorKind.Offline or StorageErrorKind.Timeout or StorageErrorKind.Transient or StorageErrorKind.Throttled)
            {
                // An early renewal failed for a passing reason: the old token still works until it expires.
                return current;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    // ------------------------------------------------------------------------------------ the sign-in

    private async Task<SugarSyncAccessToken> SignInAsync(bool force, bool fresh, CancellationToken cancellationToken)
    {
        string userName = CurrentUserName();
        string fingerprint = _registration.Fingerprint(userName);

        if (!fresh)
        {
            SugarSyncSession? saved = SugarSyncSession.Load(_context.Secrets, fingerprint);
            string? refresh = _refreshToken ?? saved?.RefreshToken;

            // A saved access token that is still good is taken over when this instance has none yet (a connect).
            if (!force && Current is null && saved is { AccessToken: { } access, AccessExpiresUtc: { } expires, UserPath: { } user }
                && string.Equals(saved.RefreshToken, refresh, StringComparison.Ordinal)
                && Token(access, expires, user) is { } restored && _http.Clock.GetUtcNow() < restored.RenewAt)
            {
                _refreshToken = refresh;
                return restored;
            }

            if (refresh is not null)
            {
                SugarSyncLog.RenewingAccessToken(_logger, force ? "forced or rejected" : "expiring");
                (SugarSyncAccessToken? token, int status) = await RequestAccessTokenAsync(refresh, cancellationToken).ConfigureAwait(false);
                if (token is not null)
                {
                    _refreshToken = refresh;
                    Persist(fingerprint, refresh, token);
                    return token;
                }

                SugarSyncLog.RefreshTokenRefused(_logger, status);
                _refreshToken = null;
                SugarSyncSession.Clear(_context.Secrets);
            }
        }

        return await SignInWithCredentialsAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<SugarSyncAccessToken> SignInWithCredentialsAsync(CancellationToken cancellationToken)
    {
        int attempt = 1;
        (string userName, string? password) = (CurrentUserName(), _promptedPassword ?? _context.GetSecret(FieldKeys.Password));
        if (password is null)
        {
            (userName, password) = await PromptAsync(userName, attempt, "No password is stored for this drive.", cancellationToken).ConfigureAwait(false);
        }

        while (true)
        {
            SugarSyncLog.SigningInWithPassword(_logger);
            string? refresh = await RequestRefreshTokenAsync(userName, password, cancellationToken).ConfigureAwait(false);
            if (refresh is not null)
            {
                (SugarSyncAccessToken? token, int status) = await RequestAccessTokenAsync(refresh, cancellationToken).ConfigureAwait(false);
                if (token is null)
                {
                    throw new StorageException(
                        StorageErrorKind.AuthenticationRequired,
                        string.Create(CultureInfo.InvariantCulture, $"The service refused the refresh token it had just issued (HTTP {status})."))
                    {
                        ProviderCode = status.ToString(CultureInfo.InvariantCulture),
                    };
                }

                _refreshToken = refresh;
                Persist(_registration.Fingerprint(userName), refresh, token);
                return token;
            }

            SugarSyncLog.CredentialsRefused(_logger, attempt);
            attempt++;
            if (InteractivePrompt is null || attempt > EngineLimits.AuthenticationAttemptsPerConnect)
            {
                throw new StorageException(
                    StorageErrorKind.AuthenticationRequired,
                    "The service refused the account's e-mail address and password, or the developer keys of the application registration.")
                {
                    SettingKey = FieldKeys.Password,
                    ProviderCode = "401",
                };
            }

            (userName, password) = await PromptAsync(userName, attempt, "The service refused the credentials.", cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<(string UserName, string Password)> PromptAsync(string userName, int attempt, string reason, CancellationToken cancellationToken)
    {
        IUserPrompt prompt = InteractivePrompt
            ?? throw new StorageException(StorageErrorKind.AuthenticationRequired, reason) { SettingKey = FieldKeys.Password };
        var request = new UserPromptRequest
        {
            Kind = UserPromptKind.Credentials,
            Subject = userName,
            Attempt = attempt,
            AllowRemember = true,
            Fields =
            [
                new UserPromptField { Key = FieldKeys.UserName, LabelKey = ProviderStringKeys.Fields.UserName, InitialValue = userName },
                new UserPromptField
                {
                    Key = FieldKeys.Password,
                    Kind = ProviderFieldKind.Password,
                    LabelKey = ProviderStringKeys.Fields.Password,
                    IsSecret = true,
                },
            ],
        };

        UserPromptResponse answer = await prompt.PromptAsync(request, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.AuthenticationCanceled();
        string newUser = answer.Get(FieldKeys.UserName)?.Trim() ?? userName;
        string newPassword = answer.Values.TryGetValue(FieldKeys.Password, out string? typed) ? typed : string.Empty;
        _promptedUser = newUser;
        _promptedPassword = newPassword;
        if (answer.Remember)
        {
            _context.Secrets.Set(FieldKeys.Password, newPassword);
            if (!string.Equals(newUser, _context.GetString(FieldKeys.UserName), StringComparison.Ordinal))
            {
                _context.Remember(FieldKeys.UserName, newUser);
            }
        }

        return (newUser, newPassword);
    }

    private string CurrentUserName() => _promptedUser ?? _context.GetString(FieldKeys.UserName) ?? throw StorageException.MissingSetting(FieldKeys.UserName);

    private void Persist(string fingerprint, string refresh, SugarSyncAccessToken token) =>
        new SugarSyncSession
        {
            Fingerprint = fingerprint,
            RefreshToken = refresh,
            AccessToken = token.Value,
            AccessExpiresUtc = token.ExpiresAt,
            UserPath = token.UserPath,
        }.Save(_context.Secrets);

    private SugarSyncAccessToken Token(string value, DateTimeOffset expiresAt, string userPath)
    {
        DateTimeOffset now = _http.Clock.GetUtcNow();
        TimeSpan lifetime = expiresAt - now;
        DateTimeOffset renewAt = lifetime > SugarSyncConstants.TokenRefreshLead * 2
            ? expiresAt - SugarSyncConstants.TokenRefreshLead
            : now + (lifetime > TimeSpan.Zero ? lifetime / 2 : TimeSpan.Zero);
        return new SugarSyncAccessToken(value, expiresAt, renewAt, userPath);
    }

    // ------------------------------------------------------------------------------------ the two requests

    /// <summary>Asks for a refresh token; <c>null</c> when the service refused the credentials (401).</summary>
    private async Task<string?> RequestRefreshTokenAsync(string userName, string password, CancellationToken cancellationToken)
    {
        const string Operation = "Signing in (refresh token)";
        using var request = new HttpRequestMessage(HttpMethod.Post, _http.Endpoints.AppAuthorization)
        {
            Content = SugarSyncHttp.Xml(SugarSyncXml.AppAuthorization(
                userName, password, _registration.ApplicationId, _registration.AccessKeyId, _registration.PrivateAccessKey)),
        };
        using HttpResponseMessage response = await _http.SendAsync(request, transfer: false, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        int status = (int)response.StatusCode;
        if (response.IsSuccessStatusCode)
        {
            return Location(response, Operation);
        }

        string? message = Redact(
            SugarSyncXml.ErrorMessage(await SugarSyncErrors.ReadBodyAsync(response, cancellationToken).ConfigureAwait(false), SugarSyncConstants.MaxProviderMessageLength),
            password,
            _registration.PrivateAccessKey);
        switch (status)
        {
            case 401 or 403:
                return null;
            case 400:
                throw new StorageException(
                    StorageErrorKind.InvalidConfiguration,
                    "The service did not accept the sign-in request; the application id of the registration may be wrong.")
                {
                    SettingKey = AppSecretKeys.ForApplication(ApplicationKeys.SugarSync, ApplicationFieldKeys.ApplicationId),
                    ProviderCode = "400",
                    ProviderMessage = message,
                };
            default:
                throw SugarSyncErrors.FromStatus(
                    status, Operation, null, SugarSyncErrorContext.Content, false, SugarSyncErrors.RetryAfter(response, _http.Clock), message);
        }
    }

    /// <summary>Asks for an access token; the token is <c>null</c> when the service refused the refresh token.</summary>
    private async Task<(SugarSyncAccessToken? Token, int Status)> RequestAccessTokenAsync(string refreshToken, CancellationToken cancellationToken)
    {
        const string Operation = "Signing in (access token)";
        using var request = new HttpRequestMessage(HttpMethod.Post, _http.Endpoints.Authorization)
        {
            Content = SugarSyncHttp.Xml(SugarSyncXml.TokenAuthRequest(_registration.AccessKeyId, _registration.PrivateAccessKey, refreshToken)),
        };
        using HttpResponseMessage response = await _http.SendAsync(request, transfer: false, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        int status = (int)response.StatusCode;
        if (!response.IsSuccessStatusCode)
        {
            if (status is 400 or 401 or 403 or 404)
            {
                return (null, status);
            }

            string? message = Redact(
                SugarSyncXml.ErrorMessage(await SugarSyncErrors.ReadBodyAsync(response, cancellationToken).ConfigureAwait(false), SugarSyncConstants.MaxProviderMessageLength),
                refreshToken,
                _registration.PrivateAccessKey);
            throw SugarSyncErrors.FromStatus(
                status, Operation, null, SugarSyncErrorContext.Content, false, SugarSyncErrors.RetryAfter(response, _http.Clock), message);
        }

        string access = Location(response, Operation);
        Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        XDocument document;
        await using (body.ConfigureAwait(false))
        {
            document = await SugarSyncXml.LoadAsync(body, Operation, cancellationToken).ConfigureAwait(false);
        }

        SsAuthorization authorization = SugarSyncXml.ReadAuthorization(document, Operation);
        string userPath = _http.Endpoints.ToPath(authorization.User)
            ?? throw new StorageException(StorageErrorKind.Unknown, $"{Operation}: the answer names no user resource on the API host.");

        // The lifetime is measured against the answer's own date, so that a skewed local clock does not distort it.
        DateTimeOffset now = _http.Clock.GetUtcNow();
        TimeSpan lifetime = authorization.Expiration is { } expiration
            ? expiration - (response.Headers.Date ?? now)
            : SugarSyncConstants.AssumedTokenLifetime;
        return (Token(access, now + lifetime, userPath), status);
    }

    private static string Location(HttpResponseMessage response, string operation)
    {
        string? location = response.Headers.Location?.OriginalString;
        if (string.IsNullOrWhiteSpace(location))
        {
            throw new StorageException(StorageErrorKind.Unknown, $"{operation}: the answer has no Location header.");
        }

        return location.Trim();
    }

    /// <summary>Removes the confidential values a service's error text might repeat.</summary>
    private static string? Redact(string? text, params ReadOnlySpan<string> secrets)
    {
        foreach (string secret in secrets)
        {
            if (text is not null && secret.Length >= 4)
            {
                text = text.Replace(secret, "***", StringComparison.Ordinal);
            }
        }

        return text;
    }
}
