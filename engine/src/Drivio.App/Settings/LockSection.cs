using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Drivio.Core.Security;
using Drivio.Core.Settings;

namespace Drivio.App.Settings;

/// <summary>
/// "Application lock": use the lock (ticking it opens the PIN set-up, unticking asks for the current PIN to
/// remove it), change the PIN, lock after an idle time, disconnect the drives on an idle or a manual lock,
/// connect them again after unlocking, start locked. The options apply at once; they can be changed only
/// while a PIN is set.
/// </summary>
internal sealed partial class LockSection : SettingsSection
{
    /// <summary>Creates the section.</summary>
    /// <param name="services">The services.</param>
    /// <param name="editor">The editor of the page.</param>
    public LockSection(SettingsServices services, SettingsEditor editor)
        : base(services, editor, SettingsSections.Lock, SettingsStringKeys.Sections.Lock, "Lock")
    {
        IdleTimes = DurationText.Choices(services.Localizer, LockSettings.IdleTimeChoicesSeconds, 0, SettingsStringKeys.Durations.Off);
    }

    /// <summary>True while a PIN is set.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ChangePinCommand))]
    public partial bool IsEnabled { get; set; }

    /// <summary>True while a PIN set-up or removal runs (the check box waits for it).</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ChangePinCommand))]
    public partial bool IsBusy { get; private set; }

    /// <summary>The idle times to choose from.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<Choice<int>> IdleTimes { get; private set; }

    /// <summary>The idle time in seconds; 0 never locks on idle.</summary>
    [ObservableProperty]
    public partial int IdleTimeSeconds { get; set; }

    /// <summary>Disconnect the drives when the idle lock engages.</summary>
    [ObservableProperty]
    public partial bool DisconnectOnIdle { get; set; }

    /// <summary>Disconnect the drives when the user locks by hand.</summary>
    [ObservableProperty]
    public partial bool DisconnectOnManualLock { get; set; }

    /// <summary>Connect the drives again after unlocking.</summary>
    [ObservableProperty]
    public partial bool ConnectAfterUnlock { get; set; }

    /// <summary>Start locked.</summary>
    [ObservableProperty]
    public partial bool LockAtStart { get; set; }

    /// <inheritdoc />
    public override void RefreshTexts() => Refresh(IdleTimes);

    /// <summary>Shows the lock state again (the engine announced a change of the lock).</summary>
    /// <param name="status">The lock status.</param>
    public void OnLockChanged(AppLockStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        if (!IsBusy)
        {
            Load(Editor.Current with { Lock = Editor.Current.Lock with { Enabled = status.IsEnabled } });
        }
    }

    /// <inheritdoc />
    protected override void OnLoad(AppSettings settings)
    {
        LockSettings options = settings.Lock;
        IsEnabled = options.Enabled;
        Show(
            IdleTimes,
            options.IdleTimeSeconds,
            () => DurationText.Choices(Localizer, LockSettings.IdleTimeChoicesSeconds, options.IdleTimeSeconds, SettingsStringKeys.Durations.Off),
            list => IdleTimes = list,
            value => IdleTimeSeconds = value,
            nameof(IdleTimeSeconds));
        DisconnectOnIdle = options.DisconnectOnIdle;
        DisconnectOnManualLock = options.DisconnectOnManualLock;
        ConnectAfterUnlock = options.ConnectAfterUnlock;
        LockAtStart = options.LockAtStart;
    }

    partial void OnIsEnabledChanged(bool value)
    {
        if (!IsLoading && !IsBusy)
        {
            _ = SwitchAsync(value);
        }
    }

    partial void OnIdleTimeSecondsChanged(int value) =>
        _ = Change(settings => settings with { Lock = settings.Lock with { IdleTimeSeconds = value } });

    partial void OnDisconnectOnIdleChanged(bool value) =>
        _ = Change(settings => settings with { Lock = settings.Lock with { DisconnectOnIdle = value } });

    partial void OnDisconnectOnManualLockChanged(bool value) =>
        _ = Change(settings => settings with { Lock = settings.Lock with { DisconnectOnManualLock = value } });

    partial void OnConnectAfterUnlockChanged(bool value) =>
        _ = Change(settings => settings with { Lock = settings.Lock with { ConnectAfterUnlock = value } });

    partial void OnLockAtStartChanged(bool value) =>
        _ = Change(settings => settings with { Lock = settings.Lock with { LockAtStart = value } });

    /// <summary>Sets up or removes the PIN, as the check box asks; the box returns to the lock's state when the user cancels.</summary>
    /// <param name="enable">True to set a PIN, false to remove it.</param>
    /// <returns><see langword="true"/> when the lock is in the asked state afterwards.</returns>
    public async Task<bool> SwitchAsync(bool enable)
    {
        IsBusy = true;
        bool done;
        try
        {
            done = enable ? await Services.Pins.SetUpAsync().ConfigureAwait(true) : await Services.Pins.RemoveAsync().ConfigureAwait(true);
            if (done)
            {
                await Editor.LoadAsync(CancellationToken.None).ConfigureAwait(true);
            }
        }
        finally
        {
            IsBusy = false;
        }

        Load(Editor.Current with { Lock = Editor.Current.Lock with { Enabled = done ? enable : !enable } });
        return done;
    }

    private bool CanChangePin() => IsEnabled && !IsBusy;

    /// <summary>Changes the PIN.</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanChangePin))]
    private Task ChangePinAsync() => Services.Pins.ChangeAsync();
}
