using System.Buffers;
using System.Globalization;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Security;
using Drivio.Core.Storage;

namespace Drivio.Engine.Runtime;

internal sealed partial class DriveItemService
{
    private const int TransferBudgetChunkBytes = 64 * 1024;

    private enum BulkTransferDispatch { Handled, FallbackSequential }

    public async ValueTask<ItemOperationResult> RunOperationAsync(ItemOperationRequest request, IProgress<ItemOperationProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Origin != DriveCommandOrigin.Shell && CheckLock() is { } refused)
        {
            return new ItemOperationResult { Error = refused, State = ItemOperationState.Failed };
        }

        if (request.Sources.Count == 0)
        {
            throw new ArgumentException("At least one item is needed.", nameof(request));
        }

        if (request.Sources.Sum(source => (long)source.Length) + (request.Destination?.Length ?? 0) > IDriveItemService.MaxPathListLength)
        {
            return new ItemOperationResult
            {
                State = ItemOperationState.Failed,
                Error = EngineError.Create(EngineErrorKind.NotSupported, "The selection is too large for one request.") with
                {
                    Arguments = [EngineStringKeys.Items.TooManyItems],
                },
            };
        }

        (ItemTarget? anchor, EngineError? anchorError) = request.Kind == ItemOperationKind.Upload
            ? Locate(request.Destination ?? throw new ArgumentException("An upload needs a destination.", nameof(request)))
            : Locate(request.Sources[0]);
        if (anchor is null)
        {
            return new ItemOperationResult { Error = anchorError, State = ItemOperationState.Failed };
        }

        DriveItemCapabilities capabilities = BuildCapabilities(anchor.Drive, anchor.Connection);
        bool allowed = request.Kind switch
        {
            ItemOperationKind.Copy => capabilities.CanCopyInternal,
            ItemOperationKind.Move => capabilities.CanMove,
            ItemOperationKind.Delete => capabilities.CanDelete,
            ItemOperationKind.Upload => capabilities.CanCopyUpload,
            _ => capabilities.CanDownload,
        };
        if (!allowed)
        {
            return new ItemOperationResult
            {
                State = ItemOperationState.Failed,
                Error = capabilities.IsReadOnly && request.Kind != ItemOperationKind.Copy
                    ? EngineError.FromStorage(new StorageError { Kind = StorageErrorKind.ReadOnly, Message = "The drive is write-protected." }, anchor.Drive.Id)
                    : EngineError.Create(EngineErrorKind.NotSupported, "The drive does not offer this operation.", anchor.Drive.Id),
            };
        }

        var sources = new List<ItemTarget>();
        if (request.Kind != ItemOperationKind.Upload)
        {
            foreach (string source in request.Sources)
            {
                (ItemTarget? target, EngineError? error) = Locate(source);
                if (target is null || target.Drive.Id != anchor.Drive.Id)
                {
                    return new ItemOperationResult { State = ItemOperationState.Failed, Error = error ?? EngineError.Create(EngineErrorKind.NotSupported, "The items lie on more than one drive.") };
                }

                sources.Add(target);
            }
        }

        ItemTarget? destination = null;
        if (request.Kind is ItemOperationKind.Copy or ItemOperationKind.Move)
        {
            (destination, EngineError? error) = Locate(request.Destination ?? throw new ArgumentException("A destination is needed.", nameof(request)));
            if (destination is null || destination.Drive.Id != anchor.Drive.Id)
            {
                return new ItemOperationResult { State = ItemOperationState.Failed, Error = error ?? EngineError.Create(EngineErrorKind.NotSupported, "The destination is on another drive.") };
            }
        }
        else if (request.Kind == ItemOperationKind.Upload)
        {
            destination = anchor;
        }
        else if (request.Kind == ItemOperationKind.Download)
        {
            if (request.Destination is not { } local || !Path.IsPathFullyQualified(local) || !Directory.Exists(local))
            {
                return new ItemOperationResult
                {
                    State = ItemOperationState.Failed,
                    Error = EngineError.FromStorage(new StorageError { Kind = StorageErrorKind.NotFound, Message = "The local folder does not exist." }, anchor.Drive.Id),
                };
            }
        }

        DriveDefinition definition = anchor.Drive.Definition;
        bool interactive = request.DeferExplorerConflicts;
        if (interactive && (request.Kind is not (ItemOperationKind.Copy or ItemOperationKind.Move)
            || request.Conflict != BulkConflictPolicy.Skip || !capabilities.CanDeferExplorerConflicts
            || sources.Any(source => VfsPath.IsRoot(source.SeamPath))))
            return new ItemOperationResult { State = ItemOperationState.Failed, Error = EngineError.Create(EngineErrorKind.NotSupported, driveId: anchor.Drive.Id) };

        // A headless caller cannot show Explorer's conflict picker. Never overwrite on its behalf.
        bool failOnNameConflict = interactive || (request.Conflict is null && definition.Advanced.QuickOperationConflict == QuickOperationConflictPolicy.Ask
            && request.Kind is ItemOperationKind.Copy or ItemOperationKind.Move);
        BulkConflictPolicy conflict = request.Conflict ?? definition.Advanced.QuickOperationConflict switch
        {
            QuickOperationConflictPolicy.Rename => BulkConflictPolicy.Rename,
            QuickOperationConflictPolicy.Overwrite => BulkConflictPolicy.Overwrite,
            _ => BulkConflictPolicy.Skip,
        };
        DeleteMode deleteMode = request.Delete ?? (definition.Advanced.DeletePolicy == DeletePolicy.Permanent ? DeleteMode.Permanent : DeleteMode.Default);
        if (deleteMode == DeleteMode.Permanent && (anchor.Connection.Provider.Info.Capabilities & ProviderCapabilities.PermanentDelete) == 0)
        {
            // A storage without a separate permanent delete deletes the way it always does (CR-084), as the volume does.
            deleteMode = DeleteMode.Default;
        }

        var tracker = new OperationTracker(request.Sources.Count, progress, _engine.Time);
        tracker.Report(ItemOperationState.Preparing);
        StorageItem? destinationItem = null;
        try
        {
            if (destination is not null)
            {
                destinationItem = await ResolveItemAsync(destination, cancellationToken).ConfigureAwait(false);
                if (!destinationItem.IsFolder)
                {
                    throw new StorageException(StorageErrorKind.WrongItemType, "The destination is not a folder.");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return tracker.Finish(ItemOperationState.Cancelled, interactive);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new ItemOperationResult { State = ItemOperationState.Failed, Error = ToError(exception, anchor.Drive.Id, cancellationToken) };
        }

        tracker.Report(ItemOperationState.Started);
        int parallelism = Math.Clamp(_engine.CurrentSettings.QuickOperations.Parallelism, 1,
            Math.Clamp(anchor.Connection.Provider.Info.Limits.MaxConcurrency, 1, 8));
        var pending = anchor.Connection.Session.Monitor.GetPendingUploads();
        bool[]? needsPendingData = null;
        if (pending.Count > 0)
        {
            var protectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (PendingUpload upload in pending)
            {
                // Once a parent is in the index all of its ancestors have already been added.
                string? path = upload.Path;
                while (path is not null && protectedPaths.Add(path))
                    path = VfsPath.GetParent(path);
            }
            needsPendingData = new bool[request.Sources.Count];
            for (int index = 0; index < request.Sources.Count; index++)
            {
                string? sourcePath = sources.Count > index ? sources[index].SeamPath : null;
                string name = sourcePath is null ? Path.GetFileName(request.Sources[index].TrimEnd('\\', '/')) : VfsPath.GetName(sourcePath);
                string? targetPath = destination is null || string.IsNullOrEmpty(name)
                    ? null : VfsPath.Combine(destination.SeamPath, name);
                needsPendingData[index] = sourcePath is not null && protectedPaths.Contains(sourcePath)
                    || targetPath is not null && protectedPaths.Contains(targetPath);
            }
        }

        bool handledByBulk = false;
        bool relatedDestination = destination is not null && sources.Any(source =>
            VfsPath.IsSameOrDescendant(destination.SeamPath, source.SeamPath));
        if (!interactive && !relatedDestination && needsPendingData?.Contains(true) != true
            && sources.Count > 1 && anchor.Connection.Provider.GetFeature<IBulkOperations>() is { } bulk)
        {
            if (request.Kind == ItemOperationKind.Delete && (bulk.SupportedActions & BulkActions.Delete) != 0)
            {
                handledByBulk = await TryRunBulkDeleteAsync(bulk, sources, request.Sources, deleteMode,
                    parallelism, anchor.Drive.Id, tracker, cancellationToken).ConfigureAwait(false);
            }
            else if (request.Kind is ItemOperationKind.Copy or ItemOperationKind.Move
                && (bulk.SupportedActions & (request.Kind == ItemOperationKind.Copy ? BulkActions.Copy : BulkActions.Move)) != 0)
            {
                BulkTransferDispatch dispatch = await TryRunBulkTransferAsync(bulk, request.Kind, sources, request.Sources,
                    destinationItem!, request.Destination!, conflict, failOnNameConflict, parallelism, anchor.Drive.Id, tracker,
                    cancellationToken).ConfigureAwait(false);
                handledByBulk = dispatch == BulkTransferDispatch.Handled;
                if (!handledByBulk)
                    parallelism = 1;
            }
        }

        if (!handledByBulk)
        {
            IEnumerable<string> targetNames = request.Kind == ItemOperationKind.Upload
                ? request.Sources.Select(source => Path.GetFileName(Path.TrimEndingDirectorySeparator(source)))
                : sources.Select(source => VfsPath.GetName(source.SeamPath));
            if (request.Kind != ItemOperationKind.Delete
                && targetNames.Distinct(StringComparer.OrdinalIgnoreCase).Count() < request.Sources.Count)
                parallelism = 1;

            // Share the operation budget at one level. A single selected folder can use every slot
            // for its files; a selection of multiple roots uses those slots across the roots.
            int folderParallelism = request.Sources.Count == 1 ? parallelism : 1;
            await RunWorkersAsync(request.Sources.Count, parallelism, async index =>
            {
                string sourcePath = request.Sources[index];
                ItemTarget? source = sources.Count > index ? sources[index] : null;
                // Server-side operations must not copy a stale version or replace an unsent edit.
                if (needsPendingData?[index] == true)
                {
                    if (interactive)
                        tracker.Defer(index);
                    else
                        tracker.Failed(sourcePath, EngineError.FromStorage(new StorageError
                        {
                            Kind = StorageErrorKind.Locked,
                            Message = "This operation includes changes waiting to be uploaded. Wait for the upload or use the mounted file system.",
                        }, anchor.Drive.Id));
                }
                else
                    await ProcessItemAsync(request, index, sourcePath, source, anchor, destination, destinationItem, conflict, failOnNameConflict, deleteMode,
                        folderParallelism, tracker, cancellationToken).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
        }

        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ItemTarget source in sources)
        {
            folders.Add(VfsPath.GetParent(source.SeamPath) ?? "\\");
        }

        if (destination is not null)
        {
            folders.Add(destination.SeamPath);
        }

        if (request.Kind != ItemOperationKind.Download)
        {
            await RefreshFoldersAsync(anchor, folders, CancellationToken.None).ConfigureAwait(false);
        }

        ItemOperationResult result = tracker.Finish(cancellationToken.IsCancellationRequested ? ItemOperationState.Cancelled : ItemOperationState.Completed, interactive);
        string operation = request.Kind switch
        {
            ItemOperationKind.Move => "move",
            ItemOperationKind.Delete => "delete",
            _ => "copy",
        };
        if (result.ExplorerPending is not { Count: > 0 })
        {
            _engine.Notices.RaiseVolume(EngineNotification.Create(EngineNotificationKind.QuickOperationCompleted, anchor.Drive.Id, _engine.Time) with
            {
                Arguments = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [FileSystemStringKeys.Arguments.Operation] = operation,
                    [FileSystemStringKeys.Arguments.Total] = result.Total.ToString(CultureInfo.InvariantCulture),
                    [FileSystemStringKeys.Arguments.Succeeded] = result.Succeeded.ToString(CultureInfo.InvariantCulture),
                    [FileSystemStringKeys.Arguments.Failed] = result.Failed.ToString(CultureInfo.InvariantCulture),
                    [FileSystemStringKeys.Arguments.Skipped] = result.Skipped.ToString(CultureInfo.InvariantCulture),
                },
            });
        }
        foreach (ItemFailure failure in result.Failures.Take(20))
        {
            _engine.Notices.RaiseVolume(EngineNotification.Create(EngineNotificationKind.QuickOperationItemFailed, anchor.Drive.Id, _engine.Time) with
            {
                Path = Locate(failure.Path).Target?.SeamPath,
                Arguments = new Dictionary<string, string>(StringComparer.Ordinal) { [FileSystemStringKeys.Arguments.Operation] = operation },
            });
        }

        _logger.LogInformation(
            "Quick {Operation} on drive {DriveId}: {Succeeded} done, {Failed} failed, {Skipped} skipped.",
            operation, anchor.Drive.Id, result.Succeeded, result.Failed, result.Skipped);
        return result;
    }

    private static async Task RunWorkersAsync(int count, int parallelism, Func<int, Task> process, CancellationToken token)
    {
        int next = -1;
        async Task WorkerAsync()
        {
            while (!token.IsCancellationRequested)
            {
                int index = Interlocked.Increment(ref next);
                if (index >= count)
                    break;
                await process(index).ConfigureAwait(false);
            }
        }
        // Retain at most one task per worker even for very large Explorer selections.
        await Task.WhenAll(Enumerable.Range(0, Math.Min(count, parallelism))
            .Select(_ => Task.Run(WorkerAsync, CancellationToken.None))).ConfigureAwait(false);
    }

    private static async Task<(StorageItem? Item, EngineError? Error)[]> ResolveBatchAsync(
        IReadOnlyList<ItemTarget> sources, int parallelism, Guid driveId, CancellationToken token)
    {
        var results = new (StorageItem? Item, EngineError? Error)[sources.Count];
        await RunWorkersAsync(sources.Count, parallelism, async index =>
        {
            try
            {
                results[index].Item = await ResolveItemAsync(sources[index], token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                results[index].Error = ToError(exception, driveId, token);
            }
        }, token).ConfigureAwait(false);
        return results;
    }

    /// <summary>Uses an advertised provider bulk delete while retaining the engine's path-based per-item result.</summary>
    private async Task<bool> TryRunBulkDeleteAsync(
        IBulkOperations bulk, IReadOnlyList<ItemTarget> sources, IReadOnlyList<string> paths, DeleteMode mode,
        int parallelism, Guid driveId, OperationTracker tracker, CancellationToken cancellationToken)
    {
        var ready = new List<(ItemId Id, string Path)>();
        var preparationFailures = new List<(string Path, EngineError Error)>();
        var seen = new HashSet<ItemId>();
        var resolved = await ResolveBatchAsync(sources, parallelism, driveId, cancellationToken).ConfigureAwait(false);
        for (int index = 0; index < sources.Count; index++)
        {
            if (cancellationToken.IsCancellationRequested)
                return true;
            if (resolved[index].Item is not { } item)
            {
                preparationFailures.Add((paths[index], resolved[index].Error!));
                continue;
            }
            if (!seen.Add(item.Id))
                return false; // The bulk contract forbids duplicate handles.
            ready.Add((item.Id, paths[index]));
        }

        foreach ((string path, EngineError error) in preparationFailures)
            tracker.Failed(path, error);
        if (ready.Count == 0)
            return true;

        var byId = ready.ToDictionary(entry => entry.Id.Value, entry => entry.Path, StringComparer.Ordinal);
        try
        {
            BulkResult result = await bulk.DeleteAsync(
                [.. ready.Select(entry => entry.Id)],
                new BulkDeleteOptions { Mode = mode, MaxParallelism = parallelism },
                new InlineProgress<BulkProgress>(update =>
                {
                    if (update.CurrentSource is { } id && byId.TryGetValue(id, out string? path))
                        tracker.Running(path, null);
                }),
                cancellationToken).ConfigureAwait(false);
            RecordBulkTransferResult(result, ready, driveId, tracker, false, cancellationToken);
        }
        catch (BulkPartialCancellationException exception)
        {
            RecordBulkTransferResult(exception.PartialResult, ready, driveId, tracker, false, cancellationToken);
        }
        catch (BulkPartialStorageException exception)
        {
            RecordBulkTransferResult(exception.PartialResult, ready, driveId, tracker, false, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The provider cannot prove which items completed after cancellation. The final cancelled
            // result counts the remaining entries as skipped, as with ordinary quick operations.
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            EngineError error = ToError(exception, driveId);
            foreach ((_, string path) in ready)
                tracker.Failed(path, error);
        }

        return true;
    }

    /// <summary>Uses a provider's multi-item transfer without losing path-based results or repeating partial work.</summary>
    private async Task<BulkTransferDispatch> TryRunBulkTransferAsync(
        IBulkOperations bulk, ItemOperationKind kind, IReadOnlyList<ItemTarget> sources,
        IReadOnlyList<string> paths, StorageItem destination, string destinationPath,
        BulkConflictPolicy conflict, bool failOnNameConflict, int parallelism, Guid driveId, OperationTracker tracker,
        CancellationToken cancellationToken)
    {
        var ready = new List<(ItemId Id, string Path)>();
        var preparationFailures = new List<(string Path, EngineError Error)>();
        var sameParentMoves = new List<string>();
        var seen = new HashSet<ItemId>();
        var seenNames = new HashSet<string>(sources[0].Connection.Provider.Info.Can(ProviderCapabilities.CaseSensitiveNames)
            ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        var byDisplayName = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var resolved = await ResolveBatchAsync(sources, parallelism, driveId, cancellationToken).ConfigureAwait(false);
        for (int index = 0; index < sources.Count; index++)
        {
            if (cancellationToken.IsCancellationRequested)
                return BulkTransferDispatch.Handled;
            if (resolved[index].Item is not { } item)
            {
                preparationFailures.Add((paths[index], resolved[index].Error!));
                continue;
            }
            if (!seen.Add(item.Id))
                return BulkTransferDispatch.FallbackSequential;
            // A bulk Skip can hide a nested collision. Check folders individually when the caller
            // requires a conflict error. Files can still use the provider's bulk endpoint.
            if ((failOnNameConflict && item.IsFolder) || (kind == ItemOperationKind.Copy && item.ParentId == destination.Id))
                return BulkTransferDispatch.FallbackSequential;
            if (kind == ItemOperationKind.Move && item.ParentId == destination.Id)
                sameParentMoves.Add(paths[index]);
            else
            {
                if (!seenNames.Add(item.Name))
                    return BulkTransferDispatch.FallbackSequential;
                ready.Add((item.Id, paths[index]));
                if (!byDisplayName.TryAdd(item.Name, paths[index]))
                    byDisplayName[item.Name] = null;
            }
        }

        foreach ((string path, EngineError error) in preparationFailures)
            tracker.Failed(path, error);
        foreach (string path in sameParentMoves)
            tracker.Skipped(path);
        if (ready.Count == 0)
            return BulkTransferDispatch.Handled;

        var byId = ready.ToDictionary(entry => entry.Id.Value, entry => entry.Path, StringComparer.Ordinal);
        int completedBeforeBulk = preparationFailures.Count + sameParentMoves.Count;
        var progressGate = new object();
        long reportedBytesTotal = 0;
        long reportedBytesDone = 0;
        try
        {
            var options = new BulkTransferOptions { Conflict = conflict, MaxParallelism = parallelism };
            var progress = new InlineProgress<BulkProgress>(update =>
            {
                if (update.CurrentSource is { } id
                    && (byId.TryGetValue(id, out string? path)
                        || byDisplayName.TryGetValue(id, out path))
                    && path is not null)
                    tracker.Running(path, destinationPath);
                lock (progressGate)
                {
                    tracker.BulkItems(update.ItemsTotal, update.ItemsDone, ready.Count, completedBeforeBulk);
                    if (update.BytesTotal > reportedBytesTotal)
                    {
                        tracker.AddBytes(update.BytesTotal - reportedBytesTotal);
                        reportedBytesTotal = update.BytesTotal;
                    }

                    if (update.BytesDone > reportedBytesDone)
                    {
                        tracker.BytesDone(update.BytesDone - reportedBytesDone);
                        reportedBytesDone = update.BytesDone;
                    }
                }
            });
            IReadOnlyList<ItemId> ids = [.. ready.Select(entry => entry.Id)];
            BulkResult result = kind == ItemOperationKind.Copy
                ? await bulk.CopyAsync(ids, destination.Id, options, progress, cancellationToken).ConfigureAwait(false)
                : await bulk.MoveAsync(ids, destination.Id, options, progress, cancellationToken).ConfigureAwait(false);
            RecordBulkTransferResult(result, ready, driveId, tracker, failOnNameConflict, cancellationToken);
        }
        catch (BulkPartialCancellationException exception)
        {
            RecordBulkTransferResult(exception.PartialResult, ready, driveId, tracker, failOnNameConflict, cancellationToken);
        }
        catch (BulkPartialStorageException exception)
        {
            RecordBulkTransferResult(exception.PartialResult, ready, driveId, tracker, failOnNameConflict, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A provider without partial outcomes cannot prove which items completed after cancellation.
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            EngineError error = ToError(exception, driveId);
            foreach ((_, string path) in ready)
                tracker.Failed(path, error);
        }

        return BulkTransferDispatch.Handled;
    }

    private static void RecordBulkTransferResult(BulkResult result, IReadOnlyList<(ItemId Id, string Path)> ready,
        Guid driveId, OperationTracker tracker, bool failOnNameConflict, CancellationToken cancellationToken)
    {
        for (int index = 0; index < ready.Count; index++)
        {
            (ItemId id, string path) = ready[index];
            BulkItemResult? item = index < result.Items.Count ? result.Items[index] : null;
            if (item?.Source != id)
            {
                tracker.Failed(path, EngineError.Create(EngineErrorKind.Unknown,
                    "The storage returned an invalid bulk-transfer result.", driveId));
                continue;
            }

            switch (item.Outcome)
            {
                case BulkItemOutcome.Succeeded:
                    tracker.Succeeded(path);
                    break;
                case BulkItemOutcome.Skipped when failOnNameConflict:
                    tracker.Failed(path, EngineError.FromStorage(new StorageError
                    {
                        Kind = StorageErrorKind.AlreadyExists,
                        Message = "The destination item already exists.",
                    }, driveId));
                    break;
                case BulkItemOutcome.Skipped:
                    tracker.Skipped(path);
                    break;
                case BulkItemOutcome.NotProcessed:
                    if (cancellationToken.IsCancellationRequested)
                        tracker.Skipped(path);
                    else
                        tracker.Failed(path, EngineError.Create(EngineErrorKind.Unknown,
                            "The storage stopped before processing this item.", driveId));
                    break;
                default:
                    tracker.Failed(path, EngineError.FromStorage(item.Error ?? new StorageError
                    {
                        Kind = StorageErrorKind.Unknown,
                        Message = "The storage did not explain the bulk-transfer failure.",
                    }, driveId));
                    break;
            }
        }
    }

    private async Task ProcessItemAsync(
        ItemOperationRequest request, int sourceIndex, string sourcePath, ItemTarget? source, ItemTarget anchor, ItemTarget? destination,
        StorageItem? destinationItem, BulkConflictPolicy conflict, bool failOnNameConflict, DeleteMode deleteMode,
        int folderParallelism, OperationTracker tracker, CancellationToken cancellationToken)
    {
        IStorageProvider provider = anchor.Connection.Provider;
        try
        {
            tracker.Running(sourcePath, request.Destination);
            if (request.Kind is ItemOperationKind.Copy or ItemOperationKind.Move
                && VfsPath.IsSameOrDescendant(destination!.SeamPath, source!.SeamPath))
                throw new StorageException(StorageErrorKind.Conflict, "A folder cannot be copied or moved into itself.");

            bool skipped = request.Kind switch
            {
                ItemOperationKind.Delete => await DeleteAsync(provider, await ResolveItemAsync(source!, cancellationToken).ConfigureAwait(false), deleteMode, cancellationToken).ConfigureAwait(false),
                ItemOperationKind.Copy => await CopyAsync(provider, await ResolveItemAsync(source!, cancellationToken).ConfigureAwait(false), destinationItem!, failOnNameConflict ? null : conflict, folderParallelism, tracker, cancellationToken).ConfigureAwait(false),
                ItemOperationKind.Move => await MoveAsync(provider, await ResolveItemAsync(source!, cancellationToken).ConfigureAwait(false), destinationItem!, failOnNameConflict ? null : conflict, cancellationToken).ConfigureAwait(false),
                ItemOperationKind.Download => await DownloadAsync(provider, anchor.Connection.Session, await ResolveItemAsync(source!, cancellationToken).ConfigureAwait(false), request.Destination!, conflict, folderParallelism, tracker, cancellationToken).ConfigureAwait(false),
                _ => await UploadAsync(provider, anchor.Connection.Session, sourcePath, destinationItem!, conflict, folderParallelism, tracker, cancellationToken).ConfigureAwait(false),
            };

            if (skipped)
            {
                tracker.Skipped(sourcePath);
            }
            else
            {
                tracker.Succeeded(sourcePath);
            }
        }
        catch (StorageException exception) when (request.DeferExplorerConflicts && exception.Kind == StorageErrorKind.AlreadyExists)
        {
            // WebDAV COPY/MOVE with Overwrite: F leaves the existing destination intact.
            tracker.Defer(sourceIndex);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            tracker.Skipped(sourcePath);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            tracker.Failed(sourcePath, ToError(exception, anchor.Drive.Id));
        }
    }

    private static async Task<bool> DeleteAsync(IStorageProvider provider, StorageItem item, DeleteMode mode, CancellationToken cancellationToken)
    {
        await provider.DeleteAsync(item.Id, new DeleteOptions { Recursive = item.IsFolder, Mode = mode }, cancellationToken).ConfigureAwait(false);
        return false;
    }

    private static async Task<bool> MoveAsync(IStorageProvider provider, StorageItem item, StorageItem destination, BulkConflictPolicy? conflict, CancellationToken cancellationToken)
    {
        if (item.ParentId == destination.Id)
        {
            return true;
        }

        try
        {
            if (conflict is null && await provider.TryGetChildAsync(destination.Id, item.Name, cancellationToken).ConfigureAwait(false) is not null)
                throw StorageException.AlreadyExists(destination.Id, item.Name);
            await provider.MoveAsync(item.Id, destination.Id, item.Name, new MoveOptions { Conflict = ToConflict(conflict) }, cancellationToken).ConfigureAwait(false);
            return false;
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists && conflict == BulkConflictPolicy.Skip)
        {
            return true;
        }
    }

    private static async Task<bool> CopyAsync(
        IStorageProvider provider, StorageItem item, StorageItem destination, BulkConflictPolicy? conflict,
        int parallelism, OperationTracker tracker, CancellationToken cancellationToken)
    {
        bool sameItem = item.ParentId == destination.Id;
        if (sameItem && conflict is null)
            throw StorageException.AlreadyExists(destination.Id, item.Name);
        if (sameItem && conflict is BulkConflictPolicy.Skip or BulkConflictPolicy.Overwrite)
            return true;

        bool manualFolder = item.IsFolder && !provider.Can(ProviderCapabilities.ServerSideFolderCopy);
        // Same-parent copies need an explicit new name on services that reject copying an item onto itself.
        // Providers without collection COPY also need a new folder before recursing.
        bool chooseName = conflict == BulkConflictPolicy.Rename && (sameItem || manualFolder);
        StorageItem? folder;
        for (int ordinal = sameItem && chooseName ? 2 : 1; ; ordinal++)
        {
            string name = ordinal == 1 ? item.Name : WindowsNames.GetDuplicateName(item.Name, ordinal);
            try
            {
                if (conflict is null || manualFolder || chooseName)
                {
                    StorageItem? existing = await provider.TryGetChildAsync(destination.Id, name, cancellationToken).ConfigureAwait(false);
                    if (existing is not null)
                    {
                        if (manualFolder && conflict == BulkConflictPolicy.Overwrite && existing.IsFolder && existing.Id != item.Id)
                        {
                            folder = existing;
                            break;
                        }

                        throw StorageException.AlreadyExists(destination.Id, name);
                    }
                }

                if (!manualFolder)
                {
                    await provider.CopyAsync(item.Id, destination.Id, name,
                        new CopyOptions { Conflict = chooseName ? ConflictPolicy.Fail : ToConflict(conflict) }, cancellationToken).ConfigureAwait(false);
                    return false;
                }

                folder = await provider.CreateFolderAsync(destination.Id, name, cancellationToken).ConfigureAwait(false);
                break;
            }
            catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists && conflict == BulkConflictPolicy.Skip)
            {
                return true;
            }
            catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists && chooseName && ordinal < 10000)
            {
                // The candidate may have been taken after the lookup. Reserve the next one without replacing.
            }
        }

        await TransferChildrenAsync(provider.ListAllAsync(item.Id, null, cancellationToken),
            child => child.IsFolder, child => child.Name, async child =>
            {
                try
                {
                    return await CopyAsync(provider, child, folder, conflict, parallelism, tracker, cancellationToken).ConfigureAwait(false);
                }
                catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists && conflict is null)
                {
                    // Replaying a partially copied folder could repeat successful children.
                    throw StorageException.Conflict(folder.Id, $"the destination child '{child.Name}' already exists", exception);
                }
            }, parallelism, tracker, cancellationToken).ConfigureAwait(false);

        return false;
    }

    private static async Task<bool> DownloadAsync(
        IStorageProvider provider, IVirtualVolumeSession session, StorageItem item, string localFolder, BulkConflictPolicy conflict,
        int parallelism, OperationTracker tracker, CancellationToken cancellationToken)
    {
        // Cloud documents are downloaded in one of the provider's export formats. Give the local
        // copy that format's extension rather than retaining the cloud-only source extension.
        ExportFormat? export = item.Kind == ItemKind.NativeDocument ? item.ExportFormats.FirstOrDefault() : null;
        string target = Path.Combine(localFolder, DownloadName(item, export));
        if (item.IsFolder)
        {
            string? folder = ReserveLocalFolder(target, conflict, cancellationToken);
            if (folder is null)
                return true;
            await TransferChildrenAsync(provider.ListAllAsync(item.Id, null, cancellationToken),
                child => child.IsFolder, child => DownloadName(child, child.Kind == ItemKind.NativeDocument ? child.ExportFormats.FirstOrDefault() : null),
                child => DownloadAsync(provider, session, child, folder, conflict, parallelism, tracker, cancellationToken),
                parallelism, tracker, cancellationToken).ConfigureAwait(false);

            return false;
        }

        if (conflict == BulkConflictPolicy.Skip && (File.Exists(target) || Directory.Exists(target)))
            return true;

        tracker.AddBytes(item.Size ?? 0);
        var readOptions = new ReadOptions { ExportMimeType = export?.MimeType, IfVersion = item.Version, Sequential = true };
        Stream content = await provider.OpenReadAsync(item.Id, 0, null, readOptions, cancellationToken).ConfigureAwait(false);
        await using (content.ConfigureAwait(false))
        {
            string temporary = Path.Combine(localFolder, $".{Guid.NewGuid():N}.drivio-part");
            bool created = false;
            try
            {
                await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
                {
                    created = true;
                    await CopyDownloadAsync(content, file, export is null ? item.Size : null, session, tracker.BytesDone, cancellationToken).ConfigureAwait(false);
                }

                if (item.ModifiedUtc is { } modified)
                    File.SetLastWriteTimeUtc(temporary, modified.UtcDateTime);

                string preferred = target;
                int ordinal = 1;
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        File.Move(temporary, target, overwrite: conflict == BulkConflictPolicy.Overwrite);
                        break;
                    }
                    catch (IOException) when (conflict == BulkConflictPolicy.Rename && ordinal < 10000 && (File.Exists(target) || Directory.Exists(target)))
                    {
                        target = Path.Combine(localFolder, WindowsNames.GetDuplicateName(Path.GetFileName(preferred), ++ordinal));
                    }
                    catch (IOException) when (conflict == BulkConflictPolicy.Skip && (File.Exists(target) || Directory.Exists(target)))
                    {
                        TryDelete(temporary);
                        return true;
                    }
                }
            }
            catch
            {
                if (created)
                    TryDelete(temporary);
                throw;
            }
        }

        return false;
    }

    internal static async Task CopyDownloadAsync(Stream content, Stream file, long? expectedSize,
        IVirtualVolumeSession session, Action<long> progress, CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(TransferBudgetChunkBytes);
        try
        {
            long total = 0;
            int read;
            while ((read = await content.ReadAsync(buffer.AsMemory(0, TransferBudgetChunkBytes), cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > expectedSize)
                    throw StorageException.Integrity("the downloaded file exceeds its reported size");
                await session.ReserveTransferAsync(TransferDirection.Download, read, cancellationToken).ConfigureAwait(false);
                await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                progress(read);
            }
            if (total < expectedSize)
                throw StorageException.Integrity("the download ended before the expected file size");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static string? ReserveLocalFolder(string target, BulkConflictPolicy policy, CancellationToken token)
    {
        if (policy == BulkConflictPolicy.Overwrite)
        {
            DirectoryInfo directory = Directory.CreateDirectory(target);
            if (directory.LinkTarget is not null)
                throw new IOException("Cannot merge a download into a directory link.");
            return target;
        }

        // Directory.CreateDirectory succeeds even for an existing directory. Rename an empty
        // sibling instead, so two downloads cannot accidentally merge separate selections.
        string parent = Path.GetDirectoryName(target)!;
        string name = Path.GetFileName(target);
        string? temporary = null;
        try
        {
            for (int ordinal = 1; ordinal <= 10000; ordinal++)
            {
                token.ThrowIfCancellationRequested();
                string candidate = ordinal == 1 ? target : Path.Combine(parent, WindowsNames.GetDuplicateName(name, ordinal));
                if (!Directory.Exists(candidate) && !File.Exists(candidate))
                {
                    temporary ??= Directory.CreateDirectory(Path.Combine(parent, $".{Guid.NewGuid():N}.drivio-part")).FullName;
                    try
                    {
                        Directory.Move(temporary, candidate);
                        temporary = null;
                        return candidate;
                    }
                    catch (IOException) when (File.Exists(candidate) || Directory.Exists(candidate))
                    {
                        // The name was taken after the lookup.
                    }
                }
                if (policy == BulkConflictPolicy.Skip)
                    return null;
            }
            throw new IOException("No unused destination folder name was found.");
        }
        finally
        {
            if (temporary is not null)
                Directory.Delete(temporary);
        }
    }

    private static async Task<StorageItem?> ReserveUploadFolderAsync(
        IStorageProvider provider, ItemId parent, string name, BulkConflictPolicy policy, CancellationToken token)
    {
        for (int ordinal = 1; ordinal <= 10000; ordinal++)
        {
            token.ThrowIfCancellationRequested();
            string candidate = ordinal == 1 ? name : WindowsNames.GetDuplicateName(name, ordinal);
            StorageItem? existing = await provider.TryGetChildAsync(parent, candidate, token).ConfigureAwait(false);
            if (existing is null)
            {
                try
                {
                    return await provider.CreateFolderAsync(parent, candidate, token).ConfigureAwait(false);
                }
                catch (StorageException ex) when (ex.Kind == StorageErrorKind.AlreadyExists)
                {
                    if (policy == BulkConflictPolicy.Overwrite)
                    {
                        existing = await provider.TryGetChildAsync(parent, candidate, token).ConfigureAwait(false);
                        if (existing is null)
                            throw;
                    }
                }
            }
            if (policy == BulkConflictPolicy.Skip)
                return null;
            if (policy == BulkConflictPolicy.Overwrite && existing is not null)
                return existing.IsFolder ? existing : throw StorageException.WrongItemType(existing.Id, ItemKind.Folder);
        }
        throw StorageException.AlreadyExists(parent, name);
    }

    private static async Task<bool> UploadAsync(
        IStorageProvider provider, IVirtualVolumeSession session, string localPath, StorageItem destination, BulkConflictPolicy conflict,
        int parallelism, OperationTracker tracker, CancellationToken cancellationToken)
    {
        string name = Path.GetFileName(localPath.TrimEnd('\\', '/'));
        if (Directory.Exists(localPath))
        {
            if (new DirectoryInfo(localPath).LinkTarget is not null)
                throw new IOException("Cannot recursively upload a directory link.");
            StorageItem? folder = await ReserveUploadFolderAsync(provider, destination.Id, name, conflict, cancellationToken).ConfigureAwait(false);
            if (folder is null)
                return true;
            await TransferChildrenAsync(Directory.EnumerateFileSystemEntries(localPath).ToAsyncEnumerable(),
                Directory.Exists, entry => Path.GetFileName(entry),
                entry => UploadAsync(provider, session, entry, folder, conflict, parallelism, tracker, cancellationToken),
                parallelism, tracker, cancellationToken).ConfigureAwait(false);

            return false;
        }

        if (!File.Exists(localPath))
        {
            throw new StorageException(StorageErrorKind.NotFound, "The local file does not exist.");
        }

        try
        {
            await using var content = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
            long length = content.Length;
            tracker.AddBytes(length);
            var options = new UploadOptions { Conflict = ToConflict(conflict), ModifiedUtc = File.GetLastWriteTimeUtc(content.SafeFileHandle) };
            ProviderLimits limits = provider.Info.Limits;
            if (limits.MaxSimpleUploadSize is { } simple && length > simple && provider.Can(ProviderCapabilities.UploadSessions))
            {
                await UploadInPartsAsync(provider, session, new UploadTarget { Parent = destination.Id, Name = name }, content, length, options, tracker, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                long reported = 0;
                await provider.UploadAsync(
                    new UploadTarget { Parent = destination.Id, Name = name },
                    new BudgetedReadStream(content, session),
                    length,
                    options,
                    new InlineProgress<long>(sent =>
                    {
                        long delta = sent - Interlocked.Exchange(ref reported, sent);
                        if (delta > 0)
                        {
                            tracker.BytesDone(delta);
                        }
                    }),
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists && conflict == BulkConflictPolicy.Skip)
        {
            return true;
        }

        return false;
    }

    private static string DownloadName(StorageItem item, ExportFormat? export) =>
        LocalName(export is null ? item.Name : Path.ChangeExtension(item.Name, export.Extension));

    private static async Task TransferChildrenAsync<T>(
        IAsyncEnumerable<T> children, Func<T, bool> isDirectory, Func<T, string> targetName, Func<T, Task<bool>> transfer,
        int parallelism, OperationTracker tracker, CancellationToken cancellationToken)
    {
        var inFlight = new Dictionary<string, Task>(parallelism, StringComparer.OrdinalIgnoreCase);
        ExceptionDispatchInfo? firstFailure = null;
        try
        {
            await foreach (T child in children.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool directory = isDirectory(child);
                string name = targetName(child);
                if (directory)
                    await FinishBatchAsync().ConfigureAwait(false);
                else if (inFlight.Remove(name, out Task? previous))
                    await previous.ConfigureAwait(false);
                else if (inFlight.Count == parallelism)
                {
                    // Keep other slots busy while a large or slow sibling is still transferring.
                    Task completed = await Task.WhenAny(inFlight.Values).ConfigureAwait(false);
                    inFlight.Remove(inFlight.First(pair => pair.Value == completed).Key);
                    await completed.ConfigureAwait(false);
                }

                cancellationToken.ThrowIfCancellationRequested();
                tracker.AddTotal(1);
                if (directory)
                {
                    await TransferChildAsync(child).ConfigureAwait(false);
                }
                else
                {
                    inFlight.Add(name, TransferChildAsync(child));
                }
            }
        }
        finally
        {
            await FinishBatchAsync().ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        firstFailure?.Throw();

        async Task TransferChildAsync(T child)
        {
            try
            {
                await transfer(child).ConfigureAwait(false);
            }
            catch (Exception error) when (IsChildFailure(error))
            {
                // Record the folder as partially failed, but still process independent siblings.
                // Cancellation, lost connectivity and exhausted storage must stop scheduling work.
                Interlocked.CompareExchange(ref firstFailure, ExceptionDispatchInfo.Capture(error), null);
            }
            finally
            {
                tracker.CountNested();
            }
        }

        static bool IsChildFailure(Exception error) =>
            // Windows sharing and byte-range locks on a local file are scoped to that file.
            (OperatingSystem.IsWindows() && error is IOException io && (io.HResult & 0xFFFF) is 32 or 33)
            || error is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException or PathTooLongException
                or StorageException { Kind: StorageErrorKind.NotFound or StorageErrorKind.AlreadyExists
                    or StorageErrorKind.AccessDenied or StorageErrorKind.Conflict or StorageErrorKind.Locked
                    or StorageErrorKind.CheckedOut or StorageErrorKind.InvalidName or StorageErrorKind.TooLarge
                    or StorageErrorKind.WrongItemType or StorageErrorKind.ContentUnavailable };

        async Task FinishBatchAsync()
        {
            if (inFlight.Count == 0)
                return;
            Task completion = Task.WhenAll(inFlight.Values);
            inFlight.Clear();
            await completion.ConfigureAwait(false);
        }
    }

    private static async Task UploadInPartsAsync(
        IStorageProvider provider, IVirtualVolumeSession volume, UploadTarget target, FileStream content, long length, UploadOptions options, OperationTracker tracker, CancellationToken cancellationToken)
    {
        IUploadSession session = await provider.BeginUploadAsync(target, length, options, cancellationToken).ConfigureAwait(false);
        await using (session.ConfigureAwait(false))
        {
            try
            {
                ProviderLimits limits = provider.Info.Limits;
                IReadOnlyList<UploadPart> parts = UploadPlan.Create(length, limits.PreferredPartSize ?? EngineLimits.DefaultChunkSizeBytes, limits, session.PartSize);
                foreach (UploadPart part in parts)
                {
                    content.Position = part.Offset;
                    using var window = new BudgetedReadStream(new BoundedReadStream(content, part.Length), volume);
                    await session.WritePartAsync(part.Offset, window, part.Length, part.IsLast, null, cancellationToken).ConfigureAwait(false);
                    tracker.BytesDone(part.Length);
                }

                await session.CompleteAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                try
                {
                    await session.AbortAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (StorageException)
                {
                    // The session lapses on the server by itself.
                }

                throw;
            }
        }
    }

    private static ConflictPolicy ToConflict(BulkConflictPolicy? policy) => policy switch
    {
        BulkConflictPolicy.Overwrite => ConflictPolicy.Replace,
        BulkConflictPolicy.Rename => ConflictPolicy.Rename,
        _ => ConflictPolicy.Fail,
    };

    private static string LocalName(string remoteName)
    {
        string encoded = WindowsNames.Encode(remoteName);
        return encoded.Length == 0 ? "_" : encoded;
    }


    /// <summary>
    /// Limits shell uploads with the same bucket used by file-system writes. The stream returns at most one
    /// bounded chunk per read, so parallel uploads cannot queue an entire file against the drive's allowance.
    /// </summary>
    private sealed class BudgetedReadStream(Stream inner, IVirtualVolumeSession volume) : Stream
    {
        public override bool CanRead => inner.CanRead;

        public override bool CanSeek => inner.CanSeek;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int count = Math.Min(buffer.Length, TransferBudgetChunkBytes);
            int read = await inner.ReadAsync(buffer[..count], cancellationToken).ConfigureAwait(false);
            await volume.ReserveTransferAsync(TransferDirection.Upload, read, cancellationToken).ConfigureAwait(false);
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void Flush() => inner.Flush();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                inner.Dispose();
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>A read-only window of a stream, for one part of an upload session.</summary>
    private sealed class BoundedReadStream : Stream
    {
        private readonly Stream _inner;
        private long _remaining;

        public BoundedReadStream(Stream inner, long length)
        {
            _inner = inner;
            _remaining = length;
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_remaining <= 0)
            {
                return 0;
            }

            int read = _inner.Read(buffer[..(int)Math.Min(buffer.Length, _remaining)]);
            _remaining -= read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_remaining <= 0)
            {
                return 0;
            }

            int read = await _inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _remaining)], cancellationToken).ConfigureAwait(false);
            _remaining -= read;
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Counts the items and bytes of an operation and reports its progress.</summary>
    private sealed class OperationTracker
    {
        private const int MaxFailures = 100;
        private readonly object _gate = new();
        private readonly IProgress<ItemOperationProgress>? _progress;
        private readonly TimeProvider _time;
        private readonly List<ItemFailure> _failures = [];
        private readonly List<int> _deferred = [];
        private long _total;
        private long _done;
        private int _topLevelTotal;
        private int _succeeded;
        private int _failed;
        private int _skipped;
        private long _bytesTotal;
        private long _bytesDone;
        private long _bulkDisplayDone;
        private long _lastReport;
        private ItemOperationState _state = ItemOperationState.Preparing;
        private string? _currentSource;
        private string? _currentDestination;

        public OperationTracker(int total, IProgress<ItemOperationProgress>? progress, TimeProvider time)
        {
            _total = total;
            _topLevelTotal = total;
            _progress = progress;
            _time = time;
        }

        public void Report(ItemOperationState state)
        {
            lock (_gate)
            {
                _state = state;
            }

            Send(force: true);
        }

        public void Running(string source, string? destination)
        {
            lock (_gate)
            {
                _state = ItemOperationState.Running;
                _currentSource = source;
                _currentDestination = destination;
            }

            Send(force: false);
        }

        public void AddTotal(int count)
        {
            Interlocked.Add(ref _total, count);
        }

        public void AddBytes(long bytes)
        {
            Interlocked.Add(ref _bytesTotal, bytes);
        }

        public void BytesDone(long bytes)
        {
            Interlocked.Add(ref _bytesDone, bytes);
            Send(force: false);
        }

        public void BulkItems(long itemsTotal, long itemsDone, int submittedCount, int completedBeforeBulk)
        {
            lock (_gate)
            {
                _total = Math.Max(_total, _topLevelTotal + Math.Max(0, itemsTotal - submittedCount));
                _bulkDisplayDone = Math.Max(_bulkDisplayDone, completedBeforeBulk + itemsDone);
            }

            Send(force: false);
        }

        public void CountNested()
        {
            Interlocked.Increment(ref _done);
        }

        public void Succeeded(string source)
        {
            Interlocked.Increment(ref _succeeded);
            Interlocked.Increment(ref _done);
            Send(force: false);
        }

        public void Skipped(string source)
        {
            Interlocked.Increment(ref _skipped);
            Interlocked.Increment(ref _done);
            Send(force: false);
        }

        public void Failed(string source, EngineError error)
        {
            var failure = new ItemFailure(source, error);
            Interlocked.Increment(ref _failed);
            Interlocked.Increment(ref _done);
            lock (_gate)
            {
                if (_failures.Count < MaxFailures)
                {
                    _failures.Add(failure);
                }
            }

            _progress?.Report(Build() with { Failure = failure });
        }

        public void Defer(int sourceIndex)
        {
            lock (_gate)
                _deferred.Add(sourceIndex);
            Interlocked.Increment(ref _done);
            Send(force: false);
        }

        public ItemOperationResult Finish(ItemOperationState state, bool interactive = false)
        {
            lock (_gate)
            {
                _state = state;
                int counted = _succeeded + _failed + _skipped + _deferred.Count;
                if (state == ItemOperationState.Cancelled && counted < _topLevelTotal)
                {
                    _skipped += _topLevelTotal - counted;
                }
            }

            Send(force: true);
            lock (_gate)
            {
                return new ItemOperationResult
                {
                    State = state,
                    Total = Math.Max(_topLevelTotal, _succeeded + _failed + _skipped),
                    Succeeded = _succeeded,
                    Failed = _failed,
                    Skipped = _skipped,
                    Failures = [.. _failures],
                    ExplorerPending = interactive ? [.. _deferred.Order()] : null,
                };
            }
        }

        private void Send(bool force)
        {
            if (_progress is null)
            {
                return;
            }

            long now = _time.GetTimestamp();
            long last = Interlocked.Read(ref _lastReport);
            if (!force && last != 0 && _time.GetElapsedTime(last, now) < TimeSpan.FromMilliseconds(IDriveItemService.ProgressMinIntervalMilliseconds))
            {
                return;
            }

            if (!force && Interlocked.CompareExchange(ref _lastReport, now, last) != last)
            {
                return;
            }

            Interlocked.Exchange(ref _lastReport, now);
            _progress.Report(Build());
        }

        private ItemOperationProgress Build()
        {
            lock (_gate)
            {
                return new ItemOperationProgress
                {
                    State = _state,
                    ItemsTotal = Math.Max(_total, _bulkDisplayDone),
                    ItemsDone = Math.Max(_done, _bulkDisplayDone),
                    BytesTotal = Interlocked.Read(ref _bytesTotal),
                    BytesDone = Interlocked.Read(ref _bytesDone),
                    CurrentSource = _currentSource,
                    CurrentDestination = _currentDestination,
                };
            }
        }
    }
}
