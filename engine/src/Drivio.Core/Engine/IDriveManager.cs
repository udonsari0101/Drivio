using Drivio.Core.Drives;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Storage;

namespace Drivio.Core.Engine;

/// <summary>
/// The drives of the engine: the stored list, the live state of every drive, the commands that change
/// either, and the questions the add and edit form asks before a drive exists.
/// </summary>
/// <remarks>
/// <para><b>Ownership.</b> The engine owns the drive list. It validates and normalises every definition it
/// stores (<see cref="DriveDefinitionValidator"/>, <see cref="DriveDefinitionNormalizer"/>), persists it
/// before it answers, and is the only writer of drive secrets. A user interface holds copies and follows
/// <see cref="DriveChanged"/>.</para>
/// <para><b>State.</b> A drive's live state follows <see cref="DriveStateMachine"/>. A command that the
/// state does not allow is answered with the matching error and changes nothing:
/// <see cref="EngineErrorKind.DriveBusy"/> while another operation on the drive is running,
/// <see cref="EngineErrorKind.AlreadyConnected"/>, <see cref="EngineErrorKind.NotConnected"/>,
/// <see cref="EngineErrorKind.DriveNotFound"/>.</para>
/// <para><b>Errors.</b> Outcomes are returned in the result of each member, never thrown. Every member that
/// changes something is refused with <see cref="EngineErrorKind.AppLocked"/> while the application is
/// locked (see <see cref="GuardedOperation"/>; reading the list and opening a mounted drive stay allowed).
/// Failures of the storage arrive as <see cref="EngineErrorKind.Storage"/> with the storage failure
/// attached, failures of the mount with the mount failure attached. A cancelled call returns
/// <see cref="EngineErrorKind.Cancelled"/> unless nothing had been started yet, in which case
/// <see cref="OperationCanceledException"/> is thrown. See <see cref="IDrivioEngine"/> for the exceptions
/// common to all members.</para>
/// <para><b>Threading.</b> All members are thread-safe; operations on different drives run in parallel,
/// operations on one drive one after the other. <see cref="DriveChanged"/> is raised on an arbitrary
/// thread; handlers must not block for long and must not throw.</para>
/// <para><b>Secrets.</b> Secret values enter through <see cref="DriveSecrets"/> and
/// <see cref="DriveDraft.Secrets"/> and never come back; see <see cref="DriveSecrets"/>.</para>
/// </remarks>
public interface IDriveManager
{
    /// <summary>
    /// Raised after every change of the drive list or of a drive's live state.
    /// </summary>
    /// <remarks>
    /// Changes are raised in the order of <see cref="DriveChange.Sequence"/>. The change an operation causes
    /// is raised before the operation's result is returned to its caller. State transitions are always
    /// raised; changes that only touch counters and speeds (<see cref="DriveStatus.Transfers"/>, the
    /// read and write indicators) are raised at most twice per second per drive, the latest value winning.
    /// </remarks>
    event EventHandler<EngineEventArgs<DriveChange>>? DriveChanged;

    /// <summary>Returns every drive with its live state, in list order (<see cref="DriveDefinition.Order"/>, then creation time).</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The drives; empty when none is defined. Never <see langword="null"/>. Allowed while locked.</returns>
    ValueTask<IReadOnlyList<DriveSnapshot>> GetDrivesAsync(CancellationToken cancellationToken);

    /// <summary>Returns one drive with its live state.</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The drive, or <see langword="null"/> when no drive has that id.</returns>
    ValueTask<DriveSnapshot?> GetDriveAsync(Guid driveId, CancellationToken cancellationToken);

    /// <summary>Stores a new drive.</summary>
    /// <remarks>
    /// The definition is normalised, placed at the end of the list and validated against the other drives
    /// and the storage kind's form. Secrets are stored under the drive's id; values a form step stored
    /// earlier for the same id (the tokens of <see cref="AuthorizeAsync"/>) are kept. With
    /// <see cref="DriveAddOptions.ConnectAfterAdd"/> the drive is then connected as by
    /// <see cref="ConnectAsync"/>; a failed connect leaves the drive stored and is reported in the result.
    /// </remarks>
    /// <param name="definition">The drive; must not be <see langword="null"/>. Its id must be new.</param>
    /// <param name="secrets">The values of the secret fields; <see langword="null"/> for none.</param>
    /// <param name="options">Whether to connect afterwards; <see langword="null"/> for "only store".</param>
    /// <param name="cancellationToken">Cancels the call; a drive that was already stored stays stored.</param>
    /// <returns>
    /// The stored drive, or an error: <see cref="EngineErrorKind.InvalidDriveDefinition"/> (with
    /// <see cref="DriveOperationResult.Validation"/>), <see cref="EngineErrorKind.DriveAlreadyExists"/>,
    /// <see cref="EngineErrorKind.UnknownStorage"/>, <see cref="EngineErrorKind.StoreWriteFailed"/>,
    /// <see cref="EngineErrorKind.SecretStoreFailed"/>, <see cref="EngineErrorKind.AppLocked"/>; with
    /// connect-after-add also every error of <see cref="ConnectAsync"/>.
    /// </returns>
    ValueTask<DriveOperationResult> AddAsync(
        DriveDefinition definition, DriveSecrets? secrets, DriveAddOptions? options, CancellationToken cancellationToken);

    /// <summary>Replaces a stored drive's definition and changes its secrets.</summary>
    /// <remarks>
    /// The definition replaces the stored one as a whole; <see cref="DriveDefinition.Order"/> and the
    /// creation time are kept from the stored drive. Secrets follow the rules of <see cref="DriveSecrets"/>.
    /// A drive in <see cref="DriveState.Error"/> or <see cref="DriveState.SignInRequired"/> returns to
    /// <see cref="DriveState.Disconnected"/>. An update that changes nothing succeeds without an event.
    /// </remarks>
    /// <param name="definition">The new definition; must not be <see langword="null"/>. Its id names the drive.</param>
    /// <param name="secrets">The secret changes; <see langword="null"/> for none.</param>
    /// <param name="options">What to do when the drive is connected; <see langword="null"/> refuses.</param>
    /// <param name="cancellationToken">Cancels the call before the definition is stored.</param>
    /// <returns>
    /// The drive after the update, or an error: <see cref="EngineErrorKind.DriveNotFound"/>,
    /// <see cref="EngineErrorKind.InvalidDriveDefinition"/>, <see cref="EngineErrorKind.AlreadyConnected"/>,
    /// <see cref="EngineErrorKind.DriveBusy"/>, <see cref="EngineErrorKind.StoreWriteFailed"/>,
    /// <see cref="EngineErrorKind.SecretStoreFailed"/>, <see cref="EngineErrorKind.AppLocked"/>; with
    /// <see cref="ConnectedDriveUpdate.Reconnect"/> also the errors of <see cref="DisconnectAsync"/> and
    /// <see cref="ConnectAsync"/>.
    /// </returns>
    ValueTask<DriveOperationResult> UpdateAsync(
        DriveDefinition definition, DriveSecrets? secrets, DriveUpdateOptions? options, CancellationToken cancellationToken);

    /// <summary>Removes a drive: its definition, its secrets and its cache folder.</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="options">Whether a connected drive is disconnected first and whether unsent changes may be lost; <see langword="null"/> for neither.</param>
    /// <param name="cancellationToken">Cancels the call before anything is deleted.</param>
    /// <returns>
    /// A result without a drive, or an error: <see cref="EngineErrorKind.DriveNotFound"/>,
    /// <see cref="EngineErrorKind.AlreadyConnected"/>, <see cref="EngineErrorKind.DriveBusy"/>,
    /// <see cref="EngineErrorKind.DriveInUse"/> (open files, or unsent changes without
    /// <see cref="DriveRemoveOptions.DiscardPendingUploads"/>; <see cref="DriveOperationResult.InUse"/> tells),
    /// <see cref="EngineErrorKind.UnmountFailed"/>, <see cref="EngineErrorKind.StoreWriteFailed"/>,
    /// <see cref="EngineErrorKind.AppLocked"/>. A cache folder that could not be deleted completely is
    /// logged and does not fail the removal.
    /// </returns>
    ValueTask<DriveOperationResult> RemoveAsync(Guid driveId, DriveRemoveOptions? options, CancellationToken cancellationToken);

    /// <summary>Removes every drive, as <see cref="RemoveAsync"/> does for one. Used before an import that replaces the configuration.</summary>
    /// <param name="options">As for <see cref="RemoveAsync"/>; <see langword="null"/> for the defaults.</param>
    /// <param name="cancellationToken">Cancels between drives; drives already removed stay removed.</param>
    /// <returns>One result per drive. A drive that could not be removed stays as it was.</returns>
    ValueTask<DriveBatchResult> RemoveAllAsync(DriveRemoveOptions? options, CancellationToken cancellationToken);

    /// <summary>Applies a new manual list order.</summary>
    /// <param name="orderedDriveIds">Drive ids in the wanted order; must not be <see langword="null"/>. Drives not mentioned keep their relative order after the listed ones; unknown and repeated ids are ignored.</param>
    /// <param name="cancellationToken">Cancels the call before the order is stored.</param>
    /// <returns>Success, or <see cref="EngineErrorKind.StoreWriteFailed"/> or <see cref="EngineErrorKind.AppLocked"/>. Allowed for connected drives.</returns>
    ValueTask<EngineResult> ReorderAsync(IReadOnlyList<Guid> orderedDriveIds, CancellationToken cancellationToken);

    /// <summary>Connects a drive: signs in to the storage, starts its file system and mounts it.</summary>
    /// <remarks>
    /// The attempt passes the stages of <see cref="DriveConnectStage"/>, reported through
    /// <see cref="DriveChanged"/>. An interactive attempt may ask the user through the interaction broker
    /// (sign-in browser, one-time code, trust decisions); while it waits the drive is in
    /// <see cref="DriveState.WaitingForSignIn"/>. A failure that may pass (no network, time-out, server
    /// trouble) puts the drive into <see cref="DriveState.Reconnecting"/> and the engine keeps trying; the
    /// call then returns that state with the error. In the state <see cref="DriveState.Reconnecting"/> the
    /// command means "try again now". Stored options that cannot be honoured on this machine are replaced by
    /// the nearest possible ones for this connection and listed in
    /// <see cref="DriveStatus.UnhonouredOptions"/>; the stored definition is not changed.
    /// </remarks>
    /// <param name="driveId">The drive.</param>
    /// <param name="options">How; <see langword="null"/> for <see cref="DriveConnectOptions.Default"/>.</param>
    /// <param name="cancellationToken">Cancels the attempt (as <see cref="CancelAsync"/> does); the drive returns to <see cref="DriveState.Disconnected"/>.</param>
    /// <returns>
    /// The drive, connected, or an error: <see cref="EngineErrorKind.DriveNotFound"/>,
    /// <see cref="EngineErrorKind.AlreadyConnected"/>, <see cref="EngineErrorKind.DriveBusy"/>,
    /// <see cref="EngineErrorKind.AppLocked"/>, <see cref="EngineErrorKind.UnknownStorage"/>,
    /// <see cref="EngineErrorKind.StorageNotImplemented"/>, <see cref="EngineErrorKind.InvalidDriveDefinition"/>,
    /// the driver kinds, the mount kinds (<see cref="EngineErrorKind.NoFreeDriveLetter"/> to
    /// <see cref="EngineErrorKind.MountTimeout"/>), <see cref="EngineErrorKind.NetworkUnavailable"/>,
    /// the cache and secret-store kinds, <see cref="EngineErrorKind.PromptTimeout"/>,
    /// <see cref="EngineErrorKind.Cancelled"/>, <see cref="EngineErrorKind.Timeout"/>, and
    /// <see cref="EngineErrorKind.Storage"/> with any <see cref="StorageErrorKind"/>.
    /// </returns>
    ValueTask<DriveOperationResult> ConnectAsync(Guid driveId, DriveConnectOptions? options, CancellationToken cancellationToken);

    /// <summary>Disconnects a drive: saves what is not uploaded yet and unmounts it.</summary>
    /// <remarks>
    /// With pending uploads and <see cref="PendingUploadHandling.Wait"/> the drive first enters
    /// <see cref="DriveState.SavingPendingUploads"/>; the user can end the wait or cancel the disconnect
    /// (<see cref="IActivityService.ResolveSavingAsync"/>, <see cref="CancelAsync"/>). File-manager windows
    /// that show the drive are closed. On a drive in <see cref="DriveState.Error"/> or
    /// <see cref="DriveState.SignInRequired"/> the command only clears that state; on a drive in
    /// <see cref="DriveState.Reconnecting"/> it stops the retries.
    /// </remarks>
    /// <param name="driveId">The drive.</param>
    /// <param name="options">How; <see langword="null"/> for <see cref="DriveDisconnectOptions.Default"/>.</param>
    /// <param name="cancellationToken">Cancels the wait for pending uploads; the drive stays connected. Once the unmount has started it runs to its end.</param>
    /// <returns>
    /// The drive, disconnected, or an error: <see cref="EngineErrorKind.DriveNotFound"/>,
    /// <see cref="EngineErrorKind.NotConnected"/>, <see cref="EngineErrorKind.DriveBusy"/>,
    /// <see cref="EngineErrorKind.DriveInUse"/> (with <see cref="DriveOperationResult.InUse"/>),
    /// <see cref="EngineErrorKind.UnmountFailed"/>, <see cref="EngineErrorKind.Cancelled"/>,
    /// <see cref="EngineErrorKind.AppLocked"/>.
    /// </returns>
    ValueTask<DriveOperationResult> DisconnectAsync(Guid driveId, DriveDisconnectOptions? options, CancellationToken cancellationToken);

    /// <summary>Disconnects every drive that is mounted or being reconnected, as <see cref="DisconnectAsync"/> does for one, several at a time.</summary>
    /// <param name="options">As for <see cref="DisconnectAsync"/>; <see langword="null"/> for the defaults.</param>
    /// <param name="cancellationToken">Cancels the waits for pending uploads.</param>
    /// <returns>One result per drive that was touched; drives that were not connected are left out.</returns>
    ValueTask<DriveBatchResult> DisconnectAllAsync(DriveDisconnectOptions? options, CancellationToken cancellationToken);

    /// <summary>
    /// Tells, without changing anything, whether drives can be disconnected now: which programs have which
    /// files open, and how much is not uploaded yet. The user interface asks before a disconnect, before an
    /// exit and before a change that reconnects drives, and shows the list for confirmation.
    /// </summary>
    /// <param name="driveIds">The drives to check; <see langword="null"/> for every mounted drive. Unknown ids and drives that are not mounted are left out of the answer.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The check. Allowed while locked.</returns>
    ValueTask<DisconnectCheck> CanDisconnectAsync(IReadOnlyList<Guid>? driveIds, CancellationToken cancellationToken);

    /// <summary>
    /// Cancels what is running on a drive and can be cancelled: a connect, a wait for sign-in or for an
    /// answer, a wait for pending uploads before a disconnect. Shows no error.
    /// </summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Success (also when nothing was running), or <see cref="EngineErrorKind.DriveNotFound"/> or <see cref="EngineErrorKind.AppLocked"/>.</returns>
    ValueTask<EngineResult> CancelAsync(Guid driveId, CancellationToken cancellationToken);

    /// <summary>
    /// Signs in to the storage of a stored drive again and connects it: the "sign in" command of a drive in
    /// <see cref="DriveState.SignInRequired"/>, <see cref="DriveState.Error"/> or
    /// <see cref="DriveState.Disconnected"/>.
    /// </summary>
    /// <remarks>
    /// For storage kinds with an interactive sign-in the stored tokens are discarded and the sign-in runs
    /// anew; for kinds with typed credentials the engine asks for them through the interaction broker. On
    /// success the drive is connected as by <see cref="ConnectAsync"/>.
    /// </remarks>
    /// <param name="driveId">The drive.</param>
    /// <param name="options">The options of the connect that follows; <see langword="null"/> for the defaults.</param>
    /// <param name="cancellationToken">Cancels the sign-in.</param>
    /// <returns>The drive, connected, or an error: those of <see cref="AuthorizeAsync"/> and of <see cref="ConnectAsync"/>.</returns>
    ValueTask<DriveOperationResult> SignInAsync(Guid driveId, DriveConnectOptions? options, CancellationToken cancellationToken);

    /// <summary>Validates a draft with everything the engine knows: the other drives, stored secrets, the capability profile, the mount point as it is right now.</summary>
    /// <param name="draft">The draft; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The report. Changes nothing; performs no remote request.</returns>
    ValueTask<DriveValidationReport> ValidateAsync(DriveDraft draft, CancellationToken cancellationToken);

    /// <summary>Tries a draft against its storage without storing or mounting anything: connects, reads the root, the account and the capacity, and disconnects.</summary>
    /// <param name="draft">The draft; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the attempt.</param>
    /// <returns>
    /// The outcome. Errors: <see cref="EngineErrorKind.InvalidDriveDefinition"/>,
    /// <see cref="EngineErrorKind.UnknownStorage"/>, <see cref="EngineErrorKind.StorageNotImplemented"/>,
    /// <see cref="EngineErrorKind.NetworkUnavailable"/>, <see cref="EngineErrorKind.Cancelled"/>,
    /// <see cref="EngineErrorKind.AppLocked"/>, and <see cref="EngineErrorKind.Storage"/> with any
    /// <see cref="StorageErrorKind"/>. The attempt may ask the user through the interaction broker.
    /// </returns>
    ValueTask<DriveTestResult> TestAsync(DriveDraft draft, CancellationToken cancellationToken);

    /// <summary>
    /// Lists the drive letters with what holds each of them: free, a local or network drive of something
    /// else (with its label), a drive of this product (with its name), a letter another drive of the list
    /// has stored for itself.
    /// </summary>
    /// <param name="forDriveId">The drive whose form asks, so that its own letter counts as selectable; <see langword="null"/> for a new drive.</param>
    /// <param name="cancellationToken">Cancels the scan.</param>
    /// <returns>Exactly 26 entries, <c>A</c> first. The form shows the offered ones from <c>Z</c> down. Allowed while locked.</returns>
    ValueTask<IReadOnlyList<DriveLetterDescription>> GetDriveLettersAsync(Guid? forDriveId, CancellationToken cancellationToken);

    /// <summary>Opens a mounted drive in the file manager, in the foreground of the user's session.</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="request">The folder to open or the item to reveal; <see langword="null"/> for the drive's root.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>
    /// Success once the file manager was asked to open the window, or an error:
    /// <see cref="EngineErrorKind.DriveNotFound"/>, <see cref="EngineErrorKind.NotConnected"/>,
    /// <see cref="EngineErrorKind.NotSupported"/> (the engine runs where it cannot open windows in the
    /// user's session; the caller then opens <see cref="DriveMountInfo.RootPath"/> itself). Allowed while locked.
    /// </returns>
    ValueTask<EngineResult> OpenInFileManagerAsync(Guid driveId, OpenInFileManagerRequest? request, CancellationToken cancellationToken);

    /// <summary>
    /// Runs the interactive sign-in of a draft's storage kind and stores what it yields - tokens, a session -
    /// in the secret store under the draft's id. The sign-in step of the add form, and "sign in again" of the
    /// edit form.
    /// </summary>
    /// <remarks>
    /// The engine performs the sign-in; what must happen in front of the user (opening the browser, showing
    /// an embedded sign-in window, asking for a code) is requested through the interaction broker. Storage
    /// kinds without an interactive sign-in complete at once with
    /// <see cref="AuthorizationState.NotRequired"/>.
    /// </remarks>
    /// <param name="draft">The draft; must not be <see langword="null"/>. Its typed secrets are used and, on success, stored with the tokens.</param>
    /// <param name="cancellationToken">Cancels the sign-in and withdraws what it showed.</param>
    /// <returns>
    /// The outcome with the definition to continue with. Errors: <see cref="EngineErrorKind.Cancelled"/>
    /// (the user gave up), <see cref="EngineErrorKind.PromptTimeout"/>, <see cref="EngineErrorKind.UnknownStorage"/>,
    /// <see cref="EngineErrorKind.StorageNotImplemented"/>, <see cref="EngineErrorKind.SecretStoreFailed"/>,
    /// <see cref="EngineErrorKind.AppLocked"/>, and <see cref="EngineErrorKind.Storage"/> with
    /// <see cref="StorageErrorKind.InvalidConfiguration"/> (application registration missing or wrong),
    /// <see cref="StorageErrorKind.AuthenticationRequired"/> (the service refused),
    /// <see cref="StorageErrorKind.InteractionRequired"/> (no client can show the sign-in) or a
    /// connection-level kind.
    /// </returns>
    ValueTask<DriveAuthorizationResult> AuthorizeAsync(DriveDraft draft, CancellationToken cancellationToken);

    /// <summary>Tells whether a draft can connect without the user, from the settings and the secret store only.</summary>
    /// <param name="draft">The draft; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The state and what the form should offer. No remote request is made.</returns>
    ValueTask<DriveAuthorizationInfo> GetAuthorizationStateAsync(DriveDraft draft, CancellationToken cancellationToken);

    /// <summary>
    /// Removes what form steps stored for a drive id that was never added (the tokens of a sign-in in a
    /// cancelled add form). Does nothing for the id of a stored drive.
    /// </summary>
    /// <param name="draftDriveId">The id of the abandoned draft.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Success, or <see cref="EngineErrorKind.SecretStoreFailed"/>. The engine also removes such leftovers at its next start.</returns>
    ValueTask<EngineResult> DiscardDraftAsync(Guid draftDriveId, CancellationToken cancellationToken);

    /// <summary>
    /// Loads the entries of a remote-choice field of the drive form from the storage (buckets, containers,
    /// sites, projects), using the draft's current values and secrets.
    /// </summary>
    /// <param name="draft">The draft; must not be <see langword="null"/>.</param>
    /// <param name="fieldKey">The key of the field to load; must not be <see langword="null"/>.</param>
    /// <param name="request">Paging, search text and progress; <see langword="null"/> for the first page without filter. Progress is reported on arbitrary threads.</param>
    /// <param name="cancellationToken">Cancels loading.</param>
    /// <returns>
    /// The entries in display order (an empty list is a valid answer), or an error:
    /// <see cref="EngineErrorKind.UnknownStorage"/>, <see cref="EngineErrorKind.StorageNotImplemented"/>,
    /// <see cref="EngineErrorKind.Cancelled"/>, <see cref="EngineErrorKind.AppLocked"/>, and
    /// <see cref="EngineErrorKind.Storage"/> with <see cref="StorageErrorKind.NotSupported"/> (the field is
    /// not loaded from the storage), <see cref="StorageErrorKind.InvalidConfiguration"/> (a field it depends
    /// on is missing), <see cref="StorageErrorKind.AuthenticationRequired"/>,
    /// <see cref="StorageErrorKind.AccessDenied"/> or a connection-level kind.
    /// </returns>
    ValueTask<EngineResult<RemoteChoiceList>> ListChoicesAsync(
        DriveDraft draft, string fieldKey, RemoteChoiceRequest? request, CancellationToken cancellationToken);

    /// <summary>Lists the sub-folders of one remote folder for the folder browser of the drive form.</summary>
    /// <param name="draft">The draft; must not be <see langword="null"/>.</param>
    /// <param name="request">Field, source tab, folder and paging; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels loading.</param>
    /// <returns>One page of folders, or an error as for <see cref="ListChoicesAsync"/>, with <see cref="StorageErrorKind.NotFound"/> when the folder is gone.</returns>
    ValueTask<EngineResult<RemoteFolderPage>> BrowseFoldersAsync(DriveDraft draft, RemoteFolderRequest request, CancellationToken cancellationToken);

    /// <summary>Turns a pasted folder link of the storage's web interface into a folder reference, for the link tab of the folder browser.</summary>
    /// <param name="draft">The draft; must not be <see langword="null"/>.</param>
    /// <param name="fieldKey">The key of the remote-folder field; must not be <see langword="null"/>.</param>
    /// <param name="link">The text the user pasted; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>The folder, or an error as for <see cref="ListChoicesAsync"/>, with <see cref="StorageErrorKind.InvalidConfiguration"/> when the text is not a folder link of this service.</returns>
    ValueTask<EngineResult<RemoteFolderLink>> ResolveFolderLinkAsync(
        DriveDraft draft, string fieldKey, string link, CancellationToken cancellationToken);

    /// <summary>Reads the capacity figures of a connected drive from its storage now and publishes them in the drive's status.</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>
    /// The figures (all members unknown when the storage does not report capacity), or an error:
    /// <see cref="EngineErrorKind.DriveNotFound"/>, <see cref="EngineErrorKind.NotConnected"/>, or
    /// <see cref="EngineErrorKind.Storage"/>. Allowed while locked.
    /// </returns>
    ValueTask<EngineResult<SpaceInfo>> RefreshSpaceAsync(Guid driveId, CancellationToken cancellationToken);

    /// <summary>Tells which secrets are stored for a drive, by key - what a form needs to show a secret box as "filled". Values are never returned.</summary>
    /// <param name="driveId">The drive, or the id of a draft.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The keys with a non-empty stored value, in ordinal order; empty for an unknown id. Never <see langword="null"/>.</returns>
    ValueTask<IReadOnlyList<string>> GetStoredSecretKeysAsync(Guid driveId, CancellationToken cancellationToken);
}
