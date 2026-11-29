using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.OAuth;

/// <summary>The time rules of an <see cref="OAuthTokenManager"/>.</summary>
public sealed record OAuthTokenManagerOptions
{
    /// <summary>
    /// How long before its expiry an access token is refreshed: <see cref="EngineLimits.TokenRefreshLeadSeconds"/>
    /// (90 s). For tokens that live shorter than four times as long, three quarters of their lifetime is used
    /// instead, so that a token is never refreshed in a loop.
    /// </summary>
    public TimeSpan RefreshLead { get; init; } = TimeSpan.FromSeconds(EngineLimits.TokenRefreshLeadSeconds);

    /// <summary>
    /// The pauses before the retries of a refresh that failed for a reason that may pass:
    /// <see cref="EngineLimits.TokenRefreshFirstRetryDelaySeconds"/> (2 s) and
    /// <see cref="EngineLimits.TokenRefreshSecondRetryDelaySeconds"/> (4 s). Later attempts are driven by the
    /// network coming back (<see cref="OAuthTokenManager.NotifyNetworkAvailable"/>), resume from sleep and the
    /// engine's session refresh.
    /// </summary>
    public IReadOnlyList<TimeSpan> RetryDelays { get; init; } =
    [
        TimeSpan.FromSeconds(EngineLimits.TokenRefreshFirstRetryDelaySeconds),
        TimeSpan.FromSeconds(EngineLimits.TokenRefreshSecondRetryDelaySeconds),
    ];

    /// <summary>The longest wait a service may ask for (<see cref="StorageException.RetryAfter"/>) that is still waited out inside a refresh.</summary>
    public TimeSpan MaxRetryAfter { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A token that has at least this much time left is still sent while its refresh runs or after its refresh
    /// failed; closer to its expiry a request waits for the refresh.
    /// </summary>
    public TimeSpan ExpiryTolerance { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// After a refresh failed for a reason that may pass, how long requests that still have a usable token do
    /// not start another one (the network coming back or a session refresh starts one at once).
    /// </summary>
    public TimeSpan FailureBackoff { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The shortest time between two background refreshes, against services that issue tokens without lifetime.</summary>
    public TimeSpan MinimumRefreshInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>The service's name, for logs. Not translated.</summary>
    public string ServiceName { get; init; } = "the service";
}

/// <summary>Reports a background refresh that failed.</summary>
public sealed class OAuthRefreshFailedEventArgs : EventArgs
{
    /// <summary>Creates the arguments.</summary>
    /// <param name="error">Why the refresh failed.</param>
    public OAuthRefreshFailedEventArgs(StorageError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        Error = error;
    }

    /// <summary>Why the refresh failed. <see cref="StorageErrorKind.AuthenticationRequired"/> means the user has to sign in again.</summary>
    public StorageError Error { get; }
}

/// <summary>
/// Keeps the access token of one drive valid: loads it from the drive's secrets, refreshes it shortly before
/// it expires (in the background and on demand), refreshes it once when the service rejects it, and stores
/// every new token - including a rotated refresh token - through <see cref="ISecretAccessor"/> only.
/// </summary>
/// <remarks>
/// <para><b>Single flight.</b> However many requests find the token expired at the same time, one refresh
/// request goes to the service and every caller gets its result. A caller that gives up (its token is
/// cancelled) does not cancel the refresh for the others.</para>
/// <para><b>Several connections of one drive.</b> Before refreshing, the manager reads the secrets again: when
/// another connection of the same drive stored a newer token, it is taken over instead of refreshing, and a
/// refresh token that was rotated by that connection is used instead of the stale one.</para>
/// <para><b>No waiting while the token is valid.</b> A request that finds the token inside the refresh lead but
/// still valid goes out with it at once and starts the refresh in the background; only a request whose token
/// has expired waits for the refresh.</para>
/// <para><b>Failures.</b> A refresh that fails for a reason that may pass is retried after the
/// <see cref="OAuthTokenManagerOptions.RetryDelays"/>, and then not again on demand for
/// <see cref="OAuthTokenManagerOptions.FailureBackoff"/> while the current token is still valid. A refresh token
/// the service no longer accepts is <see cref="StorageErrorKind.AuthenticationRequired"/>. Background failures
/// are reported through <see cref="RefreshFailed"/>.</para>
/// <para>Thread-safe. <see cref="DisposeAsync"/> stops the background refresh and waits for a running one.</para>
/// </remarks>
public sealed class OAuthTokenManager : IAsyncDisposable
{
    private readonly ISecretAccessor _secrets;
    private readonly IOAuthTokenRefresher _refresher;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly OAuthTokenManagerOptions _options;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _refreshTokenGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();

    private OAuthToken? _token;
    private TimeSpan? _knownLifetime;
    private bool _persistPending;
    private Task<OAuthToken>? _refresh;
    private ITimer? _timer;
    private bool _proactive;
    private bool _waitingForNetwork;
    private bool _disposed;
    private int _refreshCount;
    private long _identityGeneration;
    private Exception? _loadFailure;
    private DateTimeOffset _noRetryBeforeUtc = DateTimeOffset.MinValue;
    private bool _backgroundRunning;

    /// <summary>Creates the manager and loads the stored tokens.</summary>
    /// <param name="secrets">The drive's secrets; the only place tokens are read from and written to.</param>
    /// <param name="refresher">The token endpoint (normally an <see cref="OAuthTokenClient"/>).</param>
    /// <param name="clock">The clock for expiry, background refresh and retry pauses.</param>
    /// <param name="logger">The logger; <c>null</c> for none.</param>
    /// <param name="options">The time rules; <c>null</c> for the defaults.</param>
    public OAuthTokenManager(
        ISecretAccessor secrets,
        IOAuthTokenRefresher refresher,
        TimeProvider? clock = null,
        ILogger? logger = null,
        OAuthTokenManagerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(refresher);
        _secrets = secrets;
        _refresher = refresher;
        _clock = clock ?? TimeProvider.System;
        _logger = logger ?? NullLogger.Instance;
        _options = options ?? new OAuthTokenManagerOptions();
        LoadInitialLocked();
    }

    /// <summary>Raised when a background refresh failed after its retries. Called on a thread-pool thread.</summary>
    public event EventHandler<OAuthRefreshFailedEventArgs>? RefreshFailed;

    /// <summary>The current tokens, or <c>null</c> when none are stored. Confidential.</summary>
    public OAuthToken? Current
    {
        get
        {
            lock (_gate)
            {
                return _token;
            }
        }
    }

    /// <summary>Whether a refresh token is available, so that an expired or rejected access token can be replaced.</summary>
    public bool CanRefresh => Current?.RefreshToken is not null;

    /// <summary>The number of refreshes this manager completed with the service (diagnostics and tests).</summary>
    public int RefreshCount => Volatile.Read(ref _refreshCount);

    /// <summary>Changes when an interactive sign-in replaces this drive's identity.</summary>
    public long IdentityGeneration
    {
        get { lock (_gate) return _identityGeneration; }
    }

    /// <summary>When the access token will be refreshed in the background; <c>null</c> when nothing is scheduled.</summary>
    internal DateTimeOffset? NextRefreshUtc { get; private set; }

    /// <summary>
    /// Returns an access token to send now. A token inside the refresh lead that is still valid is returned at
    /// once while it is refreshed in the background; an expired token is refreshed first.
    /// </summary>
    /// <param name="cancellationToken">Stops waiting; a refresh that is running continues for other callers.</param>
    /// <returns>The tokens to use.</returns>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.AuthenticationRequired"/> when no token is stored or the refresh token is no
    /// longer accepted; <see cref="StorageErrorKind.InvalidConfiguration"/> when the registration is missing or
    /// refused; a connection-level kind when the token expired and could not be refreshed.
    /// </exception>
    public async ValueTask<OAuthToken> GetTokenAsync(CancellationToken cancellationToken)
    {
        OAuthToken token;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            token = CurrentLocked() ?? throw NoToken();
            PersistPendingLocked();
            if (!IsDueLocked(token))
            {
                return token;
            }

            if (IsUsable(token))
            {
                if (token.RefreshToken is not null && _clock.GetUtcNow() >= _noRetryBeforeUtc)
                {
                    StartBackgroundRefreshLocked();
                }

                return token;
            }
        }

        if (token.RefreshToken is null)
        {
            throw new StorageException(StorageErrorKind.AuthenticationRequired, $"The access token of {_options.ServiceName} expired and the service issued no refresh token.");
        }

        return await StartRefresh().WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Refreshes the access token when it is close to its expiry, or always with <paramref name="force"/> - the
    /// implementation of <see cref="IStorageProvider.RefreshSessionAsync"/>. Does nothing for tokens that cannot
    /// be refreshed.
    /// </summary>
    /// <param name="force">Refresh even when the token is not close to expiry.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>The tokens in use afterwards.</returns>
    /// <exception cref="StorageException">As <see cref="GetTokenAsync"/>.</exception>
    public async Task<OAuthToken> RefreshAsync(bool force, CancellationToken cancellationToken)
    {
        OAuthToken token;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            token = CurrentLocked() ?? throw NoToken();
            PersistPendingLocked();
            if (token.RefreshToken is null || (!force && !IsDueLocked(token)))
            {
                return token;
            }
        }

        OAuthToken refreshed = await StartRefresh().WaitAsync(cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            _waitingForNetwork = false;
        }

        return refreshed;
    }

    /// <summary>
    /// Replaces an access token the service rejected (HTTP 401) - once: when another caller already replaced
    /// it, the newer token is returned without asking the service again.
    /// </summary>
    /// <param name="rejectedAccessToken">The access token that was rejected.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>The tokens to try again with.</returns>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.AuthenticationRequired"/> when there is no refresh token or it is no longer
    /// accepted; otherwise as <see cref="GetTokenAsync"/>.
    /// </exception>
    public async Task<OAuthToken> RefreshAfterRejectionAsync(string rejectedAccessToken, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rejectedAccessToken);
        Task<OAuthToken>? running;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            OAuthToken token = CurrentLocked() ?? throw NoToken();
            if (!string.Equals(token.AccessToken, rejectedAccessToken, StringComparison.Ordinal) && IsUsable(token))
            {
                return token;
            }

            if (token.RefreshToken is null)
            {
                throw new StorageException(
                    StorageErrorKind.AuthenticationRequired,
                    $"{_options.ServiceName} rejected the access token and issued no refresh token.");
            }

            running = _refresh is { IsCompleted: false } inFlight ? inFlight : null;
        }

        if (running is not null)
        {
            // A refresh that started before the rejection may still return the token that was just rejected.
            OAuthToken joined = await running.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (!string.Equals(joined.AccessToken, rejectedAccessToken, StringComparison.Ordinal))
            {
                return joined;
            }
        }

        return await StartRefresh(rejectedAccessToken).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Replaces every stored token with the result of a new sign-in and stores it (earlier values of the token
    /// keys are removed first).
    /// </summary>
    /// <param name="token">The new tokens.</param>
    /// <param name="lifetime">The lifetime the service gave the access token, when known.</param>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.Unknown"/> when the secrets cannot be written.</exception>
    public void Replace(OAuthToken token, TimeSpan? lifetime = null)
    {
        ArgumentNullException.ThrowIfNull(token);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _identityGeneration++;
            OAuthTokenStore.Replace(_secrets, token);
            _token = token;
            _loadFailure = null;
            _knownLifetime = lifetime;
            _persistPending = false;
            _waitingForNetwork = false;
            _noRetryBeforeUtc = DateTimeOffset.MinValue;
            ScheduleLocked();
        }
    }

    /// <summary>
    /// Obtains a token for another audience while retaining this manager's access token and scope.
    /// Both refresh paths share a gate so refresh-token rotation cannot strand the Graph session.
    /// The secondary access token is returned to the caller and is never stored in this manager.
    /// </summary>
    public async Task<OAuthTokenResponse> RefreshForOtherAudienceAsync(
        OAuthTokenClient client, IReadOnlyList<string> scopes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(scopes);
        await _refreshTokenGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            OAuthToken current;
            long identityGeneration;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                current = CurrentLocked() ?? throw NoToken();
                identityGeneration = _identityGeneration;
            }

            OAuthToken? stored = LoadStored();
            if (stored is not null && !string.Equals(stored.AccessToken, current.AccessToken, StringComparison.Ordinal))
            {
                throw StorageException.AuthenticationRequired("Microsoft credentials changed; reconnect this drive.");
            }

            string refresh = stored?.RefreshToken ?? current.RefreshToken
                ?? throw StorageException.AuthenticationRequired("No Microsoft refresh token is available.");
            OAuthTokenResponse response = await client.RefreshForScopesAsync(refresh, scopes, cancellationToken).ConfigureAwait(false);
            string rotated = response.Token.RefreshToken ?? refresh;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                // A new sign-in may have replaced this session while the network request was in flight.
                if (_identityGeneration != identityGeneration || _token is null
                    || !string.Equals(_token.AccessToken, current.AccessToken, StringComparison.Ordinal))
                {
                    throw StorageException.AuthenticationRequired("Microsoft credentials changed; reconnect this drive.");
                }

                OAuthToken graph = _token with { RefreshToken = rotated };
                _persistPending = !TryPersist(graph);
                _token = graph;
            }

            return response with { Token = response.Token with { RefreshToken = rotated } };
        }
        finally
        {
            _refreshTokenGate.Release();
        }
    }

    /// <summary>
    /// Starts refreshing the access token in the background shortly before each expiry (the refresh lead).
    /// Called once the drive is connected; idempotent.
    /// </summary>
    public void StartProactiveRefresh()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _proactive = true;
            ScheduleLocked();
        }
    }

    /// <summary>
    /// Tells the manager that the network is available again (or the computer resumed). When a background
    /// refresh had failed for a reason that may pass, it is tried again now.
    /// </summary>
    public void NotifyNetworkAvailable()
    {
        lock (_gate)
        {
            if (_disposed || !_waitingForNetwork)
            {
                return;
            }

            _waitingForNetwork = false;
            _noRetryBeforeUtc = DateTimeOffset.MinValue;
            StartBackgroundRefreshLocked();
        }
    }

    /// <summary>Stops the background refresh and waits for a refresh that is running.</summary>
    public async ValueTask DisposeAsync()
    {
        Task? running;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _timer?.Dispose();
            _timer = null;
            NextRefreshUtc = null;
            running = _refresh;
        }

        await _lifetime.CancelAsync().ConfigureAwait(false);
        if (running is not null)
        {
            // Its outcome was delivered to its callers (or reported through RefreshFailed); only its end matters here.
            await running.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        _lifetime.Dispose();
        _refreshTokenGate.Dispose();
    }

    private static bool IsPassing(StorageErrorKind kind) =>
        kind is StorageErrorKind.Offline or StorageErrorKind.Timeout or StorageErrorKind.Transient or StorageErrorKind.Throttled;

    private StorageException NoToken() => _loadFailure is null
        ? new(StorageErrorKind.AuthenticationRequired, $"No tokens of {_options.ServiceName} are stored for this drive; the user has to sign in.")
        : new(StorageErrorKind.Unknown, $"The stored tokens of {_options.ServiceName} cannot be read.", _loadFailure);

    /// <summary>Reads the stored tokens; a store that cannot be read is remembered and asked again on the next use.</summary>
    private void LoadInitialLocked()
    {
        try
        {
            _token = OAuthToken.Load(_secrets);
            _loadFailure = null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.TokenReadFailed(_logger, _options.ServiceName, exception);
            _token = null;
            _loadFailure = exception;
        }
    }

    /// <summary>The tokens in memory, read again first when the last read failed.</summary>
    private OAuthToken? CurrentLocked()
    {
        if (_token is null && _loadFailure is not null)
        {
            LoadInitialLocked();
        }

        return _token;
    }

    /// <summary>The lead before expiry at which the token is refreshed.</summary>
    private TimeSpan EffectiveLeadLocked() =>
        _knownLifetime is { } lifetime && lifetime * 0.75 < _options.RefreshLead ? lifetime * 0.75 : _options.RefreshLead;

    private bool IsDueLocked(OAuthToken token) =>
        token.AccessToken.Length == 0 || token.IsExpired(_clock.GetUtcNow(), EffectiveLeadLocked());

    /// <summary>Whether the access token may still be sent although it is due for refresh.</summary>
    private bool IsUsable(OAuthToken token) =>
        token.AccessToken.Length > 0 && !token.IsExpired(_clock.GetUtcNow(), _options.ExpiryTolerance);

    private Task<OAuthToken> StartRefresh(string? rejectedAccessToken = null)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_refresh is { IsCompleted: false } running)
            {
                return running;
            }

            CancellationToken lifetime = _lifetime.Token;
            Task<OAuthToken> task = Task.Run(() => RunRefreshAsync(rejectedAccessToken, lifetime), CancellationToken.None);
            _refresh = task;

            // Callers may have stopped waiting; the outcome is still observed so that it is never reported as unobserved.
            _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            return task;
        }
    }

    private async Task<OAuthToken> RunRefreshAsync(string? rejectedAccessToken, CancellationToken lifetime)
    {
        await _refreshTokenGate.WaitAsync(lifetime).ConfigureAwait(false);
        try
        {
            OAuthToken? current;
            long identityGeneration;
            lock (_gate)
            {
                current = _token;
                identityGeneration = _identityGeneration;
            }

            // Another connection of the drive may have refreshed (and rotated) already.
            OAuthToken? stored = LoadStored();
            lock (_gate)
            {
                if (_identityGeneration != identityGeneration)
                {
                    return _token ?? throw NoToken();
                }
            }
            if (stored is { AccessToken.Length: > 0 }
                && current is not null
                && !string.Equals(stored.AccessToken, current.AccessToken, StringComparison.Ordinal)
                && !string.Equals(stored.AccessToken, rejectedAccessToken, StringComparison.Ordinal)
                && !stored.IsExpired(_clock.GetUtcNow(), _options.RefreshLead))
            {
                lock (_gate)
                {
                    _token = stored;
                    _knownLifetime = null;
                    ScheduleLocked();
                }

                Log.TokenAdopted(_logger, _options.ServiceName);
                return stored;
            }

            string refreshToken = stored?.RefreshToken ?? current?.RefreshToken ?? throw NoToken();
            bool triedStored = false;
            OAuthTokenResponse response;
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    response = await _refresher.RefreshAsync(refreshToken, lifetime).ConfigureAwait(false);
                    break;
                }
                catch (StorageException exception) when (exception.Kind == StorageErrorKind.AuthenticationRequired && !triedStored)
                {
                    // Rotated by another connection of the drive between our read and our request?
                    triedStored = true;
                    string? newer = LoadStored()?.RefreshToken;
                    if (newer is null || string.Equals(newer, refreshToken, StringComparison.Ordinal))
                    {
                        Log.RefreshFailed(_logger, _options.ServiceName, exception.Kind, exception.ProviderCode);
                        throw;
                    }

                    refreshToken = newer;
                    attempt--;
                }
                catch (StorageException exception) when (IsPassing(exception.Kind) && attempt < _options.RetryDelays.Count
                    && (exception.RetryAfter is null || exception.RetryAfter <= _options.MaxRetryAfter))
                {
                    TimeSpan delay = exception.RetryAfter is { } asked && asked > _options.RetryDelays[attempt] ? asked : _options.RetryDelays[attempt];
                    Log.RefreshRetry(_logger, _options.ServiceName, exception.Kind, delay.TotalSeconds);
                    await Task.Delay(delay, _clock, lifetime).ConfigureAwait(false);
                }
                catch (StorageException exception)
                {
                    Log.RefreshFailed(_logger, _options.ServiceName, exception.Kind, exception.ProviderCode);
                    throw;
                }
            }

            OAuthToken next = response.Token with
            {
                RefreshToken = response.Token.RefreshToken ?? refreshToken,
                Scope = response.Token.Scope ?? current?.Scope,
                IdToken = response.Token.IdToken ?? current?.IdToken,
                Subject = response.Token.Subject ?? current?.Subject,
            };

            lock (_gate)
            {
                if (_identityGeneration != identityGeneration)
                {
                    return _token ?? throw NoToken();
                }

                bool persisted = TryPersist(next);
                _token = next;
                _knownLifetime = response.Lifetime;
                _persistPending = !persisted;
                _noRetryBeforeUtc = DateTimeOffset.MinValue;
                ScheduleLocked(justRefreshed: true);
                _refreshCount++;
            }

            Log.TokenRefreshed(_logger, _options.ServiceName, (long?)response.Lifetime?.TotalSeconds, response.RefreshTokenRotated);
            return next;
        }
        finally
        {
            _refreshTokenGate.Release();
        }
    }

    /// <summary>
    /// Reads what other connections of the drive may have stored. A store that cannot be read is no reason to
    /// fail the refresh: the tokens in memory are used and the failure is logged.
    /// </summary>
    private OAuthToken? LoadStored()
    {
        try
        {
            return OAuthToken.Load(_secrets);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.TokenReadFailed(_logger, _options.ServiceName, exception);
            return null;
        }
    }

    private bool TryPersist(OAuthToken token)
    {
        try
        {
            token.Save(_secrets);
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The new token stays in memory (the old refresh token may already be invalid after rotation) and is stored again on the next use.
            Log.TokenPersistFailed(_logger, _options.ServiceName, exception);
            return false;
        }
    }

    private void PersistPendingLocked()
    {
        if (_persistPending && _token is { } token)
        {
            _persistPending = !TryPersist(token);
        }
    }

    private void ScheduleLocked(bool justRefreshed = false)
    {
        _timer?.Dispose();
        _timer = null;
        NextRefreshUtc = null;
        if (!_proactive || _disposed || _token is not { RefreshToken: not null, ExpiresUtc: { } expires })
        {
            return;
        }

        DateTimeOffset now = _clock.GetUtcNow();
        TimeSpan due = expires - EffectiveLeadLocked() - now;
        if (due < _options.MinimumRefreshInterval && justRefreshed)
        {
            due = _options.MinimumRefreshInterval;
        }
        else if (due < TimeSpan.Zero)
        {
            due = TimeSpan.Zero;
        }

        NextRefreshUtc = now + due;
        _timer = _clock.CreateTimer(static state => ((OAuthTokenManager)state!).OnTimer(), this, due, Timeout.InfiniteTimeSpan);
        Log.RefreshScheduled(_logger, _options.ServiceName, due.TotalSeconds);
    }

    private void OnTimer()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            // The timer that fired is spent; a successful refresh schedules the next one.
            _timer?.Dispose();
            _timer = null;
            NextRefreshUtc = null;
            StartBackgroundRefreshLocked();
        }
    }

    /// <summary>Starts one refresh in the background unless one is already running there.</summary>
    private void StartBackgroundRefreshLocked()
    {
        if (_backgroundRunning || _disposed)
        {
            return;
        }

        _backgroundRunning = true;
        CancellationToken lifetime = _lifetime.Token;
        _ = Task.Run(() => RefreshInBackgroundAsync(lifetime), CancellationToken.None);
    }

    private async Task RefreshInBackgroundAsync(CancellationToken lifetime)
    {
        StorageError error;
        try
        {
            await RefreshAsync(force: false, lifetime).ConfigureAwait(false);
            lock (_gate)
            {
                _backgroundRunning = false;

                // A refresh reschedules itself; a token that was not due yet needs its timer again.
                if (!_disposed && _timer is null)
                {
                    ScheduleLocked(justRefreshed: true);
                }
            }

            return;
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException
            && (lifetime.IsCancellationRequested || Volatile.Read(ref _disposed)))
        {
            // The manager is being disposed; the background refresh ends with it.
            lock (_gate)
            {
                _backgroundRunning = false;
            }

            return;
        }
        catch (StorageException exception)
        {
            error = exception.ToError();
            lock (_gate)
            {
                _backgroundRunning = false;
                bool passing = IsPassing(exception.Kind);
                _waitingForNetwork = passing;

                // A failure that may pass is tried again after the back-off (or when the network returns); any other
                // one only when the token has expired, a session refresh is forced or the user signs in again.
                _noRetryBeforeUtc = passing ? _clock.GetUtcNow() + _options.FailureBackoff : DateTimeOffset.MaxValue;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.RefreshFailed(_logger, _options.ServiceName, StorageErrorKind.Unknown, exception.GetType().Name);
            error = StorageError.FromException(exception);
            lock (_gate)
            {
                _backgroundRunning = false;
                _noRetryBeforeUtc = _clock.GetUtcNow() + _options.FailureBackoff;
            }
        }

        try
        {
            RefreshFailed?.Invoke(this, new OAuthRefreshFailedEventArgs(error));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.RefreshFailedHandlerError(_logger, _options.ServiceName, exception);
        }
    }
}
