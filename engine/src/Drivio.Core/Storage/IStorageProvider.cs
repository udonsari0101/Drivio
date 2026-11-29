using System.Runtime.CompilerServices;

namespace Drivio.Core.Storage;

/// <summary>
/// One connection to one remote store, addressed by item handle. This is the frozen seam between the
/// provider-neutral virtual file system and the provider packages.
/// </summary>
/// <remarks>
/// <para>
/// <b>Addressing.</b> Everything is addressed by an opaque <see cref="ItemId"/>. Path-addressed providers use
/// the remote path as handle, id-addressed providers the native identifier. Windows paths never reach a
/// provider; the resolver above walks from <see cref="GetRootAsync"/> with <see cref="TryGetChildAsync"/> and
/// caches the result. After <see cref="MoveAsync"/> on a provider without
/// <see cref="ProviderCapabilities.StableIds"/> the handles of the moved item and of everything below it are
/// dead and the caller drops its cached subtree.
/// </para>
/// <para>
/// <b>Threading.</b> Implementations are safe for concurrent calls on all members: the file-system layer
/// issues listings, reads and uploads from many threads at once. The caller keeps the number of simultaneous
/// calls near <see cref="ProviderLimits.MaxConcurrency"/>; providers serialise internally where their
/// protocol needs it. No member blocks a thread for network I/O.
/// </para>
/// <para>
/// <b>Failures.</b> No member returns a success flag. Every failure is a <see cref="StorageException"/>
/// carried by the returned task (or thrown from enumeration), cancellation is an
/// <see cref="OperationCanceledException"/>, and argument errors (<see cref="ArgumentException"/>) indicate a
/// bug in the caller. Unless a member says otherwise it may fail with any connection-level kind:
/// <see cref="StorageErrorKind.Offline"/>, <see cref="StorageErrorKind.Timeout"/>,
/// <see cref="StorageErrorKind.Transient"/>, <see cref="StorageErrorKind.Throttled"/>,
/// <see cref="StorageErrorKind.AuthenticationRequired"/>, <see cref="StorageErrorKind.ProxyAuthenticationRequired"/>,
/// <see cref="StorageErrorKind.UntrustedServer"/>, and with <see cref="StorageErrorKind.AccessDenied"/>.
/// Providers do not retry on their own beyond what their protocol requires (token refresh, one re-login);
/// retrying is the caller's policy, driven by <see cref="StorageException.RetryHint"/>.
/// </para>
/// <para>
/// <b>Optional members.</b> Members with a default implementation are gated by a capability flag named in
/// their documentation. Callers check <see cref="Info"/> first; calling an unsupported member fails with
/// <see cref="StorageErrorKind.NotSupported"/> (or returns the documented "nothing" value). These members are
/// default interface members: they are called through a reference of this interface type. Every default
/// member honours its cancellation token: a call whose token is already cancelled completes as cancelled
/// before it reports anything else. Abilities beyond
/// file I/O - trash, versions, share links, locks, check-out, bulk operations, thumbnails, custom commands -
/// are separate interfaces obtained through <see cref="GetFeature{TFeature}"/>.
/// </para>
/// <para>
/// <b>Names and times.</b> Names are passed and returned exactly as the store has them. Times are UTC.
/// Sizes and offsets are bytes.
/// </para>
/// <para>
/// <b>Disposal.</b> <see cref="IAsyncDisposable.DisposeAsync"/> signs out where the service has sessions,
/// closes connections and makes every later call fail with <see cref="ObjectDisposedException"/>. Streams and
/// upload sessions obtained earlier must be disposed first.
/// </para>
/// </remarks>
public interface IStorageProvider : IAsyncDisposable
{
    /// <summary>
    /// Capabilities, limits and naming rules. Before <see cref="ConnectAsync"/> succeeded this is the family's
    /// typical profile; afterwards it is final for the connection. The property never blocks and never throws.
    /// A later <see cref="ConnectAsync"/> (reconnect) may replace the value; callers re-read it after each connect.
    /// </summary>
    ProviderInfo Info { get; }

    /// <summary>
    /// Establishes the session: resolves the endpoint (trying the drive's addresses in the order the
    /// context states - <c>ProviderContext.GetAddressOrder</c> - and moving on only when an address cannot
    /// be reached), authenticates with the stored credentials or tokens, verifies that the configured root
    /// exists and detects server abilities. Idempotent, and safe to call again after a failure or after
    /// <see cref="StorageErrorKind.Offline"/> to re-establish the session. On success
    /// <see cref="ProviderInfo.AddressIndex"/> and <see cref="ProviderInfo.Address"/> of <see cref="Info"/>
    /// say which address answered.
    /// </summary>
    /// <remarks>
    /// Connect-time questions (one-time code, key passphrase, unknown host key, untrusted certificate,
    /// credentials for "sign in on every connection") go through the prompt channel of the context the provider
    /// was created with; when none is available the call fails with <see cref="StorageErrorKind.InteractionRequired"/>.
    /// A browser sign-in is never started from here: missing or revoked tokens fail with
    /// <see cref="StorageErrorKind.AuthenticationRequired"/> and the application runs the factory's sign-in.
    /// </remarks>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.InvalidConfiguration"/> (with <see cref="StorageException.SettingKey"/>),
    /// <see cref="StorageErrorKind.AuthenticationRequired"/>, <see cref="StorageErrorKind.AuthenticationCanceled"/>,
    /// <see cref="StorageErrorKind.InteractionRequired"/>, <see cref="StorageErrorKind.UntrustedServer"/>,
    /// <see cref="StorageErrorKind.NotFound"/> (configured root, bucket, site or folder does not exist),
    /// <see cref="StorageErrorKind.NotSupported"/> (the endpoint does not speak the protocol), or a connection-level kind.
    /// </exception>
    Task ConnectAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Returns the folder the drive is rooted at: the configured path, bucket, container, site library,
    /// shared drive or picked folder. Its <see cref="StorageItem.ParentId"/> is <c>null</c> and its
    /// <see cref="StorageItem.Name"/> may be empty. Requires a successful <see cref="ConnectAsync"/>.
    /// </summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.NotFound"/> when the root disappeared, or a connection-level kind.</exception>
    ValueTask<StorageItem> GetRootAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Returns the current state of the item with this handle, or <c>null</c> when no such item exists
    /// (deleted, trashed, or a path handle nothing lives at). Never throws <see cref="StorageErrorKind.NotFound"/>.
    /// </summary>
    ValueTask<StorageItem?> TryGetItemAsync(ItemId id, CancellationToken cancellationToken);

    /// <summary>
    /// Returns the child of <paramref name="folder"/> named <paramref name="name"/>, or <c>null</c> when there
    /// is none (also when the folder itself does not exist).
    /// </summary>
    /// <remarks>
    /// The name is matched as the store matches names: exactly on case-sensitive stores, without regard to
    /// case otherwise. With <see cref="ProviderCapabilities.DuplicateNames"/> and several matches the provider
    /// returns one of them deterministically (the most recently modified); callers that must see all of them
    /// list the folder.
    /// </remarks>
    /// <param name="folder">Handle of the folder to look in.</param>
    /// <param name="name">The child name exactly as the store has it; not empty.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    ValueTask<StorageItem?> TryGetChildAsync(ItemId folder, string name, CancellationToken cancellationToken);

    /// <summary>
    /// Enumerates the direct children of a folder page by page, in the store's native order (no ordering is
    /// guaranteed). The sequence ends after the last page; an empty folder yields no page or one empty page.
    /// Trashed items are not included. Items that appear or disappear while the enumeration runs may or may
    /// not be reported; no item is reported twice within one enumeration unless the store itself does so.
    /// </summary>
    /// <param name="folder">Handle of the folder.</param>
    /// <param name="options">Paging and filter options; <c>null</c> for <see cref="ListOptions.Default"/>.</param>
    /// <param name="cancellationToken">Cancels the enumeration; observed between and during page requests.</param>
    /// <exception cref="StorageException">
    /// Thrown from enumeration: <see cref="StorageErrorKind.NotFound"/> when the folder does not exist,
    /// <see cref="StorageErrorKind.WrongItemType"/> when the handle is a file,
    /// <see cref="StorageErrorKind.Conflict"/> when <see cref="ListOptions.ContinuationToken"/> is no longer usable,
    /// or a connection-level kind.
    /// </exception>
    IAsyncEnumerable<ItemPage> ListChildrenAsync(ItemId folder, ListOptions? options, CancellationToken cancellationToken);

    /// <summary>
    /// Opens a forward-only, read-only stream over the bytes <c>[offset, offset + length)</c> of a file.
    /// </summary>
    /// <remarks>
    /// The stream ends early without error when the file is shorter than requested; a read that starts at or
    /// after the end gives an empty stream. The stream usually pins a connection: the caller disposes it
    /// promptly, also when it stops reading before the end. Reads from the stream fail with
    /// <see cref="StorageException"/> or <see cref="IOException"/> when the transfer breaks. Without
    /// <see cref="ProviderCapabilities.RangedRead"/> only <c>offset == 0</c> is allowed and the caller reads
    /// from the start.
    /// </remarks>
    /// <param name="file">Handle of a file, or of a native document together with <see cref="ReadOptions.ExportMimeType"/>.</param>
    /// <param name="offset">First byte to return; not negative.</param>
    /// <param name="length">Number of bytes to return; <c>null</c> means to the end of the file.</param>
    /// <param name="options">Preconditions and hints; <c>null</c> for <see cref="ReadOptions.Default"/>.</param>
    /// <param name="cancellationToken">Cancels opening the stream. Reads from the returned stream take their own tokens.</param>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.NotFound"/>, <see cref="StorageErrorKind.WrongItemType"/> (a folder),
    /// <see cref="StorageErrorKind.Conflict"/> (<see cref="ReadOptions.IfVersion"/> no longer matches),
    /// <see cref="StorageErrorKind.NotSupported"/> (offset without ranged read, or an export format the document lacks),
    /// <see cref="StorageErrorKind.ContentUnavailable"/>, <see cref="StorageErrorKind.TransferLimitExceeded"/>,
    /// or a connection-level kind.
    /// </exception>
    Task<Stream> OpenReadAsync(ItemId file, long offset, long? length, ReadOptions? options, CancellationToken cancellationToken);

    /// <summary>
    /// Uploads a complete file in one call: creates a new child or replaces the content of an existing file.
    /// Returns the item as the store reports it afterwards (new handle, size, version, times).
    /// </summary>
    /// <remarks>
    /// The provider reads <paramref name="content"/> from its current position to the end, or exactly
    /// <paramref name="length"/> bytes when given; it does not dispose the stream. Bodies larger than
    /// <see cref="ProviderLimits.MaxSimpleUploadSize"/> must go through <see cref="BeginUploadAsync"/>.
    /// The upload is all-or-nothing as far as the service allows: on failure or cancellation no partial file
    /// is left under the target name where the protocol can avoid it. The parent folder must exist.
    /// </remarks>
    /// <param name="target">New child or existing file; see <see cref="UploadTarget"/>.</param>
    /// <param name="content">The bytes to store. Need not be seekable.</param>
    /// <param name="length">Total number of bytes; may be <c>null</c> only with <see cref="ProviderCapabilities.UploadUnknownLength"/>.</param>
    /// <param name="options">Conflict rule, precondition, times, content type; <c>null</c> for <see cref="UploadOptions.Default"/>.</param>
    /// <param name="progress">Receives the cumulative number of bytes sent; may be <c>null</c>. Called on arbitrary threads, at most a few times per second.</param>
    /// <param name="cancellationToken">Cancels the upload.</param>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.NotFound"/> (parent or existing file), <see cref="StorageErrorKind.AlreadyExists"/>
    /// (<see cref="ConflictPolicy.Fail"/>), <see cref="StorageErrorKind.Conflict"/> (version precondition),
    /// <see cref="StorageErrorKind.WrongItemType"/>, <see cref="StorageErrorKind.InvalidName"/>,
    /// <see cref="StorageErrorKind.TooLarge"/>, <see cref="StorageErrorKind.QuotaExceeded"/>,
    /// <see cref="StorageErrorKind.Locked"/>, <see cref="StorageErrorKind.CheckedOut"/>,
    /// <see cref="StorageErrorKind.ReadOnly"/>, <see cref="StorageErrorKind.Integrity"/>,
    /// <see cref="StorageErrorKind.NotSupported"/> (unknown length or an empty file the store cannot hold),
    /// or a connection-level kind.
    /// </exception>
    Task<StorageItem> UploadAsync(
        UploadTarget target,
        Stream content,
        long? length,
        UploadOptions? options,
        IProgress<long>? progress,
        CancellationToken cancellationToken);

    /// <summary>
    /// Creates one folder named <paramref name="name"/> in <paramref name="parent"/> and returns it. The parent
    /// must exist; intermediate folders are not created.
    /// </summary>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.AlreadyExists"/> when the name is taken by a file or folder (also on stores
    /// with duplicate names: the provider checks first), <see cref="StorageErrorKind.NotFound"/> (parent),
    /// <see cref="StorageErrorKind.InvalidName"/>, <see cref="StorageErrorKind.ReadOnly"/>,
    /// <see cref="StorageErrorKind.QuotaExceeded"/>, or a connection-level kind.
    /// </exception>
    Task<StorageItem> CreateFolderAsync(ItemId parent, string name, CancellationToken cancellationToken);

    /// <summary>
    /// Renames and/or moves an item in one call and returns it in its new place. Pass the current parent to
    /// rename in place, the current name to move only.
    /// </summary>
    /// <remarks>
    /// Without <see cref="ProviderCapabilities.AtomicFileMove"/> / <see cref="ProviderCapabilities.AtomicFolderMove"/>
    /// the provider performs copy-then-delete itself; a failure in the middle may leave both copies and is
    /// reported as the failure of the step that broke. Moving a folder into itself or below itself fails with
    /// <see cref="StorageErrorKind.Conflict"/>. A move that changes nothing returns the item unchanged.
    /// </remarks>
    /// <param name="item">Handle of the file or folder to move.</param>
    /// <param name="newParent">Handle of the destination folder.</param>
    /// <param name="newName">The name in the destination folder.</param>
    /// <param name="options">Conflict rule and precondition; <c>null</c> for <see cref="MoveOptions.Default"/>.</param>
    /// <param name="cancellationToken">Cancels the move; an emulated move may then be left half done.</param>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.NotFound"/> (item or destination folder), <see cref="StorageErrorKind.AlreadyExists"/>,
    /// <see cref="StorageErrorKind.Conflict"/>, <see cref="StorageErrorKind.WrongItemType"/>,
    /// <see cref="StorageErrorKind.InvalidName"/>, <see cref="StorageErrorKind.Locked"/>,
    /// <see cref="StorageErrorKind.CheckedOut"/>, <see cref="StorageErrorKind.ReadOnly"/>,
    /// <see cref="StorageErrorKind.QuotaExceeded"/> (emulated move), or a connection-level kind.
    /// </exception>
    Task<StorageItem> MoveAsync(ItemId item, ItemId newParent, string newName, MoveOptions? options, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes a file or folder. Deleting something that no longer exists succeeds silently.
    /// </summary>
    /// <param name="item">Handle of the item. The root cannot be deleted (<see cref="StorageErrorKind.AccessDenied"/>).</param>
    /// <param name="options">Recursion, trash or permanent, precondition; <c>null</c> for <see cref="DeleteOptions.Default"/>.</param>
    /// <param name="cancellationToken">Cancels the delete; an emulated recursive delete may then be left half done.</param>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.NotEmpty"/> (folder with children, no recursion), <see cref="StorageErrorKind.NotSupported"/>
    /// (requested <see cref="DeleteMode"/> unavailable), <see cref="StorageErrorKind.Conflict"/> (version precondition),
    /// <see cref="StorageErrorKind.Locked"/>, <see cref="StorageErrorKind.CheckedOut"/>,
    /// <see cref="StorageErrorKind.ReadOnly"/>, or a connection-level kind.
    /// </exception>
    Task DeleteAsync(ItemId item, DeleteOptions? options, CancellationToken cancellationToken);

    // ---------------------------------------------------------------------------------------------
    // Optional members, gated by capability flags.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Starts a chunked upload. Gate: <see cref="ProviderCapabilities.UploadSessions"/>.
    /// The target is validated as far as possible without sending data; the conflict rule and version
    /// precondition are enforced at the latest in <see cref="IUploadSession.CompleteAsync"/>.
    /// </summary>
    /// <param name="target">New child or existing file.</param>
    /// <param name="totalLength">Total size in bytes when known; may be <c>null</c> only with <see cref="ProviderCapabilities.UploadUnknownLength"/>.</param>
    /// <param name="options">As for <see cref="UploadAsync"/>; <c>null</c> for the defaults.</param>
    /// <param name="cancellationToken">Cancels opening the session.</param>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.NotSupported"/> without the capability; otherwise the kinds of
    /// <see cref="UploadAsync"/> that can be detected up front.
    /// </exception>
    Task<IUploadSession> BeginUploadAsync(UploadTarget target, long? totalLength, UploadOptions? options, CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested
            ? Task.FromCanceled<IUploadSession>(cancellationToken)
            : Task.FromException<IUploadSession>(StorageException.NotSupported(nameof(BeginUploadAsync)));

    /// <summary>
    /// Re-attaches to an upload session from an earlier process through its
    /// <see cref="IUploadSession.ResumeToken"/>. Gate: <see cref="ProviderCapabilities.PersistentUploadSession"/>.
    /// </summary>
    /// <returns>
    /// The session with <see cref="IUploadSession.CommittedBytes"/> refreshed from the service, or <c>null</c>
    /// when the session is gone or the provider cannot resume: the caller starts over. Never fails with
    /// <see cref="StorageErrorKind.SessionExpired"/> or <see cref="StorageErrorKind.NotSupported"/>.
    /// </returns>
    Task<IUploadSession?> ResumeUploadAsync(string resumeToken, CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested ? Task.FromCanceled<IUploadSession?>(cancellationToken) : Task.FromResult<IUploadSession?>(null);

    /// <summary>
    /// Copies an item on the server and returns the copy. Gate: <see cref="ProviderCapabilities.ServerSideCopy"/>
    /// for files and <see cref="ProviderCapabilities.ServerSideFolderCopy"/> for folders (deep copy).
    /// The call completes when the copy exists, also on services that copy asynchronously (the provider
    /// waits for the service's operation). The copy gets a new handle; versions, share links and locks are not copied.
    /// </summary>
    /// <param name="item">Handle of the source.</param>
    /// <param name="newParent">Handle of the destination folder.</param>
    /// <param name="newName">Name of the copy.</param>
    /// <param name="options">Conflict rule and source version; <c>null</c> for <see cref="CopyOptions.Default"/>.</param>
    /// <param name="cancellationToken">Cancels waiting; the service may still finish the copy.</param>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.NotSupported"/> without the capability; otherwise the kinds of <see cref="MoveAsync"/>
    /// plus <see cref="StorageErrorKind.QuotaExceeded"/>.
    /// </exception>
    Task<StorageItem> CopyAsync(ItemId item, ItemId newParent, string newName, CopyOptions? options, CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested
            ? Task.FromCanceled<StorageItem>(cancellationToken)
            : Task.FromException<StorageItem>(StorageException.NotSupported(nameof(CopyAsync)));

    /// <summary>
    /// Changes the time stamps of an existing item without touching its content and returns the item as now
    /// reported. Gates: <see cref="ProviderCapabilities.SetModifiedTime"/> for <paramref name="modifiedUtc"/>,
    /// <see cref="ProviderCapabilities.SetCreatedTime"/> for <paramref name="createdUtc"/>. A <c>null</c>
    /// argument leaves that time unchanged; a time the provider cannot set is ignored when the other one can
    /// be set. The stored value is rounded to <see cref="ProviderLimits.TimestampResolution"/>.
    /// </summary>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.NotSupported"/> when neither requested time can be set,
    /// <see cref="StorageErrorKind.NotFound"/>, <see cref="StorageErrorKind.Locked"/>,
    /// <see cref="StorageErrorKind.ReadOnly"/>, or a connection-level kind.
    /// </exception>
    Task<StorageItem> SetTimesAsync(ItemId item, DateTimeOffset? modifiedUtc, DateTimeOffset? createdUtc, CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested
            ? Task.FromCanceled<StorageItem>(cancellationToken)
            : Task.FromException<StorageItem>(StorageException.NotSupported(nameof(SetTimesAsync)));

    /// <summary>
    /// Reports total, used and free space. Gate: <see cref="ProviderCapabilities.SpaceInfo"/>.
    /// Returns <c>null</c> when the store cannot tell at all; individual values may still be <c>null</c>.
    /// May cost a round trip: callers cache the result and never call it from a file-system callback.
    /// </summary>
    Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested ? Task.FromCanceled<SpaceInfo?>(cancellationToken) : Task.FromResult<SpaceInfo?>(null);

    /// <summary>
    /// Reports the signed-in account for display. Gate: <see cref="ProviderCapabilities.AccountInfo"/>.
    /// Returns <c>null</c> when the store has no notion of an account or cannot tell.
    /// </summary>
    Task<AccountInfo?> GetAccountAsync(CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested ? Task.FromCanceled<AccountInfo?>(cancellationToken) : Task.FromResult<AccountInfo?>(null);

    /// <summary>
    /// The change feed. Gate: <see cref="ProviderCapabilities.ChangeFeed"/>. <c>null</c> without it; the
    /// caller then detects changes by re-listing folders on the schedule of <see cref="ProviderInfo.ChangeDetection"/>.
    /// Valid after <see cref="ConnectAsync"/>; the same object for the lifetime of the connection.
    /// </summary>
    IChangeFeed? Changes => null;

    /// <summary>
    /// Makes sure the session will stay usable: refreshes an access token that is about to expire, re-validates
    /// a service session, or sends a keep-alive. Called by the engine periodically, after resume from sleep and
    /// before a long transfer. Providers without tokens or sessions do nothing.
    /// </summary>
    /// <param name="force">Refresh even when the current token is not close to expiry.</param>
    /// <param name="cancellationToken">Cancels the refresh.</param>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.AuthenticationRequired"/> when the refresh credential is no longer accepted, or a connection-level kind.</exception>
    Task RefreshSessionAsync(bool force, CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested ? Task.FromCanceled(cancellationToken) : Task.CompletedTask;

    /// <summary>
    /// Returns the optional feature <typeparamref name="TFeature"/> of this connection, or <c>null</c> when the
    /// connected store does not offer it. This is the only supported way to discover a feature: callers never
    /// cast a provider to a feature interface, because wrappers (rooted views, instrumentation, test doubles)
    /// forward this method and nothing else.
    /// </summary>
    /// <remarks>
    /// The default implementation returns the provider itself when it implements the interface, which is
    /// right for a provider whose feature set does not depend on the server. A provider that only knows after
    /// connecting (for example whether the server supports locks) overrides the method and returns
    /// <c>null</c> for what the server lacks. The answer is consistent with <see cref="Info"/>: a feature is
    /// returned exactly when its capability flag is set. Valid after <see cref="ConnectAsync"/>; the returned
    /// object lives as long as the provider and obeys the same threading and failure rules.
    /// </remarks>
    /// <typeparam name="TFeature">One of the interfaces derived from <see cref="IStorageFeature"/>.</typeparam>
    TFeature? GetFeature<TFeature>()
        where TFeature : class, IStorageFeature => this as TFeature;
}

/// <summary>
/// Marker for the optional abilities of a storage provider that go beyond file I/O. Instances are obtained
/// through <see cref="IStorageProvider.GetFeature{TFeature}"/> and follow the threading, cancellation and
/// failure rules of <see cref="IStorageProvider"/>.
/// </summary>
/// <remarks>
/// Defined features: <see cref="ITrashOperations"/>, <see cref="IRevisionOperations"/>,
/// <see cref="IShareLinkOperations"/>, <see cref="IFileLockOperations"/>, <see cref="ICheckOutOperations"/>,
/// <see cref="IBulkOperations"/>, <see cref="IThumbnailSource"/>, <see cref="ICustomCommands"/>,
/// <see cref="IRandomWriteOperations"/>.
/// </remarks>
public interface IStorageFeature
{
}

/// <summary>Helpers built on <see cref="IStorageProvider"/>; they add no behaviour a provider has to implement.</summary>
public static class StorageProviderExtensions
{
    /// <summary>Whether the provider currently reports every flag in <paramref name="capabilities"/>.</summary>
    public static bool Can(this IStorageProvider provider, ProviderCapabilities capabilities)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return provider.Info.Can(capabilities);
    }

    /// <summary>
    /// Returns the feature or fails with <see cref="StorageErrorKind.NotSupported"/> when the connected store
    /// does not offer it.
    /// </summary>
    public static TFeature RequireFeature<TFeature>(this IStorageProvider provider)
        where TFeature : class, IStorageFeature
    {
        ArgumentNullException.ThrowIfNull(provider);
        return provider.GetFeature<TFeature>() ?? throw StorageException.NotSupported(typeof(TFeature).Name);
    }

    /// <summary>
    /// Flattens a paged listing into single items, following every page. For tests, pickers and small folders;
    /// the file-system layer consumes pages.
    /// </summary>
    public static async IAsyncEnumerable<StorageItem> ListAllAsync(
        this IStorageProvider provider,
        ItemId folder,
        ListOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        await foreach (ItemPage page in provider.ListChildrenAsync(folder, options, cancellationToken).ConfigureAwait(false))
        {
            foreach (StorageItem item in page.Items)
            {
                yield return item;
            }
        }
    }

    /// <summary>
    /// Walks a '/'-separated path from the provider's root, one <see cref="IStorageProvider.TryGetChildAsync"/>
    /// per segment, without any cache. Returns <c>null</c> as soon as a segment does not exist or an
    /// intermediate segment is not a folder. For tools and tests; the real resolver caches.
    /// </summary>
    public static async ValueTask<StorageItem?> ResolvePathAsync(
        this IStorageProvider provider,
        StoragePath path,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        StorageItem current = await provider.GetRootAsync(cancellationToken).ConfigureAwait(false);
        foreach (string segment in path.Segments)
        {
            if (!current.IsFolder)
            {
                return null;
            }

            StorageItem? next = await provider.TryGetChildAsync(current.Id, segment, cancellationToken).ConfigureAwait(false);
            if (next is null)
            {
                return null;
            }

            current = next;
        }

        return current;
    }
}
