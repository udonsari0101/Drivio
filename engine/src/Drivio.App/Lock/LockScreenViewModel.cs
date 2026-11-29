using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Drivio.App.Engine;
using Drivio.App.Settings;
using Drivio.App.Shell;
using Drivio.Core.Engine;
using Drivio.Core.Security;
using Drivio.Localization;

namespace Drivio.App.Lock;

/// <summary>
/// The lock screen shown in place of the main window's content while the application is locked: the Windows
/// user, why it is locked, a PIN box that tries to unlock as the PIN is typed, a message line (wrong PIN with
/// the attempts left, waiting time with a countdown, drives disconnected by the lock, drives being connected
/// after the unlock) and a busy indicator while the PIN is checked. No clock (docs/UI.md).
/// </summary>
/// <remarks>
/// <para><b>Attempts as typed.</b> Once the box holds at least <see cref="PinPolicy.MinLength"/> digits the
/// screen waits <see cref="TypingPause"/> after the last key and then tries the PIN, so that a longer PIN is
/// not counted as several wrong ones while it is being typed; Enter (the unlock button) tries at once.</para>
/// <para><b>Waiting time.</b> While the engine refuses PIN entry (<see cref="AppLockState.LockedOut"/>) the box
/// is disabled and the message counts down to <see cref="AppLockStatus.RetryAllowedAtUtc"/> once a second on
/// the injected clock (a one-second tick that runs while the application is locked); when the time is up the box
/// is enabled again.</para>
/// <para>Runs on the user-interface thread; timer callbacks are posted to it.</para>
/// </remarks>
internal sealed partial class LockScreenViewModel : ObservableObject, ILockScreenContent, IDisposable
{
    /// <summary>The pause after the last typed digit before the PIN is tried.</summary>
    public static readonly TimeSpan TypingPause = TimeSpan.FromMilliseconds(600);

    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);

    private readonly IEngineSession _session;
    private readonly ILocalizer _localizer;
    private readonly IUiDispatcher _ui;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly IScreenDialogHost? _dialogs;
    private ITimer? _tick;
    private ITimer? _typing;
    private long _typingGeneration;
    private string _lastResultText = string.Empty;
    private bool _lastResultIsWarning;
    private bool _disposed;

    /// <summary>Creates the screen.</summary>
    /// <param name="session">The engine session.</param>
    /// <param name="localizer">The texts.</param>
    /// <param name="ui">The user-interface thread.</param>
    /// <param name="timeProvider">The clock of the countdown and the typing pause.</param>
    /// <param name="logger">Logging (outcomes only, never a PIN).</param>
    /// <param name="dialogs">The host of the screens' dialogs, whose open dialog (a PIN or export dialog) is closed when the lock screen appears; <see langword="null"/> for none.</param>
    public LockScreenViewModel(
        IEngineSession session, ILocalizer localizer, IUiDispatcher ui, TimeProvider timeProvider, ILogger<LockScreenViewModel> logger, IScreenDialogHost? dialogs = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(ui);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _session = session;
        _localizer = localizer;
        _ui = ui;
        _time = timeProvider;
        _logger = logger;
        _dialogs = dialogs;
        _session.LockChanged += OnLockChanged;
        _localizer.Changed += OnLanguageChanged;
        Update();
    }

    /// <summary>The PIN typed so far. Confidential; never logged.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UnlockCommand))]
    public partial string Pin { get; set; } = string.Empty;

    /// <summary>The message line (prompt, wrong PIN, waiting time, drives).</summary>
    [ObservableProperty]
    public partial string Message { get; private set; } = string.Empty;

    /// <summary>True when the message reports a problem (wrong PIN, waiting time).</summary>
    [ObservableProperty]
    public partial bool IsMessageWarning { get; private set; }

    /// <summary>The second line: why the application is locked, and what the lock did to the drives.</summary>
    [ObservableProperty]
    public partial string ReasonText { get; private set; } = string.Empty;

    /// <summary>True while the PIN box takes input (not during a waiting time, not while a PIN is checked).</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UnlockCommand))]
    public partial bool IsPinEnabled { get; private set; } = true;

    /// <summary>True while the engine checks a PIN.</summary>
    [ObservableProperty]
    public partial bool IsChecking { get; private set; }

    /// <summary>
    /// The reason shown while the screen is forced on without a real lock (the self-test photographs the lock
    /// screen without locking the engine); a real lock always shows the engine's reason.
    /// </summary>
    internal LockReason? SampleReason { get; set; }

    /// <summary>The Windows user the application runs for.</summary>
    public string UserName => _session.Info?.UserName is { Length: > 0 } name ? name : Environment.UserName;

    /// <summary>The time left until PIN entry is accepted again; <see langword="null"/> when none is running.</summary>
    [ObservableProperty]
    public partial TimeSpan? RetryRemaining { get; private set; }

    /// <summary>The number of wrong PINs since the last correct one.</summary>
    [ObservableProperty]
    public partial int FailedAttempts { get; private set; }

    /// <inheritdoc />
    public void OnShown()
    {
        // A dialog of the settings or tools (PIN, export, import) must not stay open over the lock screen.
        _dialogs?.CancelOpen();
        Pin = string.Empty;
        _lastResultText = string.Empty;
        StartTicking();
        Update();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _session.LockChanged -= OnLockChanged;
        _localizer.Changed -= OnLanguageChanged;
        _tick?.Dispose();
        _typing?.Dispose();
    }

    /// <summary>Recomputes every text from the lock status and the time left. Called on the user-interface thread.</summary>
    public void Update()
    {
        AppLockStatus status = _session.LockStatus;
        DateTimeOffset now = _time.GetUtcNow();
        FailedAttempts = status.FailedAttempts;

        TimeSpan? remaining = status.RetryAllowedAtUtc is { } retryAt && retryAt > now ? retryAt - now : null;
        RetryRemaining = remaining;

        var reason = new List<string>();
        if (status.IsLocked && status.Reason is { } why)
        {
            reason.Add(_localizer[SecurityStringKeys.ReasonMessage(why)]);
        }
        else if (!status.IsLocked && SampleReason is { } sample)
        {
            reason.Add(_localizer[SecurityStringKeys.ReasonMessage(sample)]);
        }

        if (status.DrivesToConnect.Count > 0)
        {
            reason.Add(_localizer.Format(SecurityStringKeys.Lock.DrivesDisconnected, status.DrivesToConnect.Count));
        }

        ReasonText = string.Join(" ", reason);

        if (remaining is { } wait)
        {
            // Round up, so that the countdown never shows "a moment" while the engine still refuses.
            TimeSpan shown = TimeSpan.FromSeconds(Math.Ceiling(wait.TotalSeconds));
            Message = _localizer.Format(SecurityStringKeys.Lock.LockedOut, _localizer.FormatDuration(shown));
            IsMessageWarning = true;
            IsPinEnabled = false;
            Pin = string.Empty;
        }
        else
        {
            IsPinEnabled = !IsChecking;
            if (IsChecking)
            {
                Message = _localizer[SecurityStringKeys.Lock.Checking];
                IsMessageWarning = false;
            }
            else if (_lastResultText.Length > 0)
            {
                Message = _lastResultText;
                IsMessageWarning = _lastResultIsWarning;
            }
            else
            {
                Message = _localizer[SecurityStringKeys.Lock.EnterPin];
                IsMessageWarning = false;
            }
        }

        if (!status.IsLocked)
        {
            StopTicking();
        }
    }

    partial void OnPinChanged(string value)
    {
        _typing?.Dispose();
        _typing = null;
        if (value.Length < PinPolicy.MinLength || !IsPinEnabled || PinPolicy.Check(value) != PinProblem.None)
        {
            return;
        }

        long generation = Interlocked.Increment(ref _typingGeneration);
        _typing = _time.CreateTimer(
            _ => _ui.Post(() =>
            {
                if (generation == Interlocked.Read(ref _typingGeneration) && !_disposed)
                {
                    _ = TryUnlockAsync();
                }
            }),
            null,
            TypingPause,
            Timeout.InfiniteTimeSpan);
    }

    private bool CanUnlock() => IsPinEnabled && Pin.Length > 0;

    /// <summary>Tries to unlock with the PIN typed (Enter, the unlock button, or the typing pause).</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanUnlock))]
    private Task UnlockAsync()
    {
        Interlocked.Increment(ref _typingGeneration);
        _typing?.Dispose();
        _typing = null;
        return TryUnlockAsync();
    }

    private async Task TryUnlockAsync()
    {
        if (IsChecking || !IsPinEnabled || _session.Engine is not { } engine)
        {
            return;
        }

        string pin = Pin;
        if (pin.Length == 0)
        {
            return;
        }

        IsChecking = true;
        Update();
        try
        {
            UnlockResult result = await engine.Lock.UnlockAsync(pin, CancellationToken.None).ConfigureAwait(true);
            _logger.LogInformation("Unlock attempt: {Outcome} ({Failed} wrong in a row).", result.Outcome, result.FailedAttempts);
            Pin = string.Empty;
            _lastResultText = result.Outcome switch
            {
                UnlockOutcome.WrongPin => PinPolicy.Check(pin) == PinProblem.None
                    ? _localizer.Format(SecurityStringKeys.Lock.WrongPin, result.RemainingFreeAttempts)
                    : PinEntryRules.Describe(_localizer, PinPolicy.Check(pin)),
                UnlockOutcome.LockedOut => string.Empty,
                UnlockOutcome.Unlocked when result.ConnectingDrives.Count > 0 =>
                    _localizer.Format(SecurityStringKeys.Lock.ConnectingDrives, result.ConnectingDrives.Count),
                _ => string.Empty,
            };
            _lastResultIsWarning = result.Outcome != UnlockOutcome.Unlocked;

            if (result.Outcome == UnlockOutcome.LockedOut && result.RetryAfter is { } wait && _session.LockStatus.RetryAllowedAtUtc is null)
            {
                // The status event may still be on its way; show the waiting time the answer carried.
                RetryRemaining = wait;
            }
        }
        catch (EngineException exception)
        {
            _session.ReportUnreachable(exception);
            _lastResultText = _localizer[EngineStringKeys.Lifetime.Unavailable];
            _lastResultIsWarning = true;
        }
        finally
        {
            IsChecking = false;
            Update();
            StartTicking();
        }
    }

    private void StartTicking()
    {
        if (_tick is not null || _disposed)
        {
            return;
        }

        _tick = _time.CreateTimer(_ => _ui.Post(OnTick), null, Tick, Tick);
    }

    private void StopTicking()
    {
        _tick?.Dispose();
        _tick = null;
    }

    private void OnTick()
    {
        if (_disposed)
        {
            return;
        }

        bool wasWaiting = RetryRemaining is not null;
        Update();
        if (wasWaiting && RetryRemaining is null)
        {
            _lastResultText = string.Empty;
            Update();
        }
    }

    private void OnLockChanged(object? sender, AppLockChangedEventArgs e)
    {
        if (e.Current.IsLocked)
        {
            StartTicking();
        }

        if (!e.Current.IsLocked)
        {
            Pin = string.Empty;
            _lastResultText = string.Empty;
        }

        Update();
    }

    private void OnLanguageChanged(object? sender, LocalizerChangedEventArgs e) => _ui.Post(() =>
    {
        if (!_disposed)
        {
            Update();
        }
    });
}
