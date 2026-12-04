using System.Globalization;
using System.Text.Json.Serialization;
using Drivio.Core.Providers;

namespace Drivio.Core.Settings;

/// <summary>
/// Stable identifiers of the application settings: the names validation errors, change notifications and
/// the settings page use to point at one setting. They are identifiers, not user-interface text (the
/// captions are in <see cref="SettingsStringKeys"/>), and they are not the JSON member names.
/// </summary>
public static class SettingKeys
{
    /// <summary>The schema version of the document.</summary>
    public const string SchemaVersion = "schemaVersion";

    /// <summary><see cref="GeneralSettings.StartWithWindows"/>.</summary>
    public const string StartWithWindows = "startWithWindows";

    /// <summary><see cref="GeneralSettings.OpenFileManagerOnConnect"/>.</summary>
    public const string OpenExplorerOnConnect = "openExplorerOnConnect";

    /// <summary><see cref="GeneralSettings.OpenFileManagerOnAutomaticConnect"/>.</summary>
    public const string OpenExplorerOnAutomaticConnect = "openExplorerOnAutoConnect";

    /// <summary><see cref="GeneralSettings.UseStorageDriveIcons"/>.</summary>
    public const string DriveIcons = "driveIcons";

    /// <summary><see cref="BrowserSettings.UsePrivateWindow"/>.</summary>
    public const string BrowserPrivate = "browser.private";

    /// <summary><see cref="BrowserSettings.BrowserId"/>.</summary>
    public const string BrowserId = "browser.id";

    /// <summary><see cref="LanguageSettings.Language"/>.</summary>
    public const string Language = "language";

    /// <summary><see cref="LanguageSettings.CustomLanguageFile"/>.</summary>
    public const string LanguageFile = "languageFile";

    /// <summary><see cref="AppearanceSettings.FontFamily"/>.</summary>
    public const string Font = "font";

    /// <summary><see cref="AppearanceSettings.Theme"/>.</summary>
    public const string Theme = "theme";

    /// <summary><see cref="AppCacheSettings.Folder"/>.</summary>
    public const string CacheFolder = "cache.folder";

    /// <summary><see cref="AppCacheSettings.ReadLifetimeSeconds"/>.</summary>
    public const string CacheReadLifetime = "cache.readLifetimeSec";

    /// <summary><see cref="AppCacheSettings.WriteLifetimeSeconds"/>.</summary>
    public const string CacheWriteLifetime = "cache.writeLifetimeSec";

    /// <summary><see cref="AppCacheSettings.LimitSize"/>.</summary>
    public const string CacheLimitSize = "cache.limitSize";

    /// <summary><see cref="AppCacheSettings.SizeLimitGigabytes"/>.</summary>
    public const string CacheSizeLimit = "cache.sizeLimitGb";

    /// <summary><see cref="AppCacheSettings.EncryptContent"/>.</summary>
    public const string CacheEncrypt = "cache.encrypt";

    /// <summary><see cref="AppCacheSettings.RetainAcrossSessions"/>.</summary>
    public const string CacheRetain = "cache.retain";

    /// <summary><see cref="AppCacheSettings.RetainedLifetimeSeconds"/>.</summary>
    public const string CacheRetainedLifetime = "cache.retainedLifetimeSec";

    /// <summary><see cref="AppCacheSettings.MinFreeDiskSpaceBytes"/>.</summary>
    public const string CacheMinFreeSpace = "cache.minFreeBytes";

    /// <summary><see cref="AppCacheSettings.LowDiskSpaceWarningBytes"/>.</summary>
    public const string CacheLowSpaceWarning = "cache.lowSpaceWarningBytes";

    /// <summary><see cref="UpdateSettings.CheckAutomatically"/>.</summary>
    public const string UpdateCheck = "update.check";

    /// <summary><see cref="UpdateSettings.IntervalHours"/>.</summary>
    public const string UpdateInterval = "update.intervalHours";

    /// <summary><see cref="UpdateSettings.IncludePrereleases"/>.</summary>
    public const string UpdatePrereleases = "update.prereleases";

    /// <summary><see cref="UpdateSettings.FeedAddress"/>.</summary>
    public const string UpdateFeed = "update.feedAddress";

    /// <summary><see cref="ProxyEndpoint.Kind"/> of the application's proxy.</summary>
    public const string ProxyType = "proxy.type";

    /// <summary><see cref="ProxyEndpoint.Host"/> of the application's proxy.</summary>
    public const string ProxyHost = "proxy.host";

    /// <summary><see cref="ProxyEndpoint.Port"/> of the application's proxy.</summary>
    public const string ProxyPort = "proxy.port";

    /// <summary><see cref="ProxyEndpoint.UserName"/> of the application's proxy.</summary>
    public const string ProxyUser = "proxy.user";

    /// <summary>The password of the application's proxy (a secret; the key only names the input).</summary>
    public const string ProxyPassword = "proxy.password";

    /// <summary><see cref="ProxyEndpoint.KeyFilePath"/> of the application's proxy.</summary>
    public const string ProxyKeyFile = "proxy.keyFile";

    /// <summary><see cref="ProxySettings.BypassRules"/>.</summary>
    public const string ProxyBypass = "proxy.bypass";

    /// <summary><see cref="ProxySettings.BypassLocalAddresses"/>.</summary>
    public const string ProxyBypassLocal = "proxy.bypassLocal";

    /// <summary><see cref="LockSettings.Enabled"/>.</summary>
    public const string LockEnabled = "lock.enabled";

    /// <summary><see cref="LockSettings.IdleTimeSeconds"/>.</summary>
    public const string LockIdleTime = "lock.idleTimeSec";

    /// <summary><see cref="LockSettings.DisconnectOnIdle"/>.</summary>
    public const string LockDisconnectOnIdle = "lock.disconnectOnIdle";

    /// <summary><see cref="LockSettings.DisconnectOnManualLock"/>.</summary>
    public const string LockDisconnectOnManualLock = "lock.disconnectOnManualLock";

    /// <summary><see cref="LockSettings.ConnectAfterUnlock"/>.</summary>
    public const string LockConnectAfterUnlock = "lock.connectAfterUnlock";

    /// <summary><see cref="LockSettings.LockAtStart"/>.</summary>
    public const string LockAtStart = "lock.atStart";

    /// <summary><see cref="QuickOperationSettings.Enabled"/>.</summary>
    public const string QuickOpsEnabled = "quickOps.enabled";

    /// <summary><see cref="QuickOperationSettings.Parallelism"/>.</summary>
    public const string QuickOpsThreads = "quickOps.threads";

    /// <summary><see cref="QuickOperationSettings.DefaultAction"/>.</summary>
    public const string QuickOpsDefaultAction = "quickOps.defaultAction";

    /// <summary><see cref="QuickOperationSettings.ConflictPolicy"/>.</summary>
    public const string QuickOpsConflict = "quickOps.conflict";

    /// <summary><see cref="DriveListSettings.SortField"/>.</summary>
    public const string SortField = "sort.field";

    /// <summary>Default CLI list sort.</summary>
    public const string CliSort = "sort.cli";

    /// <summary>Permission bits for files on new POSIX mounts.</summary>
    public const string PosixFileMode = "general.posixFileMode";

    /// <summary>Permission bits for directories on new POSIX mounts.</summary>
    public const string PosixDirectoryMode = "general.posixDirectoryMode";

    /// <summary><see cref="DriveListSettings.Direction"/>.</summary>
    public const string SortDirection = "sort.direction";

    /// <summary><see cref="ServiceSettings.ConnectPublicDrivesAtBoot"/>.</summary>
    public const string ConnectPublicDrivesAtBoot = "service.connectPublicAtBoot";

    /// <summary><see cref="UploadSettings.UploadImmediately"/>.</summary>
    public const string UploadImmediately = "upload.immediately";

    /// <summary><see cref="LoggingSettings.Level"/>.</summary>
    public const string LogLevel = "log.level";

    /// <summary><see cref="LoggingSettings.RedactSensitiveData"/>.</summary>
    public const string LogRedact = "log.redact";

    /// <summary><see cref="LoggingSettings.RetainedFileCount"/>.</summary>
    public const string LogRetainedFiles = "log.retainedFiles";

    /// <summary><see cref="LoggingSettings.MaxFileSizeMegabytes"/>.</summary>
    public const string LogMaxFileSize = "log.maxFileSizeMb";

    /// <summary>Prefix of the identifiers of application registrations; see <see cref="Application(string)"/>.</summary>
    public const string ApplicationPrefix = "applications.";

    /// <summary>The identifier of one application registration: <see cref="ApplicationPrefix"/> + its key.</summary>
    /// <param name="applicationKey">A key of <see cref="ApplicationKeys"/>.</param>
    /// <returns>For example <c>applications.google</c>.</returns>
    public static string Application(string applicationKey) => ApplicationPrefix + applicationKey;

    /// <summary>The identifier of one field of an application registration.</summary>
    /// <param name="applicationKey">A key of <see cref="ApplicationKeys"/>.</param>
    /// <param name="fieldKey">A key of <see cref="ApplicationFieldKeys"/>.</param>
    /// <returns>For example <c>applications.google.clientId</c>.</returns>
    public static string Application(string applicationKey, string fieldKey) => ApplicationPrefix + applicationKey + "." + fieldKey;
}

/// <summary>The rule a setting violated.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SettingValidationCode>))]
public enum SettingValidationCode
{
    /// <summary>A value that must be present is missing or blank.</summary>
    Required = 0,

    /// <summary>A number is outside its range. Arguments: minimum, maximum.</summary>
    OutOfRange = 1,

    /// <summary>A text is longer than allowed. Argument: the limit.</summary>
    TooLong = 2,

    /// <summary>A text does not have the required form (culture name, host, bypass rule, undefined enumeration value).</summary>
    InvalidValue = 3,

    /// <summary>A path is not an absolute path on a lettered local disk.</summary>
    InvalidPath = 4,

    /// <summary>A list has more entries than allowed. Argument: the limit.</summary>
    TooMany = 5,

    /// <summary>A key names something the catalogue does not know (application registration, registration field).</summary>
    UnknownKey = 6,

    /// <summary>A secret value was found where only non-secret values may be stored.</summary>
    SecretNotAllowed = 7,

    /// <summary>The document was written by a newer build than this one.</summary>
    SchemaTooNew = 8,
}

/// <summary>One rejected setting.</summary>
public sealed record SettingValidationError
{
    /// <summary>The setting at fault: a constant of <see cref="SettingKeys"/>.</summary>
    public required string Key { get; init; }

    /// <summary>The rule that was violated.</summary>
    public required SettingValidationCode Code { get; init; }

    /// <summary>String key of the message (<see cref="SettingsStringKeys.Validation"/>).</summary>
    public required string MessageKey { get; init; }

    /// <summary>Values to insert into the message, in the order the message expects them. Invariant text; never <see langword="null"/>.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];
}

/// <summary>The outcome of validating application settings.</summary>
/// <param name="Errors">The rejected settings, in document order; at most one error per setting. Empty when everything is valid.</param>
public sealed record SettingsValidationResult(IReadOnlyList<SettingValidationError> Errors)
{
    /// <summary>The result of settings without errors.</summary>
    public static SettingsValidationResult Valid { get; } = new([]);

    /// <summary><see langword="true"/> when there is no error.</summary>
    [JsonIgnore]
    public bool IsValid => Errors.Count == 0;

    /// <summary>The error of the given setting, or <see langword="null"/> when that setting is valid.</summary>
    /// <param name="key">A constant of <see cref="SettingKeys"/>.</param>
    /// <returns>The error or <see langword="null"/>.</returns>
    public SettingValidationError? GetError(string key)
    {
        foreach (SettingValidationError error in Errors)
        {
            if (string.Equals(error.Key, key, StringComparison.Ordinal))
            {
                return error;
            }
        }

        return null;
    }
}

/// <summary>
/// The value rules of <see cref="AppSettings"/>. Pure and thread-safe; used by the settings page while the
/// user types and by the settings service before it stores a document.
/// </summary>
public static class AppSettingsValidator
{
    /// <summary>Checks a settings document.</summary>
    /// <remarks>
    /// Rules (ranges are the constants named on each member):
    /// <list type="bullet">
    /// <item><description><see cref="AppSettings.SchemaVersion"/> is not above <see cref="SettingsSchema.CurrentVersion"/>.</description></item>
    /// <item><description>Browser id: not blank, within its length limit.</description></item>
    /// <item><description>Language: <see langword="null"/> or a culture name of letters, digits and hyphens within its length limit. The language need not be built in.</description></item>
    /// <item><description>Custom language file and cache folder: <see langword="null"/> or an absolute path on a lettered disk (<c>X:\...</c>). Whether the disk is local and the folder usable is checked by the engine when the setting is applied.</description></item>
    /// <item><description>Font family: within its length limit, no control characters.</description></item>
    /// <item><description>Cache lifetimes, size limit, retained lifetime and disk-space thresholds: within their ranges; the size limit only when it is switched on.</description></item>
    /// <item><description>Update interval: within its range. Release-feed address: <see langword="null"/> or an absolute <c>https</c> address without user information, within its length limit.</description></item>
    /// <item><description>Proxy: with a kind other than none, host (no white space, within its length limit) and port (1-65535) are required; the port is otherwise 0-65535; user name within its limit; a key file path absolute; at most <see cref="ProxySettings.MaxBypassRules"/> bypass rules, each valid by <see cref="ProxyBypass.IsValidRule"/>.</description></item>
    /// <item><description>Lock idle time, quick-operation parallelism, log retention values: within their ranges.</description></item>
    /// <item><description>Enumeration members hold defined values.</description></item>
    /// <item><description>Application registrations: the key is one of <see cref="StorageCatalog.Applications"/>; each value belongs to a field of that registration's form, is not a secret field and is within its length limit.</description></item>
    /// </list>
    /// Missing required fields of an application registration are not an error here: an incomplete
    /// registration is valid to store and makes the provider fail with an invalid-configuration error.
    /// </remarks>
    /// <param name="settings">The document; must not be <see langword="null"/>.</param>
    /// <returns>The errors; never <see langword="null"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="settings"/> is <see langword="null"/>.</exception>
    public static SettingsValidationResult Validate(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var errors = new List<SettingValidationError>();

        if (settings.SchemaVersion > SettingsSchema.CurrentVersion)
        {
            Add(errors, SettingKeys.SchemaVersion, SettingValidationCode.SchemaTooNew, SettingsStringKeys.Validation.SchemaTooNew,
                Text(settings.SchemaVersion), Text(SettingsSchema.CurrentVersion));
        }

        ValidateGeneralSections(settings, errors);
        ValidateCache(settings.Cache, errors);
        ValidateProxy(settings.Proxy, errors);
        ValidateRanges(settings, errors);
        ValidateApplications(settings.Applications, errors);

        return errors.Count == 0 ? SettingsValidationResult.Valid : new SettingsValidationResult(errors);
    }

    /// <summary>
    /// Tells whether a text is acceptable as an absolute path on a lettered disk: <c>X:\</c> followed by at
    /// least one character, no forward slash, none of the characters Windows forbids in paths. Pure; the
    /// file system is not touched.
    /// </summary>
    /// <param name="path">The candidate; <see langword="null"/> or blank gives <see langword="false"/>.</param>
    /// <returns><see langword="true"/> when the text has that form.</returns>
    public static bool IsLocalAbsolutePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string trimmed = path.Trim();
        if (!OperatingSystem.IsWindows() && trimmed.StartsWith('/'))
        {
            return Drivio.Core.FileSystem.PosixMountPath.TryCanonical(trimmed, out string plain) && plain != "/";
        }

        if (trimmed.Length < 4 || !char.IsAsciiLetter(trimmed[0]) || trimmed[1] != ':' || trimmed[2] != '\\')
        {
            return false;
        }

        for (int i = 3; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (c < ' ' || c is '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
            {
                return false;
            }
        }

        return true;
    }

    private static void ValidateGeneralSections(AppSettings settings, List<SettingValidationError> errors)
    {
        string? browserId = settings.Browser.BrowserId;
        if (string.IsNullOrWhiteSpace(browserId))
        {
            Add(errors, SettingKeys.BrowserId, SettingValidationCode.Required, SettingsStringKeys.Validation.Required);
        }
        else if (browserId.Length > BrowserSettings.MaxBrowserIdLength)
        {
            Add(errors, SettingKeys.BrowserId, SettingValidationCode.TooLong, SettingsStringKeys.Validation.TooLong,
                Text(BrowserSettings.MaxBrowserIdLength));
        }

        if (settings.Language.Language is { } language && !IsCultureName(language))
        {
            Add(errors, SettingKeys.Language, SettingValidationCode.InvalidValue, SettingsStringKeys.Validation.InvalidLanguage);
        }

        if (settings.Language.CustomLanguageFile is { } languageFile && !IsLocalAbsolutePath(languageFile))
        {
            Add(errors, SettingKeys.LanguageFile, SettingValidationCode.InvalidPath, SettingsStringKeys.Validation.InvalidPath);
        }

        if (settings.Appearance.FontFamily is { } font)
        {
            if (font.Length > AppearanceSettings.MaxFontFamilyLength)
            {
                Add(errors, SettingKeys.Font, SettingValidationCode.TooLong, SettingsStringKeys.Validation.TooLong,
                    Text(AppearanceSettings.MaxFontFamilyLength));
            }
            else if (string.IsNullOrWhiteSpace(font) || ContainsControlCharacter(font))
            {
                Add(errors, SettingKeys.Font, SettingValidationCode.InvalidValue, SettingsStringKeys.Validation.InvalidValue);
            }
        }

        CheckRange(errors, SettingKeys.PosixFileMode, settings.General.PosixFileMode, 0, 511);
        if (settings.DriveList.CliSort is not (null or "label" or "path" or "state" or "storage" or "time"))
            Add(errors, SettingKeys.CliSort, SettingValidationCode.InvalidValue, SettingsStringKeys.Validation.InvalidValue);
        CheckRange(errors, SettingKeys.PosixDirectoryMode, settings.General.PosixDirectoryMode, 0, 511);
        CheckEnum(errors, SettingKeys.Theme, settings.Appearance.Theme);
        CheckEnum(errors, SettingKeys.QuickOpsDefaultAction, settings.QuickOperations.DefaultAction);
        CheckEnum(errors, SettingKeys.QuickOpsConflict, settings.QuickOperations.ConflictPolicy);
        CheckEnum(errors, SettingKeys.SortField, settings.DriveList.SortField);
        CheckEnum(errors, SettingKeys.SortDirection, settings.DriveList.Direction);
        CheckEnum(errors, SettingKeys.LogLevel, settings.Logging.Level);
    }

    private static void ValidateCache(AppCacheSettings cache, List<SettingValidationError> errors)
    {
        if (cache.Folder is { } folder && !IsLocalAbsolutePath(folder))
        {
            Add(errors, SettingKeys.CacheFolder, SettingValidationCode.InvalidPath, SettingsStringKeys.Validation.InvalidPath);
        }

        CheckRange(errors, SettingKeys.CacheReadLifetime, cache.ReadLifetimeSeconds, 0, AppCacheSettings.MaxLifetimeSeconds);
        CheckRange(errors, SettingKeys.CacheWriteLifetime, cache.WriteLifetimeSeconds, 0, AppCacheSettings.MaxLifetimeSeconds);

        if (cache.LimitSize)
        {
            CheckRange(errors, SettingKeys.CacheSizeLimit, cache.SizeLimitGigabytes,
                AppCacheSettings.MinSizeLimitGigabytes, AppCacheSettings.MaxSizeLimitGigabytes);
        }
        else
        {
            CheckRange(errors, SettingKeys.CacheSizeLimit, cache.SizeLimitGigabytes, 0, AppCacheSettings.MaxSizeLimitGigabytes);
        }

        CheckRange(errors, SettingKeys.CacheRetainedLifetime, cache.RetainedLifetimeSeconds, 0, int.MaxValue);
        CheckRange(errors, SettingKeys.CacheMinFreeSpace, cache.MinFreeDiskSpaceBytes, 0, long.MaxValue);
        CheckRange(errors, SettingKeys.CacheLowSpaceWarning, cache.LowDiskSpaceWarningBytes, 0, long.MaxValue);
    }

    private static void ValidateProxy(ProxySettings proxy, List<SettingValidationError> errors)
    {
        ProxyEndpoint server = proxy.Server;
        CheckEnum(errors, SettingKeys.ProxyType, server.Kind);

        foreach (SettingValidationError error in ValidateEndpoint(
                     server, SettingKeys.ProxyHost, SettingKeys.ProxyPort, SettingKeys.ProxyUser, SettingKeys.ProxyKeyFile))
        {
            errors.Add(error);
        }

        IReadOnlyList<string> rules = proxy.BypassRules;
        if (rules.Count > ProxySettings.MaxBypassRules)
        {
            Add(errors, SettingKeys.ProxyBypass, SettingValidationCode.TooMany, SettingsStringKeys.Validation.TooMany,
                Text(ProxySettings.MaxBypassRules));
        }
        else
        {
            foreach (string rule in rules)
            {
                if (!ProxyBypass.IsValidRule(rule))
                {
                    Add(errors, SettingKeys.ProxyBypass, SettingValidationCode.InvalidValue,
                        SettingsStringKeys.Validation.InvalidBypassRule, rule ?? string.Empty);
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Checks one proxy endpoint; shared with the drive validator for a drive's own proxy.
    /// </summary>
    /// <param name="endpoint">The endpoint; must not be <see langword="null"/>.</param>
    /// <param name="hostKey">The identifier to report host problems under.</param>
    /// <param name="portKey">The identifier to report port problems under.</param>
    /// <param name="userKey">The identifier to report user-name problems under.</param>
    /// <param name="keyFileKey">The identifier to report key-file problems under.</param>
    /// <returns>
    /// The problems found, at most one per identifier: with a kind other than none the host is required,
    /// free of white space and within <see cref="ProxyEndpoint.MaxHostLength"/>, and the port within
    /// 1-65535; with kind none the port may also be 0; the user name is within
    /// <see cref="ProxyEndpoint.MaxUserNameLength"/>; a key file path is absolute. Message keys are those of
    /// <see cref="SettingsStringKeys.Validation"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoint"/> is <see langword="null"/>.</exception>
    public static IReadOnlyList<SettingValidationError> ValidateEndpoint(
        ProxyEndpoint endpoint, string hostKey, string portKey, string userKey, string keyFileKey)
    {
        ArgumentNullException.ThrowIfNull(endpoint);

        var errors = new List<SettingValidationError>();
        bool active = endpoint.Kind != ProxyKind.None;
        string host = endpoint.Host ?? string.Empty;

        if (active && string.IsNullOrWhiteSpace(host))
        {
            Add(errors, hostKey, SettingValidationCode.Required, SettingsStringKeys.Validation.Required);
        }
        else if (host.Length > ProxyEndpoint.MaxHostLength)
        {
            Add(errors, hostKey, SettingValidationCode.TooLong, SettingsStringKeys.Validation.TooLong,
                Text(ProxyEndpoint.MaxHostLength));
        }
        else if (ContainsWhiteSpaceOrControl(host.Trim()))
        {
            Add(errors, hostKey, SettingValidationCode.InvalidValue, SettingsStringKeys.Validation.InvalidHost);
        }

        if (active && endpoint.Port == 0)
        {
            Add(errors, portKey, SettingValidationCode.Required, SettingsStringKeys.Validation.Required);
        }
        else if (endpoint.Port < 0 || endpoint.Port > ProxyEndpoint.MaxPort)
        {
            Add(errors, portKey, SettingValidationCode.OutOfRange, SettingsStringKeys.Validation.OutOfRange,
                Text(ProxyEndpoint.MinPort), Text(ProxyEndpoint.MaxPort));
        }

        if ((endpoint.UserName?.Length ?? 0) > ProxyEndpoint.MaxUserNameLength)
        {
            Add(errors, userKey, SettingValidationCode.TooLong, SettingsStringKeys.Validation.TooLong,
                Text(ProxyEndpoint.MaxUserNameLength));
        }

        if (endpoint.KeyFilePath is { } keyFile && !IsLocalAbsolutePath(keyFile))
        {
            Add(errors, keyFileKey, SettingValidationCode.InvalidPath, SettingsStringKeys.Validation.InvalidPath);
        }

        return errors;
    }

    private static void ValidateRanges(AppSettings settings, List<SettingValidationError> errors)
    {
        CheckRange(errors, SettingKeys.UpdateInterval, settings.Update.IntervalHours,
            UpdateSettings.MinIntervalHours, UpdateSettings.MaxIntervalHours);
        if (settings.Update.FeedAddress is { } feed)
        {
            if (feed.Length > UpdateSettings.MaxFeedAddressLength)
            {
                Add(errors, SettingKeys.UpdateFeed, SettingValidationCode.TooLong, SettingsStringKeys.Validation.TooLong,
                    Text(UpdateSettings.MaxFeedAddressLength));
            }
            else if (!Uri.TryCreate(feed, UriKind.Absolute, out Uri? address)
                || address.Scheme != Uri.UriSchemeHttps || address.UserInfo.Length > 0 || string.IsNullOrEmpty(address.Host))
            {
                Add(errors, SettingKeys.UpdateFeed, SettingValidationCode.InvalidValue, SettingsStringKeys.Validation.InvalidValue);
            }
        }
        CheckRange(errors, SettingKeys.LockIdleTime, settings.Lock.IdleTimeSeconds, 0, LockSettings.MaxIdleTimeSeconds);
        CheckRange(errors, SettingKeys.QuickOpsThreads, settings.QuickOperations.Parallelism,
            QuickOperationSettings.MinParallelism, QuickOperationSettings.MaxParallelism);
        CheckRange(errors, SettingKeys.LogRetainedFiles, settings.Logging.RetainedFileCount,
            LoggingSettings.MinRetainedFileCount, LoggingSettings.MaxRetainedFileCount);
        CheckRange(errors, SettingKeys.LogMaxFileSize, settings.Logging.MaxFileSizeMegabytes,
            LoggingSettings.MinFileSizeMegabytes, LoggingSettings.MaxFileSizeLimitMegabytes);
    }

    private static void ValidateApplications(
        IReadOnlyDictionary<string, ApplicationRegistration> applications, List<SettingValidationError> errors)
    {
        foreach (KeyValuePair<string, ApplicationRegistration> pair in applications.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            ProviderApplicationDescriptor? descriptor = StorageCatalog.FindApplication(pair.Key);
            if (descriptor is null || pair.Value is null)
            {
                Add(errors, SettingKeys.Application(pair.Key), SettingValidationCode.UnknownKey,
                    SettingsStringKeys.Validation.UnknownApplication, pair.Key);
                continue;
            }

            foreach (KeyValuePair<string, string> value in pair.Value.Values.OrderBy(value => value.Key, StringComparer.Ordinal))
            {
                string key = SettingKeys.Application(pair.Key, value.Key);
                ProviderField? field = FindField(descriptor, value.Key);
                if (field is null)
                {
                    Add(errors, key, SettingValidationCode.UnknownKey, SettingsStringKeys.Validation.UnknownApplicationField, value.Key);
                }
                else if (field.IsSecret && !string.IsNullOrEmpty(value.Value))
                {
                    Add(errors, key, SettingValidationCode.SecretNotAllowed, SettingsStringKeys.Validation.SecretNotAllowed);
                }
                else if ((value.Value?.Length ?? 0) > ApplicationRegistration.MaxValueLength)
                {
                    Add(errors, key, SettingValidationCode.TooLong, SettingsStringKeys.Validation.TooLong,
                        Text(ApplicationRegistration.MaxValueLength));
                }
            }
        }
    }

    private static ProviderField? FindField(ProviderApplicationDescriptor descriptor, string key)
    {
        foreach (ProviderField field in descriptor.Fields)
        {
            if (string.Equals(field.Key, key, StringComparison.Ordinal))
            {
                return field;
            }
        }

        return null;
    }

    private static bool IsCultureName(string text)
    {
        if (text.Length == 0 || text.Length > LanguageSettings.MaxLanguageLength || text[0] == '-' || text[^1] == '-')
        {
            return false;
        }

        foreach (char c in text)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '-')
            {
                return false;
            }
        }

        return true;
    }

    private static bool ContainsControlCharacter(string text)
    {
        foreach (char c in text)
        {
            if (char.IsControl(c))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsWhiteSpaceOrControl(string text)
    {
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                return true;
            }
        }

        return false;
    }

    private static void CheckRange(List<SettingValidationError> errors, string key, long value, long minimum, long maximum)
    {
        if (value < minimum || value > maximum)
        {
            Add(errors, key, SettingValidationCode.OutOfRange, SettingsStringKeys.Validation.OutOfRange, Text(minimum), Text(maximum));
        }
    }

    private static void CheckEnum<TEnum>(List<SettingValidationError> errors, string key, TEnum value)
        where TEnum : struct, Enum
    {
        if (!Enum.IsDefined(value))
        {
            Add(errors, key, SettingValidationCode.InvalidValue, SettingsStringKeys.Validation.InvalidValue);
        }
    }

    private static void Add(
        List<SettingValidationError> errors, string key, SettingValidationCode code, string messageKey, params string[] arguments)
    {
        foreach (SettingValidationError existing in errors)
        {
            if (string.Equals(existing.Key, key, StringComparison.Ordinal))
            {
                return;
            }
        }

        errors.Add(new SettingValidationError { Key = key, Code = code, MessageKey = messageKey, Arguments = arguments });
    }

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);
}
