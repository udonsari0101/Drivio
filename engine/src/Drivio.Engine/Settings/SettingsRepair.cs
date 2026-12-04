using Drivio.Core.Settings;

namespace Drivio.Engine.Settings;

/// <summary>
/// Repairs settings documents setting by setting: replaces missing sections of a hand-edited document, and
/// takes the value of every setting the validator rejects from another document (the defaults after a
/// load; the settings in force for an import). Pure and thread-safe.
/// </summary>
internal static class SettingsRepair
{
    private const int MaxRounds = 4;

    private static readonly Dictionary<string, Func<AppSettings, AppSettings, AppSettings>> Copiers = BuildCopiers();

    /// <summary>
    /// Replaces the members a hand-edited document may carry as <see langword="null"/> (sections, collections,
    /// required texts) by their defaults. Values that are present are kept as they are.
    /// </summary>
    public static AppSettings Normalize(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        ProxySettings proxy = settings.Proxy ?? new ProxySettings();
        ProxyEndpoint server = proxy.Server ?? new ProxyEndpoint();
        var applications = new Dictionary<string, ApplicationRegistration>(StringComparer.Ordinal);
        if (settings.Applications is not null)
        {
            foreach (KeyValuePair<string, ApplicationRegistration> pair in settings.Applications)
            {
                if (pair.Key is null || pair.Value is null)
                {
                    continue;
                }

                var values = new Dictionary<string, string>(StringComparer.Ordinal);
                if (pair.Value.Values is not null)
                {
                    foreach (KeyValuePair<string, string> value in pair.Value.Values)
                    {
                        if (value.Key is not null && value.Value is not null)
                        {
                            values[value.Key] = value.Value;
                        }
                    }
                }

                applications[pair.Key] = pair.Value with { Values = values.AsReadOnly() };
            }
        }

        BrowserSettings browser = settings.Browser ?? new BrowserSettings();
        return settings with
        {
            General = settings.General ?? new GeneralSettings(),
            Browser = browser with { BrowserId = browser.BrowserId ?? BrowserSettings.DefaultBrowserId },
            Language = settings.Language ?? new LanguageSettings(),
            Appearance = settings.Appearance ?? new AppearanceSettings(),
            Cache = settings.Cache ?? new AppCacheSettings(),
            Update = settings.Update ?? new UpdateSettings(),
            Proxy = proxy with
            {
                Server = server with { Host = server.Host ?? string.Empty, UserName = server.UserName ?? string.Empty },
                BypassRules = proxy.BypassRules is null ? [] : [.. proxy.BypassRules.Where(rule => rule is not null)],
            },
            Lock = settings.Lock ?? new LockSettings(),
            QuickOperations = settings.QuickOperations ?? new QuickOperationSettings(),
            DriveList = settings.DriveList ?? new DriveListSettings(),
            Service = settings.Service ?? new ServiceSettings(),
            Upload = settings.Upload ?? new UploadSettings(),
            Logging = settings.Logging ?? new LoggingSettings(),
            Applications = applications.AsReadOnly(),
        };
    }

    /// <summary>
    /// Takes the value of every setting the validator rejects from <paramref name="source"/>, until the
    /// document is valid.
    /// </summary>
    /// <param name="settings">The document to repair; normalised first.</param>
    /// <param name="source">Where the replacement values come from; must itself be valid.</param>
    /// <param name="revertedKeys">The identifiers (<see cref="SettingKeys"/>) of the settings that were replaced, in order.</param>
    /// <returns>A valid document. When a rejected setting cannot be repaired by itself, the whole of <paramref name="source"/> with the revision of <paramref name="settings"/>.</returns>
    public static AppSettings RevertInvalid(AppSettings settings, AppSettings source, out IReadOnlyList<string> revertedKeys)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(source);

        var reverted = new List<string>();
        AppSettings current = Normalize(settings);
        for (int round = 0; round < MaxRounds; round++)
        {
            SettingsValidationResult validation = AppSettingsValidator.Validate(current);
            if (validation.IsValid)
            {
                revertedKeys = reverted;
                return current;
            }

            foreach (SettingValidationError error in validation.Errors)
            {
                current = Copy(current, source, error.Key);
                if (!reverted.Contains(error.Key, StringComparer.Ordinal))
                {
                    reverted.Add(error.Key);
                }
            }
        }

        if (AppSettingsValidator.Validate(current).IsValid)
        {
            revertedKeys = reverted;
            return current;
        }

        revertedKeys = reverted;
        return source with { Revision = settings.Revision };
    }

    /// <summary>Takes one setting, named by its identifier, from another document.</summary>
    /// <param name="target">The document to change.</param>
    /// <param name="source">Where the value comes from.</param>
    /// <param name="key">A constant of <see cref="SettingKeys"/>, or the identifier of an application registration or of one of its fields.</param>
    /// <returns>The changed document; unchanged for an unknown identifier.</returns>
    public static AppSettings Copy(AppSettings target, AppSettings source, string key)
    {
        if (Copiers.TryGetValue(key, out Func<AppSettings, AppSettings, AppSettings>? copier))
        {
            return copier(target, source);
        }

        if (key.StartsWith(SettingKeys.ApplicationPrefix, StringComparison.Ordinal))
        {
            return CopyApplication(target, source, key[SettingKeys.ApplicationPrefix.Length..]);
        }

        return target;
    }

    private static AppSettings CopyApplication(AppSettings target, AppSettings source, string rest)
    {
        var applications = new Dictionary<string, ApplicationRegistration>(target.Applications, StringComparer.Ordinal);
        int dot = rest.IndexOf('.', StringComparison.Ordinal);
        if (dot < 0)
        {
            // The whole registration: take the source's, or drop it.
            if (source.GetApplication(rest) is { } registration)
            {
                applications[rest] = registration;
            }
            else
            {
                applications.Remove(rest);
            }

            return target with { Applications = applications.AsReadOnly() };
        }

        string applicationKey = rest[..dot];
        string fieldKey = rest[(dot + 1)..];
        if (!applications.TryGetValue(applicationKey, out ApplicationRegistration? existing))
        {
            return target;
        }

        var values = new Dictionary<string, string>(existing.Values, StringComparer.Ordinal);
        if (source.GetApplication(applicationKey)?.Values.TryGetValue(fieldKey, out string? value) == true)
        {
            values[fieldKey] = value;
        }
        else
        {
            values.Remove(fieldKey);
        }

        applications[applicationKey] = existing with { Values = values.AsReadOnly() };
        return target with { Applications = applications.AsReadOnly() };
    }

    private static Dictionary<string, Func<AppSettings, AppSettings, AppSettings>> BuildCopiers()
    {
        // Settings that the validator checks together are copied together: the proxy endpoint as a whole
        // (host and port are required by the kind), the cache size limit with its switch.
        static AppSettings ProxyServer(AppSettings t, AppSettings s) => t with { Proxy = t.Proxy with { Server = s.Proxy.Server } };
        static AppSettings CacheSize(AppSettings t, AppSettings s) =>
            t with { Cache = t.Cache with { LimitSize = s.Cache.LimitSize, SizeLimitGigabytes = s.Cache.SizeLimitGigabytes } };

        return new Dictionary<string, Func<AppSettings, AppSettings, AppSettings>>(StringComparer.Ordinal)
        {
            [SettingKeys.SchemaVersion] = (t, s) => t with { SchemaVersion = s.SchemaVersion },
            [SettingKeys.StartWithWindows] = (t, s) => t with { General = t.General with { StartWithWindows = s.General.StartWithWindows } },
            [SettingKeys.OpenExplorerOnConnect] = (t, s) => t with { General = t.General with { OpenFileManagerOnConnect = s.General.OpenFileManagerOnConnect } },
            [SettingKeys.OpenExplorerOnAutomaticConnect] = (t, s) => t with { General = t.General with { OpenFileManagerOnAutomaticConnect = s.General.OpenFileManagerOnAutomaticConnect } },
            [SettingKeys.DriveIcons] = (t, s) => t with { General = t.General with { UseStorageDriveIcons = s.General.UseStorageDriveIcons } },
            [SettingKeys.BrowserPrivate] = (t, s) => t with { Browser = t.Browser with { UsePrivateWindow = s.Browser.UsePrivateWindow } },
            [SettingKeys.BrowserId] = (t, s) => t with { Browser = t.Browser with { BrowserId = s.Browser.BrowserId } },
            [SettingKeys.Language] = (t, s) => t with { Language = t.Language with { Language = s.Language.Language } },
            [SettingKeys.LanguageFile] = (t, s) => t with { Language = t.Language with { CustomLanguageFile = s.Language.CustomLanguageFile } },
            [SettingKeys.Font] = (t, s) => t with { Appearance = t.Appearance with { FontFamily = s.Appearance.FontFamily } },
            [SettingKeys.Theme] = (t, s) => t with { Appearance = t.Appearance with { Theme = s.Appearance.Theme } },
            [SettingKeys.PosixFileMode] = (t, s) => t with { General = t.General with { PosixFileMode = s.General.PosixFileMode } },
            [SettingKeys.PosixDirectoryMode] = (t, s) => t with { General = t.General with { PosixDirectoryMode = s.General.PosixDirectoryMode } },
            [SettingKeys.CliSort] = (t, s) => t with { DriveList = t.DriveList with { CliSort = s.DriveList.CliSort } },
            [SettingKeys.CacheFolder] = (t, s) => t with { Cache = t.Cache with { Folder = s.Cache.Folder } },
            [SettingKeys.CacheReadLifetime] = (t, s) => t with { Cache = t.Cache with { ReadLifetimeSeconds = s.Cache.ReadLifetimeSeconds } },
            [SettingKeys.CacheWriteLifetime] = (t, s) => t with { Cache = t.Cache with { WriteLifetimeSeconds = s.Cache.WriteLifetimeSeconds } },
            [SettingKeys.CacheLimitSize] = CacheSize,
            [SettingKeys.CacheSizeLimit] = CacheSize,
            [SettingKeys.CacheEncrypt] = (t, s) => t with { Cache = t.Cache with { EncryptContent = s.Cache.EncryptContent } },
            [SettingKeys.CacheRetain] = (t, s) => t with { Cache = t.Cache with { RetainAcrossSessions = s.Cache.RetainAcrossSessions } },
            [SettingKeys.CacheRetainedLifetime] = (t, s) => t with { Cache = t.Cache with { RetainedLifetimeSeconds = s.Cache.RetainedLifetimeSeconds } },
            [SettingKeys.CacheMinFreeSpace] = (t, s) => t with { Cache = t.Cache with { MinFreeDiskSpaceBytes = s.Cache.MinFreeDiskSpaceBytes } },
            [SettingKeys.CacheLowSpaceWarning] = (t, s) => t with { Cache = t.Cache with { LowDiskSpaceWarningBytes = s.Cache.LowDiskSpaceWarningBytes } },
            [SettingKeys.UpdateCheck] = (t, s) => t with { Update = t.Update with { CheckAutomatically = s.Update.CheckAutomatically } },
            [SettingKeys.UpdateInterval] = (t, s) => t with { Update = t.Update with { IntervalHours = s.Update.IntervalHours } },
            [SettingKeys.UpdatePrereleases] = (t, s) => t with { Update = t.Update with { IncludePrereleases = s.Update.IncludePrereleases } },
            [SettingKeys.ProxyType] = ProxyServer,
            [SettingKeys.ProxyHost] = ProxyServer,
            [SettingKeys.ProxyPort] = ProxyServer,
            [SettingKeys.ProxyUser] = ProxyServer,
            [SettingKeys.ProxyKeyFile] = ProxyServer,
            [SettingKeys.ProxyBypass] = (t, s) => t with { Proxy = t.Proxy with { BypassRules = s.Proxy.BypassRules } },
            [SettingKeys.ProxyBypassLocal] = (t, s) => t with { Proxy = t.Proxy with { BypassLocalAddresses = s.Proxy.BypassLocalAddresses } },
            [SettingKeys.LockEnabled] = (t, s) => t with { Lock = t.Lock with { Enabled = s.Lock.Enabled } },
            [SettingKeys.LockIdleTime] = (t, s) => t with { Lock = t.Lock with { IdleTimeSeconds = s.Lock.IdleTimeSeconds } },
            [SettingKeys.LockDisconnectOnIdle] = (t, s) => t with { Lock = t.Lock with { DisconnectOnIdle = s.Lock.DisconnectOnIdle } },
            [SettingKeys.LockDisconnectOnManualLock] = (t, s) => t with { Lock = t.Lock with { DisconnectOnManualLock = s.Lock.DisconnectOnManualLock } },
            [SettingKeys.LockConnectAfterUnlock] = (t, s) => t with { Lock = t.Lock with { ConnectAfterUnlock = s.Lock.ConnectAfterUnlock } },
            [SettingKeys.LockAtStart] = (t, s) => t with { Lock = t.Lock with { LockAtStart = s.Lock.LockAtStart } },
            [SettingKeys.QuickOpsEnabled] = (t, s) => t with { QuickOperations = t.QuickOperations with { Enabled = s.QuickOperations.Enabled } },
            [SettingKeys.QuickOpsThreads] = (t, s) => t with { QuickOperations = t.QuickOperations with { Parallelism = s.QuickOperations.Parallelism } },
            [SettingKeys.QuickOpsDefaultAction] = (t, s) => t with { QuickOperations = t.QuickOperations with { DefaultAction = s.QuickOperations.DefaultAction } },
            [SettingKeys.QuickOpsConflict] = (t, s) => t with { QuickOperations = t.QuickOperations with { ConflictPolicy = s.QuickOperations.ConflictPolicy } },
            [SettingKeys.SortField] = (t, s) => t with { DriveList = t.DriveList with { SortField = s.DriveList.SortField } },
            [SettingKeys.SortDirection] = (t, s) => t with { DriveList = t.DriveList with { Direction = s.DriveList.Direction } },
            [SettingKeys.ConnectPublicDrivesAtBoot] = (t, s) => t with { Service = t.Service with { ConnectPublicDrivesAtBoot = s.Service.ConnectPublicDrivesAtBoot } },
            [SettingKeys.UploadImmediately] = (t, s) => t with { Upload = t.Upload with { UploadImmediately = s.Upload.UploadImmediately } },
            [SettingKeys.LogLevel] = (t, s) => t with { Logging = t.Logging with { Level = s.Logging.Level } },
            [SettingKeys.LogRedact] = (t, s) => t with { Logging = t.Logging with { RedactSensitiveData = s.Logging.RedactSensitiveData } },
            [SettingKeys.LogRetainedFiles] = (t, s) => t with { Logging = t.Logging with { RetainedFileCount = s.Logging.RetainedFileCount } },
            [SettingKeys.LogMaxFileSize] = (t, s) => t with { Logging = t.Logging with { MaxFileSizeMegabytes = s.Logging.MaxFileSizeMegabytes } },
        };
    }
}
