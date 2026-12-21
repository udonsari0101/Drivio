using System.Globalization;
using Microsoft.Extensions.Logging;
using Drivio.Core.Engine;
using Drivio.Core.Settings;
using Drivio.Engine.Platform;

namespace Drivio.Engine.Settings;

/// <content>Language, font, presentation and the update check.</content>
public sealed partial class SettingsService
{
    private volatile PresentationSettings _presentation = PresentationSettings.Default;
    private LanguageFileState _languageFileState = LanguageFileState.None;
    private long _languageFileRevision;
    private string? _displayLanguage;
    private ITimer? _updateTimer;

    /// <inheritdoc />
    public PresentationSettings Presentation => _presentation;

    /// <summary>
    /// The languages the engine accepts as a selection: the built-in languages of <c>Drivio.Localization</c>
    /// (one resource file each), so that adding a language is one file (CR-007). A test keeps the contract's
    /// list (<see cref="LanguageSettings.BuiltInLanguages"/>) equal to it.
    /// </summary>
    private static IReadOnlyList<string> AvailableLanguages => Drivio.Localization.BuiltInLanguages.CultureNames;

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<LanguageInfo>> GetLanguagesAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Drivio.Localization.BuiltInLanguages.Languages);
    }

    /// <inheritdoc />
    public async ValueTask<SettingsUpdateResult> ApplyLanguageAsync(string? language, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsLocked)
            {
                return Outcome(SettingsUpdateOutcome.Locked);
            }

            string? canonical = null;
            if (!string.IsNullOrWhiteSpace(language))
            {
                canonical = AvailableLanguages.FirstOrDefault(
                    available => string.Equals(available, language.Trim(), StringComparison.OrdinalIgnoreCase));
                if (canonical is null)
                {
                    return new SettingsUpdateResult
                    {
                        Outcome = SettingsUpdateOutcome.Invalid,
                        Settings = _current,
                        Validation = new SettingsValidationResult(
                        [
                            new SettingValidationError
                            {
                                Key = SettingKeys.Language,
                                Code = SettingValidationCode.InvalidValue,
                                MessageKey = SettingsStringKeys.Validation.InvalidLanguage,
                                Arguments = [language.Trim()],
                            },
                        ]),
                    };
                }
            }

            AppSettings candidate = _current with { Language = _current.Language with { Language = canonical } };
            return await ApplyCoreAsync(candidate, allowLockChange: false, onApplied: null, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<SettingsUpdateResult> ApplyFontAsync(string? fontFamily, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsLocked)
            {
                return Outcome(SettingsUpdateOutcome.Locked);
            }

            string? font = string.IsNullOrWhiteSpace(fontFamily) ? null : fontFamily.Trim();
            AppSettings candidate = _current with { Appearance = _current.Appearance with { FontFamily = font } };
            return await ApplyCoreAsync(candidate, allowLockChange: false, onApplied: null, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<LanguageFileResult> ApplyLanguageFileAsync(string? filePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsLocked)
            {
                return new LanguageFileResult { State = _presentation.LanguageFile, Update = Outcome(SettingsUpdateOutcome.Locked) };
            }

            if (filePath is null)
            {
                AppSettings cleared = _current with { Language = _current.Language with { CustomLanguageFile = null } };
                SettingsUpdateResult update = await ApplyCoreAsync(
                    cleared, allowLockChange: false, onApplied: () => SetLanguageFileState(LanguageFileState.None), cancellationToken).ConfigureAwait(false);
                UpdatePresentation();
                return new LanguageFileResult { State = update.Succeeded ? LanguageFileState.None : _presentation.LanguageFile, Update = update };
            }

            string path = filePath.Trim();
            if (!AppSettingsValidator.IsLocalAbsolutePath(path))
            {
                return new LanguageFileResult { State = LanguageFileState.NotFound, Detail = "The path is not an absolute path on a lettered disk." };
            }

            LanguageFileResult loaded = await _languageFiles.LoadAsync(path, cancellationToken).ConfigureAwait(false);
            if (loaded.State != LanguageFileState.Loaded)
            {
                // A file that cannot be used is not stored; the previous configuration stays in force.
                _logger.LogInformation("The chosen language file cannot be used ({State}).", loaded.State);
                return loaded with { Update = null };
            }

            AppSettings candidate = _current with { Language = _current.Language with { CustomLanguageFile = path } };
            SettingsUpdateResult result = await ApplyCoreAsync(
                candidate, allowLockChange: false, onApplied: () => SetLanguageFileState(LanguageFileState.Loaded), cancellationToken).ConfigureAwait(false);
            UpdatePresentation();
            return loaded with { Update = result };
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<LanguageFileResult> ReloadLanguageFileAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfLocked();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string? path = _current.Language.CustomLanguageFile;
            if (path is null)
            {
                SetLanguageFileState(LanguageFileState.None);
                UpdatePresentation();
                return new LanguageFileResult { State = LanguageFileState.None };
            }

            LanguageFileResult loaded = await _languageFiles.LoadAsync(path, cancellationToken).ConfigureAwait(false);
            SetLanguageFileState(loaded.State);
            if (loaded.State != LanguageFileState.Loaded)
            {
                _notices.Raise(EngineNoticeRequest.Create(EngineNoticeKind.LanguageFileProblem, ("file", path)));
            }

            UpdatePresentation();
            return loaded with { Update = null };
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Records the Windows display language a user interface reported when it attached, which resolves "follow
    /// Windows"; raises <see cref="PresentationChanged"/> when the language in force changes.
    /// </summary>
    /// <param name="cultureName">The culture name of the Windows display language (for example <c>ko-KR</c>); <see langword="null"/> when unknown.</param>
    /// <param name="cancellationToken">Cancels the wait for a running change.</param>
    /// <returns>A task that completes when the presentation is up to date.</returns>
    public async ValueTask SetDisplayLanguageAsync(string? cultureName, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _displayLanguage = string.IsNullOrWhiteSpace(cultureName) ? null : cultureName.Trim();
            UpdatePresentation();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<UpdateCheckResult> CheckForUpdateAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        UpdateSettings requested = _current.Update;
        UpdateCheckResult result = await _updateChecker.CheckAsync(cancellationToken).ConfigureAwait(false);
        if (result.FailureKey is null && !await RecordUpdateCheckAsync(_time.GetUtcNow(), result, requested).ConfigureAwait(false))
        {
            // Do not return a link or an installer from a feed the user has just replaced.
            return new UpdateCheckResult { CurrentVersion = result.CurrentVersion, IsUpToDate = false,
                FailureKey = SettingsStringKeys.Update.FailedFeed };
        }

        return result;
    }

    /// <summary>Stores when the last update check completed. Allowed while locked; the clients learn it when the lock opens.</summary>
    private async ValueTask<bool> RecordUpdateCheckAsync(DateTimeOffset completedUtc, UpdateCheckResult check, UpdateSettings requested)
    {
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            // Check under the settings write gate, not before waiting for a concurrent edit.
            UpdateSettings current = _current.Update;
            if (Volatile.Read(ref _disposedFlag) != 0 || current.FeedAddress != requested.FeedAddress
                || current.IncludePrereleases != requested.IncludePrereleases)
            {
                return false;
            }

            AppSettings candidate = _current with
            {
                Update = _current.Update with
                {
                    LastCheckedUtc = completedUtc,
                    AvailableVersion = check is { IsUpToDate: false, InstallerAsset: not null } ? check.LatestVersion : null,
                },
            };
            SettingsUpdateResult result = await ApplyCoreAsync(candidate, allowLockChange: false, onApplied: null, CancellationToken.None).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                _logger.LogWarning("The time of the update check could not be stored ({Outcome}).", result.Outcome);
            }
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void SetLanguageFileState(LanguageFileState state)
    {
        _languageFileState = state;
        if (state == LanguageFileState.Loaded)
        {
            _languageFileRevision++;
        }
    }

    private async ValueTask LoadConfiguredLanguageFileAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        string? path = settings.Language.CustomLanguageFile;
        if (path is null)
        {
            SetLanguageFileState(LanguageFileState.None);
            return;
        }

        LanguageFileResult loaded = await _languageFiles.LoadAsync(path, cancellationToken).ConfigureAwait(false);
        SetLanguageFileState(loaded.State);
        if (loaded.State != LanguageFileState.Loaded)
        {
            _logger.LogWarning("The configured language file cannot be used ({State}); the built-in texts are in force.", loaded.State);
            _notices.Raise(EngineNoticeRequest.Create(EngineNoticeKind.LanguageFileProblem, ("file", path)));
        }
    }

    /// <summary>Recomputes the presentation from the settings in force and raises the event when it changed. The gate is held by the caller.</summary>
    private void UpdatePresentation()
    {
        AppSettings settings = _current;
        LanguageSettings language = settings.Language;
        string resolved = language.Resolve(_displayLanguage);
        bool rightToLeft;
        try
        {
            rightToLeft = CultureInfo.GetCultureInfo(resolved).TextInfo.IsRightToLeft;
        }
        catch (CultureNotFoundException)
        {
            rightToLeft = false;
        }

        var next = new PresentationSettings
        {
            Language = resolved,
            FollowsWindows = FindBuiltIn(language.Language) is null,
            IsRightToLeft = rightToLeft,
            FontFamily = settings.Appearance.FontFamily,
            Theme = settings.Appearance.Theme,
            LanguageFilePath = language.CustomLanguageFile,
            LanguageFile = language.CustomLanguageFile is null ? LanguageFileState.None : _languageFileState,
            LanguageFileRevision = _languageFileRevision,
            SettingsRevision = settings.Revision,
        };

        PresentationSettings previous = _presentation;
        _presentation = next;
        if (previous with { SettingsRevision = 0 } != next with { SettingsRevision = 0 })
        {
            Invoke(PresentationChanged, new EngineEventArgs<PresentationSettings>(next));
        }
    }

    /// <summary>The built-in language a culture name selects, itself or a parent, compared as <see cref="LanguageSettings.Resolve"/> does; <see langword="null"/> when none.</summary>
    private static string? FindBuiltIn(string? cultureName) =>
        LanguageSettings.FindAvailableLanguage(cultureName, AvailableLanguages);

    private void ScheduleAutomaticUpdateCheck()
    {
        lock (_viewSync)
        {
            _updateTimer?.Dispose();
            _updateTimer = null;
            UpdateSettings update = _current.Update;
            if (_disposed || !update.CheckAutomatically)
            {
                return;
            }

            TimeSpan interval = TimeSpan.FromHours(Math.Clamp(update.IntervalHours, UpdateSettings.MinIntervalHours, UpdateSettings.MaxIntervalHours));
            DateTimeOffset now = _time.GetUtcNow();
            TimeSpan due = update.LastCheckedUtc is { } last && last <= now ? interval - (now - last) : TimeSpan.Zero;
            if (due < _firstUpdateCheckDelay)
            {
                due = _firstUpdateCheckDelay;
            }

            _updateTimer = _time.CreateTimer(static state => ((SettingsService)state!).OnUpdateTimer(), this, due, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnUpdateTimer()
    {
        lock (_viewSync)
        {
            // Changing the interval can rearm the timer while a previous request is still running.
            // That request owns the next reschedule and must remain visible to DisposeAsync.
            if (_disposed || !_current.Update.CheckAutomatically || !_automaticCheck.IsCompleted)
            {
                return;
            }

            // Kept, so that disposing waits for a check that may still store its time.
            _automaticCheck = RunAutomaticUpdateCheckAsync();
        }
    }

    private async Task RunAutomaticUpdateCheckAsync()
    {
        try
        {
            UpdateCheckResult result = await CheckForUpdateAsync(CancellationToken.None).ConfigureAwait(false);
            UpdateSettings update = _current.Update;
            if (update.CheckAutomatically && result is { FailureKey: null, IsUpToDate: false, LatestVersion: { } latest }
                && !string.Equals(latest, update.SkippedVersion, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation("A newer release is available: {Version}.", latest);
                _notices.Raise(EngineNoticeRequest.Create(
                    EngineNoticeKind.UpdateAvailable,
                    ("latest.version", latest),
                    ("download.page", result.DownloadPage?.AbsoluteUri ?? string.Empty)) with { RepeatKey = "update:" + latest });
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "The automatic update check failed.");
        }
        finally
        {
            ScheduleAutomaticUpdateCheck();
        }
    }
}
