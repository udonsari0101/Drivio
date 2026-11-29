using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.Mega.Api;
using Drivio.Providers.Mega.Crypto;

namespace Drivio.Providers.Mega.Session;

/// <summary>How a connection got its session.</summary>
internal enum MegaSignInKind
{
    /// <summary>The session stored with the drive was accepted again.</summary>
    Resumed,

    /// <summary>A new sign-in with e-mail address and password (and a two-factor code where the account asks for one).</summary>
    SignedIn,
}

/// <summary>
/// The sign-in of the service: resuming the stored session, or e-mail address and password through the
/// pre-login (<c>us0</c>, which names the account version and, for version 2, its salt) and the login
/// (<c>us</c> with the user hash and, when the account asks for it, the two-factor code in <c>mfa</c>).
/// </summary>
/// <remarks>
/// <para>
/// The password key of a version-1 account is the iterated AES construction, its user hash the folded
/// e-mail address; a version-2 account derives both from PBKDF2-HMAC-SHA512. The answer carries the master
/// key encrypted with the password key, and the session either RSA-encrypted (<c>csid</c>, decrypted with the
/// account's private key, which comes encrypted with the master key) or as a temporary session (<c>tsid</c>)
/// that proves itself against the master key.
/// </para>
/// <para>
/// What is stored: the session (id, master key, account) under <see cref="ProviderSecretKeys.Session"/>. The
/// password is read from the drive's secrets and written there only when the user typed it into the
/// credentials prompt and asked to remember it. A two-factor code is never stored.
/// </para>
/// </remarks>
internal static class MegaSignIn
{
    /// <summary>The key of the code field of the two-factor prompt.</summary>
    public const string CodeField = "code";

    /// <summary>Signs in: the stored session first (when allowed), otherwise with the password.</summary>
    /// <param name="api">The command interface; its session is set on success.</param>
    /// <param name="context">The drive's settings and secrets.</param>
    /// <param name="prompt">The prompt channel for credentials and the two-factor code; <c>null</c> when nobody can answer.</param>
    /// <param name="useStoredSession">Whether a stored session may be resumed.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="cancellationToken">Cancels the sign-in.</param>
    public static async Task<(MegaSession Session, MegaSignInKind Kind)> SignInAsync(
        MegaApi api,
        ProviderContext context,
        IUserPrompt? prompt,
        bool useStoredSession,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        string? configured = NormalizeEmail(context.GetString(FieldKeys.UserName));
        if (useStoredSession && MegaSession.TryParseStored(context.GetSecret(ProviderSecretKeys.Session), out MegaSession.StoredSession? stored))
        {
            if (configured is null || string.Equals(configured, stored.Email, StringComparison.Ordinal))
            {
                MegaSession? resumed = await TryResumeAsync(api, context, stored, logger, cancellationToken).ConfigureAwait(false);
                if (resumed is not null)
                {
                    return (resumed, MegaSignInKind.Resumed);
                }
            }
            else
            {
                // The drive now names another account: the session of the old one is of no use.
                MegaLog.SessionRejected(logger, "another account");
                context.Secrets.Set(ProviderSecretKeys.Session, null);
            }
        }

        MegaSession session = await SignInWithPasswordAsync(api, context, prompt, configured, logger, cancellationToken).ConfigureAwait(false);
        return (session, MegaSignInKind.SignedIn);
    }

    /// <summary>The e-mail address as the service compares it: trimmed and lower case; <c>null</c> when empty.</summary>
    public static string? NormalizeEmail(string? email) =>
        string.IsNullOrWhiteSpace(email) ? null : email.Trim().ToLowerInvariant();

    private static async Task<MegaSession?> TryResumeAsync(
        MegaApi api,
        ProviderContext context,
        MegaSession.StoredSession stored,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        api.SessionId = stored.SessionId;
        try
        {
            (string user, string email, string? privateKey) = await ReadUserAsync(api, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(user, stored.UserHandle, StringComparison.Ordinal))
            {
                throw new StorageException(StorageErrorKind.AuthenticationRequired, "MEGA ug: the session belongs to another account.") { ProviderCode = "ESID" };
            }

            MegaRsaKey? rsa = privateKey is null ? null : MegaRsaKey.TryDecrypt(privateKey, stored.MasterKey);
            if (privateKey is not null && rsa is null)
            {
                throw new StorageException(StorageErrorKind.AuthenticationRequired, "MEGA ug: the stored master key does not open the account's private key.") { ProviderCode = "EKEY" };
            }

            return new MegaSession
            {
                SessionId = stored.SessionId,
                MasterKey = stored.MasterKey,
                UserHandle = user,
                Email = NormalizeEmail(email) ?? stored.Email,
                Rsa = rsa,
            };
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.AuthenticationRequired)
        {
            MegaLog.SessionRejected(logger, exception.ProviderCode ?? "rejected");
            api.SessionId = null;
            context.Secrets.Set(ProviderSecretKeys.Session, null);
            return null;
        }
        catch
        {
            api.SessionId = null;
            throw;
        }
    }

    private static async Task<MegaSession> SignInWithPasswordAsync(
        MegaApi api,
        ProviderContext context,
        IUserPrompt? prompt,
        string? configured,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        api.SessionId = null;
        string? password = context.GetSecret(FieldKeys.Password);
        string? email = configured;
        bool prompted = false;
        bool remember = false;
        int credentialAttempt = 0;
        if (password is null || email is null)
        {
            (email, password, remember) = await AskCredentialsAsync(prompt, email, ++credentialAttempt, cancellationToken).ConfigureAwait(false);
            prompted = true;
        }

        while (true)
        {
            try
            {
                MegaSession session = await LoginAsync(api, email, password, prompt, logger, cancellationToken).ConfigureAwait(false);
                context.Secrets.Set(ProviderSecretKeys.Session, session.ToStored());
                if (prompted)
                {
                    MegaLog.CredentialsPrompted(logger, remember);
                    if (remember)
                    {
                        context.Secrets.Set(FieldKeys.Password, password);
                        context.Remember(FieldKeys.UserName, email);
                    }
                }

                return session;
            }
            catch (StorageException exception) when (exception.Kind == StorageErrorKind.AuthenticationRequired
                && exception.ProviderCode == "ENOENT" && prompted && prompt is not null && credentialAttempt < MegaConstants.MaxPromptAttempts)
            {
                // The typed credentials were refused: ask again, saying so.
                (email, password, remember) = await AskCredentialsAsync(prompt, email, ++credentialAttempt, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task<MegaSession> LoginAsync(
        MegaApi api,
        string email,
        string password,
        IUserPrompt? prompt,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        (int version, byte[]? salt) = await PreLoginAsync(api, email, cancellationToken).ConfigureAwait(false);
        byte[] passwordKey;
        string userHash;
        if (version == 2)
        {
            (passwordKey, userHash) = MegaCrypto.DeriveV2(password, salt!);
        }
        else
        {
            passwordKey = MegaCrypto.DeriveLegacyPasswordKey(password);
            userHash = MegaCrypto.LegacyUserHash(email, passwordKey);
        }

        try
        {
            string? code = null;
            int codeAttempt = 0;
            while (true)
            {
                var command = new JsonObject { ["a"] = "us", ["user"] = email, ["uh"] = userHash };
                if (code is not null)
                {
                    command["mfa"] = code;
                }

                LoginAnswer answer;
                try
                {
                    answer = await api.CommandAsync(command, MegaErrorContext.SignIn, LoginAnswer.Read, cancellationToken).ConfigureAwait(false);
                }
                catch (StorageException exception) when (IsCodeRequest(exception, code is not null))
                {
                    if (codeAttempt >= MegaConstants.MaxPromptAttempts)
                    {
                        throw new StorageException(StorageErrorKind.AuthenticationRequired, "MEGA us: the two-factor code was not accepted.", exception)
                        {
                            ProviderCode = exception.ProviderCode,
                        };
                    }

                    codeAttempt++;
                    MegaLog.TwoFactorRequired(logger, codeAttempt);
                    code = await AskCodeAsync(prompt, email, codeAttempt, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                MegaSession session = await OpenAnswerAsync(api, answer, passwordKey, email, cancellationToken).ConfigureAwait(false);
                MegaLog.SignedIn(logger, version, code is not null);
                return session;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordKey);
        }
    }

    /// <summary>Whether a login failure asks for a (new) two-factor code.</summary>
    private static bool IsCodeRequest(StorageException exception, bool codeSent) =>
        exception.ProviderCode == MegaErrors.Name(MegaErrors.MultiFactorRequired)
        || (codeSent && exception.ProviderCode == MegaErrors.Name(MegaErrors.Failed));

    private static async Task<(int Version, byte[]? Salt)> PreLoginAsync(MegaApi api, string email, CancellationToken cancellationToken)
    {
        var command = new JsonObject { ["a"] = "us0", ["user"] = email };
        return await api.CommandAsync(
            command,
            MegaErrorContext.SignIn,
            result =>
            {
                int version = MegaJson.GetInt32(result, "v") ?? 1;
                if (version == 2)
                {
                    if (!MegaBase64.TryDecode(MegaJson.GetString(result, "s"), out byte[]? salt) || salt.Length == 0)
                    {
                        throw MegaApi.InvalidAnswer("us0");
                    }

                    return (2, salt);
                }

                if (version != 1)
                {
                    throw new StorageException(StorageErrorKind.NotSupported, "MEGA us0: the account uses a sign-in version this provider does not know.")
                    {
                        ProviderCode = "v" + version.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    };
                }

                return (1, (byte[]?)null);
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<MegaSession> OpenAnswerAsync(MegaApi api, LoginAnswer answer, byte[] passwordKey, string email, CancellationToken cancellationToken)
    {
        byte[]? masterKey = MegaCrypto.UnwrapKey(answer.EncryptedMasterKey, passwordKey);
        if (masterKey is null || masterKey.Length != MegaCrypto.KeyLength)
        {
            throw MegaApi.InvalidAnswer("us");
        }

        string sessionId;
        MegaRsaKey? rsa = null;
        if (answer.TemporarySession is { } tsid)
        {
            if (!MegaBase64.TryDecode(tsid, out byte[]? check) || !MegaCrypto.CheckTemporarySession(check, masterKey))
            {
                throw new StorageException(StorageErrorKind.AuthenticationRequired, "MEGA us: the session does not match the account's key.") { ProviderCode = "EKEY" };
            }

            sessionId = tsid;
        }
        else
        {
            rsa = MegaRsaKey.TryDecrypt(answer.EncryptedPrivateKey, masterKey);
            if (rsa is null || !MegaBase64.TryDecode(answer.EncryptedSession, out byte[]? csid))
            {
                throw new StorageException(StorageErrorKind.AuthenticationRequired, "MEGA us: the account's private key does not open.") { ProviderCode = "EKEY" };
            }

            byte[] plain;
            try
            {
                plain = rsa.Decrypt(csid);
            }
            catch (CryptographicException exception)
            {
                throw new StorageException(StorageErrorKind.AuthenticationRequired, "MEGA us: the session could not be decrypted.", exception) { ProviderCode = "EKEY" };
            }

            if (plain.Length < MegaConstants.SessionIdLength)
            {
                throw new StorageException(StorageErrorKind.AuthenticationRequired, "MEGA us: the decrypted session is too short.") { ProviderCode = "EKEY" };
            }

            sessionId = MegaBase64.Encode(plain.AsSpan(0, MegaConstants.SessionIdLength));
        }

        api.SessionId = sessionId;
        try
        {
            (string user, string accountEmail, _) = await ReadUserAsync(api, cancellationToken).ConfigureAwait(false);
            return new MegaSession
            {
                SessionId = sessionId,
                MasterKey = masterKey,
                UserHandle = answer.UserHandle ?? user,
                Email = NormalizeEmail(accountEmail) ?? email,
                Rsa = rsa,
            };
        }
        catch
        {
            api.SessionId = null;
            throw;
        }
    }

    /// <summary>Reads the signed-in account: user handle, e-mail address and the encrypted private key.</summary>
    internal static Task<(string User, string Email, string? PrivateKey)> ReadUserAsync(MegaApi api, CancellationToken cancellationToken) =>
        api.CommandAsync(
            new JsonObject { ["a"] = "ug" },
            MegaErrorContext.SignIn,
            result =>
            {
                string user = MegaJson.GetString(result, "u") ?? throw MegaApi.InvalidAnswer("ug");
                string email = MegaJson.GetString(result, "email") ?? string.Empty;
                return (user, email, MegaJson.GetString(result, "privk"));
            },
            cancellationToken);

    private static async Task<(string Email, string Password, bool Remember)> AskCredentialsAsync(
        IUserPrompt? prompt,
        string? email,
        int attempt,
        CancellationToken cancellationToken)
    {
        if (prompt is null)
        {
            throw StorageException.InteractionRequired("the MEGA e-mail address and password");
        }

        var request = new UserPromptRequest
        {
            Kind = UserPromptKind.Credentials,
            TitleKey = ProviderStringKeys.Prompts.CredentialsTitle,
            MessageKey = attempt > 1 ? ProviderStringKeys.Prompts.Rejected : ProviderStringKeys.Prompts.CredentialsMessage,
            Subject = email ?? "MEGA",
            Attempt = attempt,
            AllowRemember = true,
            Fields =
            [
                new UserPromptField { Key = FieldKeys.UserName, Kind = ProviderFieldKind.Text, LabelKey = ProviderStringKeys.Prompts.FieldUserName, InitialValue = email },
                new UserPromptField { Key = FieldKeys.Password, Kind = ProviderFieldKind.Password, LabelKey = ProviderStringKeys.Prompts.FieldPassword, IsSecret = true },
            ],
        };

        UserPromptResponse? answer = await prompt.PromptAsync(request, cancellationToken).ConfigureAwait(false);
        if (answer is null)
        {
            throw StorageException.AuthenticationCanceled();
        }

        string? typedEmail = NormalizeEmail(answer.Get(FieldKeys.UserName)) ?? email;
        string? password = answer.Get(FieldKeys.Password);
        if (typedEmail is null || password is null)
        {
            throw StorageException.AuthenticationCanceled();
        }

        return (typedEmail, password, answer.Remember);
    }

    private static async Task<string> AskCodeAsync(IUserPrompt? prompt, string email, int attempt, CancellationToken cancellationToken)
    {
        if (prompt is null)
        {
            throw StorageException.InteractionRequired("the two-factor code of the MEGA account");
        }

        var request = new UserPromptRequest
        {
            Kind = UserPromptKind.OneTimeCode,
            TitleKey = ProviderStringKeys.Prompts.OneTimeCodeTitle,
            MessageKey = attempt > 1 ? ProviderStringKeys.Prompts.Rejected : ProviderStringKeys.Prompts.OneTimeCodeMessage,
            Subject = email,
            Attempt = attempt,
            AllowRemember = false,
            Fields = [new UserPromptField { Key = CodeField, Kind = ProviderFieldKind.OneTimeCode, LabelKey = ProviderStringKeys.Prompts.FieldCode }],
        };

        UserPromptResponse? answer = await prompt.PromptAsync(request, cancellationToken).ConfigureAwait(false);
        string? code = answer?.Get(CodeField)?.Trim();
        if (code is null)
        {
            throw StorageException.AuthenticationCanceled();
        }

        return code.Replace(" ", string.Empty, StringComparison.Ordinal);
    }

    /// <summary>The members of a login answer.</summary>
    private sealed record LoginAnswer(string? EncryptedMasterKey, string? EncryptedSession, string? TemporarySession, string? EncryptedPrivateKey, string? UserHandle)
    {
        public static LoginAnswer Read(JsonElement result)
        {
            if (result.ValueKind != JsonValueKind.Object)
            {
                throw MegaApi.InvalidAnswer("us");
            }

            var answer = new LoginAnswer(
                MegaJson.GetString(result, "k"),
                MegaJson.GetString(result, "csid"),
                MegaJson.GetString(result, "tsid"),
                MegaJson.GetString(result, "privk"),
                MegaJson.GetString(result, "u"));
            if (answer.EncryptedMasterKey is null || (answer.EncryptedSession is null && answer.TemporarySession is null))
            {
                throw MegaApi.InvalidAnswer("us");
            }

            return answer;
        }

        /// <summary>Hides the keys.</summary>
        public override string ToString() => "LoginAnswer";
    }
}
