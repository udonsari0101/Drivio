using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.MailRuCloud.Api;

namespace Drivio.Providers.MailRuCloud.Auth;

/// <summary>
/// A token session: tokens of the service's token endpoint, obtained with the account's e-mail address and
/// password (the OAuth 2.0 password grant). Used when the user supplied an application registration (a client
/// id) - the service accepts application passwords only here, and nothing is built into the product.
/// </summary>
/// <remarks>
/// <para>
/// <b>Source.</b> The specification (report 11 §4.8) names a token record with <c>tsa_token</c>,
/// <c>length</c>, <c>timeout</c> and <c>error_code</c> and the steps sign-in, second-step sign-in with the
/// <c>tsa_token</c>, and refresh against <c>o2.mail.ru</c>; the open-source rclone client documents the endpoint
/// <c>https://o2.mail.ru/token</c>, the password grant (form fields <c>client_id</c>, <c>grant_type=password</c>,
/// <c>username</c>, <c>password</c>), the <c>/api/m1</c> API with an <c>access_token</c> query parameter, and
/// content-server addresses with <c>client_id</c> and <c>token</c> query parameters. The second step - the same
/// grant with <c>tsa_token</c> and <c>auth_code</c> instead of the password - is <i>inferred</i> from the
/// names of that record. A token answer without <c>access_token</c> and without <c>tsa_token</c> is a
/// refusal (<see cref="StorageErrorKind.AuthenticationRequired"/>).
/// </para>
/// <para>
/// Tokens are stored with <see cref="OAuthToken.Save"/>; an access token is refreshed (grant
/// <c>refresh_token</c>) <see cref="EngineLimits.TokenRefreshLeadSeconds"/> seconds before it expires and after
/// the API refused it.
/// </para>
/// </remarks>
internal sealed class MailRuTokenSession : MailRuSession
{
    private readonly string _clientId;
    private readonly string? _clientSecret;
    private OAuthToken? _token;

    public MailRuTokenSession(ProviderContext context, HttpClient http, MailRuEndpoints endpoints, ILogger logger, string clientId, string? clientSecret)
        : base(context, http, endpoints, logger)
    {
        _clientId = clientId;
        _clientSecret = clientSecret;
    }

    /// <inheritdoc />
    public override string Kind => "token";

    /// <inheritdoc />
    public override string ApiPrefix => "api/m1/";

    private static TimeSpan Lead => TimeSpan.FromSeconds(EngineLimits.TokenRefreshLeadSeconds);

    /// <inheritdoc />
    public override void AddApiAuthorization(bool post, List<KeyValuePair<string, string>> query, List<KeyValuePair<string, string>> form)
    {
        query.Add(new("access_token", Volatile.Read(ref _token)?.AccessToken ?? string.Empty));
        if (post && Account.Length > 0)
        {
            form.Add(new("email", Account));
            form.Add(new("x-email", Account));
        }
    }

    /// <inheritdoc />
    public override Uri AuthorizeContent(Uri address)
    {
        string access = Volatile.Read(ref _token)?.AccessToken ?? string.Empty;
        string separator = string.IsNullOrEmpty(address.Query) ? "?" : "&";
        return new Uri(address.AbsoluteUri + separator + "client_id=" + Uri.EscapeDataString(_clientId) + "&token=" + Uri.EscapeDataString(access));
    }

    /// <inheritdoc />
    protected override async Task<bool> TryResumeAsync(CancellationToken cancellationToken)
    {
        string login = NormalizeLogin(Context.GetRequired(FieldKeys.UserName));
        string? kind = ReadStoredKind(out string? account);
        OAuthToken? stored = OAuthToken.Load(Context.Secrets);
        if (stored is null || kind != Kind || !string.Equals(account, login, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        Account = login;
        Volatile.Write(ref _token, stored);
        if (stored.IsExpired(Context.Clock.GetUtcNow(), Lead) && !await RefreshTokenAsync(cancellationToken).ConfigureAwait(false))
        {
            MailRuLog.StoredSessionRefused(Logger, Kind);
            Volatile.Write(ref _token, null);
            return false;
        }

        MailRuLog.SessionResumed(Logger, Kind);
        return true;
    }

    /// <inheritdoc />
    protected override async Task SignInAsync(IUserPrompt? prompt, CancellationToken cancellationToken)
    {
        (string login, string password) = await GetCredentialsAsync(prompt, cancellationToken).ConfigureAwait(false);
        try
        {
            MailRuTokenResponse answer = await RequestAsync(
                [new("grant_type", "password"), new("username", login), new("password", password)], cancellationToken).ConfigureAwait(false);

            for (int attempt = 1; answer.AccessToken is null && answer.TsaToken is { } tsa; attempt++)
            {
                if (attempt > MaxCodeAttempts)
                {
                    throw new StorageException(StorageErrorKind.AuthenticationRequired, "Mail.ru refused the second-step code too often.") { ProviderCode = "tsa" };
                }

                MailRuLog.SecondStepRequested(Logger, Kind, attempt);
                string code = await AskCodeAsync(prompt, login, attempt, null, cancellationToken).ConfigureAwait(false);
                MailRuTokenResponse next = await RequestAsync(
                    [new("grant_type", "password"), new("username", login), new("tsa_token", tsa), new("auth_code", code)], cancellationToken).ConfigureAwait(false);

                // A refused code keeps the half-finished sign-in open: ask again with the same handle.
                answer = next.AccessToken is not null || next.TsaToken is not null ? next : new MailRuTokenResponse { TsaToken = tsa, Error = next.Error };
            }

            if (answer.AccessToken is null)
            {
                throw new StorageException(StorageErrorKind.AuthenticationRequired, "Mail.ru refused the e-mail address or password.")
                {
                    ProviderCode = answer.ErrorCode is { } number ? number.ToString(CultureInfo.InvariantCulture) : answer.Error,
                    ProviderMessage = answer.Error,
                    SettingKey = FieldKeys.Password,
                };
            }

            Account = login;
            Store(answer, null);
            MailRuLog.SignedIn(Logger, Kind);
        }
        catch (StorageException exception) when (exception.Kind is StorageErrorKind.AuthenticationRequired)
        {
            OAuthToken.Clear(Context.Secrets);
            Context.Secrets.Set(ProviderSecretKeys.Session, null);
            Volatile.Write(ref _token, null);
            throw;
        }
    }

    /// <inheritdoc />
    protected override Task<bool> TryRenewAsync(MailRuError error, CancellationToken cancellationToken) => RefreshTokenAsync(cancellationToken);

    /// <inheritdoc />
    protected override async Task<bool> RefreshCoreAsync(bool force, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _token) is not { } token || (!force && !token.IsExpired(Context.Clock.GetUtcNow(), Lead)))
        {
            return false;
        }

        return await RefreshTokenAsync(cancellationToken).ConfigureAwait(false)
            ? true
            : throw StorageException.AuthenticationRequired("The Mail.ru refresh token is no longer accepted.");
    }

    /// <summary>Refreshes the access token; <c>false</c> when the refresh token is refused (or there is none).</summary>
    private async Task<bool> RefreshTokenAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _token)?.RefreshToken is not { } refresh)
        {
            return false;
        }

        MailRuTokenResponse answer = await RequestAsync([new("grant_type", "refresh_token"), new("refresh_token", refresh)], cancellationToken).ConfigureAwait(false);
        if (answer.AccessToken is null)
        {
            return false;
        }

        Store(answer, refresh);
        MailRuLog.TokenRefreshed(Logger);
        return true;
    }

    /// <summary>Sends one token request; answers that are refusals come back as documents, transport failures and server errors as exceptions.</summary>
    private async Task<MailRuTokenResponse> RequestAsync(List<KeyValuePair<string, string>> fields, CancellationToken cancellationToken)
    {
        fields.Insert(0, new("client_id", _clientId));
        if (_clientSecret is not null)
        {
            fields.Insert(1, new("client_secret", _clientSecret));
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoints.Token) { Content = Form(fields) };
        HttpResponseMessage response;
        try
        {
            response = await Http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            throw MailRuErrors.MapTransport(exception, "Mail.ru token");
        }

        using (response)
        {
            int status = (int)response.StatusCode;
            if (status >= 500 || status is 429 or 408)
            {
                throw StorageException.FromHttpStatus(status, "Mail.ru token", MailRuErrors.RetryAfter(response, Context.Clock));
            }

            try
            {
                return await response.Content.ReadFromJsonAsync(MailRuJson.Default.MailRuTokenResponse, cancellationToken).ConfigureAwait(false)
                    ?? throw new JsonException("empty");
            }
            catch (Exception exception) when (exception is JsonException or NotSupportedException)
            {
                if (status is >= 400)
                {
                    return new MailRuTokenResponse { Error = status.ToString(CultureInfo.InvariantCulture) };
                }

                throw StorageException.Transient("The Mail.ru token endpoint sent an answer that is not the expected JSON document.", exception);
            }
        }
    }

    private void Store(MailRuTokenResponse answer, string? previousRefresh)
    {
        DateTimeOffset now = Context.Clock.GetUtcNow();
        var token = new OAuthToken
        {
            AccessToken = answer.AccessToken!,
            RefreshToken = answer.RefreshToken ?? previousRefresh,
            ExpiresUtc = answer.ExpiresIn is > 0 ? now.AddSeconds(answer.ExpiresIn.Value) : null,
        };
        token.Save(Context.Secrets);
        Context.Secrets.Set(
            ProviderSecretKeys.Session,
            JsonSerializer.Serialize(new MailRuStoredSession { Kind = Kind, Account = Account }, MailRuJson.Default.MailRuStoredSession));
        Volatile.Write(ref _token, token);
    }

    private string? ReadStoredKind(out string? account)
    {
        account = null;
        if (Context.GetSecret(ProviderSecretKeys.Session) is not { } text)
        {
            return null;
        }

        try
        {
            MailRuStoredSession? stored = JsonSerializer.Deserialize(text, MailRuJson.Default.MailRuStoredSession);
            account = stored?.Account;
            return stored?.Kind;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
