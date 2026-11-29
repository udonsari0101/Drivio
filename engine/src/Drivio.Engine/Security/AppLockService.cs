using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Engine;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Engine.Platform;
using Drivio.Engine.Settings;

namespace Drivio.Engine.Security;

/// <summary>The collaborators and tunables of <see cref="AppLockService"/>.</summary>
public sealed record AppLockServiceOptions
{
    /// <summary>The longest pause between two looks at the idle time: 5 seconds, as the lock contract asks.</summary>
    public static readonly TimeSpan MaxIdlePollInterval = TimeSpan.FromSeconds(5);

    /// <summary>The clock: waiting times, idle polling, lock times. Default <see cref="TimeProvider.System"/>.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>The answer to wrong PINs. Default <see cref="PinRetryPolicy.Default"/> (5 free attempts, then 30 seconds doubling to 15 minutes).</summary>
    public PinRetryPolicy RetryPolicy { get; init; } = PinRetryPolicy.Default;

    /// <summary>The iteration count new PIN verifiers are derived with. Default <see cref="PinVerifier.DefaultIterations"/>; never below <see cref="PinVerifier.MinIterations"/>.</summary>
    public int PinIterations { get; init; } = PinVerifier.DefaultIterations;

    /// <summary>How often the idle time is looked at while unlocked. Default and upper bound <see cref="MaxIdlePollInterval"/>.</summary>
    public TimeSpan IdlePollInterval { get; init; } = MaxIdlePollInterval;

    /// <summary>Disconnects and reconnects drives for the lock; <see langword="null"/> when there are no drives to manage (locking then never disconnects).</summary>
    public IAppLockDriveController? Drives { get; init; }

    /// <summary>Where notices go (<see cref="EngineNoticeKind.AppLockedOnIdle"/>); <see langword="null"/> drops them.</summary>
    public IEngineNoticeSink? Notices { get; init; }
}

/// <summary>
/// The application lock of the engine (<see cref="IAppLockService"/>): PIN set, change and removal, lock and
/// unlock, the waiting times after wrong PINs, the idle lock with optional disconnect, and "connect after
/// unlock".
/// </summary>
/// <remarks>
/// <para><b>Storage.</b> Only a verifier of the PIN exists (<see cref="PinVerifier"/>: PBKDF2-HMAC-SHA256,
/// random salt), kept with the lock's persisted state (<see cref="AppLockRecord"/>: failure counter, waiting
/// time, "was locked", drives to connect) in the application scope of the secret store, which protects
/// both for the Windows user. <see cref="LockSettings.Enabled"/> follows the PIN: it is switched through
/// <see cref="SettingsService"/> by <see cref="SetPinAsync"/> and <see cref="RemovePinAsync"/> only.</para>
/// <para><b>Enforcement.</b> The service attaches itself to the settings service, which then refuses
/// changes while locked; the other services of the engine ask <see cref="AppLockExtensions.IsAllowed"/>.</para>
/// <para><b>Start.</b> <see cref="InitializeAsync"/> reads verifier and record and decides the start state
/// with <see cref="AppLockPolicy.GetStartState"/>; the engine then asks <see cref="TryDeferConnectionsAsync"/>
/// for the drives that would connect at start.</para>
/// <para><b>Threading.</b> Thread-safe; calls are serialised. <see cref="IAppLock.Changed"/> is raised after
/// the new status is in force, on the thread that made the change (a timer thread for elapsed waiting times
/// and the idle lock). Handler exceptions are logged.</para>
/// </remarks>
public sealed class AppLockService : IAppLockService, IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.General);

    private readonly ISecretStore _secrets;
    private readonly SettingsService _settings;
    private readonly IIdleTimeSource _idleTime;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly PinRetryPolicy _policy;
    private readonly int _iterations;
    private readonly TimeSpan _idlePollInterval;
    private readonly IAppLockDriveController? _drives;
    private readonly IEngineNoticeSink _notices;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _timerSync = new();

    private volatile AppLockStatus _status = AppLockStatus.Disabled;
    private volatile AppLockState _state = AppLockState.Disabled;
    private LockReason? _reason;
    private DateTimeOffset? _lockedSince;
    private int _failedAttempts;
    private DateTimeOffset? _retryAllowedAt;
    private List<Guid> _drivesToConnect = [];
    private PinVerifier? _verifier;
    private ITimer? _idleTimer;
    private ITimer? _retryTimer;
    private int _idleLockRunning;
    private bool _disposed;

    /// <summary>Creates the lock and attaches it to the settings service. The lock is disabled until <see cref="InitializeAsync"/> has run.</summary>
    /// <param name="secrets">The secret store that keeps verifier and record; must not be <see langword="null"/>.</param>
    /// <param name="settings">The settings service; must not be <see langword="null"/>.</param>
    /// <param name="idleTime">The idle time of the user's session; must not be <see langword="null"/>.</param>
    /// <param name="loggerFactory">The logger factory; must not be <see langword="null"/>.</param>
    /// <param name="options">Collaborators and tunables; <see langword="null"/> for the defaults.</param>
    /// <exception cref="InvalidOperationException">Another lock is attached to the settings service already.</exception>
    public AppLockService(
        ISecretStore secrets, SettingsService settings, IIdleTimeSource idleTime, ILoggerFactory loggerFactory, AppLockServiceOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(idleTime);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        options ??= new AppLockServiceOptions();

        _secrets = secrets;
        _settings = settings;
        _idleTime = idleTime;
        _logger = loggerFactory.CreateLogger<AppLockService>();
        _time = options.TimeProvider ?? TimeProvider.System;
        _policy = options.RetryPolicy ?? PinRetryPolicy.Default;
        _iterations = Math.Max(PinVerifier.MinIterations, options.PinIterations);
        _idlePollInterval = options.IdlePollInterval > TimeSpan.Zero && options.IdlePollInterval <= AppLockServiceOptions.MaxIdlePollInterval
            ? options.IdlePollInterval
            : AppLockServiceOptions.MaxIdlePollInterval;
        _drives = options.Drives;
        _notices = options.Notices ?? NullEngineNoticeSink.Instance;

        _settings.Changed += OnSettingsChanged;
        _settings.AttachLock(this);
    }

    /// <inheritdoc />
    public event EventHandler<AppLockChangedEventArgs>? Changed;

    /// <inheritdoc />
    public AppLockStatus Status => _status;

    /// <summary>
    /// Reads the PIN verifier and the persisted lock record and puts the start state in force: locked when
    /// "lock at start" is on or the application was locked when it stopped, locked out while a waiting time
    /// from before the restart still runs. A lock that is switched on without a usable verifier is switched
    /// off. Call after <see cref="SettingsService.InitializeAsync"/>.
    /// </summary>
    /// <param name="cancellationToken">Cancels the call before anything changed.</param>
    /// <returns>The status in force.</returns>
    public async ValueTask<AppLockStatus> InitializeAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _verifier = ReadVerifier();
            AppLockRecord? record = ReadRecord();
            AppSettings settings = _settings.EffectiveSettings;
            if (settings.Lock.Enabled && _verifier is null)
            {
                _logger.LogWarning("The application lock was switched on without a usable PIN verifier; it is switched off.");
                SettingsUpdateResult repaired = await _settings.SetLockEnabledAsync(false, cancellationToken).ConfigureAwait(false);
                if (!repaired.Succeeded)
                {
                    _logger.LogWarning("The lock setting could not be corrected ({Outcome}).", repaired.Outcome);
                }

                settings = _settings.EffectiveSettings;
            }

            DateTimeOffset now = _time.GetUtcNow();
            AppLockState state = AppLockPolicy.GetStartState(settings.Lock, _verifier is not null, record, now);
            if (state == AppLockState.Disabled)
            {
                ResetFields();
                if (record is not null && _verifier is null)
                {
                    TryDeleteSecrets(AppSecretKeys.LockState);
                }
            }
            else
            {
                _failedAttempts = Math.Max(0, record?.FailedAttempts ?? 0);
                _retryAllowedAt = record?.RetryAllowedAtUtc is { } retryAt && retryAt > now ? retryAt : null;
                _drivesToConnect = [.. (record?.DrivesToConnect ?? []).Distinct()];
                _state = state;
                if (IsLockedState(state))
                {
                    _reason = LockReason.Startup;
                    _lockedSince = now;
                }

                TryPersistRecord();
            }

            ScheduleRetryTimer();
            UpdateIdleTimer();
            Publish();
            _logger.LogInformation("The application lock starts {State}.", state);
            return _status;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public ValueTask<AppLockStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_status);
    }

    /// <summary>
    /// Holds drives back until the next unlock, when the application is locked and "connect after unlock" is
    /// on: the engine calls it at start with the drives that would connect at program start.
    /// </summary>
    /// <param name="driveIds">The drives; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the wait for a running lock operation.</param>
    /// <returns><see langword="true"/> when the drives are remembered and must not be connected now; <see langword="false"/> when they connect as usual.</returns>
    public async ValueTask<bool> TryDeferConnectionsAsync(IReadOnlyList<Guid> driveIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(driveIds);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsLockedState(_state) || !_settings.EffectiveSettings.Lock.ConnectAfterUnlock)
            {
                return false;
            }

            AddDrivesToConnect(driveIds);
            TryPersistRecord();
            Publish();
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<PinChangeResult> SetPinAsync(string newPin, bool lockNow, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(newPin);
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_state != AppLockState.Disabled)
            {
                return PinResult(PinChangeOutcome.AlreadySet);
            }

            PinProblem problem = PinPolicy.Check(newPin);
            if (problem != PinProblem.None)
            {
                return new PinChangeResult { Outcome = PinChangeOutcome.InvalidNewPin, Problem = problem };
            }

            PinVerifier verifier = await Task.Run(() => PinHasher.Create(newPin, _iterations, _time.GetUtcNow()), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            var record = new AppLockRecord { WasLocked = lockNow };
            if (!TryWriteSecrets(verifier, record))
            {
                return PinResult(PinChangeOutcome.StoreFailed);
            }

            SettingsUpdateResult enabled = await _settings.SetLockEnabledAsync(true, CancellationToken.None).ConfigureAwait(false);
            if (!enabled.Succeeded)
            {
                _logger.LogError("The lock could not be switched on in the settings ({Outcome}); the new PIN is withdrawn.", enabled.Outcome);
                TryDeleteSecrets(AppSecretKeys.LockPinVerifier, AppSecretKeys.LockState);
                return PinResult(PinChangeOutcome.StoreFailed);
            }

            ResetFields();
            _verifier = verifier;
            DateTimeOffset now = _time.GetUtcNow();
            if (lockNow)
            {
                _state = AppLockState.Locked;
                _reason = LockReason.PinSet;
                _lockedSince = now;
            }
            else
            {
                _state = AppLockState.Unlocked;
            }

            UpdateIdleTimer();
            Publish();
            _logger.LogInformation("A PIN was set; the application lock is on.");
            return PinResult(PinChangeOutcome.Changed);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<PinChangeResult> ChangePinAsync(string currentPin, string newPin, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(currentPin);
        ArgumentNullException.ThrowIfNull(newPin);
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_state == AppLockState.Disabled || _verifier is null)
            {
                return PinResult(PinChangeOutcome.NotSet);
            }

            if (IsLockedState(_state))
            {
                return PinResult(PinChangeOutcome.Locked);
            }

            if (GetRetryAfter() is { } wait)
            {
                return new PinChangeResult { Outcome = PinChangeOutcome.LockedOut, RetryAfter = wait };
            }

            PinProblem problem = PinPolicy.Check(newPin);
            if (problem != PinProblem.None)
            {
                return new PinChangeResult { Outcome = PinChangeOutcome.InvalidNewPin, Problem = problem };
            }

            if (!await CheckPinAsync(currentPin, cancellationToken).ConfigureAwait(false))
            {
                TimeSpan? retryAfter = RegisterFailure();
                return new PinChangeResult { Outcome = PinChangeOutcome.WrongCurrentPin, RetryAfter = retryAfter };
            }

            PinVerifier verifier = await Task.Run(() => PinHasher.Create(newPin, _iterations, _time.GetUtcNow()), CancellationToken.None).ConfigureAwait(false);
            int previousFailures = _failedAttempts;
            _failedAttempts = 0;
            _retryAllowedAt = null;
            if (!TryWriteSecrets(verifier, BuildRecord()))
            {
                _failedAttempts = previousFailures;
                return PinResult(PinChangeOutcome.StoreFailed);
            }

            _verifier = verifier;
            ScheduleRetryTimer();
            Publish();
            _logger.LogInformation("The PIN was changed.");
            return PinResult(PinChangeOutcome.Changed);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<PinChangeResult> RemovePinAsync(string currentPin, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(currentPin);
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_state == AppLockState.Disabled || _verifier is null)
            {
                return PinResult(PinChangeOutcome.NotSet);
            }

            if (IsLockedState(_state))
            {
                return PinResult(PinChangeOutcome.Locked);
            }

            if (GetRetryAfter() is { } wait)
            {
                return new PinChangeResult { Outcome = PinChangeOutcome.LockedOut, RetryAfter = wait };
            }

            if (!await CheckPinAsync(currentPin, cancellationToken).ConfigureAwait(false))
            {
                TimeSpan? retryAfter = RegisterFailure();
                return new PinChangeResult { Outcome = PinChangeOutcome.WrongCurrentPin, RetryAfter = retryAfter };
            }

            PinVerifier verifier = _verifier;
            AppLockRecord record = BuildRecord();
            if (!TryDeleteSecrets(AppSecretKeys.LockPinVerifier, AppSecretKeys.LockState))
            {
                return PinResult(PinChangeOutcome.StoreFailed);
            }

            SettingsUpdateResult disabled = await _settings.SetLockEnabledAsync(false, CancellationToken.None).ConfigureAwait(false);
            if (!disabled.Succeeded)
            {
                _logger.LogError("The lock could not be switched off in the settings ({Outcome}); the PIN stays.", disabled.Outcome);
                TryWriteSecrets(verifier, record);
                return PinResult(PinChangeOutcome.StoreFailed);
            }

            ResetFields();
            UpdateIdleTimer();
            ScheduleRetryTimer();
            Publish();
            _logger.LogInformation("The PIN was removed; the application lock is off.");
            return PinResult(PinChangeOutcome.Changed);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<PinVerificationResult> VerifyPinAsync(string pin, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pin);
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_state == AppLockState.Disabled || _verifier is null)
            {
                return new PinVerificationResult { Outcome = PinVerificationOutcome.NotSet };
            }

            if (GetRetryAfter() is { } wait)
            {
                return VerificationResult(PinVerificationOutcome.LockedOut, wait);
            }

            if (!await CheckPinAsync(pin, cancellationToken).ConfigureAwait(false))
            {
                TimeSpan? retryAfter = RegisterFailure();
                return VerificationResult(PinVerificationOutcome.Wrong, retryAfter);
            }

            ResetFailures();
            return VerificationResult(PinVerificationOutcome.Correct, null);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<AppLockResult> LockAsync(AppLockRequest? request, CancellationToken cancellationToken)
    {
        request ??= new AppLockRequest();
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_state == AppLockState.Disabled)
            {
                return new AppLockResult { Outcome = AppLockOutcome.NotEnabled };
            }

            if (IsLockedState(_state))
            {
                return new AppLockResult { Outcome = AppLockOutcome.AlreadyLocked };
            }

            _state = GetRetryAfter() is null ? AppLockState.Locked : AppLockState.LockedOut;
            _reason = request.Reason;
            _lockedSince = _time.GetUtcNow();
            TryPersistRecord();
            UpdateIdleTimer();
            Publish();
            _logger.LogInformation("The application was locked ({Reason}).", request.Reason);

            LockSettings settings = _settings.EffectiveSettings.Lock;
            if (!AppLockPolicy.ShouldDisconnect(settings, request) || _drives is null)
            {
                return new AppLockResult { Outcome = AppLockOutcome.Locked };
            }

            LockDisconnectResult disconnected;
            try
            {
                disconnected = await _drives.DisconnectForLockAsync(cancellationToken).ConfigureAwait(false) ?? LockDisconnectResult.None;
            }
            catch (OperationCanceledException)
            {
                _logger.LogInformation("The wait for the disconnects of the lock was cancelled; the application stays locked.");
                return new AppLockResult { Outcome = AppLockOutcome.Locked };
            }

            if (settings.ConnectAfterUnlock && disconnected.Disconnected.Count > 0)
            {
                AddDrivesToConnect(disconnected.Disconnected);
                TryPersistRecord();
                Publish();
            }

            _logger.LogInformation(
                "The lock disconnected {Disconnected} drives; {Remaining} stay connected.", disconnected.Disconnected.Count, disconnected.StillConnected.Count);
            return new AppLockResult
            {
                Outcome = AppLockOutcome.Locked,
                DisconnectedDrives = disconnected.Disconnected,
                DrivesStillConnected = disconnected.StillConnected,
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<UnlockResult> UnlockAsync(string pin, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pin);
        cancellationToken.ThrowIfCancellationRequested();
        List<Guid>? toConnect = null;
        UnlockResult result;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_state == AppLockState.Disabled || _verifier is null)
            {
                return UnlockOutcomeResult(UnlockOutcome.NotEnabled, null);
            }

            if (!IsLockedState(_state))
            {
                return UnlockOutcomeResult(UnlockOutcome.NotLocked, null);
            }

            if (GetRetryAfter() is { } wait)
            {
                return UnlockOutcomeResult(UnlockOutcome.LockedOut, wait);
            }

            if (_state == AppLockState.LockedOut)
            {
                // The waiting time is over although its timer has not run yet.
                _state = AppLockState.Locked;
                _retryAllowedAt = null;
                Publish();
            }

            if (PinPolicy.Check(pin) != PinProblem.None)
            {
                // Typed while entering: not an attempt.
                return UnlockOutcomeResult(UnlockOutcome.WrongPin, null);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!await CheckPinAsync(pin, cancellationToken).ConfigureAwait(false))
            {
                TimeSpan? retryAfter = RegisterFailure();
                return UnlockOutcomeResult(UnlockOutcome.WrongPin, retryAfter);
            }

            bool connectAfterUnlock = _settings.EffectiveSettings.Lock.ConnectAfterUnlock;
            if (connectAfterUnlock && _drivesToConnect.Count > 0 && _drives is not null)
            {
                toConnect = [.. _drivesToConnect];
            }

            _failedAttempts = 0;
            _retryAllowedAt = null;
            _drivesToConnect = [];
            _state = AppLockState.Unlocked;
            _reason = null;
            _lockedSince = null;
            TryPersistRecord();
            ScheduleRetryTimer();
            UpdateIdleTimer();
            Publish();
            _logger.LogInformation("The application was unlocked.");
            result = new UnlockResult
            {
                Outcome = UnlockOutcome.Unlocked,
                FailedAttempts = 0,
                RemainingFreeAttempts = _policy.GetRemainingFreeAttempts(0),
                ConnectingDrives = toConnect ?? [],
            };
        }
        finally
        {
            _gate.Release();
        }

        if (toConnect is not null)
        {
            try
            {
                _drives!.ConnectAfterUnlock(toConnect);
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "The drives to connect after the unlock could not be started.");
            }
        }

        return result;
    }

    /// <summary>Stops the timers and detaches from the settings service's events.</summary>
    /// <returns>A completed task.</returns>
    public ValueTask DisposeAsync()
    {
        lock (_timerSync)
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }

            _disposed = true;
            _idleTimer?.Dispose();
            _idleTimer = null;
            _retryTimer?.Dispose();
            _retryTimer = null;
        }

        _settings.Changed -= OnSettingsChanged;
        return ValueTask.CompletedTask;
    }

    private static bool IsLockedState(AppLockState state) => state is AppLockState.Locked or AppLockState.LockedOut;

    private async ValueTask<bool> CheckPinAsync(string pin, CancellationToken cancellationToken)
    {
        PinVerifier verifier = _verifier!;
        return await Task.Run(() => PinHasher.Verify(pin, verifier), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Counts a wrong PIN and starts the waiting time the policy asks for. The gate is held.</summary>
    private TimeSpan? RegisterFailure()
    {
        _failedAttempts++;
        TimeSpan delay = _policy.GetDelay(_failedAttempts);
        TimeSpan? retryAfter = null;
        if (delay > TimeSpan.Zero)
        {
            _retryAllowedAt = _time.GetUtcNow() + delay;
            retryAfter = delay;
            if (IsLockedState(_state))
            {
                _state = AppLockState.LockedOut;
            }

            ScheduleRetryTimer();
        }

        TryPersistRecord();
        Publish();
        _logger.LogWarning(
            "A wrong PIN was entered ({Count} in a row); PIN entry is refused for {Seconds} s.",
            _failedAttempts,
            delay.TotalSeconds.ToString("0", CultureInfo.InvariantCulture));
        return retryAfter;
    }

    private void ResetFailures()
    {
        if (_failedAttempts == 0 && _retryAllowedAt is null)
        {
            return;
        }

        _failedAttempts = 0;
        _retryAllowedAt = null;
        ScheduleRetryTimer();
        TryPersistRecord();
        Publish();
    }

    /// <summary>The time left of a running waiting time; <see langword="null"/> when PIN entry is allowed.</summary>
    private TimeSpan? GetRetryAfter()
    {
        if (_retryAllowedAt is not { } at)
        {
            return null;
        }

        TimeSpan left = at - _time.GetUtcNow();
        return left > TimeSpan.Zero ? left : null;
    }

    private void ResetFields()
    {
        _state = AppLockState.Disabled;
        _reason = null;
        _lockedSince = null;
        _failedAttempts = 0;
        _retryAllowedAt = null;
        _drivesToConnect = [];
        _verifier = null;
    }

    private void AddDrivesToConnect(IEnumerable<Guid> driveIds)
    {
        foreach (Guid id in driveIds)
        {
            if (id != Guid.Empty && !_drivesToConnect.Contains(id))
            {
                _drivesToConnect.Add(id);
            }
        }
    }

    private AppLockRecord BuildRecord() => new()
    {
        FailedAttempts = _failedAttempts,
        RetryAllowedAtUtc = _retryAllowedAt,
        WasLocked = IsLockedState(_state),
        DrivesToConnect = [.. _drivesToConnect],
    };

    private bool TryPersistRecord()
    {
        if (_state == AppLockState.Disabled)
        {
            return true;
        }

        try
        {
            _secrets.Set(SecretScope.Application, AppSecretKeys.LockState, JsonSerializer.Serialize(BuildRecord(), Json));
            return true;
        }
        catch (SecretStoreException exception)
        {
            _logger.LogError("The lock's state could not be stored ({Kind}); it holds until the application stops.", exception.Kind);
            return false;
        }
    }

    private bool TryWriteSecrets(PinVerifier verifier, AppLockRecord record)
    {
        try
        {
            _secrets.SetMany(SecretScope.Application, new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [AppSecretKeys.LockPinVerifier] = JsonSerializer.Serialize(verifier, Json),
                [AppSecretKeys.LockState] = JsonSerializer.Serialize(record, Json),
            });
            return true;
        }
        catch (SecretStoreException exception)
        {
            _logger.LogError("The PIN verifier could not be stored ({Kind}).", exception.Kind);
            return false;
        }
    }

    private bool TryDeleteSecrets(params string[] keys)
    {
        var removals = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (string key in keys)
        {
            removals[key] = null;
        }

        try
        {
            _secrets.SetMany(SecretScope.Application, removals);
            return true;
        }
        catch (SecretStoreException exception)
        {
            _logger.LogError("The lock's entries could not be removed from the secret store ({Kind}).", exception.Kind);
            return false;
        }
    }

    private PinVerifier? ReadVerifier()
    {
        string? json;
        try
        {
            json = _secrets.Get(SecretScope.Application, AppSecretKeys.LockPinVerifier);
        }
        catch (SecretStoreException exception)
        {
            _logger.LogError("The PIN verifier cannot be read ({Kind}); the lock is treated as switched off.", exception.Kind);
            return null;
        }

        if (json is null)
        {
            return null;
        }

        try
        {
            PinVerifier? verifier = JsonSerializer.Deserialize<PinVerifier>(json, Json);
            if (PinHasher.IsUsable(verifier))
            {
                return verifier;
            }
        }
        catch (JsonException)
        {
            // Reported below.
        }

        _logger.LogError("The stored PIN verifier is damaged; the lock is treated as switched off.");
        return null;
    }

    private AppLockRecord? ReadRecord()
    {
        try
        {
            string? json = _secrets.Get(SecretScope.Application, AppSecretKeys.LockState);
            return json is null ? null : JsonSerializer.Deserialize<AppLockRecord>(json, Json);
        }
        catch (Exception exception) when (exception is SecretStoreException or JsonException)
        {
            _logger.LogWarning("The lock's stored state cannot be read; it starts afresh.");
            return null;
        }
    }

    private void Publish()
    {
        AppLockStatus previous = _status;
        AppLockStatus next = BuildStatus();
        if (StatusEquals(previous, next))
        {
            return;
        }

        _status = next;
        EventHandler<AppLockChangedEventArgs>? handler = Changed;
        if (handler is null)
        {
            return;
        }

        var args = new AppLockChangedEventArgs(previous, next);
        foreach (Delegate single in handler.GetInvocationList())
        {
            try
            {
                ((EventHandler<AppLockChangedEventArgs>)single)(this, args);
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "A handler of the lock's change event failed.");
            }
        }
    }

    private AppLockStatus BuildStatus()
    {
        AppLockState state = _state;
        if (state == AppLockState.Disabled)
        {
            return AppLockStatus.Disabled;
        }

        bool locked = IsLockedState(state);
        bool connectAfterUnlock = _settings.EffectiveSettings.Lock.ConnectAfterUnlock;
        return new AppLockStatus
        {
            State = state,
            Reason = locked ? _reason : null,
            LockedSinceUtc = locked ? _lockedSince : null,
            FailedAttempts = _failedAttempts,
            RemainingFreeAttempts = _policy.GetRemainingFreeAttempts(_failedAttempts),
            RetryAllowedAtUtc = state == AppLockState.LockedOut ? _retryAllowedAt : null,
            DrivesToConnect = connectAfterUnlock ? [.. _drivesToConnect] : [],
        };
    }

    private static bool StatusEquals(AppLockStatus x, AppLockStatus y) =>
        x.State == y.State
        && x.Reason == y.Reason
        && x.LockedSinceUtc == y.LockedSinceUtc
        && x.FailedAttempts == y.FailedAttempts
        && x.RemainingFreeAttempts == y.RemainingFreeAttempts
        && x.RetryAllowedAtUtc == y.RetryAllowedAtUtc
        && x.DrivesToConnect.SequenceEqual(y.DrivesToConnect);

    private static PinChangeResult PinResult(PinChangeOutcome outcome) => new() { Outcome = outcome };

    private PinVerificationResult VerificationResult(PinVerificationOutcome outcome, TimeSpan? retryAfter) => new()
    {
        Outcome = outcome,
        FailedAttempts = _failedAttempts,
        RemainingFreeAttempts = _policy.GetRemainingFreeAttempts(_failedAttempts),
        RetryAfter = retryAfter,
    };

    private UnlockResult UnlockOutcomeResult(UnlockOutcome outcome, TimeSpan? retryAfter) => new()
    {
        Outcome = outcome,
        FailedAttempts = _failedAttempts,
        RemainingFreeAttempts = _policy.GetRemainingFreeAttempts(_failedAttempts),
        RetryAfter = retryAfter,
    };

    private void ScheduleRetryTimer()
    {
        lock (_timerSync)
        {
            _retryTimer?.Dispose();
            _retryTimer = null;
            if (_disposed || _retryAllowedAt is not { } at)
            {
                return;
            }

            TimeSpan due = at - _time.GetUtcNow();
            _retryTimer = _time.CreateTimer(
                static state => _ = ((AppLockService)state!).OnRetryElapsedAsync(), this, due > TimeSpan.Zero ? due : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }

    private async Task OnRetryElapsedAsync()
    {
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (_retryAllowedAt is not { } at)
            {
                return;
            }

            if (at > _time.GetUtcNow())
            {
                ScheduleRetryTimer();
                return;
            }

            _retryAllowedAt = null;
            if (_state == AppLockState.LockedOut)
            {
                _state = AppLockState.Locked;
            }

            TryPersistRecord();
            Publish();
            _logger.LogInformation("The waiting time after wrong PINs is over.");
        }
        finally
        {
            _gate.Release();
        }
    }

    private void UpdateIdleTimer()
    {
        lock (_timerSync)
        {
            bool wanted = !_disposed && _state == AppLockState.Unlocked;
            if (wanted && _idleTimer is null)
            {
                _idleTimer = _time.CreateTimer(static state => ((AppLockService)state!).OnIdleTick(), this, _idlePollInterval, _idlePollInterval);
            }
            else if (!wanted && _idleTimer is not null)
            {
                _idleTimer.Dispose();
                _idleTimer = null;
            }
        }
    }

    private void OnIdleTick()
    {
        if (_state != AppLockState.Unlocked || Volatile.Read(ref _idleLockRunning) != 0)
        {
            return;
        }

        IdleLockAction action;
        try
        {
            action = AppLockPolicy.EvaluateIdle(_settings.EffectiveSettings.Lock, AppLockState.Unlocked, _idleTime.GetIdleTime());
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "The idle time could not be read.");
            return;
        }

        if (action == IdleLockAction.None || Interlocked.Exchange(ref _idleLockRunning, 1) != 0)
        {
            return;
        }

        _ = RunIdleLockAsync();
    }

    private async Task RunIdleLockAsync()
    {
        try
        {
            AppLockResult result = await LockAsync(new AppLockRequest { Reason = LockReason.Idle }, CancellationToken.None).ConfigureAwait(false);
            if (result.Outcome == AppLockOutcome.Locked)
            {
                _notices.Raise(EngineNoticeRequest.Create(
                    EngineNoticeKind.AppLockedOnIdle,
                    ("disconnected.drives", result.DisconnectedDrives.Count.ToString(CultureInfo.InvariantCulture))));
            }
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "The idle lock failed.");
        }
        finally
        {
            Volatile.Write(ref _idleLockRunning, 0);
        }
    }

    private void OnSettingsChanged(object? sender, AppSettingsChangedEventArgs e)
    {
        if ((e.ChangedSections & SettingsSections.Lock) != 0)
        {
            _ = RepublishAsync();
        }
    }

    /// <summary>The list of drives to connect depends on a lock option: tell the clients when it changed.</summary>
    private async Task RepublishAsync()
    {
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            Publish();
        }
        finally
        {
            _gate.Release();
        }
    }
}
