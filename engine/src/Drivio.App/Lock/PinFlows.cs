using Microsoft.Extensions.Logging;
using Drivio.App.Engine;
using Drivio.Core.Engine;
using Drivio.Core.Security;
using Drivio.Localization;

namespace Drivio.App.Lock;

/// <summary>
/// The PIN set-up, change and removal as the settings page runs them: the dialog, the rules, the call to the
/// engine's lock, and the engine's answer shown in the dialog until it succeeds or the user cancels.
/// </summary>
internal sealed class PinFlows
{
    private readonly IEngineSession _session;
    private readonly IPinDialogs _dialogs;
    private readonly ILocalizer _localizer;
    private readonly ILogger _logger;

    /// <summary>Creates the flows.</summary>
    /// <param name="session">The engine session.</param>
    /// <param name="dialogs">The PIN dialogs.</param>
    /// <param name="localizer">The texts.</param>
    /// <param name="logger">Logging (outcomes only, never a PIN).</param>
    public PinFlows(IEngineSession session, IPinDialogs dialogs, ILocalizer localizer, ILogger<PinFlows> logger)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(logger);
        _session = session;
        _dialogs = dialogs;
        _localizer = localizer;
        _logger = logger;
    }

    /// <summary>Sets the first PIN, which enables the application lock. The application stays unlocked.</summary>
    /// <returns><see langword="true"/> when a PIN is set now.</returns>
    public Task<bool> SetUpAsync() => RunAsync(PinDialogMode.Setup, (engine, entry) => engine.Lock.SetPinAsync(entry.New!, lockNow: false, CancellationToken.None));

    /// <summary>Replaces the PIN.</summary>
    /// <returns><see langword="true"/> when the PIN was changed.</returns>
    public Task<bool> ChangeAsync() => RunAsync(PinDialogMode.Change, (engine, entry) => engine.Lock.ChangePinAsync(entry.Current!, entry.New!, CancellationToken.None));

    /// <summary>Removes the PIN, which disables the application lock.</summary>
    /// <returns><see langword="true"/> when the PIN was removed.</returns>
    public Task<bool> RemoveAsync() => RunAsync(PinDialogMode.Remove, (engine, entry) => engine.Lock.RemovePinAsync(entry.Current!, CancellationToken.None));

    /// <summary>The text of an answer of the engine's lock that is not a success.</summary>
    /// <param name="localizer">The texts.</param>
    /// <param name="result">The answer.</param>
    /// <returns>The text, with the limits or the waiting time it names.</returns>
    public static string Describe(ILocalizer localizer, PinChangeResult result)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(result);
        return result.Outcome switch
        {
            PinChangeOutcome.InvalidNewPin => PinEntryRules.Describe(localizer, result.Problem),
            PinChangeOutcome.LockedOut => localizer.Format(SecurityStringKeys.Lock.LockedOut, localizer.FormatDuration(result.RetryAfter ?? TimeSpan.Zero)),
            _ => localizer[result.MessageKey],
        };
    }

    private async Task<bool> RunAsync(PinDialogMode mode, Func<IDrivioEngine, PinEntry, ValueTask<PinChangeResult>> call)
    {
        if (_session.Engine is null)
        {
            return false;
        }

        bool done = await _dialogs.ShowAsync(new PinDialogRequest
        {
            Mode = mode,
            Submit = async entry =>
            {
                if (_session.Engine is not { } engine)
                {
                    return _localizer[EngineStringKeys.Lifetime.Unavailable];
                }

                try
                {
                    PinChangeResult result = await call(engine, entry).ConfigureAwait(true);
                    _logger.LogInformation("PIN {Mode}: {Outcome}.", mode, result.Outcome);
                    return result.Succeeded ? null : Describe(_localizer, result);
                }
                catch (EngineException exception)
                {
                    _session.ReportUnreachable(exception);
                    return _localizer[EngineStringKeys.Lifetime.Unavailable];
                }
            },
        }).ConfigureAwait(true);

        if (!done)
        {
            _logger.LogInformation("PIN {Mode} was cancelled.", mode);
        }

        return done;
    }
}
