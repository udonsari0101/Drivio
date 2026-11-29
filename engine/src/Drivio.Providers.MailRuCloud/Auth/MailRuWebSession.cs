using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.MailRuCloud.Api;

namespace Drivio.Providers.MailRuCloud.Auth;

/// <summary>
/// A web session: the sign-in of the service's own web page, its cookies, and the CSRF token the web API v2
/// wants with every request. The default kind of session - it needs no application registration.
/// </summary>
/// <remarks>
/// <para>
/// <b>Source.</b> The service documents neither its web sign-in nor its web API. The sequence below is the one
/// the service's sign-in page and web client perform, as recorded by report 11 §4.8 (hosts <c>auth.mail.ru</c>
/// and <c>cloud.mail.ru</c>) and by open-source clients of the web API; every step of it is therefore
/// <i>inferred</i>, and each step fails with a precise, non-retried error when the service answers otherwise.
/// </para>
/// <list type="number">
/// <item><description><c>POST {auth}cgi-bin/auth</c> with the form fields <c>Login</c> (the e-mail address),
/// <c>Password</c> and <c>saveauth=1</c>. Signed in when the answer (or a redirect inside the sign-in hosts that
/// follows it) sets the portal session cookie <c>Mpop</c>.</description></item>
/// <item><description>Accounts with two-step verification instead get a page that carries a <c>csrf</c> value
/// (as <c>"csrf":"..."</c> or as a hidden form field). The code is asked through the prompt channel and sent
/// with <c>POST {auth}cgi-bin/secstep</c> (<c>Login</c>, <c>csrf</c>, <c>AuthCode</c>, <c>Permanent=1</c> -
/// "remember this computer", which keeps later resumptions free of codes). A refused code is asked again, at
/// most <see cref="MailRuSession.MaxCodeAttempts"/> times.</description></item>
/// <item><description><c>GET {auth}sdc?from={cloud}home/</c> and the redirects to <c>.../sdc</c> addresses that
/// follow it hand the portal session to the cloud host (cookie <c>sdcs</c>).</description></item>
/// <item><description><c>POST {cloud}api/v2/tokens/csrf</c> answers <c>{"body":{"token":"..."}}</c>: the CSRF
/// token every API call then carries (<c>token</c>, with <c>api=2</c>; on POST as form fields together with
/// <c>email</c> and <c>x-email</c>).</description></item>
/// </list>
/// <para>
/// The cookies and the token are stored in the drive's secrets (<see cref="ProviderSecretKeys.Cookies"/>,
/// <see cref="ProviderSecretKeys.Session"/>). A refused request (<see cref="MailRuError.IsSessionRejected"/>) first
/// gets a new CSRF token, then a new hand-over to the cloud host, and only then a new sign-in with the stored
/// password. Content servers are authorised by the same cookies. The service is known to refuse application
/// passwords on its web sign-in page; such passwords need the token session (<see cref="MailRuTokenSession"/>).
/// </para>
/// </remarks>
internal sealed partial class MailRuWebSession : MailRuSession
{
    /// <summary>The name of the portal session cookie the sign-in sets.</summary>
    public const string PortalCookie = "Mpop";

    private const int MaxRedirects = 6;
    private const int PageLimit = 512 * 1024;

    private readonly MailRuCookieJar _jar;
    private string? _csrf;

    public MailRuWebSession(ProviderContext context, HttpClient http, MailRuCookieJar jar, MailRuEndpoints endpoints, ILogger logger)
        : base(context, http, endpoints, logger)
    {
        _jar = jar;
    }

    /// <inheritdoc />
    public override string Kind => "web";

    /// <inheritdoc />
    public override string ApiPrefix => "api/v2/";

    /// <inheritdoc />
    public override void AddApiAuthorization(bool post, List<KeyValuePair<string, string>> query, List<KeyValuePair<string, string>> form)
    {
        // Without a token (a renewal failed) the request goes without one; the service refuses it as a session
        // matter and the session reports the remembered failure.
        List<KeyValuePair<string, string>> target = post ? form : query;
        if (Volatile.Read(ref _csrf) is { } csrf)
        {
            target.Add(new("token", csrf));
        }

        target.Add(new("api", "2"));
        if (post && Account.Length > 0)
        {
            form.Add(new("email", Account));
            form.Add(new("x-email", Account));
        }
    }

    /// <inheritdoc />
    public override Uri AuthorizeContent(Uri address) => address;

    /// <inheritdoc />
    protected override async Task<bool> TryResumeAsync(CancellationToken cancellationToken)
    {
        string login = NormalizeLogin(Context.GetRequired(FieldKeys.UserName));
        MailRuStoredSession? stored = ReadStoredSession();
        if (stored is not { Kind: "web" } || !string.Equals(stored.Account, login, StringComparison.OrdinalIgnoreCase)
            || !_jar.Restore(Context.GetSecret(ProviderSecretKeys.Cookies), Context.Clock.GetUtcNow()))
        {
            return false;
        }

        Account = login;
        string? csrf = await FetchCsrfAsync(cancellationToken).ConfigureAwait(false);
        if (csrf is null)
        {
            MailRuLog.StoredSessionRefused(Logger, Kind);
            _jar.Clear();
            return false;
        }

        Volatile.Write(ref _csrf, csrf);
        Save();
        MailRuLog.SessionResumed(Logger, Kind);
        return true;
    }

    /// <inheritdoc />
    protected override async Task SignInAsync(IUserPrompt? prompt, CancellationToken cancellationToken)
    {
        (string login, string password) = await GetCredentialsAsync(prompt, cancellationToken).ConfigureAwait(false);
        _jar.Clear();
        Volatile.Write(ref _csrf, null);
        try
        {
            Step step = await SubmitAsync(
                new Uri(Endpoints.Auth, "cgi-bin/auth"),
                [new("Login", login), new("Password", password), new("saveauth", "1")],
                cancellationToken).ConfigureAwait(false);

            if (!step.SignedIn && step.Csrf is { } csrf)
            {
                for (int attempt = 1; ; attempt++)
                {
                    MailRuLog.SecondStepRequested(Logger, Kind, attempt);
                    string code = await AskCodeAsync(prompt, login, attempt, null, cancellationToken).ConfigureAwait(false);
                    Step next = await SubmitAsync(
                        new Uri(Endpoints.Auth, "cgi-bin/secstep"),
                        [new("Login", login), new("csrf", csrf), new("AuthCode", code), new("Permanent", "1")],
                        cancellationToken).ConfigureAwait(false);
                    if (next.SignedIn)
                    {
                        step = next;
                        break;
                    }

                    if (attempt >= MaxCodeAttempts)
                    {
                        throw new StorageException(StorageErrorKind.AuthenticationRequired, "Mail.ru refused the second-step code too often.")
                        {
                            ProviderCode = "secstep",
                        };
                    }

                    // The code was refused; the page that says so carries the value for the next attempt.
                    csrf = next.Csrf ?? csrf;
                }
            }

            if (!step.SignedIn)
            {
                throw new StorageException(
                    StorageErrorKind.AuthenticationRequired,
                    "Mail.ru refused the e-mail address or password (the web sign-in does not accept application passwords).")
                {
                    ProviderCode = "auth",
                    SettingKey = FieldKeys.Password,
                };
            }

            Account = login;
            if (!await HandOverAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new StorageException(StorageErrorKind.AuthenticationRequired, "Mail.ru Cloud did not accept the new session.") { ProviderCode = "nosdc" };
            }

            Save();
            MailRuLog.SignedIn(Logger, Kind);
        }
        catch (StorageException exception) when (exception.Kind is StorageErrorKind.AuthenticationRequired)
        {
            Forget();
            throw;
        }
    }

    /// <inheritdoc />
    protected override async Task<bool> TryRenewAsync(MailRuError error, CancellationToken cancellationToken)
    {
        if (error.Code is "token" or "csrf")
        {
            string? csrf = await FetchCsrfAsync(cancellationToken).ConfigureAwait(false);
            if (csrf is not null)
            {
                Volatile.Write(ref _csrf, csrf);
                Save();
                return true;
            }
        }

        // The cloud host may have dropped its own cookie while the portal session lives on.
        if (_jar.Has(Endpoints.Auth, PortalCookie) && await HandOverAsync(cancellationToken).ConfigureAwait(false))
        {
            Save();
            return true;
        }

        return false;
    }

    /// <inheritdoc />
    protected override async Task<bool> RefreshCoreAsync(bool force, CancellationToken cancellationToken)
    {
        if (!force || Volatile.Read(ref _csrf) is null)
        {
            return false;
        }

        string? csrf = await FetchCsrfAsync(cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.AuthenticationRequired("The Mail.ru Cloud session is no longer accepted.");
        Volatile.Write(ref _csrf, csrf);
        Save();
        return true;
    }

    /// <summary>Hands the portal session to the cloud host and fetches the CSRF token; <c>false</c> when the cloud refuses.</summary>
    private async Task<bool> HandOverAsync(CancellationToken cancellationToken)
    {
        Uri sdc = new(Endpoints.Auth, "sdc?from=" + Uri.EscapeDataString(new Uri(Endpoints.Cloud, "home/").AbsoluteUri));
        HttpResponseMessage response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, sdc), "sdc", cancellationToken).ConfigureAwait(false);
        try
        {
            for (int hop = 0; ; hop++)
            {
                if ((int)response.StatusCode is >= 500)
                {
                    throw StorageException.FromHttpStatus((int)response.StatusCode, "Mail.ru sdc");
                }

                if (hop >= MaxRedirects
                    || !IsRedirect(response, out Uri? target)
                    || !IsSignInHost(target)
                    || !target.AbsolutePath.EndsWith("/sdc", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                HttpResponseMessage next = await SendAsync(new HttpRequestMessage(HttpMethod.Get, target), "sdc", cancellationToken).ConfigureAwait(false);
                response.Dispose();
                response = next;
            }
        }
        finally
        {
            response.Dispose();
        }

        string? csrf = await FetchCsrfAsync(cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref _csrf, csrf);
        return csrf is not null;
    }

    /// <summary>Fetches a CSRF token; <c>null</c> when the cloud does not accept the session.</summary>
    private async Task<string?> FetchCsrfAsync(CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Endpoints.Cloud, "api/v2/tokens/csrf"))
        {
            Content = Form([new("api", "2")]),
        };
        using HttpResponseMessage response = await SendAsync(request, "tokens/csrf", cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            MailRuError error = await MailRuErrors.ReadAsync(response, cancellationToken).ConfigureAwait(false);
            if (error.IsSessionRejected || IsRedirect(response, out _))
            {
                return null;
            }

            throw MailRuErrors.ToException(error, "tokens/csrf", null, MailRuErrors.RetryAfter(response, Context.Clock));
        }

        MailRuCsrf? body = await MailRuApi.ReadBodyAsync(response, MailRuJson.Default.MailRuCsrf, "tokens/csrf", cancellationToken).ConfigureAwait(false);
        return string.IsNullOrEmpty(body?.Token)
            ? throw StorageException.Transient("Mail.ru Cloud tokens/csrf answered without a token.")
            : body.Token;
    }

    /// <summary>The outcome of one sign-in form: signed in, a second step with its CSRF value, or neither (refused).</summary>
    private readonly record struct Step(bool SignedIn, string? Csrf);

    /// <summary>Posts a sign-in form and follows the redirects inside the sign-in hosts until the outcome is known.</summary>
    private async Task<Step> SubmitAsync(Uri address, List<KeyValuePair<string, string>> fields, CancellationToken cancellationToken)
    {
        HttpResponseMessage response = await SendAsync(
            new HttpRequestMessage(HttpMethod.Post, address) { Content = Form(fields) }, "sign-in", cancellationToken).ConfigureAwait(false);
        try
        {
            for (int hop = 0; ; hop++)
            {
                if (_jar.Has(Endpoints.Auth, PortalCookie))
                {
                    return new Step(true, null);
                }

                int status = (int)response.StatusCode;
                if (IsRedirect(response, out Uri? target))
                {
                    if (hop >= MaxRedirects || !IsSignInHost(target))
                    {
                        return new Step(false, null);
                    }

                    HttpResponseMessage next = await SendAsync(new HttpRequestMessage(HttpMethod.Get, target), "sign-in", cancellationToken).ConfigureAwait(false);
                    response.Dispose();
                    response = next;
                    continue;
                }

                if (status >= 500)
                {
                    throw StorageException.FromHttpStatus(status, "Mail.ru sign-in", MailRuErrors.RetryAfter(response, Context.Clock));
                }

                if (status is >= 200 and < 300)
                {
                    string page = await ReadTextAsync(response, PageLimit, cancellationToken).ConfigureAwait(false);
                    if (FindCsrf(page) is { } csrf)
                    {
                        return new Step(false, csrf);
                    }
                }

                return new Step(false, null);
            }
        }
        finally
        {
            response.Dispose();
        }
    }

    /// <summary>The <c>csrf</c> value of a second-step page; <c>null</c> when the page has none.</summary>
    internal static string? FindCsrf(string page)
    {
        Match match = JsonCsrf().Match(page);
        if (!match.Success)
        {
            match = FieldCsrf().Match(page);
        }

        return match.Success ? match.Groups["value"].Value : null;
    }

    [GeneratedRegex("\"csrf\"\\s*:\\s*\"(?<value>[A-Za-z0-9_\\-.:]{8,256})\"", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex JsonCsrf();

    [GeneratedRegex("name=[\"']csrf[\"'][^>]*?value=[\"'](?<value>[A-Za-z0-9_\\-.:]{8,256})[\"']", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex FieldCsrf();

    private static bool IsRedirect(HttpResponseMessage response, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? target)
    {
        target = null;
        if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location is not { } location)
        {
            return false;
        }

        Uri? from = response.RequestMessage?.RequestUri;
        if (location.IsAbsoluteUri)
        {
            target = location;
        }
        else if (from is not null)
        {
            target = new Uri(from, location);
        }

        return target is not null && (target.Scheme == Uri.UriSchemeHttps || target.Scheme == Uri.UriSchemeHttp);
    }

    /// <summary>Whether a redirect stays with the sign-in: the sign-in host, the cloud host, or another host of the same site.</summary>
    private bool IsSignInHost(Uri target)
    {
        string host = target.IdnHost;
        if (string.Equals(host, Endpoints.Auth.IdnHost, StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, Endpoints.Cloud.IdnHost, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string? site = Site(Endpoints.Auth.IdnHost);
        return site is not null && host.EndsWith("." + site, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The last two labels of a host name; <c>null</c> for addresses.</summary>
    private static string? Site(string host)
    {
        if (IPAddress.TryParse(host, out _))
        {
            return null;
        }

        string[] labels = host.Split('.');
        return labels.Length < 2 ? null : labels[^2] + "." + labels[^1];
    }

    private MailRuStoredSession? ReadStoredSession()
    {
        string? text = Context.GetSecret(ProviderSecretKeys.Session);
        if (text is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(text, MailRuJson.Default.MailRuStoredSession);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void Save()
    {
        Context.Secrets.Set(ProviderSecretKeys.Cookies, _jar.Serialize());
        Context.Secrets.Set(
            ProviderSecretKeys.Session,
            JsonSerializer.Serialize(new MailRuStoredSession { Kind = Kind, Account = Account, Csrf = Volatile.Read(ref _csrf) }, MailRuJson.Default.MailRuStoredSession));
    }

    private void Forget()
    {
        _jar.Clear();
        Volatile.Write(ref _csrf, null);
        Context.Secrets.Set(ProviderSecretKeys.Cookies, null);
        Context.Secrets.Set(ProviderSecretKeys.Session, null);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, string operation, CancellationToken cancellationToken)
    {
        try
        {
            return await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            throw MailRuErrors.MapTransport(exception, "Mail.ru " + operation);
        }
        finally
        {
            request.Content?.Dispose();
        }
    }
}
