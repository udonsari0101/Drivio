using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json.Serialization;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;

namespace Drivio.Core.Settings;

/// <summary>Version facts of the persisted application settings document.</summary>
public static class SettingsSchema
{
    /// <summary>
    /// The schema version this build writes. A document with a lower version is migrated forward when it is
    /// loaded and rewritten once; a document with a higher version is refused (it was written by a newer
    /// build) and the last good copy is used instead.
    /// </summary>
    public const int CurrentVersion = 1;

    /// <summary>The oldest schema version this build can still migrate.</summary>
    public const int OldestSupportedVersion = 1;
}

/// <summary>The colour scheme of the user interface.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AppTheme>))]
public enum AppTheme
{
    /// <summary>Follow the Windows application colour mode. The default.</summary>
    System = 0,

    /// <summary>Always light.</summary>
    Light = 1,

    /// <summary>Always dark.</summary>
    Dark = 2,
}

/// <summary>How much the application writes to its log files.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AppLogLevel>))]
public enum AppLogLevel
{
    /// <summary>Everything, including per-request detail. For diagnosis only: files grow quickly.</summary>
    Debug = 0,

    /// <summary>Milestones of normal operation (connect, mount, disconnect, uploads) plus warnings and errors. The default.</summary>
    Information = 1,

    /// <summary>Only unexpected situations the application recovered from, and errors.</summary>
    Warning = 2,

    /// <summary>Only failures.</summary>
    Error = 3,
}

/// <summary>The field the drive list is ordered by.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DriveSortField>))]
public enum DriveSortField
{
    /// <summary>The order the user arranged by drag and drop (each drive's stored position). The default; <see cref="DriveListSettings.Direction"/> is ignored.</summary>
    Manual = 0,

    /// <summary>The drive name, compared with the current culture ignoring case.</summary>
    Name = 1,

    /// <summary>The mount point: drive letters first in alphabetical order, then folders by path, then drives without a fixed letter.</summary>
    MountPoint = 2,

    /// <summary>The display name of the storage type, then the drive name.</summary>
    StorageType = 3,

    /// <summary>The connection state (connected first when ascending), then the drive name.</summary>
    State = 4,
}

/// <summary>The direction of a sort.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SortDirection>))]
public enum SortDirection
{
    /// <summary>Smallest first. The default.</summary>
    Ascending = 0,

    /// <summary>Largest first.</summary>
    Descending = 1,
}

/// <summary>The "General" section of the settings page.</summary>
public sealed record GeneralSettings
{
    /// <summary>POSIX file permissions for new mounts (0600 by default).</summary>
    public int PosixFileMode { get; init; } = 0x180;

    /// <summary>POSIX directory permissions for new mounts (0700 by default).</summary>
    public int PosixDirectoryMode { get; init; } = 0x1C0;

    /// <summary>
    /// Start the application when the user signs in to Windows (hidden, notification-area icon only), so
    /// that drives with "connect at program start" come up by themselves. Default true. This is the user's
    /// preference; the effective state also depends on the Windows "Startup apps" switch, which the
    /// settings service reports separately (<see cref="AutostartState"/>).
    /// </summary>
    public bool StartWithWindows { get; init; } = true;

    /// <summary>Open a file-manager window at the drive when a drive was connected by the user. Default true.</summary>
    public bool OpenFileManagerOnConnect { get; init; } = true;

    /// <summary>
    /// When true, <see cref="OpenFileManagerOnConnect"/> also applies to connections the application makes
    /// on its own (at program start, after unlocking, automatic reconnects). Default false, so that no
    /// windows pop up at sign-in. Has no control on the settings page.
    /// </summary>
    public bool OpenFileManagerOnAutomaticConnect { get; init; }

    /// <summary>
    /// Give a connected drive the icon of its storage service in the file manager. Default true. Turning it
    /// off stops further icon registrations; icons already applied stay until the drive disconnects.
    /// A drive may override the choice (<c>DriveIconMode</c> in <c>Drivio.Core.Drives</c>).
    /// </summary>
    public bool UseStorageDriveIcons { get; init; } = true;
}

/// <summary>The "Browser" section: which browser performs the interactive sign-in of storage services.</summary>
public sealed record BrowserSettings
{
    /// <summary>The value of <see cref="BrowserId"/> that stands for the system's default browser.</summary>
    public const string DefaultBrowserId = "default";

    /// <summary>Longest accepted browser id, in UTF-16 units.</summary>
    public const int MaxBrowserIdLength = 128;

    /// <summary>
    /// The id of the browser to launch (<see cref="InstalledBrowser.Id"/>), or
    /// <see cref="DefaultBrowserId"/> (the default). When the stored browser is no longer installed the
    /// system default is used and the stored value is kept.
    /// </summary>
    public string BrowserId { get; init; } = DefaultBrowserId;

    /// <summary>
    /// Open the sign-in page in a private (incognito) window, so that the browser's existing session is not
    /// used and nothing is remembered. Default false. When the browser has no known private switch
    /// (<see cref="InstalledBrowser.SupportsPrivateWindow"/>), sign-in is not opened and the user is asked
    /// to choose a supported browser or turn this option off.
    /// </summary>
    public bool UsePrivateWindow { get; init; }
}

/// <summary>A browser found on this machine, as offered in the browser list.</summary>
/// <remarks>Discovered at run time from the browsers registered with Windows; never persisted.</remarks>
public sealed record InstalledBrowser
{
    /// <summary>Stable id of the browser on this machine (its registration name). Stored in <see cref="BrowserSettings.BrowserId"/>.</summary>
    public required string Id { get; init; }

    /// <summary>The browser's own product name. Not translated.</summary>
    public required string Name { get; init; }

    /// <summary>The version text of the installed browser; <see langword="null"/> when it could not be read.</summary>
    public string? Version { get; init; }

    /// <summary>Absolute path of the executable that is launched.</summary>
    public required string ExecutablePath { get; init; }

    /// <summary>True for the browser Windows currently uses as the default.</summary>
    public bool IsSystemDefault { get; init; }

    /// <summary>True when the application knows the command-line switch that opens a private window in this browser.</summary>
    public bool SupportsPrivateWindow { get; init; }
}

/// <summary>The "Language" section.</summary>
public sealed record LanguageSettings
{
    /// <summary>
    /// The culture names of the languages built into this product, in display order. The list is immutable.
    /// It is the list the engine accepts as a selection; a test keeps it equal to the resource files of the
    /// localisation package (<c>Drivio.Localization.BuiltInLanguages.CultureNames</c>), which an engine that
    /// references that package may use directly.
    /// </summary>
    public static IReadOnlyList<string> BuiltInLanguages { get; } = Array.AsReadOnly(
        ["en", "ko", "ja", "ar", "bg", "bn", "cs", "da", "de", "el", "es", "et", "fa", "fi", "fr", "he", "hi", "hr", "hu",
            "id", "it", "lt", "lv", "ms", "nb", "nl", "pl", "pt-BR", "pt-PT", "ro", "ru", "sk", "sl", "sv", "th", "tr",
            "uk", "vi", "zh-Hans", "zh-Hant"]);

    /// <summary>The language used when neither the setting nor Windows names a built-in one.</summary>
    public const string FallbackLanguage = "en";

    /// <summary>Longest accepted culture name, in UTF-16 units.</summary>
    public const int MaxLanguageLength = 35;

    /// <summary>
    /// Culture name of the interface language, or <see langword="null"/>
    /// (the default) to follow the Windows display language. Changes apply without restart.
    /// </summary>
    public string? Language { get; init; }

    /// <summary>
    /// Absolute path of a user-supplied language file whose texts replace the built-in ones key by key, or
    /// <see langword="null"/> (the default) for none. The file is read when it is chosen and again on
    /// "reload"; a missing or unreadable file is ignored and reported.
    /// </summary>
    /// <remarks>
    /// The settings carry the path only. The format of the file is owned by the localisation package
    /// (<c>Drivio.Localization</c>), not by this contract, and is defined in the document
    /// <c>docs/custom-language-files.md</c>: one JSON object in UTF-8 with the culture name the texts are
    /// written in (<c>culture</c>), a name to show for the file (<c>displayName</c>) and a map from string
    /// key to text (<c>strings</c>). The keys are those of <c>StringKeyCatalog</c>
    /// (<c>Drivio.Core.Localization</c>) and the user interface's own <c>ui.*</c> keys
    /// (<c>Drivio.Localization.UiStringKeys</c>); a key the file does not contain keeps its built-in text, a
    /// key the product does not know is ignored and counted. Numbered placeholders follow the argument order
    /// the catalogue names for the key; notification and notice texts may also name their values.
    /// </remarks>
    public string? CustomLanguageFile { get; init; }

    /// <summary>
    /// Resolves the language to load. Pure.
    /// </summary>
    /// <param name="windowsCultureName">The culture name of the Windows display language (for example <c>ko-KR</c>); <see langword="null"/> when unknown.</param>
    /// <param name="availableLanguages">The languages that can be loaded; <see langword="null"/> means <see cref="BuiltInLanguages"/>.</param>
    /// <returns>
    /// The first of the following that is available, compared ignoring case: <see cref="Language"/>; its
    /// parent (<c>pt</c> for <c>pt-BR</c>); the Windows language; its parent; otherwise
    /// <see cref="FallbackLanguage"/>.
    /// </returns>
    public string Resolve(string? windowsCultureName, IReadOnlyList<string>? availableLanguages = null)
    {
        IReadOnlyList<string> available = availableLanguages ?? BuiltInLanguages;
        return FindAvailableLanguage(Language, available)
            ?? FindAvailableLanguage(windowsCultureName, available) ?? FallbackLanguage;
    }

    /// <summary>Matches an available culture name, then its culture parents, ignoring case.</summary>
    /// <param name="cultureName">The requested culture, optionally with underscores as separators.</param>
    /// <param name="availableLanguages">Canonical names of cultures that can be loaded.</param>
    /// <returns>The available name, or <see langword="null"/> when the culture and its parents are unavailable.</returns>
    public static string? FindAvailableLanguage(string? cultureName, IReadOnlyList<string> availableLanguages)
    {
        ArgumentNullException.ThrowIfNull(availableLanguages);
        if (string.IsNullOrWhiteSpace(cultureName))
        {
            return null;
        }

        string name = cultureName.Trim().Replace('_', '-');
        string? Find(string key) => availableLanguages.FirstOrDefault(candidate =>
            string.Equals(candidate, key, StringComparison.OrdinalIgnoreCase));

        if (Find(name) is { } direct)
        {
            return direct;
        }

        // The parent of a regional culture can include a script not present in its name.
        try
        {
            for (CultureInfo current = CultureInfo.GetCultureInfo(name); current.Name.Length > 0; current = current.Parent)
            {
                if (Find(current.Name) is { } match)
                {
                    return match;
                }
            }
        }
        catch (CultureNotFoundException)
        {
            return null;
        }

        return null;
    }
}

/// <summary>Font and colour scheme of the user interface.</summary>
public sealed record AppearanceSettings
{
    /// <summary>Longest accepted font family name, in UTF-16 units.</summary>
    public const int MaxFontFamilyLength = 128;

    /// <summary>
    /// The family name of the interface font, or <see langword="null"/> (the default) for the built-in
    /// font. A family that is not installed falls back to the built-in font; the stored value is kept.
    /// </summary>
    public string? FontFamily { get; init; }

    /// <summary>The colour scheme. Default <see cref="AppTheme.System"/>. The settings page may not show it.</summary>
    public AppTheme Theme { get; init; } = AppTheme.System;
}

/// <summary>The "Cache" section, as it is persisted. <see cref="ToCacheSettings"/> turns it into the engine's form.</summary>
/// <remarks>
/// <para>Every read and every write of every drive passes through the cache folder; a transfer needs free
/// space of up to the size of the file.</para>
/// <para><b>When a change takes effect.</b> Changing <see cref="Folder"/> or <see cref="EncryptContent"/>
/// disconnects and reconnects the connected drives, because the place or the form of what is on disk
/// changes (<see cref="AppSettings.RequiresDriveReconnect"/>). Every other member - lifetimes, size limit,
/// retention and the disk-space thresholds - is applied to the connected drives without a reconnect
/// (<c>IVolumeMonitor.TryUpdateOptions</c>); a drive whose volume cannot take the new values while it runs
/// uses them from its next connection.</para>
/// </remarks>
public sealed record AppCacheSettings
{
    /// <summary>Name of the default cache folder below the application's per-user data root (<c>%LocalAppData%\Drivio</c>).</summary>
    public const string DefaultFolderName = "Cache";

    /// <summary>Largest accepted lifetime in seconds: 180 days, the largest value the settings page offers.</summary>
    public const int MaxLifetimeSeconds = 15_552_000;

    /// <summary>Smallest size limit in GiB when <see cref="LimitSize"/> is on.</summary>
    public const int MinSizeLimitGigabytes = 1;

    /// <summary>Largest size limit in GiB. Own choice.</summary>
    public const int MaxSizeLimitGigabytes = 1_000_000;

    /// <summary>
    /// Absolute path of the cache root on a local disk, or <see langword="null"/> (the default) for the
    /// default location, <see cref="DefaultFolderName"/> below the per-user data root. Each drive owns one
    /// sub-folder named by its id.
    /// </summary>
    public string? Folder { get; init; }

    /// <summary>
    /// "Read cache lifetime": seconds downloaded content is kept after the file was last closed; 0 keeps it
    /// only while the file is open. Default <see cref="EngineLimits.DefaultReadCacheLifetimeSeconds"/>
    /// (30 minutes). 0 to <see cref="MaxLifetimeSeconds"/>; the settings page offers
    /// <see cref="EngineLimits.CacheLifetimeChoicesSeconds"/>.
    /// </summary>
    public int ReadLifetimeSeconds { get; init; } = EngineLimits.DefaultReadCacheLifetimeSeconds;

    /// <summary>
    /// "Write cache lifetime": seconds the local copy of an uploaded file is kept after its upload.
    /// Default <see cref="EngineLimits.DefaultWriteCacheLifetimeSeconds"/> (30 seconds). Same range and
    /// choices as <see cref="ReadLifetimeSeconds"/>. Data that is not uploaded yet never expires.
    /// </summary>
    public int WriteLifetimeSeconds { get; init; } = EngineLimits.DefaultWriteCacheLifetimeSeconds;

    /// <summary>
    /// When true, the cached content of each drive is bounded by <see cref="SizeLimitGigabytes"/>. Default
    /// false: only the lifetimes limit the cache.
    /// </summary>
    public bool LimitSize { get; init; }

    /// <summary>
    /// Upper bound of one drive's cached content in GiB (1 GiB = 1,073,741,824 bytes), applied when
    /// <see cref="LimitSize"/> is on; content closed longest ago is dropped first, changes that are not
    /// uploaded yet do not count. <see cref="MinSizeLimitGigabytes"/> to <see cref="MaxSizeLimitGigabytes"/>
    /// when the limit is on; kept (not negative) while it is off. Default 10.
    /// </summary>
    public int SizeLimitGigabytes { get; init; } = 10;

    /// <summary>
    /// Encrypt the cache folders at rest with the file-encryption facility of Windows where the Windows
    /// edition has one; without it the switch has no effect. The cache root is always restricted to the
    /// owning Windows user. Newly created content inherits encryption; files cached before this option was
    /// enabled must be cleared or encrypted separately. Default false. Not shown on the settings page unless
    /// the facility exists.
    /// </summary>
    public bool EncryptContent { get; init; }

    /// <summary>
    /// Keep cached content across disconnects and restarts and reuse it while the remote file is unchanged.
    /// Default false: the content cache is emptied at disconnect and at start. A drive may override it.
    /// </summary>
    public bool RetainAcrossSessions { get; init; }

    /// <summary>Seconds retained content lives, counted from the last close. Default 604,800 (7 days). Not negative.</summary>
    public int RetainedLifetimeSeconds { get; init; } = 604_800;

    /// <summary>
    /// Free bytes on the cache disk that the cache never uses; transfers that would go below fail with a
    /// "cache disk full" error. Default <see cref="EngineLimits.DefaultMinFreeCacheDiskSpaceBytes"/>. Not negative.
    /// </summary>
    public long MinFreeDiskSpaceBytes { get; init; } = EngineLimits.DefaultMinFreeCacheDiskSpaceBytes;

    /// <summary>
    /// Free bytes below which the "cache disk nearly full" notification is raised. Default
    /// <see cref="EngineLimits.DefaultLowCacheDiskSpaceWarningBytes"/>. Not negative; 0 disables the warning.
    /// </summary>
    public long LowDiskSpaceWarningBytes { get; init; } = EngineLimits.DefaultLowCacheDiskSpaceWarningBytes;

    /// <summary>Builds the engine's cache settings. Pure; nothing is created on disk.</summary>
    /// <param name="defaultRootDirectory">Absolute path used when <see cref="Folder"/> is <see langword="null"/> or blank; must not be <see langword="null"/>.</param>
    /// <returns>Settings whose root is <see cref="Folder"/> or the default, with lifetimes clamped to the valid range.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="defaultRootDirectory"/> is <see langword="null"/>.</exception>
    public CacheSettings ToCacheSettings(string defaultRootDirectory)
    {
        ArgumentNullException.ThrowIfNull(defaultRootDirectory);
        return new CacheSettings
        {
            RootDirectory = string.IsNullOrWhiteSpace(Folder) ? defaultRootDirectory : Folder.Trim(),
            ReadLifetime = TimeSpan.FromSeconds(Math.Clamp(ReadLifetimeSeconds, 0, MaxLifetimeSeconds)),
            WriteLifetime = TimeSpan.FromSeconds(Math.Clamp(WriteLifetimeSeconds, 0, MaxLifetimeSeconds)),
            EncryptContent = EncryptContent,
            MaxBytesPerDrive = LimitSize && SizeLimitGigabytes >= MinSizeLimitGigabytes
                ? (long)Math.Min(SizeLimitGigabytes, MaxSizeLimitGigabytes) << 30
                : null,
            RetainAcrossSessions = RetainAcrossSessions,
            RetainedLifetime = TimeSpan.FromSeconds(Math.Max(0, RetainedLifetimeSeconds)),
            MinFreeDiskSpaceBytes = Math.Max(0, MinFreeDiskSpaceBytes),
            LowDiskSpaceWarningBytes = Math.Max(0, LowDiskSpaceWarningBytes),
        };
    }
}

/// <summary>The "Update" section: a purely local preference. No server of any vendor is involved; a check asks only the product's own release feed.</summary>
public sealed record UpdateSettings
{
    /// <summary>Smallest value of <see cref="IntervalHours"/>.</summary>
    public const int MinIntervalHours = 1;

    /// <summary>Largest value of <see cref="IntervalHours"/> (30 days).</summary>
    public const int MaxIntervalHours = 720;

    /// <summary>
    /// When true, the application looks for a newer release on its own every <see cref="IntervalHours"/>
    /// and shows a notice when there is one. Default false: a check happens only when the user presses
    /// "check for updates" (on the settings page or in the notification-area menu).
    /// </summary>
    public bool CheckAutomatically { get; init; }

    /// <summary>Explicit opt-in on this PC to prepare official stable updates and install at a clean user exit.</summary>
    public bool InstallOnExit { get; init; }

    /// <summary>Version hint from the last successful check. Never used as a download address or proof of integrity.</summary>
    public string? AvailableVersion { get; init; }

    /// <summary>Hours between two automatic checks. Default 24. <see cref="MinIntervalHours"/> to <see cref="MaxIntervalHours"/>.</summary>
    public int IntervalHours { get; init; } = 24;

    /// <summary>When true, pre-release versions count as newer versions. Default false.</summary>
    public bool IncludePrereleases { get; init; }

    /// <summary>A version the user chose not to be told about again; <see langword="null"/> (the default) for none.</summary>
    public string? SkippedVersion { get; init; }

    /// <summary>When the last check completed (UTC); <see langword="null"/> when none has. Maintained by the application.</summary>
    public DateTimeOffset? LastCheckedUtc { get; init; }

    /// <summary>Longest accepted <see cref="FeedAddress"/>, in UTF-16 units.</summary>
    public const int MaxFeedAddressLength = 2048;

    /// <summary>
    /// The address of the release feed the update check reads: an absolute <c>https</c> address without user
    /// information, at most <see cref="MaxFeedAddressLength"/> characters. <see langword="null"/> (the
    /// default) uses the feed built into the product; when the product has none either, a check reports
    /// <see cref="SettingsStringKeys.Update.NoFeed"/>. The feed is the only address the product contacts on
    /// its own account.
    /// </summary>
    public string? FeedAddress { get; init; }
}

/// <summary>The answer of an update check.</summary>
public sealed record UpdateCheckResult
{
    /// <summary>The version of the running application.</summary>
    public required string CurrentVersion { get; init; }

    /// <summary>True when no newer release exists (or none that the preferences admit).</summary>
    public required bool IsUpToDate { get; init; }

    /// <summary>The newest release found; <see langword="null"/> when the check failed.</summary>
    public string? LatestVersion { get; init; }

    /// <summary>The publication date of <see cref="LatestVersion"/>, when the feed states one.</summary>
    public DateTimeOffset? ReleaseDate { get; init; }

    /// <summary>The page from which the newer release can be downloaded; opened in the browser by the "check" button when a newer release exists.</summary>
    public Uri? DownloadPage { get; init; }

    /// <summary>The verified download metadata for the native Windows setup, when offered by the built-in release feed.</summary>
    public UpdateInstallerAsset? InstallerAsset { get; init; }

    /// <summary>
    /// String key of the reason when the check could not be carried out (no connection, feed unreadable);
    /// <see langword="null"/> when it was. Keys are in <see cref="SettingsStringKeys.Update"/>.
    /// </summary>
    public string? FailureKey { get; init; }
}

/// <summary>A Windows setup asset from the official release feed.</summary>
/// <param name="FileName">The release asset's file name.</param>
/// <param name="DownloadUri">The GitHub Releases download address.</param>
/// <param name="Sha256">The expected SHA-256 digest, as hexadecimal without a prefix.</param>
/// <param name="Size">The expected size in bytes.</param>
public sealed record UpdateInstallerAsset(string FileName, Uri DownloadUri, string Sha256, long Size);

/// <summary>
/// Looks for a newer release of the product. Implemented by the application; the only network call the
/// product makes that is not directed at a storage service, and only when the user asks or opted in.
/// </summary>
public interface IUpdateChecker
{
    /// <summary>Asks the product's release feed for the newest release.</summary>
    /// <param name="cancellationToken">Cancels the request; the method then throws <see cref="OperationCanceledException"/>.</param>
    /// <returns>
    /// The result. Network and feed failures are reported through <see cref="UpdateCheckResult.FailureKey"/>,
    /// not thrown. Thread-safe; concurrent calls share one request.
    /// </returns>
    ValueTask<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The "Lock" section: the options of the application lock. The PIN itself is not a setting - only a
/// verifier of it exists, in the secret store, and it is managed through <c>IAppLock</c>
/// (<c>Drivio.Core.Security</c>).
/// </summary>
/// <remarks>
/// Lock settings are deliberately left out of configuration export and are never replaced by an import.
/// <see cref="Enabled"/> can only become true through <c>IAppLock.SetPinAsync</c> and false through
/// <c>IAppLock.RemovePinAsync</c>; the settings service refuses an update that changes it directly.
/// </remarks>
public sealed record LockSettings
{
    /// <summary>
    /// The idle periods the settings page offers, in seconds, ascending: 0 (off), 1, 2, 3, 5, 10, 15, 20, 25,
    /// 30 and 45 minutes, 1, 2, 3, 4 and 5 hours. Other values up to <see cref="MaxIdleTimeSeconds"/> are
    /// valid in <see cref="IdleTimeSeconds"/>; this is only the list of choices. The list is immutable.
    /// </summary>
    public static IReadOnlyList<int> IdleTimeChoicesSeconds { get; } = Array.AsReadOnly(
    [
        0, 60, 120, 180, 300, 600, 900, 1_200, 1_500, 1_800, 2_700, 3_600, 7_200, 10_800, 14_400, 18_000,
    ]);

    /// <summary>Largest accepted idle period in seconds (24 hours).</summary>
    public const int MaxIdleTimeSeconds = 86_400;

    /// <summary>True while a PIN is set and the lock can engage. Default false.</summary>
    public bool Enabled { get; init; }

    /// <summary>
    /// Seconds without keyboard or mouse input after which the application locks itself; 0 (the default)
    /// never locks on idle. Input is the system-wide last-input time of the user's session; activity of
    /// background programs does not count.
    /// </summary>
    public int IdleTimeSeconds { get; init; }

    /// <summary>"Disconnect after idle time": when the idle lock engages, the connected drives are disconnected as well. Default false.</summary>
    public bool DisconnectOnIdle { get; init; }

    /// <summary>When the user locks by hand (title bar, notification-area menu, tools panel), the connected drives are disconnected as well. Default false.</summary>
    public bool DisconnectOnManualLock { get; init; }

    /// <summary>
    /// "Connect after unlock": drives are connected only once the application has been unlocked - the
    /// drives that would connect at program start wait for the PIN, and drives the lock disconnected are
    /// connected again after it. Default false.
    /// </summary>
    public bool ConnectAfterUnlock { get; init; }

    /// <summary>When true (the default), the application starts in the locked state while the lock is enabled.</summary>
    public bool LockAtStart { get; init; } = true;
}

/// <summary>
/// Application-wide settings of "quick copy, move and delete": operations inside one storage that the
/// Explorer integration hands to the storage itself instead of downloading and uploading.
/// </summary>
/// <remarks>Each drive opts in separately; these settings apply to all drives that did.</remarks>
public sealed record QuickOperationSettings
{
    /// <summary>Smallest value of <see cref="Parallelism"/>.</summary>
    public const int MinParallelism = 1;

    /// <summary>Largest value of <see cref="Parallelism"/>. Own choice.</summary>
    public const int MaxParallelism = 8;

    /// <summary>The choices in the global and per-drive conflict settings, with the interactive default first.</summary>
    public static IReadOnlyList<QuickOperationConflictPolicy> ConflictChoices { get; } =
        [QuickOperationConflictPolicy.Ask, QuickOperationConflictPolicy.Overwrite, QuickOperationConflictPolicy.Rename, QuickOperationConflictPolicy.Skip];

    /// <summary>Use the Explorer integration for this Windows user at all. Default false.</summary>
    public bool Enabled { get; init; }

    /// <summary>Items one operation processes at the same time. Default <see cref="EngineLimits.DefaultQuickOperationParallelism"/>. <see cref="MinParallelism"/> to <see cref="MaxParallelism"/>.</summary>
    public int Parallelism { get; init; } = EngineLimits.DefaultQuickOperationParallelism;

    /// <summary>Who handles a plain copy, move or delete inside a drive. Default <see cref="QuickOperationDefaultAction.Ask"/>.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<QuickOperationDefaultAction>))]
    public QuickOperationDefaultAction DefaultAction { get; init; } = QuickOperationDefaultAction.Ask;

    /// <summary>
    /// What happens when the target name exists: the preselected choice of new drives. Every drive stores
    /// its own choice (<c>DriveAdvancedOptions.QuickOperationConflict</c>), which
    /// <c>DriveDefinition.CreateNew</c> initialises from this value; changing the setting does not change
    /// existing drives. Default <see cref="QuickOperationConflictPolicy.Ask"/>.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter<QuickOperationConflictPolicy>))]
    public QuickOperationConflictPolicy ConflictPolicy { get; init; } = QuickOperationConflictPolicy.Ask;
}

/// <summary>How the drive list is ordered; set from the list's sort menu.</summary>
public sealed record DriveListSettings
{
    /// <summary>The CLI list order; null follows the engine's stored drive order.</summary>
    public string? CliSort { get; init; }

    /// <summary>Reverse the CLI listing by default.</summary>
    public bool CliDescending { get; init; }

    /// <summary>The sort field. Default <see cref="DriveSortField.Manual"/>.</summary>
    public DriveSortField SortField { get; init; } = DriveSortField.Manual;

    /// <summary>The sort direction. Default <see cref="SortDirection.Ascending"/>.</summary>
    public SortDirection Direction { get; init; } = SortDirection.Ascending;
}

/// <summary>Settings that only take effect when the optional background service component is installed.</summary>
public sealed record ServiceSettings
{
    /// <summary>
    /// Master switch for boot-time connections: when true (the default), public drives whose own
    /// "connect at boot" option is on are connected when the service starts, before anybody signs in to
    /// Windows. When false no drive is connected at boot.
    /// </summary>
    public bool ConnectPublicDrivesAtBoot { get; init; } = true;
}

/// <summary>Application-wide upload behaviour that has no control on the settings page.</summary>
public sealed record UploadSettings
{
    /// <summary>
    /// When true, drives in deferred upload mode skip their waiting period: a changed file is handed to the
    /// upload queue as soon as its last writing handle is released. Default false: a deferred drive waits
    /// <c>DriveEngineTuning.DeferredUploadDelayMilliseconds</c>
    /// (<see cref="EngineLimits.DefaultDeferredUploadDelayMilliseconds"/>, 3,000 ms) after the last change,
    /// so that several saves in a row become one upload. Drives in synchronous mode are not affected.
    /// </summary>
    public bool UploadImmediately { get; init; }
}

/// <summary>Diagnostics preferences.</summary>
public sealed record LoggingSettings
{
    /// <summary>Smallest value of <see cref="RetainedFileCount"/>.</summary>
    public const int MinRetainedFileCount = 1;

    /// <summary>Largest value of <see cref="RetainedFileCount"/>.</summary>
    public const int MaxRetainedFileCount = 365;

    /// <summary>Smallest value of <see cref="MaxFileSizeMegabytes"/>.</summary>
    public const int MinFileSizeMegabytes = 1;

    /// <summary>Largest value of <see cref="MaxFileSizeMegabytes"/>.</summary>
    public const int MaxFileSizeLimitMegabytes = 1_024;

    /// <summary>How much is logged. Default <see cref="AppLogLevel.Information"/>. Applies to every process of the product.</summary>
    public AppLogLevel Level { get; init; } = AppLogLevel.Information;

    /// <summary>
    /// When true (the default), host names, account names and remote paths are masked in log files.
    /// Passwords, keys and tokens are never logged, whatever this switch says.
    /// </summary>
    public bool RedactSensitiveData { get; init; } = true;

    /// <summary>Log files kept per process before the oldest is deleted. Default 14.</summary>
    public int RetainedFileCount { get; init; } = 14;

    /// <summary>Size in MB (1 MB = 1,048,576 bytes) at which a log file is closed and a new one started. Default 10.</summary>
    public int MaxFileSizeMegabytes { get; init; } = 10;
}

/// <summary>
/// The non-secret part of one application registration the user entered for a storage service: the
/// identifiers a service issues to an application (OAuth client id, tenant, redirect port, application id).
/// </summary>
/// <remarks>
/// <para>Registrations are keyed by <see cref="ApplicationKeys"/> in <see cref="AppSettings.Applications"/>;
/// the form is described by the matching <see cref="ProviderApplicationDescriptor"/> of
/// <see cref="StorageCatalog.Applications"/>.</para>
/// <para>Secret fields of the form (client secret, private keys) are never stored here. They live in the
/// application scope of the secret store under the key <c>AppSecretKeys.ForApplication(applicationKey,
/// fieldKey)</c> (<c>Drivio.Core.Security</c>). Nothing of the kind is ever built into the product.</para>
/// </remarks>
public sealed record ApplicationRegistration
{
    /// <summary>Longest accepted value, in UTF-16 units.</summary>
    public const int MaxValueLength = 1_024;

    /// <summary>
    /// The non-secret values keyed by <see cref="ApplicationFieldKeys"/>. Never <see langword="null"/>;
    /// keys are compared ordinally; a missing or blank value means "not set".
    /// </summary>
    public IReadOnlyDictionary<string, string> Values { get; init; } = ReadOnlyDictionary<string, string>.Empty;

    /// <summary>The trimmed value of one field, or <see langword="null"/> when missing or blank.</summary>
    /// <param name="fieldKey">A key of <see cref="ApplicationFieldKeys"/>.</param>
    /// <returns>The value or <see langword="null"/>.</returns>
    public string? Get(string fieldKey) =>
        Values.TryGetValue(fieldKey, out string? value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    /// <summary>
    /// Combines this registration with its secrets into the form a provider receives. Pure.
    /// </summary>
    /// <param name="applicationKey">The registration's key (<see cref="ApplicationKeys"/>); must not be <see langword="null"/>.</param>
    /// <param name="secrets">
    /// The secret field values keyed by field key (<see cref="ApplicationFieldKeys"/>), as read from the
    /// secret store; <see langword="null"/> for none. A secret overrides a non-secret value of the same key.
    /// </param>
    /// <returns>The settings for <see cref="ProviderContext.Application"/>; blank values are left out.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="applicationKey"/> is <see langword="null"/>.</exception>
    public ProviderApplicationSettings ToProviderSettings(string applicationKey, IReadOnlyDictionary<string, string>? secrets = null)
    {
        ArgumentNullException.ThrowIfNull(applicationKey);

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> pair in Values)
        {
            if (!string.IsNullOrWhiteSpace(pair.Value))
            {
                values[pair.Key] = pair.Value;
            }
        }

        if (secrets is not null)
        {
            foreach (KeyValuePair<string, string> pair in secrets)
            {
                if (!string.IsNullOrEmpty(pair.Value))
                {
                    values[pair.Key] = pair.Value;
                }
            }
        }

        return new ProviderApplicationSettings { Key = applicationKey, Values = values.AsReadOnly() };
    }

    /// <summary>The keys of the secret fields of a registration form, in form order. Pure.</summary>
    /// <param name="descriptor">The registration's descriptor; must not be <see langword="null"/>.</param>
    /// <returns>The keys of the fields with <see cref="ProviderField.IsSecret"/>; empty when the form has none.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="descriptor"/> is <see langword="null"/>.</exception>
    public static IReadOnlyList<string> GetSecretFieldKeys(ProviderApplicationDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var keys = new List<string>();
        foreach (ProviderField field in descriptor.Fields)
        {
            if (field.IsSecret)
            {
                keys.Add(field.Key);
            }
        }

        return keys;
    }
}

/// <summary>The sections of <see cref="AppSettings"/>, for telling which parts a change touched.</summary>
[Flags]
[JsonConverter(typeof(JsonStringEnumConverter<SettingsSections>))]
public enum SettingsSections
{
    /// <summary>Nothing.</summary>
    None = 0,

    /// <summary><see cref="AppSettings.General"/>.</summary>
    General = 1 << 0,

    /// <summary><see cref="AppSettings.Browser"/>.</summary>
    Browser = 1 << 1,

    /// <summary><see cref="AppSettings.Language"/>.</summary>
    Language = 1 << 2,

    /// <summary><see cref="AppSettings.Appearance"/>.</summary>
    Appearance = 1 << 3,

    /// <summary>
    /// <see cref="AppSettings.Cache"/>. A change of the cache folder or of its encryption reconnects the
    /// connected drives (<see cref="AppSettings.RequiresDriveReconnect"/>); every other change of the
    /// section is applied without a reconnect.
    /// </summary>
    Cache = 1 << 4,

    /// <summary><see cref="AppSettings.Update"/>.</summary>
    Update = 1 << 5,

    /// <summary><see cref="AppSettings.Proxy"/>. Takes effect at the next connection of each drive that uses the application's proxy.</summary>
    Proxy = 1 << 6,

    /// <summary><see cref="AppSettings.Lock"/>.</summary>
    Lock = 1 << 7,

    /// <summary>
    /// <see cref="AppSettings.QuickOperations"/>. Takes effect at once: the engine reads these settings
    /// whenever it composes a menu, fills a drive's marker or starts an operation; nothing of them is fixed
    /// in a connected drive except the conflict choice, which each drive stores itself.
    /// </summary>
    QuickOperations = 1 << 8,

    /// <summary><see cref="AppSettings.DriveList"/>.</summary>
    DriveList = 1 << 9,

    /// <summary><see cref="AppSettings.Service"/>.</summary>
    Service = 1 << 10,

    /// <summary><see cref="AppSettings.Upload"/>.</summary>
    Upload = 1 << 11,

    /// <summary><see cref="AppSettings.Logging"/>.</summary>
    Logging = 1 << 12,

    /// <summary><see cref="AppSettings.Applications"/>. Takes effect at the next sign-in of the services concerned.</summary>
    Applications = 1 << 13,
}

/// <summary>
/// Every application setting, as one immutable document. Persisted per Windows user as JSON; exchanged
/// between the user interface and the engine as a whole.
/// </summary>
/// <remarks>
/// <para><b>What is not here.</b> The product has no account of its own, no licence key, no advertising
/// and no telemetry, so no setting of that kind exists. Secrets are never part of the document: the proxy
/// password, the secrets of application registrations and the PIN verifier live in the secret store.
/// Run-time state (window position, lock state, last errors) is not a setting.</para>
/// <para><b>Equality.</b> The compiler-generated equality compares the collection members
/// (<see cref="Applications"/>, the proxy's bypass rules) by reference. Use <see cref="AppSettingsComparer"/>
/// to compare two documents by content.</para>
/// <para><b>Serialisation.</b> Plain <c>System.Text.Json</c> with default options round-trips the document;
/// enumerations are written as their member names, durations as whole seconds with the unit in the
/// member name.</para>
/// </remarks>
public sealed record AppSettings
{
    /// <summary>The settings a fresh installation starts with: every member at its documented default.</summary>
    public static AppSettings Default { get; } = new();

    /// <summary>The schema version of the document. Default <see cref="SettingsSchema.CurrentVersion"/>.</summary>
    public int SchemaVersion { get; init; } = SettingsSchema.CurrentVersion;

    /// <summary>
    /// Change counter: the settings service adds one on every successful update. An update that carries a
    /// value other than the stored one was based on outdated settings and is refused. 0 for settings that
    /// were never stored.
    /// </summary>
    public long Revision { get; init; }

    /// <summary>Start with Windows, file manager on connect, drive icons.</summary>
    public GeneralSettings General { get; init; } = new();

    /// <summary>Sign-in browser and private mode.</summary>
    public BrowserSettings Browser { get; init; } = new();

    /// <summary>Interface language and custom language file.</summary>
    public LanguageSettings Language { get; init; } = new();

    /// <summary>Interface font and colour scheme.</summary>
    public AppearanceSettings Appearance { get; init; } = new();

    /// <summary>Cache folder, lifetimes and size limit.</summary>
    public AppCacheSettings Cache { get; init; } = new();

    /// <summary>Update check preference.</summary>
    public UpdateSettings Update { get; init; } = new();

    /// <summary>The application's proxy.</summary>
    public ProxySettings Proxy { get; init; } = new();

    /// <summary>Options of the application lock.</summary>
    public LockSettings Lock { get; init; } = new();

    /// <summary>Quick copy, move and delete.</summary>
    public QuickOperationSettings QuickOperations { get; init; } = new();

    /// <summary>Sort order of the drive list.</summary>
    public DriveListSettings DriveList { get; init; } = new();

    /// <summary>Settings of the optional background service component.</summary>
    public ServiceSettings Service { get; init; } = new();

    /// <summary>Upload behaviour without a control.</summary>
    public UploadSettings Upload { get; init; } = new();

    /// <summary>Log level and log file retention.</summary>
    public LoggingSettings Logging { get; init; } = new();

    /// <summary>
    /// The application registrations the user entered, keyed by <see cref="ApplicationKeys"/> (ordinal).
    /// Never <see langword="null"/>; empty by default. Identifiers only - see
    /// <see cref="ApplicationRegistration"/> for where the secrets are.
    /// </summary>
    public IReadOnlyDictionary<string, ApplicationRegistration> Applications { get; init; } =
        ReadOnlyDictionary<string, ApplicationRegistration>.Empty;

    /// <summary>The registration stored for a service, or <see langword="null"/> when the user entered none.</summary>
    /// <param name="applicationKey">A key of <see cref="ApplicationKeys"/>; <see langword="null"/> gives <see langword="null"/>.</param>
    /// <returns>The registration or <see langword="null"/>.</returns>
    public ApplicationRegistration? GetApplication(string? applicationKey) =>
        applicationKey is not null && Applications.TryGetValue(applicationKey, out ApplicationRegistration? registration)
            ? registration
            : null;

    /// <summary>
    /// Tells whether replacing <paramref name="previous"/> by this document makes the engine disconnect and
    /// reconnect the connected drives. Pure.
    /// </summary>
    /// <remarks>
    /// True only when the cache folder (<see cref="AppCacheSettings.Folder"/>, compared as a path: trimmed,
    /// without trailing separator, ignoring case, blank meaning the default folder) or
    /// <see cref="AppCacheSettings.EncryptContent"/> differs. Lifetimes, the size limit, retention and the
    /// disk-space thresholds never force a reconnect.
    /// </remarks>
    /// <param name="previous">The document in force before the change; must not be <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when the connected drives have to be reconnected.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="previous"/> is <see langword="null"/>.</exception>
    public bool RequiresDriveReconnect(AppSettings previous)
    {
        ArgumentNullException.ThrowIfNull(previous);
        return Cache.EncryptContent != previous.Cache.EncryptContent
            || !string.Equals(NormalizeFolder(Cache.Folder), NormalizeFolder(previous.Cache.Folder), StringComparison.OrdinalIgnoreCase);

        static string NormalizeFolder(string? folder)
        {
            if (string.IsNullOrWhiteSpace(folder))
            {
                return string.Empty;
            }

            string text = folder.Trim();
            string trimmed = text.TrimEnd('\\', '/');
            // A drive root keeps its separator ("D:\"); everything else loses it.
            return trimmed.Length == 2 && trimmed[1] == ':' ? trimmed + "\\" : trimmed;
        }
    }

    /// <summary>
    /// Tells which sections differ between this document and another, by content. Pure.
    /// <see cref="SchemaVersion"/> and <see cref="Revision"/> are not sections and are ignored.
    /// </summary>
    /// <param name="other">The document to compare with; must not be <see langword="null"/>.</param>
    /// <returns>The flags of all sections that differ; <see cref="SettingsSections.None"/> when the contents are equal.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="other"/> is <see langword="null"/>.</exception>
    public SettingsSections GetChangedSections(AppSettings other)
    {
        ArgumentNullException.ThrowIfNull(other);

        SettingsSections changed = SettingsSections.None;
        if (General != other.General) changed |= SettingsSections.General;
        if (Browser != other.Browser) changed |= SettingsSections.Browser;
        if (Language != other.Language) changed |= SettingsSections.Language;
        if (Appearance != other.Appearance) changed |= SettingsSections.Appearance;
        if (Cache != other.Cache) changed |= SettingsSections.Cache;
        if (Update != other.Update) changed |= SettingsSections.Update;
        if (!AppSettingsComparer.ProxyEquals(Proxy, other.Proxy)) changed |= SettingsSections.Proxy;
        if (Lock != other.Lock) changed |= SettingsSections.Lock;
        if (QuickOperations != other.QuickOperations) changed |= SettingsSections.QuickOperations;
        if (DriveList != other.DriveList) changed |= SettingsSections.DriveList;
        if (Service != other.Service) changed |= SettingsSections.Service;
        if (Upload != other.Upload) changed |= SettingsSections.Upload;
        if (Logging != other.Logging) changed |= SettingsSections.Logging;
        if (!AppSettingsComparer.ApplicationsEqual(Applications, other.Applications)) changed |= SettingsSections.Applications;
        return changed;
    }
}

/// <summary>
/// Compares <see cref="AppSettings"/> documents by content, including the collection members that the
/// compiler-generated record equality compares by reference. Pure and thread-safe.
/// </summary>
public sealed class AppSettingsComparer : IEqualityComparer<AppSettings>
{
    private AppSettingsComparer()
    {
    }

    /// <summary>The single instance.</summary>
    public static AppSettingsComparer Instance { get; } = new();

    /// <summary>
    /// Tells whether two documents have the same content, <see cref="AppSettings.SchemaVersion"/> and
    /// <see cref="AppSettings.Revision"/> included. Bypass rules are compared in order; dictionaries
    /// regardless of order.
    /// </summary>
    /// <param name="x">First document; may be <see langword="null"/>.</param>
    /// <param name="y">Second document; may be <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when both are <see langword="null"/> or equal by content.</returns>
    public bool Equals(AppSettings? x, AppSettings? y)
    {
        if (ReferenceEquals(x, y))
        {
            return true;
        }

        if (x is null || y is null)
        {
            return false;
        }

        return x.SchemaVersion == y.SchemaVersion
            && x.Revision == y.Revision
            && x.GetChangedSections(y) == SettingsSections.None;
    }

    /// <summary>A hash code consistent with <see cref="Equals(AppSettings, AppSettings)"/>.</summary>
    /// <param name="obj">The document; must not be <see langword="null"/>.</param>
    /// <returns>The hash code.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="obj"/> is <see langword="null"/>.</exception>
    public int GetHashCode(AppSettings obj)
    {
        ArgumentNullException.ThrowIfNull(obj);

        var hash = new HashCode();
        hash.Add(obj.SchemaVersion);
        hash.Add(obj.Revision);
        hash.Add(obj.General);
        hash.Add(obj.Browser);
        hash.Add(obj.Language);
        hash.Add(obj.Appearance);
        hash.Add(obj.Cache);
        hash.Add(obj.Update);
        hash.Add(obj.Proxy.Server);
        hash.Add(obj.Proxy.BypassRules.Count);
        hash.Add(obj.Lock);
        hash.Add(obj.QuickOperations);
        hash.Add(obj.DriveList);
        hash.Add(obj.Service);
        hash.Add(obj.Upload);
        hash.Add(obj.Logging);
        hash.Add(obj.Applications.Count);
        return hash.ToHashCode();
    }

    internal static bool ProxyEquals(ProxySettings x, ProxySettings y) =>
        x.Server == y.Server
        && x.BypassLocalAddresses == y.BypassLocalAddresses
        && StructuralEquality.SequenceEquals(x.BypassRules, y.BypassRules);

    internal static bool ApplicationsEqual(
        IReadOnlyDictionary<string, ApplicationRegistration> x,
        IReadOnlyDictionary<string, ApplicationRegistration> y)
    {
        if (ReferenceEquals(x, y))
        {
            return true;
        }

        if (x.Count != y.Count)
        {
            return false;
        }

        foreach (KeyValuePair<string, ApplicationRegistration> pair in x)
        {
            if (!y.TryGetValue(pair.Key, out ApplicationRegistration? other)
                || other is null
                || pair.Value is null
                || !StructuralEquality.DictionaryEquals(pair.Value.Values, other.Values))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>Content comparison of the read-only collections used in the persisted records.</summary>
internal static class StructuralEquality
{
    /// <summary>Same keys (ordinal) with the same values (ordinal), regardless of order.</summary>
    public static bool DictionaryEquals(IReadOnlyDictionary<string, string>? x, IReadOnlyDictionary<string, string>? y)
    {
        if (ReferenceEquals(x, y))
        {
            return true;
        }

        if (x is null || y is null || x.Count != y.Count)
        {
            return false;
        }

        foreach (KeyValuePair<string, string> pair in x)
        {
            if (!y.TryGetValue(pair.Key, out string? other) || !string.Equals(pair.Value, other, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Same elements in the same order, compared with the default comparer of <typeparamref name="T"/>.</summary>
    public static bool SequenceEquals<T>(IReadOnlyList<T>? x, IReadOnlyList<T>? y)
    {
        if (ReferenceEquals(x, y))
        {
            return true;
        }

        if (x is null || y is null || x.Count != y.Count)
        {
            return false;
        }

        EqualityComparer<T> comparer = EqualityComparer<T>.Default;
        for (int i = 0; i < x.Count; i++)
        {
            if (!comparer.Equals(x[i], y[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>An order-independent hash of a string dictionary, consistent with <see cref="DictionaryEquals"/>.</summary>
    public static int GetDictionaryHashCode(IReadOnlyDictionary<string, string>? values)
    {
        if (values is null)
        {
            return 0;
        }

        int hash = values.Count;
        foreach (KeyValuePair<string, string> pair in values)
        {
            hash ^= HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(pair.Key),
                pair.Value is null ? 0 : StringComparer.Ordinal.GetHashCode(pair.Value));
        }

        return hash;
    }
}
