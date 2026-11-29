using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Drivio.App.Engine;
using Drivio.Core.Engine;
using Drivio.Localization;

namespace Drivio.App.Shell;

/// <summary>
/// The "saving" screen: drives about to be taken away still have changes the storage does not have, and the
/// engine uploads them first (UIS-004, UIS-064). Shows why, how much is left, the progress, the file being
/// uploaded (not while locked), and the two choices: leave the rest for later, or call the disconnect or
/// exit off.
/// </summary>
internal sealed partial class SavingViewModel : ObservableObject
{
    private readonly IEngineSession _session;
    private readonly ILocalizer _localizer;
    private readonly ILogger _logger;

    /// <summary>Creates the view model.</summary>
    /// <param name="session">The engine session.</param>
    /// <param name="localizer">The texts.</param>
    /// <param name="logger">Logging.</param>
    public SavingViewModel(IEngineSession session, ILocalizer localizer, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(logger);
        _session = session;
        _localizer = localizer;
        _logger = logger;
        Refresh();
    }

    /// <summary>The reason line ("Disconnecting drives", "Exiting").</summary>
    [ObservableProperty]
    public partial string ReasonText { get; private set; } = string.Empty;

    /// <summary>The note under the title.</summary>
    [ObservableProperty]
    public partial string NoteText { get; private set; } = string.Empty;

    /// <summary>"Total: 12 MB".</summary>
    [ObservableProperty]
    public partial string TotalText { get; private set; } = string.Empty;

    /// <summary>"Uploaded: 3 MB".</summary>
    [ObservableProperty]
    public partial string DoneText { get; private set; } = string.Empty;

    /// <summary>The file being uploaded; empty while locked or when none.</summary>
    [ObservableProperty]
    public partial string CurrentFileText { get; private set; } = string.Empty;

    /// <summary>Progress in per cent (0-100).</summary>
    [ObservableProperty]
    public partial double Percent { get; private set; }

    /// <summary>True when the amount is not known yet.</summary>
    [ObservableProperty]
    public partial bool IsIndeterminate { get; private set; } = true;

    /// <summary>True when the wait can be called off (not while Windows ends the session).</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
    public partial bool CanCancel { get; private set; }

    /// <summary>Reads the session's saving state again. Called on the user-interface thread.</summary>
    public void Refresh()
    {
        SaveStatus status = _session.SaveStatus;
        ReasonText = status.Reason switch
        {
            SaveReason.Disconnect => _localizer[EngineStringKeys.Saving.ReasonDisconnect],
            SaveReason.Exit => _localizer[EngineStringKeys.Saving.ReasonExit],
            SaveReason.Lock => _localizer[EngineStringKeys.Saving.ReasonLock],
            SaveReason.SessionEnding => _localizer[EngineStringKeys.Saving.ReasonSessionEnding],
            SaveReason.Reconfiguration => _localizer[EngineStringKeys.Saving.ReasonReconfiguration],
            _ => string.Empty,
        };
        NoteText = _localizer[UiStringKeys.Saving.Note];
        long total = status.PendingBytes + status.SentBytes;
        TotalText = _localizer.Format(UiStringKeys.Saving.Total, _localizer.FormatSize(total));
        DoneText = _localizer.Format(UiStringKeys.Saving.Done, _localizer.FormatSize(status.SentBytes));
        IsIndeterminate = total <= 0;
        Percent = total <= 0 ? 0 : Math.Clamp(100.0 * status.SentBytes / total, 0, 100);
        string? current = _session.LockStatus.IsLocked ? null : status.Drives.Select(drive => drive.CurrentPath).FirstOrDefault(path => path is not null);
        CurrentFileText = current is null ? string.Empty : _localizer.Format(UiStringKeys.Saving.CurrentFile, current);
        CanCancel = status.CanCancel;
    }

    /// <summary>Stops waiting: what is not uploaded stays in the upload journal for the next connection.</summary>
    /// <returns>A task.</returns>
    [RelayCommand]
    private Task LeaveForLaterAsync() => ResolveAsync(SaveDecision.LeaveForLater);

    /// <summary>Calls the disconnect or exit off; the drives stay connected.</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanCancel))]
    private Task CancelAsync() => ResolveAsync(SaveDecision.Cancel);

    private async Task ResolveAsync(SaveDecision decision)
    {
        if (_session.Engine is not { } engine)
        {
            return;
        }

        try
        {
            EngineResult result = await engine.Activity.ResolveSavingAsync(decision, null, CancellationToken.None).ConfigureAwait(true);
            if (!result.Succeeded)
            {
                _logger.LogWarning("The saving state could not be resolved: {Kind}", result.Error!.Kind);
            }
        }
        catch (EngineException exception)
        {
            _session.ReportUnreachable(exception);
        }
    }
}
