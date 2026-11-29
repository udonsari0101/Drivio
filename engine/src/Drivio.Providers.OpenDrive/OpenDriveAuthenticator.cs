using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.OpenDrive.Api;
using Drivio.Providers.OpenDrive.Http;

namespace Drivio.Providers.OpenDrive;

/// <summary>
/// Keeps the session of one provider instance usable: signs in with user name and password, answers a
/// pending two-step verification through the prompt channel, reuses a verified session saved with the drive,
/// signs in again when the service forgot the session (one sign-in at a time however many requests ask), and
/// signs out at the end.
/// </summary>
/// <remarks>
/// <para>
/// A session that needed a verification code is saved in the drive's secrets
/// (<see cref="ProviderSecretKeys.Session"/>) and is not signed out when the provider is disposed: the next
/// connection reuses it without asking the user again, which is what makes an unattended reconnect of such an
/// account possible. Every other session is signed out on dispose and nothing is saved.
/// </para>
/// <para>
/// The two-step step itself: the sign-in answers with <c>Active2FA</c> set while the verification is pending
/// (API guide 8.3). The call that takes the code is not in the public guide; its address is
/// <see cref="OpenDriveEndpoints.SecondFactorPath"/> and its parameters are <c>session_id</c> and
/// <c>code</c>, an inference kept in this class and in the endpoints record.
/// </para>
/// </remarks>
internal sealed class OpenDriveAuthenticator : IDisposable
{
    private const string CodeField = "code";

    private readonly OpenDriveTransport _transport;
    private readonly OpenDriveEndpoints _endpoints;
    private readonly OpenDriveSettings _settings;
    private readonly ISecretAccessor _secrets;
    private readonly IUserPrompt? _prompt;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private OdSession? _session;
    private int _persisted;
    private long _lastActive;

    public OpenDriveAuthenticator(
        OpenDriveTransport transport,
        OpenDriveEndpoints endpoints,
        OpenDriveSettings settings,
        ISecretAccessor secrets,
        IUserPrompt? prompt,
        TimeProvider clock,
        ILogger logger)
    {
        _transport = transport;
        _endpoints = endpoints;
        _settings = settings;
        _secrets = secrets;
        _prompt = prompt;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>The session of the last sign-in; <c>null</c> before the first.</summary>
    public OdSession? Current => Volatile.Read(ref _session);

    /// <summary>Whether the current session is saved with the drive (it needed a verification code).</summary>
    public bool Persisted => Volatile.Read(ref _persisted) == 1;

    /// <summary>The current session; signs in when there is none.</summary>
    public ValueTask<OdSession> GetSessionAsync(CancellationToken cancellationToken) =>
        Current is { } session ? ValueTask.FromResult(session) : new ValueTask<OdSession>(SignInAsync(useSaved: true, cancellationToken));

    /// <summary>Notes that the service answered a request of the session.</summary>
    public void MarkActive() => Volatile.Write(ref _lastActive, _clock.GetTimestamp());

    /// <summary>
    /// Makes sure there is a session (connect): keeps the current one while the service still knows it, else
    /// reuses the saved one when <paramref name="useSaved"/> and one is stored for the user, else signs in with
    /// the password; then completes a pending two-step verification.
    /// </summary>
    public async Task<OdSession> SignInAsync(bool useSaved, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Current is { } current)
            {
                if (await ExistsAsync(current.SessionId, cancellationToken).ConfigureAwait(false))
                {
                    MarkActive();
                    return current;
                }

                Volatile.Write(ref _session, null);
                if (Persisted)
                {
                    _secrets.Set(ProviderSecretKeys.Session, null);
                    Volatile.Write(ref _persisted, 0);
                }
            }

            OdSession? session = useSaved ? await TrySavedSessionAsync(cancellationToken).ConfigureAwait(false) : null;
            session ??= await LoginAsync(cancellationToken).ConfigureAwait(false);
            return Adopt(session);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Replaces a session the service no longer knows. When another request renewed it meanwhile, the newer
    /// session is returned without a sign-in.
    /// </summary>
    public async Task<OdSession> RenewAsync(OdSession rejected, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Current is { } current && !ReferenceEquals(current, rejected))
            {
                return current;
            }

            OpenDriveLog.SessionRenewing(_logger);
            if (Persisted)
            {
                // The saved session is the one the service forgot.
                _secrets.Set(ProviderSecretKeys.Session, null);
                Volatile.Write(ref _persisted, 0);
            }

            OdSession session = await LoginAsync(cancellationToken).ConfigureAwait(false);
            return Adopt(session);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Keeps the session usable: asks the service whether it still exists (unless it answered a request a
    /// moment ago and <paramref name="force"/> is not set) and signs in again when it does not.
    /// </summary>
    public async Task KeepAliveAsync(bool force, CancellationToken cancellationToken)
    {
        if (Current is not { } session)
        {
            return;
        }

        long last = Volatile.Read(ref _lastActive);
        if (!force && last != 0 && _clock.GetElapsedTime(last) < OpenDriveConstants.KeepAliveInterval)
        {
            return;
        }

        if (await ExistsAsync(session.SessionId, cancellationToken).ConfigureAwait(false))
        {
            MarkActive();
            OpenDriveLog.SessionAlive(_logger);
            return;
        }

        await RenewAsync(session, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Ends the session at the service, unless it is saved with the drive. Failures are logged, never thrown.
    /// </summary>
    public async Task SignOutAsync(CancellationToken cancellationToken)
    {
        OdSession? session = Interlocked.Exchange(ref _session, null);
        if (session is null || Persisted)
        {
            return;
        }

        try
        {
            using HttpResponseMessage response = await PostAsync("session/logout.json", new JsonBody().Add("session_id", session.SessionId), "Signing out", cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode && (int)response.StatusCode != 401)
            {
                throw await OpenDriveErrors.FromResponseAsync(response, "Signing out", null, OpenDriveErrorContext.General, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (StorageException exception)
        {
            OpenDriveLog.SignOutFailed(_logger, exception.Kind, exception);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            OpenDriveLog.SignOutFailed(_logger, StorageErrorKind.Timeout, exception);
        }
    }

    public void Dispose() => _gate.Dispose();

    // ------------------------------------------------------------------------------------------------------

    private OdSession Adopt(OdSession session)
    {
        Volatile.Write(ref _session, session);
        MarkActive();
        return session;
    }

    private async Task<OdSession> LoginAsync(CancellationToken cancellationToken)
    {
        var body = new JsonBody().Add("username", _settings.UserName).Add("passwd", _settings.Password);
        OdSession session;
        using (HttpResponseMessage response = await PostAsync("session/login.json", body, "Signing in", cancellationToken).ConfigureAwait(false))
        {
            if (!response.IsSuccessStatusCode)
            {
                throw await OpenDriveErrors.FromResponseAsync(response, "Signing in", null, OpenDriveErrorContext.SignIn, cancellationToken).ConfigureAwait(false);
            }

            session = await ReadSessionAsync(response, null, "Signing in", cancellationToken).ConfigureAwait(false);
        }

        Volatile.Write(ref _persisted, 0);
        if (session.TwoFactorPending)
        {
            session = await VerifyAsync(session, cancellationToken).ConfigureAwait(false);
        }

        return session;
    }

    private async Task<OdSession?> TrySavedSessionAsync(CancellationToken cancellationToken)
    {
        string? sessionId = ReadSaved();
        if (sessionId is null)
        {
            return null;
        }

        if (!await ExistsAsync(sessionId, cancellationToken).ConfigureAwait(false))
        {
            OpenDriveLog.SavedSessionDropped(_logger, "ended on the service");
            _secrets.Set(ProviderSecretKeys.Session, null);
            return null;
        }

        OdSession session;
        using (HttpResponseMessage response = await GetAsync("session/info.json/" + Uri.EscapeDataString(sessionId), "Reading the session", cancellationToken).ConfigureAwait(false))
        {
            if ((int)response.StatusCode == 401)
            {
                OpenDriveLog.SavedSessionDropped(_logger, "refused by the service");
                _secrets.Set(ProviderSecretKeys.Session, null);
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw await OpenDriveErrors.FromResponseAsync(response, "Reading the session", null, OpenDriveErrorContext.General, cancellationToken).ConfigureAwait(false);
            }

            session = await ReadSessionAsync(response, sessionId, "Reading the session", cancellationToken).ConfigureAwait(false);
        }

        if (session.TwoFactorPending)
        {
            return await VerifyAsync(session, cancellationToken).ConfigureAwait(false);
        }

        Volatile.Write(ref _persisted, 1);
        OpenDriveLog.SavedSessionReused(_logger);
        return session;
    }

    /// <summary>Asks the user for the verification code and sends it, until it is accepted or the attempts are used up.</summary>
    private async Task<OdSession> VerifyAsync(OdSession pending, CancellationToken cancellationToken)
    {
        if (_prompt is null)
        {
            throw StorageException.InteractionRequired("a two-step verification code");
        }

        for (int attempt = 1; ; attempt++)
        {
            OpenDriveLog.SecondFactorRequested(_logger, attempt);
            UserPromptResponse? answer = await _prompt.PromptAsync(
                new UserPromptRequest
                {
                    Kind = UserPromptKind.OneTimeCode,
                    Fields =
                    [
                        new UserPromptField
                        {
                            Key = CodeField,
                            Kind = ProviderFieldKind.OneTimeCode,
                            LabelKey = ProviderStringKeys.Prompts.FieldCode,
                            Required = true,
                        },
                    ],
                    TitleKey = ProviderStringKeys.Prompts.OneTimeCodeTitle,
                    MessageKey = ProviderStringKeys.Prompts.OneTimeCodeMessage,
                    Subject = _settings.UserName,
                    Attempt = attempt,
                    AllowRemember = false,
                },
                cancellationToken).ConfigureAwait(false);

            if (answer is null)
            {
                throw StorageException.AuthenticationCanceled();
            }

            string code = (answer.Get(CodeField) ?? string.Empty).Trim();
            if (code.Length > 0)
            {
                var body = new JsonBody().Add("session_id", pending.SessionId).Add(CodeField, code);
                using HttpResponseMessage response = await PostAsync(_endpoints.SecondFactorPath, body, "Sending the verification code", cancellationToken)
                    .ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    OdSession verified = await ReadSessionAsync(response, pending.SessionId, "Sending the verification code", cancellationToken).ConfigureAwait(false);
                    if (!verified.TwoFactorPending)
                    {
                        Save(verified.SessionId);
                        Volatile.Write(ref _persisted, 1);
                        return verified;
                    }
                }
                else if ((int)response.StatusCode is not (400 or 401))
                {
                    // 400 and 401 are a wrong or malformed code: the user is asked again.
                    throw await OpenDriveErrors.FromResponseAsync(response, "Sending the verification code", null, OpenDriveErrorContext.SecondFactor, cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            OpenDriveLog.SecondFactorRejected(_logger, attempt);
            if (attempt >= OpenDriveConstants.MaxCodeAttempts)
            {
                throw new StorageException(StorageErrorKind.AuthenticationRequired, "The two-step verification code was not accepted.");
            }
        }
    }

    private async Task<bool> ExistsAsync(string sessionId, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await PostAsync("session/exists.json", new JsonBody().Add("session_id", sessionId), "Checking the session", cancellationToken)
            .ConfigureAwait(false);
        if ((int)response.StatusCode is 400 or 401)
        {
            return false;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw await OpenDriveErrors.FromResponseAsync(response, "Checking the session", null, OpenDriveErrorContext.General, cancellationToken).ConfigureAwait(false);
        }

        JsonElement json = await ReadJsonAsync(response, "Checking the session", cancellationToken).ConfigureAwait(false);
        return json.Flag("result");
    }

    private string? ReadSaved()
    {
        string? saved = _secrets.Get(ProviderSecretKeys.Session);
        if (string.IsNullOrEmpty(saved))
        {
            return null;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(saved);
            JsonElement root = document.RootElement;
            if (root.NonEmpty("sid") is { } sessionId
                && string.Equals(root.Text("user"), _settings.UserName, StringComparison.OrdinalIgnoreCase))
            {
                return sessionId;
            }

            OpenDriveLog.SavedSessionDropped(_logger, "saved for another user");
        }
        catch (JsonException)
        {
            OpenDriveLog.SavedSessionDropped(_logger, "unreadable");
        }

        _secrets.Set(ProviderSecretKeys.Session, null);
        return null;
    }

    private void Save(string sessionId)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", 1);
            writer.WriteString("user", _settings.UserName);
            writer.WriteString("sid", sessionId);
            writer.WriteEndObject();
        }

        _secrets.Set(ProviderSecretKeys.Session, System.Text.Encoding.UTF8.GetString(buffer.ToArray()));
    }

    // ------------------------------------------------------------------------------------------------------
    // The sign-in calls carry no session of the pipeline, so they are sent here directly.

    private Task<HttpResponseMessage> PostAsync(string path, JsonBody body, string operation, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Post, path, body, operation, cancellationToken);

    private Task<HttpResponseMessage> GetAsync(string path, string operation, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Get, path, null, operation, cancellationToken);

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, JsonBody? body, string operation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var message = new HttpRequestMessage(method, _endpoints.ApiUri(path));
        if (body is not null)
        {
            message.Content = body.ToContent();
        }

        message.Headers.Accept.ParseAdd("application/json");
        using var watchdog = new InactivityWatchdog(_transport.RequestTimeout, cancellationToken);
        try
        {
            return await _transport.Client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, watchdog.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException exception) when (watchdog.Expired)
        {
            throw StorageException.Timeout(operation, exception);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or SocketException or AuthenticationException or InvalidOperationException)
        {
            throw OpenDriveErrors.FromTransport(exception, operation, null);
        }
    }

    private async Task<OdSession> ReadSessionAsync(HttpResponseMessage response, string? knownSessionId, string operation, CancellationToken cancellationToken)
    {
        JsonElement json = await ReadJsonAsync(response, operation, cancellationToken).ConfigureAwait(false);
        try
        {
            return OdSession.Parse(json, knownSessionId);
        }
        catch (JsonException exception)
        {
            throw new StorageException(StorageErrorKind.Unknown, $"{operation}: the service answered without a session.", exception);
        }
    }

    private async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, string operation, CancellationToken cancellationToken)
    {
        try
        {
            Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var stream = new TimedReadStream(response, body, _transport.RequestTimeout, 0, null);
            using JsonDocument document = await JsonDocument.ParseAsync(stream, default, cancellationToken).ConfigureAwait(false);
            return document.RootElement.Clone();
        }
        catch (JsonException exception)
        {
            throw new StorageException(StorageErrorKind.Unknown, $"{operation}: the service answered with unreadable JSON.", exception);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException && !cancellationToken.IsCancellationRequested)
        {
            throw OpenDriveErrors.FromTransport(exception, operation, null);
        }
    }
}
