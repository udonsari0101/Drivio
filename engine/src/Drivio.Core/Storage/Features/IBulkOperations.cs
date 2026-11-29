namespace Drivio.Core.Storage;

/// <summary>The kinds of multi-item operation, also used to label progress.</summary>
public enum BulkOperationKind
{
    /// <summary>Copy inside the store.</summary>
    Copy = 0,

    /// <summary>Move inside the store.</summary>
    Move = 1,

    /// <summary>Delete from the store.</summary>
    Delete = 2,

    /// <summary>Copy from the local computer into the store (performed by the engine, not by a provider feature).</summary>
    Upload = 3,

    /// <summary>Copy from the store to the local computer (performed by the engine, not by a provider feature).</summary>
    Download = 4,
}

/// <summary>Which multi-item operations a provider performs on the server.</summary>
[Flags]
public enum BulkActions
{
    /// <summary>None.</summary>
    None = 0,

    /// <summary><see cref="IBulkOperations.CopyAsync"/>.</summary>
    Copy = 1 << 0,

    /// <summary><see cref="IBulkOperations.MoveAsync"/>.</summary>
    Move = 1 << 1,

    /// <summary><see cref="IBulkOperations.DeleteAsync"/>.</summary>
    Delete = 1 << 2,
}

/// <summary>
/// What a multi-item copy or move does when a destination name is taken - the three choices of the per-drive
/// "quick copy / move / delete" option.
/// </summary>
public enum BulkConflictPolicy
{
    /// <summary>Replace the existing destination item. Folders are merged: children are processed one by one with the same rule.</summary>
    Overwrite = 0,

    /// <summary>Keep both: the incoming item gets a different name.</summary>
    Rename = 1,

    /// <summary>Leave the destination as it is and do not process the incoming item (<see cref="BulkItemOutcome.Skipped"/>).</summary>
    Skip = 2,
}

/// <summary>Phase of a multi-item operation, reported with every progress update.</summary>
public enum BulkOperationState
{
    /// <summary>Counting items and bytes; totals are not final yet.</summary>
    Preparing = 0,

    /// <summary>Totals are known and the first item is about to be processed.</summary>
    Started = 1,

    /// <summary>Items are being processed.</summary>
    Running = 2,

    /// <summary>All items were processed (some may have failed or been skipped).</summary>
    Completed = 3,

    /// <summary>The operation stopped early because of a failure that affects all remaining items.</summary>
    Failed = 4,
}

/// <summary>A progress snapshot of a multi-item operation. Counts are cumulative and never decrease, totals may grow while folders are being expanded.</summary>
public sealed record BulkProgress
{
    /// <summary>Which operation is running.</summary>
    public required BulkOperationKind Operation { get; init; }

    /// <summary>The phase.</summary>
    public required BulkOperationState State { get; init; }

    /// <summary>Number of items to process, as far as known; 0 while preparing.</summary>
    public long ItemsTotal { get; init; }

    /// <summary>Number of items finished (succeeded, skipped or failed).</summary>
    public long ItemsDone { get; init; }

    /// <summary>Number of bytes to process, as far as known; 0 for deletes and while unknown.</summary>
    public long BytesTotal { get; init; }

    /// <summary>Number of bytes processed.</summary>
    public long BytesDone { get; init; }

    /// <summary>Name or display path of the item being processed; <c>null</c> between items.</summary>
    public string? CurrentSource { get; init; }

    /// <summary>Name or display path of where the current item goes; <c>null</c> for deletes.</summary>
    public string? CurrentDestination { get; init; }
}

/// <summary>What happened to one requested item.</summary>
public enum BulkItemOutcome
{
    /// <summary>Processed completely (for folders: including everything below).</summary>
    Succeeded = 0,

    /// <summary>Not processed because of <see cref="BulkConflictPolicy.Skip"/>.</summary>
    Skipped = 1,

    /// <summary>Failed, or for folders partly failed; <see cref="BulkItemResult.Error"/> tells why.</summary>
    Failed = 2,

    /// <summary>Not reached because the operation was cancelled or stopped early.</summary>
    NotProcessed = 3,
}

/// <summary>The result for one requested top-level item.</summary>
/// <param name="Source">The handle that was passed in.</param>
/// <param name="Outcome">What happened.</param>
/// <param name="Result">The copied or moved item in its new place, when it succeeded and the service reports it; <c>null</c> otherwise.</param>
/// <param name="Error">The first failure for this item when <paramref name="Outcome"/> is <see cref="BulkItemOutcome.Failed"/>.</param>
public sealed record BulkItemResult(ItemId Source, BulkItemOutcome Outcome, StorageItem? Result = null, StorageError? Error = null);

/// <summary>The result of a multi-item operation: one entry per requested item, in request order.</summary>
/// <param name="Items">Per-item outcomes.</param>
public sealed record BulkResult(IReadOnlyList<BulkItemResult> Items)
{
    /// <summary><c>true</c> when every item succeeded or was skipped.</summary>
    public bool IsCompleteSuccess
    {
        get
        {
            foreach (BulkItemResult item in Items)
            {
                if (item.Outcome is BulkItemOutcome.Failed or BulkItemOutcome.NotProcessed)
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>Number of items with the given outcome.</summary>
    public int Count(BulkItemOutcome outcome)
    {
        int count = 0;
        foreach (BulkItemResult item in Items)
        {
            if (item.Outcome == outcome)
            {
                count++;
            }
        }

        return count;
    }
}

/// <summary>
/// A whole-call storage failure after a bulk operation may have completed some requested items. The result
/// preserves confirmed outcomes; entries whose server outcome is unknown are failed with an unknown error.
/// </summary>
public sealed class BulkPartialStorageException : StorageException
{
    /// <summary>Wraps the whole-call failure with the per-item outcomes confirmed before it occurred.</summary>
    public BulkPartialStorageException(StorageException cause, BulkResult partialResult)
        : base(cause?.Kind ?? throw new ArgumentNullException(nameof(cause)), cause.Message, cause)
    {
        PartialResult = partialResult ?? throw new ArgumentNullException(nameof(partialResult));
        IsTransient = cause.IsTransient;
        RetryAfter = cause.RetryAfter;
        ItemId = cause.ItemId;
        Path = cause.Path;
        ProviderCode = cause.ProviderCode;
        ProviderMessage = cause.ProviderMessage;
        SettingKey = cause.SettingKey;
        DetailKey = cause.DetailKey;
    }

    /// <summary>Confirmed outcomes, unknown in-flight items and items not reached.</summary>
    public BulkResult PartialResult { get; }
}

/// <summary>A cancellation after some bulk items have completed, carrying their confirmed outcomes.</summary>
public sealed class BulkPartialCancellationException : OperationCanceledException
{
    /// <summary>Wraps a cancellation with the per-item outcomes confirmed before it occurred.</summary>
    public BulkPartialCancellationException(OperationCanceledException cause, BulkResult partialResult,
        CancellationToken cancellationToken)
        : base(cause?.Message, cause, cancellationToken)
    {
        PartialResult = partialResult ?? throw new ArgumentNullException(nameof(partialResult));
    }

    /// <summary>Confirmed outcomes, unknown in-flight items and items not reached.</summary>
    public BulkResult PartialResult { get; }
}

/// <summary>Options of <see cref="IBulkOperations.CopyAsync"/> and <see cref="IBulkOperations.MoveAsync"/>.</summary>
public sealed record BulkTransferOptions
{
    /// <summary>What to do when a destination name is taken.</summary>
    public BulkConflictPolicy Conflict { get; init; } = BulkConflictPolicy.Overwrite;

    /// <summary>Upper bound of items the provider works on at once; the provider also respects <see cref="ProviderLimits.MaxConcurrency"/>. <c>null</c> lets the provider choose.</summary>
    public int? MaxParallelism { get; init; }
}

/// <summary>Options of <see cref="IBulkOperations.DeleteAsync"/>.</summary>
public sealed record BulkDeleteOptions
{
    /// <summary>Trash or permanent, with the meaning of <see cref="DeleteOptions.Mode"/>.</summary>
    public DeleteMode Mode { get; init; } = DeleteMode.Default;

    /// <summary>Upper bound of items the provider works on at once; <c>null</c> lets the provider choose.</summary>
    public int? MaxParallelism { get; init; }
}

/// <summary>
/// Multi-item copy, move and delete carried out on the server, with progress - the provider side of the
/// "quick copy / move / delete" option. Feature of providers with
/// <see cref="ProviderCapabilities.BulkOperations"/>; obtained through <see cref="IStorageProvider.GetFeature{TFeature}"/>.
/// </summary>
/// <remarks>
/// <para>
/// A provider implements this interface when its service has something better than one request per item
/// (batch endpoints, bulk delete, asynchronous server jobs, command execution on the server). For every other
/// provider the engine offers the same operations by driving <see cref="IStorageProvider.CopyAsync"/>,
/// <see cref="IStorageProvider.MoveAsync"/> and <see cref="IStorageProvider.DeleteAsync"/> item by item, so
/// the absence of this feature does not disable the option.
/// </para>
/// <para>
/// Folders are processed with everything below them. The operations are not transactional: items finished
/// before a failure or a cancellation stay done. A failure of one item does not stop the others; it is
/// recorded in the result. The returned task only faults for failures that affect the whole call
/// (connection-level kinds, <see cref="StorageErrorKind.NotSupported"/>, destination folder missing) and for
/// cancellation (<see cref="OperationCanceledException"/>). When a provider can identify confirmed per-item
/// outcomes before such a failure, it may throw <see cref="BulkPartialStorageException"/> or
/// <see cref="BulkPartialCancellationException"/> with those outcomes. Unknown in-flight items are reported
/// as failed, while items not started are <see cref="BulkItemOutcome.NotProcessed"/>.
/// </para>
/// <para>
/// Progress callbacks arrive on arbitrary threads, in order, a few times per second at most; the last one
/// has <see cref="BulkOperationState.Completed"/> or <see cref="BulkOperationState.Failed"/>.
/// </para>
/// </remarks>
public interface IBulkOperations : IStorageFeature
{
    /// <summary>Which of the three operations this connection performs. Constant after connect.</summary>
    BulkActions SupportedActions { get; }

    /// <summary>Copies items into a folder of the same store.</summary>
    /// <param name="items">Handles of the files and folders to copy; not empty, no duplicates.</param>
    /// <param name="destinationFolder">Handle of the folder that receives the copies.</param>
    /// <param name="options">Conflict rule and parallelism; <c>null</c> for overwrite and provider-chosen parallelism.</param>
    /// <param name="progress">Receives progress snapshots; may be <c>null</c>.</param>
    /// <param name="cancellationToken">Stops after the items in flight.</param>
    Task<BulkResult> CopyAsync(
        IReadOnlyList<ItemId> items,
        ItemId destinationFolder,
        BulkTransferOptions? options,
        IProgress<BulkProgress>? progress,
        CancellationToken cancellationToken);

    /// <summary>Moves items into a folder of the same store. Parameters as for <see cref="CopyAsync"/>.</summary>
    Task<BulkResult> MoveAsync(
        IReadOnlyList<ItemId> items,
        ItemId destinationFolder,
        BulkTransferOptions? options,
        IProgress<BulkProgress>? progress,
        CancellationToken cancellationToken);

    /// <summary>Deletes items, folders with everything below them.</summary>
    /// <param name="items">Handles of the files and folders to delete; not empty, no duplicates.</param>
    /// <param name="options">Trash or permanent, parallelism; <c>null</c> for the service's ordinary delete.</param>
    /// <param name="progress">Receives progress snapshots; may be <c>null</c>.</param>
    /// <param name="cancellationToken">Stops after the items in flight.</param>
    Task<BulkResult> DeleteAsync(
        IReadOnlyList<ItemId> items,
        BulkDeleteOptions? options,
        IProgress<BulkProgress>? progress,
        CancellationToken cancellationToken);
}
