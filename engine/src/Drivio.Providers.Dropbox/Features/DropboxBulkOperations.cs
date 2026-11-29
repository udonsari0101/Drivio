using System.Text.Json;
using Drivio.Core.Storage;
using Drivio.Providers.Dropbox.Api;

namespace Drivio.Providers.Dropbox.Features;

/// <summary>
/// Server-side copy, move and delete of many items through the batch jobs of the service
/// (<c>files/copy_batch_v2</c>, <c>files/move_batch_v2</c>, <c>files/delete_batch</c>, polled on their check
/// routes), up to a thousand entries per job.
/// </summary>
/// <remarks>
/// The service never overwrites on a copy or move. With <see cref="BulkConflictPolicy.Overwrite"/> a file in
/// the way goes to the deleted files first and the item is sent again; a folder in the way is merged: the
/// children are processed one by one with the same rule. <see cref="BulkConflictPolicy.Rename"/> lets the
/// service choose another name; <see cref="BulkConflictPolicy.Skip"/> leaves the destination alone. The
/// service has no batch route for permanent deletes, so those go one by one.
/// </remarks>
internal sealed class DropboxBulkOperations : IBulkOperations
{
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(250);
    private readonly DropboxStorageProvider _provider;

    public DropboxBulkOperations(DropboxStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public BulkActions SupportedActions => BulkActions.Copy | BulkActions.Move | BulkActions.Delete;

    /// <inheritdoc />
    public Task<BulkResult> CopyAsync(IReadOnlyList<ItemId> items, ItemId destinationFolder, BulkTransferOptions? options, IProgress<BulkProgress>? progress, CancellationToken cancellationToken) =>
        TransferAsync(move: false, items, destinationFolder, options ?? new BulkTransferOptions(), progress, cancellationToken);

    /// <inheritdoc />
    public Task<BulkResult> MoveAsync(IReadOnlyList<ItemId> items, ItemId destinationFolder, BulkTransferOptions? options, IProgress<BulkProgress>? progress, CancellationToken cancellationToken) =>
        TransferAsync(move: true, items, destinationFolder, options ?? new BulkTransferOptions(), progress, cancellationToken);

    /// <inheritdoc />
    public async Task<BulkResult> DeleteAsync(IReadOnlyList<ItemId> items, BulkDeleteOptions? options, IProgress<BulkProgress>? progress, CancellationToken cancellationToken)
    {
        CheckItems(items);
        _provider.RequireWritable();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new BulkDeleteOptions();
        if (options.Mode == DeleteMode.Permanent && !_provider.Info.Can(ProviderCapabilities.PermanentDelete))
        {
            throw new StorageException(StorageErrorKind.NotSupported, "Dropbox keeps deleted files of this account; only team accounts can delete past that.");
        }

        var tracker = new ProgressTracker(BulkOperationKind.Delete, progress, _provider.Clock);
        tracker.Report(BulkOperationState.Started, total: items.Count);
        var results = new BulkItemResult?[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            if (DropboxPaths.ToApi(items[i]).Length == 0)
            {
                results[i] = Failed(items[i], StorageException.AccessDenied("deleting the root folder", items[i]));
                tracker.Done();
            }
        }

        try
        {
            if (options.Mode == DeleteMode.Permanent)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    if (results[i] is not null)
                    {
                        continue;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    tracker.Current(items[i].Value, null);
                    try
                    {
                        await _provider.DeleteAsync(items[i], new DeleteOptions { Recursive = true, Mode = DeleteMode.Permanent }, cancellationToken).ConfigureAwait(false);
                        results[i] = new BulkItemResult(items[i], BulkItemOutcome.Succeeded);
                    }
                    catch (StorageException exception) when (!exception.Kind.AffectsConnection())
                    {
                        results[i] = Failed(items[i], exception);
                    }

                    tracker.Done();
                }
            }
            else
            {
                int[] pending = [.. Enumerable.Range(0, items.Count).Where(i => results[i] is null)];
                foreach (int[] chunk in pending.Chunk(_provider.Tuning.MaxBatchEntries))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    byte[] args = DropboxJson.Write(writer =>
                    {
                        writer.WriteStartObject();
                        writer.WriteStartArray("entries");
                        foreach (int index in chunk)
                        {
                            writer.WriteStartObject();
                            writer.WriteString("path", DropboxPaths.ToApi(items[index]));
                            writer.WriteEndObject();
                        }

                        writer.WriteEndArray();
                        writer.WriteEndObject();
                    });

                    IReadOnlyList<JsonElement> entries = await RunBatchAsync("files/delete_batch", args, "files/delete_batch/check", "Deleting items", tracker, chunk, items, results, cancellationToken).ConfigureAwait(false);
                    for (int position = 0; position < chunk.Length; position++)
                    {
                        int index = chunk[position];
                        if (results[index] is not null)
                        {
                            continue;
                        }

                        JsonElement entry = position < entries.Count ? entries[position] : default;
                        if (DropboxJson.Tag(entry) == "success")
                        {
                            results[index] = new BulkItemResult(items[index], BulkItemOutcome.Succeeded);
                        }
                        else
                        {
                            StorageException failure = EntryFailure(entry, "files/delete_batch/check", "Deleting an item", items[index]);
                            results[index] = failure.Kind == StorageErrorKind.NotFound
                                ? new BulkItemResult(items[index], BulkItemOutcome.Succeeded)
                                : Failed(items[index], failure);
                        }

                        _provider.ForgetFolders(DropboxPaths.ToApi(items[index]));
                        tracker.Done();
                    }
                }
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException || (exception is StorageException storage && storage.Kind.AffectsConnection()))
        {
            tracker.Report(BulkOperationState.Failed);
            throw;
        }

        tracker.Report(BulkOperationState.Completed);
        return new BulkResult([.. results.Select((result, i) => result ?? new BulkItemResult(items[i], BulkItemOutcome.NotProcessed))]);
    }

    private async Task<BulkResult> TransferAsync(
        bool move,
        IReadOnlyList<ItemId> items,
        ItemId destinationFolder,
        BulkTransferOptions options,
        IProgress<BulkProgress>? progress,
        CancellationToken cancellationToken)
    {
        CheckItems(items);
        _provider.RequireWritable();
        cancellationToken.ThrowIfCancellationRequested();
        BulkOperationKind kind = move ? BulkOperationKind.Move : BulkOperationKind.Copy;
        var tracker = new ProgressTracker(kind, progress, _provider.Clock);
        tracker.Report(BulkOperationState.Preparing);
        string destination = DropboxPaths.ToApi(destinationFolder);
        await _provider.EnsureFolderAsync(destinationFolder, cancellationToken).ConfigureAwait(false);

        // The names (as typed), kinds and sizes of the sources.
        var sources = new StorageItem?[items.Count];
        var results = new BulkItemResult?[items.Count];
        int parallelism = Math.Clamp(options.MaxParallelism ?? 4, 1, _provider.Info.Limits.MaxConcurrency);
        await Parallel.ForEachAsync(
            Enumerable.Range(0, items.Count),
            new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = cancellationToken },
            async (index, token) =>
            {
                string path = DropboxPaths.ToApi(items[index]);
                if (path.Length == 0 || DropboxPaths.IsSameOrBelow(path, destination))
                {
                    results[index] = Failed(items[index], StorageException.Conflict(items[index], "a folder cannot be copied or moved into itself"));
                    return;
                }

                sources[index] = await _provider.GetMetadataAsync(path, token).ConfigureAwait(false);
                if (sources[index] is null)
                {
                    results[index] = Failed(items[index], StorageException.NotFound(items[index]));
                }
            }).ConfigureAwait(false);

        tracker.Report(
            BulkOperationState.Started,
            total: items.Count,
            bytes: sources.Sum(item => item?.Size ?? 0),
            done: results.Count(result => result is not null));

        string launch = move ? "files/move_batch_v2" : "files/copy_batch_v2";
        string check = move ? "files/move_batch/check_v2" : "files/copy_batch/check_v2";
        string operation = move ? "Moving items" : "Copying items";
        bool autorename = options.Conflict == BulkConflictPolicy.Rename;
        int[]? activeChunk = null;
        try
        {
            int[] pending = [.. Enumerable.Range(0, items.Count).Where(i => results[i] is null)];
            foreach (int[] chunk in pending.Chunk(_provider.Tuning.MaxBatchEntries))
            {
                cancellationToken.ThrowIfCancellationRequested();
                byte[] args = DropboxJson.Write(writer =>
                {
                    writer.WriteStartObject();
                    writer.WriteStartArray("entries");
                    foreach (int index in chunk)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("from_path", DropboxPaths.ToApi(items[index]));
                        writer.WriteString("to_path", destination + "/" + sources[index]!.Name);
                        writer.WriteEndObject();
                    }

                    writer.WriteEndArray();
                    writer.WriteBoolean("autorename", autorename);
                    if (move)
                    {
                        writer.WriteBoolean("allow_ownership_transfer", false);
                    }

                    writer.WriteEndObject();
                });

                activeChunk = chunk;
                IReadOnlyList<JsonElement> entries = await RunBatchAsync(launch, args, check, operation, tracker, chunk, items, results, cancellationToken).ConfigureAwait(false);
                for (int position = 0; position < chunk.Length; position++)
                {
                    int index = chunk[position];
                    if (results[index] is not null)
                    {
                        continue;
                    }

                    StorageItem source = sources[index]!;
                    tracker.Current(source.Name, destination + "/" + source.Name);
                    JsonElement entry = position < entries.Count ? entries[position] : default;
                    if (DropboxJson.Tag(entry) == "success")
                    {
                        JsonElement metadata = entry.TryGetProperty("success", out JsonElement success) ? success : entry;
                        StorageItem? result = DropboxItems.ReadEntry(metadata)?.Item;
                        if (result is not null)
                        {
                            _provider.Observe(result);
                        }

                        results[index] = new BulkItemResult(items[index], BulkItemOutcome.Succeeded, result);
                    }
                    else
                    {
                        StorageException failure = EntryFailure(entry, check, operation, items[index]);
                        results[index] = failure is DropboxApiException api && api.Error.Has("to") && api.Error.Has("conflict")
                            ? await ResolveConflictAsync(move, source, destinationFolder, options.Conflict, failure, cancellationToken).ConfigureAwait(false)
                            : Failed(items[index], failure);
                    }

                    if (move)
                    {
                        _provider.ForgetFolders(DropboxPaths.ToApi(items[index]));
                    }

                    tracker.Done(source.IsFile ? source.Size ?? 0 : 0);
                }

                activeChunk = null;
            }
        }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
        {
            tracker.Report(BulkOperationState.Failed);
            throw new BulkPartialCancellationException(exception, PartialResult(items, results, activeChunk), cancellationToken);
        }
        catch (StorageException exception) when (exception.Kind.AffectsConnection())
        {
            tracker.Report(BulkOperationState.Failed);
            throw new BulkPartialStorageException(exception, PartialResult(items, results, activeChunk));
        }

        tracker.Report(BulkOperationState.Completed);
        return new BulkResult([.. results.Select((result, i) => result ?? new BulkItemResult(items[i], BulkItemOutcome.NotProcessed))]);
    }

    private static BulkResult PartialResult(IReadOnlyList<ItemId> items, BulkItemResult?[] results, int[]? activeChunk)
    {
        HashSet<int> uncertain = activeChunk is null ? [] : new(activeChunk);
        return new BulkResult([.. results.Select((result, index) => result ?? (uncertain.Contains(index)
            ? new BulkItemResult(items[index], BulkItemOutcome.Failed, Error: new StorageError
            {
                Kind = StorageErrorKind.Unknown,
                Message = "The bulk job's result for this item could not be confirmed.",
            })
            : new BulkItemResult(items[index], BulkItemOutcome.NotProcessed)))]);
    }

    /// <summary>
    /// Runs one batch job and returns its entries. A failure of the whole job that does not concern the
    /// connection is recorded for every item of the chunk.
    /// </summary>
    private async Task<IReadOnlyList<JsonElement>> RunBatchAsync(
        string launch,
        byte[] args,
        string check,
        string operation,
        ProgressTracker tracker,
        int[] chunk,
        IReadOnlyList<ItemId> items,
        BulkItemResult?[] results,
        CancellationToken cancellationToken)
    {
        try
        {
            JsonElement done = await DropboxJobs.RunAsync(
                _provider.Api, launch, args, check, operation, _provider.Clock, _provider.Logger, () => tracker.Report(BulkOperationState.Running), cancellationToken).ConfigureAwait(false);
            return [.. DropboxJson.Array(done, "entries")];
        }
        catch (StorageException exception) when (!exception.Kind.AffectsConnection())
        {
            foreach (int index in chunk)
            {
                if (results[index] is null)
                {
                    results[index] = Failed(items[index], exception);
                    tracker.Done();
                }
            }

            return [];
        }
    }

    /// <summary>The destination name is taken: skip, overwrite a file, or merge into a folder.</summary>
    private async Task<BulkItemResult> ResolveConflictAsync(
        bool move,
        StorageItem source,
        ItemId destinationFolder,
        BulkConflictPolicy policy,
        StorageException failure,
        CancellationToken cancellationToken)
    {
        if (policy == BulkConflictPolicy.Skip)
        {
            return new BulkItemResult(source.Id, BulkItemOutcome.Skipped);
        }

        if (policy == BulkConflictPolicy.Rename)
        {
            // The service was asked to rename and still refused.
            return Failed(source.Id, failure);
        }

        try
        {
            StorageItem result = await OverwriteAsync(move, source, destinationFolder, cancellationToken).ConfigureAwait(false);
            return new BulkItemResult(source.Id, BulkItemOutcome.Succeeded, result);
        }
        catch (StorageException exception) when (!exception.Kind.AffectsConnection())
        {
            return Failed(source.Id, exception);
        }
    }

    private async Task<StorageItem> OverwriteAsync(bool move, StorageItem source, ItemId destinationFolder, CancellationToken cancellationToken)
    {
        string route = move ? "files/move_v2" : "files/copy_v2";
        string from = DropboxPaths.ToApi(source.Id);
        string to = DropboxPaths.Child(destinationFolder, source.Name);
        StorageItem? existing = await _provider.GetMetadataAsync(to, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            return await _provider.RelocateAsync(route, from, to, ConflictPolicy.Fail, source.Id, cancellationToken).ConfigureAwait(false);
        }

        if (source.IsFolder != existing.IsFolder)
        {
            throw StorageException.WrongItemType(existing.Id, source.Kind);
        }

        if (!source.IsFolder)
        {
            return await _provider.RelocateAsync(route, from, to, ConflictPolicy.Replace, source.Id, cancellationToken).ConfigureAwait(false);
        }

        // Folders are merged: each child with the same rule.
        StorageException? firstFailure = null;
        var children = new List<StorageItem>();
        await foreach (StorageItem child in _provider.ListAllAsync(source.Id, null, cancellationToken).ConfigureAwait(false))
        {
            children.Add(child);
        }

        foreach (StorageItem child in children)
        {
            try
            {
                await OverwriteAsync(move, child, existing.Id, cancellationToken).ConfigureAwait(false);
            }
            catch (StorageException exception) when (!exception.Kind.AffectsConnection())
            {
                firstFailure ??= exception;
            }
        }

        if (firstFailure is not null)
        {
            throw firstFailure;
        }

        if (move)
        {
            await _provider.DeleteAsync(source.Id, new DeleteOptions { Recursive = false }, cancellationToken).ConfigureAwait(false);
        }

        return existing;
    }

    private static StorageException EntryFailure(JsonElement entry, string route, string operation, ItemId item)
    {
        if (entry.ValueKind != JsonValueKind.Object)
        {
            return new StorageException(StorageErrorKind.Transient, $"{operation}: the job reported no result for the item.") { ItemId = item };
        }

        JsonElement failure = entry.TryGetProperty("failure", out JsonElement value) ? value : entry;
        return DropboxErrors.ToException(DropboxErrors.FromUnion(failure, route), operation, item);
    }

    private static BulkItemResult Failed(ItemId item, StorageException exception) =>
        new(item, BulkItemOutcome.Failed, null, exception.ToError());

    private static void CheckItems(IReadOnlyList<ItemId> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
        {
            throw new ArgumentException("At least one item is needed.", nameof(items));
        }

        if (items.Distinct().Count() != items.Count)
        {
            throw new ArgumentException("An item is named more than once.", nameof(items));
        }
    }

    /// <summary>Cumulative progress, reported a few times per second at most, and always at a change of phase.</summary>
    private sealed class ProgressTracker(BulkOperationKind operation, IProgress<BulkProgress>? progress, TimeProvider clock)
    {
        private readonly Lock _gate = new();
        private long _total;
        private long _done;
        private long _bytesTotal;
        private long _bytesDone;
        private string? _source;
        private string? _destination;
        private long _lastReport;
        private BulkOperationState _state = BulkOperationState.Preparing;

        public void Report(BulkOperationState state, long? total = null, long? bytes = null, long? done = null)
        {
            lock (_gate)
            {
                bool phaseChange = state != _state;
                _state = state;
                _total = total ?? _total;
                _bytesTotal = bytes ?? _bytesTotal;
                _done = done ?? _done;
                if (phaseChange || state is BulkOperationState.Completed or BulkOperationState.Failed || clock.GetElapsedTime(_lastReport) >= ProgressInterval)
                {
                    SendLocked();
                }
            }
        }

        public void Current(string source, string? destination)
        {
            lock (_gate)
            {
                _source = source;
                _destination = destination;
            }
        }

        public void Done(long bytes = 0)
        {
            lock (_gate)
            {
                _done++;
                _bytesDone += bytes;
                if (_state == BulkOperationState.Started)
                {
                    _state = BulkOperationState.Running;
                    SendLocked();
                }
                else if (clock.GetElapsedTime(_lastReport) >= ProgressInterval)
                {
                    SendLocked();
                }
            }
        }

        private void SendLocked()
        {
            _lastReport = clock.GetTimestamp();
            progress?.Report(new BulkProgress
            {
                Operation = operation,
                State = _state,
                ItemsTotal = Math.Max(_total, _done),
                ItemsDone = _done,
                BytesTotal = Math.Max(_bytesTotal, _bytesDone),
                BytesDone = _bytesDone,
                CurrentSource = _state is BulkOperationState.Completed or BulkOperationState.Failed ? null : _source,
                CurrentDestination = _state is BulkOperationState.Completed or BulkOperationState.Failed ? null : _destination,
            });
        }
    }
}
