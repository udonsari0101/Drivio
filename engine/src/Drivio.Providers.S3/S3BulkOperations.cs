using Amazon.S3;
using Amazon.S3.Model;
using Drivio.Core.FileSystem;
using Drivio.Core.Storage;

namespace Drivio.Providers.S3;

/// <summary>
/// Multi-item copy, move and delete on the server with progress: deletes go out in batches of up to 1,000
/// objects, copies and moves run object by object on the server (several at a time) without a byte passing
/// through this computer. A folder rename is a move of every object below its prefix.
/// </summary>
internal sealed class S3BulkOperations : IBulkOperations
{
    private readonly S3StorageProvider _provider;

    public S3BulkOperations(S3StorageProvider provider) => _provider = provider;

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
        S3Session session = _provider.RequireSession();
        options ??= new BulkDeleteOptions();
        if (options.Mode == DeleteMode.Trash)
        {
            throw StorageException.NotSupported("moving items to a trash");
        }

        var reporter = new BulkReporter(BulkOperationKind.Delete, progress, _provider.Clock);
        var results = new BulkItemResult?[items.Count];
        var plans = new List<string>?[items.Count];

        // Preparing: expand folders into their objects.
        for (int index = 0; index < items.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ItemId item = items[index];
            if (S3Keys.IsRoot(item))
            {
                results[index] = Failed(item, StorageException.AccessDenied("deleting the root folder", item));
                continue;
            }

            try
            {
                plans[index] = S3Keys.IsFolder(item)
                    ? [.. (await _provider.CollectTreeAsync(session, item, cancellationToken).ConfigureAwait(false)).Select(entry => entry.Key)]
                    : [session.Keys.ToKey(item)];
                reporter.Grow(plans[index]!.Count, 0, item);
            }
            catch (StorageException exception) when (!AffectsWholeCall(exception))
            {
                results[index] = Failed(item, exception);
            }
        }

        reporter.Start();
        var parents = new HashSet<ItemId>();
        for (int index = 0; index < items.Count; index++)
        {
            if (results[index] is not null)
            {
                continue;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            ItemId item = items[index];
            if (!S3Keys.IsFolder(item))
            {
                // Keep folder trees on their existing recursive path. Adjacent selected files can share
                // one S3 DeleteObjects request without changing a folder's prefix or marker handling.
                var batch = new List<(int Index, ItemId Item, string Key)>();
                int next = index;
                for (; next < items.Count && batch.Count < S3Constants.MaxKeysPerRequest; next++)
                {
                    if (results[next] is not null)
                        continue;
                    if (S3Keys.IsFolder(items[next]))
                        break;
                    batch.Add((next, items[next], plans[next]![0]));
                }

                reporter.Current(item, null);
                IReadOnlyList<StorageException?> failures = await DeleteFilesAsync(session, batch, cancellationToken).ConfigureAwait(false);
                for (int part = 0; part < batch.Count; part++)
                {
                    (int position, ItemId selected, _) = batch[part];
                    if (failures[part] is { } failure)
                    {
                        results[position] = Failed(selected, failure);
                        continue;
                    }

                    results[position] = new BulkItemResult(selected, BulkItemOutcome.Succeeded);
                    reporter.Advance(1, 0);
                    if (S3Keys.ParentOf(selected) is { } parent)
                        parents.Add(parent);
                }

                index = next - 1;
                continue;
            }

            reporter.Current(item, null);
            try
            {
                await _provider.DeleteKeysAsync(session, plans[index]!, count => reporter.Advance(count, 0), cancellationToken).ConfigureAwait(false);
                results[index] = new BulkItemResult(item, BulkItemOutcome.Succeeded);
                if (S3Keys.ParentOf(item) is { } parent)
                {
                    parents.Add(parent);
                }
            }
            catch (StorageException exception) when (!AffectsWholeCall(exception))
            {
                results[index] = Failed(item, exception);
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

    /// <summary>Deletes selected files together, retaining one explicit outcome for every requested key.</summary>
    private async Task<IReadOnlyList<StorageException?>> DeleteFilesAsync(
        S3Session session, IReadOnlyList<(int Index, ItemId Item, string Key)> batch, CancellationToken cancellationToken)
    {
        var failures = new StorageException?[batch.Count];
        if (batch.Count > 1 && !session.BatchDeleteUnsupported)
        {
            try
            {
                DeleteObjectsResponse response = await _provider.CallAsync(
                    session,
                    "Deleting selected objects",
                    async (client, watch) =>
                    {
                        try
                        {
                            return await client.DeleteObjectsAsync(new DeleteObjectsRequest
                            {
                                BucketName = session.Bucket,
                                Quiet = false,
                                Objects = [.. batch.Select(entry => new KeyVersion { Key = entry.Key })],
                            }, watch.Token).ConfigureAwait(false);
                        }
                        catch (DeleteObjectsException partial)
                        {
                            return partial.Response;
                        }
                    },
                    cancellationToken).ConfigureAwait(false);

                HashSet<string> deleted = response.DeletedObjects?.Select(entry => entry.Key).ToHashSet(StringComparer.Ordinal)
                    ?? new HashSet<string>(StringComparer.Ordinal);
                Dictionary<string, DeleteError> errors = response.DeleteErrors?
                    .GroupBy(error => error.Key, StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal)
                    ?? new Dictionary<string, DeleteError>(StringComparer.Ordinal);
                for (int part = 0; part < batch.Count; part++)
                {
                    (int _, ItemId item, string key) = batch[part];
                    if (errors.TryGetValue(key, out DeleteError? error))
                    {
                        if (!string.Equals(error.Code, "NoSuchKey", StringComparison.Ordinal))
                            failures[part] = S3Errors.MapDeleteError(error, item);
                    }
                    else if (!deleted.Contains(key))
                    {
                        failures[part] = new StorageException(StorageErrorKind.Unknown,
                            "The S3 delete answer omitted this object's result.") { ItemId = item };
                    }
                }

                return failures;
            }
            catch (StorageException exception) when (S3StorageProvider.IsBatchDeleteRefused(exception))
            {
                session.BatchDeleteUnsupported = true;
            }
            catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound && !S3Errors.IsNoSuchBucket(exception))
            {
                return failures;
            }
            catch (StorageException exception) when (!AffectsWholeCall(exception))
            {
                Array.Fill(failures, exception);
                return failures;
            }
        }

        for (int part = 0; part < batch.Count; part++)
        {
            (_, ItemId item, string key) = batch[part];
            try
            {
                await _provider.DeleteKeyAsync(session, key, item, cancellationToken).ConfigureAwait(false);
            }
            catch (StorageException exception) when (!AffectsWholeCall(exception))
            {
                failures[part] = exception;
            }
        }

        return failures;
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
        S3Keys.Validate(destinationFolder, nameof(destinationFolder));
        S3Session session = _provider.RequireSession();
        options ??= new BulkTransferOptions();
        if (!S3Keys.IsFolder(destinationFolder))
        {
            throw StorageException.WrongItemType(destinationFolder, ItemKind.Folder);
        }

        if (!await _provider.FolderExistsAsync(session, destinationFolder, cancellationToken).ConfigureAwait(false))
        {
            throw StorageException.NotFound(destinationFolder);
        }

        var reporter = new BulkReporter(kind, progress, _provider.Clock);
        var results = new BulkItemResult?[items.Count];
        var plans = new S3StorageProvider.TransferPlan?[items.Count];

        // Preparing: resolve every destination under the conflict rule and count objects and bytes.
        for (int index = 0; index < items.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ItemId item = items[index];
            try
            {
                S3StorageProvider.TransferPlan? plan = await PlanAsync(session, kind, item, destinationFolder, options.Conflict, cancellationToken).ConfigureAwait(false);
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
                if (S3Keys.IsFolder(item))
                {
                    List<S3Object> tree = await _provider.CollectTreeAsync(session, item, cancellationToken).ConfigureAwait(false);
                    reporter.Grow(tree.Count, tree.Sum(entry => entry.Size ?? 0), item);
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
            var tree = new S3StorageProvider.TreeProgress((items, bytes) => reporter.SetPart(items, bytes));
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
    private async Task<S3StorageProvider.TransferPlan?> PlanAsync(
        S3Session session,
        BulkOperationKind kind,
        ItemId item,
        ItemId destinationFolder,
        BulkConflictPolicy conflict,
        CancellationToken cancellationToken)
    {
        S3Keys.Validate(item, nameof(item));
        string name = S3Keys.NameOf(item);
        bool isFolder = S3Keys.IsFolder(item);
        ItemId sameName = S3Keys.Child(destinationFolder, name, isFolder);

        if (sameName == item)
        {
            if (kind == BulkOperationKind.Move)
            {
                StorageItem current = await _provider.TryGetItemAsync(item, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
                return new S3StorageProvider.TransferPlan(current, item, null, null, Unchanged: true);
            }

            // A copy into the item's own folder keeps both.
            return await _provider.PlanTransferAsync(session, item, destinationFolder, name, ConflictPolicy.Rename, null, null, cancellationToken).ConfigureAwait(false);
        }

        switch (conflict)
        {
            case BulkConflictPolicy.Rename:
                return await _provider.PlanTransferAsync(session, item, destinationFolder, name, ConflictPolicy.Rename, null, null, cancellationToken).ConfigureAwait(false);

            case BulkConflictPolicy.Skip:
                try
                {
                    return await _provider.PlanTransferAsync(session, item, destinationFolder, name, ConflictPolicy.Fail, null, null, cancellationToken).ConfigureAwait(false);
                }
                catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists)
                {
                    return null;
                }

            default:
                if (!isFolder)
                {
                    return await _provider.PlanTransferAsync(session, item, destinationFolder, name, ConflictPolicy.Replace, null, null, cancellationToken).ConfigureAwait(false);
                }

                if (S3Keys.IsSelfOrBelow(item, destinationFolder))
                {
                    throw StorageException.Conflict(item, "a folder cannot be moved or copied into itself");
                }

                // Merge: every object goes to the same place below the existing folder, replacing what is there.
                StorageItem source = await _provider.ProbeFolderAsync(session, item, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
                session.Keys.CheckNewName(destinationFolder, name, isFolder: true);
                return new S3StorageProvider.TransferPlan(source, sameName, null, null, Unchanged: false);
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
            S3Keys.Validate(item, nameof(items));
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
                _sink.Report(new BulkProgress
                {
                    Operation = _kind,
                    State = _state,
                    ItemsTotal = _state == BulkOperationState.Preparing ? 0 : _itemsTotal,
                    ItemsDone = Math.Min(_itemsDone + _partItems, Math.Max(_itemsTotal, _itemsDone + _partItems)),
                    BytesTotal = _state == BulkOperationState.Preparing ? 0 : _bytesTotal,
                    BytesDone = _bytesDone + _partBytes,
                    CurrentSource = _source,
                    CurrentDestination = _destination,
                });
            }
        }
    }
}
