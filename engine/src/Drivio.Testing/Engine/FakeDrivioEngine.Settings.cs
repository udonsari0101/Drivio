using System.Globalization;
using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Security;
using Drivio.Core.Settings;

namespace Drivio.Testing.Engine;

public sealed partial class FakeDrivioEngine
{
    /// <summary>The settings document, presentation, application secrets and the update check.</summary>
    internal sealed class SettingsService : IEngineSettingsService
    {
        private readonly FakeDrivioEngine _engine;
        private AppSettings _current;
        private AppSettings? _lastObtained;
        private PresentationSettings _presentation = PresentationSettings.Default;
        private string _windowsLanguage;
        private long _languageFileRevision;
        private LanguageFileState _languageFile;

        public SettingsService(FakeDrivioEngine engine, AppSettings initial)
        {
            _engine = engine;
            _windowsLanguage = engine.Options.WindowsLanguage;
            _current = initial with { Lock = initial.Lock with { Enabled = engine.Options.Pin is not null } };
            _lastObtained = _current;
            _languageFile = _current.Language.CustomLanguageFile is { } path ? FileState(path, out _) : LanguageFileState.None;
            _presentation = Resolve(_current);
        }

        public event EventHandler<AppSettingsChangedEventArgs>? Changed;

        public event EventHandler<EngineEventArgs<PresentationSettings>>? PresentationChanged;

        public AppSettings Current
        {
            get
            {
                lock (_engine.Gate)
                {
                    if (_engine.Guard(GuardedOperation.ViewSettings) is not null)
                    {
                        return _lastObtained ?? AppSettings.Default;
                    }

                    _lastObtained = _current;
                    return _current;
                }
            }
        }

        public PresentationSettings Presentation => Volatile.Read(ref _presentation);

        internal AppSettings Stored
        {
            get
            {
                lock (_engine.Gate)
                {
                    return _current;
                }
            }
        }

        public ValueTask<AppSettings> GetAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Current);
        }

        public ValueTask<SettingsUpdateResult> UpdateAsync(AppSettings settings, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(settings);
            return ApplyAsync(settings, checkRevision: true, cancellationToken);
        }

        public ValueTask<SettingsUpdateResult> UpdateSectionsAsync(AppSettings settings, SettingsSections sections, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(settings);
            AppSettings merged;
            lock (_engine.Gate)
            {
                merged = CopySections(_current, settings, sections);
            }

            return ApplyAsync(merged, checkRevision: false, cancellationToken);
        }

        public ValueTask<SettingsUpdateResult> ResetSectionsAsync(SettingsSections sections, CancellationToken cancellationToken)
        {
            AppSettings merged;
            lock (_engine.Gate)
            {
                merged = CopySections(_current, AppSettings.Default, sections);
                merged = merged with { Lock = merged.Lock with { Enabled = _current.Lock.Enabled } };
            }

            return ApplyAsync(merged, checkRevision: false, cancellationToken);
        }

        public ValueTask<IReadOnlyList<LanguageInfo>> GetLanguagesAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<IReadOnlyList<LanguageInfo>>([.. LanguageSettings.BuiltInLanguages.Select(name =>
            {
                CultureInfo culture = CultureInfo.GetCultureInfo(name);
                return new LanguageInfo(name, culture.NativeName, culture.EnglishName, culture.TextInfo.IsRightToLeft);
            })]);
        }

        public ValueTask<SettingsUpdateResult> ApplyLanguageAsync(string? language, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (language is not null && !LanguageSettings.BuiltInLanguages.Contains(language, StringComparer.OrdinalIgnoreCase))
            {
                return ValueTask.FromResult(new SettingsUpdateResult
                {
                    Outcome = SettingsUpdateOutcome.Invalid,
                    Settings = Current,
                    Validation = new SettingsValidationResult(
                    [
                        new SettingValidationError
                        {
                            Key = SettingKeys.Language,
                            Code = SettingValidationCode.InvalidValue,
                            MessageKey = SettingsStringKeys.Validation.InvalidValue,
                        },
                    ]),
                });
            }

            AppSettings current = Stored;
            return UpdateSectionsAsync(current with { Language = current.Language with { Language = language } }, SettingsSections.Language, cancellationToken);
        }

        public async ValueTask<LanguageFileResult> ApplyLanguageFileAsync(string? filePath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int entries = 0;
            LanguageFileState state = filePath is null ? LanguageFileState.None : FileState(filePath, out entries);
            if (state is not (LanguageFileState.Loaded or LanguageFileState.None))
            {
                return new LanguageFileResult { State = state, Detail = "The file cannot be used." };
            }

            AppSettings current = Stored;
            SettingsUpdateResult update = await UpdateSectionsAsync(
                current with { Language = current.Language with { CustomLanguageFile = filePath } }, SettingsSections.Language, cancellationToken).ConfigureAwait(false);
            if (update.Succeeded)
            {
                lock (_engine.Gate)
                {
                    _languageFile = state;
                    _languageFileRevision++;
                    Publish();
                }
            }

            return new LanguageFileResult { State = state, EntryCount = entries, Update = update };
        }

        public ValueTask<LanguageFileResult> ReloadLanguageFileAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_engine.Gate)
            {
                string? path = _current.Language.CustomLanguageFile;
                int entries = 0;
                LanguageFileState state = path is null ? LanguageFileState.None : FileState(path, out entries);
                _languageFile = state;
                _languageFileRevision++;
                Publish();
                return ValueTask.FromResult(new LanguageFileResult { State = state, EntryCount = entries });
            }
        }

        public ValueTask<SettingsUpdateResult> ApplyFontAsync(string? fontFamily, CancellationToken cancellationToken)
        {
            AppSettings current = Stored;
            return UpdateSectionsAsync(current with { Appearance = current.Appearance with { FontFamily = fontFamily } }, SettingsSections.Appearance, cancellationToken);
        }

        public async ValueTask<UpdateCheckResult> CheckForUpdateAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _engine.StepDelayAsync(cancellationToken).ConfigureAwait(false);
            UpdateCheckResult result = _engine.Options.UpdateCheck;
            AppSettings current = Stored;
            if (_engine.Guard(GuardedOperation.ChangeSettings) is null)
            {
                await UpdateSectionsAsync(current with { Update = current.Update with { LastCheckedUtc = _engine.Now } }, SettingsSections.Update, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (result.FailureKey is null && !result.IsUpToDate)
            {
                _engine.NotificationsImpl.Raise(EngineNoticeKind.UpdateAvailable, null, ("version", result.LatestVersion ?? string.Empty));
            }

            return result;
        }

        public ValueTask<SettingsUpdateOutcome> SetSecretAsync(string secretKey, string? value, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(secretKey);
            cancellationToken.ThrowIfCancellationRequested();
            if (_engine.Guard(GuardedOperation.ChangeSettings) is not null)
            {
                return ValueTask.FromResult(SettingsUpdateOutcome.Locked);
            }

            bool managed = secretKey is AppSecretKeys.ProxyPassword or AppSecretKeys.ProxyPrivateKey or AppSecretKeys.ProxyKeyPassphrase
                || AppSecretKeys.TryParseApplication(secretKey, out _, out _);
            if (!managed || AppSecretKeys.IsLockKey(secretKey))
            {
                return ValueTask.FromResult(SettingsUpdateOutcome.NotAllowed);
            }

            try
            {
                _engine.Secrets.Set(SecretScope.Application, secretKey, value);
                return ValueTask.FromResult(SettingsUpdateOutcome.Applied);
            }
            catch (SecretStoreException exception)
            {
                _engine.Logger.LogWarning(exception, "An application secret could not be stored.");
                return ValueTask.FromResult(SettingsUpdateOutcome.StoreFailed);
            }
        }

        public ValueTask<IReadOnlySet<string>> GetStoredSecretKeysAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_engine.Guard(GuardedOperation.ViewSettings) is { } locked)
            {
                throw new EngineException(locked);
            }

            return ValueTask.FromResult<IReadOnlySet<string>>(
                new HashSet<string>(_engine.Secrets.GetKeys(SecretScope.Application).Where(key => !AppSecretKeys.IsLockKey(key)), StringComparer.Ordinal));
        }

        public ValueTask<ProxyEndpoint?> ReadSystemProxyAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(_engine.Options.SystemProxy);
        }

        public async ValueTask<ProxyCheckResult> CheckProxyAsync(ProxyEndpoint endpoint, string? password, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(endpoint);
            cancellationToken.ThrowIfCancellationRequested();
            await _engine.StepDelayAsync(cancellationToken).ConfigureAwait(false);
            return _engine.Options.ProxyReachable
                ? new ProxyCheckResult { Reachable = true }
                : new ProxyCheckResult { Reachable = false, FailureKey = SettingsStringKeys.Proxy.ErrorUnreachable, Detail = "The simulated proxy does not answer." };
        }

        public ValueTask<IReadOnlyList<InstalledBrowser>> GetInstalledBrowsersAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(_engine.Options.Browsers);
        }

        public ValueTask<AutostartState> GetAutostartStateAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Stored.General.StartWithWindows ? AutostartState.Enabled : AutostartState.NotRegistered);
        }

        // ------------------------------------------------------------------ internal

        internal void SetWindowsLanguage(string language)
        {
            lock (_engine.Gate)
            {
                _windowsLanguage = language;
                Publish();
            }
        }

        /// <summary>The lock opened: every client is told the document in force once.</summary>
        internal void Unlocked()
        {
            lock (_engine.Gate)
            {
                AppSettings previous = _lastObtained ?? AppSettings.Default;
                _lastObtained = _current;
                RaiseChanged(previous, _current, previous.GetChangedSections(_current));
            }
        }

        /// <summary>Switches the lock's enabled flag, which only the lock may change.</summary>
        internal async ValueTask<bool> SetLockEnabledAsync(bool enabled)
        {
            AppSettings next;
            lock (_engine.Gate)
            {
                next = _current with { Lock = _current.Lock with { Enabled = enabled }, Revision = _current.Revision + 1 };
            }

            if (await _engine.SettingsStore.SaveAsync(next, CancellationToken.None).ConfigureAwait(false) is not null)
            {
                return false;
            }

            lock (_engine.Gate)
            {
                AppSettings previous = _current;
                _current = next;
                if (_engine.Guard(GuardedOperation.ViewSettings) is null)
                {
                    _lastObtained = next;
                    RaiseChanged(previous, next, SettingsSections.Lock);
                }
            }

            return true;
        }

        private async ValueTask<SettingsUpdateResult> ApplyAsync(AppSettings settings, bool checkRevision, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AppSettings next;
            SettingsSections changed;
            lock (_engine.Gate)
            {
                if (_engine.Guard(GuardedOperation.ChangeSettings) is not null)
                {
                    return new SettingsUpdateResult { Outcome = SettingsUpdateOutcome.Locked, Settings = _lastObtained ?? AppSettings.Default };
                }

                if (checkRevision && settings.Revision != _current.Revision)
                {
                    return new SettingsUpdateResult { Outcome = SettingsUpdateOutcome.RevisionConflict, Settings = _current };
                }

                SettingsValidationResult validation = AppSettingsValidator.Validate(settings);
                if (!validation.IsValid)
                {
                    return new SettingsUpdateResult { Outcome = SettingsUpdateOutcome.Invalid, Settings = _current, Validation = validation };
                }

                if (settings.Lock.Enabled != _current.Lock.Enabled)
                {
                    return new SettingsUpdateResult { Outcome = SettingsUpdateOutcome.NotAllowed, Settings = _current };
                }

                changed = _current.GetChangedSections(settings);
                if (changed == SettingsSections.None)
                {
                    return new SettingsUpdateResult { Outcome = SettingsUpdateOutcome.Unchanged, Settings = _current };
                }

                next = settings with { Revision = _current.Revision + 1, SchemaVersion = SettingsSchema.CurrentVersion };
            }

            if (await _engine.SettingsStore.SaveAsync(next, cancellationToken).ConfigureAwait(false) is not null)
            {
                return new SettingsUpdateResult { Outcome = SettingsUpdateOutcome.StoreFailed, Settings = Stored };
            }

            bool reconnect;
            lock (_engine.Gate)
            {
                if (next.Revision != _current.Revision + 1)
                {
                    return new SettingsUpdateResult { Outcome = SettingsUpdateOutcome.RevisionConflict, Settings = _current };
                }

                AppSettings previous = _current;
                _current = next;
                _lastObtained = next;
                reconnect = next.RequiresDriveReconnect(previous);
                RaiseChanged(previous, next, changed);
                if ((changed & (SettingsSections.Language | SettingsSections.Appearance)) != 0)
                {
                    Publish();
                }
            }

            if (reconnect)
            {
                _engine.ReconnectConnectedDrives();
            }

            return new SettingsUpdateResult { Outcome = SettingsUpdateOutcome.Applied, Settings = next, ChangedSections = changed };
        }

        private void RaiseChanged(AppSettings previous, AppSettings current, SettingsSections sections)
        {
            EventHandler<AppSettingsChangedEventArgs>? handler = Changed;
            if (handler is null)
            {
                return;
            }

            var args = new AppSettingsChangedEventArgs(previous, current, sections);
            foreach (EventHandler<AppSettingsChangedEventArgs> single in handler.GetInvocationList().Cast<EventHandler<AppSettingsChangedEventArgs>>())
            {
                _engine.Invoke(() => single(_engine, args));
            }
        }

        private void Publish()
        {
            PresentationSettings next = Resolve(_current);
            if (next == _presentation)
            {
                return;
            }

            Volatile.Write(ref _presentation, next);
            _engine.Raise(PresentationChanged, _engine, next);
        }

        private PresentationSettings Resolve(AppSettings settings)
        {
            string? wanted = settings.Language.Language;
            string language = settings.Language.Resolve(_windowsLanguage);
            return new PresentationSettings
            {
                Language = language,
                FollowsWindows = wanted is null,
                IsRightToLeft = CultureInfo.GetCultureInfo(language).TextInfo.IsRightToLeft,
                FontFamily = settings.Appearance.FontFamily,
                Theme = settings.Appearance.Theme,
                LanguageFilePath = settings.Language.CustomLanguageFile,
                LanguageFile = settings.Language.CustomLanguageFile is null ? LanguageFileState.None : _languageFile,
                LanguageFileRevision = _languageFileRevision,
                SettingsRevision = settings.Revision,
            };
        }

        private LanguageFileState FileState(string path, out int entries)
        {
            entries = 0;
            if (!_engine.Options.LanguageFiles.TryGetValue(path, out int count))
            {
                return LanguageFileState.NotFound;
            }

            if (count < 0)
            {
                return LanguageFileState.InvalidFormat;
            }

            entries = count;
            return LanguageFileState.Loaded;
        }

        private static AppSettings CopySections(AppSettings target, AppSettings source, SettingsSections sections)
        {
            bool Has(SettingsSections flag) => (sections & flag) != 0;
            return target with
            {
            General = Has(SettingsSections.General) ? source.General : target.General,
            Browser = Has(SettingsSections.Browser) ? source.Browser : target.Browser,
            Language = Has(SettingsSections.Language) ? source.Language : target.Language,
            Appearance = Has(SettingsSections.Appearance) ? source.Appearance : target.Appearance,
            Cache = Has(SettingsSections.Cache) ? source.Cache : target.Cache,
            Update = Has(SettingsSections.Update) ? source.Update : target.Update,
            Proxy = Has(SettingsSections.Proxy) ? source.Proxy : target.Proxy,
            Lock = Has(SettingsSections.Lock) ? source.Lock with { Enabled = target.Lock.Enabled } : target.Lock,
            QuickOperations = Has(SettingsSections.QuickOperations) ? source.QuickOperations : target.QuickOperations,
            DriveList = Has(SettingsSections.DriveList) ? source.DriveList : target.DriveList,
            Service = Has(SettingsSections.Service) ? source.Service : target.Service,
            Upload = Has(SettingsSections.Upload) ? source.Upload : target.Upload,
            Logging = Has(SettingsSections.Logging) ? source.Logging : target.Logging,
            Applications = Has(SettingsSections.Applications) ? source.Applications : target.Applications,
            };
        }
    }

    /// <summary>Disconnects and connects again every connected drive, as a change of the cache folder or its encryption demands.</summary>
    internal void ReconnectConnectedDrives()
    {
        Guid[] connected;
        lock (_gate)
        {
            connected = [.. OrderedEntries().Where(entry => entry.Status.State == DriveState.Connected).Select(entry => entry.Definition.Id)];
        }

        foreach (Guid id in connected)
        {
            _ = Task.Run(async () =>
            {
                DriveOperationResult disconnected = await _driveManager.DisconnectCoreAsync(
                    id, new DriveDisconnectOptions { Force = true, Origin = DriveCommandOrigin.Automatic }, CancellationToken.None, guard: false).ConfigureAwait(false);
                if (disconnected.Succeeded)
                {
                    await _driveManager.ConnectCoreAsync(
                        id, new DriveConnectOptions { Interactive = false, Origin = DriveCommandOrigin.Automatic }, CancellationToken.None, signIn: false, guard: false)
                        .ConfigureAwait(false);
                }
            });
        }
    }
}
