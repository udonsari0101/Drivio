using System.Text;
using System.Text.RegularExpressions;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Drivio.Providers.Sftp.Internal;

/// <summary>Loads the drive's private key, finding its passphrase or asking the user for it.</summary>
internal static class SftpPrivateKeys
{
    private const int MaxKeyFileBytes = 256 * 1024;
    private const string PassphraseField = "passphrase";

    /// <summary>
    /// Loads the private key in any format the client library reads (OpenSSH, PEM, PKCS#8, PuTTY v2 and v3).
    /// An encrypted key is opened with the stored passphrase, else with the password (the field doubles as
    /// passphrase where no passphrase is stored), else with a passphrase the user types; a passphrase the
    /// user asks to remember is stored with the drive's secrets.
    /// </summary>
    /// <returns>The key, or <c>null</c> when the drive has none.</returns>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.InvalidConfiguration"/> (unreadable key file),
    /// <see cref="StorageErrorKind.InteractionRequired"/>, <see cref="StorageErrorKind.AuthenticationCanceled"/>,
    /// <see cref="StorageErrorKind.AuthenticationRequired"/> (no passphrase was accepted).
    /// </exception>
    public static async Task<PrivateKeyFile?> LoadAsync(
        SftpSettings settings,
        ProviderContext context,
        IUserPrompt? prompt,
        string subject,
        CancellationToken cancellationToken)
    {
        if (!settings.HasKey)
        {
            return null;
        }

        string text = settings.PrivateKey ?? await ReadKeyFileAsync(settings.KeyFilePath!, cancellationToken).ConfigureAwait(false);
        (PrivateKeyFile? plain, bool encrypted, Exception? error) = await TryLoadAsync(text, null, cancellationToken).ConfigureAwait(false);
        if (plain is not null)
        {
            return plain;
        }

        if (!encrypted)
        {
            throw new StorageException(
                StorageErrorKind.InvalidConfiguration,
                "The private key is not in a format that can be read (OpenSSH, PEM, PKCS#8 or PuTTY).",
                error)
            {
                SettingKey = FieldKeys.KeyFile,
            };
        }

        foreach (string candidate in new[] { settings.KeyPassphrase, settings.Password }.OfType<string>().Distinct(StringComparer.Ordinal))
        {
            (PrivateKeyFile? key, _, _) = await TryLoadAsync(text, candidate, cancellationToken).ConfigureAwait(false);
            if (key is not null)
            {
                return key;
            }
        }

        if (prompt is null)
        {
            throw StorageException.InteractionRequired("the passphrase of the private key");
        }

        for (int attempt = 1; attempt <= SftpDefaults.PassphraseAttempts; attempt++)
        {
            var request = new UserPromptRequest
            {
                Kind = UserPromptKind.Passphrase,
                Fields =
                [
                    new UserPromptField
                    {
                        Key = PassphraseField,
                        Kind = ProviderFieldKind.Password,
                        LabelKey = ProviderStringKeys.Prompts.FieldPassphrase,
                        IsSecret = true,
                    },
                ],
                Subject = subject,
                Attempt = attempt,
                AllowRemember = true,
            };

            UserPromptResponse? response = await AskAsync(prompt, request, settings.PromptTimeout, cancellationToken).ConfigureAwait(false)
                ?? throw StorageException.AuthenticationCanceled();
            string? passphrase = response.Get(PassphraseField);
            if (passphrase is null)
            {
                continue;
            }

            (PrivateKeyFile? key, _, _) = await TryLoadAsync(text, passphrase, cancellationToken).ConfigureAwait(false);
            if (key is not null)
            {
                if (response.Remember)
                {
                    context.Secrets.Set(FieldKeys.KeyPassphrase, passphrase);
                }

                return key;
            }
        }

        throw new StorageException(StorageErrorKind.AuthenticationRequired, "No passphrase that was tried opens the private key.")
        {
            SettingKey = FieldKeys.KeyPassphrase,
        };
    }

    /// <summary>Asks the user with the prompt time limit; a prompt that is not answered in time fails as a time-out.</summary>
    internal static async Task<UserPromptResponse?> AskAsync(IUserPrompt prompt, UserPromptRequest request, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            return await prompt.PromptAsync(request, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new StorageException(StorageErrorKind.Timeout, "The sign-in question was not answered in time.", exception);
        }
    }

    private static async Task<string> ReadKeyFileAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                throw StorageException.InvalidConfiguration(FieldKeys.KeyFile, "the private-key file does not exist");
            }

            if (info.Length > MaxKeyFileBytes)
            {
                throw StorageException.InvalidConfiguration(FieldKeys.KeyFile, "the private-key file is too large to be a key");
            }

            return await File.ReadAllTextAsync(path, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new StorageException(StorageErrorKind.InvalidConfiguration, "The private-key file cannot be read.", exception)
            {
                SettingKey = FieldKeys.KeyFile,
            };
        }
    }

    /// <summary>
    /// Tries one passphrase (or none). Parsing an encrypted key derives the key from the passphrase, which
    /// may take a noticeable amount of processor time; it runs on the thread pool.
    /// </summary>
    private static Task<(PrivateKeyFile? Key, bool Encrypted, Exception? Error)> TryLoadAsync(string text, string? passphrase, CancellationToken cancellationToken) =>
        Task.Run<(PrivateKeyFile?, bool, Exception?)>(
            () =>
            {
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text), writable: false);
                try
                {
                    return (new PrivateKeyFile(stream, passphrase), false, null);
                }
                catch (SshPassPhraseNullOrEmptyException exception)
                {
                    return (null, true, exception);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
                {
                    // A wrong (or missing) passphrase surfaces from the key parsers in many forms - a failed
                    // integrity check, a cipher error, garbage inside the key - and so does a key in an unknown
                    // format. The outcome is reported by the caller: the passphrase is asked for again, or the key
                    // file is named as unreadable.
                    return (null, passphrase is null && LooksEncrypted(text), exception);
                }
            },
            cancellationToken);

    /// <summary>
    /// Whether the key text says it is encrypted: PEM headers, PKCS#8 "ENCRYPTED PRIVATE KEY", a PuTTY file
    /// with an encryption other than "none", or an OpenSSH key whose cipher is not "none".
    /// </summary>
    internal static bool LooksEncrypted(string text)
    {
        if (text.Contains("ENCRYPTED", StringComparison.Ordinal))
        {
            return true;
        }

        if (text.Contains("PuTTY-User-Key-File-", StringComparison.Ordinal))
        {
            int at = text.IndexOf("Encryption:", StringComparison.Ordinal);
            return at >= 0 && !text.AsSpan(at + "Encryption:".Length).TrimStart().StartsWith("none", StringComparison.Ordinal);
        }

        const string OpenSshBegin = "-----BEGIN OPENSSH PRIVATE KEY-----";
        const string OpenSshEnd = "-----END OPENSSH PRIVATE KEY-----";
        int begin = text.IndexOf(OpenSshBegin, StringComparison.Ordinal);
        int end = text.IndexOf(OpenSshEnd, StringComparison.Ordinal);
        if (begin < 0 || end <= begin)
        {
            return false;
        }

        string body = string.Concat(text[(begin + OpenSshBegin.Length)..end].Where(static c => !char.IsWhiteSpace(c)));
        try
        {
            byte[] blob = Convert.FromBase64String(body);
            const string Magic = "openssh-key-v1\0";
            if (blob.Length < Magic.Length + 4 || Encoding.ASCII.GetString(blob, 0, Magic.Length) != Magic)
            {
                return false;
            }

            int length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(blob.AsSpan(Magic.Length));
            return length > 0
                && Magic.Length + 4 + length <= blob.Length
                && Encoding.ASCII.GetString(blob, Magic.Length + 4, length) != "none";
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

/// <summary>
/// Answers the keyboard-interactive questions of one connection attempt: a password question with the
/// stored password, everything else (one-time codes, the server's own questions) through the user prompt.
/// </summary>
/// <remarks>
/// The client library raises the questions on a thread of its own and needs the answers before the handler
/// returns; the handler waits for the user there, within the prompt time limit, while the connection's time
/// limit was raised to cover it.
/// </remarks>
internal sealed partial class InteractiveResponder
{
    private readonly string? _password;
    private readonly IUserPrompt? _prompt;
    private readonly string _subject;
    private readonly TimeSpan _promptTimeout;
    private readonly CancellationToken _cancellationToken;
    private int _attempt;

    public InteractiveResponder(string? password, IUserPrompt? prompt, string subject, int firstAttempt, TimeSpan promptTimeout, CancellationToken cancellationToken)
    {
        _password = password;
        _prompt = prompt;
        _subject = subject;
        _attempt = Math.Max(1, firstAttempt);
        _promptTimeout = promptTimeout;
        _cancellationToken = cancellationToken;
    }

    /// <summary>Whether the user answered a question during this attempt.</summary>
    public bool UserWasPrompted { get; private set; }

    /// <summary>Whether the stored password answered a password question.</summary>
    public bool PasswordSent { get; private set; }

    /// <summary>The number of the next user prompt (2 and more say that the previous answer was rejected).</summary>
    public int NextAttempt => _attempt;

    /// <summary>The handler of <see cref="KeyboardInteractiveAuthenticationMethod.AuthenticationPrompt"/>.</summary>
    public void OnPrompt(object? sender, AuthenticationPromptEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (e.Prompts.Count == 0)
        {
            return;
        }

        if (_password is not null && !PasswordSent && IsPasswordQuestion(e))
        {
            foreach (AuthenticationPrompt question in e.Prompts)
            {
                question.Response = _password;
            }

            PasswordSent = true;
            return;
        }

        if (_attempt > Drivio.Core.FileSystem.EngineLimits.AuthenticationAttemptsPerConnect)
        {
            throw new StorageException(StorageErrorKind.AuthenticationRequired, "The server did not accept the answers to its sign-in questions.");
        }

        if (_prompt is null)
        {
            throw StorageException.InteractionRequired("the server's sign-in questions");
        }

        UserPromptRequest request = Build(e);
        UserPromptResponse? response = SftpPrivateKeys.AskAsync(_prompt, request, _promptTimeout, _cancellationToken).GetAwaiter().GetResult()
            ?? throw StorageException.AuthenticationCanceled();

        foreach (AuthenticationPrompt question in e.Prompts)
        {
            question.Response = response.Get(FieldKey(question)) ?? string.Empty;
        }

        UserWasPrompted = true;
        _attempt++;
    }

    /// <summary>Whether the questions are the server asking for the account's password.</summary>
    internal static bool IsPasswordQuestion(AuthenticationPromptEventArgs e) =>
        e.Prompts.Count == 1
        && !e.Prompts[0].IsEchoed
        && PasswordText().IsMatch(e.Prompts[0].Request ?? string.Empty)
        && !CodeText().IsMatch(e.Prompts[0].Request ?? string.Empty);

    /// <summary>Whether the questions ask for a one-time or second-factor code.</summary>
    internal static bool IsCodeQuestion(AuthenticationPromptEventArgs e) =>
        e.Prompts.Count == 1 && CodeText().IsMatch(e.Prompts[0].Request ?? string.Empty);

    private UserPromptRequest Build(AuthenticationPromptEventArgs e)
    {
        bool code = IsCodeQuestion(e);
        var fields = new List<UserPromptField>(e.Prompts.Count);
        foreach (AuthenticationPrompt question in e.Prompts.OrderBy(static question => question.Id))
        {
            fields.Add(new UserPromptField
            {
                Key = FieldKey(question),
                Kind = code ? ProviderFieldKind.OneTimeCode : question.IsEchoed ? ProviderFieldKind.Text : ProviderFieldKind.Password,
                Label = string.IsNullOrWhiteSpace(question.Request) ? null : question.Request.Trim(),
                LabelKey = string.IsNullOrWhiteSpace(question.Request) ? ProviderStringKeys.Prompts.FieldCode : null,
                IsSecret = !question.IsEchoed,
                Required = true,
            });
        }

        return new UserPromptRequest
        {
            Kind = code ? UserPromptKind.OneTimeCode : UserPromptKind.ServerQuestions,
            Fields = fields,
            ServerMessage = string.IsNullOrWhiteSpace(e.Instruction) ? null : e.Instruction.Trim(),
            Subject = _subject,
            Attempt = _attempt,
            AllowRemember = false,
        };
    }

    private static string FieldKey(AuthenticationPrompt question) =>
        "question" + question.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    [GeneratedRegex(@"pass ?word|passwort|mot de passe|contrase|암호|비밀번호", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PasswordText();

    [GeneratedRegex(@"code|token|otp|one[- ]?time|verification|passcode|2fa|two[- ]factor|authenticator|\bpin\b|인증", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CodeText();
}
