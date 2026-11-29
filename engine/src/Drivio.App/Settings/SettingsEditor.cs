using System.ComponentModel;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Drivio.App.Engine;
using Drivio.Core.Engine;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Core.Transfer;
using Drivio.Localization;

namespace Drivio.App.Settings;

/// <summary>
/// The validation messages of the settings page, by setting (<see cref="SettingKeys"/>): the text shown under
/// the control of each setting the last check or the engine rejected. Texts follow language switches.
/// </summary>
internal sealed class SettingErrors : INotifyPropertyChanged
{
    private readonly ILocalizer _localizer;
    private readonly Dictionary<string, SettingValidationError> _errors = new(StringComparer.Ordinal);

    /// <summary>Creates an empty set.</summary>
    /// <param name="localizer">The texts.</param>
    public SettingErrors(ILocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        _localizer = localizer;
    }

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>The number of settings with a message.</summary>
    public int Count => _errors.Count;

    /// <summary>The message of one setting; empty when the setting is valid.</summary>
    /// <param name="key">A constant of <see cref="SettingKeys"/>.</param>
    /// <returns>The text.</returns>
    public string this[string key] => key is not null && _errors.TryGetValue(key, out SettingValidationError? error)
        ? _localizer.Format(error.MessageKey, error.Arguments)
        : string.Empty;

    /// <summary>The rejected setting of a key, for tests and logs.</summary>
    /// <param name="key">A constant of <see cref="SettingKeys"/>.</param>
    /// <returns>The error, or <see langword="null"/>.</returns>
    public SettingValidationError? Find(string key) => _errors.GetValueOrDefault(key);

    /// <summary>Tells whether a setting has a message.</summary>
    /// <param name="key">A constant of <see cref="SettingKeys"/>.</param>
    /// <returns><see langword="true"/> when it has one.</returns>
    public bool Has(string key) => _errors.ContainsKey(key);

    /// <summary>Replaces the messages of the settings of some sections.</summary>
    /// <param name="sections">The sections whose messages are replaced.</param>
    /// <param name="errors">The new messages; those of other sections are ignored.</param>
    public void Set(SettingsSections sections, IEnumerable<SettingValidationError> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        foreach (string key in _errors.Keys.Where(key => (SettingKeySections.Of(key) & sections) != 0).ToList())
        {
            _errors.Remove(key);
        }

        foreach (SettingValidationError error in errors)
        {
            if ((SettingKeySections.Of(error.Key) & sections) != 0)
            {
                _errors[error.Key] = error;
            }
        }

        Raise();
    }

    /// <summary>Sets the message of one setting (a check the page makes itself, such as a field that is not a number).</summary>
    /// <param name="error">The message.</param>
    public void Set(SettingValidationError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        _errors[error.Key] = error;
        Raise();
    }

    /// <summary>Removes the message of one setting.</summary>
    /// <param name="key">The setting.</param>
    public void Clear(string key)
    {
        if (_errors.Remove(key))
        {
            Raise();
        }
    }

    /// <summary>Renders the texts again (after a language switch).</summary>
    public void Raise()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(Binding.IndexerName));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Count)));
    }
}

/// <summary>Which section of <see cref="AppSettings"/> a setting identifier belongs to. Pure.</summary>
internal static class SettingKeySections
{
    /// <summary>The section of a setting.</summary>
    /// <param name="key">A constant of <see cref="SettingKeys"/>.</param>
    /// <returns>The section; <see cref="SettingsSections.None"/> for the schema version and unknown keys.</returns>
    public static SettingsSections Of(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return key switch
        {
            SettingKeys.StartWithWindows or SettingKeys.OpenExplorerOnConnect or SettingKeys.OpenExplorerOnAutomaticConnect
                or SettingKeys.DriveIcons => SettingsSections.General,
            SettingKeys.Language or SettingKeys.LanguageFile => SettingsSections.Language,
            SettingKeys.Font or SettingKeys.Theme => SettingsSections.Appearance,
            _ when key.StartsWith("browser.", StringComparison.Ordinal) => SettingsSections.Browser,
            _ when key.StartsWith("cache.", StringComparison.Ordinal) => SettingsSections.Cache,
            _ when key.StartsWith("update.", StringComparison.Ordinal) => SettingsSections.Update,
            _ when key.StartsWith("proxy.", StringComparison.Ordinal) => SettingsSections.Proxy,
            _ when key.StartsWith("lock.", StringComparison.Ordinal) => SettingsSections.Lock,
            _ when key.StartsWith("quickOps.", StringComparison.Ordinal) => SettingsSections.QuickOperations,
            _ when key.StartsWith("sort.", StringComparison.Ordinal) => SettingsSections.DriveList,
            _ when key.StartsWith("service.", StringComparison.Ordinal) => SettingsSections.Service,
            _ when key.StartsWith("upload.", StringComparison.Ordinal) => SettingsSections.Upload,
            _ when key.StartsWith("log.", StringComparison.Ordinal) => SettingsSections.Logging,
            _ when key.StartsWith(SettingKeys.ApplicationPrefix, StringComparison.Ordinal) => SettingsSections.Applications,
            _ => SettingsSections.None,
        };
    }
}

/// <summary>What became of one change the settings page asked for.</summary>
internal enum SettingsChangeOutcome
{
    /// <summary>The engine stored the change (or found it equal to what was stored).</summary>
    Applied = 0,

    /// <summary>The page's own check refused the change before it was sent; the messages are in <see cref="SettingsEditor.Errors"/>.</summary>
    Rejected = 1,

    /// <summary>The engine refused the change; the reason is in <see cref="SettingsEditor.StatusText"/> or <see cref="SettingsEditor.Errors"/>.</summary>
    Refused = 2,

    /// <summary>The engine could not be reached.</summary>
    Unreachable = 3,
}

/// <summary>
/// Applies the changes of the settings page: one section at a time, immediately, through the engine's
/// settings service (<see cref="IEngineSettingsService.UpdateSectionsAsync"/>), in the order the user made
/// them. Checks every change with <see cref="AppSettingsValidator"/> first and shows the messages under the
/// controls; shows the engine's refusals in a status line; tells the sections to show the document in force
/// again when a change was refused. Runs on the user-interface thread.
/// </summary>
internal sealed partial class SettingsEditor : ObservableObject
{
    private readonly IEngineSession _session;
    private readonly ILocalizer _localizer;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _serial = new(1, 1);
    private readonly List<Task> _running = [];
    private SettingsSections _inflight;
    private bool _loaded;

    /// <summary>Creates the editor over the document the engine last announced.</summary>
    /// <param name="session">The engine session.</param>
    /// <param name="localizer">The texts.</param>
    /// <param name="logger">Logging.</param>
    public SettingsEditor(IEngineSession session, ILocalizer localizer, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(logger);
        _session = session;
        _localizer = localizer;
        _logger = logger;
        Errors = new SettingErrors(localizer);
        Current = session.Engine?.Settings.Current ?? AppSettings.Default;
    }

    /// <summary>The document in force as this page knows it.</summary>
    public AppSettings Current { get; private set; }

    /// <summary>The validation messages by setting.</summary>
    public SettingErrors Errors { get; }

    /// <summary>The engine session.</summary>
    public IEngineSession Session => _session;

    /// <summary>The engine; <see langword="null"/> before the first connection.</summary>
    public IDrivioEngine? Engine => _session.Engine;

    /// <summary>The line under the page title: what the last action did or why it failed; empty for nothing.</summary>
    [ObservableProperty]
    public partial string StatusText { get; private set; } = string.Empty;

    /// <summary>True when <see cref="StatusText"/> reports a failure.</summary>
    [ObservableProperty]
    public partial bool IsStatusError { get; private set; }

    /// <summary>True while a change is on its way to the engine.</summary>
    [ObservableProperty]
    public partial bool IsChanging { get; private set; }

    /// <summary>
    /// Raised on the user-interface thread when the given sections must show <see cref="Current"/> again: the
    /// page opened, another client or an import changed them, or a change of them was refused. Sections this
    /// editor is applying at that moment are left out, so that a user's edit in progress is not overwritten by
    /// the announcement of the user's own change.
    /// </summary>
    public event EventHandler<SettingsSections>? Reload;

    /// <summary>Reads the document in force from the engine and shows it: every section the first time, afterwards the sections that differ.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>A task.</returns>
    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        if (Engine is not { } engine)
        {
            return;
        }

        try
        {
            AppSettings settings = await engine.Settings.GetAsync(cancellationToken).ConfigureAwait(true);
            TakeDocument(settings, all: !_loaded);
            _loaded = true;
        }
        catch (EngineException exception)
        {
            ReportUnreachable(exception);
        }
    }

    /// <summary>Takes a document another client or the engine announced; ignored when it is not newer than <see cref="Current"/>.</summary>
    /// <param name="settings">The document in force.</param>
    public void OnExternalChange(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.Revision > Current.Revision)
        {
            TakeDocument(settings, all: false);
        }
    }

    /// <summary>Checks a change without sending it.</summary>
    /// <param name="section">The section the change touches.</param>
    /// <param name="change">Builds the new document from the current one.</param>
    /// <returns>The validation result of the whole document; its errors of <paramref name="section"/> are shown.</returns>
    public SettingsValidationResult Check(SettingsSections section, Func<AppSettings, AppSettings> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        SettingsValidationResult validation = AppSettingsValidator.Validate(change(Current));
        Errors.Set(section, validation.Errors);
        return validation;
    }

    /// <summary>Applies a change of one section: checks it, sends it, and shows the outcome. Changes run one after the other in the order they were asked for.</summary>
    /// <param name="section">The section the change touches (one flag or several).</param>
    /// <param name="change">Builds the new document from the document in force when the change runs.</param>
    /// <returns>What became of the change.</returns>
    public Task<SettingsChangeOutcome> ApplyAsync(SettingsSections section, Func<AppSettings, AppSettings> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        Task<SettingsChangeOutcome> task = ApplyCoreAsync(section, change);
        Track(task);
        return task;
    }

    /// <summary>Stores or removes an application-level secret (proxy password, a secret of an application registration).</summary>
    /// <param name="secretKey">A key of <see cref="AppSecretKeys"/>.</param>
    /// <param name="value">The secret; <see langword="null"/> or empty removes it. Never logged.</param>
    /// <returns>What became of the change.</returns>
    public Task<SettingsChangeOutcome> SetSecretAsync(string secretKey, string? value)
    {
        ArgumentNullException.ThrowIfNull(secretKey);
        Task<SettingsChangeOutcome> task = SetSecretCoreAsync(secretKey, value);
        Track(task);
        return task;
    }

    /// <summary>Waits until every change asked for so far has been answered. For tests and for closing the page.</summary>
    /// <returns>A task.</returns>
    public async Task WhenIdleAsync()
    {
        while (true)
        {
            Task[] running;
            lock (_running)
            {
                running = [.. _running];
            }

            if (running.Length == 0)
            {
                return;
            }

            await Task.WhenAll(running).ConfigureAwait(true);
        }
    }

    /// <summary>Shows a status line.</summary>
    /// <param name="text">The text; empty clears the line.</param>
    /// <param name="isError">True for a failure.</param>
    public void ShowStatus(string text, bool isError = false)
    {
        StatusText = text ?? string.Empty;
        IsStatusError = isError && StatusText.Length > 0;
    }

    /// <summary>Tells the session that the engine was found unreachable and shows it.</summary>
    /// <param name="exception">The exception of the call.</param>
    public void ReportUnreachable(EngineException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        _session.ReportUnreachable(exception);
        ShowStatus(_localizer.Format(UiStringKeys.Settings.SaveFailed, _localizer[EngineStringKeys.Lifetime.Unavailable]), isError: true);
    }

    /// <summary>The text that explains a refused update.</summary>
    /// <param name="outcome">The outcome.</param>
    /// <returns>The reason, or <see langword="null"/> for an outcome that is not a refusal.</returns>
    public string? DescribeRefusal(SettingsUpdateOutcome outcome) => outcome switch
    {
        SettingsUpdateOutcome.Locked => _localizer[SecurityStringKeys.Lock.Refused],
        SettingsUpdateOutcome.StoreFailed => _localizer[TransferStringKeys.Errors.StoreFailed],
        SettingsUpdateOutcome.NotAllowed or SettingsUpdateOutcome.Invalid or SettingsUpdateOutcome.RevisionConflict => _localizer[SettingsStringKeys.Validation.InvalidValue],
        _ => null,
    };

    /// <summary>Takes the document in force after an action that changed settings outside this editor (language file, font, lock).</summary>
    /// <param name="result">The engine's answer.</param>
    /// <param name="section">The sections the action touched.</param>
    /// <returns>True when the update was applied or unchanged.</returns>
    public bool AcceptResult(SettingsUpdateResult result, SettingsSections section)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Succeeded)
        {
            Errors.Set(section, []);
            if (result.Settings.Revision >= Current.Revision)
            {
                Current = result.Settings;
            }

            return true;
        }

        if (result.Outcome == SettingsUpdateOutcome.Invalid)
        {
            Errors.Set(section, result.Validation.Errors);
        }

        ShowStatus(_localizer.Format(UiStringKeys.Settings.SaveFailed, DescribeRefusal(result.Outcome) ?? string.Empty), isError: true);
        Reload?.Invoke(this, section);
        return false;
    }

    private async Task<SettingsChangeOutcome> ApplyCoreAsync(SettingsSections section, Func<AppSettings, AppSettings> change)
    {
        await _serial.WaitAsync().ConfigureAwait(true);
        IsChanging = true;
        try
        {
            AppSettings candidate = change(Current);
            SettingsValidationResult validation = AppSettingsValidator.Validate(candidate);
            if (!validation.IsValid)
            {
                Errors.Set(section, validation.Errors);
                _logger.LogInformation("A change of the settings ({Section}) was not sent: {Count} values are not valid.", section, validation.Errors.Count);
                return SettingsChangeOutcome.Rejected;
            }

            if (Engine is not { } engine)
            {
                return SettingsChangeOutcome.Unreachable;
            }

            _inflight |= section;
            SettingsUpdateResult result = await engine.Settings.UpdateSectionsAsync(candidate, section, CancellationToken.None).ConfigureAwait(true);
            _inflight &= ~section;
            _logger.LogInformation("Settings change ({Section}): {Outcome}.", section, result.Outcome);
            if (AcceptResult(result, section))
            {
                if (result.Outcome == SettingsUpdateOutcome.Applied && !IsStatusError)
                {
                    ShowStatus(string.Empty);
                }

                return SettingsChangeOutcome.Applied;
            }

            return SettingsChangeOutcome.Refused;
        }
        catch (EngineException exception)
        {
            _inflight &= ~section;
            ReportUnreachable(exception);
            Reload?.Invoke(this, section);
            return SettingsChangeOutcome.Unreachable;
        }
        finally
        {
            _inflight &= ~section;
            IsChanging = false;
            _serial.Release();
        }
    }

    private async Task<SettingsChangeOutcome> SetSecretCoreAsync(string secretKey, string? value)
    {
        await _serial.WaitAsync().ConfigureAwait(true);
        IsChanging = true;
        try
        {
            if (Engine is not { } engine)
            {
                return SettingsChangeOutcome.Unreachable;
            }

            SettingsUpdateOutcome outcome = await engine.Settings.SetSecretAsync(secretKey, value, CancellationToken.None).ConfigureAwait(true);
            _logger.LogInformation("Application secret {Key}: {Outcome}.", secretKey, outcome);
            if (outcome is SettingsUpdateOutcome.Applied or SettingsUpdateOutcome.Unchanged)
            {
                return SettingsChangeOutcome.Applied;
            }

            ShowStatus(_localizer.Format(UiStringKeys.Settings.SaveFailed, DescribeRefusal(outcome) ?? string.Empty), isError: true);
            return SettingsChangeOutcome.Refused;
        }
        catch (EngineException exception)
        {
            ReportUnreachable(exception);
            return SettingsChangeOutcome.Unreachable;
        }
        finally
        {
            IsChanging = false;
            _serial.Release();
        }
    }

    private void TakeDocument(AppSettings settings, bool all)
    {
        SettingsSections changed = (all ? SettingsSectionsAll : Current.GetChangedSections(settings)) & ~_inflight;
        Current = settings;
        if (changed == SettingsSections.None)
        {
            return;
        }

        Errors.Set(changed, []);
        Reload?.Invoke(this, changed);
    }

    private void Track(Task task)
    {
        lock (_running)
        {
            _running.Add(task);
        }

        _ = ForgetWhenDoneAsync(task);
    }

    private async Task ForgetWhenDoneAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "A settings change failed unexpectedly.");
            ShowStatus(_localizer.Format(UiStringKeys.Settings.SaveFailed, exception.GetType().Name), isError: true);
        }
        finally
        {
            lock (_running)
            {
                _running.Remove(task);
            }
        }
    }

    /// <summary>Every section flag.</summary>
    internal const SettingsSections SettingsSectionsAll = (SettingsSections)((1 << 14) - 1);
}
