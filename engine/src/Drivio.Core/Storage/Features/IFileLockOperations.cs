namespace Drivio.Core.Storage;

/// <summary>Whether a lock excludes other lock holders.</summary>
public enum LockScope
{
    /// <summary>Only the holder may change the item.</summary>
    Exclusive = 0,

    /// <summary>Several holders may hold the lock together; it only keeps non-holders out.</summary>
    Shared = 1,
}

/// <summary>What the lock feature of the connected server offers.</summary>
public sealed record LockSupport
{
    /// <summary>Exclusive locks can be taken.</summary>
    public bool Exclusive { get; init; } = true;

    /// <summary>Shared locks can be taken.</summary>
    public bool Shared { get; init; }

    /// <summary>A folder can be locked together with everything below it (<see cref="LockRequest.IncludeDescendants"/>).</summary>
    public bool FolderLocks { get; init; }

    /// <summary>Locks expire unless refreshed; <see cref="FileLock.ExpiresUtc"/> is meaningful.</summary>
    public bool Timeouts { get; init; }

    /// <summary>Longest lifetime the server grants per lock or refresh; <c>null</c> when unknown or unlimited.</summary>
    public TimeSpan? MaxTimeout { get; init; }

    /// <summary>The lock state of an item (holder, expiry) can be read by anyone who can see the item.</summary>
    public bool ReadState { get; init; } = true;

    /// <summary>A lock held by somebody else can be removed by this account (lock break, administrator right).</summary>
    public bool BreakLocks { get; init; }
}

/// <summary>What kind of lock to take.</summary>
public sealed record LockRequest
{
    /// <summary>Exclusive or shared.</summary>
    public LockScope Scope { get; init; } = LockScope.Exclusive;

    /// <summary>Wanted lifetime; the server may grant less. <c>null</c> asks for the server's default.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>
    /// Text other users see as the holder of the lock, for servers that store one (for example
    /// "user@machine"). <c>null</c> lets the provider use the signed-in account name. Never a secret.
    /// </summary>
    public string? Owner { get; init; }

    /// <summary>For folders: lock everything below as well. Needs <see cref="LockSupport.FolderLocks"/>.</summary>
    public bool IncludeDescendants { get; init; }
}

/// <summary>A server-side lock on an item.</summary>
public sealed record FileLock
{
    /// <summary>
    /// The token that proves ownership, for <see cref="IFileLockOperations.RefreshLockAsync"/> and
    /// <see cref="IFileLockOperations.UnlockAsync"/>. Empty for locks of other holders whose token the server
    /// does not reveal. Treated like a credential: persisted only in the engine's protected journal, never logged.
    /// </summary>
    public required string Token { get; init; }

    /// <summary>Exclusive or shared.</summary>
    public LockScope Scope { get; init; }

    /// <summary>Who holds the lock, as the server reports it; <c>null</c> when it does not tell.</summary>
    public string? Owner { get; init; }

    /// <summary>When the lock lapses unless refreshed (UTC); <c>null</c> for no expiry or unknown.</summary>
    public DateTimeOffset? ExpiresUtc { get; init; }

    /// <summary>The item the lock was taken on; differs from the queried item when a folder lock covers it.</summary>
    public ItemId? RootId { get; init; }

    /// <summary>Whether the lock also covers everything below <see cref="RootId"/>.</summary>
    public bool IncludesDescendants { get; init; }

    /// <summary>
    /// <c>true</c> when the lock was taken through this provider instance (its token is known here and is
    /// presented automatically on later operations); <c>false</c> for locks of other users, other machines
    /// or an earlier run of this application.
    /// </summary>
    public bool IsOwnedByCaller { get; init; }

    /// <summary>Describes the lock without revealing <see cref="Token"/>.</summary>
    public override string ToString() =>
        $"FileLock {{ Scope = {Scope}, Owner = {Owner}, ExpiresUtc = {ExpiresUtc}, IsOwnedByCaller = {IsOwnedByCaller} }}";
}

/// <summary>The locks currently in force on one item.</summary>
/// <param name="Locks">All locks that cover the item, own and foreign; empty when the item is not locked.</param>
public sealed record LockState(IReadOnlyList<FileLock> Locks)
{
    /// <summary>An item without locks.</summary>
    public static LockState Unlocked { get; } = new([]);

    /// <summary><c>true</c> when at least one lock covers the item.</summary>
    public bool IsLocked => Locks.Count > 0;

    /// <summary><c>true</c> when a lock that was not taken through this provider instance covers the item.</summary>
    public bool IsLockedByOther
    {
        get
        {
            foreach (FileLock fileLock in Locks)
            {
                if (!fileLock.IsOwnedByCaller)
                {
                    return true;
                }
            }

            return false;
        }
    }
}

/// <summary>
/// Server-side locking of items, the basis of the per-drive "file lock" option that keeps other users from
/// overwriting a file while it is open for editing here. Feature of providers with
/// <see cref="ProviderCapabilities.Locking"/>; obtained through <see cref="IStorageProvider.GetFeature{TFeature}"/>.
/// </summary>
/// <remarks>
/// <para>
/// A provider remembers the locks taken through it and presents their tokens by itself on every later
/// operation that the server would otherwise refuse (upload, move, delete, set times). Callers therefore
/// never pass tokens to the ordinary provider members.
/// </para>
/// <para>
/// Which files are locked, when a lock is refreshed and when it is released is decided by the engine; a
/// provider never locks on its own. The engine persists the tokens of the locks it holds so that locks left
/// behind by a crash can be released with <see cref="UnlockAsync"/> at the next start.
/// </para>
/// <para>
/// Members fail with <see cref="StorageErrorKind.NotFound"/> when the item is gone and with
/// <see cref="StorageErrorKind.NotSupported"/> for abilities missing from <see cref="Support"/>.
/// </para>
/// </remarks>
public interface IFileLockOperations : IStorageFeature
{
    /// <summary>What the server offers. Constant after connect.</summary>
    LockSupport Support { get; }

    /// <summary>Reads the locks that cover an item. Returns <see cref="LockState.Unlocked"/> when there are none or when <see cref="LockSupport.ReadState"/> is absent.</summary>
    Task<LockState> GetLockStateAsync(ItemId item, CancellationToken cancellationToken);

    /// <summary>
    /// Takes a lock on an item.
    /// </summary>
    /// <param name="item">Handle of the file (or folder, with <see cref="LockSupport.FolderLocks"/>).</param>
    /// <param name="request">Scope, lifetime, holder text; <c>null</c> for an exclusive lock with the server's default lifetime.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.Locked"/> when a conflicting lock exists (the message names the holder when known),
    /// <see cref="StorageErrorKind.AccessDenied"/>, <see cref="StorageErrorKind.ReadOnly"/>, or a connection-level kind.
    /// </exception>
    Task<FileLock> LockAsync(ItemId item, LockRequest? request, CancellationToken cancellationToken);

    /// <summary>
    /// Extends the lifetime of a lock and returns its new state.
    /// </summary>
    /// <param name="item">Handle of the locked item.</param>
    /// <param name="lockToken"><see cref="FileLock.Token"/> of the lock.</param>
    /// <param name="timeout">Wanted lifetime from now; <c>null</c> for the server's default.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.Conflict"/> when the lock no longer exists (expired or broken): the caller takes a new one.</exception>
    Task<FileLock> RefreshLockAsync(ItemId item, string lockToken, TimeSpan? timeout, CancellationToken cancellationToken);

    /// <summary>
    /// Releases a lock. Succeeds silently when the lock no longer exists. A token that was not issued through
    /// this provider instance is accepted (clean-up after a crash, or breaking a foreign lock with
    /// <see cref="LockSupport.BreakLocks"/>).
    /// </summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.AccessDenied"/> when the lock belongs to somebody else and may not be broken.</exception>
    Task UnlockAsync(ItemId item, string lockToken, CancellationToken cancellationToken);
}

/// <summary>How a check-in records the new content.</summary>
public enum CheckInKind
{
    /// <summary>The service's default.</summary>
    Default = 0,

    /// <summary>A minor (draft) version.</summary>
    Minor = 1,

    /// <summary>A major (published) version.</summary>
    Major = 2,

    /// <summary>Replace the latest version instead of adding one.</summary>
    Overwrite = 3,
}

/// <summary>The check-out state of one item.</summary>
public sealed record CheckOutState
{
    /// <summary>Whether the item is checked out by anyone.</summary>
    public bool IsCheckedOut { get; init; }

    /// <summary>Whether the signed-in account holds the check-out.</summary>
    public bool IsCheckedOutByCaller { get; init; }

    /// <summary>Who holds the check-out, when the service tells.</summary>
    public string? CheckedOutBy { get; init; }

    /// <summary>Whether the containing library accepts changes only on checked-out items.</summary>
    public bool CheckOutRequired { get; init; }

    /// <summary>Whether the item is under version control at all.</summary>
    public bool IsVersioned { get; init; }
}

/// <summary>Details of a check-in.</summary>
public sealed record CheckInRequest
{
    /// <summary>Comment stored with the new version; <c>null</c> for none.</summary>
    public string? Comment { get; init; }

    /// <summary>How the new content is recorded.</summary>
    public CheckInKind Kind { get; init; }
}

/// <summary>
/// Check-out and check-in for stores with document-management rules. Feature of providers with
/// <see cref="ProviderCapabilities.CheckOut"/>; obtained through <see cref="IStorageProvider.GetFeature{TFeature}"/>.
/// </summary>
/// <remarks>
/// On such stores an upload to a file that is checked out by somebody else, or that requires a check-out the
/// caller does not hold, fails with <see cref="StorageErrorKind.CheckedOut"/>. The members below report every
/// refusal of the service with that kind too, <see cref="StorageErrorKind.NotFound"/> when the item is gone.
/// </remarks>
public interface ICheckOutOperations : IStorageFeature
{
    /// <summary>Reads the check-out state of an item.</summary>
    Task<CheckOutState> GetCheckOutStateAsync(ItemId item, CancellationToken cancellationToken);

    /// <summary>Checks the item out to the signed-in account and returns it as now reported.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.CheckedOut"/> when it is already checked out, by the caller or by somebody else.</exception>
    Task<StorageItem> CheckOutAsync(ItemId item, CancellationToken cancellationToken);

    /// <summary>Checks the item in, making the uploaded content visible to others, and returns it as now reported.</summary>
    /// <param name="item">Handle of the item.</param>
    /// <param name="request">Comment and version kind; <c>null</c> for the service's defaults.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.CheckedOut"/> when the caller does not hold the check-out or the service refuses the check-in.</exception>
    Task<StorageItem> CheckInAsync(ItemId item, CheckInRequest? request, CancellationToken cancellationToken);

    /// <summary>Gives up the check-out and discards the changes made under it; returns the item as now reported.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.CheckedOut"/> when the caller does not hold the check-out.</exception>
    Task<StorageItem> UndoCheckOutAsync(ItemId item, CancellationToken cancellationToken);
}
