using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.Filen.Api;
using Drivio.Providers.Filen.Crypto;
using Keys = Drivio.Core.Providers.ProviderStringKeys;

namespace Drivio.Providers.Filen;

/// <summary>A signed-in Filen account: its API key, its keys, its root folder. Immutable; confidential.</summary>
internal sealed class FilenSession
{
    /// <summary>Creates the session.</summary>
    public FilenSession(string email, string apiKey, FilenKeyring keyring, string baseFolder, long userId)
    {
        Email = email;
        ApiKey = apiKey;
        Keyring = keyring;
        BaseFolder = baseFolder;
        UserId = userId;
    }

    /// <summary>The e-mail address the session was signed in with.</summary>
    public string Email { get; }

    /// <summary>The API key. Confidential.</summary>
    public string ApiKey { get; }

    /// <summary>The account's keys.</summary>
    public FilenKeyring Keyring { get; }

    /// <summary>The uuid of the account's root folder.</summary>
    public string BaseFolder { get; }

    /// <summary>The service's identifier of the account.</summary>
    public long UserId { get; }

    /// <summary>The persisted form.</summary>
    public FilenSessionData ToData() => new()
    {
        Email = Email,
        AuthVersion = Keyring.AuthVersion,
        ApiKey = ApiKey,
        CurrentKey = Keyring.Current.Text,
        Keys = [.. Keyring.Keys.Skip(1).Select(key => key.Text)],
        PrivateKey = Keyring.PrivateKey,
        BaseFolder = BaseFolder,
        UserId = UserId,
    };

    /// <summary>Rebuilds a session from its persisted form; <c>null</c> when the form is incomplete or damaged.</summary>
    public static FilenSession? FromData(FilenSessionData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.FormatVersion != 1 || data.AuthVersion is < 1 or > 3 || string.IsNullOrEmpty(data.Email) || string.IsNullOrEmpty(data.ApiKey)
            || string.IsNullOrEmpty(data.CurrentKey) || string.IsNullOrEmpty(data.BaseFolder)
            || (data.AuthVersion >= 3 && string.IsNullOrEmpty(data.PrivateKey)))
        {
            return null;
        }

        try
        {
            var keyring = new FilenKeyring(data.AuthVersion, data.CurrentKey, data.Keys ?? [], data.PrivateKey);
            return new FilenSession(data.Email, data.ApiKey, keyring, data.BaseFolder, data.UserId);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>Hides every secret.</summary>
    public override string ToString() => $"FilenSession {{ AuthVersion = {Keyring.AuthVersion} }}";
}

/// <summary>
/// The sign-in of the Filen API v3 and the stored session.
/// </summary>
/// <remarks>
/// <para>
/// The flow of the service's SDK: <c>/v3/auth/info</c> names the account's authentication version and salt; the
/// password is derived locally (<see cref="FilenCrypto.Derive"/>) and only the derived login password is sent to
/// <c>/v3/login</c>, with the two-factor code "XXXXXX" first. When the service answers <c>enter_2fa</c> the user is
/// asked for the code through the prompt channel and the login is repeated with it (a wrong code is asked for
/// again, at most <see cref="MaxCodePrompts"/> times). The API key of the answer then fetches the keys: for
/// versions 1 and 2 the list of master keys (<c>/v3/user/masterKeys</c>, which takes the current master key
/// encrypted with itself and answers every master key, encrypted), for version 3 the data encryption key
/// (<c>/v3/user/dek</c>, encrypted with the derived key-encryption key; created when the account has none). The
/// account's RSA key pair (<c>/v3/user/keyPair/info</c>; created when missing) gives the key of the version 3
/// name hashes. Finally the root folder and the account are read.
/// </para>
/// <para>
/// The result is stored in the drive's secrets under <see cref="ProviderSecretKeys.Session"/> so that later
/// connections neither derive the password again nor ask for a second factor; a stored session the service
/// refuses is discarded and the sign-in runs again.
/// </para>
/// </remarks>
internal static class FilenSignIn
{
    /// <summary>The placeholder code of accounts without a second factor.</summary>
    public const string NoCode = "XXXXXX";

    /// <summary>How often a two-factor code is asked for before the sign-in gives up.</summary>
    public const int MaxCodePrompts = 3;

    /// <summary>The key of the code input of the prompt.</summary>
    public const string CodeFieldKey = "code";

    /// <summary>Reads the stored session of a drive; <c>null</c> when none is stored or it cannot be read.</summary>
    /// <param name="secrets">The drive's secrets.</param>
    public static FilenSession? Load(ISecretAccessor secrets)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        string? text = secrets.Get(ProviderSecretKeys.Session);
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        try
        {
            FilenSessionData? data = JsonSerializer.Deserialize(text, FilenJsonContext.Default.FilenSessionData);
            return data is null ? null : FilenSession.FromData(data);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Stores a session with the drive.</summary>
    public static void Save(ISecretAccessor secrets, FilenSession session)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(session);
        secrets.Set(ProviderSecretKeys.Session, JsonSerializer.Serialize(session.ToData(), FilenJsonContext.Default.FilenSessionData));
    }

    /// <summary>Removes the stored session.</summary>
    public static void Clear(ISecretAccessor secrets)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        secrets.Set(ProviderSecretKeys.Session, null);
    }

    /// <summary>Signs in with e-mail address and password, asking for a second factor when the account has one.</summary>
    /// <param name="api">The API client; its <see cref="FilenApi.ApiKey"/> is set on success.</param>
    /// <param name="email">The account's e-mail address.</param>
    /// <param name="password">The typed password.</param>
    /// <param name="prompt">The prompt channel; <c>null</c> when nobody can be asked.</param>
    /// <param name="logger">The provider's logger.</param>
    /// <param name="cancellationToken">Cancels the sign-in.</param>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.AuthenticationRequired"/> (wrong password or code), <see cref="StorageErrorKind.AuthenticationCanceled"/>,
    /// <see cref="StorageErrorKind.InteractionRequired"/> (a code is needed but no prompt is available),
    /// <see cref="StorageErrorKind.NotSupported"/> (an unknown authentication version), or a connection-level kind.
    /// </exception>
    public static async Task<FilenSession> SignInAsync(
        FilenApi api,
        string email,
        string password,
        IUserPrompt? prompt,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentException.ThrowIfNullOrEmpty(email);
        ArgumentNullException.ThrowIfNull(password);

        AuthInfoResponse info = await api.PostAsync(
            "/v3/auth/info",
            new AuthInfoRequest(email),
            FilenJsonContext.Default.AuthInfoRequest,
            FilenJsonContext.Default.AuthInfoResponse,
            cancellationToken,
            anonymous: true).ConfigureAwait(false);
        int authVersion = info.AuthVersion;
        if (authVersion is < 1 or > 3)
        {
            throw new StorageException(StorageErrorKind.NotSupported, $"The Filen account uses authentication version {authVersion}, which this client does not know.")
            {
                ProviderCode = "auth_version",
            };
        }

        FilenDerivedCredentials derived;
        try
        {
            // Argon2id with 64 MiB is deliberately expensive: keep it off the caller's thread.
            derived = await Task.Run(() => FilenCrypto.Derive(authVersion, password, info.Salt), cancellationToken).ConfigureAwait(false);
        }
        catch (FormatException exception)
        {
            throw new StorageException(StorageErrorKind.Unknown, "The Filen account's salt has an unexpected form.", exception) { ProviderCode = "salt" };
        }

        string apiKey = await LoginAsync(api, email, derived.LoginPassword, authVersion, prompt, logger, cancellationToken).ConfigureAwait(false);
        api.ApiKey = apiKey;

        FilenKeyring keyring = await LoadKeysAsync(api, authVersion, derived.MasterKey, logger, cancellationToken).ConfigureAwait(false);
        UuidResponse root = await api.GetAsync("/v3/user/baseFolder", FilenJsonContext.Default.UuidResponse, cancellationToken).ConfigureAwait(false);
        UserInfoResponse user = await api.GetAsync("/v3/user/info", FilenJsonContext.Default.UserInfoResponse, cancellationToken).ConfigureAwait(false);
        string baseFolder = root.Uuid ?? user.BaseFolderUuid
            ?? throw new StorageException(StorageErrorKind.Unknown, "The Filen account names no root folder.") { ProviderCode = "no_base_folder" };

        FilenLog.SignedIn(logger, authVersion);
        return new FilenSession(email, apiKey, keyring, baseFolder, user.Id);
    }

    private static async Task<string> LoginAsync(
        FilenApi api,
        string email,
        string loginPassword,
        int authVersion,
        IUserPrompt? prompt,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        string code = NoCode;
        int prompts = 0;
        while (true)
        {
            try
            {
                LoginResponse login = await api.PostAsync(
                    "/v3/login",
                    new LoginRequest(email, loginPassword, code, authVersion),
                    FilenJsonContext.Default.LoginRequest,
                    FilenJsonContext.Default.LoginResponse,
                    cancellationToken,
                    anonymous: true).ConfigureAwait(false);
                return string.IsNullOrEmpty(login.ApiKey)
                    ? throw new StorageException(StorageErrorKind.Unknown, "The Filen sign-in answered no API key.") { ProviderCode = "no_api_key" }
                    : login.ApiKey;
            }
            catch (StorageException exception) when (FilenErrors.IsTwoFactorPrompt(exception))
            {
                if (prompt is null)
                {
                    throw StorageException.InteractionRequired("a two-factor code for the Filen account");
                }

                if (prompts >= MaxCodePrompts)
                {
                    throw new StorageException(StorageErrorKind.AuthenticationRequired, "Filen refused the two-factor code.", exception)
                    {
                        ProviderCode = exception.ProviderCode,
                    };
                }

                prompts++;
                FilenLog.TwoFactorRequested(logger, prompts);
                code = await AskForCodeAsync(prompt, email, prompts, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task<string> AskForCodeAsync(IUserPrompt prompt, string email, int attempt, CancellationToken cancellationToken)
    {
        var request = new UserPromptRequest
        {
            Kind = UserPromptKind.OneTimeCode,
            TitleKey = Keys.Prompts.OneTimeCodeTitle,
            MessageKey = Keys.Prompts.OneTimeCodeMessage,
            Subject = email,
            Attempt = attempt,
            AllowRemember = false,
            Fields =
            [
                new UserPromptField
                {
                    Key = CodeFieldKey,
                    Kind = ProviderFieldKind.OneTimeCode,
                    LabelKey = Keys.Prompts.FieldCode,
                    IsSecret = false,
                    Required = true,
                },
            ],
        };

        UserPromptResponse? answer = await prompt.PromptAsync(request, cancellationToken).ConfigureAwait(false);
        string code = new((answer?.Get(CodeFieldKey) ?? string.Empty).Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray());
        return answer is null || code.Length == 0 ? throw StorageException.AuthenticationCanceled() : code;
    }

    private static async Task<FilenKeyring> LoadKeysAsync(FilenApi api, int authVersion, string masterKey, ILogger logger, CancellationToken cancellationToken)
    {
        string currentKey;
        var otherKeys = new List<string>();
        if (authVersion >= 3)
        {
            var keyEncryptionKey = new FilenMetadataKey(masterKey);
            DekResponse stored = await api.GetAsync("/v3/user/dek", FilenJsonContext.Default.DekResponse, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrEmpty(stored.Dek))
            {
                currentKey = FilenCrypto.RandomHex(32);
                await api.PostAsync(
                    "/v3/user/dek",
                    new SetDekRequest(FilenCrypto.EncryptMetadata(currentKey, keyEncryptionKey, 2)),
                    FilenJsonContext.Default.SetDekRequest,
                    cancellationToken).ConfigureAwait(false);
                FilenLog.DataKeyCreated(logger);
            }
            else if (!FilenCrypto.TryDecryptMetadata(stored.Dek, keyEncryptionKey, out string? dek) || !FilenCrypto.IsHexKey(dek))
            {
                throw new StorageException(StorageErrorKind.Unknown, "The Filen account's data encryption key cannot be opened with the derived key.") { ProviderCode = "dek" };
            }
            else
            {
                currentKey = dek;
            }
        }
        else
        {
            var derivedKey = new FilenMetadataKey(masterKey);
            MasterKeysResponse answer = await api.PostAsync(
                "/v3/user/masterKeys",
                new MasterKeysRequest(FilenCrypto.EncryptMetadata(masterKey, derivedKey, 2)),
                FilenJsonContext.Default.MasterKeysRequest,
                FilenJsonContext.Default.MasterKeysResponse,
                cancellationToken).ConfigureAwait(false);
            currentKey = masterKey;
            if (FilenCrypto.TryDecryptMetadata(answer.Keys, derivedKey, out string? list))
            {
                // The service keeps the keys oldest first; older metadata is tried newest first.
                string[] keys = list.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                for (int i = keys.Length - 1; i >= 0; i--)
                {
                    otherKeys.Add(keys[i]);
                }
            }
        }

        string? privateKey = await LoadPrivateKeyAsync(api, authVersion, new FilenKeyring(authVersion, currentKey, otherKeys, null), logger, cancellationToken).ConfigureAwait(false);
        return new FilenKeyring(authVersion, currentKey, otherKeys, privateKey);
    }

    private static async Task<string?> LoadPrivateKeyAsync(FilenApi api, int authVersion, FilenKeyring keys, ILogger logger, CancellationToken cancellationToken)
    {
        KeyPairResponse pair = await api.GetAsync("/v3/user/keyPair/info", FilenJsonContext.Default.KeyPairResponse, cancellationToken).ConfigureAwait(false);
        if (pair.PublicKey is { Length: > 16 } && pair.PrivateKey is { Length: > 16 })
        {
            if (keys.TryDecrypt(pair.PrivateKey, out string? privateKey) && privateKey.Length > 16 && IsBase64(privateKey))
            {
                return privateKey;
            }

            if (authVersion >= 3)
            {
                throw new StorageException(StorageErrorKind.Unknown, "The Filen account's private key cannot be opened with its keys.") { ProviderCode = "private_key" };
            }

            // Older accounts may have no private key yet; incoming shared items require one.
            return null;
        }

        (string publicKey, string created) = await Task.Run(FilenCrypto.GenerateKeyPair, cancellationToken).ConfigureAwait(false);
        await api.PostAsync(
            "/v3/user/keyPair/set",
            new SetKeyPairRequest(publicKey, keys.Encrypt(created)),
            FilenJsonContext.Default.SetKeyPairRequest,
            cancellationToken).ConfigureAwait(false);
        FilenLog.KeyPairCreated(logger);
        return created;
    }

    private static bool IsBase64(string text)
    {
        byte[] buffer = new byte[(text.Length * 3 / 4) + 3];
        return Convert.TryFromBase64String(text, buffer, out _);
    }
}
