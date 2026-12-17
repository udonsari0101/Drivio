using Drivio.Core.FileSystem;
using Drivio.Core.Providers;

namespace Drivio.Core.Settings;

/// <summary>
/// Every string key the application-settings contracts refer to: section titles, captions, choice
/// captions, duration units, update and proxy messages, validation messages, and the entries of the local
/// tools panel. Contracts never carry user-interface text; the application's resources supply the text for
/// each key and language.
/// </summary>
/// <remarks>
/// Keys follow the convention of <see cref="ProviderStringKeys"/>: dot-separated lower-case words of
/// letters and digits. <see cref="All"/> is the complete list of the keys introduced here; keys that are
/// shared with the provider contracts are exposed as aliases and are not repeated in it.
/// </remarks>
public static class SettingsStringKeys
{
    /// <summary>Every key introduced by the settings contracts, distinct, in ordinal order.</summary>
    public static IReadOnlyList<string> All { get; } = BuildAll();

    /// <summary>The caption key of a proxy kind.</summary>
    /// <param name="kind">The kind.</param>
    /// <returns>A key of <see cref="Proxy"/>; the key of <see cref="ProxyKind.None"/> for undefined values.</returns>
    public static string ProxyKindLabel(ProxyKind kind) => kind switch
    {
        ProxyKind.Http => Proxy.KindHttp,
        ProxyKind.Socks4 => Proxy.KindSocks4,
        ProxyKind.Socks4A => Proxy.KindSocks4A,
        ProxyKind.Socks5 => Proxy.KindSocks5,
        ProxyKind.FtpSite => Proxy.KindFtpSite,
        ProxyKind.FtpUser => Proxy.KindFtpUser,
        ProxyKind.FtpOpen => Proxy.KindFtpOpen,
        ProxyKind.FtpDoubleLogin => Proxy.KindFtpDoubleLogin,
        ProxyKind.SshTunnel => Proxy.KindSshTunnel,
        _ => Proxy.KindNone,
    };

    /// <summary>The caption key of a quick-operation conflict policy (shared by the settings page and the drive form).</summary>
    /// <param name="policy">The policy.</param>
    /// <returns>A key of <see cref="QuickOperations"/>.</returns>
    public static string ConflictPolicyLabel(QuickOperationConflictPolicy policy) => policy switch
    {
        QuickOperationConflictPolicy.Ask => QuickOperations.ActionAsk,
        QuickOperationConflictPolicy.Rename => QuickOperations.ConflictRename,
        QuickOperationConflictPolicy.Skip => QuickOperations.ConflictSkip,
        _ => QuickOperations.ConflictOverwrite,
    };

    /// <summary>The caption key of a quick-operation default action.</summary>
    /// <param name="action">The action.</param>
    /// <returns>A key of <see cref="QuickOperations"/>.</returns>
    public static string DefaultActionLabel(QuickOperationDefaultAction action) => action switch
    {
        QuickOperationDefaultAction.System => QuickOperations.ActionSystem,
        QuickOperationDefaultAction.Storage => QuickOperations.ActionStorage,
        _ => QuickOperations.ActionAsk,
    };

    /// <summary>The caption key of a sort field.</summary>
    /// <param name="field">The field.</param>
    /// <returns>A key of <see cref="DriveList"/>.</returns>
    public static string SortFieldLabel(DriveSortField field) => field switch
    {
        DriveSortField.Name => DriveList.SortByName,
        DriveSortField.MountPoint => DriveList.SortByMountPoint,
        DriveSortField.StorageType => DriveList.SortByStorageType,
        DriveSortField.State => DriveList.SortByState,
        _ => DriveList.SortManual,
    };

    /// <summary>The caption key of a log level.</summary>
    /// <param name="level">The level.</param>
    /// <returns>A key of <see cref="Logging"/>.</returns>
    public static string LogLevelLabel(AppLogLevel level) => level switch
    {
        AppLogLevel.Debug => Logging.LevelDebug,
        AppLogLevel.Warning => Logging.LevelWarning,
        AppLogLevel.Error => Logging.LevelError,
        _ => Logging.LevelInformation,
    };

    /// <summary>The caption key of a colour scheme.</summary>
    /// <param name="theme">The scheme.</param>
    /// <returns>A key of <see cref="Appearance"/>.</returns>
    public static string ThemeLabel(AppTheme theme) => theme switch
    {
        AppTheme.Light => Appearance.ThemeLight,
        AppTheme.Dark => Appearance.ThemeDark,
        _ => Appearance.ThemeSystem,
    };

    private static IReadOnlyList<string> BuildAll()
    {
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string key in Sections.All.Concat(General.All).Concat(Browser.All).Concat(Language.All)
                     .Concat(Appearance.All).Concat(Cache.All).Concat(Durations.All).Concat(Update.All)
                     .Concat(Proxy.All).Concat(Lock.All).Concat(QuickOperations.All).Concat(DriveList.All)
                     .Concat(Service.All).Concat(Logging.All).Concat(Applications.All).Concat(About.All)
                     .Concat(Tools.All).Concat(Validation.All))
        {
            keys.Add(key);
        }

        return Array.AsReadOnly(keys.ToArray());
    }

    /// <summary>Title of the settings page and of its sections, in page order.</summary>
    public static class Sections
    {
        /// <summary>Title of the settings page.</summary>
        public const string Title = "settings.title";

        /// <summary>Section: general.</summary>
        public const string General = "settings.section.general";

        /// <summary>Section: browser used for sign-in.</summary>
        public const string Browser = "settings.section.browser";

        /// <summary>Section: language and font.</summary>
        public const string Language = "settings.section.language";

        /// <summary>Section: cache folder and lifetimes.</summary>
        public const string Cache = "settings.section.cache";

        /// <summary>Section: update.</summary>
        public const string Update = "settings.section.update";

        /// <summary>Section: proxy.</summary>
        public const string Proxy = "settings.section.proxy";

        /// <summary>Section: application lock.</summary>
        public const string Lock = "settings.section.lock";

        /// <summary>Section: quick copy, move and delete.</summary>
        public const string QuickOperations = "settings.section.quickops";

        /// <summary>Section: application registrations of storage services.</summary>
        public const string Applications = "settings.section.applications";

        /// <summary>Section: diagnostics.</summary>
        public const string Diagnostics = "settings.section.diagnostics";

        /// <summary>Caption of every "restore the default" button.</summary>
        public const string RestoreDefault = "settings.restore.default";

        /// <summary>Caption of the help button of the page.</summary>
        public const string Help = "settings.help";

        internal static IReadOnlyList<string> All { get; } =
        [
            Title, General, Browser, Language, Cache, Update, Proxy, Lock, QuickOperations, Applications,
            Diagnostics, RestoreDefault, Help,
        ];
    }

    /// <summary>Captions of the general section.</summary>
    public static class General
    {
        /// <summary>Check box: start with Windows.</summary>
        public const string StartWithWindows = "settings.general.start.with.windows";

        /// <summary>Offer Task Scheduler as the sign-in method for installed Windows users.</summary>
        public const string StartAtLogon = "settings.general.start.at.logon";

        /// <summary>Task Scheduler could not change the sign-in method.</summary>
        public const string LogonTaskFailed = "settings.general.logon.task.failed";

        /// <summary>The user turned off the sign-in task.</summary>
        public const string LogonTaskDisabled = "settings.general.logon.task.disabled";

        /// <summary>Tool-tip of the small button that opens the Windows "Startup apps" page.</summary>
        public const string OpenStartupApps = "settings.general.open.startup.apps";

        /// <summary>Hint shown when the start-up entry is switched off in Windows.</summary>
        public const string StartupDisabledInWindows = "settings.general.startup.disabled.in.windows";

        /// <summary>Check box: open the file manager when a drive connects.</summary>
        public const string OpenFileManagerOnConnect = "settings.general.open.file.manager";

        /// <summary>Check box: also open the file manager for automatic connections.</summary>
        public const string OpenFileManagerOnAutomaticConnect = "settings.general.open.file.manager.automatic";

        /// <summary>Check box: use the storage's icon for connected drives.</summary>
        public const string UseStorageDriveIcons = "settings.general.drive.icons";

        internal static IReadOnlyList<string> All { get; } =
        [
            StartWithWindows, StartAtLogon, LogonTaskFailed, LogonTaskDisabled, OpenStartupApps, StartupDisabledInWindows, OpenFileManagerOnConnect,
            OpenFileManagerOnAutomaticConnect, UseStorageDriveIcons,
        ];
    }

    /// <summary>Captions of the browser section.</summary>
    public static class Browser
    {
        /// <summary>Check box: use a private window for sign-in.</summary>
        public const string UsePrivateWindow = "settings.browser.private";

        /// <summary>Caption of the browser list.</summary>
        public const string Select = "settings.browser.select";

        /// <summary>List entry: the system's default browser.</summary>
        public const string SystemDefault = "settings.browser.system.default";

        /// <summary>Hint: the chosen browser has no known private-window switch.</summary>
        public const string PrivateNotSupported = "settings.browser.private.not.supported";

        internal static IReadOnlyList<string> All { get; } = [UsePrivateWindow, Select, SystemDefault, PrivateNotSupported];
    }

    /// <summary>Captions of the language section.</summary>
    public static class Language
    {
        /// <summary>Caption of the language list.</summary>
        public const string Select = "settings.language.select";

        /// <summary>List entry: follow the Windows display language.</summary>
        public const string FollowSystem = "settings.language.follow.system";

        /// <summary>Button: load a custom language file.</summary>
        public const string LoadFile = "settings.language.file.load";

        /// <summary>Button: reload the custom language file.</summary>
        public const string ReloadFile = "settings.language.file.reload";

        /// <summary>Button: stop using the custom language file.</summary>
        public const string RemoveFile = "settings.language.file.remove";

        /// <summary>Message: the custom language file could not be read. Argument: the file name.</summary>
        public const string FileUnreadable = "settings.language.file.unreadable";

        internal static IReadOnlyList<string> All { get; } = [Select, FollowSystem, LoadFile, ReloadFile, RemoveFile, FileUnreadable];
    }

    /// <summary>Captions of font and colour scheme.</summary>
    public static class Appearance
    {
        /// <summary>Caption of the font list.</summary>
        public const string Font = "settings.appearance.font";

        /// <summary>List entry and button: the built-in font.</summary>
        public const string FontBuiltIn = "settings.appearance.font.builtin";

        /// <summary>Caption of the colour-scheme list.</summary>
        public const string Theme = "settings.appearance.theme";

        /// <summary>Colour scheme: follow Windows.</summary>
        public const string ThemeSystem = "settings.appearance.theme.system";

        /// <summary>Colour scheme: light.</summary>
        public const string ThemeLight = "settings.appearance.theme.light";

        /// <summary>Colour scheme: dark.</summary>
        public const string ThemeDark = "settings.appearance.theme.dark";

        internal static IReadOnlyList<string> All { get; } = [Font, FontBuiltIn, Theme, ThemeSystem, ThemeLight, ThemeDark];
    }

    /// <summary>Captions of the cache section.</summary>
    public static class Cache
    {
        /// <summary>Caption: cache folder.</summary>
        public const string Folder = "settings.cache.folder";

        /// <summary>Button: browse for the cache folder.</summary>
        public const string Browse = "settings.cache.folder.browse";

        /// <summary>Explanation: the folder must be on a local disk; changing it reconnects the drives.</summary>
        public const string FolderDescription = "settings.cache.folder.description";

        /// <summary>Confirmation before the connected drives are reconnected. Argument: number of connected drives.</summary>
        public const string ReconnectConfirmation = "settings.cache.reconnect.confirmation";

        /// <summary>Caption: read cache lifetime.</summary>
        public const string ReadLifetime = "settings.cache.read.lifetime";

        /// <summary>Caption: write cache lifetime.</summary>
        public const string WriteLifetime = "settings.cache.write.lifetime";

        /// <summary>Check box: limit the cache size of each drive.</summary>
        public const string LimitSize = "settings.cache.limit.size";

        /// <summary>Caption: size limit per drive in GB.</summary>
        public const string SizeLimit = "settings.cache.size.limit";

        /// <summary>Check box: encrypt the cache folder.</summary>
        public const string Encrypt = "settings.cache.encrypt";

        /// <summary>Check box: keep cached content across sessions.</summary>
        public const string Retain = "settings.cache.retain";

        /// <summary>Line: space used by the cache. Arguments: used size, free size on the cache disk.</summary>
        public const string Usage = "settings.cache.usage";

        /// <summary>Button: clear the cache.</summary>
        public const string Clear = "settings.cache.clear";

        /// <summary>Message after clearing. Arguments: number of files removed, size freed.</summary>
        public const string Cleared = "settings.cache.cleared";

        internal static IReadOnlyList<string> All { get; } =
        [
            Folder, Browse, FolderDescription, ReconnectConfirmation, ReadLifetime, WriteLifetime, LimitSize,
            SizeLimit, Encrypt, Retain, Usage, Clear, Cleared,
        ];
    }

    /// <summary>
    /// Texts for showing a duration choice (cache lifetimes, lock idle times, refresh intervals). Each takes
    /// the number as its argument; a choice of 0 is shown with <see cref="Off"/> or <see cref="None"/>.
    /// </summary>
    public static class Durations
    {
        /// <summary>A number of seconds. Argument: the count.</summary>
        public const string Seconds = "duration.seconds";

        /// <summary>A number of minutes. Argument: the count.</summary>
        public const string Minutes = "duration.minutes";

        /// <summary>A number of hours. Argument: the count.</summary>
        public const string Hours = "duration.hours";

        /// <summary>A number of days. Argument: the count.</summary>
        public const string Days = "duration.days";

        /// <summary>The choice "off" of a timer (lock idle time 0).</summary>
        public const string Off = "duration.off";

        /// <summary>The choice "do not keep" of a lifetime (cache lifetime 0).</summary>
        public const string None = "duration.none";

        /// <summary>The choice "automatic" of an interval.</summary>
        public const string Automatic = "duration.automatic";

        /// <summary>Exactly one second. No argument.</summary>
        public const string Second = "duration.second";

        /// <summary>Exactly one minute. No argument.</summary>
        public const string Minute = "duration.minute";

        /// <summary>Exactly one hour. No argument.</summary>
        public const string Hour = "duration.hour";

        /// <summary>Exactly one day. No argument.</summary>
        public const string Day = "duration.day";

        internal static IReadOnlyList<string> All { get; } =
            [Seconds, Minutes, Hours, Days, Off, None, Automatic, Second, Minute, Hour, Day];

        /// <summary>
        /// The key that shows a count of one unit: the singular key (<see cref="Second"/>, <see cref="Minute"/>,
        /// <see cref="Hour"/>, <see cref="Day"/>, which take no argument) for a count of 1, otherwise the plural
        /// key, which takes the count as its argument.
        /// </summary>
        /// <param name="pluralKey"><see cref="Seconds"/>, <see cref="Minutes"/>, <see cref="Hours"/> or <see cref="Days"/>.</param>
        /// <param name="count">The count.</param>
        /// <returns>The key to show.</returns>
        /// <exception cref="ArgumentException"><paramref name="pluralKey"/> is not one of the four plural keys.</exception>
        public static string ForCount(string pluralKey, long count)
        {
            string singular = pluralKey switch
            {
                Seconds => Second,
                Minutes => Minute,
                Hours => Hour,
                Days => Day,
                _ => throw new ArgumentException("Not a plural duration key: " + pluralKey, nameof(pluralKey)),
            };
            return count == 1 ? singular : pluralKey;
        }
    }

    /// <summary>Captions and messages of the update section.</summary>
    public static class Update
    {
        /// <summary>Button: check for updates.</summary>
        public const string Check = "settings.update.check";

        /// <summary>Check box: check for updates automatically.</summary>
        public const string CheckAutomatically = "settings.update.automatic";

        /// <summary>Check box: include pre-release versions.</summary>
        public const string IncludePrereleases = "settings.update.prereleases";

        /// <summary>Status: a check is running.</summary>
        public const string Checking = "settings.update.checking";

        /// <summary>Status: the application is up to date.</summary>
        public const string UpToDate = "settings.update.up.to.date";

        /// <summary>Status: a newer version exists. Arguments: version, release date.</summary>
        public const string Available = "settings.update.available";

        /// <summary>Button: open the download page.</summary>
        public const string OpenDownloadPage = "settings.update.open.download.page";

        /// <summary>Failure: no connection to the release feed.</summary>
        public const string FailedOffline = "settings.update.failed.offline";

        /// <summary>Failure: the release feed could not be understood.</summary>
        public const string FailedFeed = "settings.update.failed.feed";

        /// <summary>Failure: no release feed is configured (neither in the settings nor in the product).</summary>
        public const string NoFeed = "settings.update.no.feed";

        /// <summary>Caption: address of the release feed.</summary>
        public const string FeedAddress = "settings.update.feed.address";

        internal static IReadOnlyList<string> All { get; } =
        [
            Check, CheckAutomatically, IncludePrereleases, Checking, UpToDate, Available, OpenDownloadPage,
            FailedOffline, FailedFeed, NoFeed, FeedAddress,
        ];
    }

    /// <summary>Captions and messages of the proxy section (also used by a drive's own proxy dialog).</summary>
    public static class Proxy
    {
        /// <summary>Caption: proxy type.</summary>
        public const string Kind = "settings.proxy.kind";

        /// <summary>Proxy type: none.</summary>
        public const string KindNone = "settings.proxy.kind.none";

        /// <summary>Proxy type: HTTP.</summary>
        public const string KindHttp = "settings.proxy.kind.http";

        /// <summary>Proxy type: SOCKS 4.</summary>
        public const string KindSocks4 = "settings.proxy.kind.socks4";

        /// <summary>Proxy type: SOCKS 4a.</summary>
        public const string KindSocks4A = "settings.proxy.kind.socks4a";

        /// <summary>Proxy type: SOCKS 5.</summary>
        public const string KindSocks5 = "settings.proxy.kind.socks5";

        /// <summary>Proxy type: FTP proxy, SITE flavour.</summary>
        public const string KindFtpSite = "settings.proxy.kind.ftp.site";

        /// <summary>Proxy type: FTP proxy, USER flavour.</summary>
        public const string KindFtpUser = "settings.proxy.kind.ftp.user";

        /// <summary>Proxy type: FTP proxy, OPEN flavour.</summary>
        public const string KindFtpOpen = "settings.proxy.kind.ftp.open";

        /// <summary>Proxy type: FTP proxy with two logins.</summary>
        public const string KindFtpDoubleLogin = "settings.proxy.kind.ftp.double.login";

        /// <summary>Proxy type: SSH tunnel.</summary>
        public const string KindSshTunnel = "settings.proxy.kind.ssh.tunnel";

        /// <summary>Caption: proxy server.</summary>
        public const string Host = "settings.proxy.host";

        /// <summary>Caption: port.</summary>
        public const string Port = "settings.proxy.port";

        /// <summary>Caption: user name.</summary>
        public const string UserName = "settings.proxy.username";

        /// <summary>Caption: password.</summary>
        public const string Password = "settings.proxy.password";

        /// <summary>Caption: private key file (SSH tunnel).</summary>
        public const string KeyFile = "settings.proxy.key.file";

        /// <summary>Caption: passphrase of the private key (SSH tunnel).</summary>
        public const string KeyPassphrase = "settings.proxy.key.passphrase";

        /// <summary>Caption: addresses that bypass the proxy.</summary>
        public const string BypassRules = "settings.proxy.bypass";

        /// <summary>Explanation of the bypass rule grammar.</summary>
        public const string BypassRulesDescription = "settings.proxy.bypass.description";

        /// <summary>Check box: do not use the proxy for local addresses.</summary>
        public const string BypassLocal = "settings.proxy.bypass.local";

        /// <summary>Button: apply.</summary>
        public const string Apply = "settings.proxy.apply";

        /// <summary>Button: take over the proxy Windows uses.</summary>
        public const string UseSystem = "settings.proxy.use.system";

        /// <summary>Message: Windows has no proxy configured.</summary>
        public const string NoSystemProxy = "settings.proxy.no.system.proxy";

        /// <summary>Failure: the proxy could not be reached.</summary>
        public const string ErrorUnreachable = "settings.proxy.error.unreachable";

        /// <summary>Failure: the proxy rejected the user name or password.</summary>
        public const string ErrorAuthentication = "settings.proxy.error.authentication";

        /// <summary>Failure: the proxy did not answer in time.</summary>
        public const string ErrorTimeout = "settings.proxy.error.timeout";

        /// <summary>Failure: the server at that address does not speak the chosen proxy protocol.</summary>
        public const string ErrorProtocol = "settings.proxy.error.protocol";

        /// <summary>Remark of a successful check: the proxy answered, but its credentials could not be checked without a real connection (SSH tunnel).</summary>
        public const string CredentialsNotChecked = "settings.proxy.credentials.not.checked";

        internal static IReadOnlyList<string> All { get; } =
        [
            Kind, KindNone, KindHttp, KindSocks4, KindSocks4A, KindSocks5, KindFtpSite, KindFtpUser, KindFtpOpen,
            KindFtpDoubleLogin, KindSshTunnel, Host, Port, UserName, Password, KeyFile, KeyPassphrase, BypassRules,
            BypassRulesDescription, BypassLocal, Apply, UseSystem, NoSystemProxy, ErrorUnreachable, ErrorAuthentication,
            ErrorTimeout, ErrorProtocol, CredentialsNotChecked,
        ];
    }

    /// <summary>Captions of the lock section of the settings page. The lock screen and the PIN dialog have their keys in <c>SecurityStringKeys</c>.</summary>
    public static class Lock
    {
        /// <summary>Check box: use the application lock.</summary>
        public const string Enabled = "settings.lock.enabled";

        /// <summary>Button: change the PIN.</summary>
        public const string ChangePin = "settings.lock.change.pin";

        /// <summary>Caption: idle time.</summary>
        public const string IdleTime = "settings.lock.idle.time";

        /// <summary>Check box: disconnect drives after the idle time.</summary>
        public const string DisconnectOnIdle = "settings.lock.disconnect.on.idle";

        /// <summary>Check box: disconnect drives when locking by hand.</summary>
        public const string DisconnectOnManualLock = "settings.lock.disconnect.on.manual.lock";

        /// <summary>Check box: connect drives after unlocking.</summary>
        public const string ConnectAfterUnlock = "settings.lock.connect.after.unlock";

        /// <summary>Check box: start locked.</summary>
        public const string LockAtStart = "settings.lock.at.start";

        internal static IReadOnlyList<string> All { get; } =
        [
            Enabled, ChangePin, IdleTime, DisconnectOnIdle, DisconnectOnManualLock, ConnectAfterUnlock, LockAtStart,
        ];
    }

    /// <summary>Captions of the quick-operation settings; the conflict choices are shared with the drive form.</summary>
    public static class QuickOperations
    {
        /// <summary>Check box: use quick copy, move and delete in the file manager.</summary>
        public const string Enabled = "settings.quickops.enabled";

        /// <summary>Caption: parallel operations.</summary>
        public const string Parallelism = "settings.quickops.parallelism";

        /// <summary>Caption: who handles copy, move and delete inside a drive.</summary>
        public const string DefaultAction = "settings.quickops.default.action";

        /// <summary>Default action: ask each time.</summary>
        public const string ActionAsk = "settings.quickops.action.ask";

        /// <summary>Default action: Windows.</summary>
        public const string ActionSystem = "settings.quickops.action.system";

        /// <summary>Default action: the storage itself.</summary>
        public const string ActionStorage = "settings.quickops.action.storage";

        /// <summary>Caption: if the name already exists.</summary>
        public const string Conflict = "settings.quickops.conflict";

        /// <summary>Explains where to change the conflict policy of an existing drive.</summary>
        public const string ConflictScope = "settings.quickops.conflict.scope";

        /// <summary>Conflict choice: overwrite the target.</summary>
        public const string ConflictOverwrite = "settings.quickops.conflict.overwrite";

        /// <summary>Conflict choice: rename the incoming item.</summary>
        public const string ConflictRename = "settings.quickops.conflict.rename";

        /// <summary>Conflict choice: skip the incoming item.</summary>
        public const string ConflictSkip = "settings.quickops.conflict.skip";

        internal static IReadOnlyList<string> All { get; } =
        [
            Enabled, Parallelism, DefaultAction, ActionAsk, ActionSystem, ActionStorage, Conflict, ConflictOverwrite,
            ConflictRename, ConflictScope, ConflictSkip,
        ];
    }

    /// <summary>Entries of the sort menu of the drive list.</summary>
    public static class DriveList
    {
        /// <summary>Title of the sort menu.</summary>
        public const string SortTitle = "settings.sort.title";

        /// <summary>Sort field: manual order.</summary>
        public const string SortManual = "settings.sort.field.manual";

        /// <summary>Sort field: name.</summary>
        public const string SortByName = "settings.sort.field.name";

        /// <summary>Sort field: mount point.</summary>
        public const string SortByMountPoint = "settings.sort.field.mount.point";

        /// <summary>Sort field: storage type.</summary>
        public const string SortByStorageType = "settings.sort.field.storage.type";

        /// <summary>Sort field: state.</summary>
        public const string SortByState = "settings.sort.field.state";

        /// <summary>Sort direction: ascending.</summary>
        public const string Ascending = "settings.sort.direction.ascending";

        /// <summary>Sort direction: descending.</summary>
        public const string Descending = "settings.sort.direction.descending";

        internal static IReadOnlyList<string> All { get; } =
        [
            SortTitle, SortManual, SortByName, SortByMountPoint, SortByStorageType, SortByState, Ascending, Descending,
        ];
    }

    /// <summary>Captions of the settings that need the background service component.</summary>
    public static class Service
    {
        /// <summary>Check box: connect public drives when Windows starts.</summary>
        public const string ConnectPublicDrivesAtBoot = "settings.service.connect.public.at.boot";

        internal static IReadOnlyList<string> All { get; } = [ConnectPublicDrivesAtBoot];
    }

    /// <summary>Captions of the diagnostics settings.</summary>
    public static class Logging
    {
        /// <summary>Caption: log detail.</summary>
        public const string Level = "settings.log.level";

        /// <summary>Log detail: everything.</summary>
        public const string LevelDebug = "settings.log.level.debug";

        /// <summary>Log detail: normal.</summary>
        public const string LevelInformation = "settings.log.level.information";

        /// <summary>Log detail: warnings and errors.</summary>
        public const string LevelWarning = "settings.log.level.warning";

        /// <summary>Log detail: errors only.</summary>
        public const string LevelError = "settings.log.level.error";

        /// <summary>Check box: mask hosts, accounts and paths in log files.</summary>
        public const string Redact = "settings.log.redact";

        /// <summary>Button: open the log folder.</summary>
        public const string OpenFolder = "settings.log.open.folder";

        internal static IReadOnlyList<string> All { get; } =
        [
            Level, LevelDebug, LevelInformation, LevelWarning, LevelError, Redact, OpenFolder,
        ];
    }

    /// <summary>Texts of the application-registration section.</summary>
    public static class Applications
    {
        /// <summary>Explanation: which services need a registration and that the values stay on this computer.</summary>
        public const string Description = "settings.applications.description";

        /// <summary>State of one registration: not entered.</summary>
        public const string NotConfigured = "settings.applications.not.configured";

        /// <summary>State of one registration: entered.</summary>
        public const string Configured = "settings.applications.configured";

        /// <summary>Button: enter or change a registration.</summary>
        public const string Edit = "settings.applications.edit";

        /// <summary>Button: remove a registration.</summary>
        public const string Remove = "settings.applications.remove";

        internal static IReadOnlyList<string> All { get; } = [Description, NotConfigured, Configured, Edit, Remove];
    }

    /// <summary>Texts of the footer of the settings page and of the "about" entry.</summary>
    public static class About
    {
        /// <summary>Line: version. Argument: the version.</summary>
        public const string Version = "about.version";

        /// <summary>Link: licence.</summary>
        public const string License = "about.license";

        /// <summary>Link: third-party notices.</summary>
        public const string ThirdPartyNotices = "about.third.party.notices";

        /// <summary>Line: state of the file-system driver. Arguments: state text, version.</summary>
        public const string Driver = "about.driver";

        internal static IReadOnlyList<string> All { get; } = [Version, License, ThirdPartyNotices, Driver];
    }

    /// <summary>Entries of the tools panel opened from the title bar (export, import, process monitor, lock, help, about).</summary>
    public static class Tools
    {
        /// <summary>Title and tool-tip of the title-bar button that opens the panel.</summary>
        public const string Title = "tools.title";

        /// <summary>Entry: export the configuration.</summary>
        public const string Export = "tools.export";

        /// <summary>Entry: import a configuration.</summary>
        public const string Import = "tools.import";

        /// <summary>Entry: process monitor.</summary>
        public const string ProcessMonitor = "tools.process.monitor";

        /// <summary>Entry: pending uploads.</summary>
        public const string PendingUploads = "tools.pending.uploads";

        /// <summary>Entry: lock now.</summary>
        public const string LockNow = "tools.lock.now";

        /// <summary>Entry: help.</summary>
        public const string Help = "tools.help";

        /// <summary>Entry: about.</summary>
        public const string About = "tools.about";

        internal static IReadOnlyList<string> All { get; } =
        [
            Title, Export, Import, ProcessMonitor, PendingUploads, LockNow, Help, About,
        ];
    }

    /// <summary>Messages of <see cref="AppSettingsValidator"/> and of the other option validators of the application.</summary>
    public static class Validation
    {
        /// <summary>A required value is missing. Shared with the provider forms.</summary>
        public const string Required = ProviderStringKeys.Validation.Required;

        /// <summary>A number is outside its range. Arguments: minimum, maximum. Shared with the provider forms.</summary>
        public const string OutOfRange = ProviderStringKeys.Validation.OutOfRange;

        /// <summary>A text is too long. Argument: the limit. Shared with the provider forms.</summary>
        public const string TooLong = ProviderStringKeys.Validation.TooLong;

        /// <summary>The value is not acceptable.</summary>
        public const string InvalidValue = "validation.invalid.value";

        /// <summary>The path is not an absolute path on a local disk.</summary>
        public const string InvalidPath = "validation.invalid.path";

        /// <summary>The list has too many entries. Argument: the limit.</summary>
        public const string TooMany = "validation.too.many";

        /// <summary>The host name or address contains characters that cannot be part of one.</summary>
        public const string InvalidHost = "validation.invalid.host";

        /// <summary>A secret was found where only non-secret values may be stored.</summary>
        public const string SecretNotAllowed = "validation.secret.not.allowed";

        /// <summary>The data was written by a newer version of the application. Arguments: version found, version supported.</summary>
        public const string SchemaTooNew = "validation.schema.too.new";

        /// <summary>The language is not a culture name.</summary>
        public const string InvalidLanguage = "validation.settings.invalid.language";

        /// <summary>A bypass rule is malformed. Argument: the rule.</summary>
        public const string InvalidBypassRule = "validation.settings.invalid.bypass.rule";

        /// <summary>An application registration names an unknown service. Argument: the key.</summary>
        public const string UnknownApplication = "validation.settings.unknown.application";

        /// <summary>An application registration has a value for an unknown field. Argument: the field key.</summary>
        public const string UnknownApplicationField = "validation.settings.unknown.application.field";

        internal static IReadOnlyList<string> All { get; } =
        [
            InvalidValue, InvalidPath, TooMany, InvalidHost, SecretNotAllowed, SchemaTooNew, InvalidLanguage,
            InvalidBypassRule, UnknownApplication, UnknownApplicationField,
        ];
    }
}
