using Drivio.Core.Providers;
using Drivio.Core.Settings;

namespace Drivio.Core.Engine;

/// <summary>
/// Every string key the engine surface introduces: engine states and start stages, shutdown, the saving
/// screen, interactions, notices, item menus, the language file, and the failures of the channel between
/// the user interface and the engine.
/// </summary>
/// <remarks>
/// Keys follow the convention of <see cref="ProviderStringKeys"/>: dot-separated lower-case words of letters
/// and digits. Contracts carry keys only; the user interface owns the texts. <see cref="All"/> is the
/// complete list of the keys introduced here; the keys of the command line and of the second-launch
/// exchange are in <c>HostingStringKeys</c> (<c>Drivio.Core.Hosting</c>), and the union of all lists is
/// <c>StringKeyCatalog</c> (<c>Drivio.Core.Localization</c>).
/// </remarks>
public static class EngineStringKeys
{
    /// <summary>Letter list suffix: the letter is stored as the fixed letter of another drive of this product.</summary>
    public const string LetterReserved = "choice.letter.reserved";

    /// <summary>Text of a notice whose kind this version does not know.</summary>
    public const string UnknownNotice = "notice.unknown";

    /// <summary>Every key introduced by the engine surface, distinct, in ordinal order.</summary>
    public static IReadOnlyList<string> All { get; } = BuildAll();

    /// <summary>The name key of an engine state.</summary>
    /// <param name="state">The state.</param>
    /// <returns>A key of <see cref="Lifetime"/>.</returns>
    public static string StateName(EngineReadyState state) => state switch
    {
        EngineReadyState.Starting => Lifetime.StateStarting,
        EngineReadyState.Ready => Lifetime.StateReady,
        EngineReadyState.Blocked => Lifetime.StateBlocked,
        EngineReadyState.ShuttingDown => Lifetime.StateShuttingDown,
        _ => Lifetime.StateStopped,
    };

    /// <summary>The key of the text shown while a start stage runs.</summary>
    /// <param name="stage">The stage.</param>
    /// <returns>A key of <see cref="Lifetime"/>.</returns>
    public static string StartStageName(EngineStartStage stage) => stage switch
    {
        EngineStartStage.CheckingDriver => Lifetime.StageCheckingDriver,
        EngineStartStage.LoadingConfiguration => Lifetime.StageLoadingConfiguration,
        EngineStartStage.PreparingCache => Lifetime.StagePreparingCache,
        EngineStartStage.OpeningSecretStore => Lifetime.StageOpeningSecretStore,
        EngineStartStage.CleaningStaleMounts => Lifetime.StageCleaningStaleMounts,
        EngineStartStage.ConnectingDrives => Lifetime.StageConnectingDrives,
        _ => Lifetime.StageCompleted,
    };

    /// <summary>The key of the text shown while a shutdown stage runs.</summary>
    /// <param name="stage">The stage.</param>
    /// <returns>A key of <see cref="Lifetime"/>.</returns>
    public static string ShutdownStageName(ShutdownStage stage) => stage switch
    {
        ShutdownStage.SavingPendingUploads => Lifetime.ShutdownSaving,
        ShutdownStage.DisconnectingDrives => Lifetime.ShutdownDisconnecting,
        ShutdownStage.FlushingStores => Lifetime.ShutdownFlushing,
        ShutdownStage.Stopping => Lifetime.ShutdownStopping,
        _ => Lifetime.ShutdownCompleted,
    };

    /// <summary>The key of the sentence that tells why pending uploads are being saved.</summary>
    /// <param name="reason">The reason.</param>
    /// <returns>A key of <see cref="Saving"/>; <see langword="null"/> for <see cref="SaveReason.None"/>.</returns>
    public static string? SaveReasonMessage(SaveReason reason) => reason switch
    {
        SaveReason.Disconnect => Saving.ReasonDisconnect,
        SaveReason.Exit => Saving.ReasonExit,
        SaveReason.Lock => Saving.ReasonLock,
        SaveReason.SessionEnding => Saving.ReasonSessionEnding,
        SaveReason.Reconfiguration => Saving.ReasonReconfiguration,
        _ => null,
    };

    /// <summary>The message key of a language-file state that is not a success.</summary>
    /// <param name="state">The state.</param>
    /// <returns>A key of <see cref="LanguageFiles"/>; <see langword="null"/> for <see cref="LanguageFileState.Loaded"/> and <see cref="LanguageFileState.None"/>.</returns>
    public static string? LanguageFile(LanguageFileState state) => state switch
    {
        LanguageFileState.NotFound => LanguageFiles.NotFound,
        LanguageFileState.Unreadable => LanguageFiles.Unreadable,
        LanguageFileState.InvalidFormat => LanguageFiles.InvalidFormat,
        _ => null,
    };

    /// <summary>The key of the title of what a client shows for an interaction.</summary>
    /// <param name="kind">The kind of interaction.</param>
    /// <returns>A key of <see cref="Interactions"/>.</returns>
    public static string InteractionTitle(InteractionKind kind) => kind switch
    {
        InteractionKind.BrowserSignIn => Interactions.TitleBrowserSignIn,
        InteractionKind.EmbeddedSignIn => Interactions.TitleEmbeddedSignIn,
        InteractionKind.HostKey => Interactions.TitleHostKey,
        InteractionKind.Certificate => Interactions.TitleCertificate,
        InteractionKind.ProcessAccess => Interactions.TitleProcessAccess,
        _ => Interactions.TitlePrompt,
    };

    /// <summary>The caption key of a built-in menu verb.</summary>
    /// <param name="verb">The verb.</param>
    /// <returns>A key of <see cref="Items"/>; <see langword="null"/> for <see cref="ItemMenuVerb.None"/> and for the verbs whose caption comes from the storage service.</returns>
    public static string? MenuVerbTitle(ItemMenuVerb verb) => verb switch
    {
        ItemMenuVerb.QuickCopy => Items.QuickCopy,
        ItemMenuVerb.QuickMove => Items.QuickMove,
        ItemMenuVerb.QuickDelete => Items.QuickDelete,
        ItemMenuVerb.QuickDownload => Items.QuickDownload,
        ItemMenuVerb.RefreshFolder => Items.RefreshFolder,
        ItemMenuVerb.ViewTrash => Items.ViewTrash,
        ItemMenuVerb.EmptyTrash => Items.EmptyTrash,
        ItemMenuVerb.ShowRevisions => Items.ShowRevisions,
        ItemMenuVerb.CopyLink => Items.CopyLink,
        ItemMenuVerb.OpenLink => Items.OpenLink,
        ItemMenuVerb.CreateShareLink => Items.CreateShareLink,
        ItemMenuVerb.Lock => Items.Lock,
        ItemMenuVerb.Unlock => Items.Unlock,
        ItemMenuVerb.CheckOut => Items.CheckOut,
        ItemMenuVerb.CheckIn => Items.CheckIn,
        ItemMenuVerb.UndoCheckOut => Items.UndoCheckOut,
        ItemMenuVerb.DisconnectDrive => Items.DisconnectDrive,
        ItemMenuVerb.ConnectDrive => Items.ConnectDrive,
        _ => null,
    };

    private static IReadOnlyList<string> BuildAll()
    {
        var keys = new SortedSet<string>(StringComparer.Ordinal) { LetterReserved, UnknownNotice };
        foreach (string key in Lifetime.All.Concat(Saving.All).Concat(LanguageFiles.All).Concat(Channel.All)
                     .Concat(Interactions.All).Concat(Items.All).Concat(SignInPage.All))
        {
            keys.Add(key);
        }

        foreach (EngineNoticeKind kind in Enum.GetValues<EngineNoticeKind>())
        {
            string key = EngineNotice.GetMessageKey(kind);
            keys.Add(key);
            keys.Add(key + ".title");
        }

        return Array.AsReadOnly(keys.ToArray());
    }

    /// <summary>Engine state, start and shutdown.</summary>
    public static class Lifetime
    {
        /// <summary>State: the engine is starting.</summary>
        public const string StateStarting = "engine.state.starting";

        /// <summary>State: ready.</summary>
        public const string StateReady = "engine.state.ready";

        /// <summary>State: started, but nothing can be mounted.</summary>
        public const string StateBlocked = "engine.state.blocked";

        /// <summary>State: shutting down.</summary>
        public const string StateShuttingDown = "engine.state.shutting.down";

        /// <summary>State: not running.</summary>
        public const string StateStopped = "engine.state.stopped";

        /// <summary>Start stage: checking the file-system driver.</summary>
        public const string StageCheckingDriver = "engine.stage.checking.driver";

        /// <summary>Start stage: reading the configuration.</summary>
        public const string StageLoadingConfiguration = "engine.stage.loading.configuration";

        /// <summary>Start stage: preparing the cache.</summary>
        public const string StagePreparingCache = "engine.stage.preparing.cache";

        /// <summary>Start stage: opening the secret store.</summary>
        public const string StageOpeningSecretStore = "engine.stage.opening.secret.store";

        /// <summary>Start stage: cleaning up after an earlier run.</summary>
        public const string StageCleaningStaleMounts = "engine.stage.cleaning.stale.mounts";

        /// <summary>Start stage: connecting drives.</summary>
        public const string StageConnectingDrives = "engine.stage.connecting.drives";

        /// <summary>Start stage: done.</summary>
        public const string StageCompleted = "engine.stage.completed";

        /// <summary>Overlay: the background engine is being started again.</summary>
        public const string Restarting = "engine.restarting";

        /// <summary>Overlay: the background engine could not be started; with a retry button.</summary>
        public const string Unavailable = "engine.unavailable";

        /// <summary>Overlay: waiting for a network connection.</summary>
        public const string WaitingForNetwork = "engine.waiting.for.network";

        /// <summary>Shutdown stage: saving pending uploads.</summary>
        public const string ShutdownSaving = "engine.shutdown.saving";

        /// <summary>Shutdown stage: disconnecting drives.</summary>
        public const string ShutdownDisconnecting = "engine.shutdown.disconnecting";

        /// <summary>Shutdown stage: writing configuration.</summary>
        public const string ShutdownFlushing = "engine.shutdown.flushing";

        /// <summary>Shutdown stage: stopping.</summary>
        public const string ShutdownStopping = "engine.shutdown.stopping";

        /// <summary>Shutdown stage: done.</summary>
        public const string ShutdownCompleted = "engine.shutdown.completed";

        /// <summary>The reason Windows shows while the engine holds the end of the session to finish uploads.</summary>
        public const string ShutdownBlockReason = "engine.shutdown.block.reason";

        internal static IReadOnlyList<string> All { get; } =
        [
            StateStarting, StateReady, StateBlocked, StateShuttingDown, StateStopped,
            StageCheckingDriver, StageLoadingConfiguration, StagePreparingCache, StageOpeningSecretStore,
            StageCleaningStaleMounts, StageConnectingDrives, StageCompleted,
            Restarting, Unavailable, WaitingForNetwork,
            ShutdownSaving, ShutdownDisconnecting, ShutdownFlushing, ShutdownStopping, ShutdownCompleted,
            ShutdownBlockReason,
        ];
    }

    /// <summary>The saving screen and the exit confirmation.</summary>
    public static class Saving
    {
        /// <summary>Title of the saving screen.</summary>
        public const string Title = "saving.title";

        /// <summary>Line: files and bytes still to upload. Arguments: file count, size.</summary>
        public const string Remaining = "saving.remaining";

        /// <summary>Reason: a drive is being disconnected.</summary>
        public const string ReasonDisconnect = "saving.reason.disconnect";

        /// <summary>Reason: the application is exiting.</summary>
        public const string ReasonExit = "saving.reason.exit";

        /// <summary>Reason: the application lock disconnects the drives.</summary>
        public const string ReasonLock = "saving.reason.lock";

        /// <summary>Reason: Windows is ending the session.</summary>
        public const string ReasonSessionEnding = "saving.reason.session.ending";

        /// <summary>Reason: a change reconnects drives.</summary>
        public const string ReasonReconfiguration = "saving.reason.reconfiguration";

        /// <summary>Button: stop waiting; the rest is uploaded at the next connection.</summary>
        public const string LeaveForLater = "saving.action.leave.for.later";

        /// <summary>Button: call the disconnect or exit off.</summary>
        public const string Cancel = "saving.action.cancel";

        /// <summary>Exit confirmation: title.</summary>
        public const string ExitConfirmTitle = "saving.exit.confirm.title";

        /// <summary>Exit confirmation: drives are connected; exiting disconnects them. Argument: drive count.</summary>
        public const string ExitConfirmConnected = "saving.exit.confirm.connected";

        /// <summary>Exit confirmation: programs have files open. Arguments: file count, program count.</summary>
        public const string ExitConfirmOpenFiles = "saving.exit.confirm.open.files";

        /// <summary>Exit confirmation: changes are not uploaded yet. Argument: file count.</summary>
        public const string ExitConfirmPendingUploads = "saving.exit.confirm.pending.uploads";

        /// <summary>Exit confirmation button: wait for the uploads, then exit.</summary>
        public const string ExitAfterSaving = "saving.exit.action.after.saving";

        /// <summary>Exit confirmation button: exit now and upload the rest next time.</summary>
        public const string ExitNow = "saving.exit.action.now";

        /// <summary>Disconnect confirmation: the list of programs with open files follows. Argument: drive name.</summary>
        public const string DisconnectConfirmInUse = "saving.disconnect.confirm.in.use";

        internal static IReadOnlyList<string> All { get; } =
        [
            Title, Remaining, ReasonDisconnect, ReasonExit, ReasonLock, ReasonSessionEnding, ReasonReconfiguration,
            LeaveForLater, Cancel, ExitConfirmTitle, ExitConfirmConnected, ExitConfirmOpenFiles,
            ExitConfirmPendingUploads, ExitAfterSaving, ExitNow, DisconnectConfirmInUse,
        ];
    }

    /// <summary>Messages about the user-supplied language file.</summary>
    public static class LanguageFiles
    {
        /// <summary>The language file does not exist.</summary>
        public const string NotFound = "settings.language.file.not.found";

        /// <summary>The language file cannot be read. An alias of <see cref="SettingsStringKeys.Language.FileUnreadable"/>; not repeated in <see cref="EngineStringKeys.All"/>.</summary>
        public const string Unreadable = SettingsStringKeys.Language.FileUnreadable;

        /// <summary>The file is not a language file.</summary>
        public const string InvalidFormat = "settings.language.file.invalid.format";

        internal static IReadOnlyList<string> All { get; } = [NotFound, InvalidFormat];
    }

    /// <summary>
    /// Messages for a request to the engine that produced no result at all: the failures of the channel
    /// between a client and the engine. The wire contract maps its error codes to these keys.
    /// </summary>
    public static class Channel
    {
        /// <summary>Error: the request failed for a reason without a description of its own.</summary>
        public const string Unknown = "error.ipc.unknown";

        /// <summary>Error: the engine received something it could not read.</summary>
        public const string MalformedEnvelope = "error.ipc.malformed.envelope";

        /// <summary>Error: the connection to the engine was not opened properly.</summary>
        public const string HandshakeRequired = "error.ipc.handshake.required";

        /// <summary>Error: the window and the engine are of different versions. Arguments: client version, engine version, oldest version served.</summary>
        public const string VersionMismatch = "error.ipc.version.mismatch";

        /// <summary>Error: the engine already serves its largest number of clients. Argument: the limit.</summary>
        public const string TooManyClients = "error.ipc.too.many.clients";

        /// <summary>Error: this caller may not use the engine.</summary>
        public const string AccessDenied = "error.ipc.access.denied";

        /// <summary>Error: the engine does not know the request. Argument: the name of the request.</summary>
        public const string UnknownMethod = "error.ipc.unknown.method";

        /// <summary>Error: the request was incomplete or contradictory.</summary>
        public const string InvalidPayload = "error.ipc.invalid.payload";

        /// <summary>Error: this engine cannot carry the request out.</summary>
        public const string NotSupported = "error.ipc.not.supported";

        /// <summary>Error: the request was cancelled.</summary>
        public const string Cancelled = "error.ipc.cancelled";

        /// <summary>Error: the engine did not answer in time.</summary>
        public const string Timeout = "error.ipc.timeout";

        /// <summary>Error: the engine is shutting down.</summary>
        public const string ShuttingDown = "error.ipc.shutting.down";

        /// <summary>Error: the application is locked.</summary>
        public const string AppLocked = "error.ipc.app.locked";

        /// <summary>Error: the engine reported a failure (shown only when the failure has no text of its own).</summary>
        public const string Engine = "error.ipc.engine";

        /// <summary>Error: a defect in the engine.</summary>
        public const string Internal = "error.ipc.internal";

        internal static IReadOnlyList<string> All { get; } =
        [
            Unknown, MalformedEnvelope, HandshakeRequired, VersionMismatch, TooManyClients, AccessDenied, UnknownMethod,
            InvalidPayload, NotSupported, Cancelled, Timeout, ShuttingDown, AppLocked, Engine, Internal,
        ];
    }

    /// <summary>What a client shows for interactions.</summary>
    public static class Interactions
    {
        /// <summary>Title: sign in with the browser.</summary>
        public const string TitleBrowserSignIn = "interaction.title.browser.sign.in";

        /// <summary>Title: sign in (embedded window).</summary>
        public const string TitleEmbeddedSignIn = "interaction.title.embedded.sign.in";

        /// <summary>Title: a question of the storage (code, passphrase, credentials).</summary>
        public const string TitlePrompt = "interaction.title.prompt";

        /// <summary>Title: unknown or changed host key.</summary>
        public const string TitleHostKey = "interaction.title.host.key";

        /// <summary>Title: certificate that could not be verified.</summary>
        public const string TitleCertificate = "interaction.title.certificate";

        /// <summary>Title: a program asks for access to a restricted drive.</summary>
        public const string TitleProcessAccess = "interaction.title.process.access";

        /// <summary>Waiting text: finish signing in to the service in the browser. Argument: service name.</summary>
        public const string WaitingForBrowser = "interaction.waiting.for.browser";

        /// <summary>Waiting text: time left. Argument: remaining time.</summary>
        public const string TimeRemaining = "interaction.time.remaining";

        /// <summary>Button: give the sign-in more time.</summary>
        public const string Extend = "interaction.action.extend";

        /// <summary>Button: open the sign-in page again.</summary>
        public const string OpenAgain = "interaction.action.open.again";

        /// <summary>Trust decision: connect this time only.</summary>
        public const string TrustOnce = "interaction.trust.once";

        /// <summary>Trust decision: connect and remember.</summary>
        public const string TrustAlways = "interaction.trust.always";

        /// <summary>Trust decision: do not connect.</summary>
        public const string TrustReject = "interaction.trust.reject";

        /// <summary>Failure: the browser could not be started.</summary>
        public const string BrowserNotStarted = "interaction.error.browser.not.started";

        /// <summary>Failure: a requested private sign-in window cannot be opened with the selected browser.</summary>
        public const string PrivateBrowserUnavailable = "interaction.error.browser.private.unavailable";

        /// <summary>Failure: this window cannot show what was asked for.</summary>
        public const string Unsupported = "interaction.error.unsupported";

        /// <summary>Failure: showing the question failed.</summary>
        public const string Failed = "interaction.error.failed";

        /// <summary>Notice: the question was withdrawn because the application was locked.</summary>
        public const string WithdrawnLocked = "interaction.withdrawn.locked";

        internal static IReadOnlyList<string> All { get; } =
        [
            TitleBrowserSignIn, TitleEmbeddedSignIn, TitlePrompt, TitleHostKey, TitleCertificate, TitleProcessAccess,
            WaitingForBrowser, TimeRemaining, Extend, OpenAgain, TrustOnce, TrustAlways, TrustReject,
            BrowserNotStarted, PrivateBrowserUnavailable, Unsupported, Failed, WithdrawnLocked,
        ];
    }

    /// <summary>Captions of item menus and item operations.</summary>
    public static class Items
    {
        /// <summary>Menu: quick copy.</summary>
        public const string QuickCopy = "items.verb.quick.copy";

        /// <summary>Menu: quick move.</summary>
        public const string QuickMove = "items.verb.quick.move";

        /// <summary>Menu: quick delete.</summary>
        public const string QuickDelete = "items.verb.quick.delete";

        /// <summary>Menu: quick copy to this computer.</summary>
        public const string QuickDownload = "items.verb.quick.download";

        /// <summary>Menu: refresh the folder.</summary>
        public const string RefreshFolder = "items.verb.refresh.folder";

        /// <summary>Menu: show the trash.</summary>
        public const string ViewTrash = "items.verb.view.trash";

        /// <summary>Menu: empty the trash.</summary>
        public const string EmptyTrash = "items.verb.empty.trash";

        /// <summary>Menu: version history.</summary>
        public const string ShowRevisions = "items.verb.show.revisions";

        /// <summary>Menu: copy link.</summary>
        public const string CopyLink = "items.verb.copy.link";

        /// <summary>Menu: open in the browser.</summary>
        public const string OpenLink = "items.verb.open.link";

        /// <summary>Menu: create a share link.</summary>
        public const string CreateShareLink = "items.verb.create.share.link";

        /// <summary>Menu: lock.</summary>
        public const string Lock = "items.verb.lock";

        /// <summary>Menu: unlock.</summary>
        public const string Unlock = "items.verb.unlock";

        /// <summary>Menu: check out.</summary>
        public const string CheckOut = "items.verb.check.out";

        /// <summary>Menu: check in.</summary>
        public const string CheckIn = "items.verb.check.in";

        /// <summary>Menu: undo check-out.</summary>
        public const string UndoCheckOut = "items.verb.undo.check.out";

        /// <summary>Menu: disconnect the drive.</summary>
        public const string DisconnectDrive = "items.verb.disconnect.drive";

        /// <summary>Menu: connect the drive again now (shown while the drive is mounted without a working connection).</summary>
        public const string ConnectDrive = "items.verb.connect.drive";

        /// <summary>Question of a plain drop: use the quick operation, the file manager's own, or cancel.</summary>
        public const string DropChoiceTitle = "items.drop.choice.title";

        /// <summary>Drop choice: the quick operation of this product.</summary>
        public const string DropChoiceQuick = "items.drop.choice.quick";

        /// <summary>Drop choice: the file manager's own operation.</summary>
        public const string DropChoiceSystem = "items.drop.choice.system";

        /// <summary>Error: the selection is too large for one request.</summary>
        public const string TooManyItems = "items.error.too.many.items";

        /// <summary>Version window: title. Argument: file name.</summary>
        public const string RevisionsTitle = "items.revisions.title";

        /// <summary>Version window: another action is still in progress.</summary>
        public const string RevisionsBusy = "items.revisions.busy";

        /// <summary>Version window: confirm making a version the current one.</summary>
        public const string RevisionsConfirmRestore = "items.revisions.confirm.restore";

        /// <summary>Trash window: title. Argument: drive name.</summary>
        public const string TrashTitle = "items.trash.title";

        internal static IReadOnlyList<string> All { get; } =
        [
            QuickCopy, QuickMove, QuickDelete, QuickDownload, RefreshFolder, ViewTrash, EmptyTrash, ShowRevisions,
            CopyLink, OpenLink, CreateShareLink, Lock, Unlock, CheckOut, CheckIn, UndoCheckOut, DisconnectDrive,
            ConnectDrive, DropChoiceTitle, DropChoiceQuick, DropChoiceSystem, TooManyItems,
            RevisionsTitle, RevisionsBusy, RevisionsConfirmRestore, TrashTitle,
        ];
    }

    /// <summary>
    /// The page the engine's loopback listener shows in the browser at the end of a browser sign-in. Served by
    /// the engine process, which looks the texts up itself.
    /// </summary>
    public static class SignInPage
    {
        /// <summary>The window title.</summary>
        public const string Title = "signin.page.title";

        /// <summary>The sign-in finished and the application continues.</summary>
        public const string Success = "signin.page.success";

        /// <summary>The sign-in did not finish (declined, refused or not valid); the application shows why.</summary>
        public const string Failure = "signin.page.failure";

        /// <summary>The window can be closed now.</summary>
        public const string Close = "signin.page.close";

        internal static IReadOnlyList<string> All { get; } = [Close, Failure, Success, Title];
    }
}
