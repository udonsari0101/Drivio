using System.Security.Cryptography;
using System.Text;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Security;
using Drivio.Core.Settings;

namespace Drivio.Testing.Engine;

public sealed partial class FakeDrivioEngine
{
    /// <summary>The application lock: PIN, lock, unlock, waiting times after wrong PINs.</summary>
    internal sealed class LockService : IAppLockService, IDisposable
    {
        private readonly FakeDrivioEngine _engine;
        private string? _pinHash;
        private AppLockStatus _status;
        private ITimer? _lockoutTimer;

        public LockService(FakeDrivioEngine engine, string? pin)
        {
            _engine = engine;
            _pinHash = pin is null ? null : Hash(pin);
            bool lockAtStart = (engine.Options.Settings ?? AppSettings.Default).Lock.LockAtStart;
            _status = pin is null
                ? AppLockStatus.Disabled
                : new AppLockStatus
                {
                    State = lockAtStart ? AppLockState.Locked : AppLockState.Unlocked,
                    Reason = lockAtStart ? LockReason.Startup : null,
                    LockedSinceUtc = lockAtStart ? engine.Clock.GetUtcNow() : null,
                    RemainingFreeAttempts = PinRetryPolicy.Default.GetRemainingFreeAttempts(0),
                };
        }

        public event EventHandler<AppLockChangedEventArgs>? Changed;

        public AppLockStatus Status
        {
            get
            {
                lock (_engine.Gate)
                {
                    Refresh();
                    return _status;
                }
            }
        }

        internal AppLockState CurrentState => Status.State;

        public ValueTask<AppLockStatus> GetStatusAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Status);
        }

        public async ValueTask<PinChangeResult> SetPinAsync(string newPin, bool lockNow, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(newPin);
            cancellationToken.ThrowIfCancellationRequested();
            lock (_engine.Gate)
            {
                if (_pinHash is not null)
                {
                    return new PinChangeResult { Outcome = PinChangeOutcome.AlreadySet };
                }

                if (PinPolicy.Check(newPin) is var problem && problem != PinProblem.None)
                {
                    return new PinChangeResult { Outcome = PinChangeOutcome.InvalidNewPin, Problem = problem };
                }
            }

            if (!StoreVerifier(Hash(newPin)) || !await _engine.SettingsImpl.SetLockEnabledAsync(true).ConfigureAwait(false))
            {
                return new PinChangeResult { Outcome = PinChangeOutcome.StoreFailed };
            }

            lock (_engine.Gate)
            {
                _pinHash = Hash(newPin);
                SetStatus(new AppLockStatus
                {
                    State = lockNow ? AppLockState.Locked : AppLockState.Unlocked,
                    Reason = lockNow ? LockReason.PinSet : null,
                    LockedSinceUtc = lockNow ? _engine.Now : null,
                    RemainingFreeAttempts = PinRetryPolicy.Default.GetRemainingFreeAttempts(0),
                });
                if (lockNow)
                {
                    _engine.InteractionsImpl.WithdrawAll();
                }
            }

            return new PinChangeResult { Outcome = PinChangeOutcome.Changed };
        }

        public ValueTask<PinChangeResult> ChangePinAsync(string currentPin, string newPin, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(currentPin);
            ArgumentNullException.ThrowIfNull(newPin);
            cancellationToken.ThrowIfCancellationRequested();
            lock (_engine.Gate)
            {
                if (Precheck() is { } refused)
                {
                    return ValueTask.FromResult(refused);
                }

                if (!Matches(currentPin))
                {
                    return ValueTask.FromResult(CountFailure() is { } wait
                        ? new PinChangeResult { Outcome = PinChangeOutcome.LockedOut, RetryAfter = wait }
                        : new PinChangeResult { Outcome = PinChangeOutcome.WrongCurrentPin });
                }

                if (PinPolicy.Check(newPin) is var problem && problem != PinProblem.None)
                {
                    return ValueTask.FromResult(new PinChangeResult { Outcome = PinChangeOutcome.InvalidNewPin, Problem = problem });
                }

                if (!StoreVerifier(Hash(newPin)))
                {
                    return ValueTask.FromResult(new PinChangeResult { Outcome = PinChangeOutcome.StoreFailed });
                }

                _pinHash = Hash(newPin);
                ResetFailures();
                return ValueTask.FromResult(new PinChangeResult { Outcome = PinChangeOutcome.Changed });
            }
        }

        public async ValueTask<PinChangeResult> RemovePinAsync(string currentPin, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(currentPin);
            cancellationToken.ThrowIfCancellationRequested();
            lock (_engine.Gate)
            {
                if (Precheck() is { } refused)
                {
                    return refused;
                }

                if (!Matches(currentPin))
                {
                    return CountFailure() is { } wait
                        ? new PinChangeResult { Outcome = PinChangeOutcome.LockedOut, RetryAfter = wait }
                        : new PinChangeResult { Outcome = PinChangeOutcome.WrongCurrentPin };
                }
            }

            try
            {
                _engine.Secrets.Delete(SecretScope.Application, AppSecretKeys.LockPinVerifier);
                _engine.Secrets.Delete(SecretScope.Application, AppSecretKeys.LockState);
            }
            catch (SecretStoreException)
            {
                return new PinChangeResult { Outcome = PinChangeOutcome.StoreFailed };
            }

            if (!await _engine.SettingsImpl.SetLockEnabledAsync(false).ConfigureAwait(false))
            {
                return new PinChangeResult { Outcome = PinChangeOutcome.StoreFailed };
            }

            lock (_engine.Gate)
            {
                _pinHash = null;
                SetStatus(AppLockStatus.Disabled);
            }

            return new PinChangeResult { Outcome = PinChangeOutcome.Changed };
        }

        public ValueTask<PinVerificationResult> VerifyPinAsync(string pin, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(pin);
            cancellationToken.ThrowIfCancellationRequested();
            lock (_engine.Gate)
            {
                Refresh();
                if (_pinHash is null)
                {
                    return ValueTask.FromResult(new PinVerificationResult { Outcome = PinVerificationOutcome.NotSet });
                }

                if (Waiting() is { } waiting)
                {
                    return ValueTask.FromResult(Verification(PinVerificationOutcome.LockedOut, waiting));
                }

                if (Matches(pin))
                {
                    ResetFailures();
                    return ValueTask.FromResult(Verification(PinVerificationOutcome.Correct, null));
                }

                TimeSpan? wait = CountFailure();
                return ValueTask.FromResult(Verification(wait is null ? PinVerificationOutcome.Wrong : PinVerificationOutcome.LockedOut, wait));
            }
        }

        public async ValueTask<AppLockResult> LockAsync(AppLockRequest? request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            request ??= new AppLockRequest();
            Guid[] connected;
            bool disconnect;
            LockSettings settings = _engine.SettingsImpl.Stored.Lock;
            lock (_engine.Gate)
            {
                Refresh();
                if (_pinHash is null || !settings.Enabled)
                {
                    return new AppLockResult { Outcome = AppLockOutcome.NotEnabled };
                }

                if (_status.IsLocked)
                {
                    return new AppLockResult { Outcome = AppLockOutcome.AlreadyLocked };
                }

                SetStatus(_status with { State = AppLockState.Locked, Reason = request.Reason, LockedSinceUtc = _engine.Now });
                _engine.InteractionsImpl.WithdrawAll();
                disconnect = AppLockPolicy.ShouldDisconnect(settings, request);
                connected = disconnect
                    ? [.. _engine.OrderedEntries().Where(entry => entry.Status.Mount is not null || entry.Status.State == DriveState.Reconnecting).Select(entry => entry.Definition.Id)]
                    : [];
            }

            var disconnected = new List<Guid>();
            var still = new List<Guid>();
            foreach (Guid id in connected)
            {
                DriveOperationResult result = await _engine.DriveManagerImpl.DisconnectCoreAsync(
                    id,
                    new DriveDisconnectOptions { Force = true, PendingUploads = PendingUploadHandling.LeaveForLater, Origin = DriveCommandOrigin.Automatic },
                    cancellationToken,
                    guard: false).ConfigureAwait(false);
                (result.Succeeded ? disconnected : still).Add(id);
            }

            lock (_engine.Gate)
            {
                if (disconnected.Count > 0 && settings.ConnectAfterUnlock)
                {
                    SetStatus(_status with { DrivesToConnect = [.. _status.DrivesToConnect.Union(disconnected)] });
                }
            }

            return new AppLockResult { Outcome = AppLockOutcome.Locked, DisconnectedDrives = disconnected, DrivesStillConnected = still };
        }

        public ValueTask<UnlockResult> UnlockAsync(string pin, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(pin);
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<Guid> connecting;
            lock (_engine.Gate)
            {
                Refresh();
                if (_pinHash is null)
                {
                    return ValueTask.FromResult(new UnlockResult { Outcome = UnlockOutcome.NotEnabled });
                }

                if (!_status.IsLocked)
                {
                    return ValueTask.FromResult(new UnlockResult { Outcome = UnlockOutcome.NotLocked });
                }

                if (Waiting() is { } waiting)
                {
                    return ValueTask.FromResult(Unlock(UnlockOutcome.LockedOut, waiting));
                }

                if (PinPolicy.Check(pin) != PinProblem.None)
                {
                    return ValueTask.FromResult(Unlock(UnlockOutcome.WrongPin, null));
                }

                if (!Matches(pin))
                {
                    TimeSpan? wait = CountFailure();
                    return ValueTask.FromResult(Unlock(wait is null ? UnlockOutcome.WrongPin : UnlockOutcome.LockedOut, wait));
                }

                connecting = _engine.SettingsImpl.Stored.Lock.ConnectAfterUnlock ? _status.DrivesToConnect : [];
                _lockoutTimer?.Dispose();
                _lockoutTimer = null;
                SetStatus(new AppLockStatus { State = AppLockState.Unlocked, RemainingFreeAttempts = PinRetryPolicy.Default.GetRemainingFreeAttempts(0) });
                _engine.SettingsImpl.Unlocked();
            }

            foreach (Guid id in connecting)
            {
                _ = _engine.DriveManagerImpl.ConnectCoreAsync(
                    id, new DriveConnectOptions { Interactive = false, Origin = DriveCommandOrigin.Automatic, WaitForCompletion = false }, CancellationToken.None, signIn: false, guard: false);
            }

            return ValueTask.FromResult(new UnlockResult { Outcome = UnlockOutcome.Unlocked, ConnectingDrives = connecting, RemainingFreeAttempts = PinRetryPolicy.Default.GetRemainingFreeAttempts(0) });
        }

        public void Dispose()
        {
            lock (_engine.Gate)
            {
                _lockoutTimer?.Dispose();
                _lockoutTimer = null;
            }
        }

        private static string Hash(string pin) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("drivio-fake-pin:" + pin)));

        private bool Matches(string pin) => _pinHash is not null && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Hash(pin)), Encoding.ASCII.GetBytes(_pinHash));

        private bool StoreVerifier(string hash)
        {
            try
            {
                _engine.Secrets.Set(SecretScope.Application, AppSecretKeys.LockPinVerifier, hash);
                return true;
            }
            catch (SecretStoreException)
            {
                return false;
            }
        }

        private PinChangeResult? Precheck()
        {
            Refresh();
            if (_pinHash is null)
            {
                return new PinChangeResult { Outcome = PinChangeOutcome.NotSet };
            }

            if (_status.IsLocked)
            {
                return Waiting() is { } waiting
                    ? new PinChangeResult { Outcome = PinChangeOutcome.LockedOut, RetryAfter = waiting }
                    : new PinChangeResult { Outcome = PinChangeOutcome.Locked };
            }

            return Waiting() is { } wait ? new PinChangeResult { Outcome = PinChangeOutcome.LockedOut, RetryAfter = wait } : null;
        }

        /// <summary>The waiting time still running after wrong PINs, or <see langword="null"/>.</summary>
        private TimeSpan? Waiting() =>
            _status.RetryAllowedAtUtc is { } retryAt && retryAt > _engine.Now ? retryAt - _engine.Now : null;

        /// <summary>Counts a wrong PIN; returns the waiting time it starts, or <see langword="null"/> while free attempts remain.</summary>
        private TimeSpan? CountFailure()
        {
            int failures = _status.FailedAttempts + 1;
            TimeSpan delay = PinRetryPolicy.Default.GetDelay(failures);
            DateTimeOffset? retryAt = delay > TimeSpan.Zero ? _engine.Now + delay : null;
            SetStatus(_status with
            {
                FailedAttempts = failures,
                RemainingFreeAttempts = PinRetryPolicy.Default.GetRemainingFreeAttempts(failures),
                RetryAllowedAtUtc = retryAt,
                State = retryAt is not null && _status.IsLocked ? AppLockState.LockedOut : _status.State,
            });
            if (retryAt is not null)
            {
                _lockoutTimer?.Dispose();
                _lockoutTimer = _engine.Clock.CreateTimer(
                    _ =>
                    {
                        lock (_engine.Gate)
                        {
                            Refresh();
                        }
                    },
                    null,
                    delay,
                    Timeout.InfiniteTimeSpan);
                return delay;
            }

            return null;
        }

        private void ResetFailures()
        {
            if (_status.FailedAttempts != 0 || _status.RetryAllowedAtUtc is not null)
            {
                SetStatus(_status with { FailedAttempts = 0, RetryAllowedAtUtc = null, RemainingFreeAttempts = PinRetryPolicy.Default.GetRemainingFreeAttempts(0) });
            }
        }

        /// <summary>Ends an elapsed waiting time: a locked-out application is locked again and may take a PIN.</summary>
        private void Refresh()
        {
            if (_status.State == AppLockState.LockedOut && _status.RetryAllowedAtUtc is { } retryAt && retryAt <= _engine.Now)
            {
                SetStatus(_status with { State = AppLockState.Locked });
            }
        }

        private void SetStatus(AppLockStatus next)
        {
            AppLockStatus previous = _status;
            if (previous == next)
            {
                return;
            }

            _status = next;
            EventHandler<AppLockChangedEventArgs>? handler = Changed;
            if (handler is not null)
            {
                var args = new AppLockChangedEventArgs(previous, next);
                foreach (EventHandler<AppLockChangedEventArgs> single in handler.GetInvocationList().Cast<EventHandler<AppLockChangedEventArgs>>())
                {
                    _engine.Invoke(() => single(_engine, args));
                }
            }

            _engine.LifetimeImpl.LockStateChanged();
        }

        private PinVerificationResult Verification(PinVerificationOutcome outcome, TimeSpan? wait) => new()
        {
            Outcome = outcome,
            FailedAttempts = _status.FailedAttempts,
            RemainingFreeAttempts = _status.RemainingFreeAttempts,
            RetryAfter = wait,
        };

        private UnlockResult Unlock(UnlockOutcome outcome, TimeSpan? wait) => new()
        {
            Outcome = outcome,
            FailedAttempts = _status.FailedAttempts,
            RemainingFreeAttempts = _status.RemainingFreeAttempts,
            RetryAfter = wait,
        };
    }
}
