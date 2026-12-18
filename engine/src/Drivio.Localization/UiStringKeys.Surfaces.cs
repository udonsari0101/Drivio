using Drivio.Core.FileSystem;

namespace Drivio.Localization;

// The key constants of the user interface's own texts, one nested class per surface. A constant's name
// is the key without its "ui.<surface>." prefix, in Pascal case. When a text is added: add the constant
// and list it in the class's All, add its row to UiStringKeys.Descriptions.cs, and add its text to every
// file under Resources. UiStringKeys.Verify and the tests name whatever was forgotten.
public static partial class UiStringKeys
{
    /// <summary>Buttons and words shared by all surfaces.</summary>
    public static class Common
    {
        /// <summary>Button: confirm.</summary>
        public const string Ok = "ui.common.ok";

        /// <summary>Button: cancel.</summary>
        public const string Cancel = "ui.common.cancel";

        /// <summary>Button: apply the changes and stay.</summary>
        public const string Apply = "ui.common.apply";

        /// <summary>Button: close a dialog or panel.</summary>
        public const string Close = "ui.common.close";

        /// <summary>Accessible name of the round back button of a flyout.</summary>
        public const string Back = "ui.common.back";

        /// <summary>Tool-tip of the round back button of a flyout.</summary>
        public const string BackTooltip = "ui.common.back.tooltip";

        /// <summary>Button: open the help page of the current surface.</summary>
        public const string Help = "ui.common.help";

        /// <summary>Button: yes.</summary>
        public const string Yes = "ui.common.yes";

        /// <summary>Button: no.</summary>
        public const string No = "ui.common.no";

        /// <summary>Button: try the failed action again.</summary>
        public const string Retry = "ui.common.retry";

        /// <summary>Button: go on.</summary>
        public const string Continue = "ui.common.continue";

        /// <summary>Button: open a file or folder dialog.</summary>
        public const string Browse = "ui.common.browse";

        /// <summary>Button: save.</summary>
        public const string Save = "ui.common.save";

        /// <summary>Button: delete.</summary>
        public const string Delete = "ui.common.delete";

        /// <summary>Button: load the shown data again.</summary>
        public const string Refresh = "ui.common.refresh";

        /// <summary>Button or expander: show more detail.</summary>
        public const string Details = "ui.common.details";

        /// <summary>Link: open the help page about the topic.</summary>
        public const string LearnMore = "ui.common.learn.more";

        /// <summary>Tool-tip of the button that reveals a password box.</summary>
        public const string ShowPasswordTooltip = "ui.common.show.password.tooltip";

        /// <summary>Tool-tip of the button that hides a revealed password.</summary>
        public const string HidePasswordTooltip = "ui.common.hide.password.tooltip";

        /// <summary>Tool-tip of the inline button that empties a text box.</summary>
        public const string ClearTextTooltip = "ui.common.clear.text.tooltip";

        /// <summary>Shown while data is being loaded.</summary>
        public const string Loading = "ui.common.loading";

        /// <summary>Stands in for a value that is not known; also used for a missing value of a notification text.</summary>
        public const string Unknown = "ui.common.unknown";

        /// <summary>List entry or value: nothing.</summary>
        public const string None = "ui.common.none";

        /// <summary>State of a switch: on.</summary>
        public const string On = "ui.common.on";

        /// <summary>State of a switch: off.</summary>
        public const string Off = "ui.common.off";

        /// <summary>Short text for something that cannot be used here.</summary>
        public const string NotAvailable = "ui.common.not.available";

        /// <summary>Check box of a confirmation.</summary>
        public const string DoNotAskAgain = "ui.common.do.not.ask.again";

        /// <summary>Separator placed between the entries of a list written in one line (a comma and a space).</summary>
        public const string ListSeparator = "ui.common.list.separator";

        /// <summary>Pattern: a name followed by a detail in brackets. Arguments: name, detail.</summary>
        public const string NameWithDetail = "ui.common.name.with.detail";

        /// <summary>Name of the "all files" filter of file dialogs.</summary>
        public const string FilterAllFiles = "ui.common.filter.all.files";

        /// <summary>The Delete key as a menu shows its shortcut ("Del"; German "Entf").</summary>
        public const string KeyDelete = "ui.common.key.delete";

        /// <summary>The shortcut Alt with Enter as a menu shows it ("Alt+Enter"; German "Alt+Eingabe").</summary>
        public const string KeyAltEnter = "ui.common.key.alt.enter";

        internal static IReadOnlyList<string> All { get; } =
        [
            Ok, Cancel, Apply, Close, Back, BackTooltip, Help, Yes, No, Retry, Continue, Browse, Save, Delete,
            Refresh, Details, LearnMore, ShowPasswordTooltip, HidePasswordTooltip, ClearTextTooltip, Loading,
            Unknown, None, On, Off, NotAvailable, DoNotAskAgain, ListSeparator, NameWithDetail, FilterAllFiles,
            KeyDelete, KeyAltEnter,
        ];
    }

    /// <summary>The title bar of the main window.</summary>
    public static class TitleBar
    {
        /// <summary>Command: open the add-drive form.</summary>
        public const string Add = "ui.titlebar.add";

        /// <summary>Tool-tip of the Add command.</summary>
        public const string AddTooltip = "ui.titlebar.add.tooltip";

        /// <summary>Command: lock the application now. Shown only while the application lock is on.</summary>
        public const string Lock = "ui.titlebar.lock";

        /// <summary>Tool-tip of the Lock command.</summary>
        public const string LockTooltip = "ui.titlebar.lock.tooltip";

        /// <summary>Command: open the settings.</summary>
        public const string Settings = "ui.titlebar.settings";

        /// <summary>Tool-tip of the Settings command.</summary>
        public const string SettingsTooltip = "ui.titlebar.settings.tooltip";

        /// <summary>Tool-tip of the only caption button: it hides the window, the application keeps running.</summary>
        public const string CloseTooltip = "ui.titlebar.close.tooltip";

        internal static IReadOnlyList<string> All { get; } =
        [
            Add, AddTooltip, Lock, LockTooltip, Settings, SettingsTooltip, CloseTooltip,
        ];
    }

    /// <summary>The tab strip and the status bar of the main window: its destinations, the lock command and the engine status.</summary>
    public static class Navigation
    {
        /// <summary>Accessible name of the tab strip of the main window.</summary>
        public const string Label = "ui.nav.label";

        /// <summary>Tab of the main window: the drive list with its details panel.</summary>
        public const string Drives = "ui.nav.drives";

        /// <summary>Tool-tip of the Drives tab, with its keyboard shortcut.</summary>
        public const string DrivesTooltip = "ui.nav.drives.tooltip";

        /// <summary>Tab of the main window: transfers, pending uploads, notices and programs.</summary>
        public const string Activity = "ui.nav.activity";

        /// <summary>Tool-tip of the Activity tab, with its keyboard shortcut.</summary>
        public const string ActivityTooltip = "ui.nav.activity.tooltip";

        /// <summary>Tab of the main window: the settings page.</summary>
        public const string Settings = "ui.nav.settings";

        /// <summary>Tool-tip of the Settings tab, with its keyboard shortcut.</summary>
        public const string SettingsTooltip = "ui.nav.settings.tooltip";

        /// <summary>Tab of the main window: the tools page (export and import, log folder, cache usage, lock, about, exit).</summary>
        public const string Tools = "ui.nav.tools";

        /// <summary>Tool-tip of the Tools tab, with its keyboard shortcut.</summary>
        public const string ToolsTooltip = "ui.nav.tools.tooltip";

        /// <summary>Former rail item of the tools page; the tab strip uses <see cref="Tools"/>.</summary>
        public const string More = "ui.nav.more";

        /// <summary>Button at the trailing end of the tab strip: lock the application now. Shown only while the application lock is on.</summary>
        public const string Lock = "ui.nav.lock";

        /// <summary>Engine state at the trailing side of the status bar, also the accessible name of its mark: the engine is running.</summary>
        public const string EngineReady = "ui.nav.engine.ready";

        /// <summary>Engine state in the status bar, also the accessible name of its mark: the engine is starting or the window is attaching to it.</summary>
        public const string EngineBusy = "ui.nav.engine.busy";

        /// <summary>Engine state in the status bar, also the accessible name of its mark: the engine cannot be reached.</summary>
        public const string EngineUnavailable = "ui.nav.engine.unavailable";

        /// <summary>Status bar of the main window: how many drives there are and how many are connected.</summary>
        public const string StatusDrives = "ui.nav.status.drives";

        /// <summary>Status bar link: how many uploads wait; opens Activity at the pending uploads.</summary>
        public const string StatusUploads = "ui.nav.status.uploads";

        internal static IReadOnlyList<string> All { get; } =
        [
            Label, Drives, DrivesTooltip, Activity, ActivityTooltip, Settings, SettingsTooltip, Tools, ToolsTooltip,
            More, Lock,
            EngineReady, EngineBusy, EngineUnavailable, StatusDrives, StatusUploads,
        ];
    }

    /// <summary>Content states of the main window: empty list, waiting for the engine, hints.</summary>
    public static class Shell
    {
        /// <summary>Empty-state hint: headline.</summary>
        public const string EmptyTitle = "ui.shell.empty.title";

        /// <summary>Empty-state hint: text next to the arrow that points at the Add command.</summary>
        public const string EmptyText = "ui.shell.empty.text";

        /// <summary>Busy state while the window attaches to the engine.</summary>
        public const string EngineConnecting = "ui.shell.engine.connecting";

        /// <summary>Button of the version-mismatch and engine-unavailable states: stop the engine and start it again.</summary>
        public const string EngineRestart = "ui.shell.engine.restart";

        /// <summary>Confirmation before the engine is restarted while drives are connected. Argument: number of connected drives.</summary>
        public const string EngineRestartConfirm = "ui.shell.engine.restart.confirm";

        /// <summary>First-run hint shown once when the window is hidden for the first time.</summary>
        public const string HintTray = "ui.shell.hint.tray";

        internal static IReadOnlyList<string> All { get; } =
        [
            EmptyTitle, EmptyText, EngineConnecting, EngineRestart, EngineRestartConfirm, HintTray,
        ];
    }

    /// <summary>Start-up blocker shown instead of the drive list when the file-system driver cannot be used.</summary>
    public static class Driver
    {
        /// <summary>Headline: the driver is not installed.</summary>
        public const string MissingTitle = "ui.driver.missing.title";

        /// <summary>Text: the driver is not installed.</summary>
        public const string MissingText = "ui.driver.missing.text";

        /// <summary>Headline: the installed driver is too old.</summary>
        public const string OutdatedTitle = "ui.driver.outdated.title";

        /// <summary>Text: the installed driver is too old. Arguments: installed version, oldest supported version.</summary>
        public const string OutdatedText = "ui.driver.outdated.text";

        /// <summary>Headline: Windows must restart before the driver works.</summary>
        public const string RebootTitle = "ui.driver.reboot.title";

        /// <summary>Text: Windows must restart before the driver works.</summary>
        public const string RebootText = "ui.driver.reboot.text";

        /// <summary>Headline: the driver is installed but cannot be loaded.</summary>
        public const string UnusableTitle = "ui.driver.unusable.title";

        /// <summary>Text: the driver is installed but cannot be loaded.</summary>
        public const string UnusableText = "ui.driver.unusable.text";

        /// <summary>Button: open the download page or the installer of the driver.</summary>
        public const string ActionDownload = "ui.driver.action.download";

        /// <summary>Button: look for the driver again.</summary>
        public const string ActionCheckAgain = "ui.driver.action.check.again";

        internal static IReadOnlyList<string> All { get; } =
        [
            MissingTitle, MissingText, OutdatedTitle, OutdatedText, RebootTitle, RebootText, UnusableTitle,
            UnusableText, ActionDownload, ActionCheckAgain,
        ];
    }

    /// <summary>The drive list of the main window: rows, row buttons, sort button, and the dialogs opened from a row.</summary>
    public static class Drives
    {
        /// <summary>Tool-tip of the small button above the list that opens the sort menu.</summary>
        public const string SortTooltip = "ui.drives.sort.tooltip";

        /// <summary>Opens the mounted drive's additional file and folder actions.</summary>
        public const string MoreActions = "ui.drives.more.actions";

        /// <summary>Tool-tip of the dimmed "open" button of a row that is not connected.</summary>
        public const string RowOpenDisabledTooltip = "ui.drives.row.open.disabled.tooltip";

        /// <summary>Tool-tip of the dimmed "remove" button of a connected row.</summary>
        public const string RowRemoveDisabledTooltip = "ui.drives.row.remove.disabled.tooltip";

        /// <summary>Tool-tip of a row flagged as invalid.</summary>
        public const string RowInvalid = "ui.drives.row.invalid";

        /// <summary>Tool-tip of the state text of a row in the error state. Argument: error text.</summary>
        public const string RowErrorTooltip = "ui.drives.row.error.tooltip";

        /// <summary>Tool-tip of the mount chip of a connected row. Argument: drive letter or folder path.</summary>
        public const string RowMountPointTooltip = "ui.drives.row.mount.point.tooltip";

        /// <summary>Text of the mount chip of a drive that takes a free letter at each connection, while it is not connected.</summary>
        public const string RowLetterAutomatic = "ui.drives.row.letter.automatic";

        /// <summary>Tool-tip of the capacity sentence and bar. Arguments: used size, total size, percentage used, free size.</summary>
        public const string CapacityTooltip = "ui.drives.capacity.tooltip";

        /// <summary>Title of the confirmation before a drive is removed.</summary>
        public const string RemoveConfirmTitle = "ui.drives.remove.confirm.title";

        /// <summary>Text of the confirmation before a drive is removed. Argument: drive name.</summary>
        public const string RemoveConfirmText = "ui.drives.remove.confirm.text";

        /// <summary>Extra warning of the remove confirmation when uploads are pending. Argument: number of files.</summary>
        public const string RemoveConfirmPending = "ui.drives.remove.confirm.pending";

        /// <summary>Title of the confirmation shown when a drive is in use.</summary>
        public const string DisconnectConfirmTitle = "ui.drives.disconnect.confirm.title";

        /// <summary>Column of the list of programs with open files.</summary>
        public const string DisconnectConfirmColumnProgram = "ui.drives.disconnect.confirm.column.program";

        /// <summary>Column of the list of programs with open files: how many files.</summary>
        public const string DisconnectConfirmColumnFiles = "ui.drives.disconnect.confirm.column.files";

        /// <summary>Line of the disconnect confirmation when uploads are pending. Argument: number of files.</summary>
        public const string DisconnectConfirmPending = "ui.drives.disconnect.confirm.pending";

        /// <summary>Button: disconnect although files are open.</summary>
        public const string DisconnectConfirmAction = "ui.drives.disconnect.confirm.action";

        /// <summary>Title of the connection-error dialog (actions: retry, sign in, cancel). Argument: drive name.</summary>
        public const string ConnectErrorTitle = "ui.drives.connect.error.title";

        /// <summary>Primary button of the header of the Drives page: open the add-drive form.</summary>
        public const string Add = "ui.drives.add";

        /// <summary>Placeholder of the search box above the list; the search matches name, storage type, mount point, account and remote path.</summary>
        public const string SearchPlaceholder = "ui.drives.search.placeholder";

        /// <summary>Caption of the status filter above the list.</summary>
        public const string FilterLabel = "ui.drives.filter.label";

        /// <summary>Entry of the status filter: every drive.</summary>
        public const string FilterAll = "ui.drives.filter.all";

        /// <summary>Entry of the status filter: the connected drives.</summary>
        public const string FilterConnected = "ui.drives.filter.connected";

        /// <summary>Entry of the status filter: the drives that are not connected.</summary>
        public const string FilterDisconnected = "ui.drives.filter.disconnected";

        /// <summary>Entry of the status filter: the drives that need attention (sign-in required, error, storage unavailable, invalid settings).</summary>
        public const string FilterAttention = "ui.drives.filter.attention";

        /// <summary>Text shown instead of the list when no drive matches the search or the filter.</summary>
        public const string NoMatch = "ui.drives.no.match";

        /// <summary>Button of the no-match state: empty the search box and set the filter back to all drives.</summary>
        public const string ClearFilter = "ui.drives.clear.filter";

        /// <summary>Text of the detail panel while no drive is selected.</summary>
        public const string DetailNone = "ui.drives.detail.none";

        /// <summary>Heading of the detail-panel section with the mount point, the remote location and the account.</summary>
        public const string DetailLocation = "ui.drives.detail.location";

        /// <summary>Label of the Location section: the drive letter or folder the drive is mounted at.</summary>
        public const string DetailMountPoint = "ui.drives.detail.mount.point";

        /// <summary>Label of the Location section: the remote address and path of the drive.</summary>
        public const string DetailRemote = "ui.drives.detail.remote";

        /// <summary>Label of the Location section: the account the drive signs in with.</summary>
        public const string DetailAccount = "ui.drives.detail.account";

        /// <summary>Heading of the detail-panel section with the capacity bar and sentence.</summary>
        public const string DetailUsage = "ui.drives.detail.usage";

        /// <summary>Heading of the detail-panel section with the option chips (read-only, auto-connect, proxy, limits, ...).</summary>
        public const string DetailOptions = "ui.drives.detail.options";

        /// <summary>Text of the Options section of a drive that has none of the options shown as chips.</summary>
        public const string DetailNoOptions = "ui.drives.detail.no.options";

        /// <summary>Button next to a value of the Location section: copy the value to the clipboard.</summary>
        public const string DetailCopy = "ui.drives.detail.copy";

        /// <summary>Short confirmation shown on the copy button after the value was copied.</summary>
        public const string DetailCopied = "ui.drives.detail.copied";

        /// <summary>Heading of the panel that replaces the detail panel while several drives are selected. Argument: number of selected drives.</summary>
        public const string SelectedCount = "ui.drives.selected.count";

        /// <summary>Action of the detail panel: open the window with the drive's files, version history and trash.</summary>
        public const string ItemBrowser = "ui.drives.item.browser";

        /// <summary>Text of the Used column of the drive table: the used size of the total size, for example "12.4 GB of 50 GB". Arguments: used size, total size.</summary>
        public const string UsedOfTotal = "ui.drives.used.of.total";

        internal static IReadOnlyList<string> All { get; } =
        [
            SortTooltip, MoreActions, RowOpenDisabledTooltip, RowRemoveDisabledTooltip, RowInvalid, RowErrorTooltip,
            RowMountPointTooltip, RowLetterAutomatic, CapacityTooltip, RemoveConfirmTitle, RemoveConfirmText,
            RemoveConfirmPending, DisconnectConfirmTitle, DisconnectConfirmColumnProgram,
            DisconnectConfirmColumnFiles, DisconnectConfirmPending, DisconnectConfirmAction, ConnectErrorTitle,
            Add, SearchPlaceholder, FilterLabel, FilterAll, FilterConnected, FilterDisconnected, FilterAttention,
            NoMatch, ClearFilter, DetailNone, DetailLocation, DetailMountPoint, DetailRemote, DetailAccount,
            DetailUsage, DetailOptions, DetailNoOptions, DetailCopy, DetailCopied, SelectedCount, ItemBrowser, UsedOfTotal,
        ];
    }

    /// <summary>The add / edit flyout of a drive.</summary>
    public static class DriveForm
    {
        /// <summary>Title of the flyout in add mode (in edit mode the title is the storage's name).</summary>
        public const string AddTitle = "ui.driveform.add.title";

        /// <summary>Title of the edit form in its breadcrumb ("Drives > Edit Team share"). Argument: the drive's name.</summary>
        public const string EditTitle = "ui.driveform.edit.title";

        /// <summary>Tool-tip of a storage tile that cannot be chosen. Argument: reason text.</summary>
        public const string GalleryUnavailableTooltip = "ui.driveform.gallery.unavailable.tooltip";

        /// <summary>Empty-state message shown instead of the gallery when the administrator policy hides every storage tab.</summary>
        public const string GalleryDisabledByPolicy = "ui.driveform.gallery.disabled.by.policy";

        /// <summary>Caption of the read-only line that shows the resulting address.</summary>
        public const string AddressPreview = "ui.driveform.address.preview";

        /// <summary>Tool-tip of the arrow button next to the address preview.</summary>
        public const string AddressOpenTooltip = "ui.driveform.address.open.tooltip";

        /// <summary>Tool-tip of the "+" button of the address line.</summary>
        public const string AlternateAddTooltip = "ui.driveform.alternate.add.tooltip";

        /// <summary>Tool-tip of the button that removes the alternate address line.</summary>
        public const string AlternateRemoveTooltip = "ui.driveform.alternate.remove.tooltip";

        /// <summary>Line under the network-name boxes that shows the resulting path. Argument: network path.</summary>
        public const string UncPreview = "ui.driveform.unc.preview";

        /// <summary>Button of browser sign-in storage: start the sign-in.</summary>
        public const string SigninAction = "ui.driveform.signin.action";

        /// <summary>Line shown after a successful sign-in. Argument: account name.</summary>
        public const string SigninAccount = "ui.driveform.signin.account";

        /// <summary>Button: sign in again with a different account.</summary>
        public const string SigninChange = "ui.driveform.signin.change";

        /// <summary>Button: register the required OAuth application and then begin browser sign-in.</summary>
        public const string RegisterAndSignin = "ui.driveform.application.register.signin";

        /// <summary>Tool-tip of the refresh button of a list that is loaded from the storage (buckets, containers, sites, projects).</summary>
        public const string RemoteRefreshTooltip = "ui.driveform.remote.refresh.tooltip";

        /// <summary>Shown in a list while it is loaded from the storage.</summary>
        public const string RemoteLoading = "ui.driveform.remote.loading";

        /// <summary>Count shown next to a list that was loaded from the storage. Argument: number of entries.</summary>
        public const string RemoteCount = "ui.driveform.remote.count";

        /// <summary>Shown in a list that the storage returned empty.</summary>
        public const string RemoteEmpty = "ui.driveform.remote.empty";

        /// <summary>Hint in a list that cannot be loaded before the sign-in fields are filled.</summary>
        public const string RemoteNeedsCredentials = "ui.driveform.remote.needs.credentials";

        /// <summary>Message under a list whose loading failed. Argument: error text.</summary>
        public const string RemoteFailed = "ui.driveform.remote.failed";

        /// <summary>Warning that the Microsoft shared-items list may be incomplete because its source API is retiring.</summary>
        public const string SharedItemsWarning = "ui.driveform.shared.items.warning";

        /// <summary>Button that starts a one-shot LAN search for a NAS address.</summary>
        public const string SynologyFind = "ui.driveform.synology.find";

        /// <summary>Button that copies the explicitly selected discovered address into the host field.</summary>
        public const string SynologyUse = "ui.driveform.synology.use";

        /// <summary>Explains that discovery has not verified the WebDAV service or its port.</summary>
        public const string SynologyDescription = "ui.driveform.synology.description";

        /// <summary>Shown during the one-shot LAN search.</summary>
        public const string SynologySearching = "ui.driveform.synology.searching";

        /// <summary>Shown when no manufacturer-verified device answered.</summary>
        public const string SynologyNone = "ui.driveform.synology.none";

        /// <summary>Shown after candidates were found or an address was copied.</summary>
        public const string SynologyHint = "ui.driveform.synology.hint";

        /// <summary>Shown if the network search could not start.</summary>
        public const string SynologyFailed = "ui.driveform.synology.failed";

        /// <summary>Warns that a Bonjour WebDAV advertisement has not verified the NAS manufacturer.</summary>
        public const string SynologyUnverified = "ui.driveform.synology.unverified";

        /// <summary>Button: open the folder picker of the storage.</summary>
        public const string FolderChoose = "ui.driveform.folder.choose";

        /// <summary>Title of the file dialog for the private key.</summary>
        public const string KeyfileDialogTitle = "ui.driveform.keyfile.dialog.title";

        /// <summary>Name of the file-type filter for private keys.</summary>
        public const string KeyfileFilter = "ui.driveform.keyfile.filter";

        /// <summary>Title of the file dialog for the drive icon.</summary>
        public const string IconDialogTitle = "ui.driveform.icon.dialog.title";

        /// <summary>Name of the file-type filter for icons.</summary>
        public const string IconFilter = "ui.driveform.icon.filter";

        /// <summary>Opens the built-in drive icon gallery.</summary>
        public const string IconChoose = "ui.driveform.icon.choose";

        /// <summary>The built-in Drivio drive icon, available separately from the storage gallery.</summary>
        public const string IconDrivioDefault = "ui.driveform.icon.drivio.default";

        /// <summary>The light icon variant tab.</summary>
        public const string IconLight = "ui.driveform.icon.light";

        /// <summary>The dark icon variant tab.</summary>
        public const string IconDark = "ui.driveform.icon.dark";

        /// <summary>Title of the folder dialog for the mount folder.</summary>
        public const string MountFolderDialogTitle = "ui.driveform.mount.folder.dialog.title";

        /// <summary>Placeholder of the empty total-capacity box.</summary>
        public const string CapacityPlaceholder = "ui.driveform.capacity.placeholder";

        /// <summary>Hint shown in edit mode while the drive is connected and all inputs are disabled.</summary>
        public const string ConnectedHint = "ui.driveform.connected.hint";

        /// <summary>Tool-tip of the disabled primary button while a required field is empty or invalid.</summary>
        public const string ValidationSummary = "ui.driveform.validation.summary";

        /// <summary>Tool-tip of the chevron of the collapsed advanced section.</summary>
        public const string AdvancedExpandTooltip = "ui.driveform.advanced.expand.tooltip";

        /// <summary>Tool-tip of the chevron of the expanded advanced section.</summary>
        public const string AdvancedCollapseTooltip = "ui.driveform.advanced.collapse.tooltip";

        /// <summary>Title of the confirmation shown when the form is closed with unsaved changes.</summary>
        public const string DiscardConfirmTitle = "ui.driveform.discard.confirm.title";

        /// <summary>Text of the unsaved-changes confirmation.</summary>
        public const string DiscardConfirmText = "ui.driveform.discard.confirm.text";

        /// <summary>Button of the unsaved-changes confirmation: close without saving.</summary>
        public const string DiscardConfirmAction = "ui.driveform.discard.confirm.action";

        /// <summary>Accessible name of the step indicator at the top of the form.</summary>
        public const string StepsLabel = "ui.driveform.steps.label";

        /// <summary>Step of the form: choose the storage (add mode only).</summary>
        public const string StepStorage = "ui.driveform.step.storage";

        /// <summary>Step of the form: how to reach the storage (address, account, secrets, remote folder).</summary>
        public const string StepConnection = "ui.driveform.step.connection";

        /// <summary>Step of the form: drive name, mount point and drive options.</summary>
        public const string StepMount = "ui.driveform.step.mount";

        /// <summary>Tool-tip and accessible text of the warning mark of a step that has a problem.</summary>
        public const string StepProblem = "ui.driveform.step.problem";

        /// <summary>Line under the form title on the Storage step: what the step asks for.</summary>
        public const string StepStorageHint = "ui.driveform.step.storage.hint";

        /// <summary>Line under the form title on the Connection step: what the step asks for.</summary>
        public const string StepConnectionHint = "ui.driveform.step.connection.hint";

        /// <summary>Line under the form title on the Mount step: what the step asks for.</summary>
        public const string StepMountHint = "ui.driveform.step.mount.hint";

        /// <summary>Step of the form: transfer, file, quick-operation and program options; may be skipped.</summary>
        public const string StepOptions = "ui.driveform.step.options";

        /// <summary>Line under the form title on the Options step: what the step offers and that it may be skipped.</summary>
        public const string StepOptionsHint = "ui.driveform.step.options.hint";

        /// <summary>Note after the name of a step that may be skipped, in the step list.</summary>
        public const string StepOptional = "ui.driveform.step.optional";

        /// <summary>Step counter at the leading side of the form footer.</summary>
        public const string StepCounter = "ui.driveform.step.counter";

        /// <summary>Button of the form footer: go to the next step.</summary>
        public const string Next = "ui.driveform.next";

        /// <summary>Link on the Mount step that leads to the optional Options step.</summary>
        public const string MoreOptions = "ui.driveform.more.options";

        /// <summary>Placeholder and accessible name of the search box of the storage gallery; the search covers every category.</summary>
        public const string GallerySearch = "ui.driveform.gallery.search";

        /// <summary>Text shown instead of the storage tiles when no storage type matches the search.</summary>
        public const string GalleryNoMatch = "ui.driveform.gallery.no.match";

        /// <summary>Button and file dialog for selecting a WireGuard configuration.</summary>
        public const string WireGuardFile = "ui.driveform.vpn.file";

        /// <summary>Use an external VPN application's local SOCKS5 gateway for this drive.</summary>
        public const string VpnGateway = "ui.driveform.vpn.gateway";

        /// <summary>Explains the required SOCKS5 listener for an external VPN gateway.</summary>
        public const string VpnGatewayHint = "ui.driveform.vpn.gateway.hint";

        /// <summary>Enable Cloudflare Access for a published private SFTP endpoint.</summary>
        public const string CloudflareAccess = "ui.driveform.vpn.cloudflare";

        /// <summary>Explains the published hostname and HTTPS requirements for Cloudflare Access.</summary>
        public const string CloudflareAccessHint = "ui.driveform.vpn.cloudflare.hint";

        /// <summary>Cloudflare Access requires exactly one published hostname.</summary>
        public const string CloudflareHostRequired = "ui.driveform.vpn.cloudflare.host.required";

        /// <summary>Enable Tailscale for a private drive.</summary>
        public const string Tailscale = "ui.driveform.vpn.tailscale";

        /// <summary>Explains browser sign-in for a managed Tailscale session.</summary>
        public const string TailscaleHint = "ui.driveform.vpn.tailscale.hint";

        /// <summary>Offer Tailscale after recognizing a MagicDNS hostname.</summary>
        public const string TailscaleSuggestion = "ui.driveform.vpn.tailscale.suggest";

        /// <summary>Authenticated tunnel routes require a private drive.</summary>
        public const string TunnelPrivateRequired = "ui.driveform.vpn.tunnel.private.required";

        /// <summary>The drive has a WireGuard profile ready to use.</summary>
        public const string WireGuardConfigured = "ui.driveform.vpn.configured";

        /// <summary>The drive needs a WireGuard configuration file.</summary>
        public const string WireGuardMissing = "ui.driveform.vpn.missing";

        /// <summary>The selected WireGuard file could not be imported.</summary>
        public const string WireGuardInvalid = "ui.driveform.vpn.invalid";

        /// <summary>The VPN route needs a persistently stored connection profile.</summary>
        public const string WireGuardRemember = "ui.driveform.vpn.remember";

        /// <summary>Group heading of the storage list: services the user signs in to with a browser.</summary>
        public const string GroupBrowser = "ui.driveform.group.browser";

        /// <summary>Group heading of the storage list: services that ask for an email address or account name and a password.</summary>
        public const string GroupAccount = "ui.driveform.group.account";

        /// <summary>Group heading of the storage list: storage reached by a server address (WebDAV, SFTP, FTP, NAS).</summary>
        public const string GroupServer = "ui.driveform.group.server";

        /// <summary>Group heading of the storage list: object storage that uses access keys.</summary>
        public const string GroupKeys = "ui.driveform.group.keys";

        /// <summary>Question heading on the Mount step: where the drive is mounted.</summary>
        public const string MountWhere = "ui.driveform.mount.where";

        /// <summary>Choice of the Where question: mount on a drive letter.</summary>
        public const string MountLetter = "ui.driveform.mount.letter";

        /// <summary>Choice of the Where question: mount into an empty folder.</summary>
        public const string MountFolder = "ui.driveform.mount.folder";

        /// <summary>Question heading on the Mount step: how Windows shows the drive.</summary>
        public const string MountAppearance = "ui.driveform.mount.appearance";

        /// <summary>Choice of the Show it as question: a network drive.</summary>
        public const string MountNetwork = "ui.driveform.mount.network";

        /// <summary>Choice of the Show it as question: a local disk.</summary>
        public const string MountLocal = "ui.driveform.mount.local";

        /// <summary>Question heading on the Mount step: which users of the computer can use the drive.</summary>
        public const string MountWho = "ui.driveform.mount.who";

        /// <summary>Choice of the Who can use it question: only the current user.</summary>
        public const string MountOnlyMe = "ui.driveform.mount.only.me";

        /// <summary>Choice of the Who can use it question: every user of this computer.</summary>
        public const string MountEveryone = "ui.driveform.mount.everyone";

        /// <summary>Check box under the Everyone choice, followed by the box with the network name.</summary>
        public const string MountLan = "ui.driveform.mount.lan";

        /// <summary>Action that adds the optional per-machine service for public drives.</summary>
        public const string PublicServiceEnable = "ui.driveform.public.service.enable";

        /// <summary>Confirmation before Windows Installer requests elevation for the optional service.</summary>
        public const string PublicServiceConfirm = "ui.driveform.public.service.confirm";

        /// <summary>Explanation when this installation has no safe registered MSI repair source.</summary>
        public const string PublicServiceSetupRequired = "ui.driveform.public.service.setup.required";

        /// <summary>Status while Windows Installer adds the service feature.</summary>
        public const string PublicServiceInstalling = "ui.driveform.public.service.installing";

        /// <summary>Status when the user cancels elevation or the MSI maintenance UI.</summary>
        public const string PublicServiceCancelled = "ui.driveform.public.service.cancelled";

        /// <summary>Status when the service feature could not be installed.</summary>
        public const string PublicServiceFailed = "ui.driveform.public.service.failed";

        /// <summary>Status when the live engine reports the service available.</summary>
        public const string PublicServiceReady = "ui.driveform.public.service.ready";

        /// <summary>Status when Windows Installer requests a restart.</summary>
        public const string PublicServiceRestart = "ui.driveform.public.service.restart";

        /// <summary>Status when installation finished but the live service did not answer yet.</summary>
        public const string PublicServiceNotReady = "ui.driveform.public.service.not.ready";

        /// <summary>Question heading on the Mount step: when the drive connects.</summary>
        public const string MountWhen = "ui.driveform.mount.when";

        /// <summary>Question heading on the Mount step: how the drive may be used (read-only, file lock, proxy).</summary>
        public const string MountAccess = "ui.driveform.mount.access";

        /// <summary>Group heading on the Options step: transfer limits, deferred upload, declared capacity.</summary>
        public const string OptionsTransfers = "ui.driveform.options.transfers";

        /// <summary>Group heading on the Options step: previews, properties, modified times, metadata, background refresh.</summary>
        public const string OptionsFiles = "ui.driveform.options.files";

        /// <summary>Group heading on the Options step: quick copy, move and delete inside the storage.</summary>
        public const string OptionsQuick = "ui.driveform.options.quick";

        /// <summary>Group heading on the Options step: program monitoring and program access rules.</summary>
        public const string OptionsPrograms = "ui.driveform.options.programs";

        /// <summary>Texts of the per-drive program access editor.</summary>
        public static class ProcessAccess
        {
            /// <summary>Button: add an allowed program rule.</summary>
            public const string AddAllowed = "ui.driveform.process.add.allowed";
            /// <summary>Button: add a denied program rule.</summary>
            public const string AddDenied = "ui.driveform.process.add.denied";
            /// <summary>Shortcut: allow File Explorer.</summary>
            public const string AllowExplorer = "ui.driveform.process.allow.explorer";
            /// <summary>Shortcut: allow robocopy.</summary>
            public const string AllowRobocopy = "ui.driveform.process.allow.robocopy";
            /// <summary>Shortcut: allow xcopy.</summary>
            public const string AllowXcopy = "ui.driveform.process.allow.xcopy";
            /// <summary>Heading: allowed program rules.</summary>
            public const string Allowed = "ui.driveform.process.allowed";
            /// <summary>Rule option: include child processes.</summary>
            public const string Children = "ui.driveform.process.children";
            /// <summary>Label: action when no rule matches.</summary>
            public const string Default = "ui.driveform.process.default";
            /// <summary>Choice: allow when no rule matches.</summary>
            public const string DefaultAllow = "ui.driveform.process.default.allow";
            /// <summary>Choice: ask when no rule matches.</summary>
            public const string DefaultAsk = "ui.driveform.process.default.ask";
            /// <summary>Choice: deny when no rule matches.</summary>
            public const string DefaultDeny = "ui.driveform.process.default.deny";
            /// <summary>Heading: denied program rules.</summary>
            public const string Denied = "ui.driveform.process.denied";
            /// <summary>Rule option: compare full process path.</summary>
            public const string FullPath = "ui.driveform.process.full.path";
            /// <summary>Option: deny unidentified programs.</summary>
            public const string NoIdentity = "ui.driveform.process.no.identity";
            /// <summary>Rule field: process name or full path.</summary>
            public const string Program = "ui.driveform.process.program";
            /// <summary>Rule applies to reads.</summary>
            public const string Read = "ui.driveform.process.read";
            /// <summary>Button: remove a program rule.</summary>
            public const string Remove = "ui.driveform.process.remove";
            /// <summary>Hint about rule precedence and reconnection.</summary>
            public const string Warning = "ui.driveform.process.warning";
            /// <summary>Rule applies to writes.</summary>
            public const string Write = "ui.driveform.process.write";

            internal static IReadOnlyList<string> All { get; } =
            [
                AddAllowed, AddDenied, AllowExplorer, AllowRobocopy, AllowXcopy, Allowed, Children, Default,
                DefaultAllow, DefaultAsk, DefaultDeny, Denied, FullPath, NoIdentity, Program, Read, Remove,
                Warning, Write,
            ];
        }

        internal static IReadOnlyList<string> All { get; } =
        [
            AddTitle, EditTitle, GalleryUnavailableTooltip, GalleryDisabledByPolicy, AddressPreview, AddressOpenTooltip,
            AlternateAddTooltip, AlternateRemoveTooltip, UncPreview, SigninAction, SigninAccount, SigninChange, RegisterAndSignin,
            RemoteRefreshTooltip, RemoteLoading, RemoteCount, RemoteEmpty, RemoteNeedsCredentials, RemoteFailed, SharedItemsWarning,
            SynologyFind, SynologyUse, SynologyDescription, SynologySearching, SynologyNone, SynologyHint,
            SynologyFailed, SynologyUnverified,
            FolderChoose, KeyfileDialogTitle, KeyfileFilter, IconDialogTitle, IconFilter, IconChoose, IconDrivioDefault, IconLight, IconDark, MountFolderDialogTitle,
            CapacityPlaceholder, ConnectedHint, ValidationSummary, AdvancedExpandTooltip, AdvancedCollapseTooltip,
            DiscardConfirmTitle, DiscardConfirmText, DiscardConfirmAction, StepsLabel, StepStorage, StepConnection,
            StepMount, StepProblem, StepStorageHint, StepConnectionHint, StepMountHint, StepCounter,
            StepOptions, StepOptionsHint, StepOptional, Next, MoreOptions, GallerySearch, GalleryNoMatch,
            WireGuardFile, WireGuardConfigured, WireGuardMissing, WireGuardInvalid, WireGuardRemember,
            VpnGateway, VpnGatewayHint, CloudflareAccess, CloudflareAccessHint, CloudflareHostRequired,
            Tailscale, TailscaleHint, TailscaleSuggestion, TunnelPrivateRequired,
            GroupBrowser, GroupAccount, GroupServer, GroupKeys, MountWhere, MountLetter, MountFolder,
            MountAppearance, MountNetwork, MountLocal, MountWho, MountOnlyMe, MountEveryone, MountLan,
            PublicServiceEnable, PublicServiceConfirm, PublicServiceSetupRequired, PublicServiceInstalling,
            PublicServiceCancelled, PublicServiceFailed, PublicServiceReady, PublicServiceRestart,
            PublicServiceNotReady, MountWhen,
            MountAccess, OptionsTransfers, OptionsFiles, OptionsQuick, OptionsPrograms, .. ProcessAccess.All,
        ];
    }

    /// <summary>The folder picker of cloud storage.</summary>
    public static class FolderPicker
    {
        /// <summary>Title of the picker.</summary>
        public const string Title = "ui.folderpicker.title";

        /// <summary>Column: folder name.</summary>
        public const string ColumnFolder = "ui.folderpicker.column.folder";

        /// <summary>Column: owner of the folder.</summary>
        public const string ColumnOwner = "ui.folderpicker.column.owner";

        /// <summary>Column: date of the last change.</summary>
        public const string ColumnModified = "ui.folderpicker.column.modified";

        /// <summary>Button: load the folders of the current place.</summary>
        public const string Load = "ui.folderpicker.load";

        /// <summary>Button: load the folders again.</summary>
        public const string Reload = "ui.folderpicker.reload";

        /// <summary>Button: load the next page of folders.</summary>
        public const string LoadMore = "ui.folderpicker.load.more";

        /// <summary>Busy text of the folder list.</summary>
        public const string Loading = "ui.folderpicker.loading";

        /// <summary>Text of an empty folder list.</summary>
        public const string Empty = "ui.folderpicker.empty";

        /// <summary>Count below the folder list. Argument: number of folders.</summary>
        public const string Count = "ui.folderpicker.count";

        /// <summary>Text shown with the sign-in button while nobody is signed in.</summary>
        public const string SigninText = "ui.folderpicker.signin.text";

        /// <summary>Button of the picker: go to the folder that contains the one shown.</summary>
        public const string Up = "ui.folderpicker.up";

        /// <summary>Tool-tip of the "up" button of the breadcrumb.</summary>
        public const string UpTooltip = "ui.folderpicker.up.tooltip";

        /// <summary>First entry of the breadcrumb.</summary>
        public const string Root = "ui.folderpicker.root";

        /// <summary>Caption of the paste box of the "shared link" tab.</summary>
        public const string LinkLabel = "ui.folderpicker.link.label";

        /// <summary>Placeholder of the paste box.</summary>
        public const string LinkPlaceholder = "ui.folderpicker.link.placeholder";

        /// <summary>Button: look the pasted link up.</summary>
        public const string LinkResolve = "ui.folderpicker.link.resolve";

        /// <summary>Message for a pasted link that is not a usable folder.</summary>
        public const string LinkInvalid = "ui.folderpicker.link.invalid";

        /// <summary>Caption of the line that shows the web address of the selected folder.</summary>
        public const string WebLabel = "ui.folderpicker.web.label";

        /// <summary>Tool-tip of the button next to the web address.</summary>
        public const string WebOpenTooltip = "ui.folderpicker.web.open.tooltip";

        /// <summary>Line that names the selected folder. Argument: folder path.</summary>
        public const string Selected = "ui.folderpicker.selected";

        /// <summary>Message shown when loading failed. Argument: error text.</summary>
        public const string Failed = "ui.folderpicker.failed";

        internal static IReadOnlyList<string> All { get; } =
        [
            Title, ColumnFolder, ColumnOwner, ColumnModified, Load, Reload, LoadMore, Loading, Empty, Count,
            SigninText, Up, UpTooltip, Root, LinkLabel, LinkPlaceholder, LinkResolve, LinkInvalid, WebLabel,
            WebOpenTooltip, Selected, Failed,
        ];
    }

    /// <summary>Dialogs for questions asked while a drive connects: host key, certificate, program access.</summary>
    public static class Prompt
    {
        /// <summary>Line that names the drive a question belongs to. Argument: drive name.</summary>
        public const string Drive = "ui.prompt.drive";

        /// <summary>Caption: the server a host key or certificate belongs to.</summary>
        public const string Host = "ui.prompt.host";

        /// <summary>Caption: algorithm of the host key.</summary>
        public const string HostkeyAlgorithm = "ui.prompt.hostkey.algorithm";

        /// <summary>Caption: size of the host key.</summary>
        public const string HostkeySize = "ui.prompt.hostkey.size";

        /// <summary>Value of the key size. Argument: number of bits.</summary>
        public const string HostkeySizeValue = "ui.prompt.hostkey.size.value";

        /// <summary>Caption: fingerprint of the key the server presented.</summary>
        public const string HostkeyFingerprint = "ui.prompt.hostkey.fingerprint";

        /// <summary>Caption: fingerprint saved at an earlier connection (shown when the key changed).</summary>
        public const string HostkeyStoredFingerprint = "ui.prompt.hostkey.stored.fingerprint";

        /// <summary>Caption: subject of the certificate.</summary>
        public const string CertificateSubject = "ui.prompt.certificate.subject";

        /// <summary>Caption: issuer of the certificate.</summary>
        public const string CertificateIssuer = "ui.prompt.certificate.issuer";

        /// <summary>Caption: start of the validity period.</summary>
        public const string CertificateValidFrom = "ui.prompt.certificate.valid.from";

        /// <summary>Caption: end of the validity period.</summary>
        public const string CertificateValidTo = "ui.prompt.certificate.valid.to";

        /// <summary>Caption: fingerprint of the certificate.</summary>
        public const string CertificateFingerprint = "ui.prompt.certificate.fingerprint";

        /// <summary>Caption: signature algorithm of the certificate.</summary>
        public const string CertificateSignatureAlgorithm = "ui.prompt.certificate.signature.algorithm";

        /// <summary>Caption: algorithm and size of the certificate's public key.</summary>
        public const string CertificateKeyAlgorithm = "ui.prompt.certificate.key.algorithm";

        /// <summary>Heading of the list of certificate problems.</summary>
        public const string CertificateProblems = "ui.prompt.certificate.problems";

        /// <summary>Text of the program-access question. Arguments: program name, drive name.</summary>
        public const string ProcessText = "ui.prompt.process.text";

        /// <summary>Caption: full path of the asking program.</summary>
        public const string ProcessPath = "ui.prompt.process.path";

        /// <summary>Button: allow until the program exits.</summary>
        public const string ProcessAllowOnce = "ui.prompt.process.allow.once";

        /// <summary>Button: allow and remember.</summary>
        public const string ProcessAllowAlways = "ui.prompt.process.allow.always";

        /// <summary>Button: allow reading, refuse changes.</summary>
        public const string ProcessAllowRead = "ui.prompt.process.allow.read";

        /// <summary>Button: refuse.</summary>
        public const string ProcessDeny = "ui.prompt.process.deny";

        internal static IReadOnlyList<string> All { get; } =
        [
            Drive, Host, HostkeyAlgorithm, HostkeySize, HostkeySizeValue, HostkeyFingerprint,
            HostkeyStoredFingerprint, CertificateSubject, CertificateIssuer, CertificateValidFrom,
            CertificateValidTo, CertificateFingerprint, CertificateSignatureAlgorithm, CertificateKeyAlgorithm,
            CertificateProblems, ProcessText, ProcessPath, ProcessAllowOnce, ProcessAllowAlways, ProcessAllowRead,
            ProcessDeny,
        ];
    }

    /// <summary>The sign-in step of storage that signs in through a browser: waiting panel and embedded sign-in window.</summary>
    public static class SignIn
    {
        /// <summary>Hint under the waiting text of a browser sign-in.</summary>
        public const string BrowserOpened = "ui.signin.browser.opened";

        /// <summary>Help when a Google OAuth sign-in returns access_denied.</summary>
        public const string GoogleAccessDenied = "ui.signin.google.access.denied";

        /// <summary>Busy text of the embedded sign-in window.</summary>
        public const string EmbeddedLoading = "ui.signin.embedded.loading";

        /// <summary>Message of the embedded sign-in window when the page failed to load.</summary>
        public const string EmbeddedFailed = "ui.signin.embedded.failed";

        /// <summary>Message shown when the embedded browser component is missing.</summary>
        public const string EmbeddedRuntimeMissing = "ui.signin.embedded.runtime.missing";

        /// <summary>Shown briefly when the sign-in succeeded.</summary>
        public const string Completed = "ui.signin.completed";

        /// <summary>Message shown when the sign-in wait ran out.</summary>
        public const string TimedOut = "ui.signin.timed.out";

        internal static IReadOnlyList<string> All { get; } =
        [
            BrowserOpened, GoogleAccessDenied, EmbeddedLoading, EmbeddedFailed, EmbeddedRuntimeMissing, Completed, TimedOut,
        ];
    }

    /// <summary>The settings flyout: texts that the settings contracts do not supply.</summary>
    public static class Settings
    {
        /// <summary>Caption of the row with the load and reload buttons.</summary>
        public const string LanguageCustomLabel = "ui.settings.language.custom.label";

        /// <summary>State line of a loaded language file. Arguments: display name of the file, culture name, number of texts.</summary>
        public const string LanguageCustomLoaded = "ui.settings.language.custom.loaded";

        /// <summary>State line when no language file is in use.</summary>
        public const string LanguageCustomNone = "ui.settings.language.custom.none";

        /// <summary>Line shown when entries of the language file were not used. Argument: number of entries.</summary>
        public const string LanguageCustomIgnored = "ui.settings.language.custom.ignored";

        /// <summary>Link: open the list of problems found in the language file.</summary>
        public const string LanguageCustomProblems = "ui.settings.language.custom.problems";

        /// <summary>Title of the file dialog for the language file.</summary>
        public const string LanguageFileDialogTitle = "ui.settings.language.file.dialog.title";

        /// <summary>Name of the file-type filter for language files.</summary>
        public const string LanguageFileFilter = "ui.settings.language.file.filter";

        /// <summary>Title of the folder dialog for the cache folder.</summary>
        public const string CacheFolderDialogTitle = "ui.settings.cache.folder.dialog.title";

        /// <summary>Confirmation before the cache is cleared.</summary>
        public const string CacheClearConfirm = "ui.settings.cache.clear.confirm";

        /// <summary>Busy text while the cache is cleared.</summary>
        public const string CacheClearing = "ui.settings.cache.clearing";

        /// <summary>Button: show the cache folder in File Explorer.</summary>
        public const string CacheOpenFolder = "ui.settings.cache.open.folder";

        /// <summary>Heading of the list of cached files.</summary>
        public const string CacheFiles = "ui.settings.cache.files";

        /// <summary>Line of one drive in the cache usage list. Arguments: drive name, cached size, size waiting to be uploaded.</summary>
        public const string CacheDriveUsage = "ui.settings.cache.drive.usage";

        /// <summary>Column of the list of cached files: when the file was last used.</summary>
        public const string CacheColumnLastUsed = "ui.settings.cache.column.last.used";

        /// <summary>Mark of a cached file that is open or waiting to be uploaded and therefore cannot be deleted.</summary>
        public const string CacheInUse = "ui.settings.cache.in.use";

        /// <summary>Button: delete the selected cached files.</summary>
        public const string CacheDeleteSelected = "ui.settings.cache.delete.selected";

        /// <summary>Label for the minimum age, in whole days, of cached files to delete.</summary>
        public const string CacheOlderDays = "ui.settings.cache.older.days";

        /// <summary>Button: delete cached files older than the specified age across all drives.</summary>
        public const string CacheDeleteOlder = "ui.settings.cache.delete.older";

        /// <summary>Confirmation before deleting cached files last closed more than a number of days ago. Argument: number of days.</summary>
        public const string CacheOlderConfirm = "ui.settings.cache.older.confirm";

        /// <summary>Validation error for the age in days; the allowed interval is 1 to 3650.</summary>
        public const string CacheOlderInvalid = "ui.settings.cache.older.invalid";

        /// <summary>Text of the empty list of cached files of a drive.</summary>
        public const string CacheFilesEmpty = "ui.settings.cache.files.empty";

        /// <summary>Busy text while the proxy is tested after Apply.</summary>
        public const string ProxyChecking = "ui.settings.proxy.checking";

        /// <summary>Result line after a successful Apply.</summary>
        public const string ProxyApplied = "ui.settings.proxy.applied";

        /// <summary>Result line after the Windows proxy was taken over into the boxes.</summary>
        public const string ProxySystemLoaded = "ui.settings.proxy.system.loaded";

        /// <summary>Title of the dialog that edits one registration. Argument: service name.</summary>
        public const string ApplicationsDialogTitle = "ui.settings.applications.dialog.title";

        /// <summary>Confirmation before a registration is removed. Argument: service name.</summary>
        public const string ApplicationsRemoveConfirm = "ui.settings.applications.remove.confirm";

        /// <summary>Placeholder of a secret box of a registration whose secret is stored: an empty box keeps it.</summary>
        public const string ApplicationsSecretStored = "ui.settings.applications.secret.stored";

        /// <summary>State of a registration that nothing needs: the storage kinds that name it also work without it, and nothing is entered.</summary>
        public const string ApplicationsOptional = "ui.settings.applications.optional";

        /// <summary>Explains that a Google Desktop app OAuth JSON file can fill two fields.</summary>
        public const string GoogleDesktopJsonHint = "ui.settings.google.desktop.json.hint";

        /// <summary>Button: open the Google Cloud OAuth clients page.</summary>
        public const string GoogleOpenClients = "ui.settings.google.open.clients";

        /// <summary>Button: open the Google Auth Platform audience page for test users.</summary>
        public const string GoogleOpenAudience = "ui.settings.google.open.audience";

        /// <summary>Button: open Google's desktop OAuth setup guide.</summary>
        public const string GoogleOpenGuide = "ui.settings.google.open.guide";

        /// <summary>Button and file picker title for importing a desktop client JSON file.</summary>
        public const string GoogleImportJson = "ui.settings.google.import.json";

        /// <summary>File picker filter name for JSON files.</summary>
        public const string GoogleJsonFiles = "ui.settings.google.json.files";

        /// <summary>Error when the selected JSON is not a Google Desktop app OAuth client.</summary>
        public const string GoogleJsonInvalid = "ui.settings.google.json.invalid";

        /// <summary>Error when the selected JSON file could not be read.</summary>
        public const string GoogleJsonUnreadable = "ui.settings.google.json.unreadable";

        /// <summary>Error when Windows could not open an official Google page.</summary>
        public const string GoogleOpenFailed = "ui.settings.google.open.failed";

        /// <summary>Warning when Save is pressed while the selected JSON file is still being read.</summary>
        public const string GoogleImportInProgress = "ui.settings.google.import.in.progress";

        /// <summary>Line under the update button. Argument: date and time.</summary>
        public const string UpdateLastChecked = "ui.settings.update.last.checked";

        /// <summary>Button that suppresses future notices for the version found by the last check.</summary>
        public const string UpdateSkipVersion = "ui.settings.update.skip.version";

        /// <summary>Opt in to installation on a normal user exit.</summary>
        public const string UpdateInstallOnExit = "ui.settings.update.install.on.exit";

        /// <summary>Explains the eligible feed, exit and Windows approval.</summary>
        public const string UpdateInstallOnExitHint = "ui.settings.update.install.on.exit.hint";

        /// <summary>Ready-to-install status. Argument: version.</summary>
        public const string UpdateReadyOnExit = "ui.settings.update.ready.on.exit";

        /// <summary>Caption of the choice of how often updates are looked for; the chosen interval follows it.</summary>
        public const string UpdateInterval = "ui.settings.update.interval";

        /// <summary>Button: download a verified official installer and install the update.</summary>
        public const string UpdateDownloadInstall = "ui.settings.update.download.install";

        /// <summary>Button: stop downloading the update.</summary>
        public const string UpdateCancelDownload = "ui.settings.update.cancel.download";

        /// <summary>Confirmation before closing mounted drives and launching the installer. Argument: version.</summary>
        public const string UpdateConfirm = "ui.settings.update.confirm";

        /// <summary>Download progress. Argument: integer percentage.</summary>
        public const string UpdateDownloading = "ui.settings.update.downloading";

        /// <summary>Status: the verified installer is ready and Drivio is closing.</summary>
        public const string UpdateVerifying = "ui.settings.update.verifying";

        /// <summary>Status: download was cancelled.</summary>
        public const string UpdateCancelled = "ui.settings.update.cancelled";

        /// <summary>Status: download or verification failed.</summary>
        public const string UpdateFailed = "ui.settings.update.failed";

        /// <summary>Status: the user or engine cancelled normal shutdown.</summary>
        public const string UpdateExitCancelled = "ui.settings.update.exit.cancelled";

        /// <summary>Button: open the PIN set-up dialog.</summary>
        public const string LockSetPin = "ui.settings.lock.set.pin";

        /// <summary>Button: open the dialog that removes the PIN.</summary>
        public const string LockRemovePin = "ui.settings.lock.remove.pin";

        /// <summary>Message shown when a changed setting was not stored. Argument: error text.</summary>
        public const string SaveFailed = "ui.settings.save.failed";

        /// <summary>Accessible name of the section index on the leading side of the settings page.</summary>
        public const string Index = "ui.settings.index";

        internal static IReadOnlyList<string> All { get; } =
        [
            LanguageCustomLabel, LanguageCustomLoaded, LanguageCustomNone, LanguageCustomIgnored,
            LanguageCustomProblems, LanguageFileDialogTitle, LanguageFileFilter, CacheFolderDialogTitle,
            CacheClearConfirm, CacheClearing, CacheOpenFolder, CacheFiles, CacheDriveUsage, CacheColumnLastUsed,
            CacheInUse, CacheDeleteSelected, CacheOlderDays, CacheDeleteOlder, CacheOlderConfirm,
            CacheOlderInvalid, CacheFilesEmpty, ProxyChecking, ProxyApplied, ProxySystemLoaded,
            ApplicationsDialogTitle, ApplicationsRemoveConfirm, ApplicationsSecretStored, ApplicationsOptional,
            GoogleDesktopJsonHint, GoogleOpenClients, GoogleOpenAudience, GoogleOpenGuide, GoogleImportJson, GoogleJsonFiles,
            GoogleJsonInvalid, GoogleJsonUnreadable, GoogleOpenFailed, GoogleImportInProgress,
            UpdateLastChecked, UpdateSkipVersion, UpdateInstallOnExit, UpdateInstallOnExitHint, UpdateReadyOnExit,
            UpdateInterval, UpdateDownloadInstall, UpdateCancelDownload, UpdateConfirm, UpdateDownloading,
            UpdateVerifying, UpdateCancelled, UpdateFailed, UpdateExitCancelled,
            LockSetPin, LockRemovePin, SaveFailed, Index,
        ];
    }

    /// <summary>The Tools page of the main window: configuration, maintenance and exit.</summary>
    public static class More
    {
        /// <summary>Heading of the group with export and import.</summary>
        public const string GroupConfiguration = "ui.more.group.configuration";

        /// <summary>Heading of the group with process monitor, pending uploads and lock.</summary>
        public const string GroupTools = "ui.more.group.tools";

        /// <summary>Heading of the group with the log folder, the cache usage and the lock.</summary>
        public const string GroupMaintenance = "ui.more.group.maintenance";

        /// <summary>Tool-tip of the disabled "lock now" entry.</summary>
        public const string LockDisabledTooltip = "ui.more.lock.disabled.tooltip";

        /// <summary>Entry of the tools group: open the view of the cache usage per drive.</summary>
        public const string CacheUsage = "ui.more.cache.usage";

        /// <summary>Heading and button of the card that stops Drivio.</summary>
        public const string Exit = "ui.more.exit";

        /// <summary>Text of the card that stops Drivio.</summary>
        public const string ExitText = "ui.more.exit.text";

        internal static IReadOnlyList<string> All { get; } =
        [
            GroupConfiguration, GroupTools, GroupMaintenance, LockDisabledTooltip, CacheUsage, Exit, ExitText,
        ];
    }

    /// <summary>The "about" dialog and the footer of the settings.</summary>
    public static class About
    {
        /// <summary>One-line description of the product.</summary>
        public const string Description = "ui.about.description";

        /// <summary>Line: version of the background engine. Argument: version.</summary>
        public const string EngineVersion = "ui.about.engine.version";

        /// <summary>Caption: where the application keeps its data.</summary>
        public const string DataFolder = "ui.about.data.folder";

        /// <summary>Button: show the data folder in File Explorer.</summary>
        public const string OpenDataFolder = "ui.about.open.data.folder";

        /// <summary>State text of the driver line: the driver works.</summary>
        public const string DriverStateReady = "ui.about.driver.state.ready";

        /// <summary>State text of the driver line: not installed.</summary>
        public const string DriverStateMissing = "ui.about.driver.state.missing";

        /// <summary>State text of the driver line: too old.</summary>
        public const string DriverStateOutdated = "ui.about.driver.state.outdated";

        /// <summary>State text of the driver line: Windows must restart.</summary>
        public const string DriverStateReboot = "ui.about.driver.state.reboot";

        /// <summary>State text of the driver line: installed but unusable.</summary>
        public const string DriverStateUnusable = "ui.about.driver.state.unusable";

        /// <summary>Caption of the list of open-source components the product uses.</summary>
        public const string Components = "ui.about.components";

        /// <summary>Drivio's own licence line in the about block and the about message (GPLv3 section 5(d)).</summary>
        public const string LicenseNotice = "ui.about.license.notice";

        /// <summary>Link next to the licence line: opens the text of the GNU General Public License, version 3.</summary>
        public const string LicenseOpen = "ui.about.license.open";

        /// <summary>The disclaimer of warranty under Drivio's licence line (GPLv3 section 5(d)).</summary>
        public const string NoWarranty = "ui.about.no.warranty";

        internal static IReadOnlyList<string> All { get; } =
        [
            Description, EngineVersion, DataFolder, OpenDataFolder, DriverStateReady, DriverStateMissing,
            DriverStateOutdated, DriverStateReboot, DriverStateUnusable, Components, LicenseNotice, LicenseOpen, NoWarranty,
        ];
    }

    /// <summary>The export and import dialogs: texts that the transfer contracts do not supply.</summary>
    public static class Transfer
    {
        /// <summary>Primary button of the export dialog.</summary>
        public const string ExportAction = "ui.transfer.export.action";

        /// <summary>Primary button of the import dialog.</summary>
        public const string ImportAction = "ui.transfer.import.action";

        /// <summary>Title of the save dialog of an export.</summary>
        public const string ExportSaveTitle = "ui.transfer.export.save.title";

        /// <summary>Proposed file name of an export, without extension.</summary>
        public const string ExportDefaultName = "ui.transfer.export.default.name";

        /// <summary>Button of the export result: show the written file in File Explorer.</summary>
        public const string ExportShowInFolder = "ui.transfer.export.show.in.folder";

        /// <summary>Title of the message for a failed export.</summary>
        public const string ExportFailedTitle = "ui.transfer.export.failed.title";

        /// <summary>Title of the open dialog of an import.</summary>
        public const string ImportOpenTitle = "ui.transfer.import.open.title";

        /// <summary>Title of the message for a failed import.</summary>
        public const string ImportFailedTitle = "ui.transfer.import.failed.title";

        /// <summary>Line shown for a protected file.</summary>
        public const string ImportProtected = "ui.transfer.import.protected";

        /// <summary>Line shown when the file carries credentials.</summary>
        public const string ImportContainsSecrets = "ui.transfer.import.contains.secrets";

        /// <summary>Line shown when the file carries settings.</summary>
        public const string ImportContainsSettings = "ui.transfer.import.contains.settings";

        /// <summary>Heading of the preview list.</summary>
        public const string ImportPreviewTitle = "ui.transfer.import.preview.title";

        /// <summary>Column of the preview and of the report: drive name.</summary>
        public const string ImportColumnDrive = "ui.transfer.import.column.drive";

        /// <summary>Column of the preview and of the report: what happens or happened to the drive.</summary>
        public const string ImportColumnOutcome = "ui.transfer.import.column.outcome";

        /// <summary>Column of the preview and of the report: remarks.</summary>
        public const string ImportColumnNote = "ui.transfer.import.column.note";

        /// <summary>Hint shown next to a disabled export or import button when the administrator policy forbids it.</summary>
        public const string DisabledByPolicy = "ui.transfer.disabled.by.policy";

        internal static IReadOnlyList<string> All { get; } =
        [
            ExportAction, ImportAction, ExportSaveTitle, ExportDefaultName, ExportShowInFolder, ExportFailedTitle,
            ImportOpenTitle, ImportFailedTitle, ImportProtected, ImportContainsSecrets, ImportContainsSettings,
            ImportPreviewTitle, ImportColumnDrive, ImportColumnOutcome, ImportColumnNote, DisabledByPolicy,
        ];
    }

    /// <summary>The process monitor flyout.</summary>
    public static class Monitor
    {
        /// <summary>Caption of the on / off switch.</summary>
        public const string Switch = "ui.monitor.switch";

        /// <summary>Column: read and write marks.</summary>
        public const string ColumnIo = "ui.monitor.column.io";

        /// <summary>Column: file name.</summary>
        public const string ColumnFile = "ui.monitor.column.file";

        /// <summary>Column: the programs that use the file.</summary>
        public const string ColumnProcess = "ui.monitor.column.process";

        /// <summary>Column: the drive the file is on.</summary>
        public const string ColumnDrive = "ui.monitor.column.drive";

        /// <summary>Column: file size.</summary>
        public const string ColumnSize = "ui.monitor.column.size";

        /// <summary>Column: bytes read and written.</summary>
        public const string ColumnTransferred = "ui.monitor.column.transferred";

        /// <summary>Column: current transfer speed.</summary>
        public const string ColumnRate = "ui.monitor.column.rate";

        /// <summary>One program of the programs column. Arguments: image name, process id.</summary>
        public const string ProcessEntry = "ui.monitor.process.entry";

        /// <summary>Button: empty the list.</summary>
        public const string Clear = "ui.monitor.clear";

        /// <summary>Button: write the list to a text file.</summary>
        public const string Log = "ui.monitor.log";

        /// <summary>Title of the save dialog of the log.</summary>
        public const string LogDialogTitle = "ui.monitor.log.dialog.title";

        /// <summary>Name of the file-type filter of the log.</summary>
        public const string LogFilter = "ui.monitor.log.filter";

        /// <summary>Result line after the log was written. Argument: file path.</summary>
        public const string LogSaved = "ui.monitor.log.saved";

        /// <summary>Text of the empty list.</summary>
        public const string Empty = "ui.monitor.empty";

        /// <summary>Text shown when no connected drive has monitoring on.</summary>
        public const string Disabled = "ui.monitor.disabled";

        /// <summary>Text shown while the switch is off.</summary>
        public const string Paused = "ui.monitor.paused";

        /// <summary>Tool-tip of a row: clicking it reveals the file.</summary>
        public const string RowTooltip = "ui.monitor.row.tooltip";

        /// <summary>Tab: the list of finished file operations.</summary>
        public const string TabActivity = "ui.monitor.tab.activity";

        /// <summary>Heading or tab: the files that are open on the monitored drives.</summary>
        public const string OpenFiles = "ui.monitor.open.files";

        /// <summary>Column of the activity list: when the operation finished.</summary>
        public const string ColumnTime = "ui.monitor.column.time";

        /// <summary>Column of the activity list: what the operation did.</summary>
        public const string ColumnOperation = "ui.monitor.column.operation";

        /// <summary>Column of the activity list: how long the operation took.</summary>
        public const string ColumnDuration = "ui.monitor.column.duration";

        /// <summary>Column of the activity list: the outcome of the operation.</summary>
        public const string ColumnResult = "ui.monitor.column.result";

        /// <summary>Entry of the drive filter: show every drive.</summary>
        public const string FilterAllDrives = "ui.monitor.filter.all.drives";

        /// <summary>Entry of the program filter: show every program.</summary>
        public const string FilterAllPrograms = "ui.monitor.filter.all.programs";

        /// <summary>Line under the activity list: operations that were left out because the list was full. Argument: number of operations.</summary>
        public const string Dropped = "ui.monitor.dropped";

        /// <summary>Operation of the activity list: a name was resolved without opening (<see cref="FileOperationKind.Lookup"/>).</summary>
        public const string OperationLookup = "ui.monitor.operation.lookup";

        /// <summary>Operation of the activity list: an existing file or folder was opened (<see cref="FileOperationKind.Open"/>).</summary>
        public const string OperationOpen = "ui.monitor.operation.open";

        /// <summary>Operation of the activity list: a file or folder was created (<see cref="FileOperationKind.Create"/>).</summary>
        public const string OperationCreate = "ui.monitor.operation.create";

        /// <summary>Operation of the activity list: an existing file was opened and emptied (<see cref="FileOperationKind.Overwrite"/>).</summary>
        public const string OperationOverwrite = "ui.monitor.operation.overwrite";

        /// <summary>Operation of the activity list: content was read (<see cref="FileOperationKind.Read"/>).</summary>
        public const string OperationRead = "ui.monitor.operation.read";

        /// <summary>Operation of the activity list: content was written (<see cref="FileOperationKind.Write"/>).</summary>
        public const string OperationWrite = "ui.monitor.operation.write";

        /// <summary>Operation of the activity list: a flush was requested (<see cref="FileOperationKind.Flush"/>).</summary>
        public const string OperationFlush = "ui.monitor.operation.flush";

        /// <summary>Operation of the activity list: attributes or time stamps were changed (<see cref="FileOperationKind.SetBasicInfo"/>).</summary>
        public const string OperationSetBasicInfo = "ui.monitor.operation.set.basic.info";

        /// <summary>Operation of the activity list: the size of a file was changed (<see cref="FileOperationKind.SetLength"/>).</summary>
        public const string OperationSetLength = "ui.monitor.operation.set.length";

        /// <summary>Operation of the activity list: an item was renamed or moved (<see cref="FileOperationKind.Rename"/>).</summary>
        public const string OperationRename = "ui.monitor.operation.rename";

        /// <summary>Operation of the activity list: an item was deleted (<see cref="FileOperationKind.Delete"/>).</summary>
        public const string OperationDelete = "ui.monitor.operation.delete";

        /// <summary>Operation of the activity list: a folder was listed (<see cref="FileOperationKind.ListDirectory"/>).</summary>
        public const string OperationListDirectory = "ui.monitor.operation.list.directory";

        /// <summary>Operation of the activity list: a program released its handle (<see cref="FileOperationKind.Cleanup"/>).</summary>
        public const string OperationCleanup = "ui.monitor.operation.cleanup";

        /// <summary>Operation of the activity list: a handle was closed for good (<see cref="FileOperationKind.Close"/>).</summary>
        public const string OperationClose = "ui.monitor.operation.close";

        /// <summary>Operation of the activity list: content was fetched from the storage (<see cref="FileOperationKind.Download"/>).</summary>
        public const string OperationDownload = "ui.monitor.operation.download";

        /// <summary>Operation of the activity list: content was sent to the storage (<see cref="FileOperationKind.Upload"/>).</summary>
        public const string OperationUpload = "ui.monitor.operation.upload";

        /// <summary>Operation of the activity list: a request was refused by the program access rules or a behaviour rule (<see cref="FileOperationKind.AccessCheck"/>).</summary>
        public const string OperationAccessCheck = "ui.monitor.operation.access.check";

        /// <summary>Tab of the Activity page: the recent notices of the engine.</summary>
        public const string TabNotices = "ui.monitor.tab.notices";

        /// <summary>Tab of the Activity page: the process monitor (open files and the operation log).</summary>
        public const string TabPrograms = "ui.monitor.tab.programs";

        /// <summary>Text of the empty list of notices.</summary>
        public const string NoticesEmpty = "ui.monitor.notices.empty";

        /// <summary>Column of the notices: how serious a notice is (its mark and the word error, warning or information).</summary>
        public const string ColumnSeverity = "ui.monitor.column.severity";

        internal static IReadOnlyList<string> All { get; } =
        [
            Switch, ColumnIo, ColumnFile, ColumnProcess, ColumnDrive, ColumnSize, ColumnTransferred, ColumnRate,
            ProcessEntry, Clear, Log, LogDialogTitle, LogFilter, LogSaved, Empty, Disabled, Paused, RowTooltip,
            TabActivity, OpenFiles, ColumnTime, ColumnOperation, ColumnDuration, ColumnResult, FilterAllDrives,
            FilterAllPrograms, Dropped, OperationLookup, OperationOpen, OperationCreate, OperationOverwrite,
            OperationRead, OperationWrite, OperationFlush, OperationSetBasicInfo, OperationSetLength,
            OperationRename, OperationDelete, OperationListDirectory, OperationCleanup, OperationClose,
            OperationDownload, OperationUpload, OperationAccessCheck, TabNotices, TabPrograms, NoticesEmpty,
            ColumnSeverity,
        ];

        /// <summary>The key of the name of a file operation, as the activity list shows it.</summary>
        /// <param name="kind">The operation.</param>
        /// <returns>One of the <c>Operation...</c> constants of this class: <c>ui.monitor.operation.</c> followed by the member name of the kind in dot-separated lower-case words.</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="kind"/> is not a defined member of <see cref="FileOperationKind"/>.</exception>
        public static string ForOperation(FileOperationKind kind) => kind switch
        {
            FileOperationKind.Lookup => OperationLookup,
            FileOperationKind.Open => OperationOpen,
            FileOperationKind.Create => OperationCreate,
            FileOperationKind.Overwrite => OperationOverwrite,
            FileOperationKind.Read => OperationRead,
            FileOperationKind.Write => OperationWrite,
            FileOperationKind.Flush => OperationFlush,
            FileOperationKind.SetBasicInfo => OperationSetBasicInfo,
            FileOperationKind.SetLength => OperationSetLength,
            FileOperationKind.Rename => OperationRename,
            FileOperationKind.Delete => OperationDelete,
            FileOperationKind.ListDirectory => OperationListDirectory,
            FileOperationKind.Cleanup => OperationCleanup,
            FileOperationKind.Close => OperationClose,
            FileOperationKind.Download => OperationDownload,
            FileOperationKind.Upload => OperationUpload,
            FileOperationKind.AccessCheck => OperationAccessCheck,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "The value is not a defined file operation."),
        };
    }

    /// <summary>The pending-uploads view with the transfers in progress.</summary>
    public static class Uploads
    {
        /// <summary>Column: file name and path.</summary>
        public const string ColumnFile = "ui.uploads.column.file";

        /// <summary>Column: drive.</summary>
        public const string ColumnDrive = "ui.uploads.column.drive";

        /// <summary>Column: size.</summary>
        public const string ColumnSize = "ui.uploads.column.size";

        /// <summary>Column: state of the upload.</summary>
        public const string ColumnState = "ui.uploads.column.state";

        /// <summary>Column: when the file was last changed.</summary>
        public const string ColumnChanged = "ui.uploads.column.changed";

        /// <summary>State: queued.</summary>
        public const string StateWaiting = "ui.uploads.state.waiting";

        /// <summary>State: a program still has the file open for writing.</summary>
        public const string StateEditing = "ui.uploads.state.editing";

        /// <summary>State: the upload is running.</summary>
        public const string StateUploading = "ui.uploads.state.uploading";

        /// <summary>State: failed, another attempt follows.</summary>
        public const string StateRetrying = "ui.uploads.state.retrying";

        /// <summary>State: failed for good; the user decides.</summary>
        public const string StateFailed = "ui.uploads.state.failed";

        /// <summary>State: the file changed in the storage; the user decides.</summary>
        public const string StateConflict = "ui.uploads.state.conflict";

        /// <summary>Progress of one upload or transfer. Arguments: size transferred, total size.</summary>
        public const string Progress = "ui.uploads.progress";

        /// <summary>Summary line above the list. Arguments: number of files, total size.</summary>
        public const string Summary = "ui.uploads.summary";

        /// <summary>Text of the empty list.</summary>
        public const string Empty = "ui.uploads.empty";

        /// <summary>Button: retry every failed upload.</summary>
        public const string RetryAll = "ui.uploads.retry.all";

        /// <summary>Tool-tip of a failed row. Argument: error text.</summary>
        public const string ErrorTooltip = "ui.uploads.error.tooltip";

        /// <summary>Title of the confirmation before a pending upload is discarded.</summary>
        public const string DiscardConfirmTitle = "ui.uploads.discard.confirm.title";

        /// <summary>Text of the discard confirmation. Argument: file name.</summary>
        public const string DiscardConfirmText = "ui.uploads.discard.confirm.text";

        /// <summary>Title of the save dialog for the data of a pending upload.</summary>
        public const string SaveCopyTitle = "ui.uploads.save.copy.title";

        /// <summary>Result line after a copy was saved. Argument: file path.</summary>
        public const string SaveCopyDone = "ui.uploads.save.copy.done";

        /// <summary>Conflict decision: replace the version in the storage.</summary>
        public const string ConflictKeepMine = "ui.uploads.conflict.keep.mine";

        /// <summary>Conflict decision: upload under a second name.</summary>
        public const string ConflictKeepBoth = "ui.uploads.conflict.keep.both";

        /// <summary>Conflict decision: discard the local changes.</summary>
        public const string ConflictKeepRemote = "ui.uploads.conflict.keep.remote";

        /// <summary>Heading of the list of running transfers.</summary>
        public const string TransfersTitle = "ui.uploads.transfers.title";

        /// <summary>Text of the empty transfer list.</summary>
        public const string TransfersEmpty = "ui.uploads.transfers.empty";

        /// <summary>Button: cancel one running transfer.</summary>
        public const string TransfersCancel = "ui.uploads.transfers.cancel";

        /// <summary>Direction of a transfer: from the storage.</summary>
        public const string DirectionDownload = "ui.uploads.direction.download";

        /// <summary>Direction of a transfer: to the storage.</summary>
        public const string DirectionUpload = "ui.uploads.direction.upload";

        internal static IReadOnlyList<string> All { get; } =
        [
            ColumnFile, ColumnDrive, ColumnSize, ColumnState, ColumnChanged, StateWaiting, StateEditing,
            StateUploading, StateRetrying, StateFailed, StateConflict, Progress, Summary, Empty, RetryAll,
            ErrorTooltip, DiscardConfirmTitle, DiscardConfirmText, SaveCopyTitle, SaveCopyDone, ConflictKeepMine,
            ConflictKeepBoth, ConflictKeepRemote, TransfersTitle, TransfersEmpty, TransfersCancel, DirectionDownload,
            DirectionUpload,
        ];
    }

    /// <summary>The lock screen: texts that the security contracts do not supply.</summary>
    public static class Lock
    {
        /// <summary>Headline of the lock screen.</summary>
        public const string Title = "ui.lock.title";

        /// <summary>Accessible name of the PIN box.</summary>
        public const string PinLabel = "ui.lock.pin.label";

        internal static IReadOnlyList<string> All { get; } =
        [
            Title, PinLabel,
        ];
    }

    /// <summary>The PIN set-up, change and removal dialogs: texts that the security contracts do not supply.</summary>
    public static class Pin
    {
        /// <summary>Introduction of the set-up dialog.</summary>
        public const string SetupText = "ui.pin.setup.text";

        /// <summary>Introduction of the change dialog.</summary>
        public const string ChangeText = "ui.pin.change.text";

        /// <summary>Introduction of the removal dialog.</summary>
        public const string RemoveText = "ui.pin.remove.text";

        internal static IReadOnlyList<string> All { get; } =
        [
            SetupText, ChangeText, RemoveText,
        ];
    }

    /// <summary>The "saving pending uploads" screen: texts that the engine contracts do not supply.</summary>
    public static class Saving
    {
        /// <summary>Note above the progress.</summary>
        public const string Note = "ui.saving.note";

        /// <summary>Line: total size to upload. Argument: size.</summary>
        public const string Total = "ui.saving.total";

        /// <summary>Line: size uploaded so far. Argument: size.</summary>
        public const string Done = "ui.saving.done";

        /// <summary>Line: the file being uploaded. Argument: file name.</summary>
        public const string CurrentFile = "ui.saving.current.file";

        internal static IReadOnlyList<string> All { get; } =
        [
            Note, Total, Done, CurrentFile,
        ];
    }

    /// <summary>Generic message dialogs and the handling of unexpected errors.</summary>
    public static class Dialog
    {
        /// <summary>Default title of an error message.</summary>
        public const string ErrorTitle = "ui.dialog.error.title";

        /// <summary>Default title of a warning.</summary>
        public const string WarningTitle = "ui.dialog.warning.title";

        /// <summary>Default title of an information message.</summary>
        public const string InformationTitle = "ui.dialog.information.title";

        /// <summary>Default title of a question.</summary>
        public const string ConfirmTitle = "ui.dialog.confirm.title";

        /// <summary>Text for an unexpected error that the window survived.</summary>
        public const string UnexpectedText = "ui.dialog.unexpected.text";

        /// <summary>Text for an unexpected error that ends the window process.</summary>
        public const string UnexpectedFatalText = "ui.dialog.unexpected.fatal.text";

        /// <summary>Text of the plain message box for a failure before the window exists. Argument: error text.</summary>
        public const string StartupFailedText = "ui.dialog.startup.failed.text";

        /// <summary>Text of a progress dialog after Cancel was chosen.</summary>
        public const string ProgressCancelling = "ui.dialog.progress.cancelling";

        internal static IReadOnlyList<string> All { get; } =
        [
            ErrorTitle, WarningTitle, InformationTitle, ConfirmTitle, UnexpectedText, UnexpectedFatalText,
            StartupFailedText, ProgressCancelling,
        ];
    }

    /// <summary>The notification-area icon and its menu.</summary>
    public static class Tray
    {
        /// <summary>Tool-tip of the icon when no drive is connected. Argument: version.</summary>
        public const string Tooltip = "ui.tray.tooltip";

        /// <summary>Tool-tip of the icon while drives are connected. Arguments: version, number of connected drives.</summary>
        public const string TooltipConnected = "ui.tray.connected.tooltip";

        /// <summary>Tool-tip of the icon while the application is locked. Argument: version.</summary>
        public const string TooltipLocked = "ui.tray.locked.tooltip";

        /// <summary>Header line of the menu (not clickable). Argument: version.</summary>
        public const string Header = "ui.tray.header";

        /// <summary>Menu: show the main window.</summary>
        public const string Open = "ui.tray.open";

        /// <summary>Menu: show the main window; the bold default item that follows the drives.</summary>
        public const string OpenDrivio = "ui.tray.open.drivio";

        /// <summary>Menu: open the add-drive form.</summary>
        public const string Add = "ui.tray.add";

        /// <summary>Menu: open the settings.</summary>
        public const string Settings = "ui.tray.settings";

        /// <summary>Menu entry of one drive. Arguments: drive name, drive letter or mount folder.</summary>
        public const string DriveEntry = "ui.tray.drive.entry";

        /// <summary>Disabled menu entry shown when the list is empty.</summary>
        public const string DrivesNone = "ui.tray.drives.none";

        /// <summary>Menu: exit the application.</summary>
        public const string Exit = "ui.tray.exit";

        internal static IReadOnlyList<string> All { get; } =
        [
            Tooltip, TooltipConnected, TooltipLocked, Header, Open, OpenDrivio, Add, Settings, DriveEntry, DrivesNone,
            Exit,
        ];
    }

    /// <summary>Windows for item operations: trash, version history, share link, quick-operation progress.</summary>
    public static class Items
    {
        /// <summary>Trash window, column: item name.</summary>
        public const string TrashColumnName = "ui.items.trash.column.name";

        /// <summary>Trash window, column: where the item was.</summary>
        public const string TrashColumnLocation = "ui.items.trash.column.location";

        /// <summary>Trash window, column: when it was deleted.</summary>
        public const string TrashColumnDeleted = "ui.items.trash.column.deleted";

        /// <summary>Trash window, column: size.</summary>
        public const string TrashColumnSize = "ui.items.trash.column.size";

        /// <summary>Trash window, button: put the selected items back.</summary>
        public const string TrashRestore = "ui.items.trash.restore";

        /// <summary>Trash window, button: restore selected items into a chosen folder.</summary>
        public const string TrashRestoreToFolder = "ui.items.trash.restore.to.folder";

        /// <summary>Trash window: text of the empty list.</summary>
        public const string TrashEmpty = "ui.items.trash.empty";

        /// <summary>Trash window: confirmation before the trash is emptied. Argument: number of items.</summary>
        public const string TrashEmptyConfirm = "ui.items.trash.empty.confirm";

        /// <summary>Trash window: confirmation before selected items are deleted for good. Argument: number of items.</summary>
        public const string TrashDeleteConfirm = "ui.items.trash.delete.confirm";

        /// <summary>Version window, column: date of the version.</summary>
        public const string RevisionsColumnModified = "ui.items.revisions.column.modified";

        /// <summary>Version window, column: who made the version.</summary>
        public const string RevisionsColumnAuthor = "ui.items.revisions.column.author";

        /// <summary>Version window, column: size.</summary>
        public const string RevisionsColumnSize = "ui.items.revisions.column.size";

        /// <summary>Version window, column: the version label or ID.</summary>
        public const string RevisionsColumnName = "ui.items.revisions.column.name";

        /// <summary>Version window, column: the version ID when distinct from its label.</summary>
        public const string RevisionsColumnId = "ui.items.revisions.column.id";

        /// <summary>Version window, column: ETag or change token.</summary>
        public const string RevisionsColumnETag = "ui.items.revisions.column.etag";

        /// <summary>Version window, column: the provider's version comment.</summary>
        public const string RevisionsColumnComment = "ui.items.revisions.column.comment";

        /// <summary>Version window, column: version state and retention status.</summary>
        public const string RevisionsColumnState = "ui.items.revisions.column.state";

        /// <summary>Version window: mark of the version in force.</summary>
        public const string RevisionsCurrent = "ui.items.revisions.current";

        /// <summary>Version window: mark of a deletion marker.</summary>
        public const string RevisionsDeleted = "ui.items.revisions.deleted";

        /// <summary>Version window: mark of a version kept indefinitely.</summary>
        public const string RevisionsPinned = "ui.items.revisions.pinned";

        /// <summary>Version window, button: delete all earlier versions.</summary>
        public const string RevisionsDeleteEarlier = "ui.items.revisions.delete.earlier";

        /// <summary>Version window: confirmation to delete every version except the current one.</summary>
        public const string RevisionsDeleteEarlierConfirm = "ui.items.revisions.delete.earlier.confirm";

        /// <summary>Version window, button: make the selected version the current one.</summary>
        public const string RevisionsRestore = "ui.items.revisions.restore";

        /// <summary>Version window, button: download the selected version to this computer.</summary>
        public const string RevisionsSaveAs = "ui.items.revisions.save.as";

        /// <summary>Version window: text of the empty list.</summary>
        public const string RevisionsEmpty = "ui.items.revisions.empty";

        /// <summary>Action and dialog title for read-only object-retention metadata.</summary>
        public const string ObjectRetentionTitle = "ui.items.retention.title";
        /// <summary>Retention period section.</summary>
        public const string ObjectRetentionPeriod = "ui.items.retention.period";
        /// <summary>Retention mode label.</summary>
        public const string ObjectRetentionMode = "ui.items.retention.mode";
        /// <summary>Retention expiry label.</summary>
        public const string ObjectRetentionUntil = "ui.items.retention.until";
        /// <summary>Event-hold label.</summary>
        public const string ObjectRetentionEventHold = "ui.items.retention.event.hold";
        /// <summary>Event-hold duration in days label.</summary>
        public const string ObjectRetentionEventHoldDays = "ui.items.retention.event.days";
        /// <summary>Event-hold duration in years label.</summary>
        public const string ObjectRetentionEventHoldYears = "ui.items.retention.event.years";
        /// <summary>Legal-hold label.</summary>
        public const string ObjectRetentionLegalHold = "ui.items.retention.legal.hold";
        /// <summary>Governance-mode name.</summary>
        public const string ObjectRetentionGovernance = "ui.items.retention.governance";
        /// <summary>Compliance-mode name.</summary>
        public const string ObjectRetentionCompliance = "ui.items.retention.compliance";
        /// <summary>Affirmative state.</summary>
        public const string ObjectRetentionYes = "ui.items.retention.yes";
        /// <summary>Negative state.</summary>
        public const string ObjectRetentionNo = "ui.items.retention.no";
        /// <summary>Configured object lock is absent.</summary>
        public const string ObjectRetentionNotConfigured = "ui.items.retention.none";
        /// <summary>Endpoint does not support object lock.</summary>
        public const string ObjectRetentionUnsupported = "ui.items.retention.unsupported";
        /// <summary>Caller cannot read object lock metadata.</summary>
        public const string ObjectRetentionAccessDenied = "ui.items.retention.access.denied";
        /// <summary>Object lock state is unknown.</summary>
        public const string ObjectRetentionUnknown = "ui.items.retention.unknown";

        /// <summary>Title of the window that shows a share link.</summary>
        public const string LinkTitle = "ui.items.link.title";

        /// <summary>Result line after a link was created.</summary>
        public const string LinkCreated = "ui.items.link.created";

        /// <summary>Result line after a link was copied.</summary>
        public const string LinkCopied = "ui.items.link.copied";

        /// <summary>Result line when the link could not be placed on the clipboard.</summary>
        public const string LinkCopyFailed = "ui.items.link.copy.failed";

        /// <summary>Opens the share link creation options.</summary>
        public const string LinkOptions = "ui.items.link.options";
        /// <summary>Opens existing share links.</summary>
        public const string LinkManage = "ui.items.link.manage";
        /// <summary>Label for the audience selector.</summary>
        public const string LinkAudience = "ui.items.link.audience";
        /// <summary>The link can be used by anyone who has it.</summary>
        public const string LinkAudienceAnyone = "ui.items.link.audience.anyone";
        /// <summary>The link can be used by members of the organization.</summary>
        public const string LinkAudienceOrganization = "ui.items.link.audience.organization";
        /// <summary>The link only works for those who already have access.</summary>
        public const string LinkAudienceExisting = "ui.items.link.audience.existing";
        /// <summary>Label for the link role selector.</summary>
        public const string LinkRole = "ui.items.link.role";
        /// <summary>The link grants viewing access.</summary>
        public const string LinkRoleView = "ui.items.link.role.view";
        /// <summary>The link grants editing access.</summary>
        public const string LinkRoleEdit = "ui.items.link.role.edit";
        /// <summary>Label for the number of hours for which the link may be used.</summary>
        public const string LinkValidHours = "ui.items.link.valid.hours";
        /// <summary>Explains provider-specific changes to an existing link or rounding of expiry.</summary>
        public const string LinkOptionsNote = "ui.items.link.options.note";
        /// <summary>The storage's response did not confirm the options requested for the link.</summary>
        public const string LinkOptionsUnconfirmed = "ui.items.link.options.unconfirmed";
        /// <summary>Revokes the selected share link.</summary>
        public const string LinkRevoke = "ui.items.link.revoke";
        /// <summary>Asks for confirmation before revoking a share link.</summary>
        public const string LinkRevokeConfirm = "ui.items.link.revoke.confirm";
        /// <summary>The selected share link was revoked.</summary>
        public const string LinkRevoked = "ui.items.link.revoked";
        /// <summary>The selected link was changed or removed before it could be revoked.</summary>
        public const string LinkChanged = "ui.items.link.changed";

        /// <summary>Progress line of a quick operation. Arguments: items done, items in total.</summary>
        public const string QuickProgress = "ui.items.quick.progress";

        /// <summary>Line: the item being processed. Argument: item name.</summary>
        public const string QuickCurrent = "ui.items.quick.current";

        /// <summary>Question of a quick operation when the target name is taken. Argument: item name.</summary>
        public const string QuickConflictText = "ui.items.quick.conflict.text";

        /// <summary>Check box of the conflict question.</summary>
        public const string QuickConflictApplyToAll = "ui.items.quick.conflict.apply.to.all";

        /// <summary>Confirmation before a quick delete. Argument: number of items.</summary>
        public const string QuickDeleteConfirm = "ui.items.quick.delete.confirm";

        internal static IReadOnlyList<string> All { get; } =
        [
            TrashColumnName, TrashColumnLocation, TrashColumnDeleted, TrashColumnSize, TrashRestore, TrashRestoreToFolder, TrashEmpty,
            TrashEmptyConfirm, TrashDeleteConfirm, RevisionsColumnModified, RevisionsColumnAuthor,
            RevisionsColumnSize, RevisionsColumnName, RevisionsColumnId, RevisionsColumnETag, RevisionsColumnComment,
            RevisionsColumnState, RevisionsCurrent, RevisionsDeleted, RevisionsPinned, RevisionsDeleteEarlier,
            RevisionsDeleteEarlierConfirm, RevisionsRestore, RevisionsSaveAs, RevisionsEmpty,
            ObjectRetentionTitle, ObjectRetentionPeriod, ObjectRetentionMode, ObjectRetentionUntil,
            ObjectRetentionEventHold, ObjectRetentionEventHoldDays, ObjectRetentionEventHoldYears,
            ObjectRetentionLegalHold, ObjectRetentionGovernance, ObjectRetentionCompliance,
            ObjectRetentionYes, ObjectRetentionNo, ObjectRetentionNotConfigured, ObjectRetentionUnsupported,
            ObjectRetentionAccessDenied, ObjectRetentionUnknown, LinkTitle,
            LinkCreated, LinkCopied, LinkCopyFailed, LinkOptions, LinkManage, LinkAudience, LinkAudienceAnyone,
            LinkAudienceOrganization, LinkAudienceExisting, LinkRole, LinkRoleView, LinkRoleEdit, LinkValidHours,
            LinkOptionsNote, LinkOptionsUnconfirmed, LinkRevoke, LinkRevokeConfirm, LinkRevoked, LinkChanged,
            QuickProgress, QuickCurrent, QuickConflictText,
            QuickConflictApplyToAll, QuickDeleteConfirm,
        ];
    }

    /// <summary>The File Explorer integration: messages of the context-menu extension and of its small windows.</summary>
    public static class Explorer
    {
        /// <summary>Message after an item command in which some items failed. Arguments: items processed, items in total, items failed, items skipped.</summary>
        public const string OperationSummary = "ui.explorer.operation.summary";

        /// <summary>Message for a command that failed. Argument: reason.</summary>
        public const string Failed = "ui.explorer.failed";

        /// <summary>Message when the drive of the items does not answer at all.</summary>
        public const string Unreachable = "ui.explorer.unreachable";

        /// <summary>Message when the drive of the items did not answer in time.</summary>
        public const string TimedOut = "ui.explorer.timed.out";

        /// <summary>Message when the connection to the drive broke off during a command.</summary>
        public const string Broken = "ui.explorer.broken";

        /// <summary>Message when the storage has no web address for the item whose link was asked for.</summary>
        public const string LinkNone = "ui.explorer.link.none";

        /// <summary>Title of the folder dialog that asks where to copy the items to.</summary>
        public const string ChooseFolder = "ui.explorer.choose.folder";

        /// <summary>Confirmation in the version window before the selected version is deleted.</summary>
        public const string RevisionsConfirmDelete = "ui.explorer.revisions.confirm.delete";

        internal static IReadOnlyList<string> All { get; } =
        [
            OperationSummary, Failed, Unreachable, TimedOut, Broken, LinkNone, ChooseFolder, RevisionsConfirmDelete,
        ];
    }

    /// <summary>The console of the engine executable (Drivio.Host): help, version and the File Explorer maintenance commands.</summary>
    public static class Host
    {
        /// <summary>First line of the help of the engine executable: the product and its version. Argument: version.</summary>
        public const string HelpTitle = "ui.host.help.title";

        /// <summary>Second line of the help of the engine executable: what the executable is.</summary>
        public const string HelpSummary = "ui.host.help.summary";

        /// <summary>Line after the command-line errors of the engine executable: points to --help.</summary>
        public const string HelpHint = "ui.host.help.hint";

        /// <summary>The answer of the engine executable to --version. Arguments: product version, protocol version.</summary>
        public const string Version = "ui.host.version";

        /// <summary>With --verbose: where the File Explorer extension is looked for. Argument: path.</summary>
        public const string ShellExtensionPath = "ui.host.shell.path";

        /// <summary>The File Explorer extension is not installed. Argument: path looked at.</summary>
        public const string ShellMissing = "ui.host.shell.missing";

        /// <summary>The file found is not the File Explorer extension of the product. Argument: path.</summary>
        public const string ShellNotAnExtension = "ui.host.shell.not.extension";

        /// <summary>Registering the File Explorer integration failed. Argument: error code (HRESULT, hexadecimal).</summary>
        public const string ShellRegisterFailed = "ui.host.shell.register.failed";

        /// <summary>Removing the registration of the File Explorer integration failed. Argument: error code (HRESULT, hexadecimal).</summary>
        public const string ShellUnregisterFailed = "ui.host.shell.unregister.failed";

        /// <summary>The File Explorer integration was registered for the current Windows user.</summary>
        public const string ShellRegistered = "ui.host.shell.registered";

        /// <summary>The registration of the File Explorer integration was removed for the current Windows user.</summary>
        public const string ShellUnregistered = "ui.host.shell.unregistered";

        /// <summary>The Windows 11 context menu package was registered for the current Windows user.</summary>
        public const string ShellModernRegistered = "ui.host.shell.modern.registered";

        /// <summary>The Windows 11 menu was unavailable; the classic menu remains. Argument: HRESULT.</summary>
        public const string ShellModernFallback = "ui.host.shell.modern.fallback";

        /// <summary>The Windows 11 context menu package was removed for the current Windows user.</summary>
        public const string ShellModernUnregistered = "ui.host.shell.modern.unregistered";

        /// <summary>Removing the Windows 11 context menu package failed. Argument: HRESULT.</summary>
        public const string ShellModernUnregisterFailed = "ui.host.shell.modern.unregister.failed";

        /// <summary>The help line of --unregister-shell, which removes the File Explorer integration and the start-up entry.</summary>
        public const string UnregisterShellHelp = "ui.host.switch.unregister.shell";

        /// <summary>--unregister-shell removed the start-up entry of the current Windows user.</summary>
        public const string AutostartRemoved = "ui.host.autostart.removed";

        /// <summary>--unregister-shell found no start-up entry of the current Windows user to remove.</summary>
        public const string AutostartNone = "ui.host.autostart.none";

        /// <summary>--unregister-shell could not remove the start-up entry of the current Windows user. Argument: reason (system message).</summary>
        public const string AutostartFailed = "ui.host.autostart.failed";

        internal static IReadOnlyList<string> All { get; } =
        [
            HelpTitle, HelpSummary, HelpHint, Version, ShellExtensionPath, ShellMissing,
            ShellNotAnExtension, ShellRegisterFailed, ShellUnregisterFailed, ShellRegistered, ShellUnregistered,
            ShellModernRegistered, ShellModernFallback, ShellModernUnregistered, ShellModernUnregisterFailed,
            UnregisterShellHelp, AutostartRemoved, AutostartNone, AutostartFailed,
        ];
    }

    /// <summary>Patterns for sizes, speeds and percentages. The number is formatted for the language before it is inserted.</summary>
    public static class Unit
    {
        /// <summary>A size in bytes. Argument: number.</summary>
        public const string Bytes = "ui.unit.bytes";

        /// <summary>A size in kilobytes (1,024 bytes). Argument: number.</summary>
        public const string Kilobytes = "ui.unit.kilobytes";

        /// <summary>A size in megabytes. Argument: number.</summary>
        public const string Megabytes = "ui.unit.megabytes";

        /// <summary>A size in gigabytes. Argument: number.</summary>
        public const string Gigabytes = "ui.unit.gigabytes";

        /// <summary>A size in terabytes. Argument: number.</summary>
        public const string Terabytes = "ui.unit.terabytes";

        /// <summary>A size in petabytes. Argument: number.</summary>
        public const string Petabytes = "ui.unit.petabytes";

        /// <summary>A speed: a size per second. Argument: size text.</summary>
        public const string PerSecond = "ui.unit.per.second";

        /// <summary>A percentage. Argument: number.</summary>
        public const string Percent = "ui.unit.percent";

        internal static IReadOnlyList<string> All { get; } =
        [
            Bytes, Kilobytes, Megabytes, Gigabytes, Terabytes, Petabytes, PerSecond, Percent,
        ];
    }

    /// <summary>Patterns for a length of time, as used for remaining times and waiting times.</summary>
    public static class Time
    {
        /// <summary>Less than one second.</summary>
        public const string Now = "ui.time.now";

        /// <summary>Seconds. Argument: seconds.</summary>
        public const string Seconds = "ui.time.seconds";

        /// <summary>Whole minutes. Argument: minutes.</summary>
        public const string Minutes = "ui.time.minutes";

        /// <summary>Minutes and seconds. Arguments: minutes, seconds.</summary>
        public const string MinutesSeconds = "ui.time.minutes.seconds";

        /// <summary>Whole hours. Argument: hours.</summary>
        public const string Hours = "ui.time.hours";

        /// <summary>Hours and minutes. Arguments: hours, minutes.</summary>
        public const string HoursMinutes = "ui.time.hours.minutes";

        /// <summary>Whole days. Argument: days.</summary>
        public const string Days = "ui.time.days";

        /// <summary>Days and hours. Arguments: days, hours.</summary>
        public const string DaysHours = "ui.time.days.hours";

        internal static IReadOnlyList<string> All { get; } =
        [
            Now, Seconds, Minutes, MinutesSeconds, Hours, HoursMinutes, Days, DaysHours,
        ];
    }

    /// <summary>Names of the operations a notification can name in its "operation" value.</summary>
    public static class Operation
    {
        /// <summary>Operation: quick copy.</summary>
        public const string Copy = "ui.operation.copy";

        /// <summary>Operation: quick move.</summary>
        public const string Move = "ui.operation.move";

        /// <summary>Operation: quick delete.</summary>
        public const string Delete = "ui.operation.delete";

        /// <summary>Operation: lock a file in the storage.</summary>
        public const string Lock = "ui.operation.lock";

        /// <summary>Operation: release a lock.</summary>
        public const string Unlock = "ui.operation.unlock";

        /// <summary>Operation: check a file out.</summary>
        public const string CheckOut = "ui.operation.check.out";

        /// <summary>Operation: check a file in.</summary>
        public const string CheckIn = "ui.operation.check.in";

        /// <summary>Operation: undo a check-out.</summary>
        public const string UndoCheckOut = "ui.operation.undo.check.out";

        /// <summary>Operation whose name this version does not know.</summary>
        public const string Unknown = "ui.operation.unknown";

        internal static IReadOnlyList<string> All { get; } =
        [
            Copy, Move, Delete, Lock, Unlock, CheckOut, CheckIn, UndoCheckOut, Unknown,
        ];
    }

    /// <summary>Problems found in a user-supplied language file, shown as a list in the settings.</summary>
    public static class LanguageFile
    {
        /// <summary>Title of the problem list.</summary>
        public const string ProblemsTitle = "ui.languagefile.problems.title";

        /// <summary>Result line after a language file was loaded. Arguments: number of texts, file name.</summary>
        public const string Loaded = "ui.languagefile.loaded";

        /// <summary>Problem: the file is missing.</summary>
        public const string ProblemNotFound = "ui.languagefile.problem.not.found";

        /// <summary>Problem: the file cannot be read (access rights, in use).</summary>
        public const string ProblemUnreadable = "ui.languagefile.problem.unreadable";

        /// <summary>Problem: the file exceeds the size limit. Argument: size limit.</summary>
        public const string ProblemTooLarge = "ui.languagefile.problem.too.large";

        /// <summary>Problem: the file cannot be parsed. Arguments: line number, position in the line.</summary>
        public const string ProblemNotJson = "ui.languagefile.problem.not.json";

        /// <summary>Problem: the top level of the file is not an object.</summary>
        public const string ProblemRootNotObject = "ui.languagefile.problem.root.not.object";

        /// <summary>Problem: no culture is named.</summary>
        public const string ProblemCultureMissing = "ui.languagefile.problem.culture.missing";

        /// <summary>Problem: the culture name is malformed or unknown. Argument: culture name as written.</summary>
        public const string ProblemCultureInvalid = "ui.languagefile.problem.culture.invalid";

        /// <summary>Problem: the display name is not a string.</summary>
        public const string ProblemDisplayNameInvalid = "ui.languagefile.problem.display.name.invalid";

        /// <summary>Problem: the file has no map of texts.</summary>
        public const string ProblemStringsMissing = "ui.languagefile.problem.strings.missing";

        /// <summary>Problem: the product has no text with this key. Argument: key.</summary>
        public const string ProblemUnknownKey = "ui.languagefile.problem.unknown.key";

        /// <summary>Problem: a key is repeated. Argument: key.</summary>
        public const string ProblemDuplicateKey = "ui.languagefile.problem.duplicate.key";

        /// <summary>Problem: the value of a key is not a string. Argument: key.</summary>
        public const string ProblemNotText = "ui.languagefile.problem.not.text";

        /// <summary>Problem: the text of a key is empty. Argument: key.</summary>
        public const string ProblemEmptyText = "ui.languagefile.problem.empty.text";

        /// <summary>Problem: a text refers to a value that is not passed to it. Arguments: key, placeholder as written.</summary>
        public const string ProblemUnknownPlaceholder = "ui.languagefile.problem.unknown.placeholder";

        /// <summary>Problem: a text has an unmatched or malformed brace. Argument: key.</summary>
        public const string ProblemMalformedPlaceholder = "ui.languagefile.problem.malformed.placeholder";

        internal static IReadOnlyList<string> All { get; } =
        [
            ProblemsTitle, Loaded, ProblemNotFound, ProblemUnreadable, ProblemTooLarge, ProblemNotJson,
            ProblemRootNotObject, ProblemCultureMissing, ProblemCultureInvalid, ProblemDisplayNameInvalid,
            ProblemStringsMissing, ProblemUnknownKey, ProblemDuplicateKey, ProblemNotText, ProblemEmptyText,
            ProblemUnknownPlaceholder, ProblemMalformedPlaceholder,
        ];
    }

    /// <summary>Names read by screen readers for elements without visible text.</summary>
    public static class Accessibility
    {
        /// <summary>Accessible name of the drive list.</summary>
        public const string DriveList = "ui.a11y.drive.list";

        /// <summary>Accessible name of the gallery of storage tiles.</summary>
        public const string StorageGallery = "ui.a11y.storage.gallery";

        /// <summary>Accessible name of a capacity bar. Argument: percentage used.</summary>
        public const string Capacity = "ui.a11y.capacity";

        /// <summary>Appended to the accessible name of a required field.</summary>
        public const string Required = "ui.a11y.required";

        /// <summary>Accessible name of a busy indicator.</summary>
        public const string Busy = "ui.a11y.busy";

        internal static IReadOnlyList<string> All { get; } =
        [
            DriveList, StorageGallery, Capacity, Required, Busy,
        ];
    }
}
