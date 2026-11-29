using System.Text;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.MailRuCloud.Api;

namespace Drivio.Providers.MailRuCloud.Auth;

/// <summary>
/// The signed-in state of one connection to Mail.ru Cloud and the way requests are authorised with it. Two
/// kinds exist: a web session (<see cref="MailRuWebSession"/>: the cookies of the web sign-in and a CSRF token,
/// used with the web API v2) and a token session (<see cref="MailRuTokenSession"/>: tokens of the service's
/// token endpoint, used when the user supplied an application registration).
/// </summary>
/// <remarks>
/// <para>
/// Credentials come from the drive: the e-mail address from the form (<see cref="FieldKeys.UserName"/>), the
/// password from the secrets (<see cref="FieldKeys.Password"/>). A second step (a code from an authenticator
/// app or a text message) is asked through the prompt channel; one-time codes are never stored. What the sign-in
/// yields (cookies, tokens) is stored in the drive's secrets so that later connections resume it without the
/// password and without a new code.
/// </para>
/// <para>
/// Thread-safe. Recovery after a rejected request is single-flight: concurrent requests that were refused with
/// the same credentials wait for one renewal (<see cref="Generation"/>) and are then repeated once by the caller.
/// </para>
/// </remarks>
internal abstract class MailRuSession
{
    /// <summary>The key of the code field of the second-step prompt.</summary>
    public const string CodeField = "code";

    /// <summary>How often a rejected second-step code is asked again before the sign-in gives up.</summary>
    public const int MaxCodeAttempts = 3;

    /// <summary>How long a renewal that failed for a reason that may pass is not tried again.</summary>
    internal static readonly TimeSpan RenewalBackoff = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _generation;
    private StorageException? _renewalFailure;
    private int _failedGeneration = -1;
    private DateTimeOffset _failedAt;

    protected MailRuSession(ProviderContext context, HttpClient http, MailRuEndpoints endpoints, ILogger logger)
    {
        Context = context;
        Http = http;
        Endpoints = endpoints;
        Logger = logger;
    }

    /// <summary><c>web</c> or <c>token</c>.</summary>
    public abstract string Kind { get; }

    /// <summary>The path of the API below the cloud host: <c>api/v2/</c> or <c>api/m1/</c>.</summary>
    public abstract string ApiPrefix { get; }

    /// <summary>The signed-in account (its e-mail address); empty before a sign-in.</summary>
    public string Account { get; protected set; } = string.Empty;

    /// <summary>Counts the renewals of the credentials; a request refused under an older generation is simply repeated.</summary>
    public int Generation => Volatile.Read(ref _generation);

    /// <summary>The drive's context.</summary>
    protected ProviderContext Context { get; }

    /// <summary>The pipeline every request of the connection goes through (cookies attached, no redirects followed).</summary>
    protected HttpClient Http { get; }

    /// <summary>The service addresses.</summary>
    protected MailRuEndpoints Endpoints { get; }

    /// <summary>The provider's logger.</summary>
    protected ILogger Logger { get; }

    /// <summary>
    /// Adds what authorises an API request: query parameters (both methods) and form fields (POST only).
    /// </summary>
    /// <param name="post">Whether the request is a form POST.</param>
    /// <param name="query">The query parameters to extend.</param>
    /// <param name="form">The form fields to extend (POST only).</param>
    public abstract void AddApiAuthorization(bool post, List<KeyValuePair<string, string>> query, List<KeyValuePair<string, string>> form);

    /// <summary>The address of a request to a content server, with what authorises it.</summary>
    public abstract Uri AuthorizeContent(Uri address);

    /// <summary>
    /// Makes the session usable: resumes the stored session when there is one (and it is still accepted), else
    /// signs in with the drive's credentials, asking for a second-step code through <paramref name="prompt"/>.
    /// </summary>
    /// <param name="prompt">The prompt channel; <c>null</c> when nobody can answer (a second step then fails as <see cref="StorageErrorKind.InteractionRequired"/>).</param>
    /// <param name="fresh">Ignore a stored session and sign in anew.</param>
    /// <param name="cancellationToken">Cancels the sign-in.</param>
    public async Task EstablishAsync(IUserPrompt? prompt, bool fresh, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (fresh || !await TryResumeAsync(cancellationToken).ConfigureAwait(false))
            {
                await SignInAsync(prompt, cancellationToken).ConfigureAwait(false);
            }

            _renewalFailure = null;
            Interlocked.Increment(ref _generation);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Renews the credentials after a request was refused under <paramref name="seenGeneration"/>: first the
    /// cheap way (a new CSRF token, a refreshed access token), then by signing in again with the stored
    /// password. Does nothing when another request renewed them in the meantime.
    /// </summary>
    /// <param name="seenGeneration">The <see cref="Generation"/> the refused request was sent with.</param>
    /// <param name="error">What the service answered.</param>
    /// <param name="prompt">The prompt channel for a second step; <c>null</c> when nobody can answer.</param>
    /// <param name="cancellationToken">Cancels the renewal.</param>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.AuthenticationRequired"/> when the stored credentials are refused, <see cref="StorageErrorKind.InteractionRequired"/> when a second step is needed and nobody can answer, or a connection-level kind.</exception>
    public async Task RecoverAsync(int seenGeneration, MailRuError error, IUserPrompt? prompt, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Generation != seenGeneration)
            {
                return;
            }

            // A renewal that just failed is not repeated for every waiting request: a refused password or a
            // missing answer stays refused until the drive connects again, and anything else for a short while.
            // This keeps a wrong stored password from being sent to the sign-in again and again.
            if (_renewalFailure is { } failed
                && _failedGeneration == seenGeneration
                && (failed.Kind.RequiresUserAction() || Context.Clock.GetUtcNow() - _failedAt < RenewalBackoff))
            {
                throw Repeat(failed);
            }

            MailRuLog.SessionRejected(Logger, Kind, error.ProviderCode);
            try
            {
                if (!await TryRenewAsync(error, cancellationToken).ConfigureAwait(false))
                {
                    await SignInAsync(prompt, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (StorageException exception)
            {
                _renewalFailure = exception;
                _failedGeneration = seenGeneration;
                _failedAt = Context.Clock.GetUtcNow();
                throw;
            }

            _renewalFailure = null;
            Interlocked.Increment(ref _generation);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Keeps the session usable (<see cref="IStorageProvider.RefreshSessionAsync"/>).</summary>
    public async Task RefreshAsync(bool force, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (await RefreshCoreAsync(force, cancellationToken).ConfigureAwait(false))
            {
                Interlocked.Increment(ref _generation);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Resumes the stored session; <c>false</c> when there is none or it is no longer accepted.</summary>
    protected abstract Task<bool> TryResumeAsync(CancellationToken cancellationToken);

    /// <summary>Signs in with the drive's credentials and stores what the sign-in yields.</summary>
    protected abstract Task SignInAsync(IUserPrompt? prompt, CancellationToken cancellationToken);

    /// <summary>Renews the credentials without the password; <c>false</c> when only a new sign-in helps.</summary>
    protected abstract Task<bool> TryRenewAsync(MailRuError error, CancellationToken cancellationToken);

    /// <summary>The work of <see cref="RefreshAsync"/>; <c>true</c> when the credentials changed.</summary>
    protected abstract Task<bool> RefreshCoreAsync(bool force, CancellationToken cancellationToken);

    /// <summary>
    /// The account and password to sign in with. The account is the form's e-mail address (a bare name gets
    /// <c>@mail.ru</c>, as on the service's own sign-in page); the password comes from the secrets, or - when
    /// none is stored and a prompt channel exists - from a credentials prompt whose answer is stored only when
    /// the user asks for it.
    /// </summary>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.InvalidConfiguration"/> without an e-mail address,
    /// <see cref="StorageErrorKind.AuthenticationRequired"/> without a password and without a prompt channel,
    /// <see cref="StorageErrorKind.AuthenticationCanceled"/> when the prompt was cancelled.
    /// </exception>
    protected async Task<(string Login, string Password)> GetCredentialsAsync(IUserPrompt? prompt, CancellationToken cancellationToken)
    {
        string login = NormalizeLogin(Context.GetRequired(FieldKeys.UserName));
        string? password = Context.GetSecret(FieldKeys.Password);
        if (password is not null)
        {
            return (login, password);
        }

        if (prompt is null)
        {
            throw new StorageException(StorageErrorKind.AuthenticationRequired, "No password is stored for the Mail.ru Cloud account.")
            {
                SettingKey = FieldKeys.Password,
            };
        }

        UserPromptResponse answer = await prompt.PromptAsync(
            new UserPromptRequest
            {
                Kind = UserPromptKind.Credentials,
                Subject = login,
                AllowRemember = true,
                Fields =
                [
                    new UserPromptField { Key = FieldKeys.UserName, LabelKey = ProviderStringKeys.Prompts.FieldUserName, InitialValue = login },
                    new UserPromptField { Key = FieldKeys.Password, LabelKey = ProviderStringKeys.Prompts.FieldPassword, Kind = ProviderFieldKind.Password, IsSecret = true },
                ],
            },
            cancellationToken).ConfigureAwait(false) ?? throw StorageException.AuthenticationCanceled();

        string typed = answer.Get(FieldKeys.Password) ?? throw StorageException.AuthenticationCanceled();
        string account = answer.Get(FieldKeys.UserName) is { } other ? NormalizeLogin(other) : login;
        if (answer.Remember)
        {
            Context.Secrets.Set(FieldKeys.Password, typed);
        }

        return (account, typed);
    }

    /// <summary>
    /// Asks for the code of the second step.
    /// </summary>
    /// <param name="prompt">The prompt channel; <c>null</c> fails as <see cref="StorageErrorKind.InteractionRequired"/>.</param>
    /// <param name="account">The account, shown in the prompt.</param>
    /// <param name="attempt">One-based attempt; above 1 the prompt says that the previous code was refused.</param>
    /// <param name="serverMessage">A hint the service sent with the request for a code (its length), shown as is; <c>null</c> for none.</param>
    /// <param name="cancellationToken">Closes the prompt.</param>
    /// <returns>The code, without surrounding white space.</returns>
    protected static async Task<string> AskCodeAsync(IUserPrompt? prompt, string account, int attempt, string? serverMessage, CancellationToken cancellationToken)
    {
        if (prompt is null)
        {
            throw StorageException.InteractionRequired("the second-step code of the Mail.ru account");
        }

        UserPromptResponse answer = await prompt.PromptAsync(
            new UserPromptRequest
            {
                Kind = UserPromptKind.OneTimeCode,
                Subject = account,
                Attempt = attempt,
                ServerMessage = serverMessage,
                MessageKey = attempt > 1 ? ProviderStringKeys.Prompts.Rejected : null,
                Fields =
                [
                    new UserPromptField { Key = CodeField, Kind = ProviderFieldKind.OneTimeCode, LabelKey = ProviderStringKeys.Prompts.FieldCode },
                ],
            },
            cancellationToken).ConfigureAwait(false) ?? throw StorageException.AuthenticationCanceled();

        string? code = answer.Get(CodeField)?.Trim();
        return string.IsNullOrEmpty(code) ? throw StorageException.AuthenticationCanceled() : code;
    }

    /// <summary>The account name as the service expects it: a full e-mail address.</summary>
    internal static string NormalizeLogin(string login)
    {
        string trimmed = login.Trim();
        return trimmed.Contains('@', StringComparison.Ordinal) ? trimmed : trimmed + "@mail.ru";
    }

    /// <summary>A form body (UTF-8, <c>application/x-www-form-urlencoded</c>).</summary>
    protected static FormUrlEncodedContent Form(IEnumerable<KeyValuePair<string, string>> fields) => new(fields);

    /// <summary>A fresh copy of a remembered failure, for another caller.</summary>
    private static StorageException Repeat(StorageException failure) => new(failure.Kind, failure.Message, failure)
    {
        IsTransient = failure.IsTransient,
        RetryAfter = failure.RetryAfter,
        ProviderCode = failure.ProviderCode,
        ProviderMessage = failure.ProviderMessage,
        SettingKey = failure.SettingKey,
    };

    /// <summary>Reads at most <paramref name="limit"/> bytes of an answer as text.</summary>
    protected static async Task<string> ReadTextAsync(HttpResponseMessage response, int limit, CancellationToken cancellationToken)
    {
        Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (body.ConfigureAwait(false))
        {
            byte[] buffer = new byte[limit];
            int total = 0;
            int read;
            while (total < limit && (read = await body.ReadAsync(buffer.AsMemory(total, limit - total), cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += read;
            }

            return Encoding.UTF8.GetString(buffer, 0, total);
        }
    }
}
