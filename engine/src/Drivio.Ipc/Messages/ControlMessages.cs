using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Core.Storage;
using Drivio.Core.Transfer;

namespace Drivio.Ipc.Messages;

// The request, response and event payloads of the control channel that are not records of the engine
// surface themselves. A method whose engine member takes or returns exactly one record of
// Drivio.Core uses that record as its payload directly; everything else is wrapped here, one record per
// shape. All records are immutable; a record whose summary says "confidential" hides its secret members in
// ToString and is only ever sent from a client to the engine.

// ---------------------------------------------------------------------------------------------- common

/// <summary>The payload of a request that has no input: an empty JSON object.</summary>
public sealed record EmptyRequest
{
    /// <summary>The one value.</summary>
    public static EmptyRequest Instance { get; } = new();
}

/// <summary>A request about one drive.</summary>
/// <param name="DriveId">The drive.</param>
public sealed record DriveRequest(Guid DriveId);

/// <summary>A request about one item, named by its full Windows path on a drive.</summary>
/// <param name="Path">The path.</param>
public sealed record PathRequest(string Path);

/// <summary>A list of secret keys (names only, never values).</summary>
/// <param name="Keys">The keys that have a stored value, in ordinal order.</param>
public sealed record SecretKeysResponse(IReadOnlyList<string> Keys);

/// <summary>A progress report that is a single running count.</summary>
/// <param name="Count">The number of entries found so far.</param>
public sealed record CountProgress(int Count);

// ---------------------------------------------------------------------------------------------- lifetime

/// <summary>The hello of the control channel: the first message of every connection.</summary>
/// <param name="Protocol">The protocol name; <see cref="IpcProtocol.ControlProtocol"/>.</param>
/// <param name="ProtocolVersion">The protocol version the client speaks.</param>
/// <param name="Client">The client's description. Its own <see cref="EngineClientInfo.ProtocolVersion"/> repeats <paramref name="ProtocolVersion"/>.</param>
public sealed record HelloRequest(string Protocol, int ProtocolVersion, EngineClientInfo Client);

/// <summary>A request to wait until the engine's start checks have finished.</summary>
/// <param name="TimeoutMilliseconds">The longest time to wait; a negative value waits without limit.</param>
public sealed record WaitStartedRequest(int TimeoutMilliseconds);

/// <summary>A request to stop the engine.</summary>
/// <param name="Request">Why and how; <see langword="null"/> for the defaults of a user exit.</param>
public sealed record ShutdownEngineRequest(ShutdownRequest? Request);

/// <summary>A request to choose the unsolicited events this connection receives.</summary>
/// <param name="Topics">The topics wanted from now on; replaces the previous choice.</param>
public sealed record SubscribeEventsRequest(IpcEventTopics Topics);

/// <summary>The answer to <see cref="SubscribeEventsRequest"/>.</summary>
/// <param name="Topics">The topics now in force.</param>
public sealed record SubscribeEventsResponse(IpcEventTopics Topics);

/// <summary>Why the server ends a connection.</summary>
public enum ChannelCloseReason
{
    /// <summary>The engine is shutting down.</summary>
    EngineShuttingDown = 0,

    /// <summary>The hello was refused (version, client limit).</summary>
    HelloRefused = 1,

    /// <summary>The client violated the protocol (malformed frame or envelope, no hello in time).</summary>
    ProtocolViolation = 2,

    /// <summary>The client did not read its frames for too long and the server's send queue for it overflowed.</summary>
    ClientTooSlow = 3,
}

/// <summary>The last event of a connection the server closes on its own initiative.</summary>
/// <param name="Reason">Why.</param>
/// <param name="Error">The error behind the reason; <see langword="null"/> when there is none.</param>
public sealed record ChannelClosing(ChannelCloseReason Reason, IpcError? Error = null);

// ---------------------------------------------------------------------------------------------- drives

/// <summary>The answer to a request for the drive list.</summary>
/// <param name="Drives">Every drive with its live state, in list order.</param>
/// <param name="Sequence">The <see cref="DriveChange.Sequence"/> of the last change contained in the list; drive events with a larger sequence follow.</param>
public sealed record DriveListResponse(IReadOnlyList<DriveSnapshot> Drives, long Sequence);

/// <summary>The answer to a request for one drive.</summary>
/// <param name="Drive">The drive; <see langword="null"/> when no drive has the id asked for.</param>
public sealed record DriveResponse(DriveSnapshot? Drive);

/// <summary>A request to store a new drive.</summary>
/// <param name="Definition">The drive.</param>
/// <param name="Secrets">The values of its secret fields; <see langword="null"/> for none. Confidential.</param>
/// <param name="Options">Whether to connect afterwards; <see langword="null"/> for "only store".</param>
public sealed record AddDriveRequest(DriveDefinition Definition, DriveSecrets? Secrets = null, DriveAddOptions? Options = null);

/// <summary>A request to replace a stored drive's definition and change its secrets.</summary>
/// <param name="Definition">The new definition; its id names the drive.</param>
/// <param name="Secrets">The secret changes; <see langword="null"/> for none. Confidential.</param>
/// <param name="Options">What to do when the drive is connected; <see langword="null"/> refuses.</param>
public sealed record UpdateDriveRequest(DriveDefinition Definition, DriveSecrets? Secrets = null, DriveUpdateOptions? Options = null);

/// <summary>A request to remove a drive.</summary>
/// <param name="DriveId">The drive.</param>
/// <param name="Options">How; <see langword="null"/> for the defaults.</param>
public sealed record RemoveDriveRequest(Guid DriveId, DriveRemoveOptions? Options = null);

/// <summary>A request to remove every drive.</summary>
/// <param name="Options">How; <see langword="null"/> for the defaults.</param>
public sealed record RemoveAllDrivesRequest(DriveRemoveOptions? Options = null);

/// <summary>A request to apply a new manual list order.</summary>
/// <param name="OrderedDriveIds">Drive ids in the wanted order.</param>
public sealed record ReorderDrivesRequest(IReadOnlyList<Guid> OrderedDriveIds);

/// <summary>A request to connect a drive, or to sign in to its storage again and connect it.</summary>
/// <param name="DriveId">The drive.</param>
/// <param name="Options">How; <see langword="null"/> for the defaults. May carry credentials for this connection only. Confidential.</param>
public sealed record ConnectDriveRequest(Guid DriveId, DriveConnectOptions? Options = null);

/// <summary>A request to disconnect a drive.</summary>
/// <param name="DriveId">The drive.</param>
/// <param name="Options">How; <see langword="null"/> for the defaults.</param>
public sealed record DisconnectDriveRequest(Guid DriveId, DriveDisconnectOptions? Options = null);

/// <summary>A request to disconnect every connected drive.</summary>
/// <param name="Options">How; <see langword="null"/> for the defaults.</param>
public sealed record DisconnectAllDrivesRequest(DriveDisconnectOptions? Options = null);

/// <summary>A request to check whether drives can be disconnected now.</summary>
/// <param name="DriveIds">The drives; <see langword="null"/> for every mounted drive.</param>
public sealed record CanDisconnectRequest(IReadOnlyList<Guid>? DriveIds = null);

/// <summary>A request for the drive-letter list.</summary>
/// <param name="ForDriveId">The drive whose form asks; <see langword="null"/> for a new drive.</param>
public sealed record DriveLettersRequest(Guid? ForDriveId = null);

/// <summary>The drive-letter list.</summary>
/// <param name="Letters">Exactly 26 entries, <c>A</c> first.</param>
public sealed record DriveLettersResponse(IReadOnlyList<DriveLetterDescription> Letters);

/// <summary>A request to open a mounted drive in the file manager.</summary>
/// <param name="DriveId">The drive.</param>
/// <param name="Request">The folder to open or the item to reveal; <see langword="null"/> for the root.</param>
public sealed record OpenDriveRequest(Guid DriveId, OpenInFileManagerRequest? Request = null);

/// <summary>A request to load the entries of a remote-choice field of the drive form.</summary>
/// <param name="Draft">The draft. Confidential.</param>
/// <param name="FieldKey">The key of the field to load.</param>
/// <param name="ContinuationToken">Resumes after the page that returned this token; <see langword="null"/> for the first page.</param>
/// <param name="SearchText">Text to narrow the list on the server; <see langword="null"/> for no filter.</param>
public sealed record ListChoicesRequest(DriveDraft Draft, string FieldKey, string? ContinuationToken = null, string? SearchText = null);

/// <summary>A request to list the sub-folders of a remote folder for the folder browser of the drive form.</summary>
/// <param name="Draft">The draft. Confidential.</param>
/// <param name="Request">Field, source tab, folder and paging.</param>
public sealed record BrowseFoldersRequest(DriveDraft Draft, RemoteFolderRequest Request);

/// <summary>A request to turn a pasted folder link into a folder reference.</summary>
/// <param name="Draft">The draft. Confidential.</param>
/// <param name="FieldKey">The key of the remote-folder field.</param>
/// <param name="Link">The text the user pasted.</param>
public sealed record ResolveFolderLinkRequest(DriveDraft Draft, string FieldKey, string Link);

// ---------------------------------------------------------------------------------------------- settings

/// <summary>A request to replace some sections of the settings.</summary>
/// <param name="Settings">A document whose named sections hold the new values.</param>
/// <param name="Sections">The sections to take from it.</param>
public sealed record UpdateSettingsSectionsRequest(AppSettings Settings, SettingsSections Sections);

/// <summary>A request to set sections of the settings back to their defaults.</summary>
/// <param name="Sections">The sections to reset.</param>
public sealed record ResetSettingsSectionsRequest(SettingsSections Sections);

/// <summary>A request to store or remove one application-level secret. Confidential.</summary>
/// <param name="SecretKey">The key of the secret.</param>
/// <param name="Value">The secret; <see langword="null"/> or empty removes the stored one.</param>
public sealed record SetApplicationSecretRequest(string SecretKey, string? Value)
{
    /// <summary>Hides the value.</summary>
    /// <returns>A text that names only the key.</returns>
    public override string ToString() => $"SetApplicationSecretRequest {{ SecretKey = {SecretKey} }}";
}

/// <summary>The outcome of a settings request that returns nothing else.</summary>
/// <param name="Outcome">What happened.</param>
public sealed record SettingsOutcomeResponse(SettingsUpdateOutcome Outcome);

/// <summary>The proxy Windows is configured with.</summary>
/// <param name="Endpoint">The system proxy without credentials; <see langword="null"/> for a direct connection.</param>
public sealed record SystemProxyResponse(ProxyEndpoint? Endpoint);

/// <summary>A request to try a proxy. Confidential.</summary>
/// <param name="Endpoint">The proxy to try.</param>
/// <param name="Password">The password to try with; <see langword="null"/> uses the stored one.</param>
public sealed record CheckProxyRequest(ProxyEndpoint Endpoint, string? Password)
{
    /// <summary>Hides the password.</summary>
    /// <returns>A text without the password.</returns>
    public override string ToString() => $"CheckProxyRequest {{ HasPassword = {!string.IsNullOrEmpty(Password)} }}";
}

/// <summary>The browsers registered with Windows.</summary>
/// <param name="Browsers">The browsers, the system default first.</param>
public sealed record InstalledBrowsersResponse(IReadOnlyList<InstalledBrowser> Browsers);

/// <summary>The effective start-up state.</summary>
/// <param name="State">The state of the start-up entry of the current Windows user.</param>
public sealed record AutostartStateResponse(AutostartState State);

/// <summary>The interface languages that can be selected.</summary>
/// <param name="Languages">The languages, in display order.</param>
public sealed record LanguagesResponse(IReadOnlyList<LanguageInfo> Languages);

/// <summary>A request to select the interface language.</summary>
/// <param name="Language">The culture name, or <see langword="null"/> to follow the Windows display language.</param>
public sealed record ApplyLanguageRequest(string? Language);

/// <summary>A request to set or clear the user-supplied language file.</summary>
/// <param name="FilePath">The absolute path, or <see langword="null"/> to stop using one.</param>
public sealed record ApplyLanguageFileRequest(string? FilePath);

/// <summary>A request to select the interface font.</summary>
/// <param name="FontFamily">The family name, or <see langword="null"/> for the built-in font.</param>
public sealed record ApplyFontRequest(string? FontFamily);

/// <summary>The payload of the event that announces changed settings.</summary>
/// <param name="Previous">The settings before the change.</param>
/// <param name="Current">The settings now in force.</param>
/// <param name="ChangedSections">The sections that differ.</param>
public sealed record SettingsChanged(AppSettings Previous, AppSettings Current, SettingsSections ChangedSections);

// ---------------------------------------------------------------------------------------------- lock

/// <summary>A request to set the first PIN. Confidential.</summary>
/// <param name="NewPin">The PIN.</param>
/// <param name="LockNow">Lock the application at once.</param>
public sealed record SetPinRequest(string NewPin, bool LockNow)
{
    /// <summary>Hides the PIN.</summary>
    /// <returns>A text without the PIN.</returns>
    public override string ToString() => $"SetPinRequest {{ LockNow = {LockNow} }}";
}

/// <summary>A request to replace the PIN. Confidential.</summary>
/// <param name="CurrentPin">The PIN in force.</param>
/// <param name="NewPin">The new PIN.</param>
public sealed record ChangePinRequest(string CurrentPin, string NewPin)
{
    /// <summary>Hides the PINs.</summary>
    /// <returns>The type name.</returns>
    public override string ToString() => nameof(ChangePinRequest);
}

/// <summary>A request to remove the PIN. Confidential.</summary>
/// <param name="CurrentPin">The PIN in force.</param>
public sealed record RemovePinRequest(string CurrentPin)
{
    /// <summary>Hides the PIN.</summary>
    /// <returns>The type name.</returns>
    public override string ToString() => nameof(RemovePinRequest);
}

/// <summary>A request to check a PIN. Confidential.</summary>
/// <param name="Pin">The PIN to check.</param>
public sealed record VerifyPinRequest(string Pin)
{
    /// <summary>Hides the PIN.</summary>
    /// <returns>The type name.</returns>
    public override string ToString() => nameof(VerifyPinRequest);
}

/// <summary>A request to lock the application.</summary>
/// <param name="Request">Why and how; <see langword="null"/> for a manual lock that follows the settings.</param>
public sealed record LockApplicationRequest(AppLockRequest? Request = null);

/// <summary>A request to unlock the application. Confidential.</summary>
/// <param name="Pin">The PIN.</param>
public sealed record UnlockApplicationRequest(string Pin)
{
    /// <summary>Hides the PIN.</summary>
    /// <returns>The type name.</returns>
    public override string ToString() => nameof(UnlockApplicationRequest);
}

/// <summary>The payload of the event that announces a change of the application lock.</summary>
/// <param name="Previous">The status before the change.</param>
/// <param name="Current">The status after the change.</param>
public sealed record LockChanged(AppLockStatus Previous, AppLockStatus Current);

// ---------------------------------------------------------------------------------------------- configuration transfer

/// <summary>A request to write the configuration into a bundle file. Confidential (the options may hold a password).</summary>
/// <param name="FilePath">The file to write.</param>
/// <param name="Options">What to include and how to protect it.</param>
public sealed record ExportConfigurationRequest(string FilePath, ExportOptions Options);

/// <summary>A request to read the header of a bundle file.</summary>
/// <param name="FilePath">The file to look at.</param>
public sealed record InspectConfigurationRequest(string FilePath);

/// <summary>A request to import a bundle file, or to preview the import. Confidential (the options may hold a password).</summary>
/// <param name="FilePath">The file.</param>
/// <param name="Options">Mode and password.</param>
public sealed record ImportConfigurationRequest(string FilePath, ImportOptions Options);

// ---------------------------------------------------------------------------------------------- activity

/// <summary>A request to start a stream of activity batches on this connection.</summary>
/// <param name="Subscription">What to deliver; <see langword="null"/> for transfers and pending uploads of all drives.</param>
public sealed record SubscribeActivityRequest(ActivitySubscription? Subscription = null);

/// <summary>The answer to <see cref="SubscribeActivityRequest"/>.</summary>
/// <param name="SubscriptionId">Identifies the stream on this connection; its batches carry it.</param>
public sealed record SubscribeActivityResponse(long SubscriptionId);

/// <summary>A request to stop a stream of activity batches.</summary>
/// <param name="SubscriptionId">The stream.</param>
public sealed record UnsubscribeActivityRequest(long SubscriptionId);

/// <summary>A request for activity data of one drive or of all.</summary>
/// <param name="DriveId">The drive; <see langword="null"/> for every mounted drive.</param>
public sealed record ActivityQuery(Guid? DriveId = null);

/// <summary>What is going on on the drives right now.</summary>
/// <param name="Snapshots">One snapshot per mounted drive asked for.</param>
public sealed record ActivitySnapshotsResponse(IReadOnlyList<DriveActivitySnapshot> Snapshots);

/// <summary>The unfinished transfers.</summary>
/// <param name="Transfers">The transfers, oldest first per drive.</param>
public sealed record TransfersResponse(IReadOnlyList<TransferInfo> Transfers);

/// <summary>The files with changes that are not uploaded yet.</summary>
/// <param name="Uploads">The records, oldest first per drive.</param>
public sealed record PendingUploadsResponse(IReadOnlyList<PendingUpload> Uploads);

/// <summary>A request to cancel a transfer.</summary>
/// <param name="DriveId">The drive.</param>
/// <param name="TransferId">The transfer.</param>
public sealed record CancelTransferRequest(Guid DriveId, long TransferId);

/// <summary>A request about one pending upload (discard).</summary>
/// <param name="DriveId">The drive.</param>
/// <param name="UploadId">The record.</param>
public sealed record UploadRequest(Guid DriveId, long UploadId);

/// <summary>A request to start a new round of attempts for a pending upload.</summary>
/// <param name="DriveId">The drive.</param>
/// <param name="UploadId">The record.</param>
/// <param name="ConflictPolicy">How to resolve a conflict this time; <see langword="null"/> uses the drive's policy.</param>
public sealed record RetryUploadRequest(Guid DriveId, long UploadId, UploadConflictPolicy? ConflictPolicy = null);

/// <summary>A request to write the staged content of a pending upload to a local file.</summary>
/// <param name="DriveId">The drive.</param>
/// <param name="UploadId">The record.</param>
/// <param name="DestinationPath">The absolute path of the file to create.</param>
public sealed record SaveUploadCopyRequest(Guid DriveId, long UploadId, string DestinationPath);

/// <summary>A request to end the saving state by the user's decision.</summary>
/// <param name="Decision">Leave the rest for later, or call the disconnect or exit off.</param>
/// <param name="DriveIds">The drives the decision is for; <see langword="null"/> for every drive that is being saved.</param>
public sealed record ResolveSavingRequest(SaveDecision Decision, IReadOnlyList<Guid>? DriveIds = null);

// ---------------------------------------------------------------------------------------------- notices

/// <summary>A request for the notices the engine still keeps.</summary>
/// <param name="AfterSequence">Only notices with a larger sequence number; 0 for all that are kept.</param>
/// <param name="MaxCount">The largest number to return; values below 1 mean all that are kept.</param>
public sealed record RecentNoticesRequest(long AfterSequence = 0, int MaxCount = 0);

/// <summary>A list of notices.</summary>
/// <param name="Notices">The notices, oldest first.</param>
public sealed record NoticesResponse(IReadOnlyList<EngineNotice> Notices);

/// <summary>A request to mark a lasting condition as seen.</summary>
/// <param name="RepeatKey">The repeat key of the notice.</param>
public sealed record AcknowledgeNoticeRequest(string RepeatKey);

// ---------------------------------------------------------------------------------------------- interactions

/// <summary>The answer to a request to register this connection as an interaction handler.</summary>
/// <param name="RegistrationId">Identifies the registration on this connection.</param>
public sealed record RegisterInteractionHandlerResponse(long RegistrationId);

/// <summary>A request to stop handling interactions on this connection.</summary>
/// <param name="RegistrationId">The registration.</param>
public sealed record UnregisterInteractionHandlerRequest(long RegistrationId);

/// <summary>The interactions that have not ended.</summary>
/// <param name="Interactions">Their states, oldest first.</param>
public sealed record PendingInteractionsResponse(IReadOnlyList<InteractionStatus> Interactions);

/// <summary>A request about one interaction (cancel).</summary>
/// <param name="InteractionId">The interaction.</param>
public sealed record InteractionIdRequest(Guid InteractionId);

/// <summary>A request to give a waiting browser sign-in more time.</summary>
/// <param name="InteractionId">The interaction.</param>
/// <param name="ExtensionSeconds">The time to add from now, in seconds.</param>
public sealed record ExtendInteractionRequest(Guid InteractionId, int ExtensionSeconds);

// ---------------------------------------------------------------------------------------------- cache

/// <summary>The cached files of one drive.</summary>
/// <param name="Files">The entries, most recently closed first.</param>
public sealed record CachedFilesResponse(IReadOnlyList<CachedFileInfo> Files);

// ---------------------------------------------------------------------------------------------- items

/// <summary>A request for one page of the versions of a file.</summary>
/// <param name="Path">The file, as a full Windows path on a drive.</param>
/// <param name="ContinuationToken">Resumes after the page that returned this token; <see langword="null"/> for the first page.</param>
public sealed record ListRevisionsRequest(string Path, string? ContinuationToken = null);

/// <summary>A read-only request for object retention of one file version.</summary>
/// <param name="Path">The file, as a full Windows path on a drive.</param>
/// <param name="VersionId">The storage version id; <see langword="null"/> reads the current version.</param>
public sealed record ObjectRetentionRequest(string Path, string? VersionId = null);

/// <summary>A request to create a share link. Confidential (the link request may hold a password).</summary>
/// <param name="Path">The item, as a full Windows path on a drive.</param>
/// <param name="Request">Audience, role, expiry and password; <see langword="null"/> for the storage's defaults.</param>
public sealed record CreateShareLinkRequest(string Path, ShareLinkRequest? Request = null);

/// <summary>A confidential request to revoke a share link. Some providers identify the link by its URL.</summary>
/// <param name="Path">The item, as a full Windows path on a drive.</param>
/// <param name="LinkId">The link. Without a marker, a null value is provider-specific and can revoke multiple links.</param>
/// <param name="RevocationMarker">The marker for the selected listed link, or null for an unchecked legacy request.</param>
public sealed record RevokeShareLinkRequest(string Path, string? LinkId = null, string? RevocationMarker = null)
{
    /// <summary>Hides the identifier, which may contain a bearer token.</summary>
    public override string ToString() => nameof(RevokeShareLinkRequest);
}

/// <summary>A request to lock an item in the storage.</summary>
/// <param name="Path">The item, as a full Windows path on a drive.</param>
/// <param name="Request">Scope and duration; <see langword="null"/> for the defaults.</param>
public sealed record LockItemRequest(string Path, LockRequest? Request = null);

/// <summary>A request to release a lock on an item.</summary>
/// <param name="Path">The item, as a full Windows path on a drive.</param>
/// <param name="BreakForeignLock">Break a lock held by somebody else when the storage allows it.</param>
public sealed record UnlockItemRequest(string Path, bool BreakForeignLock = false);
