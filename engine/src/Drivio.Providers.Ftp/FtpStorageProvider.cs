using System.Net.Sockets;
using System.Security.Authentication;
using FluentFTP;
using FluentFTP.Exceptions;
using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.Ftp;

/// <summary>Tuning of the provider that tests change; the product uses <see cref="Default"/>.</summary>
internal sealed record FtpProviderOptions
{
    /// <summary>The values of the product.</summary>
    public static FtpProviderOptions Default { get; } = new();

    /// <summary>Largest number of control connections of one drive at a time.</summary>
    public int MaxConnections { get; init; } = 8;

    /// <summary>The number of simultaneous requests the provider asks its callers to stay near.</summary>
    public int ReportedConcurrency { get; init; } = 4;

    /// <summary>Use classic listings even where the server offers machine listings (to test that path against any server).</summary>
    public bool ForceClassicListing { get; init; }

    /// <summary>The part size upload sessions recommend.</summary>
    public long PreferredPartSize { get; init; } = 16L << 20;
}

/// <summary>
/// The FTP and FTP-over-TLS provider: one drive's connection to one FTP server, addressed by remote path.
/// </summary>
/// <remarks>
/// <para>
/// <b>Handles</b> are the item's path below the drive's root (<c>/</c> for the root itself), so a move
/// invalidates the handles of the moved item and everything below it (<see cref="ProviderCapabilities.StableIds"/>
/// is absent).
/// </para>
/// <para>
/// <b>Connections.</b> Every operation borrows a signed-in control connection from a bounded pool and gives
/// it back when done; a download keeps its connection until its stream is disposed. Connections whose state
/// is unknown - after a time-out, a broken transfer or an abandoned download - are closed, never reused.
/// </para>
/// <para>
/// <b>Writes.</b> FTP cannot change bytes inside a file, so <see cref="ProviderCapabilities.RandomWrite"/> is
/// absent and the file system above uploads whole files; bytes can be appended to an existing file in place
/// (<see cref="IRandomWriteOperations.AppendAsync"/>, <c>APPE</c>). An upload goes to a hidden temporary name next to
/// the target and is renamed over it when complete, so that a failed or cancelled upload never leaves a
/// partial file under the target name; servers that refuse the temporary name get the file directly.
/// Upload sessions append parts to such a temporary file (<c>APPE</c>) and survive dropped connections and
/// restarts of the process.
/// </para>
/// </remarks>
internal sealed partial class FtpStorageProvider : IStorageProvider
{
    private readonly ProviderContext _context;
    private readonly FtpProviderOptions _options;
    private readonly ILogger _logger;
    private readonly ILogger _clientLogger;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly object _stateGate = new();
    private ConnectedState? _state;
    private ProviderInfo _info;
    private int _disposed;

    /// <summary>Creates an unconnected provider. Performs no I/O and does not validate the settings.</summary>
    public FtpStorageProvider(ProviderContext context, FtpProviderOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _options = options ?? FtpProviderOptions.Default;
        _logger = context.CreateLogger(FtpLog.ProviderCategory);
        _clientLogger = context.CreateLogger(FtpLog.ClientCategory);
        _info = new ProviderInfo
        {
            Family = ProviderFamilies.Ftp,
            StorageKey = context.StorageKey,
            Capabilities = context.Descriptor.TypicalCapabilities,
        };
    }

    /// <inheritdoc />
    public ProviderInfo Info => Volatile.Read(ref _info);

    /// <summary>The detected server features of the current connection, for tests; <c>null</c> before connecting.</summary>
    internal FtpServerFeatures? Features => Volatile.Read(ref _state)?.Features;

    /// <summary>The connection pool of the current connection, for tests; <c>null</c> before connecting.</summary>
    internal FtpConnectionPool? Pool => Volatile.Read(ref _state)?.Pool;

    /// <inheritdoc />
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            FtpSettings settings = FtpSettings.FromContext(_context);
            var trust = new FtpCertificateTrust(settings.PinnedThumbprint);
            var builder = new FtpClientBuilder(settings, _clientLogger);
            FtpCredentials credentials = await ResolveCredentialsAsync(settings, cancellationToken).ConfigureAwait(false);

            StorageException? unreachable = null;
            for (int i = 0; i < settings.Endpoints.Count; i++)
            {
                FtpEndpoint endpoint = settings.Endpoints[i];
                AsyncFtpClient client;
                try
                {
                    (client, credentials) = await OpenFirstAsync(builder, trust, settings, endpoint, credentials, cancellationToken).ConfigureAwait(false);
                }
                catch (StorageException exception) when (exception.Kind is StorageErrorKind.Offline or StorageErrorKind.Timeout && i + 1 < settings.Endpoints.Count)
                {
                    FtpLog.AddressFailed(_logger, endpoint.Address, exception);
                    unreachable = exception;
                    continue;
                }

                await CompleteConnectAsync(settings, builder, trust, credentials, endpoint, client, cancellationToken).ConfigureAwait(false);
                return;
            }

            throw unreachable ?? StorageException.Offline("no address of the drive could be reached");
        }
        finally
        {
            _connectGate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem> GetRootAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        ConnectedState state = RequireConnected();
        return await WithConnectionAsync(
            "Reading the root folder",
            async (lease, token) =>
            {
                FtpReply reply = await lease.Client.Execute("CWD " + Command(state.Settings.RootPath), token).ConfigureAwait(false);
                if (!reply.Success)
                {
                    throw FtpErrors.FromReply(reply, "Reading the root folder", FtpErrors.SaysDenied(reply.Message) ? StorageErrorKind.AccessDenied : StorageErrorKind.NotFound);
                }

                return RootItem();
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        ConnectedState state = RequireConnected();
        if (!state.Features.Available)
        {
            return null;
        }

        return await WithConnectionAsync(
            "Reading the free space",
            async (lease, token) =>
            {
                FtpReply reply = await lease.Client.Execute("AVBL " + Command(state.Settings.RootPath), token).ConfigureAwait(false);
                if (reply.Success && long.TryParse(reply.Message.Trim().Split(' ')[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long free))
                {
                    return new SpaceInfo(null, null, free);
                }

                return null;
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<AccountInfo?> GetAccountAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        ConnectedState state = RequireConnected();
        return Task.FromResult<AccountInfo?>(new AccountInfo { DisplayName = state.Credentials.UserName });
    }

    /// <inheritdoc />
    public async Task RefreshSessionAsync(bool force, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        ConnectedState state = RequireConnected();
        try
        {
            await state.Pool.KeepAliveAsync(force, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(FtpStorageProvider));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not ObjectDisposedException)
        {
            throw FtpErrors.Map(exception, "Keeping the session alive");
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        ConnectedState? state;
        lock (_stateGate)
        {
            state = _state;
            _state = null;
        }

        if (state is not null)
        {
            await state.Pool.DisposeAsync().ConfigureAwait(false);
            FtpLog.Disconnected(_logger, state.Endpoint.Address);
        }
    }

    // ------------------------------------------------------------------ connect

    private async Task<FtpCredentials> ResolveCredentialsAsync(FtpSettings settings, CancellationToken cancellationToken)
    {
        if (settings.Anonymous)
        {
            return new FtpCredentials(FtpSettings.AnonymousUser, FtpSettings.AnonymousPassword);
        }

        string userName = settings.UserName!;
        string? password = _context.GetSecret(FieldKeys.Password);
        if (password is not null)
        {
            return new FtpCredentials(userName, password);
        }

        if (_context.Prompt is null)
        {
            throw new StorageException(StorageErrorKind.AuthenticationRequired, "No password is stored for the drive.") { SettingKey = FieldKeys.Password };
        }

        return await PromptCredentialsAsync(settings, userName, attempt: 1, cancellationToken).ConfigureAwait(false);
    }

    private async Task<FtpCredentials> PromptCredentialsAsync(FtpSettings settings, string userName, int attempt, CancellationToken cancellationToken)
    {
        IUserPrompt prompt = _context.Prompt ?? throw StorageException.InteractionRequired("credentials");
        var request = new UserPromptRequest
        {
            Kind = UserPromptKind.Credentials,
            Subject = settings.DisplayHost,
            Attempt = attempt,
            AllowRemember = true,
            Fields =
            [
                new UserPromptField { Key = FieldKeys.UserName, LabelKey = ProviderStringKeys.Prompts.FieldUserName, InitialValue = userName },
                new UserPromptField
                {
                    Key = FieldKeys.Password,
                    Kind = ProviderFieldKind.Password,
                    LabelKey = ProviderStringKeys.Prompts.FieldPassword,
                    IsSecret = true,
                    Required = false,
                },
            ],
        };

        UserPromptResponse? answer = await prompt.PromptAsync(request, cancellationToken).ConfigureAwait(false);
        if (answer is null)
        {
            throw StorageException.AuthenticationCanceled();
        }

        string user = answer.Get(FieldKeys.UserName) ?? userName;
        string password = answer.Values.TryGetValue(FieldKeys.Password, out string? typed) ? typed : string.Empty;
        if (answer.Remember)
        {
            _context.Secrets.Set(FieldKeys.Password, password);
            if (!string.Equals(user, settings.UserName, StringComparison.Ordinal))
            {
                _context.Remember(FieldKeys.UserName, user);
            }
        }

        return new FtpCredentials(user, password);
    }

    /// <summary>
    /// Opens the first connection to one address: asks the user about an untrusted certificate, repeats a
    /// refused sign-in once after a pause, and asks for other credentials when the stored ones stay refused.
    /// </summary>
    private async Task<(AsyncFtpClient Client, FtpCredentials Credentials)> OpenFirstAsync(
        FtpClientBuilder builder,
        FtpCertificateTrust trust,
        FtpSettings settings,
        FtpEndpoint endpoint,
        FtpCredentials credentials,
        CancellationToken cancellationToken)
    {
        int refusals = 0;
        int prompts = 0;
        while (true)
        {
            FtpCertificateCheck check = trust.BeginCheck(endpoint.Host);
            try
            {
                AsyncFtpClient client = await builder.OpenAsync(endpoint, credentials, null, check, cancellationToken).ConfigureAwait(false);
                return (client, credentials);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception) when (check.Rejected is { } certificate)
            {
                await DecideCertificateAsync(trust, certificate, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (!check.Seen && endpoint.Tls != FtpTlsMode.None && HasInner<AuthenticationException>(exception) && builder.TryFallBack())
            {
                // The server refused the preferred TLS version before showing its certificate.
                FtpLog.TlsFallback(_logger, endpoint.Address);
            }
            catch (Exception exception) when (IsRefusedSignIn(exception))
            {
                refusals++;
                FtpLog.SignInRefused(_logger, endpoint.Address, refusals);
                if (refusals < EngineLimits.AuthenticationAttemptsPerConnect)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(EngineLimits.AuthenticationRetryDelayMilliseconds), _context.Clock, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (settings.Anonymous || _context.Prompt is null || prompts >= 3)
                {
                    throw FtpErrors.Map(exception, "Signing in");
                }

                prompts++;
                refusals = 0;
                credentials = await PromptCredentialsAsync(settings, credentials.UserName, prompts + 1, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (settings.Proxy is { } proxy && FtpProxyDiagnosis.IsProxyFailure(exception))
            {
                throw await FtpProxyDiagnosis.DiagnoseAsync(proxy, endpoint, exception, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                throw MapConnectFailure(exception, check, settings, endpoint);
            }
        }
    }

    private async Task DecideCertificateAsync(FtpCertificateTrust trust, CertificatePrompt certificate, CancellationToken cancellationToken)
    {
        if (_context.Prompt is null)
        {
            FtpLog.CertificateRejected(_logger, certificate.ServerName, certificate.Problems.ToString());
            throw new StorageException(StorageErrorKind.InteractionRequired, "The server certificate needs the user's decision, but no prompt can be shown.");
        }

        TrustDecision decision = await _context.Prompt.ConfirmCertificateAsync(certificate, cancellationToken).ConfigureAwait(false);
        if (decision == TrustDecision.Reject)
        {
            FtpLog.CertificateRejected(_logger, certificate.ServerName, certificate.Problems.ToString());
            throw StorageException.UntrustedServer("the user rejected the server certificate");
        }

        trust.Accept(certificate.Thumbprint);
        if (decision == TrustDecision.AcceptAndRemember)
        {
            _context.Remember(FieldKeys.CertificateThumbprint, certificate.Thumbprint);
        }

        FtpLog.CertificateAccepted(_logger, certificate.ServerName, decision.ToString());
    }

    private static bool IsRefusedSignIn(Exception exception) =>
        exception is FtpAuthenticationException
        || (exception is FtpCommandException command && FtpErrors.ParseCode(command.CompletionCode) is 530 or 430 && !FtpConnectionPool.IsTooManyConnections(exception));

    private static StorageException MapConnectFailure(Exception exception, FtpCertificateCheck check, FtpSettings settings, FtpEndpoint endpoint)
    {
        bool handshakeFailed = !check.Seen && endpoint.Tls != FtpTlsMode.None && HasInner<AuthenticationException>(exception);
        if (handshakeFailed)
        {
            if (!string.Equals(settings.TlsMinimum, ChoiceValues.TlsAuto, StringComparison.Ordinal))
            {
                return StorageException.InvalidConfiguration(FieldKeys.TlsVersion, "the server does not accept the lowest TLS version that is configured");
            }

            if (endpoint.Tls == FtpTlsMode.Implicit)
            {
                return StorageException.InvalidConfiguration(FieldKeys.FtpExplicit, "the server did not start TLS at once; it may expect explicit TLS on this port");
            }

            return new StorageException(StorageErrorKind.NotSupported, "The secure channel to the server could not be established.", exception);
        }

        if (endpoint.Tls == FtpTlsMode.Implicit && !check.Seen && exception is IOException && !HasInner<SocketException>(exception))
        {
            return StorageException.InvalidConfiguration(FieldKeys.FtpExplicit, "the server did not start TLS at once; it may expect explicit TLS on this port");
        }

        if (FtpConnectionPool.IsTooManyConnections(exception))
        {
            return StorageException.Throttled(TimeSpan.FromSeconds(5), FtpErrors.Trim(exception.Message), exception);
        }

        return FtpErrors.Map(exception, "Connecting");
    }

    private static bool HasInner<T>(Exception exception)
        where T : Exception
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is T)
            {
                return true;
            }
        }

        return false;
    }

    private async Task CompleteConnectAsync(
        FtpSettings settings,
        FtpClientBuilder builder,
        FtpCertificateTrust trust,
        FtpCredentials credentials,
        FtpEndpoint endpoint,
        AsyncFtpClient client,
        CancellationToken cancellationToken)
    {
        FtpServerFeatures features;
        try
        {
            features = await DetectFeaturesAsync(client, settings, cancellationToken).ConfigureAwait(false);
            if (!settings.Passive)
            {
                await VerifyActiveModeAsync(client, settings, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            await builder.CloseQuietlyAsync(client).ConfigureAwait(false);
            if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            throw FtpErrors.Map(exception, "Connecting");
        }

        if (settings.ModeZ && !features.ModeZ)
        {
            FtpLog.ModeZUnavailable(_logger);
        }

        var pool = new FtpConnectionPool(
            (generation, token) => OpenPooledAsync(builder, trust, endpoint, credentials, features, generation, token),
            builder,
            _options.MaxConnections,
            settings.KeepAlive,
            _context.Clock,
            _logger);
        pool.StartGeneration(_options.MaxConnections, generation => new FtpConnection(client, endpoint, generation));

        var state = new ConnectedState(settings, builder, pool, features, credentials, endpoint);
        ConnectedState? previous;
        lock (_stateGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                previous = null;
            }
            else
            {
                previous = _state;
                _state = state;
                Volatile.Write(ref _info, BuildInfo(settings, features, endpoint));
            }
        }

        if (Volatile.Read(ref _disposed) != 0)
        {
            await pool.DisposeAsync().ConfigureAwait(false);
            throw new ObjectDisposedException(nameof(FtpStorageProvider));
        }

        if (previous is not null)
        {
            await previous.Pool.DisposeAsync().ConfigureAwait(false);
        }

        RememberFacts(settings, features, endpoint);
        FtpLog.Connected(_logger, endpoint.Address, endpoint.Index, endpoint.Tls, features.Describe());
    }


    private async Task<FtpConnection> OpenPooledAsync(
        FtpClientBuilder builder,
        FtpCertificateTrust trust,
        FtpEndpoint endpoint,
        FtpCredentials credentials,
        FtpServerFeatures features,
        long generation,
        CancellationToken cancellationToken)
    {
        AsyncFtpClient client = await builder.OpenAsync(endpoint, credentials, features, trust.BeginCheck(endpoint.Host), cancellationToken).ConfigureAwait(false);
        return new FtpConnection(client, endpoint, generation);
    }

    private void RememberFacts(FtpSettings settings, FtpServerFeatures features, FtpEndpoint endpoint)
    {
        RememberIfChanged(FieldKeys.LastAddressIndex, endpoint.Index.ToString(System.Globalization.CultureInfo.InvariantCulture));
        RememberIfChanged(FieldKeys.ServerPlatform, string.IsNullOrWhiteSpace(features.SystemType) ? null : features.SystemType.Trim());
        RememberIfChanged(FieldKeys.ServerEncoding, features.Utf8 ? "utf-8" : settings.CharsetName);
        RememberIfChanged(FieldKeys.ServerTlsMode, endpoint.Tls switch
        {
            FtpTlsMode.Explicit => "explicit",
            FtpTlsMode.Implicit => "implicit",
            _ => "none",
        });
        RememberIfChanged(FieldKeys.HomePath, features.HomePath);
    }

    private void RememberIfChanged(string key, string? value)
    {
        _context.Settings.TryGetValue(key, out string? current);
        if (!string.Equals(current, value, StringComparison.Ordinal))
        {
            _context.Remember(key, value);
        }
    }

    private ProviderInfo BuildInfo(FtpSettings settings, FtpServerFeatures features, FtpEndpoint endpoint)
    {
        ProviderCapabilities capabilities = ProviderCapabilities.Write
            | ProviderCapabilities.RealFolders
            | ProviderCapabilities.AtomicFileMove
            | ProviderCapabilities.AtomicFolderMove
            | ProviderCapabilities.EmptyFiles
            | ProviderCapabilities.UploadUnknownLength
            | ProviderCapabilities.UploadSessions
            | ProviderCapabilities.Append
            | ProviderCapabilities.PermanentDelete
            | ProviderCapabilities.AccountInfo;
        if (features.Restart)
        {
            capabilities |= ProviderCapabilities.RangedRead;
        }

        if (features.Size || features.Mlst)
        {
            capabilities |= ProviderCapabilities.ResumableUpload | ProviderCapabilities.PersistentUploadSession;
        }

        if (features.CaseSensitive)
        {
            capabilities |= ProviderCapabilities.CaseSensitiveNames;
        }

        if (features.CanSetModifiedTime)
        {
            capabilities |= ProviderCapabilities.SetModifiedTime | ProviderCapabilities.ModifiedTimeOnUpload;
        }

        if (features.CanSetCreatedTime)
        {
            capabilities |= ProviderCapabilities.SetCreatedTime;
        }

        if (features.Available)
        {
            capabilities |= ProviderCapabilities.SpaceInfo;
        }

        bool unixFacts = features.ListingMode == FtpListingMode.Machine
            ? features.MachineFacts.Contains("unix.mode")
            : !features.IsWindows;
        if (unixFacts)
        {
            capabilities |= ProviderCapabilities.UnixPermissions;
        }

        return new ProviderInfo
        {
            Family = ProviderFamilies.Ftp,
            StorageKey = _context.StorageKey,
            Capabilities = capabilities,
            Limits = new ProviderLimits
            {
                MaxConcurrency = Math.Min(_options.ReportedConcurrency, _options.MaxConnections),
                MaxListPageSize = MaxPageSize,
                MinPartSize = 1,
                PreferredPartSize = _options.PreferredPartSize,
                MaxParallelParts = 1,
                TimestampResolution = features.ListingMode == FtpListingMode.Machine ? TimeSpan.FromSeconds(1) : TimeSpan.FromMinutes(1),
            },
            Names = features.IsWindows ? WindowsNames : UnixNames,
            ServerDescription = features.Describe(),
            AddressIndex = endpoint.Index,
            Address = endpoint.Address,
        };
    }

    private static readonly NameRules UnixNames = new()
    {
        // The client library treats a back-slash as a path separator, so such names cannot be addressed.
        ForbiddenChars = "\\",
    };

    private static readonly NameRules WindowsNames = new()
    {
        ForbiddenChars = "\\<>:\"|?*",
        AllowsLeadingOrTrailingSpaceOrDot = false,
        ReservedNames =
        [
            "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        ],
    };

    // ------------------------------------------------------------------ connection use

    private ConnectedState RequireConnected()
    {
        ThrowIfDisposed();
        return Volatile.Read(ref _state) ?? throw new InvalidOperationException("The FTP provider is not connected; call ConnectAsync first.");
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    /// <summary>Takes a connection from the pool, mapping failures to open a new one.</summary>
    private async Task<FtpLease> RentAsync(ConnectedState state, string operation, CancellationToken cancellationToken)
    {
        try
        {
            return await state.Pool.RentAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(FtpStorageProvider));
        }
        catch (ObjectDisposedException exception)
        {
            // The pool of an earlier connection was replaced by a reconnect between reading the state and renting.
            throw StorageException.Offline("the connection was re-established; repeat the request", exception);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw FtpErrors.Map(exception, operation);
        }
    }

    /// <summary>
    /// Runs an operation on a pooled connection. Negative replies (and the <see cref="StorageException"/>s the
    /// operation derives from them) leave the connection usable; anything else closes it. An idempotent
    /// operation that fails because an idle connection turned out to be dead is repeated once on a new one.
    /// </summary>
    private async Task<T> WithConnectionAsync<T>(
        string operation,
        Func<FtpLease, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken,
        bool idempotent = true)
    {
        ConnectedState state = RequireConnected();
        for (int attempt = 0; ; attempt++)
        {
            FtpLease lease = await RentAsync(state, operation, cancellationToken).ConfigureAwait(false);
            await using (lease.ConfigureAwait(false))
            {
                try
                {
                    T result = await action(lease, cancellationToken).ConfigureAwait(false);
                    lease.MarkReusable();
                    return result;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    lease.MarkBroken();
                    throw;
                }
                catch (StorageException exception) when (exception.InnerException is null or FtpCommandException)
                {
                    // Derived from a reply: the connection is in step with the server.
                    lease.MarkReusable();
                    throw;
                }
                catch (Exception exception) when (FtpErrors.KeepsConnectionUsable(exception))
                {
                    lease.MarkReusable();
                    throw FtpErrors.Map(exception, operation);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    lease.MarkBroken();
                    if (idempotent && attempt == 0 && lease.FromIdle && IsDeadConnection(exception))
                    {
                        FtpLog.StaleConnection(_logger, exception);
                        continue;
                    }

                    throw FtpErrors.Map(exception, operation);
                }
            }
        }
    }

    /// <summary>
    /// Whether a failure says the connection was already gone before the operation used it: a broken
    /// socket, or the client library refusing to work on a closed connection (it would have to reconnect,
    /// which the provider does itself).
    /// </summary>
    private static bool IsDeadConnection(Exception exception) =>
        HasInner<IOException>(exception) || HasInner<SocketException>(exception) || HasInner<FtpMissingSocketException>(exception)
        || HasInner<ObjectDisposedException>(exception) || IsReconnectRefusal(exception);

    private static bool IsReconnectRefusal(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is FtpException && current.Message.Contains(nameof(FtpConfig.SelfConnectMode), StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private sealed record ConnectedState(
        FtpSettings Settings,
        FtpClientBuilder Builder,
        FtpConnectionPool Pool,
        FtpServerFeatures Features,
        FtpCredentials Credentials,
        FtpEndpoint Endpoint);
}
