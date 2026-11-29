using Drivio.Core.FileSystem;
using Drivio.Core.Storage;
using Drivio.Providers.Swift.Protocol;

namespace Drivio.Providers.Swift;

/// <summary>
/// Multi-item copy, move and delete on the server with progress: deletes go out through the cluster's bulk
/// delete (up to 1,000 objects per request; large objects with their segments), copies and moves run object
/// by object on the server (several at a time) without a byte passing through this computer. A folder rename
/// is a move of every object below its prefix.
/// </summary>
internal sealed class SwiftBulkOperations : IBulkOperations
{
    private readonly SwiftStorageProvider _provider;

    public SwiftBulkOperations(SwiftStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public BulkActions SupportedActions => BulkActions.Copy | BulkActions.Move | BulkActions.Delete;

    /// <inheritdoc />
    public Task<BulkResult> CopyAsync(IReadOnlyList<ItemId> items, ItemId destinationFolder, BulkTransferOptions? options, IProgress<BulkProgress>? progress, CancellationToken cancellationToken) =>
        TransferAsync(BulkOperationKind.Copy, items, destinationFolder, options, progress, cancellationToken);

    /// <inheritdoc />
    public Task<BulkResult> MoveAsync(IReadOnlyList<ItemId> items, ItemId destinationFolder, BulkTransferOptions? options, IProgress<BulkProgress>? progress, CancellationToken cancellationToken) =>
        TransferAsync(BulkOperationKind.Move, items, destinationFolder, options, progress, cancellationToken);

    /// <inheritdoc />
    public async Task<BulkResult> DeleteAsync(IReadOnlyList<ItemId> items, BulkDeleteOptions? options, IProgress<BulkProgress>? progress, CancellationToken cancellationToken)
    {
        CheckItems(items);
        SwiftSession session = _provider.RequireSession();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new BulkDeleteOptions();
        if (options.Mode == DeleteMode.Trash)
        {
            throw StorageException.NotSupported("moving items to a trash");
        }

        var reporter = new BulkReporter(BulkOperationKind.Delete, progress, _provider.Clock);
        var results = new BulkItemResult?[items.Count];
        var plainFiles = new List<(int Index, ObjectRef Target)>();
        var largeFiles = new Dictionary<int, ObjectHead>();
        var folders = new List<int>();

        // Preparing: find what each item is and count objects.
        for (int index = 0; index < items.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ItemId item = items[index];
            if (SwiftPaths.IsRoot(item))
            {
                results[index] = Failed(item, StorageException.AccessDenied("deleting the root folder", item));
                continue;
            }

            try
            {
                if (SwiftPaths.IsFolder(item))
                {
                    List<SwiftObjectEntry> tree = await _provider.CollectTreeAsync(session, item, cancellationToken).ConfigureAwait(false);
                    folders.Add(index);
                    reporter.Grow(Math.Max(1, tree.Count), 0, item);
                    continue;
                }

                ObjectHead? head = await _provider.HeadAsync(session, SwiftPaths.ToName(item), item, cancellationToken).ConfigureAwait(false);
                if (head is null || head.IsDirectoryMarker)
                {
                    results[index] = new BulkItemResult(item, BulkItemOutcome.Succeeded);
                    continue;
                }

                if (head.IsLargeObject)
                {
                    largeFiles[index] = head;
                }
                else
                {
                    plainFiles.Add((index, new ObjectRef(session.Container, head.Name)));
                }

                reporter.Grow(1, 0, item);
            }
            catch (StorageException exception) when (!AffectsWholeCall(exception))
            {
                results[index] = Failed(item, exception);
            }
        }

        reporter.Start();
        var parents = new HashSet<ItemId>();

        // Plain files together, in batches.
        if (plainFiles.Count > 0 && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                await _provider.DeleteObjectsAsync(session, [.. plainFiles.Select(file => file.Target)], count => reporter.Advance(count, 0), cancellationToken).ConfigureAwait(false);
                foreach ((int index, _) in plainFiles)
                {
                    results[index] = new BulkItemResult(items[index], BulkItemOutcome.Succeeded);
                    AddParent(parents, items[index]);
                }
            }
            catch (StorageException exception) when (!AffectsWholeCall(exception))
            {
                foreach ((int index, _) in plainFiles)
                {
                    results[index] = Failed(items[index], exception);
                }
            }
        }

        foreach ((int index, ObjectHead head) in largeFiles)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            reporter.Current(items[index], null);
            try
            {
                await _provider.DeleteLargeObjectAsync(session, head, items[index], cancellationToken).ConfigureAwait(false);
                reporter.Advance(1, 0);
                results[index] = new BulkItemResult(items[index], BulkItemOutcome.Succeeded);
                AddParent(parents, items[index]);
            }
            catch (StorageException exception) when (!AffectsWholeCall(exception))
            {
                results[index] = Failed(items[index], exception);
            }
        }

        foreach (int index in folders)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            reporter.Current(items[index], null);
            try
            {
                await _provider.DeleteTreeAsync(session, items[index], count => reporter.Advance(count, 0), cancellationToken).ConfigureAwait(false);
                results[index] = new BulkItemResult(items[index], BulkItemOutcome.Succeeded);
                AddParent(parents, items[index]);
            }
            catch (StorageException exception) when (!AffectsWholeCall(exception))
            {
                results[index] = Failed(items[index], exception);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        foreach (ItemId parent in parents)
        {
            await _provider.KeepFolderAsync(session, parent, cancellationToken).ConfigureAwait(false);
        }

        reporter.Finish(failed: false);
        return new BulkResult([.. results.Select((result, index) => result ?? new BulkItemResult(items[index], BulkItemOutcome.NotProcessed))]);
    }

    private async Task<BulkResult> TransferAsync(
        BulkOperationKind kind,
        IReadOnlyList<ItemId> items,
        ItemId destinationFolder,
        BulkTransferOptions? options,
        IProgress<BulkProgress>? progress,
        CancellationToken cancellationToken)
    {
        CheckItems(items);
        SwiftPaths.Validate(destinationFolder, nameof(destinationFolder));
        SwiftSession session = _provider.RequireSession();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new BulkTransferOptions();
        if (!SwiftPaths.IsFolder(destinationFolder))
        {
            throw StorageException.WrongItemType(destinationFolder, ItemKind.Folder);
        }

        if (!await _provider.FolderExistsAsync(session, destinationFolder, cancellationToken).ConfigureAwait(false))
        {
            throw StorageException.NotFound(destinationFolder);
        }

        var reporter = new BulkReporter(kind, progress, _provider.Clock);
        var results = new BulkItemResult?[items.Count];
        var plans = new SwiftStorageProvider.TransferPlan?[items.Count];

        // Preparing: resolve every destination under the conflict rule and count objects and bytes.
        for (int index = 0; index < items.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ItemId item = items[index];
            try
            {
                SwiftStorageProvider.TransferPlan? plan = await PlanAsync(session, kind, item, destinationFolder, options.Conflict, cancellationToken).ConfigureAwait(false);
                if (plan is null)
                {
                    results[index] = new BulkItemResult(item, BulkItemOutcome.Skipped);
                    continue;
                }

                if (plan.Unchanged)
                {
                    results[index] = new BulkItemResult(item, BulkItemOutcome.Succeeded, plan.Source);
                    continue;
                }

                plans[index] = plan;
                if (SwiftPaths.IsFolder(item))
                {
                    List<SwiftObjectEntry> tree = await _provider.CollectTreeAsync(session, item, cancellationToken).ConfigureAwait(false);
                    reporter.Grow(tree.Count, tree.Sum(entry => entry.Bytes ?? 0), item);
                }
                else
                {
                    reporter.Grow(1, plan.Source.Size ?? 0, item);
                }
            }
            catch (StorageException exception) when (!AffectsWholeCall(exception))
            {
                results[index] = Failed(item, exception);
            }
        }

        reporter.Start();
        for (int index = 0; index < items.Count; index++)
        {
            if (plans[index] is not { } plan || results[index] is not null)
            {
                continue;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            reporter.Current(plan.Source.Id, plan.Destination);
            var tree = new SwiftStorageProvider.TreeProgress((count, bytes) => reporter.SetPart(count, bytes));
            try
            {
                StorageItem result = kind == BulkOperationKind.Move
                    ? await _provider.MoveResolvedAsync(session, plan, tree, cancellationToken).ConfigureAwait(false)
                    : await _provider.CopyResolvedAsync(session, plan, tree, cancellationToken).ConfigureAwait(false);
                results[index] = new BulkItemResult(plan.Source.Id, BulkItemOutcome.Succeeded, result);
            }
            catch (StorageException exception) when (!AffectsWholeCall(exception))
            {
                results[index] = Failed(plan.Source.Id, exception);
            }
            finally
            {
                reporter.CommitPart();
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        reporter.Finish(failed: false);
        return new BulkResult([.. results.Select((result, index) => result ?? new BulkItemResult(items[index], BulkItemOutcome.NotProcessed))]);
    }

    /// <summary>
    /// Resolves one item of a copy or move; <c>null</c> when it is to be skipped. With "overwrite" a folder
    /// is merged into an existing folder of the same name.
    /// </summary>
    private async Task<SwiftStorageProvider.TransferPlan?> PlanAsync(
        SwiftSession session,
        BulkOperationKind kind,
        ItemId item,
        ItemId destinationFolder,
        BulkConflictPolicy conflict,
        CancellationToken cancellationToken)
    {
        SwiftPaths.Validate(item, nameof(item));
        string name = SwiftPaths.NameOf(item);
        bool isFolder = SwiftPaths.IsFolder(item);
        ItemId sameName = SwiftPaths.Child(destinationFolder, name, isFolder);

        if (sameName == item)
        {
            if (kind == BulkOperationKind.Move)
            {
                StorageItem current = await _provider.TryGetItemAsync(item, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
                return new SwiftStorageProvider.TransferPlan(current, item, null, null, Unchanged: true);
            }

            // A copy into the item's own folder keeps both.
            return await _provider.PlanTransferAsync(session, item, destinationFolder, name, ConflictPolicy.Rename, null, cancellationToken).ConfigureAwait(false);
        }

        switch (conflict)
        {
            case BulkConflictPolicy.Rename:
                return await _provider.PlanTransferAsync(session, item, destinationFolder, name, ConflictPolicy.Rename, null, cancellationToken).ConfigureAwait(false);

            case BulkConflictPolicy.Skip:
                try
                {
                    return await _provider.PlanTransferAsync(session, item, destinationFolder, name, ConflictPolicy.Fail, null, cancellationToken).ConfigureAwait(false);
                }
                catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists)
                {
                    return null;
                }

            default:
                if (!isFolder)
                {
                    return await _provider.PlanTransferAsync(session, item, destinationFolder, name, ConflictPolicy.Replace, null, cancellationToken).ConfigureAwait(false);
                }

                if (SwiftPaths.IsSelfOrBelow(item, destinationFolder))
                {
                    throw StorageException.Conflict(item, "a folder cannot be moved or copied into itself");
                }

                // Merge: every object goes to the same place below the existing folder, replacing what is there.
                StorageItem source = await _provider.ProbeFolderAsync(session, item, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
                session.CheckNewName(destinationFolder, name, isFolder: true);
                return new SwiftStorageProvider.TransferPlan(source, sameName, null, null, Unchanged: false);
        }
    }

    private static void AddParent(HashSet<ItemId> parents, ItemId item)
    {
        if (SwiftPaths.ParentOf(item) is { } parent)
        {
            parents.Add(parent);
        }
    }

    private static void CheckItems(IReadOnlyList<ItemId> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
        {
            throw new ArgumentException("At least one item is required.", nameof(items));
        }

        var seen = new HashSet<ItemId>();
        foreach (ItemId item in items)
        {
            SwiftPaths.Validate(item, nameof(items));
            if (!seen.Add(item))
            {
                throw new ArgumentException($"'{item}' is listed twice.", nameof(items));
            }
        }
    }

    /// <summary>Failures that concern the connection rather than one item stop the whole call.</summary>
    private static bool AffectsWholeCall(StorageException exception) =>
        exception.Kind.AffectsConnection() || exception.Kind is StorageErrorKind.Timeout or StorageErrorKind.Throttled;

    private static BulkItemResult Failed(ItemId item, StorageException exception) =>
        new(item, BulkItemOutcome.Failed, null, exception.ToError());

    /// <summary>Builds and throttles the progress snapshots of one operation; reports are delivered in order.</summary>
    private sealed class BulkReporter
    {
        private readonly BulkOperationKind _kind;
        private readonly IProgress<BulkProgress>? _sink;
        private readonly TimeProvider _clock;
        private readonly object _gate = new();
        private readonly TimeSpan _interval = TimeSpan.FromMilliseconds(EngineLimits.DefaultTransferProgressIntervalMilliseconds);
        private BulkOperationState _state = BulkOperationState.Preparing;
        private long _itemsTotal;
        private long _bytesTotal;
        private long _itemsDone;
        private long _bytesDone;
        private long _partItems;
        private long _partBytes;
        private string? _source;
        private string? _destination;
        private long _lastReport;

        public BulkReporter(BulkOperationKind kind, IProgress<BulkProgress>? sink, TimeProvider clock)
        {
            _kind = kind;
            _sink = sink;
            _clock = clock;
            Report(force: true);
        }

        public void Grow(long items, long bytes, ItemId current)
        {
            lock (_gate)
            {
                _itemsTotal += items;
                _bytesTotal += bytes;
                _source = current.Value;
            }

            Report(force: false);
        }

        public void Start()
        {
            lock (_gate)
            {
                _state = BulkOperationState.Started;
                _source = null;
            }

            Report(force: true);
            lock (_gate)
            {
                _state = BulkOperationState.Running;
            }
        }

        public void Current(ItemId source, ItemId? destination)
        {
            lock (_gate)
            {
                _source = source.Value;
                _destination = destination?.Value;
            }

            Report(force: false);
        }

        public void Advance(long items, long bytes)
        {
            lock (_gate)
            {
                _itemsDone += items;
                _bytesDone += bytes;
            }

            Report(force: false);
        }

        /// <summary>Progress inside the current top-level item (cumulative for that item).</summary>
        public void SetPart(long items, long bytes)
        {
            lock (_gate)
            {
                _partItems = Math.Max(_partItems, items);
                _partBytes = Math.Max(_partBytes, bytes);
            }

            Report(force: false);
        }

        /// <summary>Folds the current item's progress into the totals.</summary>
        public void CommitPart()
        {
            lock (_gate)
            {
                _itemsDone += _partItems;
                _bytesDone += _partBytes;
                _partItems = 0;
                _partBytes = 0;
            }
        }

        public void Finish(bool failed)
        {
            lock (_gate)
            {
                _state = failed ? BulkOperationState.Failed : BulkOperationState.Completed;
                _source = null;
                _destination = null;
            }

            Report(force: true);
        }

        private void Report(bool force)
        {
            if (_sink is null)
            {
                return;
            }

            lock (_gate)
            {
                long now = _clock.GetTimestamp();
                if (!force && _lastReport != 0 && _clock.GetElapsedTime(_lastReport, now) < _interval)
                {
                    return;
                }

                _lastReport = now;
                long done = _itemsDone + _partItems;
                _sink.Report(new BulkProgress
                {
                    Operation = _kind,
                    State = _state,
                    ItemsTotal = _state == BulkOperationState.Preparing ? 0 : Math.Max(_itemsTotal, done),
                    ItemsDone = done,
                    BytesTotal = _state == BulkOperationState.Preparing ? 0 : Math.Max(_bytesTotal, _bytesDone + _partBytes),
                    BytesDone = _bytesDone + _partBytes,
                    CurrentSource = _source,
                    CurrentDestination = _destination,
                });
            }
        }
    }
}
