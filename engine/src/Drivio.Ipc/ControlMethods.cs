using Drivio.Core.Capabilities;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Core.Storage;
using Drivio.Core.Transfer;
using Drivio.Ipc.Messages;

namespace Drivio.Ipc;

/// <summary>
/// The complete method table of the control channel: one entry for every member of the engine surface
/// (<see cref="IDrivioEngine"/>) that is a call, each with the types of its request and response payloads.
/// </summary>
/// <remarks>
/// <para><b>Reading the table.</b> The name of an entry is what the envelope's <c>method</c> member carries.
/// <see cref="IpcMethod.Member"/> names the interface member it stands for; the member's documentation is
/// the documentation of the method: its preconditions, its outcomes, its errors. A method whose engine
/// member takes exactly one record that may not be <see langword="null"/> uses that record as its request
/// payload (for example <see cref="DriveDraft"/> for the draft methods and <see cref="AppSettings"/> for
/// <see cref="UpdateSettings"/>); other parameter lists are wrapped in a record of
/// <c>Drivio.Ipc.Messages</c>. The same holds for responses. Three cases are wrapped although they look like
/// one record: a record that may be <see langword="null"/> (a payload is always a JSON object), a bare value
/// or list (identifier, string, list of records), and the hello, which adds the protocol name and version
/// to the client's description.</para>
/// <para><b>Earlier payload forms.</b> The first builds of protocol version 1 wrapped the draft and the
/// settings document in an object of one member (<c>{"draft": {...}}</c>, <c>{"settings": {...}}</c>). A
/// receiver still accepts that form (<see cref="IpcSerializer.FromPayload{T}"/>); senders use the record
/// itself.</para>
/// <para><b>Snapshot properties</b> of the engine surface (<c>Status</c>, <c>Current</c>,
/// <c>Presentation</c>, <c>SaveStatus</c>) have no method: a client keeps them from the matching
/// <c>get</c> method and the change events. <see cref="ICacheMaintenance.Settings"/> is derived on the
/// client from the settings document and the engine's paths.</para>
/// <para><b>Progress and cancellation.</b> Members with an <see cref="IProgress{T}"/> parameter report
/// through the event named in <see cref="IpcMethod.Progress"/>; a member's cancellation token is the
/// <c>cancel</c> message for the request's id.</para>
/// <para><b>Secrets.</b> Entries with <see cref="IpcMethodTraits.CarriesSecrets"/> are the only ones whose
/// payloads may contain secret values, and only in the request. See <see cref="IpcSecretPolicy"/>.</para>
/// </remarks>
public static class ControlMethods
{
    private const IpcMethodTraits Read = IpcMethodTraits.ReadOnly;
    private const IpcMethodTraits Long = IpcMethodTraits.LongRunning;
    private const IpcMethodTraits Secret = IpcMethodTraits.CarriesSecrets;

    private static readonly List<IpcMethod> Registry = [];

    // ------------------------------------------------------------------ engine (IEngineLifetime)

    /// <summary><c>engine.hello</c>: the handshake. The first message of every connection.</summary>
    public static IpcMethod<HelloRequest, EngineHandshake> Hello { get; } = Define<HelloRequest, EngineHandshake>(
        "engine.hello", "IEngineLifetime.AttachAsync",
        traits: IpcMethodTraits.Handshake | IpcMethodTraits.AllowedWhileShuttingDown, timeout: IpcProtocol.HandshakeTimeout);

    /// <summary><c>engine.status</c>: reads the engine's status.</summary>
    public static IpcMethod<EmptyRequest, EngineStatus> GetStatus { get; } = Define<EmptyRequest, EngineStatus>(
        "engine.status", "IEngineLifetime.GetStatusAsync", traits: Read | IpcMethodTraits.AllowedWhileShuttingDown);

    /// <summary><c>engine.wait.started</c>: waits until the start checks have finished.</summary>
    public static IpcMethod<WaitStartedRequest, EngineStatus> WaitUntilStarted { get; } = Define<WaitStartedRequest, EngineStatus>(
        "engine.wait.started", "IEngineLifetime.WaitUntilStartedAsync", traits: Read | Long);

    /// <summary><c>engine.facts.refresh</c>: gathers the machine facts again.</summary>
    public static IpcMethod<EmptyRequest, MachineFacts> RefreshMachineFacts { get; } = Define<EmptyRequest, MachineFacts>(
        "engine.facts.refresh", "IEngineLifetime.RefreshMachineFactsAsync", traits: Long);

    /// <summary><c>engine.shutdown</c>: stops the engine. Progress: <see cref="ControlEvents.ShutdownProgress"/>.</summary>
    public static IpcMethod<ShutdownEngineRequest, ShutdownResult> Shutdown { get; } = Define<ShutdownEngineRequest, ShutdownResult>(
        "engine.shutdown", "IEngineLifetime.ShutdownAsync", GuardedOperation.Exit,
        Long | IpcMethodTraits.AllowedWhileShuttingDown | IpcMethodTraits.AllowedAfterRefusedHello, ControlEvents.ShutdownProgress);

    /// <summary><c>engine.diagnostics</c>: gathers diagnostic information.</summary>
    public static IpcMethod<DiagnosticsRequest, EngineDiagnostics> GetDiagnostics { get; } = Define<DiagnosticsRequest, EngineDiagnostics>(
        "engine.diagnostics", "IEngineLifetime.GetDiagnosticsAsync", traits: Read | IpcMethodTraits.AllowedWhileShuttingDown);

    /// <summary><c>engine.ping</c>: asks the engine whether it is alive.</summary>
    public static IpcMethod<EmptyRequest, EnginePing> Ping { get; } = Define<EmptyRequest, EnginePing>(
        "engine.ping", "IEngineLifetime.PingAsync", traits: Read | IpcMethodTraits.AllowedWhileShuttingDown,
        timeout: TimeSpan.FromSeconds(10));

    /// <summary><c>events.subscribe</c>: chooses the unsolicited events this connection receives. A method of the channel itself.</summary>
    public static IpcMethod<SubscribeEventsRequest, SubscribeEventsResponse> SubscribeEvents { get; } =
        Define<SubscribeEventsRequest, SubscribeEventsResponse>("events.subscribe", string.Empty);

    // ------------------------------------------------------------------ drives (IDriveManager)

    /// <summary><c>drives.list</c>: every drive with its live state.</summary>
    public static IpcMethod<EmptyRequest, DriveListResponse> GetDrives { get; } = Define<EmptyRequest, DriveListResponse>(
        "drives.list", "IDriveManager.GetDrivesAsync", GuardedOperation.ViewDrives, Read);

    /// <summary><c>drives.get</c>: one drive with its live state.</summary>
    public static IpcMethod<DriveRequest, DriveResponse> GetDrive { get; } = Define<DriveRequest, DriveResponse>(
        "drives.get", "IDriveManager.GetDriveAsync", GuardedOperation.ViewDrives, Read);

    /// <summary><c>drives.add</c>: stores a new drive, optionally connecting it.</summary>
    public static IpcMethod<AddDriveRequest, DriveOperationResult> AddDrive { get; } = Define<AddDriveRequest, DriveOperationResult>(
        "drives.add", "IDriveManager.AddAsync", GuardedOperation.AddDrive, Secret | Long);

    /// <summary><c>drives.update</c>: replaces a stored drive's definition and changes its secrets.</summary>
    public static IpcMethod<UpdateDriveRequest, DriveOperationResult> UpdateDrive { get; } = Define<UpdateDriveRequest, DriveOperationResult>(
        "drives.update", "IDriveManager.UpdateAsync", GuardedOperation.EditDrive, Secret | Long);

    /// <summary><c>drives.remove</c>: removes a drive.</summary>
    public static IpcMethod<RemoveDriveRequest, DriveOperationResult> RemoveDrive { get; } = Define<RemoveDriveRequest, DriveOperationResult>(
        "drives.remove", "IDriveManager.RemoveAsync", GuardedOperation.RemoveDrive, Long);

    /// <summary><c>drives.remove.all</c>: removes every drive.</summary>
    public static IpcMethod<RemoveAllDrivesRequest, DriveBatchResult> RemoveAllDrives { get; } = Define<RemoveAllDrivesRequest, DriveBatchResult>(
        "drives.remove.all", "IDriveManager.RemoveAllAsync", GuardedOperation.RemoveDrive, Long);

    /// <summary><c>drives.reorder</c>: applies a new manual list order.</summary>
    public static IpcMethod<ReorderDrivesRequest, EngineResult> ReorderDrives { get; } = Define<ReorderDrivesRequest, EngineResult>(
        "drives.reorder", "IDriveManager.ReorderAsync", GuardedOperation.EditDrive);

    /// <summary><c>drives.connect</c>: connects a drive.</summary>
    public static IpcMethod<ConnectDriveRequest, DriveOperationResult> ConnectDrive { get; } = Define<ConnectDriveRequest, DriveOperationResult>(
        "drives.connect", "IDriveManager.ConnectAsync", GuardedOperation.ConnectDrive, Secret | Long);

    /// <summary><c>drives.disconnect</c>: disconnects a drive.</summary>
    public static IpcMethod<DisconnectDriveRequest, DriveOperationResult> DisconnectDrive { get; } = Define<DisconnectDriveRequest, DriveOperationResult>(
        "drives.disconnect", "IDriveManager.DisconnectAsync", GuardedOperation.DisconnectDrive, Long);

    /// <summary><c>drives.disconnect.all</c>: disconnects every connected drive.</summary>
    public static IpcMethod<DisconnectAllDrivesRequest, DriveBatchResult> DisconnectAllDrives { get; } =
        Define<DisconnectAllDrivesRequest, DriveBatchResult>(
            "drives.disconnect.all", "IDriveManager.DisconnectAllAsync", GuardedOperation.DisconnectDrive, Long);

    /// <summary><c>drives.can.disconnect</c>: tells which programs have files open and what is not uploaded yet.</summary>
    public static IpcMethod<CanDisconnectRequest, DisconnectCheck> CanDisconnect { get; } = Define<CanDisconnectRequest, DisconnectCheck>(
        "drives.can.disconnect", "IDriveManager.CanDisconnectAsync", GuardedOperation.ViewDrives, Read);

    /// <summary><c>drives.cancel</c>: cancels what is running on a drive.</summary>
    public static IpcMethod<DriveRequest, EngineResult> CancelDrive { get; } = Define<DriveRequest, EngineResult>(
        "drives.cancel", "IDriveManager.CancelAsync", GuardedOperation.ConnectDrive);

    /// <summary><c>drives.sign.in</c>: signs in to a stored drive's storage again and connects it.</summary>
    public static IpcMethod<ConnectDriveRequest, DriveOperationResult> SignInDrive { get; } = Define<ConnectDriveRequest, DriveOperationResult>(
        "drives.sign.in", "IDriveManager.SignInAsync", GuardedOperation.ConnectDrive, Secret | Long);

    /// <summary><c>drives.validate</c>: validates a draft with everything the engine knows.</summary>
    public static IpcMethod<DriveDraft, DriveValidationReport> ValidateDraft { get; } = Define<DriveDraft, DriveValidationReport>(
        "drives.validate", "IDriveManager.ValidateAsync", GuardedOperation.EditDrive, Secret | Read);

    /// <summary><c>drives.test</c>: tries a draft against its storage without storing or mounting anything.</summary>
    public static IpcMethod<DriveDraft, DriveTestResult> TestDraft { get; } = Define<DriveDraft, DriveTestResult>(
        "drives.test", "IDriveManager.TestAsync", GuardedOperation.EditDrive, Secret | Long);

    /// <summary><c>drives.letters</c>: the drive letters with what holds each of them.</summary>
    public static IpcMethod<DriveLettersRequest, DriveLettersResponse> GetDriveLetters { get; } = Define<DriveLettersRequest, DriveLettersResponse>(
        "drives.letters", "IDriveManager.GetDriveLettersAsync", GuardedOperation.ViewDrives, Read);

    /// <summary><c>drives.open</c>: opens a mounted drive in the file manager.</summary>
    public static IpcMethod<OpenDriveRequest, EngineResult> OpenDrive { get; } = Define<OpenDriveRequest, EngineResult>(
        "drives.open", "IDriveManager.OpenInFileManagerAsync", GuardedOperation.OpenInFileManager);

    /// <summary><c>drives.authorize</c>: runs the interactive sign-in of a draft's storage kind.</summary>
    public static IpcMethod<DriveDraft, DriveAuthorizationResult> AuthorizeDraft { get; } = Define<DriveDraft, DriveAuthorizationResult>(
        "drives.authorize", "IDriveManager.AuthorizeAsync", GuardedOperation.EditDrive, Secret | Long);

    /// <summary><c>drives.authorization.state</c>: tells whether a draft can connect without the user.</summary>
    public static IpcMethod<DriveDraft, DriveAuthorizationInfo> GetAuthorizationState { get; } = Define<DriveDraft, DriveAuthorizationInfo>(
        "drives.authorization.state", "IDriveManager.GetAuthorizationStateAsync", GuardedOperation.EditDrive, Secret | Read);

    /// <summary><c>drives.draft.discard</c>: removes what form steps stored for a draft that was never added.</summary>
    public static IpcMethod<DriveRequest, EngineResult> DiscardDraft { get; } = Define<DriveRequest, EngineResult>(
        "drives.draft.discard", "IDriveManager.DiscardDraftAsync");

    /// <summary><c>drives.choices.list</c>: loads the entries of a remote-choice field. Progress: <see cref="ControlEvents.ChoicesProgress"/>.</summary>
    public static IpcMethod<ListChoicesRequest, EngineResult<RemoteChoiceList>> ListChoices { get; } =
        Define<ListChoicesRequest, EngineResult<RemoteChoiceList>>(
            "drives.choices.list", "IDriveManager.ListChoicesAsync", GuardedOperation.EditDrive, Secret | Long | Read,
            ControlEvents.ChoicesProgress);

    /// <summary><c>drives.folders.browse</c>: lists the sub-folders of a remote folder.</summary>
    public static IpcMethod<BrowseFoldersRequest, EngineResult<RemoteFolderPage>> BrowseFolders { get; } =
        Define<BrowseFoldersRequest, EngineResult<RemoteFolderPage>>(
            "drives.folders.browse", "IDriveManager.BrowseFoldersAsync", GuardedOperation.EditDrive, Secret | Long | Read);

    /// <summary><c>drives.folders.resolve</c>: turns a pasted folder link into a folder reference.</summary>
    public static IpcMethod<ResolveFolderLinkRequest, EngineResult<RemoteFolderLink>> ResolveFolderLink { get; } =
        Define<ResolveFolderLinkRequest, EngineResult<RemoteFolderLink>>(
            "drives.folders.resolve", "IDriveManager.ResolveFolderLinkAsync", GuardedOperation.EditDrive, Secret | Long | Read);

    /// <summary><c>drives.space.refresh</c>: reads the capacity figures of a connected drive now.</summary>
    public static IpcMethod<DriveRequest, EngineResult<SpaceInfo>> RefreshSpace { get; } = Define<DriveRequest, EngineResult<SpaceInfo>>(
        "drives.space.refresh", "IDriveManager.RefreshSpaceAsync", GuardedOperation.ViewDrives, Long);

    /// <summary><c>drives.secrets.keys</c>: tells which secrets are stored for a drive, by key.</summary>
    public static IpcMethod<DriveRequest, SecretKeysResponse> GetDriveSecretKeys { get; } = Define<DriveRequest, SecretKeysResponse>(
        "drives.secrets.keys", "IDriveManager.GetStoredSecretKeysAsync", GuardedOperation.EditDrive, Read);

    // ------------------------------------------------------------------ settings (IEngineSettingsService)

    /// <summary><c>settings.get</c>: reads the settings in force.</summary>
    public static IpcMethod<EmptyRequest, AppSettings> GetSettings { get; } = Define<EmptyRequest, AppSettings>(
        "settings.get", "IEngineSettingsService.GetAsync", GuardedOperation.ViewSettings, Read);

    /// <summary><c>settings.update</c>: replaces the settings document.</summary>
    public static IpcMethod<AppSettings, SettingsUpdateResult> UpdateSettings { get; } = Define<AppSettings, SettingsUpdateResult>(
        "settings.update", "ISettingsService.UpdateAsync", GuardedOperation.ChangeSettings);

    /// <summary><c>settings.sections.update</c>: replaces some sections of the settings.</summary>
    public static IpcMethod<UpdateSettingsSectionsRequest, SettingsUpdateResult> UpdateSettingsSections { get; } =
        Define<UpdateSettingsSectionsRequest, SettingsUpdateResult>(
            "settings.sections.update", "IEngineSettingsService.UpdateSectionsAsync", GuardedOperation.ChangeSettings);

    /// <summary><c>settings.sections.reset</c>: sets sections back to their defaults.</summary>
    public static IpcMethod<ResetSettingsSectionsRequest, SettingsUpdateResult> ResetSettingsSections { get; } =
        Define<ResetSettingsSectionsRequest, SettingsUpdateResult>(
            "settings.sections.reset", "IEngineSettingsService.ResetSectionsAsync", GuardedOperation.ChangeSettings);

    /// <summary><c>settings.secret.set</c>: stores or removes one application-level secret.</summary>
    public static IpcMethod<SetApplicationSecretRequest, SettingsOutcomeResponse> SetApplicationSecret { get; } =
        Define<SetApplicationSecretRequest, SettingsOutcomeResponse>(
            "settings.secret.set", "ISettingsService.SetSecretAsync", GuardedOperation.ChangeSettings, Secret);

    /// <summary><c>settings.secret.keys</c>: tells which application-level secrets are stored, by key.</summary>
    public static IpcMethod<EmptyRequest, SecretKeysResponse> GetApplicationSecretKeys { get; } = Define<EmptyRequest, SecretKeysResponse>(
        "settings.secret.keys", "ISettingsService.GetStoredSecretKeysAsync", GuardedOperation.ViewSettings, Read);

    /// <summary><c>settings.proxy.system</c>: reads the proxy Windows is configured with.</summary>
    public static IpcMethod<EmptyRequest, SystemProxyResponse> ReadSystemProxy { get; } = Define<EmptyRequest, SystemProxyResponse>(
        "settings.proxy.system", "ISettingsService.ReadSystemProxyAsync", GuardedOperation.ViewSettings, Read);

    /// <summary><c>settings.proxy.check</c>: tries to reach a proxy.</summary>
    public static IpcMethod<CheckProxyRequest, ProxyCheckResult> CheckProxy { get; } = Define<CheckProxyRequest, ProxyCheckResult>(
        "settings.proxy.check", "ISettingsService.CheckProxyAsync", GuardedOperation.ViewSettings, Secret | Long | Read);

    /// <summary><c>settings.browsers</c>: lists the browsers registered with Windows.</summary>
    public static IpcMethod<EmptyRequest, InstalledBrowsersResponse> GetInstalledBrowsers { get; } = Define<EmptyRequest, InstalledBrowsersResponse>(
        "settings.browsers", "ISettingsService.GetInstalledBrowsersAsync", GuardedOperation.ViewSettings, Read);

    /// <summary><c>settings.autostart.state</c>: reports the effective start-up state.</summary>
    public static IpcMethod<EmptyRequest, AutostartStateResponse> GetAutostartState { get; } = Define<EmptyRequest, AutostartStateResponse>(
        "settings.autostart.state", "ISettingsService.GetAutostartStateAsync", GuardedOperation.ViewSettings, Read);

    /// <summary><c>settings.presentation</c>: reads the language and font in force. A method of the channel: the engine member is the snapshot property.</summary>
    public static IpcMethod<EmptyRequest, PresentationSettings> GetPresentation { get; } = Define<EmptyRequest, PresentationSettings>(
        "settings.presentation", "IEngineSettingsService.Presentation", traits: Read);

    /// <summary><c>settings.languages</c>: lists the interface languages that can be selected.</summary>
    public static IpcMethod<EmptyRequest, LanguagesResponse> GetLanguages { get; } = Define<EmptyRequest, LanguagesResponse>(
        "settings.languages", "IEngineSettingsService.GetLanguagesAsync", traits: Read);

    /// <summary><c>settings.language.apply</c>: selects the interface language and applies it to every client.</summary>
    public static IpcMethod<ApplyLanguageRequest, SettingsUpdateResult> ApplyLanguage { get; } = Define<ApplyLanguageRequest, SettingsUpdateResult>(
        "settings.language.apply", "IEngineSettingsService.ApplyLanguageAsync", GuardedOperation.ChangeSettings);

    /// <summary><c>settings.language.file.apply</c>: sets or clears the user-supplied language file.</summary>
    public static IpcMethod<ApplyLanguageFileRequest, LanguageFileResult> ApplyLanguageFile { get; } = Define<ApplyLanguageFileRequest, LanguageFileResult>(
        "settings.language.file.apply", "IEngineSettingsService.ApplyLanguageFileAsync", GuardedOperation.ChangeSettings);

    /// <summary><c>settings.language.file.reload</c>: reads the configured language file again.</summary>
    public static IpcMethod<EmptyRequest, LanguageFileResult> ReloadLanguageFile { get; } = Define<EmptyRequest, LanguageFileResult>(
        "settings.language.file.reload", "IEngineSettingsService.ReloadLanguageFileAsync", GuardedOperation.ChangeSettings);

    /// <summary><c>settings.font.apply</c>: selects the interface font and applies it to every client.</summary>
    public static IpcMethod<ApplyFontRequest, SettingsUpdateResult> ApplyFont { get; } = Define<ApplyFontRequest, SettingsUpdateResult>(
        "settings.font.apply", "IEngineSettingsService.ApplyFontAsync", GuardedOperation.ChangeSettings);

    /// <summary><c>settings.update.check</c>: looks for a newer release now.</summary>
    public static IpcMethod<EmptyRequest, UpdateCheckResult> CheckForUpdate { get; } = Define<EmptyRequest, UpdateCheckResult>(
        "settings.update.check", "IEngineSettingsService.CheckForUpdateAsync", GuardedOperation.CheckForUpdate, Long);

    // ------------------------------------------------------------------ lock (IAppLockService)

    /// <summary><c>lock.status</c>: reads the lock status.</summary>
    public static IpcMethod<EmptyRequest, AppLockStatus> GetLockStatus { get; } = Define<EmptyRequest, AppLockStatus>(
        "lock.status", "IAppLockService.GetStatusAsync", traits: Read);

    /// <summary><c>lock.pin.set</c>: sets the first PIN.</summary>
    public static IpcMethod<SetPinRequest, PinChangeResult> SetPin { get; } = Define<SetPinRequest, PinChangeResult>(
        "lock.pin.set", "IAppLock.SetPinAsync", GuardedOperation.ChangePin, Secret);

    /// <summary><c>lock.pin.change</c>: replaces the PIN.</summary>
    public static IpcMethod<ChangePinRequest, PinChangeResult> ChangePin { get; } = Define<ChangePinRequest, PinChangeResult>(
        "lock.pin.change", "IAppLock.ChangePinAsync", GuardedOperation.ChangePin, Secret);

    /// <summary><c>lock.pin.remove</c>: removes the PIN.</summary>
    public static IpcMethod<RemovePinRequest, PinChangeResult> RemovePin { get; } = Define<RemovePinRequest, PinChangeResult>(
        "lock.pin.remove", "IAppLock.RemovePinAsync", GuardedOperation.ChangePin, Secret);

    /// <summary><c>lock.pin.verify</c>: checks a PIN without locking or unlocking.</summary>
    public static IpcMethod<VerifyPinRequest, PinVerificationResult> VerifyPin { get; } = Define<VerifyPinRequest, PinVerificationResult>(
        "lock.pin.verify", "IAppLock.VerifyPinAsync", traits: Secret);

    /// <summary><c>lock.engage</c>: locks the application.</summary>
    public static IpcMethod<LockApplicationRequest, AppLockResult> LockApplication { get; } = Define<LockApplicationRequest, AppLockResult>(
        "lock.engage", "IAppLock.LockAsync", traits: Long);

    /// <summary><c>lock.unlock</c>: tries to unlock the application with a PIN.</summary>
    public static IpcMethod<UnlockApplicationRequest, UnlockResult> UnlockApplication { get; } = Define<UnlockApplicationRequest, UnlockResult>(
        "lock.unlock", "IAppLock.UnlockAsync", traits: Secret);

    // ------------------------------------------------------------------ configuration transfer (IConfigTransferService)

    /// <summary><c>config.export</c>: writes the configuration into a bundle file.</summary>
    public static IpcMethod<ExportConfigurationRequest, ExportFileResult> ExportConfiguration { get; } =
        Define<ExportConfigurationRequest, ExportFileResult>(
            "config.export", "IConfigTransferService.ExportToFileAsync", GuardedOperation.ExportConfiguration, Secret | Long);

    /// <summary><c>config.inspect</c>: reads the header of a bundle file.</summary>
    public static IpcMethod<InspectConfigurationRequest, BundleInspection> InspectConfiguration { get; } =
        Define<InspectConfigurationRequest, BundleInspection>(
            "config.inspect", "IConfigTransferService.InspectFileAsync", GuardedOperation.ImportConfiguration, Read);

    /// <summary><c>config.import.preview</c>: works out what an import would do.</summary>
    public static IpcMethod<ImportConfigurationRequest, ImportReport> PreviewImport { get; } =
        Define<ImportConfigurationRequest, ImportReport>(
            "config.import.preview", "IConfigTransferService.PreviewImportAsync", GuardedOperation.ImportConfiguration, Secret | Long | Read);

    /// <summary><c>config.import</c>: imports a bundle file. Progress: <see cref="ControlEvents.ImportProgress"/>.</summary>
    public static IpcMethod<ImportConfigurationRequest, ImportReport> ImportConfiguration { get; } =
        Define<ImportConfigurationRequest, ImportReport>(
            "config.import", "IConfigTransferService.ImportFromFileAsync", GuardedOperation.ImportConfiguration, Secret | Long,
            ControlEvents.ImportProgress);

    // ------------------------------------------------------------------ activity (IActivityService)

    /// <summary><c>activity.subscribe</c>: starts a stream of <see cref="ControlEvents.ActivityBatch"/> events on this connection.</summary>
    public static IpcMethod<SubscribeActivityRequest, SubscribeActivityResponse> SubscribeActivity { get; } =
        Define<SubscribeActivityRequest, SubscribeActivityResponse>("activity.subscribe", "IActivityService.SubscribeAsync");

    /// <summary><c>activity.unsubscribe</c>: stops a stream; the disposal of the subscription. Subscriptions also end with the connection.</summary>
    public static IpcMethod<UnsubscribeActivityRequest, EngineResult> UnsubscribeActivity { get; } =
        Define<UnsubscribeActivityRequest, EngineResult>("activity.unsubscribe", "IActivityService.SubscribeAsync");

    /// <summary><c>activity.snapshots</c>: what is going on right now, once.</summary>
    public static IpcMethod<ActivityQuery, ActivitySnapshotsResponse> GetActivitySnapshots { get; } = Define<ActivityQuery, ActivitySnapshotsResponse>(
        "activity.snapshots", "IActivityService.GetSnapshotsAsync", GuardedOperation.ViewProcessMonitor, Read);

    /// <summary><c>activity.transfers</c>: the unfinished transfers.</summary>
    public static IpcMethod<ActivityQuery, TransfersResponse> GetTransfers { get; } = Define<ActivityQuery, TransfersResponse>(
        "activity.transfers", "IActivityService.GetTransfersAsync", traits: Read);

    /// <summary><c>activity.uploads</c>: the files with changes that are not uploaded yet.</summary>
    public static IpcMethod<ActivityQuery, PendingUploadsResponse> GetPendingUploads { get; } = Define<ActivityQuery, PendingUploadsResponse>(
        "activity.uploads", "IActivityService.GetPendingUploadsAsync", traits: Read);

    /// <summary><c>activity.transfer.cancel</c>: cancels a transfer.</summary>
    public static IpcMethod<CancelTransferRequest, ActivityActionResult> CancelTransfer { get; } = Define<CancelTransferRequest, ActivityActionResult>(
        "activity.transfer.cancel", "IActivityService.CancelTransferAsync", GuardedOperation.ManageCacheAndUploads);

    /// <summary><c>activity.upload.retry</c>: starts a new round of attempts for a pending upload.</summary>
    public static IpcMethod<RetryUploadRequest, ActivityActionResult> RetryUpload { get; } = Define<RetryUploadRequest, ActivityActionResult>(
        "activity.upload.retry", "IActivityService.RetryUploadAsync", GuardedOperation.ManageCacheAndUploads);

    /// <summary><c>activity.upload.retry.all</c>: starts a new round of attempts for every failed pending upload.</summary>
    public static IpcMethod<ActivityQuery, ActivityBatchResult> RetryAllUploads { get; } = Define<ActivityQuery, ActivityBatchResult>(
        "activity.upload.retry.all", "IActivityService.RetryAllUploadsAsync", GuardedOperation.ManageCacheAndUploads);

    /// <summary><c>activity.upload.discard</c>: throws the unsent changes of a pending upload away.</summary>
    public static IpcMethod<UploadRequest, ActivityActionResult> DiscardUpload { get; } = Define<UploadRequest, ActivityActionResult>(
        "activity.upload.discard", "IActivityService.DiscardUploadAsync", GuardedOperation.ManageCacheAndUploads);

    /// <summary><c>activity.upload.save.copy</c>: writes the staged content of a pending upload to a local file.</summary>
    public static IpcMethod<SaveUploadCopyRequest, ActivityActionResult> SaveUploadCopy { get; } = Define<SaveUploadCopyRequest, ActivityActionResult>(
        "activity.upload.save.copy", "IActivityService.SaveUploadCopyAsync", GuardedOperation.ManageCacheAndUploads, Long);

    /// <summary><c>activity.save.status</c>: reads the saving state.</summary>
    public static IpcMethod<EmptyRequest, SaveStatus> GetSaveStatus { get; } = Define<EmptyRequest, SaveStatus>(
        "activity.save.status", "IActivityService.GetSaveStatusAsync", traits: Read | IpcMethodTraits.AllowedWhileShuttingDown);

    /// <summary><c>activity.save.resolve</c>: ends the saving state by the user's decision.</summary>
    public static IpcMethod<ResolveSavingRequest, EngineResult> ResolveSaving { get; } = Define<ResolveSavingRequest, EngineResult>(
        "activity.save.resolve", "IActivityService.ResolveSavingAsync", GuardedOperation.Exit, IpcMethodTraits.AllowedWhileShuttingDown);

    // ------------------------------------------------------------------ notices (INotificationSource)

    /// <summary><c>notices.recent</c>: the notices the engine still keeps.</summary>
    public static IpcMethod<RecentNoticesRequest, NoticesResponse> GetRecentNotices { get; } = Define<RecentNoticesRequest, NoticesResponse>(
        "notices.recent", "INotificationSource.GetRecentAsync", traits: Read);

    /// <summary><c>notices.acknowledge</c>: marks a lasting condition as seen.</summary>
    public static IpcMethod<AcknowledgeNoticeRequest, EngineResult> AcknowledgeNotice { get; } = Define<AcknowledgeNoticeRequest, EngineResult>(
        "notices.acknowledge", "INotificationSource.AcknowledgeAsync");

    // ------------------------------------------------------------------ interactions (IInteractionBroker)

    /// <summary><c>interactions.register</c>: makes this connection an interaction handler; requests arrive as <see cref="ControlEvents.InteractionRequested"/>.</summary>
    public static IpcMethod<EmptyRequest, RegisterInteractionHandlerResponse> RegisterInteractionHandler { get; } =
        Define<EmptyRequest, RegisterInteractionHandlerResponse>("interactions.register", "IInteractionBroker.RegisterHandlerAsync");

    /// <summary><c>interactions.unregister</c>: stops handling; the disposal of the registration. A registration also ends with the connection.</summary>
    public static IpcMethod<UnregisterInteractionHandlerRequest, EngineResult> UnregisterInteractionHandler { get; } =
        Define<UnregisterInteractionHandlerRequest, EngineResult>("interactions.unregister", "IInteractionBroker.RegisterHandlerAsync");

    /// <summary><c>interactions.pending</c>: the interactions that have not ended.</summary>
    public static IpcMethod<EmptyRequest, PendingInteractionsResponse> GetPendingInteractions { get; } =
        Define<EmptyRequest, PendingInteractionsResponse>("interactions.pending", "IInteractionBroker.GetPendingAsync", traits: Read);

    /// <summary><c>interactions.respond</c>: the handler's answer to a <see cref="ControlEvents.InteractionRequested"/> event. Answers for an interaction that has ended are accepted and ignored.</summary>
    public static IpcMethod<InteractionResponse, EngineResult> RespondToInteraction { get; } = Define<InteractionResponse, EngineResult>(
        "interactions.respond", "IInteractionHandler", GuardedOperation.AnswerPrompt, Secret);

    /// <summary><c>interactions.cancel</c>: cancels an interaction on the user's behalf.</summary>
    public static IpcMethod<InteractionIdRequest, EngineResult> CancelInteraction { get; } = Define<InteractionIdRequest, EngineResult>(
        "interactions.cancel", "IInteractionBroker.CancelAsync");

    /// <summary><c>interactions.extend</c>: gives a waiting browser sign-in more time.</summary>
    public static IpcMethod<ExtendInteractionRequest, EngineResult<InteractionStatus>> ExtendInteraction { get; } =
        Define<ExtendInteractionRequest, EngineResult<InteractionStatus>>(
            "interactions.extend", "IInteractionBroker.ExtendAsync", GuardedOperation.AnswerPrompt);

    // ------------------------------------------------------------------ cache (ICacheMaintenance)

    /// <summary><c>cache.statistics</c>: gathers cache usage figures.</summary>
    public static IpcMethod<EmptyRequest, CacheStatistics> GetCacheStatistics { get; } = Define<EmptyRequest, CacheStatistics>(
        "cache.statistics", "ICacheMaintenance.GetStatisticsAsync", GuardedOperation.ManageCacheAndUploads, Read | Long);

    /// <summary><c>cache.files</c>: lists the cached files of one drive.</summary>
    public static IpcMethod<DriveRequest, CachedFilesResponse> ListCachedFiles { get; } = Define<DriveRequest, CachedFilesResponse>(
        "cache.files", "ICacheMaintenance.ListFilesAsync", GuardedOperation.ManageCacheAndUploads, Read | Long);

    /// <summary><c>cache.delete</c>: deletes cached content.</summary>
    public static IpcMethod<CacheDeleteRequest, CacheDeleteResult> DeleteCache { get; } = Define<CacheDeleteRequest, CacheDeleteResult>(
        "cache.delete", "ICacheMaintenance.DeleteAsync", GuardedOperation.ManageCacheAndUploads, Long);

    // ------------------------------------------------------------------ items (IDriveItemService)

    /// <summary><c>items.state</c>: the state of items and what the drive offers for them.</summary>
    public static IpcMethod<ItemStateRequest, ItemStateResult> GetItemState { get; } = DefineItem<ItemStateRequest, ItemStateResult>(
        "items.state", "IDriveItemService.GetStateAsync", Read | Long);

    /// <summary><c>items.menu</c>: composes the menu entries for a selection.</summary>
    public static IpcMethod<ItemMenuRequest, ItemMenuResult> GetItemMenu { get; } = DefineItem<ItemMenuRequest, ItemMenuResult>(
        "items.menu", "IDriveItemService.GetMenuAsync", Read | Long);

    /// <summary><c>items.operation</c>: carries out a quick copy, move, delete, download or upload. Progress: <see cref="ControlEvents.ItemProgress"/>.</summary>
    public static IpcMethod<ItemOperationRequest, ItemOperationResult> RunItemOperation { get; } = DefineItem<ItemOperationRequest, ItemOperationResult>(
        "items.operation", "IDriveItemService.RunOperationAsync", Long, ControlEvents.ItemProgress);

    /// <summary>Runs and cleans up a drive speed test.</summary>
    public static IpcMethod<DriveSpeedTestRequest, DriveSpeedTestResult> RunDriveSpeedTest { get; } =
        DefineItem<DriveSpeedTestRequest, DriveSpeedTestResult>(
            "items.speedtest.run", "IDriveItemService.RunSpeedTestAsync", Long, ControlEvents.DriveSpeedTestProgress);

    /// <summary>A separate method prevents older hosts from ignoring the folder and writing to the drive root.</summary>
    public static IpcMethod<DriveSpeedTestRequest, DriveSpeedTestResult> RunDriveFolderSpeedTest { get; } =
        DefineItem<DriveSpeedTestRequest, DriveSpeedTestResult>(
            "items.speedtest.folder.run", "IDriveItemService.RunSpeedTestAsync", Long, ControlEvents.DriveSpeedTestProgress);

    /// <summary>Selects the wire method for either a root or a folder test.</summary>
    public static IpcMethod<DriveSpeedTestRequest, DriveSpeedTestResult> SpeedTestMethod(DriveSpeedTestRequest request) =>
        request.FolderPath == "/" ? RunDriveSpeedTest : RunDriveFolderSpeedTest;

    /// <summary>Stops the transfers of a running speed test and lets it complete cleanup, even while locked.</summary>
    public static IpcMethod<DriveSpeedTestControlRequest, EngineResult> CancelDriveSpeedTest { get; } =
        Define<DriveSpeedTestControlRequest, EngineResult>("items.speedtest.cancel", "IDriveItemService.CancelSpeedTestAsync");

    /// <summary>Retries cleanup of the named speed test only.</summary>
    public static IpcMethod<DriveSpeedTestControlRequest, DriveSpeedTestResult> RetryDriveSpeedTestCleanup { get; } =
        DefineItem<DriveSpeedTestControlRequest, DriveSpeedTestResult>(
            "items.speedtest.cleanup", "IDriveItemService.RetrySpeedTestCleanupAsync", Long);

    /// <summary><c>items.refresh</c>: reads a folder's listing from the storage again.</summary>
    public static IpcMethod<PathRequest, EngineResult> RefreshFolder { get; } = DefineItem<PathRequest, EngineResult>(
        "items.refresh", "IDriveItemService.RefreshFolderAsync", Long);

    /// <summary><c>items.trash.list</c>: lists one page of a drive's trash.</summary>
    public static IpcMethod<TrashListRequest, EngineResult<TrashListing>> ListTrash { get; } = DefineItem<TrashListRequest, EngineResult<TrashListing>>(
        "items.trash.list", "IDriveItemService.ListTrashAsync", Read | Long);

    /// <summary><c>items.trash.action</c>: restores or deletes trashed items, or empties the trash. Progress: <see cref="ControlEvents.ItemProgress"/>.</summary>
    public static IpcMethod<TrashActionRequest, ItemOperationResult> RunTrashAction { get; } = DefineItem<TrashActionRequest, ItemOperationResult>(
        "items.trash.action", "IDriveItemService.RunTrashActionAsync", Long, ControlEvents.ItemProgress);

    /// <summary><c>items.revisions.list</c>: lists one page of the versions of a file.</summary>
    public static IpcMethod<ListRevisionsRequest, EngineResult<RevisionListing>> ListRevisions { get; } =
        DefineItem<ListRevisionsRequest, EngineResult<RevisionListing>>(
            "items.revisions.list", "IDriveItemService.ListRevisionsAsync", Read | Long);

    /// <summary><c>items.retention.get</c>: reads object retention and legal-hold metadata of a file version.</summary>
    public static IpcMethod<ObjectRetentionRequest, EngineResult<ObjectRetentionInfo>> GetObjectRetention { get; } =
        DefineItem<ObjectRetentionRequest, EngineResult<ObjectRetentionInfo>>(
            "items.retention.get", "IDriveItemService.GetObjectRetentionAsync", Read | Long);

    /// <summary><c>items.revisions.action</c>: restores, deletes or downloads a version, or runs an additional action on it. Progress: <see cref="ControlEvents.ItemProgress"/>.</summary>
    public static IpcMethod<RevisionActionRequest, ItemOperationResult> RunRevisionAction { get; } = DefineItem<RevisionActionRequest, ItemOperationResult>(
        "items.revisions.action", "IDriveItemService.RunRevisionActionAsync", Long, ControlEvents.ItemProgress);

    /// <summary><c>items.links.get</c>: the links of an item.</summary>
    public static IpcMethod<PathRequest, EngineResult<ItemLinks>> GetItemLinks { get; } = DefineItem<PathRequest, EngineResult<ItemLinks>>(
        "items.links.get", "IDriveItemService.GetLinksAsync", Read | Long);

    /// <summary><c>items.links.create</c>: creates a share link.</summary>
    public static IpcMethod<CreateShareLinkRequest, EngineResult<ShareLink>> CreateShareLink { get; } =
        DefineItem<CreateShareLinkRequest, EngineResult<ShareLink>>(
            "items.links.create", "IDriveItemService.CreateShareLinkAsync", Secret | Long);

    /// <summary><c>items.links.revoke</c>: revokes a share link.</summary>
    public static IpcMethod<RevokeShareLinkRequest, EngineResult> RevokeShareLink { get; } = DefineItem<RevokeShareLinkRequest, EngineResult>(
        "items.links.revoke", "IDriveItemService.RevokeShareLinkAsync", Secret | Long);

    /// <summary><c>items.lock</c>: locks an item in the storage.</summary>
    public static IpcMethod<LockItemRequest, EngineResult<ItemLockInfo>> LockItem { get; } = DefineItem<LockItemRequest, EngineResult<ItemLockInfo>>(
        "items.lock", "IDriveItemService.LockAsync", Long);

    /// <summary><c>items.unlock</c>: releases a lock on an item.</summary>
    public static IpcMethod<UnlockItemRequest, EngineResult<ItemLockInfo>> UnlockItem { get; } = DefineItem<UnlockItemRequest, EngineResult<ItemLockInfo>>(
        "items.unlock", "IDriveItemService.UnlockAsync", Long);

    /// <summary><c>items.checkout</c>: checks an item out or in, or undoes its check-out.</summary>
    public static IpcMethod<CheckOutActionRequest, EngineResult<CheckOutState>> RunCheckOutAction { get; } =
        DefineItem<CheckOutActionRequest, EngineResult<CheckOutState>>(
            "items.checkout", "IDriveItemService.RunCheckOutActionAsync", Long);

    /// <summary><c>items.command</c>: runs a command of the storage service on items. Progress: <see cref="ControlEvents.ItemProgress"/>.</summary>
    public static IpcMethod<ItemCommandRequest, ItemCommandResult> InvokeItemCommand { get; } = DefineItem<ItemCommandRequest, ItemCommandResult>(
        "items.command", "IDriveItemService.InvokeCommandAsync", Long, ControlEvents.ItemProgress);

    /// <summary>Every method of the control channel, in table order. The list is immutable.</summary>
    public static IReadOnlyList<IpcMethod> All { get; } = Registry.ToArray().AsReadOnly();

    /// <summary>Finds a method by its name on the wire.</summary>
    /// <param name="name">The name; compared ordinally.</param>
    /// <returns>The method, or <see langword="null"/> when the table has none with that name.</returns>
    public static IpcMethod? Find(string? name)
    {
        foreach (IpcMethod candidate in All)
        {
            if (string.Equals(candidate.Name, name, StringComparison.Ordinal))
            {
                return candidate;
            }
        }

        return null;
    }

    private static IpcMethod<TRequest, TResponse> Define<TRequest, TResponse>(
        string name,
        string member,
        GuardedOperation? guard = null,
        IpcMethodTraits traits = IpcMethodTraits.None,
        IpcEvent? progress = null,
        TimeSpan? timeout = null)
    {
        var definition = new IpcMethod<TRequest, TResponse>(IpcChannel.Control, name)
        {
            Member = member, Guard = guard, Traits = traits, Progress = progress, Timeout = timeout,
        };
        Registry.Add(definition);
        return definition;
    }

    // Item operations asked for through the control channel share one lock guard. Cancelling a running
    // test uses Define directly so a workspace lock cannot keep that test transferring data.
    private static IpcMethod<TRequest, TResponse> DefineItem<TRequest, TResponse>(
        string name, string member, IpcMethodTraits traits, IpcEvent? progress = null) =>
        Define<TRequest, TResponse>(name, member, GuardedOperation.ItemOperations, traits, progress);
}
