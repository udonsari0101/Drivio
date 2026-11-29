namespace Drivio.Core.Storage;

/// <summary>What the trash of a service lets a client do.</summary>
[Flags]
public enum TrashActions
{
    /// <summary>Nothing beyond deleting into the trash.</summary>
    None = 0,

    /// <summary>The content of the trash can be listed.</summary>
    List = 1 << 0,

    /// <summary>A trashed item can be put back where it was.</summary>
    Restore = 1 << 1,

    /// <summary>A trashed item can be restored into a folder and under a name chosen by the caller.</summary>
    RestoreElsewhere = 1 << 2,

    /// <summary>A single trashed item can be removed for good.</summary>
    DeleteItem = 1 << 3,

    /// <summary>The whole trash can be emptied in one call.</summary>
    Empty = 1 << 4,
}

/// <summary>One item in the trash.</summary>
public sealed record TrashEntry
{
    /// <summary>
    /// The trashed item. Its <see cref="StorageItem.Id"/> is the handle to pass to
    /// <see cref="ITrashOperations.RestoreAsync"/> and <see cref="ITrashOperations.DeleteFromTrashAsync"/>;
    /// it carries <see cref="ItemFlags.Trashed"/>. The handle is not valid for the ordinary provider members.
    /// </summary>
    public required StorageItem Item { get; init; }

    /// <summary>Handle of the folder the item was deleted from, when the service remembers it.</summary>
    public ItemId? OriginalParentId { get; init; }

    /// <summary>Display path of the place the item was deleted from, relative to the store ('/'-separated), when known.</summary>
    public string? OriginalPath { get; init; }

    /// <summary>When the item was trashed (UTC); <c>null</c> when unknown.</summary>
    public DateTimeOffset? TrashedUtc { get; init; }

    /// <summary>When the service will purge the item on its own (UTC); <c>null</c> when unknown or never.</summary>
    public DateTimeOffset? PurgeUtc { get; init; }

    /// <summary>Who deleted the item, when the service tells.</summary>
    public string? DeletedBy { get; init; }
}

/// <summary>One page of a trash listing.</summary>
/// <param name="Entries">The entries of this page, in the service's order (usually most recently trashed first).</param>
/// <param name="ContinuationToken">Token for the next page, or <c>null</c> on the last page.</param>
public sealed record TrashPage(IReadOnlyList<TrashEntry> Entries, string? ContinuationToken);

/// <summary>Options of <see cref="ITrashOperations.ListTrashAsync"/>.</summary>
public sealed record TrashListOptions
{
    /// <summary>Upper bound of entries per page; <c>null</c> for the service's native size.</summary>
    public int? PageSize { get; init; }

    /// <summary>Resumes after the page that returned this token.</summary>
    public string? ContinuationToken { get; init; }

    /// <summary>
    /// Only items that were deleted from this folder or from below it. <c>null</c> lists everything that was
    /// deleted from the part of the store the drive shows. Services that cannot filter return everything they
    /// can attribute to the drive's root.
    /// </summary>
    public ItemId? OriginalFolder { get; init; }
}

/// <summary>Options of <see cref="ITrashOperations.RestoreAsync"/>.</summary>
public sealed record RestoreOptions
{
    /// <summary>Restore into this folder instead of the original one. Needs <see cref="TrashActions.RestoreElsewhere"/>.</summary>
    public ItemId? Parent { get; init; }

    /// <summary>Restore under this name instead of the original one. Needs <see cref="TrashActions.RestoreElsewhere"/>.</summary>
    public string? Name { get; init; }

    /// <summary>What to do when the name is taken at the destination. <see cref="ConflictPolicy.Replace"/> is not offered by most services and then fails with <see cref="StorageErrorKind.NotSupported"/>.</summary>
    public ConflictPolicy Conflict { get; init; } = ConflictPolicy.Fail;
}

/// <summary>
/// Access to the service's trash (recycle bin, rubbish bin): view, restore, delete for good, empty.
/// Feature of providers with <see cref="ProviderCapabilities.Trash"/>; obtained through
/// <see cref="IStorageProvider.GetFeature{TFeature}"/>.
/// </summary>
/// <remarks>
/// Items reach the trash through <see cref="IStorageProvider.DeleteAsync"/> with <see cref="DeleteMode.Default"/>
/// or <see cref="DeleteMode.Trash"/>. Handles of trashed items are only meaningful to this interface.
/// </remarks>
public interface ITrashOperations : IStorageFeature
{
    /// <summary>Which of the members below work on this connection. Constant after connect.</summary>
    TrashActions SupportedActions { get; }

    /// <summary>
    /// Enumerates the trash page by page. Needs <see cref="TrashActions.List"/>.
    /// </summary>
    /// <param name="options">Paging and filter; <c>null</c> for everything from the first page.</param>
    /// <param name="cancellationToken">Cancels the enumeration.</param>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.NotSupported"/> without the action, or a connection-level kind.</exception>
    IAsyncEnumerable<TrashPage> ListTrashAsync(TrashListOptions? options, CancellationToken cancellationToken);

    /// <summary>
    /// Takes an item out of the trash and returns it as a live item with its (possibly new) handle.
    /// Needs <see cref="TrashActions.Restore"/>.
    /// </summary>
    /// <param name="trashedItem">Handle from <see cref="TrashEntry.Item"/>.</param>
    /// <param name="options">Destination override and conflict rule; <c>null</c> restores to the original place and fails on a collision.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.NotFound"/> (no longer in the trash, or the original folder is gone and no
    /// destination was given), <see cref="StorageErrorKind.AlreadyExists"/>, <see cref="StorageErrorKind.NotSupported"/>,
    /// <see cref="StorageErrorKind.QuotaExceeded"/>, or a connection-level kind.
    /// </exception>
    Task<StorageItem> RestoreAsync(ItemId trashedItem, RestoreOptions? options, CancellationToken cancellationToken);

    /// <summary>
    /// Removes one trashed item for good. Needs <see cref="TrashActions.DeleteItem"/>. Succeeds silently when
    /// the item is no longer in the trash.
    /// </summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.NotSupported"/> without the action, or a connection-level kind.</exception>
    Task DeleteFromTrashAsync(ItemId trashedItem, CancellationToken cancellationToken);

    /// <summary>
    /// Removes everything in the trash for good. Needs <see cref="TrashActions.Empty"/>. The whole account's
    /// trash is emptied on services that cannot restrict the operation to the drive's root; the user interface
    /// says so before calling. Completes when the service accepted the request; purging may continue in the background.
    /// </summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.NotSupported"/> without the action, or a connection-level kind.</exception>
    Task EmptyTrashAsync(CancellationToken cancellationToken);
}
