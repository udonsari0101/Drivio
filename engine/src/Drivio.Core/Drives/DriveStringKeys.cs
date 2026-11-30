using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Settings;

namespace Drivio.Core.Drives;

/// <summary>
/// Every string key the drive contracts refer to: captions and explanations of the options that every
/// drive has, choice captions, names of states, activities and connect stages, row commands, indicator
/// tool-tips, fallback notes, validation messages and engine error messages.
/// </summary>
/// <remarks>
/// Keys follow the convention of <see cref="ProviderStringKeys"/>: dot-separated lower-case words of
/// letters and digits. The captions of the common form fields use the same <c>field.</c> prefix as the
/// provider fields, in the sub-spaces <c>field.drive.</c>, <c>field.mount.</c>, <c>field.option.</c>,
/// <c>field.network.</c> and <c>field.advanced.</c>. <see cref="All"/> is the complete list of the keys
/// introduced here, including the message key of every <see cref="EngineErrorKind"/>; keys shared with
/// other contracts are exposed as aliases and not repeated in it.
/// </remarks>
public static class DriveStringKeys
{
    /// <summary>Every key introduced by the drive contracts, distinct, in ordinal order.</summary>
    public static IReadOnlyList<string> All { get; } = BuildAll();

    /// <summary>The name key of a drive state.</summary>
    /// <param name="state">The state.</param>
    /// <returns>A key of <see cref="States"/>; the key of <see cref="DriveState.Disconnected"/> for undefined values.</returns>
    public static string StateName(DriveState state) => state switch
    {
        DriveState.Connecting => States.Connecting,
        DriveState.WaitingForSignIn => States.WaitingForSignIn,
        DriveState.Connected => States.Connected,
        DriveState.SavingPendingUploads => States.SavingPendingUploads,
        DriveState.Disconnecting => States.Disconnecting,
        DriveState.Reconnecting => States.Reconnecting,
        DriveState.SignInRequired => States.SignInRequired,
        DriveState.Error => States.Error,
        _ => States.Disconnected,
    };

    /// <summary>The name key of a row activity.</summary>
    /// <param name="activity">The activity.</param>
    /// <returns>A key of <see cref="Activities"/>.</returns>
    public static string ActivityName(DriveActivity activity) => activity switch
    {
        DriveActivity.Connecting => Activities.Connecting,
        DriveActivity.Disconnecting => Activities.Disconnecting,
        DriveActivity.Authorizing => Activities.Authorizing,
        DriveActivity.Adding => Activities.Adding,
        DriveActivity.Editing => Activities.Editing,
        DriveActivity.Deleting => Activities.Deleting,
        DriveActivity.Saving => Activities.Saving,
        DriveActivity.Reconnecting => Activities.Reconnecting,
        _ => Activities.Idle,
    };

    /// <summary>The text key of a connect stage.</summary>
    /// <param name="stage">The stage.</param>
    /// <returns>A key of <see cref="Stages"/>.</returns>
    public static string StageName(DriveConnectStage stage) => stage switch
    {
        DriveConnectStage.SigningIn => Stages.SigningIn,
        DriveConnectStage.Authenticating => Stages.Authenticating,
        DriveConnectStage.StartingFileSystem => Stages.StartingFileSystem,
        DriveConnectStage.Mounting => Stages.Mounting,
        DriveConnectStage.AnnouncingDrive => Stages.AnnouncingDrive,
        DriveConnectStage.ReadingSpace => Stages.ReadingSpace,
        DriveConnectStage.Completed => Stages.Completed,
        _ => Stages.Preparing,
    };

    /// <summary>The text key of what a drive waits for.</summary>
    /// <param name="reason">The reason.</param>
    /// <returns>A key of <see cref="WaitReasons"/>, or <see langword="null"/> for <see cref="DriveWaitReason.None"/> and undefined values.</returns>
    public static string? WaitReasonText(DriveWaitReason reason) => reason switch
    {
        DriveWaitReason.RetryDelay => WaitReasons.RetryDelay,
        DriveWaitReason.Network => WaitReasons.Network,
        DriveWaitReason.BrowserSignIn => WaitReasons.BrowserSignIn,
        DriveWaitReason.UserPrompt => WaitReasons.UserPrompt,
        DriveWaitReason.AppUnlock => WaitReasons.AppUnlock,
        DriveWaitReason.PendingUploads => WaitReasons.PendingUploads,
        DriveWaitReason.StorageBackoff => WaitReasons.StorageBackoff,
        _ => null,
    };

    /// <summary>The caption key of a drive option.</summary>
    /// <param name="optionKey">A constant of <see cref="DriveOptionKeys"/>.</param>
    /// <returns>
    /// The option's caption key in <see cref="Options"/>. The members of a proxy endpoint map to the shared
    /// captions of <see cref="SettingsStringKeys.Proxy"/>. Identifiers of provider settings
    /// (<see cref="DriveOptionKeys.SettingPrefix"/>) and unknown identifiers give <see cref="Options.Other"/>:
    /// the caption of a provider setting is its field's own label key.
    /// </returns>
    public static string OptionLabel(string? optionKey) => optionKey switch
    {
        DriveOptionKeys.Name => Options.Name,
        DriveOptionKeys.Storage => Options.Storage,
        DriveOptionKeys.SubKind => Options.SubKind,
        DriveOptionKeys.MountUseLetter => Options.MountUseLetter,
        DriveOptionKeys.MountLetter => Options.MountLetter,
        DriveOptionKeys.MountFolder => Options.MountFolder,
        DriveOptionKeys.LocalDisk => Options.LocalDisk,
        DriveOptionKeys.Scope => Options.Scope,
        DriveOptionKeys.LocalDiskVariant => Options.LocalDiskVariant,
        DriveOptionKeys.UncServer => Options.UncServer,
        DriveOptionKeys.UncShare => Options.UncShare,
        DriveOptionKeys.LanShare => Options.LanShare,
        DriveOptionKeys.ConnectAtStart => Options.ConnectAtStart,
        DriveOptionKeys.ConnectAtBoot => Options.ConnectAtBoot,
        DriveOptionKeys.SignInEachTime => Options.SignInEachTime,
        DriveOptionKeys.ReadOnly => Options.ReadOnly,
        DriveOptionKeys.FileLock => Options.FileLock,
        DriveOptionKeys.HideDotFiles => Options.HideDotFiles,
        DriveOptionKeys.UseProxy => Options.UseProxy,
        DriveOptionKeys.ProxyType => SettingsStringKeys.Proxy.Kind,
        DriveOptionKeys.ProxyHost => SettingsStringKeys.Proxy.Host,
        DriveOptionKeys.ProxyPort => SettingsStringKeys.Proxy.Port,
        DriveOptionKeys.ProxyUser => SettingsStringKeys.Proxy.UserName,
        DriveOptionKeys.ProxyKeyFile => SettingsStringKeys.Proxy.KeyFile,
        DriveOptionKeys.AddressFailover => Options.AddressFailover,
        DriveOptionKeys.Capacity => Options.Capacity,
        DriveOptionKeys.DownloadLimitOn or DriveOptionKeys.DownloadLimit => Options.DownloadLimit,
        DriveOptionKeys.UploadLimitOn or DriveOptionKeys.UploadLimit => Options.UploadLimit,
        DriveOptionKeys.Preview => Options.Preview,
        DriveOptionKeys.InstantProperties => Options.InstantProperties,
        DriveOptionKeys.AsyncRefresh => Options.AsyncRefresh,
        DriveOptionKeys.RefreshInterval => Options.RefreshInterval,
        DriveOptionKeys.KeepModified => Options.KeepModified,
        DriveOptionKeys.ProcessMonitor => Options.ProcessMonitor,
        DriveOptionKeys.QuickOps => Options.QuickOps,
        DriveOptionKeys.QuickOpsConflict => SettingsStringKeys.QuickOperations.Conflict,
        DriveOptionKeys.DeletePolicy => Options.DeletePolicy,
        DriveOptionKeys.UploadMode => Options.UploadMode,
        DriveOptionKeys.Icon => Options.Icon,
        DriveOptionKeys.ProcessAccess => Options.ProcessAccess,
        DriveOptionKeys.TuningPersistMetadata => Options.PersistMetadata,
        _ => Options.Other,
    };

    /// <summary>The tool-tip key of an indicator kind in its ordinary form.</summary>
    /// <param name="kind">The kind.</param>
    /// <returns>A key of <see cref="Indicators"/>. <see cref="DriveIndicators.Compute"/> may choose a more specific key (read-only by storage, failed uploads).</returns>
    public static string IndicatorLabel(DriveIndicatorKind kind) => kind switch
    {
        DriveIndicatorKind.ReadActivity => Indicators.ReadActivity,
        DriveIndicatorKind.WriteActivity => Indicators.WriteActivity,
        DriveIndicatorKind.NetworkDrive => Indicators.NetworkDrive,
        DriveIndicatorKind.LocalDisk => Indicators.LocalDisk,
        DriveIndicatorKind.PublicScope => Indicators.PublicScope,
        DriveIndicatorKind.FolderMount => Indicators.FolderMount,
        DriveIndicatorKind.SecureConnection => Indicators.SecureConnection,
        DriveIndicatorKind.AutoConnect => Indicators.AutoConnect,
        DriveIndicatorKind.ConnectAtBoot => Indicators.ConnectAtBoot,
        DriveIndicatorKind.SignInEachTime => Indicators.SignInEachTime,
        DriveIndicatorKind.ReadOnly => Indicators.ReadOnly,
        DriveIndicatorKind.FileLock => Indicators.FileLock,
        DriveIndicatorKind.Proxy => Indicators.Proxy,
        DriveIndicatorKind.DownloadLimit => Indicators.DownloadLimit,
        DriveIndicatorKind.UploadLimit => Indicators.UploadLimit,
        DriveIndicatorKind.AlternateAddress => Indicators.AlternateAddress,
        DriveIndicatorKind.PendingUploads => Indicators.PendingUploads,
        _ => Indicators.OptionUnavailable,
    };

    /// <summary>The caption key of what a drive letter is currently used for, shown as a suffix in the letter list.</summary>
    /// <param name="use">The use.</param>
    /// <returns>A key of <see cref="Choices"/>, or <see langword="null"/> for a free letter.</returns>
    public static string? LetterUseLabel(DriveLetterUse use) => use switch
    {
        DriveLetterUse.Free => null,
        DriveLetterUse.LocalDrive => Choices.LetterInUseLocal,
        DriveLetterUse.NetworkDrive => Choices.LetterInUseNetwork,
        DriveLetterUse.OwnMount => Choices.LetterInUseOwn,
        DriveLetterUse.StaleOwnMount => Choices.LetterInUseStale,
        _ => Choices.LetterInUseOther,
    };

    private static IReadOnlyList<string> BuildAll()
    {
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string key in Options.All.Concat(Choices.All).Concat(States.All).Concat(Activities.All)
                     .Concat(Stages.All).Concat(WaitReasons.All).Concat(Commands.All).Concat(Row.All)
                     .Concat(Indicators.All).Concat(Fallbacks.All).Concat(Validation.All))
        {
            keys.Add(key);
        }

        foreach (EngineErrorKind kind in Enum.GetValues<EngineErrorKind>())
        {
            keys.Add(EngineError.GetMessageKey(kind));
        }

        return Array.AsReadOnly(keys.ToArray());
    }

    /// <summary>Captions and explanations of the options every drive has.</summary>
    public static class Options
    {
        /// <summary>Caption: drive name.</summary>
        public const string Name = "field.drive.name";

        /// <summary>Placeholder of the drive name box.</summary>
        public const string NamePlaceholder = "field.drive.name.placeholder";

        /// <summary>Caption: storage type.</summary>
        public const string Storage = "field.drive.storage";

        /// <summary>Caption: part of the account.</summary>
        public const string SubKind = "field.drive.subkind";

        /// <summary>Check box: mount to a drive letter.</summary>
        public const string MountUseLetter = "field.mount.use.letter";

        /// <summary>Caption: drive letter.</summary>
        public const string MountLetter = "field.mount.letter";

        /// <summary>Caption: folder to mount into.</summary>
        public const string MountFolder = "field.mount.folder";

        /// <summary>Button: browse for the mount folder.</summary>
        public const string MountFolderBrowse = "field.mount.folder.browse";

        /// <summary>Explanation: the folder must be empty and on a local NTFS volume.</summary>
        public const string MountFolderDescription = "field.mount.folder.description";

        /// <summary>Caption: local-disk technique.</summary>
        public const string LocalDiskVariant = "field.mount.local.disk.variant";

        /// <summary>Caption: network name, server part.</summary>
        public const string UncServer = "field.mount.unc.server";

        /// <summary>Caption: network name, share part.</summary>
        public const string UncShare = "field.mount.unc.share";

        /// <summary>Caption: share the drive on the local network.</summary>
        public const string LanShare = "field.mount.lan.share";

        /// <summary>Check box: connect automatically at program start.</summary>
        public const string ConnectAtStart = "field.option.connect.at.start";

        /// <summary>Check box: connect at boot (the caption of the same box for a public local disk).</summary>
        public const string ConnectAtBoot = "field.option.connect.at.boot";

        /// <summary>Check box: sign in on each connection.</summary>
        public const string SignInEachTime = "field.option.sign.in.each.time";

        /// <summary>Check box: read-only.</summary>
        public const string ReadOnly = "field.option.read.only";

        /// <summary>Hint: read-only is fixed because the storage cannot be written to.</summary>
        public const string ReadOnlyForced = "field.option.read.only.forced";

        /// <summary>Check box: local disk.</summary>
        public const string LocalDisk = "field.option.local.disk";

        /// <summary>Caption of the public / private choice.</summary>
        public const string Scope = "field.option.scope";

        /// <summary>Check box: file lock.</summary>
        public const string FileLock = "field.option.file.lock";

        /// <summary>Check box: show dot files as hidden.</summary>
        public const string HideDotFiles = "field.option.hide.dot.files";

        /// <summary>Check box: use proxy.</summary>
        public const string UseProxy = "field.network.use.proxy";

        /// <summary>Tool-tip of the small button that opens the proxy settings.</summary>
        public const string ProxySettings = "field.network.proxy.settings";

        /// <summary>Caption: order in which addresses are tried.</summary>
        public const string AddressFailover = "field.network.address.failover";

        /// <summary>Header of the advanced block.</summary>
        public const string AdvancedHeader = "field.advanced.header";

        /// <summary>The small "may slow down" tag next to an option; its tool-tip is <see cref="SlowHintDescription"/>.</summary>
        public const string SlowHint = "field.advanced.slow";

        /// <summary>Tool-tip of the "may slow down" tag: responses may become slower.</summary>
        public const string SlowHintDescription = "field.advanced.slow.description";

        /// <summary>Caption: total capacity (GB).</summary>
        public const string Capacity = "field.advanced.capacity";

        /// <summary>Caption of the bandwidth group.</summary>
        public const string Bandwidth = "field.advanced.bandwidth";

        /// <summary>Check box: limit download speed (MB/s).</summary>
        public const string DownloadLimit = "field.advanced.download.limit";

        /// <summary>Check box: limit upload speed (MB/s).</summary>
        public const string UploadLimit = "field.advanced.upload.limit";

        /// <summary>Check box: file preview.</summary>
        public const string Preview = "field.advanced.preview";

        /// <summary>Check box: get file properties instantly.</summary>
        public const string InstantProperties = "field.advanced.instant.properties";

        /// <summary>Explanation of "get file properties instantly".</summary>
        public const string InstantPropertiesDescription = "field.advanced.instant.properties.description";

        /// <summary>Check box: update storage changes asynchronously.</summary>
        public const string AsyncRefresh = "field.advanced.async.refresh";

        /// <summary>Caption: refresh interval (seconds).</summary>
        public const string RefreshInterval = "field.advanced.refresh.interval";

        /// <summary>Check box: keep "date modified" of files and folders.</summary>
        public const string KeepModified = "field.advanced.keep.modified";

        /// <summary>Explanation of "keep date modified".</summary>
        public const string KeepModifiedDescription = "field.advanced.keep.modified.description";

        /// <summary>Check box: monitor processes that access files.</summary>
        public const string ProcessMonitor = "field.advanced.process.monitor";

        /// <summary>Check box: quick copy, move and delete inside the storage.</summary>
        public const string QuickOps = "field.advanced.quick.ops";

        /// <summary>Caption: what deleting does in the storage.</summary>
        public const string DeletePolicy = "field.advanced.delete.policy";

        /// <summary>Caption: when changed files are uploaded.</summary>
        public const string UploadMode = "field.advanced.upload.mode";

        /// <summary>Caption: drive icon.</summary>
        public const string Icon = "field.advanced.icon";

        /// <summary>Caption: restrict which programs may use the drive.</summary>
        public const string ProcessAccess = "field.advanced.process.access";

        /// <summary>Caption: keep folder listings across restarts.</summary>
        public const string PersistMetadata = "field.advanced.persist.metadata";

        /// <summary>Caption used for an option that has no caption of its own.</summary>
        public const string Other = "field.option.other";

        internal static IReadOnlyList<string> All { get; } =
        [
            Name, NamePlaceholder, Storage, SubKind, MountUseLetter, MountLetter, MountFolder, MountFolderBrowse,
            MountFolderDescription, LocalDiskVariant, UncServer, UncShare, LanShare, ConnectAtStart, ConnectAtBoot,
            SignInEachTime, ReadOnly, ReadOnlyForced, LocalDisk, Scope, FileLock, HideDotFiles, UseProxy, ProxySettings,
            AddressFailover, AdvancedHeader, SlowHint, SlowHintDescription, Capacity, Bandwidth, DownloadLimit,
            UploadLimit, Preview, InstantProperties, InstantPropertiesDescription, AsyncRefresh, RefreshInterval,
            KeepModified, KeepModifiedDescription, ProcessMonitor, QuickOps, DeletePolicy, UploadMode, Icon,
            ProcessAccess, PersistMetadata, Other,
        ];
    }

    /// <summary>Captions of the choices of drive options.</summary>
    public static class Choices
    {
        /// <summary>Scope: private.</summary>
        public const string ScopePrivate = "choice.scope.private";

        /// <summary>Scope: public.</summary>
        public const string ScopePublic = "choice.scope.public";

        /// <summary>Letter list: choose a free letter at each connection.</summary>
        public const string LetterAutomatic = "choice.letter.automatic";

        /// <summary>Letter list suffix: in use by a local drive.</summary>
        public const string LetterInUseLocal = "choice.letter.in.use.local";

        /// <summary>Letter list suffix: in use by a network drive.</summary>
        public const string LetterInUseNetwork = "choice.letter.in.use.network";

        /// <summary>Letter list suffix: in use by another drive of this application. Argument: that drive's name.</summary>
        public const string LetterInUseOwn = "choice.letter.in.use.own";

        /// <summary>Letter list suffix: left over from an earlier run; it will be released.</summary>
        public const string LetterInUseStale = "choice.letter.in.use.stale";

        /// <summary>Letter list suffix: in use.</summary>
        public const string LetterInUseOther = "choice.letter.in.use.other";

        /// <summary>Proxy: none.</summary>
        public const string ProxyNone = "choice.drive.proxy.none";

        /// <summary>Proxy: the application's proxy.</summary>
        public const string ProxyApplication = "choice.drive.proxy.application";

        /// <summary>Proxy: this drive's own proxy.</summary>
        public const string ProxyCustom = "choice.drive.proxy.custom";

        /// <summary>Address order: primary first.</summary>
        public const string FailoverPrimaryFirst = "choice.failover.primary.first";

        /// <summary>Address order: the address that worked last first.</summary>
        public const string FailoverLastWorkingFirst = "choice.failover.last.working.first";

        /// <summary>Address order: primary only.</summary>
        public const string FailoverPrimaryOnly = "choice.failover.primary.only";

        /// <summary>Delete: move to the storage's trash.</summary>
        public const string DeleteToTrash = "choice.delete.trash";

        /// <summary>Delete: delete permanently.</summary>
        public const string DeletePermanently = "choice.delete.permanent";

        /// <summary>Upload: before the program's close returns.</summary>
        public const string UploadSynchronous = "choice.upload.synchronous";

        /// <summary>Upload: in the background after the close.</summary>
        public const string UploadDeferred = "choice.upload.deferred";

        /// <summary>Icon: as set in the application settings.</summary>
        public const string IconFollowApplication = "choice.icon.follow.application";

        /// <summary>Icon: the storage's icon.</summary>
        public const string IconStorage = "choice.icon.storage";

        /// <summary>Icon: an icon file.</summary>
        public const string IconCustom = "choice.icon.custom";

        /// <summary>Icon: none.</summary>
        public const string IconNone = "choice.icon.none";

        /// <summary>Local-disk technique: standard.</summary>
        public const string LocalDiskStandard = "choice.local.disk.standard";

        /// <summary>Local-disk technique: plug-and-play disk.</summary>
        public const string LocalDiskPlugAndPlay = "choice.local.disk.plug.and.play";

        internal static IReadOnlyList<string> All { get; } =
        [
            ScopePrivate, ScopePublic, LetterAutomatic, LetterInUseLocal, LetterInUseNetwork, LetterInUseOwn,
            LetterInUseStale, LetterInUseOther, ProxyNone, ProxyApplication, ProxyCustom, FailoverPrimaryFirst,
            FailoverLastWorkingFirst, FailoverPrimaryOnly, DeleteToTrash, DeletePermanently, UploadSynchronous,
            UploadDeferred, IconFollowApplication, IconStorage, IconCustom, IconNone, LocalDiskStandard,
            LocalDiskPlugAndPlay,
        ];
    }

    /// <summary>Names of the drive states (<see cref="DriveState"/>).</summary>
    public static class States
    {
        /// <summary>Not connected.</summary>
        public const string Disconnected = "drive.state.disconnected";

        /// <summary>Connecting.</summary>
        public const string Connecting = "drive.state.connecting";

        /// <summary>Waiting for sign-in.</summary>
        public const string WaitingForSignIn = "drive.state.waiting.for.sign.in";

        /// <summary>Connected.</summary>
        public const string Connected = "drive.state.connected";

        /// <summary>Saving pending uploads.</summary>
        public const string SavingPendingUploads = "drive.state.saving.pending.uploads";

        /// <summary>Disconnecting.</summary>
        public const string Disconnecting = "drive.state.disconnecting";

        /// <summary>Reconnecting.</summary>
        public const string Reconnecting = "drive.state.reconnecting";

        /// <summary>Sign-in required.</summary>
        public const string SignInRequired = "drive.state.sign.in.required";

        /// <summary>Error.</summary>
        public const string Error = "drive.state.error";

        internal static IReadOnlyList<string> All { get; } =
        [
            Disconnected, Connecting, WaitingForSignIn, Connected, SavingPendingUploads, Disconnecting, Reconnecting,
            SignInRequired, Error,
        ];
    }

    /// <summary>Names of the row activities (<see cref="DriveActivity"/>).</summary>
    public static class Activities
    {
        /// <summary>Idle (normally not shown).</summary>
        public const string Idle = "drive.activity.idle";

        /// <summary>Connecting.</summary>
        public const string Connecting = "drive.activity.connecting";

        /// <summary>Disconnecting.</summary>
        public const string Disconnecting = "drive.activity.disconnecting";

        /// <summary>Signing in.</summary>
        public const string Authorizing = "drive.activity.authorizing";

        /// <summary>Adding.</summary>
        public const string Adding = "drive.activity.adding";

        /// <summary>Saving changes.</summary>
        public const string Editing = "drive.activity.editing";

        /// <summary>Removing.</summary>
        public const string Deleting = "drive.activity.deleting";

        /// <summary>Saving pending uploads.</summary>
        public const string Saving = "drive.activity.saving";

        /// <summary>Reconnecting.</summary>
        public const string Reconnecting = "drive.activity.reconnecting";

        internal static IReadOnlyList<string> All { get; } =
        [
            Idle, Connecting, Disconnecting, Authorizing, Adding, Editing, Deleting, Saving, Reconnecting,
        ];
    }

    /// <summary>Texts of the connect stages (<see cref="DriveConnectStage"/>).</summary>
    public static class Stages
    {
        /// <summary>Preparing.</summary>
        public const string Preparing = "drive.stage.preparing";

        /// <summary>Waiting for sign-in.</summary>
        public const string SigningIn = "drive.stage.signing.in";

        /// <summary>Authenticating.</summary>
        public const string Authenticating = "drive.stage.authenticating";

        /// <summary>Starting the file system.</summary>
        public const string StartingFileSystem = "drive.stage.starting.file.system";

        /// <summary>Mounting.</summary>
        public const string Mounting = "drive.stage.mounting";

        /// <summary>Announcing the drive.</summary>
        public const string AnnouncingDrive = "drive.stage.announcing.drive";

        /// <summary>Reading the capacity.</summary>
        public const string ReadingSpace = "drive.stage.reading.space";

        /// <summary>Done.</summary>
        public const string Completed = "drive.stage.completed";

        internal static IReadOnlyList<string> All { get; } =
        [
            Preparing, SigningIn, Authenticating, StartingFileSystem, Mounting, AnnouncingDrive, ReadingSpace, Completed,
        ];
    }

    /// <summary>Texts of what a drive waits for (<see cref="DriveWaitReason"/>).</summary>
    public static class WaitReasons
    {
        /// <summary>Next attempt at a given time. Argument: the remaining time.</summary>
        public const string RetryDelay = "drive.wait.retry.delay";

        /// <summary>Waiting for the network.</summary>
        public const string Network = "drive.wait.network";

        /// <summary>Waiting for the sign-in in the browser.</summary>
        public const string BrowserSignIn = "drive.wait.browser.sign.in";

        /// <summary>Waiting for an answer.</summary>
        public const string UserPrompt = "drive.wait.user.prompt";

        /// <summary>Connects after the application is unlocked.</summary>
        public const string AppUnlock = "drive.wait.app.unlock";

        /// <summary>Waiting for uploads to finish. Argument: the number of files.</summary>
        public const string PendingUploads = "drive.wait.pending.uploads";

        /// <summary>The storage asked to wait. Argument: the remaining time.</summary>
        public const string StorageBackoff = "drive.wait.storage.backoff";

        internal static IReadOnlyList<string> All { get; } =
        [
            RetryDelay, Network, BrowserSignIn, UserPrompt, AppUnlock, PendingUploads, StorageBackoff,
        ];
    }

    /// <summary>Captions of the drive commands (<see cref="DriveCommands"/>) on the row, in the tray sub-menu and in the form.</summary>
    public static class Commands
    {
        /// <summary>Connect.</summary>
        public const string Connect = "drive.command.connect";

        /// <summary>Disconnect.</summary>
        public const string Disconnect = "drive.command.disconnect";

        /// <summary>Cancel the running connect, sign-in or save.</summary>
        public const string Cancel = "drive.command.cancel";

        /// <summary>Retry now (the connect command while reconnecting).</summary>
        public const string RetryNow = "drive.command.retry.now";

        /// <summary>Edit.</summary>
        public const string Edit = "drive.command.edit";

        /// <summary>Open in the file manager.</summary>
        public const string Open = "drive.command.open";

        /// <summary>Remove.</summary>
        public const string Remove = "drive.command.remove";

        /// <summary>Sign in again.</summary>
        public const string SignIn = "drive.command.sign.in";

        /// <summary>Open the Windows properties of the mounted drive.</summary>
        public const string Properties = "drive.command.properties";

        internal static IReadOnlyList<string> All { get; } =
        [
            Connect, Disconnect, Cancel, RetryNow, Edit, Open, Remove, SignIn, Properties,
        ];
    }

    /// <summary>Texts of the drive row that are computed from the status.</summary>
    public static class Row
    {
        /// <summary>Capacity sentence when only free space is known. Argument: free size.</summary>
        public const string CapacityFree = "drive.row.capacity.free";

        /// <summary>Capacity sentence. Arguments: free size, total size.</summary>
        public const string CapacityFreeOfTotal = "drive.row.capacity.free.of.total";

        /// <summary>Capacity sentence while the first query has no definitive result.</summary>
        public const string CapacityPending = "drive.row.capacity.pending";

        /// <summary>Capacity sentence when only the total size is known. Argument: total size.</summary>
        public const string CapacityTotal = "drive.row.capacity.total";

        /// <summary>Capacity sentence when only the used size is known. Argument: used size.</summary>
        public const string CapacityUsed = "drive.row.capacity.used";

        /// <summary>Capacity sentence when nothing is known.</summary>
        public const string CapacityUnknown = "drive.row.capacity.unknown";

        /// <summary>Tool-tip of the account text for server drives. Arguments: account, host, port.</summary>
        public const string AccountAtHost = "drive.row.account.at.host";

        /// <summary>Text shown instead of the capacity for a drive whose storage type this version does not know.</summary>
        public const string StorageUnavailable = "drive.row.storage.unavailable";

        internal static IReadOnlyList<string> All { get; } =
        [
            CapacityFree, CapacityFreeOfTotal, CapacityPending, CapacityTotal, CapacityUsed, CapacityUnknown, AccountAtHost, StorageUnavailable,
        ];
    }

    /// <summary>Tool-tips of the row indicators (<see cref="DriveIndicatorKind"/>).</summary>
    public static class Indicators
    {
        /// <summary>"R": reading.</summary>
        public const string ReadActivity = "drive.indicator.read.activity";

        /// <summary>"W": writing.</summary>
        public const string WriteActivity = "drive.indicator.write.activity";

        /// <summary>Network drive.</summary>
        public const string NetworkDrive = "drive.indicator.network.drive";

        /// <summary>Local disk.</summary>
        public const string LocalDisk = "drive.indicator.local.disk";

        /// <summary>Public drive.</summary>
        public const string PublicScope = "drive.indicator.public";

        /// <summary>Mounted into a folder.</summary>
        public const string FolderMount = "drive.indicator.folder.mount";

        /// <summary>Secure connection.</summary>
        public const string SecureConnection = "drive.indicator.secure.connection";

        /// <summary>Connects automatically at program start.</summary>
        public const string AutoConnect = "drive.indicator.auto.connect";

        /// <summary>Connects when Windows starts.</summary>
        public const string ConnectAtBoot = "drive.indicator.connect.at.boot";

        /// <summary>Signs in on each connection.</summary>
        public const string SignInEachTime = "drive.indicator.sign.in.each.time";

        /// <summary>Read-only (by option).</summary>
        public const string ReadOnly = "drive.indicator.read.only";

        /// <summary>Read-only because the storage cannot be written to.</summary>
        public const string ReadOnlyByStorage = "drive.indicator.read.only.storage";

        /// <summary>File lock.</summary>
        public const string FileLock = "drive.indicator.file.lock";

        /// <summary>Uses a proxy.</summary>
        public const string Proxy = "drive.indicator.proxy";

        /// <summary>Download limit. Argument: MB/s.</summary>
        public const string DownloadLimit = "drive.indicator.download.limit";

        /// <summary>Upload limit. Argument: MB/s.</summary>
        public const string UploadLimit = "drive.indicator.upload.limit";

        /// <summary>Connected through an alternate address. Argument: the address.</summary>
        public const string AlternateAddress = "drive.indicator.alternate.address";

        /// <summary>Files waiting to be uploaded. Argument: the number.</summary>
        public const string PendingUploads = "drive.indicator.pending.uploads";

        /// <summary>Uploads failed. Argument: the number.</summary>
        public const string FailedUploads = "drive.indicator.failed.uploads";

        /// <summary>Options that cannot be used on this system. Argument: the number of options.</summary>
        public const string OptionUnavailable = "drive.indicator.option.unavailable";

        /// <summary>One line of the indicator's detail list. Arguments: option caption, reason, what is used instead.</summary>
        public const string OptionUnavailableDetail = "drive.indicator.option.unavailable.detail";

        internal static IReadOnlyList<string> All { get; } =
        [
            ReadActivity, WriteActivity, NetworkDrive, LocalDisk, PublicScope, FolderMount, SecureConnection,
            AutoConnect, ConnectAtBoot, SignInEachTime, ReadOnly, ReadOnlyByStorage, FileLock, Proxy, DownloadLimit,
            UploadLimit, AlternateAddress, PendingUploads, FailedUploads, OptionUnavailable, OptionUnavailableDetail,
        ];
    }

    /// <summary>Short texts that say what is used instead of an option that cannot be honoured (<see cref="UnhonouredOption.FallbackKey"/>).</summary>
    public static class Fallbacks
    {
        /// <summary>Mounted on a drive letter instead.</summary>
        public const string DriveLetter = "drive.fallback.drive.letter";

        /// <summary>Mounted as a network drive instead.</summary>
        public const string NetworkDrive = "drive.fallback.network.drive";

        /// <summary>Mounted as a private drive instead.</summary>
        public const string PrivateScope = "drive.fallback.private";

        /// <summary>Mounted with the standard local-disk technique instead.</summary>
        public const string StandardLocalDisk = "drive.fallback.standard.local.disk";

        /// <summary>Connected at program start instead.</summary>
        public const string ConnectAtStart = "drive.fallback.connect.at.start";

        /// <summary>Connected directly, without a proxy.</summary>
        public const string DirectConnection = "drive.fallback.direct.connection";

        /// <summary>Uploaded before the program's close returns instead.</summary>
        public const string SynchronousUpload = "drive.fallback.synchronous.upload";

        internal static IReadOnlyList<string> All { get; } =
        [
            DriveLetter, NetworkDrive, PrivateScope, StandardLocalDisk, ConnectAtStart, DirectConnection,
            SynchronousUpload,
        ];
    }

    /// <summary>Messages of <see cref="DriveDefinitionValidator"/>.</summary>
    public static class Validation
    {
        /// <summary>A required value is missing. Shared with the provider forms.</summary>
        public const string Required = ProviderStringKeys.Validation.Required;

        /// <summary>A number is outside its range. Arguments: minimum, maximum. Shared with the provider forms.</summary>
        public const string OutOfRange = ProviderStringKeys.Validation.OutOfRange;

        /// <summary>A text is too long. Argument: the limit. Shared with the provider forms.</summary>
        public const string TooLong = ProviderStringKeys.Validation.TooLong;

        /// <summary>The value is not acceptable. Shared with the settings.</summary>
        public const string InvalidValue = SettingsStringKeys.Validation.InvalidValue;

        /// <summary>The path is not an absolute path on a local disk. Shared with the settings.</summary>
        public const string InvalidPath = SettingsStringKeys.Validation.InvalidPath;

        /// <summary>The list has too many entries. Argument: the limit. Shared with the settings.</summary>
        public const string TooMany = SettingsStringKeys.Validation.TooMany;

        /// <summary>A secret was found where only non-secret values may be stored. Shared with the settings.</summary>
        public const string SecretNotAllowed = SettingsStringKeys.Validation.SecretNotAllowed;

        /// <summary>The data was written by a newer version. Arguments: version found, version supported. Shared with the settings.</summary>
        public const string SchemaTooNew = SettingsStringKeys.Validation.SchemaTooNew;

        /// <summary>The drive name contains a character that is not allowed. Argument: the forbidden characters.</summary>
        public const string NameInvalidCharacters = "validation.drive.name.invalid.characters";

        /// <summary>Another drive already has this name. Argument: the name.</summary>
        public const string NameDuplicate = "validation.drive.name.duplicate";

        /// <summary>The drive letter is not a letter from A to Z.</summary>
        public const string LetterInvalid = "validation.drive.letter.invalid";

        /// <summary>Warning: another drive names the same letter; the two cannot be connected at the same time. Argument: the other drive's name.</summary>
        public const string LetterShared = "validation.drive.letter.shared";

        /// <summary>The mount folder is not an absolute path below a drive root on a local disk.</summary>
        public const string FolderInvalid = "validation.drive.folder.invalid";

        /// <summary>Another drive is mounted into the same folder. Argument: the other drive's name.</summary>
        public const string FolderDuplicate = "validation.drive.folder.duplicate";

        /// <summary>The network name contains characters that are not allowed, or is too long.</summary>
        public const string UncNameInvalid = "validation.drive.unc.invalid";

        /// <summary>Warning: a public drive is meant to be a local disk; shown next to the private / public choice of a network drive.</summary>
        public const string PublicRequiresLocalDisk = "validation.drive.public.requires.local.disk";

        /// <summary>Sharing on the network needs a public drive shown as a local disk.</summary>
        public const string LanShareRequiresPublicLocalDisk = "validation.drive.lan.share.requires.public.local.disk";

        /// <summary>The share name or the connection limit is not acceptable.</summary>
        public const string LanShareInvalid = "validation.drive.lan.share.invalid";

        /// <summary>Warning: "connect at boot" only works for a public drive.</summary>
        public const string BootRequiresPublic = "validation.drive.boot.requires.public";

        /// <summary>Warning: a drive that signs in on each connection cannot be connected at boot.</summary>
        public const string BootNeedsStoredCredentials = "validation.drive.boot.needs.stored.credentials";

        /// <summary>This version of the application does not know the storage type. Argument: the storage key.</summary>
        public const string StorageUnknown = "validation.drive.storage.unknown";

        /// <summary>The storage type has no such part. Argument: the sub-kind key.</summary>
        public const string SubKindUnknown = "validation.drive.subkind.unknown";

        /// <summary>An entry of the program list names no program or grants nothing.</summary>
        public const string ProcessEntryInvalid = "validation.drive.process.entry.invalid";

        /// <summary>An entry of the program list is valid for one running program only and cannot be stored. Argument: the program.</summary>
        public const string ProcessEntryTransient = "validation.drive.process.entry.transient";

        /// <summary>The owner is not a Windows security identifier.</summary>
        public const string OwnerInvalid = "validation.drive.owner.invalid";

        /// <summary>The server address is not on the administrator's allow-list for this storage type. Argument: the address.</summary>
        public const string AddressNotAllowed = "validation.drive.address.not.allowed";

        internal static IReadOnlyList<string> All { get; } =
        [
            NameInvalidCharacters, NameDuplicate, LetterInvalid, LetterShared, FolderInvalid, FolderDuplicate,
            UncNameInvalid, PublicRequiresLocalDisk, LanShareRequiresPublicLocalDisk, LanShareInvalid, BootRequiresPublic,
            BootNeedsStoredCredentials, StorageUnknown, SubKindUnknown, ProcessEntryInvalid, ProcessEntryTransient,
            OwnerInvalid, AddressNotAllowed,
        ];
    }
}
