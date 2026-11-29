using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Drivio.Providers.Sftp.Internal;

/// <summary>
/// Opens authenticated SSH connections for one drive: tries the drive's addresses in order, verifies the
/// host key against the fingerprints stored with the drive (asking the user about an unknown or changed key
/// before any credential is sent), and signs in with key, password and keyboard-interactive answers.
/// </summary>
/// <remarks>Thread-safe; connections for the pool are opened concurrently with the provider's operations.</remarks>
internal sealed class SftpConnector : IDisposable
{
    private const int MaxRounds = 6;

    private readonly SftpSettings _settings;
    private readonly ProviderContext _context;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private readonly HashSet<(string Address, string Sha256)> _acceptedOnce = [];
    private readonly SemaphoreSlim _keyGate = new(1, 1);
    private HostKeyPins _pins;
    private PrivateKeyFile? _key;
    private bool _keyLoaded;
    private int _preferredIndex = -1;
    private volatile bool _requiresInteraction;
    private int _disposed;

    public SftpConnector(SftpSettings settings, ProviderContext context, ILogger logger, TimeProvider clock)
    {
        _settings = settings;
        _context = context;
        _logger = logger;
        _clock = clock;
        _pins = settings.HostKeys;
    }

    /// <summary>
    /// Whether signing in needed answers from the user (one-time codes, the server's own questions). Further
    /// connections cannot then be opened without the user.
    /// </summary>
    public bool RequiresInteraction => _requiresInteraction;

    /// <summary>The settings the connector works with.</summary>
    public SftpSettings Settings => _settings;

    /// <summary>
    /// Opens an SFTP connection, trying the drive's addresses in order and moving on only when an address
    /// cannot be reached. The address that answered is tried first next time.
    /// </summary>
    /// <param name="prompt">The prompt channel; <c>null</c> when nobody can be asked.</param>
    /// <param name="cancellationToken">Cancels the attempt.</param>
    public async Task<SftpConnection> ConnectAsync(IUserPrompt? prompt, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        PrivateKeyFile? key = await EnsureKeyAsync(prompt, cancellationToken).ConfigureAwait(false);
        StorageException? firstFailure = null;
        foreach (SftpEndpoint endpoint in OrderedEndpoints())
        {
            try
            {
                (SftpClient client, string? server, IReadOnlyList<IDisposable> owned) = await ConnectClientAsync(
                    endpoint,
                    key,
                    prompt,
                    static info => new SftpClient(info),
                    cancellationToken).ConfigureAwait(false);

                try
                {
                    var connection = new SftpConnection(client, SftpRawSession.Attach(client), endpoint, server, owned, _logger, _clock.GetTimestamp());
                    Volatile.Write(ref _preferredIndex, endpoint.Index);
                    return connection;
                }
                catch (InvalidOperationException exception)
                {
                    SftpLog.LibraryMismatch(_logger, exception);
                    await DisposeClientAsync(client).ConfigureAwait(false);
                    foreach (IDisposable disposable in owned)
                    {
                        disposable.Dispose();
                    }

                    throw new StorageException(StorageErrorKind.NotSupported, exception.Message, exception);
                }
            }
            catch (StorageException exception) when (exception.Kind is StorageErrorKind.Offline or StorageErrorKind.Timeout)
            {
                SftpLog.AddressUnreachable(_logger, endpoint.Display, endpoint.Index, exception.Kind);
                firstFailure ??= exception;
            }
        }

        throw firstFailure ?? StorageException.Offline("no address of the drive could be reached");
    }

    /// <summary>
    /// Opens an SSH connection for running commands, to the address that answered last, without asking the
    /// user anything.
    /// </summary>
    public async Task<(SshClient Client, IReadOnlyList<IDisposable> Owned)> ConnectCommandClientAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        PrivateKeyFile? key = await EnsureKeyAsync(null, cancellationToken).ConfigureAwait(false);
        SftpEndpoint endpoint = OrderedEndpoints().First();
        (SshClient client, _, IReadOnlyList<IDisposable> owned) = await ConnectClientAsync(
            endpoint,
            key,
            null,
            static info => new SshClient(info),
            cancellationToken).ConfigureAwait(false);
        return (client, owned);
    }

    /// <summary>Closes a client off the thread pool: closing waits for the library's receive thread.</summary>
    public async Task DisposeClientAsync(BaseClient client)
    {
        try
        {
            await Blocking.RunAsync(client.Dispose, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is SshException or IOException or ObjectDisposedException
            or InvalidOperationException or System.Net.Sockets.SocketException)
        {
            SftpLog.CloseFailed(_logger, exception);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _keyGate.Dispose();
        _key?.Dispose();
    }

    private IEnumerable<SftpEndpoint> OrderedEndpoints()
    {
        int preferred = Volatile.Read(ref _preferredIndex);
        if (preferred >= 0)
        {
            yield return _settings.Endpoints[preferred];
        }

        foreach (int index in _settings.AddressOrder)
        {
            if (index != preferred && index >= 0 && index < _settings.Endpoints.Count)
            {
                yield return _settings.Endpoints[index];
            }
        }
    }

    private async Task<PrivateKeyFile?> EnsureKeyAsync(IUserPrompt? prompt, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _keyLoaded))
        {
            return _key;
        }

        await _keyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_keyLoaded)
            {
                _key = await SftpPrivateKeys.LoadAsync(_settings, _context, prompt, _settings.Endpoints[0].Host, cancellationToken).ConfigureAwait(false);
                Volatile.Write(ref _keyLoaded, true);
            }

            return _key;
        }
        finally
        {
            _keyGate.Release();
        }
    }

    private async Task<(TClient Client, string? Server, IReadOnlyList<IDisposable> Owned)> ConnectClientAsync<TClient>(
        SftpEndpoint endpoint,
        PrivateKeyFile? key,
        IUserPrompt? prompt,
        Func<ConnectionInfo, TClient> create,
        CancellationToken cancellationToken)
        where TClient : BaseClient
    {
        int userAttempt = 1;
        bool retriedDrop = false;
        for (int round = 0; round < MaxRounds; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attempt = new AttemptState();
            // An anonymous drive never asks for a personal credential, even when stale secrets remain stored.
            var responder = new InteractiveResponder(_settings.Password, _settings.Anonymous ? null : prompt, endpoint.Host, userAttempt, _settings.PromptTimeout, cancellationToken);
            var owned = new List<IDisposable>();
            ConnectionInfo info = BuildConnectionInfo(endpoint, key, responder, owned);
            TClient client = create(info);
            string? server = null;
            bool interactive = prompt is not null;
            client.ServerIdentificationReceived += (_, e) => server = e.SshIdentification.SoftwareVersion;
            client.HostKeyReceived += (_, e) =>
            {
                HostKeyFingerprint fingerprint = HostKeyFingerprint.FromKeyBlob(e.HostKey, e.HostKeyName, e.KeyLength);
                attempt.Presented = fingerprint;
                e.CanTrust = IsTrusted(endpoint, fingerprint);
                attempt.Trusted = e.CanTrust;
                if (e.CanTrust)
                {
                    // From here on the connection waits for sign-in answers, which may come from the user.
                    info.Timeout = interactive ? Max(_settings.PromptTimeout, _settings.RequestTimeout) : _settings.RequestTimeout;
                }
            };

            if (client is SftpClient sftp)
            {
                sftp.OperationTimeout = _settings.RequestTimeout;
            }

            if (_settings.KeepAlive > TimeSpan.Zero)
            {
                client.KeepAliveInterval = _settings.KeepAlive;
            }

            try
            {
                await Blocking.RunAsync(client.Connect, cancellationToken, () => AbortQuietly(client)).ConfigureAwait(false);
                info.Timeout = _settings.RequestTimeout;
                if (responder.UserWasPrompted)
                {
                    _requiresInteraction = true;
                    SftpLog.InteractiveSignIn(_logger, endpoint.Display);
                }

                return (client, server, owned);
            }
            catch (Exception exception)
            {
                await DisposeClientAsync(client).ConfigureAwait(false);
                DisposeAll(owned);
                if (cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException("The connection attempt was cancelled.", exception, cancellationToken);
                }

                if (FindStorageException(exception) is { } signal)
                {
                    throw signal;
                }

                if (attempt.Presented is { } presented && !attempt.Trusted)
                {
                    await DecideHostKeyAsync(endpoint, presented, prompt, exception, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (IsAuthenticationFailure(exception))
                {
                    if (responder.UserWasPrompted && responder.NextAttempt <= EngineLimits.AuthenticationAttemptsPerConnect)
                    {
                        userAttempt = responder.NextAttempt;
                        continue;
                    }

                    throw SftpErrors.Map(exception, "Signing in to the SFTP server");
                }

                if (attempt.Trusted && !retriedDrop && SftpErrors.IsConnectionLoss(exception))
                {
                    // The server closed the connection after the key exchange, while signing in: one more
                    // attempt after the pause the engine's limits name.
                    retriedDrop = true;
                    SftpLog.RetryingSignIn(_logger);
                    await Task.Delay(TimeSpan.FromMilliseconds(EngineLimits.AuthenticationRetryDelayMilliseconds), _clock, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                throw SftpErrors.Map(exception, "Connecting to the SFTP server");
            }
        }

        throw new StorageException(StorageErrorKind.UntrustedServer, "The server presented a different host key on every attempt.");
    }

    private ConnectionInfo BuildConnectionInfo(SftpEndpoint endpoint, PrivateKeyFile? key, InteractiveResponder responder, List<IDisposable> owned)
    {
        var methods = new List<AuthenticationMethod>(3);
        if (key is not null)
        {
            var keyMethod = new PrivateKeyAuthenticationMethod(_settings.UserName, key);
            owned.Add(keyMethod);
            methods.Add(keyMethod);
        }

        if (_settings.Password is not null)
        {
            var password = new PasswordAuthenticationMethod(_settings.UserName, _settings.Password);
            owned.Add(password);
            methods.Add(password);
        }

        var keyboard = new KeyboardInteractiveAuthenticationMethod(_settings.UserName);
        keyboard.AuthenticationPrompt += responder.OnPrompt;
        owned.Add(keyboard);
        methods.Add(keyboard);

        ConnectionInfo info = _settings.Proxy is { } proxy
            ? new ConnectionInfo(endpoint.Host, endpoint.Port, _settings.UserName, proxy.Type, proxy.Host, proxy.Port, proxy.UserName, proxy.Password, [.. methods])
            : new ConnectionInfo(endpoint.Host, endpoint.Port, _settings.UserName, [.. methods]);
        info.Timeout = _settings.ConnectTimeout;
        info.Encoding = _settings.Encoding;
        return info;
    }

    private bool IsTrusted(SftpEndpoint endpoint, HostKeyFingerprint fingerprint)
    {
        lock (_gate)
        {
            if (_acceptedOnce.Contains((endpoint.PinKey, fingerprint.Sha256)))
            {
                return true;
            }

            HostKeyPins.Entry? stored = _pins.ForAddress(endpoint.PinKey);
            if (stored is not null)
            {
                return stored.Matches(fingerprint);
            }

            if (_pins.ContainsAnywhere(fingerprint))
            {
                // The same server key, accepted for another address of this drive: not a new or changed key.
                _pins = _pins.With(endpoint.PinKey, fingerprint);
                _context.Remember(FieldKeys.HostKey, _pins.Format());
                return true;
            }

            return false;
        }
    }

    private async Task DecideHostKeyAsync(SftpEndpoint endpoint, HostKeyFingerprint presented, IUserPrompt? prompt, Exception failure, CancellationToken cancellationToken)
    {
        HostKeyPins.Entry? stored;
        lock (_gate)
        {
            stored = _pins.ForAddress(endpoint.PinKey);
        }

        HostKeyProblem problem = stored is null ? HostKeyProblem.Unknown : HostKeyProblem.Changed;
        if (problem == HostKeyProblem.Changed)
        {
            SftpLog.HostKeyChanged(_logger, endpoint.Display);
        }

        if (prompt is null)
        {
            SftpLog.HostKeyRejected(_logger, endpoint.Display, problem == HostKeyProblem.Changed ? "changed, nobody to ask" : "unknown, nobody to ask");
            throw problem == HostKeyProblem.Changed
                ? StorageException.UntrustedServer("the SSH host key differs from the fingerprint stored with the drive", failure)
                : StorageException.InteractionRequired("confirmation of the server's SSH host key");
        }

        TrustDecision decision = await prompt.ConfirmHostKeyAsync(
            new HostKeyPrompt
            {
                Host = endpoint.Host,
                Port = endpoint.Port,
                Problem = problem,
                Algorithm = presented.KeyType,
                KeySizeBits = presented.Bits,
                Sha256Fingerprint = presented.Sha256Display,
                Md5Fingerprint = presented.Md5,
                StoredFingerprint = stored?.Display,
            },
            cancellationToken).ConfigureAwait(false);

        switch (decision)
        {
            case TrustDecision.AcceptOnce:
                lock (_gate)
                {
                    _acceptedOnce.Add((endpoint.PinKey, presented.Sha256));
                }

                SftpLog.HostKeyAccepted(_logger, endpoint.Display, presented.KeyType, presented.Sha256, remembered: false);
                break;
            case TrustDecision.AcceptAndRemember:
                lock (_gate)
                {
                    _acceptedOnce.Add((endpoint.PinKey, presented.Sha256));
                    _pins = _pins.With(endpoint.PinKey, presented);
                    _context.Remember(FieldKeys.HostKey, _pins.Format());
                }

                SftpLog.HostKeyAccepted(_logger, endpoint.Display, presented.KeyType, presented.Sha256, remembered: true);
                break;
            default:
                SftpLog.HostKeyRejected(_logger, endpoint.Display, problem == HostKeyProblem.Changed ? "changed, rejected" : "unknown, rejected");
                throw StorageException.UntrustedServer(
                    problem == HostKeyProblem.Changed ? "the changed SSH host key was rejected" : "the SSH host key was rejected",
                    failure);
        }
    }

    private static bool IsAuthenticationFailure(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is SshAuthenticationException
                || (current is SshConnectionException connection
                    && connection.DisconnectReason == Renci.SshNet.Messages.Transport.DisconnectReason.NoMoreAuthenticationMethodsAvailable))
            {
                return true;
            }
        }

        return false;
    }

    private static StorageException? FindStorageException(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is StorageException storage)
            {
                return storage;
            }
        }

        return null;
    }

    private void AbortQuietly(BaseClient client)
    {
        try
        {
            client.Dispose();
        }
        catch (Exception exception) when (exception is SshException or IOException or ObjectDisposedException
            or InvalidOperationException or System.Net.Sockets.SocketException)
        {
            SftpLog.CloseFailed(_logger, exception);
        }
    }

    private static void DisposeAll(List<IDisposable> owned)
    {
        foreach (IDisposable disposable in owned)
        {
            disposable.Dispose();
        }
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private sealed class AttemptState
    {
        public volatile HostKeyFingerprint? Presented;
        public volatile bool Trusted;
    }
}
