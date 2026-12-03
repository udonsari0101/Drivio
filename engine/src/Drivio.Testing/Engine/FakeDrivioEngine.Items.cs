using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Security;
using Drivio.Core.Storage;
using Drivio.Testing.Storage;

namespace Drivio.Testing.Engine;

public sealed partial class FakeDrivioEngine
{
    /// <summary>Item operations on connected drives, carried out on the drive's in-memory storage.</summary>
    internal sealed class ItemService(FakeDrivioEngine engine) : IDriveItemService
    {
        private readonly Dictionary<(Guid Drive, string Path), string> _lockTokens = [];

        public async ValueTask<ItemStateResult> GetStateAsync(ItemStateRequest request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            cancellationToken.ThrowIfCancellationRequested();
            if (Locate(request.Paths.FirstOrDefault(), out Target target) is { } error)
            {
                return new ItemStateResult { Error = error };
            }

            var items = new List<ItemState>();
            foreach (string path in request.Paths)
            {
                if (Locate(path, out Target item) is { } itemError || item.Drive.Definition.Id != target.Drive.Definition.Id)
                {
                    items.Add(new ItemState { Path = path, Error = EngineError.Create(EngineErrorKind.NotSupported, "The paths lie on different drives.") });
                    continue;
                }

                StorageItem? found = await item.Provider.ResolvePathAsync(item.StorePath, cancellationToken).ConfigureAwait(false);
                ItemLockInfo? lockInfo = null;
                if ((request.Parts & ItemStateParts.Lock) != 0 && found is not null && item.Provider.GetFeature<IFileLockOperations>() is { } locks)
                {
                    lockInfo = ToLockInfo(await locks.GetLockStateAsync(found.Id, cancellationToken).ConfigureAwait(false));
                }

                CheckOutState? checkOut = null;
                if ((request.Parts & ItemStateParts.CheckOut) != 0 && found is not null && item.Provider.GetFeature<ICheckOutOperations>() is { } checkOuts)
                {
                    checkOut = await checkOuts.GetCheckOutStateAsync(found.Id, cancellationToken).ConfigureAwait(false);
                }

                items.Add(new ItemState
                {
                    Path = path,
                    Exists = found is not null,
                    IsFolder = found?.IsFolder == true,
                    IsRoot = item.StorePath.IsRoot,
                    Size = found?.Size,
                    ModifiedUtc = found?.ModifiedUtc,
                    IsNativeDocument = found?.Kind == ItemKind.NativeDocument,
                    Verbs = found is null ? ItemVerbs.None : Verbs(item),
                    Lock = lockInfo,
                    CheckOut = checkOut,
                    WebUrl = (request.Parts & ItemStateParts.WebLink) != 0 ? found?.WebUrl : null,
                });
            }

            return new ItemStateResult { Drive = Capabilities(target), Items = items };
        }

        public ValueTask<ItemMenuResult> GetMenuAsync(ItemMenuRequest request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            cancellationToken.ThrowIfCancellationRequested();
            string? first = request.Paths.FirstOrDefault() ?? request.TargetFolder;
            if (first is null)
            {
                return ValueTask.FromResult(new ItemMenuResult());
            }

            if (Locate(first, out Target target) is { } error)
            {
                // A selection on no drive gets an empty menu. A mounted drive that lost its connection is
                // offered "connect again" and "disconnect"; any other refusal (not mounted, locked) is the
                // documented error.
                return ValueTask.FromResult(error.Kind switch
                {
                    EngineErrorKind.DriveNotFound => new ItemMenuResult(),
                    EngineErrorKind.NotConnected when IsMountedButDisconnected(error.DriveId) => new ItemMenuResult
                    {
                        Entries =
                        [
                            Entry(ItemMenuVerb.ConnectDrive, CommandTargets.AnyItems | CommandTargets.RootFolder),
                            Entry(ItemMenuVerb.DisconnectDrive, CommandTargets.AnyItems | CommandTargets.RootFolder),
                        ],
                    },
                    _ => new ItemMenuResult { Error = error },
                });
            }

            if (request.Paths.Any(path => Locate(path, out Target other) is not null || other.Drive.Definition.Id != target.Drive.Definition.Id))
            {
                return ValueTask.FromResult(new ItemMenuResult());
            }

            DriveItemCapabilities capabilities = Capabilities(target);
            ItemVerbs verbs = capabilities.Verbs;
            var entries = new List<ItemMenuEntry>();
            bool hasSelection = request.Paths.Count > 0;

            // A drop: the quick copy and move the drag source allows; the drop setting decides whether a
            // plain drop runs the quick copy (the storage) or is left to the file manager.
            if (request.IsDragDrop && hasSelection)
            {
                if (capabilities.CanCopyInternal && (request.AllowedEffects & ItemDropEffects.Copy) != 0)
                {
                    entries.Add(Entry(ItemMenuVerb.QuickCopy, CommandTargets.AnyItems, CommandExecution.WithProgress,
                        isDefault: capabilities.DefaultAction == Core.FileSystem.QuickOperationDefaultAction.Storage));
                }

                if (capabilities.CanMove && (request.AllowedEffects & ItemDropEffects.Move) != 0)
                {
                    entries.Add(Entry(ItemMenuVerb.QuickMove, CommandTargets.AnyItems, CommandExecution.WithProgress));
                }

                return ValueTask.FromResult(new ItemMenuResult { Drive = capabilities, Entries = entries });
            }

            void Add(ItemVerbs verb, ItemMenuVerb menuVerb, CommandTargets targets = CommandTargets.AnyItems, CommandExecution execution = CommandExecution.Inline)
            {
                if ((verbs & verb) != 0)
                {
                    entries.Add(Entry(menuVerb, targets, execution));
                }
            }

            Add(ItemVerbs.QuickCopy, ItemMenuVerb.QuickCopy, execution: CommandExecution.WithProgress);
            Add(ItemVerbs.QuickMove, ItemMenuVerb.QuickMove, execution: CommandExecution.WithProgress);
            Add(ItemVerbs.QuickDelete, ItemMenuVerb.QuickDelete, execution: CommandExecution.WithProgress);
            Add(ItemVerbs.Trash, ItemMenuVerb.ViewTrash, CommandTargets.RootFolder | CommandTargets.SingleFolder);
            Add(ItemVerbs.Revisions, ItemMenuVerb.ShowRevisions, CommandTargets.SingleFile);
            if (request.Paths.Count == 1)
            {
                if (capabilities.ShareLinks is { CreateLinks: true } && !capabilities.IsReadOnly)
                    entries.Add(Entry(ItemMenuVerb.CreateShareLink, CommandTargets.SingleItem));
                if (capabilities.ShareLinks is { ReadLinks: true } || (verbs & ItemVerbs.WebLink) != 0)
                    entries.Add(Entry(ItemMenuVerb.CopyLink, CommandTargets.SingleItem));
            }
            Add(ItemVerbs.WebLink, ItemMenuVerb.OpenLink, CommandTargets.SingleItem);
            Add(ItemVerbs.Lock, ItemMenuVerb.Lock, CommandTargets.SingleFile);
            Add(ItemVerbs.Unlock, ItemMenuVerb.Unlock, CommandTargets.SingleFile);
            Add(ItemVerbs.CheckOut, ItemMenuVerb.CheckOut, CommandTargets.SingleFile);
            Add(ItemVerbs.CheckIn, ItemMenuVerb.CheckIn, CommandTargets.SingleFile);
            entries.Add(new ItemMenuEntry { Id = "separator", Kind = ItemMenuEntryKind.Separator });
            entries.Add(Entry(ItemMenuVerb.RefreshFolder, CommandTargets.RootFolder | CommandTargets.SingleFolder));
            entries.Add(Entry(ItemMenuVerb.DisconnectDrive, CommandTargets.RootFolder));
            return ValueTask.FromResult(new ItemMenuResult { Drive = capabilities, Entries = entries });
        }

        // An entry of a built-in verb: its caption is the catalogue key the engine uses (EngineStringKeys.Items).
        private static ItemMenuEntry Entry(ItemMenuVerb verb, CommandTargets targets, CommandExecution execution = CommandExecution.Inline, bool isDefault = false) => new()
        {
            Id = verb.ToString(),
            Kind = ItemMenuEntryKind.Command,
            Verb = verb,
            TitleKey = EngineStringKeys.MenuVerbTitle(verb),
            Targets = targets,
            Execution = execution,
            IsDefault = isDefault,
        };

        private bool IsMountedButDisconnected(Guid? driveId)
        {
            lock (engine.Gate)
            {
                return driveId is { } id && engine.DriveEntries.TryGetValue(id, out DriveEntry? entry) && entry.Status.Mount is not null;
            }
        }

        public async ValueTask<ItemOperationResult> RunOperationAsync(
            ItemOperationRequest request, IProgress<ItemOperationProgress>? progress, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            cancellationToken.ThrowIfCancellationRequested();
            bool upload = request.Kind == ItemOperationKind.Upload;
            string? onDrive = upload ? request.Destination : request.Sources.FirstOrDefault();
            if (Locate(onDrive, out Target target) is { } error)
            {
                return new ItemOperationResult { Error = error, State = ItemOperationState.Failed };
            }

            if (request.Kind != ItemOperationKind.Download && target.Drive.Definition.Behavior.ReadOnly)
            {
                return new ItemOperationResult { Error = ReadOnly(target), State = ItemOperationState.Failed };
            }

            progress?.Report(new ItemOperationProgress { State = ItemOperationState.Preparing });
            progress?.Report(new ItemOperationProgress { State = ItemOperationState.Started, ItemsTotal = request.Sources.Count });
            var failures = new List<ItemFailure>();
            int succeeded = 0;
            int skipped = 0;
            int done = 0;
            foreach (string source in request.Sources)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    progress?.Report(new ItemOperationProgress { State = ItemOperationState.Cancelled, ItemsTotal = request.Sources.Count, ItemsDone = done });
                    return new ItemOperationResult { State = ItemOperationState.Cancelled, Total = request.Sources.Count, Succeeded = succeeded, Failed = failures.Count, Skipped = skipped, Failures = failures };
                }

                progress?.Report(new ItemOperationProgress { State = ItemOperationState.Running, ItemsTotal = request.Sources.Count, ItemsDone = done, CurrentSource = source, CurrentDestination = request.Destination });
                try
                {
                    bool processed = await RunOneAsync(request, target, source, cancellationToken).ConfigureAwait(false);
                    if (processed)
                    {
                        succeeded++;
                    }
                    else
                    {
                        skipped++;
                    }
                }
                catch (StorageException exception)
                {
                    var failure = new ItemFailure(source, EngineError.FromStorage(exception.ToError(), target.Drive.Definition.Id));
                    failures.Add(failure);
                    progress?.Report(new ItemOperationProgress { State = ItemOperationState.Running, ItemsTotal = request.Sources.Count, ItemsDone = done, Failure = failure });
                }

                done++;
            }

            progress?.Report(new ItemOperationProgress { State = ItemOperationState.Completed, ItemsTotal = request.Sources.Count, ItemsDone = done });
            return new ItemOperationResult
            {
                State = ItemOperationState.Completed,
                Total = request.Sources.Count,
                Succeeded = succeeded,
                Failed = failures.Count,
                Skipped = skipped,
                Failures = failures,
            };
        }

        public ValueTask<EngineResult> RefreshFolderAsync(string folderPath, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(folderPath);
            cancellationToken.ThrowIfCancellationRequested();
            if (Locate(folderPath, out Target target) is { } error)
            {
                return ValueTask.FromResult(EngineResult.Failure(error));
            }

            engine.NotificationsImpl.Raise(EngineNoticeKind.RefreshFolder, target.Drive.Definition.Id, ("path", folderPath));
            return ValueTask.FromResult(EngineResult.Success);
        }

        public ValueTask<EngineResult<TrashListing>> ListTrashAsync(TrashListRequest request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            return RunAsync<ITrashOperations, TrashListing>(request.Path, cancellationToken, async (target, trash) =>
            {
                var options = new TrashListOptions { PageSize = request.PageSize, ContinuationToken = request.ContinuationToken };
                await foreach (TrashPage page in trash.ListTrashAsync(options, cancellationToken).ConfigureAwait(false))
                {
                    return new TrashListing([.. page.Entries.Select(ToTrashItem)], page.ContinuationToken, trash.SupportedActions);
                }

                return new TrashListing([], null, trash.SupportedActions);
            });
        }

        public async ValueTask<ItemOperationResult> RunTrashActionAsync(TrashActionRequest request, IProgress<ItemOperationProgress>? progress, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            EngineResult<ItemOperationResult> result = await RunAsync<ITrashOperations, ItemOperationResult>(request.Path, cancellationToken, async (target, trash) =>
            {
                if (request.Action == TrashActionKind.Empty)
                {
                    await trash.EmptyTrashAsync(cancellationToken).ConfigureAwait(false);
                    return new ItemOperationResult { Total = 1, Succeeded = 1 };
                }

                ItemId? parent = null;
                if (request.RestoreTo is { } restoreTo)
                {
                    if (Locate(restoreTo, out Target destination) is { } error)
                    {
                        return new ItemOperationResult { Error = error, State = ItemOperationState.Failed };
                    }

                    parent = (await Resolve(destination, cancellationToken).ConfigureAwait(false)).Id;
                }

                var failures = new List<ItemFailure>();
                foreach (string id in request.ItemIds)
                {
                    try
                    {
                        if (request.Action == TrashActionKind.Restore)
                        {
                            await trash.RestoreAsync(new ItemId(id), new RestoreOptions { Parent = parent, Conflict = request.Conflict }, cancellationToken).ConfigureAwait(false);
                        }
                        else
                        {
                            await trash.DeleteFromTrashAsync(new ItemId(id), cancellationToken).ConfigureAwait(false);
                        }
                    }
                    catch (StorageException exception)
                    {
                        failures.Add(new ItemFailure(id, EngineError.FromStorage(exception.ToError(), target.Drive.Definition.Id)));
                    }
                }

                return new ItemOperationResult { Total = request.ItemIds.Count, Succeeded = request.ItemIds.Count - failures.Count, Failed = failures.Count, Failures = failures };
            }).ConfigureAwait(false);
            return result.Succeeded ? result.Value! : new ItemOperationResult { Error = result.Error, State = ItemOperationState.Failed };
        }

        public ValueTask<EngineResult<RevisionListing>> ListRevisionsAsync(string path, string? continuationToken, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(path);
            return RunAsync<IRevisionOperations, RevisionListing>(path, cancellationToken, async (target, revisions) =>
            {
                StorageItem item = await Resolve(target, cancellationToken).ConfigureAwait(false);
                await foreach (RevisionPage page in revisions.ListRevisionsAsync(item.Id, continuationToken, cancellationToken).ConfigureAwait(false))
                {
                    return new RevisionListing { Support = revisions.Support, FileName = item.Name, Revisions = page.Revisions, ContinuationToken = page.ContinuationToken };
                }

                return new RevisionListing { Support = revisions.Support, FileName = item.Name };
            });
        }

        public async ValueTask<ItemOperationResult> RunRevisionActionAsync(RevisionActionRequest request, IProgress<ItemOperationProgress>? progress, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            EngineResult<ItemOperationResult> result = await RunAsync<IRevisionOperations, ItemOperationResult>(request.Path, cancellationToken, async (target, revisions) =>
            {
                StorageItem item = await Resolve(target, cancellationToken).ConfigureAwait(false);
                switch (request.Action)
                {
                    case RevisionActionKind.Restore:
                        await revisions.RestoreRevisionAsync(item.Id, request.RevisionId!, cancellationToken).ConfigureAwait(false);
                        return new ItemOperationResult { Total = 1, Succeeded = 1 };
                    case RevisionActionKind.Delete:
                        await revisions.DeleteRevisionAsync(item.Id, request.RevisionId!, cancellationToken).ConfigureAwait(false);
                        return new ItemOperationResult { Total = 1, Succeeded = 1 };
                    case RevisionActionKind.DeleteAll:
                        await revisions.DeleteAllRevisionsAsync(item.Id, cancellationToken).ConfigureAwait(false);
                        return new ItemOperationResult { Total = 1, Succeeded = 1 };
                    case RevisionActionKind.Download:
                        Stream content = await revisions.OpenRevisionReadAsync(item.Id, request.RevisionId!, 0, null, cancellationToken).ConfigureAwait(false);
                        await using (content.ConfigureAwait(false))
                        {
                            using var buffer = new MemoryStream();
                            await content.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
                            string destination = request.DestinationPath ?? throw new ArgumentException("A download needs a destination.", nameof(request));
                            engine.Files[destination] = buffer.ToArray();
                            return new ItemOperationResult { Total = 1, Succeeded = 1, SavedPath = destination };
                        }

                    default:
                        RevisionActionResult custom = await revisions.InvokeCustomActionAsync(item.Id, request.RevisionId!, request.CustomActionKey!, cancellationToken).ConfigureAwait(false);
                        return new ItemOperationResult { Total = 1, Succeeded = 1, Message = custom.Message };
                }
            }).ConfigureAwait(false);
            return result.Succeeded ? result.Value! : new ItemOperationResult { Error = result.Error, State = ItemOperationState.Failed };
        }

        public ValueTask<EngineResult<ItemLinks>> GetLinksAsync(string path, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(path);
            return RunAsync<IShareLinkOperations, ItemLinks>(path, cancellationToken, async (target, links) =>
            {
                ItemId id = (await Resolve(target, cancellationToken).ConfigureAwait(false)).Id;
                ItemLinks result = await links.GetLinksAsync(id, cancellationToken).ConfigureAwait(false);
                return Capabilities(target).IsReadOnly ? result
                    : ShareLinkRevocation.MarkListedLinks(result, links.Support, target.Drive.Definition.Id, id);
            });
        }

        public ValueTask<EngineResult<ObjectRetentionInfo>> GetObjectRetentionAsync(string path, string? versionId, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(path);
            return RunAsync<IObjectRetentionOperations, ObjectRetentionInfo>(path, cancellationToken, async (target, retention) =>
                await retention.GetRetentionAsync((await Resolve(target, cancellationToken).ConfigureAwait(false)).Id, versionId, cancellationToken).ConfigureAwait(false));
        }

        public ValueTask<EngineResult<ShareLink>> CreateShareLinkAsync(string path, ShareLinkRequest? request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(path);
            return RunAsync<IShareLinkOperations, ShareLink>(path, cancellationToken, async (target, links) =>
                await links.CreateShareLinkAsync((await Resolve(target, cancellationToken).ConfigureAwait(false)).Id, request, cancellationToken).ConfigureAwait(false));
        }

        public async ValueTask<EngineResult> RevokeShareLinkAsync(string path, string? linkId, CancellationToken cancellationToken, string? revocationMarker = null)
        {
            ArgumentNullException.ThrowIfNull(path);
            EngineResult<bool> result = await RunAsync<IShareLinkOperations, bool>(path, cancellationToken, async (target, links) =>
            {
                ItemId id = (await Resolve(target, cancellationToken).ConfigureAwait(false)).Id;
                if (revocationMarker is not null)
                    await ShareLinkRevocation.VerifyAsync(links, target.Drive.Definition.Id, id, linkId, revocationMarker, cancellationToken).ConfigureAwait(false);
                await links.RevokeShareLinkAsync(id, linkId, cancellationToken).ConfigureAwait(false);
                return true;
            }).ConfigureAwait(false);
            return result.Succeeded ? EngineResult.Success : EngineResult.Failure(result.Error!);
        }

        public ValueTask<EngineResult<ItemLockInfo>> LockAsync(string path, LockRequest? request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(path);
            return RunAsync<IFileLockOperations, ItemLockInfo>(path, cancellationToken, async (target, locks) =>
            {
                StorageItem item = await Resolve(target, cancellationToken).ConfigureAwait(false);
                FileLock taken = await locks.LockAsync(item.Id, request, cancellationToken).ConfigureAwait(false);
                lock (engine.Gate)
                {
                    _lockTokens[(target.Drive.Definition.Id, target.StorePath.Value)] = taken.Token;
                }

                return new ItemLockInfo { IsLocked = true, IsOwnLock = true, Owner = taken.Owner, Scope = taken.Scope, ExpiresUtc = taken.ExpiresUtc };
            });
        }

        public ValueTask<EngineResult<ItemLockInfo>> UnlockAsync(string path, bool breakForeignLock, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(path);
            return RunAsync<IFileLockOperations, ItemLockInfo>(path, cancellationToken, async (target, locks) =>
            {
                StorageItem item = await Resolve(target, cancellationToken).ConfigureAwait(false);
                string? token;
                lock (engine.Gate)
                {
                    _lockTokens.Remove((target.Drive.Definition.Id, target.StorePath.Value), out token);
                }

                if (token is null && !breakForeignLock)
                {
                    return ToLockInfo(await locks.GetLockStateAsync(item.Id, cancellationToken).ConfigureAwait(false));
                }

                await locks.UnlockAsync(item.Id, token ?? string.Empty, cancellationToken).ConfigureAwait(false);
                return ToLockInfo(await locks.GetLockStateAsync(item.Id, cancellationToken).ConfigureAwait(false));
            });
        }

        public ValueTask<EngineResult<CheckOutState>> RunCheckOutActionAsync(CheckOutActionRequest request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            return RunAsync<ICheckOutOperations, CheckOutState>(request.Path, cancellationToken, async (target, checkOut) =>
            {
                StorageItem item = await Resolve(target, cancellationToken).ConfigureAwait(false);
                _ = request.Action switch
                {
                    CheckOutActionKind.CheckOut => await checkOut.CheckOutAsync(item.Id, cancellationToken).ConfigureAwait(false),
                    CheckOutActionKind.CheckIn => await checkOut.CheckInAsync(item.Id, request.CheckIn, cancellationToken).ConfigureAwait(false),
                    _ => await checkOut.UndoCheckOutAsync(item.Id, cancellationToken).ConfigureAwait(false),
                };
                return await checkOut.GetCheckOutStateAsync(item.Id, cancellationToken).ConfigureAwait(false);
            });
        }

        public async ValueTask<ItemCommandResult> InvokeCommandAsync(ItemCommandRequest request, IProgress<ItemOperationProgress>? progress, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            EngineResult<ItemCommandResult> result = await RunAsync<ICustomCommands, ItemCommandResult>(request.Paths.FirstOrDefault() ?? string.Empty, cancellationToken, async (target, commands) =>
            {
                var items = new List<ItemId>();
                foreach (string path in request.Paths)
                {
                    if (Locate(path, out Target item) is { } error)
                    {
                        return new ItemCommandResult { Error = error };
                    }

                    items.Add((await Resolve(item, cancellationToken).ConfigureAwait(false)).Id);
                }

                ProviderCommandResult produced = await commands.InvokeAsync(
                    new ProviderCommandInvocation { CommandKey = request.CommandKey, Parameter = request.Parameter, Items = items, Answer = request.Answer }, null, cancellationToken).ConfigureAwait(false);
                string? saved = null;
                if (produced.Download is { } download)
                {
                    await using (download.ConfigureAwait(false))
                    {
                        using var buffer = new MemoryStream();
                        await download.Content.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
                        saved = request.DestinationPath ?? download.SuggestedName;
                        engine.Files[saved] = buffer.ToArray();
                    }
                }

                return new ItemCommandResult { MessageKey = produced.MessageKey, Message = produced.Message, Link = produced.Link, SavedPath = saved };
            }).ConfigureAwait(false);
            return result.Succeeded ? result.Value! : new ItemCommandResult { Error = result.Error };
        }

        // ------------------------------------------------------------------ helpers

        private async ValueTask<EngineResult<TResult>> RunAsync<TFeature, TResult>(
            string path, CancellationToken cancellationToken, Func<Target, TFeature, Task<TResult>> action)
            where TFeature : class, IStorageFeature
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Locate(path, out Target target) is { } error)
            {
                return EngineResult<TResult>.Failure(error);
            }

            if (target.Provider.GetFeature<TFeature>() is not { } feature)
            {
                return EngineResult<TResult>.Failure(EngineError.Create(EngineErrorKind.NotSupported, $"The drive does not offer {typeof(TFeature).Name}.", target.Drive.Definition.Id));
            }

            try
            {
                return EngineResult<TResult>.Success(await action(target, feature).ConfigureAwait(false));
            }
            catch (StorageException exception)
            {
                return EngineResult<TResult>.Failure(EngineError.FromStorage(exception.ToError(), target.Drive.Definition.Id));
            }
        }

        private async Task<bool> RunOneAsync(ItemOperationRequest request, Target target, string source, CancellationToken cancellationToken)
        {
            InMemoryStorageProvider provider = target.Provider;
            switch (request.Kind)
            {
                case ItemOperationKind.Delete:
                {
                    if (Locate(source, out Target item) is { } error)
                    {
                        throw new StorageException(StorageErrorKind.NotFound, error.Message);
                    }

                    StorageItem found = await Resolve(item, cancellationToken).ConfigureAwait(false);
                    await provider.DeleteAsync(found.Id, new DeleteOptions { Recursive = true, Mode = request.Delete ?? DeleteMode.Default }, cancellationToken).ConfigureAwait(false);
                    return true;
                }

                case ItemOperationKind.Download:
                {
                    if (Locate(source, out Target item) is { } error)
                    {
                        throw new StorageException(StorageErrorKind.NotFound, error.Message);
                    }

                    StorageItem found = await Resolve(item, cancellationToken).ConfigureAwait(false);
                    Stream content = await provider.OpenReadAsync(found.Id, 0, null, null, cancellationToken).ConfigureAwait(false);
                    await using (content.ConfigureAwait(false))
                    {
                        using var buffer = new MemoryStream();
                        await content.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
                        string destination = Path.Combine(request.Destination ?? throw new ArgumentException("A download needs a destination.", nameof(request)), found.Name);
                        if (engine.Files.ContainsKey(destination) && request.Conflict == BulkConflictPolicy.Skip)
                        {
                            return false;
                        }

                        engine.Files[destination] = buffer.ToArray();
                        return true;
                    }
                }

                case ItemOperationKind.Upload:
                {
                    if (!engine.Files.TryGetValue(source, out byte[]? bytes))
                    {
                        throw StorageException.NotFound(StoragePath.Parse(Path.GetFileName(source)));
                    }

                    StorageItem folder = await Resolve(target, cancellationToken).ConfigureAwait(false);
                    ConflictPolicy policy = request.Conflict switch
                    {
                        BulkConflictPolicy.Rename => ConflictPolicy.Rename,
                        BulkConflictPolicy.Skip => ConflictPolicy.Fail,
                        _ => ConflictPolicy.Replace,
                    };
                    using var stream = new MemoryStream(bytes, writable: false);
                    try
                    {
                        await provider.UploadAsync(UploadTarget.NewChild(folder.Id, Path.GetFileName(source)), stream, bytes.LongLength, new UploadOptions { Conflict = policy }, null, cancellationToken).ConfigureAwait(false);
                    }
                    catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists && request.Conflict == BulkConflictPolicy.Skip)
                    {
                        return false;
                    }

                    return true;
                }

                default:
                {
                    if (Locate(source, out Target item) is { } error || Locate(request.Destination, out Target destination) is { } destinationError)
                    {
                        throw new StorageException(StorageErrorKind.NotFound, "A path lies on no connected drive.");
                    }

                    StorageItem found = await Resolve(item, cancellationToken).ConfigureAwait(false);
                    StorageItem folder = await Resolve(destination, cancellationToken).ConfigureAwait(false);
                    if (await provider.TryGetChildAsync(folder.Id, found.Name, cancellationToken).ConfigureAwait(false) is not null && request.Conflict == BulkConflictPolicy.Skip)
                    {
                        return false;
                    }

                    ConflictPolicy policy = request.Conflict == BulkConflictPolicy.Rename ? ConflictPolicy.Rename : ConflictPolicy.Replace;
                    if (request.Kind == ItemOperationKind.Move)
                    {
                        await provider.MoveAsync(found.Id, folder.Id, found.Name, new MoveOptions { Conflict = policy }, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await provider.CopyAsync(found.Id, folder.Id, found.Name, new CopyOptions { Conflict = policy }, cancellationToken).ConfigureAwait(false);
                    }

                    return true;
                }
            }
        }

        /// <summary>Finds the drive and the storage path of a full Windows path; an error when it lies on no connected drive.</summary>
        private EngineError? Locate(string? path, out Target target)
        {
            target = default;
            if (string.IsNullOrEmpty(path))
            {
                return EngineError.Create(EngineErrorKind.DriveNotFound, "No path was given.");
            }

            if (path.Length > IDriveItemService.MaxPathListLength)
            {
                return EngineError.Create(EngineErrorKind.NotSupported, "Too many items.");
            }

            lock (engine.Gate)
            {
                if (engine.Guard(GuardedOperation.ItemOperations) is { } locked)
                {
                    return locked;
                }

                foreach (DriveEntry entry in engine.DriveEntries.Values)
                {
                    if (entry.Status.Mount is not { } mount)
                    {
                        continue;
                    }

                    foreach (string root in RootsOf(mount))
                    {
                        string bare = root.TrimEnd('\\');
                        if (path.Equals(bare, StringComparison.OrdinalIgnoreCase) || path.StartsWith(bare + "\\", StringComparison.OrdinalIgnoreCase))
                        {
                            if (entry.Status.State != DriveState.Connected || entry.Provider is null)
                            {
                                return EngineError.Create(EngineErrorKind.NotConnected, "The drive is not connected.", entry.Definition.Id);
                            }

                            target = new Target(entry, entry.Provider, StoragePath.FromWindowsPath(path[bare.Length..]));
                            return null;
                        }
                    }
                }

                // A drive that is not mounted is still known by the letter or folder it has stored.
                foreach (DriveEntry entry in engine.DriveEntries.Values)
                {
                    string? stored = entry.Definition.Mount.Target == Core.FileSystem.MountTargetKind.Folder
                        ? entry.Definition.Mount.FolderPath?.TrimEnd('\\')
                        : entry.Definition.Mount.Letter is { } letter ? char.ToUpperInvariant(letter) + ":" : null;
                    if (stored is not null && (path.Equals(stored, StringComparison.OrdinalIgnoreCase) || path.StartsWith(stored + "\\", StringComparison.OrdinalIgnoreCase)))
                    {
                        return EngineError.Create(EngineErrorKind.NotConnected, "The drive is not connected.", entry.Definition.Id);
                    }
                }
            }

            return EngineError.Create(EngineErrorKind.DriveNotFound, "The path lies on no drive.");
        }

        private static async Task<StorageItem> Resolve(Target target, CancellationToken cancellationToken) =>
            await target.Provider.ResolvePathAsync(target.StorePath, cancellationToken).ConfigureAwait(false)
                ?? throw StorageException.NotFound(target.StorePath);

        private static IEnumerable<string> RootsOf(DriveMountInfo mount)
        {
            yield return mount.RootPath;
            if (mount.UncPath is { } unc)
            {
                yield return unc + "\\";
            }
        }

        private ItemVerbs Verbs(Target target)
        {
            ProviderCapabilities caps = target.Provider.Info.Capabilities;
            bool writable = !target.Drive.Definition.Behavior.ReadOnly && !target.Provider.Info.IsReadOnly;
            ItemVerbs verbs = ItemVerbs.Download;
            if (writable)
            {
                verbs |= ItemVerbs.Upload | ItemVerbs.QuickMove | ItemVerbs.QuickDelete;
                if (caps.HasFlag(ProviderCapabilities.ServerSideCopy))
                {
                    verbs |= ItemVerbs.QuickCopy;
                }
            }

            if (caps.HasFlag(ProviderCapabilities.Trash))
            {
                verbs |= ItemVerbs.Trash;
            }

            if (caps.HasFlag(ProviderCapabilities.Revisions))
            {
                verbs |= ItemVerbs.Revisions;
            }

            if (caps.HasFlag(ProviderCapabilities.ShareLinks))
            {
                verbs |= ItemVerbs.ShareLinks;
            }

            if (caps.HasFlag(ProviderCapabilities.WebLinks))
            {
                verbs |= ItemVerbs.WebLink;
            }

            if (caps.HasFlag(ProviderCapabilities.Locking) && writable)
            {
                verbs |= ItemVerbs.Lock | ItemVerbs.Unlock;
            }

            if (caps.HasFlag(ProviderCapabilities.CheckOut) && writable)
            {
                verbs |= ItemVerbs.CheckOut | ItemVerbs.CheckIn;
            }

            if (caps.HasFlag(ProviderCapabilities.CustomCommands))
            {
                verbs |= ItemVerbs.Commands;
            }

            return verbs;
        }

        private DriveItemCapabilities Capabilities(Target target)
        {
            ProviderCapabilities caps = target.Provider.Info.Capabilities;
            bool writable = !target.Drive.Definition.Behavior.ReadOnly && !target.Provider.Info.IsReadOnly;
            return new DriveItemCapabilities
            {
                DriveId = target.Drive.Definition.Id,
                IsReadOnly = !writable,
                CanCopyInternal = writable && caps.HasFlag(ProviderCapabilities.ServerSideCopy),
                CanCopyUpload = writable,
                CanMove = writable,
                CanDelete = writable,
                CanDownload = true,
                HasCustomMenu = caps.HasFlag(ProviderCapabilities.CustomCommands),
                Verbs = Verbs(target),
                ShareLinks = target.Provider.GetFeature<IShareLinkOperations>()?.Support,
                DefaultAction = engine.SettingsImpl.Stored.QuickOperations.DefaultAction,
                ConflictPolicy = target.Drive.Definition.Advanced.QuickOperationConflict,
                Roots = [.. RootsOf(target.Drive.Status.Mount!)],
            };
        }

        private static ItemLockInfo ToLockInfo(LockState state) => state.Locks.Count == 0
            ? ItemLockInfo.Unlocked
            : new ItemLockInfo
            {
                IsLocked = true,
                IsOwnLock = state.Locks[0].IsOwnedByCaller,
                Owner = state.Locks[0].Owner,
                Scope = state.Locks[0].Scope,
                ExpiresUtc = state.Locks[0].ExpiresUtc,
            };

        private static TrashItem ToTrashItem(TrashEntry entry) => new()
        {
            Id = entry.Item.Id.Value,
            Name = entry.Item.Name,
            IsFolder = entry.Item.IsFolder,
            Size = entry.Item.Size,
            OriginalPath = entry.OriginalPath,
            TrashedUtc = entry.TrashedUtc,
            PurgeUtc = entry.PurgeUtc,
            DeletedBy = entry.DeletedBy,
        };

        private static EngineError ReadOnly(Target target) =>
            EngineError.FromStorage(StorageException.ReadOnly("the drive is read-only").ToError(), target.Drive.Definition.Id);

        private readonly record struct Target(DriveEntry Drive, InMemoryStorageProvider Provider, StoragePath StorePath);
    }
}
