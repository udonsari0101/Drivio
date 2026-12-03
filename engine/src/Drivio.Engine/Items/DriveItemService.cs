using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Security;
using Drivio.Core.Storage;

namespace Drivio.Engine.Runtime;

/// <summary>
/// The item operations of connected drives: quick copy, move, delete, download and upload carried out by the
/// storage, the trash, earlier versions, links, locks, check-out and the commands of the storage service.
/// Items are addressed by full Windows paths in any spelling of a drive's root.
/// </summary>
/// <remarks>
/// Paths are matched against the roots of the mounted drives and, for a drive that is not mounted, against its
/// stored letter or mount folder (answered <see cref="EngineErrorKind.NotConnected"/>). A mounted drive that lost
/// its connection is addressed: its menu offers to connect it again and to disconnect it, and operations that
/// need the storage fail as <see cref="StorageErrorKind.Offline"/>. Items are resolved through the volume's own
/// view of the drive (<see cref="IVirtualVolumeSession.ResolveItemAsync"/>), which knows the names Windows
/// sees, and through the storage name by name when the volume cannot tell; folders an operation changed are
/// marked stale in the volume (<see cref="IVirtualVolumeSession.MarkStale"/>) or, for a volume without that
/// seam, read again through the file system.
/// </remarks>
internal sealed partial class DriveItemService : IDriveItemService, IShellChannelItems, IDisposable
{
    private static readonly ConcurrentDictionary<Type, VolumeSeams> SeamsByType = new();

    private readonly EngineContext _engine;
    private readonly DriveManager _drives;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<(Guid Drive, string Item), HeldLock> _locks;
    private readonly bool _enforceLock;
    private readonly DriveItemService? _owner;
    private DriveItemService? _shellView;

    public DriveItemService(EngineContext engine, DriveManager drives)
        : this(engine, drives, enforceLock: true, owner: null)
    {
    }

    private DriveItemService(EngineContext engine, DriveManager drives, bool enforceLock, DriveItemService? owner)
    {
        _engine = engine;
        _drives = drives;
        _logger = engine.LoggerFactory.CreateLogger<DriveItemService>();
        _enforceLock = enforceLock;
        _owner = owner;
        _locks = owner?._locks ?? new ConcurrentDictionary<(Guid Drive, string Item), HeldLock>();
    }

    /// <inheritdoc />
    public IDriveItemService ShellChannelView
    {
        get
        {
            if (!_enforceLock)
            {
                return this;
            }

            DriveItemService? view = Volatile.Read(ref _shellView);
            if (view is null)
            {
                view = new DriveItemService(_engine, _drives, enforceLock: false, owner: this);
                view = Interlocked.CompareExchange(ref _shellView, view, null) ?? view;
            }

            return view;
        }
    }

    /// <summary>A path of a drive of this product, resolved.</summary>
    /// <param name="Drive">The drive.</param>
    /// <param name="Connection">Its connection (mounted volume, provider).</param>
    /// <param name="SeamPath">The path inside the drive.</param>
    /// <param name="Root">The spelling of the drive's root the path used.</param>
    /// <param name="IsOnline">False for a mounted drive that lost its connection (reconnecting, waiting for a sign-in).</param>
    private sealed record ItemTarget(DriveRuntime Drive, DriveConnection Connection, string SeamPath, string Root, bool IsOnline = true);

    /// <summary>Which of the newer seams of a volume session its implementation offers (instead of the defaults that do nothing).</summary>
    private sealed record VolumeSeams(bool ResolvesItems, bool MarksStale);

    /// <summary>A lock taken on the user's request and kept alive by the engine.</summary>
    private sealed class HeldLock : IDisposable
    {
        public HeldLock(FileLock fileLock, ItemId item) => (Lock, Item) = (fileLock, item);

        public FileLock Lock { get; set; }

        public ItemId Item { get; }

        public ITimer? Refresh { get; set; }

        public void Dispose() => Refresh?.Dispose();
    }

    // ------------------------------------------------------------------ state and menu

    public async ValueTask<ItemStateResult> GetStateAsync(ItemStateRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (CheckLock() is { } refused)
        {
            return new ItemStateResult { Error = refused };
        }

        if (request.Paths.Count == 0)
        {
            throw new ArgumentException("At least one path is needed.", nameof(request));
        }

        (ItemTarget? first, EngineError? error) = Locate(request.Paths[0]);
        if (first is null)
        {
            return new ItemStateResult { Error = error };
        }

        DriveItemCapabilities capabilities = BuildCapabilities(first.Drive, first.Connection);
        var items = new List<ItemState>(request.Paths.Count);
        foreach (string path in request.Paths)
        {
            (ItemTarget? target, EngineError? pathError) = Locate(path);
            if (target is null || target.Drive.Id != first.Drive.Id)
            {
                items.Add(new ItemState { Path = path, Error = pathError ?? EngineError.Create(EngineErrorKind.NotSupported, "All paths must lie on one drive.") });
                continue;
            }

            items.Add(await GetItemStateAsync(target, path, request.Parts, capabilities, cancellationToken).ConfigureAwait(false));
        }

        return new ItemStateResult { Drive = capabilities, Items = items };
    }

    public async ValueTask<ItemMenuResult> GetMenuAsync(ItemMenuRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (CheckLock() is { } refused)
        {
            return new ItemMenuResult { Error = refused };
        }

        // An upload drop selects local paths, so the destination folder is the drive anchor.
        ItemTarget? dropTarget = request.IsDragDrop && request.TargetFolder is { } dropFolder
            ? Locate(dropFolder, allowOffline: true).Target
            : null;
        string? anchor = dropTarget is not null ? request.TargetFolder
            : request.Paths.Count > 0 ? request.Paths[0] : request.TargetFolder;
        if (anchor is null)
        {
            return new ItemMenuResult();
        }

        (ItemTarget? target, EngineError? error) = Locate(anchor, allowOffline: true);
        if (target is null)
        {
            return new ItemMenuResult { Error = error };
        }

        if (!request.IsDragDrop)
        {
            foreach (string path in request.Paths)
            {
                if (Locate(path, allowOffline: true).Target?.Drive.Id != target.Drive.Id)
                {
                    return new ItemMenuResult();
                }
            }
        }

        DriveItemCapabilities capabilities = BuildCapabilities(target.Drive, target.Connection);
        var entries = new List<ItemMenuEntry>();
        int counter = 0;
        string NextId() => (++counter).ToString(CultureInfo.InvariantCulture);
        ItemMenuEntry Entry(ItemMenuVerb verb, CommandTargets targets, CommandExecution execution = CommandExecution.Inline, bool isDefault = false) => new()
        {
            Id = NextId(),
            Kind = ItemMenuEntryKind.Command,
            Verb = verb,
            TitleKey = EngineStringKeys.MenuVerbTitle(verb),
            Targets = targets,
            Execution = execution,
            IsDefault = isDefault,
        };

        if (!target.IsOnline)
        {
            // A mounted drive that lost its connection: nothing can be asked of the storage; it can be connected
            // again or disconnected (CR-137).
            entries.Add(Entry(ItemMenuVerb.ConnectDrive, CommandTargets.AnyItems | CommandTargets.RootFolder));
            entries.Add(Entry(ItemMenuVerb.DisconnectDrive, CommandTargets.AnyItems | CommandTargets.RootFolder));
            return new ItemMenuResult { Drive = capabilities, Entries = entries };
        }

        bool hasSelection = request.Paths.Count > 0;
        if (request.IsDragDrop && hasSelection)
        {
            ItemTarget?[] sources = [.. request.Paths.Select(path => Locate(path, allowOffline: true).Target)];
            bool sourcesOnDrive = sources.All(source => source?.Drive.Id == target.Drive.Id);
            bool sourcesLocal = sources.All(source => source is null);
            bool copyAllowed = (request.AllowedEffects & ItemDropEffects.Copy) != 0;
            bool quickDefault = capabilities.DefaultAction == QuickOperationDefaultAction.Storage;
            if (dropTarget is not null && sourcesLocal && capabilities.CanCopyUpload && copyAllowed)
            {
                entries.Add(Entry(ItemMenuVerb.QuickCopy, CommandTargets.AnyItems, CommandExecution.WithProgress, quickDefault));
            }
            else if (dropTarget is null && sourcesOnDrive && capabilities.CanDownload && copyAllowed)
            {
                entries.Add(Entry(ItemMenuVerb.QuickDownload, CommandTargets.AnyItems, CommandExecution.WithProgress, quickDefault));
            }
            else if (dropTarget is not null && sourcesOnDrive)
            {
                if (capabilities.CanCopyInternal && copyAllowed)
                {
                    entries.Add(Entry(ItemMenuVerb.QuickCopy, CommandTargets.AnyItems, CommandExecution.WithProgress, quickDefault));
                }

                if (capabilities.CanMove && (request.AllowedEffects & ItemDropEffects.Move) != 0)
                {
                    entries.Add(Entry(ItemMenuVerb.QuickMove, CommandTargets.AnyItems, CommandExecution.WithProgress));
                }
            }

            return new ItemMenuResult { Drive = capabilities, Entries = entries };
        }

        if (hasSelection && capabilities.CanDelete)
        {
            entries.Add(Entry(ItemMenuVerb.QuickDelete, CommandTargets.AnyItems, CommandExecution.WithProgress));
        }

        if (hasSelection && capabilities.CanDownload)
        {
            entries.Add(Entry(ItemMenuVerb.QuickDownload, CommandTargets.AnyItems, CommandExecution.WithProgress));
        }

        if (request.IsBackground || !hasSelection)
        {
            entries.Add(Entry(ItemMenuVerb.RefreshFolder, CommandTargets.SingleFolder | CommandTargets.RootFolder));
        }

        if ((capabilities.Verbs & ItemVerbs.Trash) != 0)
        {
            var trash = new List<ItemMenuEntry> { Entry(ItemMenuVerb.ViewTrash, CommandTargets.AnyItems | CommandTargets.RootFolder) };
            if (!capabilities.IsReadOnly
                && target.Connection.Provider.GetFeature<ITrashOperations>() is { } trashFeature
                && (trashFeature.SupportedActions & TrashActions.Empty) != 0)
            {
                trash.Add(Entry(ItemMenuVerb.EmptyTrash, CommandTargets.AnyItems | CommandTargets.RootFolder));
            }

            entries.AddRange(trash);
        }

        if (hasSelection && request.Paths.Count == 1)
        {
            if ((capabilities.Verbs & ItemVerbs.Revisions) != 0)
            {
                entries.Add(Entry(ItemMenuVerb.ShowRevisions, CommandTargets.SingleFile));
            }

            if ((capabilities.Verbs & ItemVerbs.WebLink) != 0)
            {
                entries.Add(Entry(ItemMenuVerb.CopyLink, CommandTargets.SingleItem));
                entries.Add(Entry(ItemMenuVerb.OpenLink, CommandTargets.SingleItem));
            }
            else if (target.Connection.Provider.GetFeature<IShareLinkOperations>() is { Support.ReadLinks: true })
            {
                // A provider may return an existing share URL without having a web-view URL.
                entries.Add(Entry(ItemMenuVerb.CopyLink, CommandTargets.SingleItem));
            }

            if ((capabilities.Verbs & ItemVerbs.ShareLinks) != 0
                && !capabilities.IsReadOnly
                && target.Connection.Provider.GetFeature<IShareLinkOperations>() is { Support.CreateLinks: true })
            {
                entries.Add(Entry(ItemMenuVerb.CreateShareLink, CommandTargets.SingleItem));
            }

            if ((capabilities.Verbs & ItemVerbs.Lock) != 0)
            {
                entries.Add(Entry(ItemMenuVerb.Lock, CommandTargets.SingleFile));
                entries.Add(Entry(ItemMenuVerb.Unlock, CommandTargets.SingleFile));
            }

            if ((capabilities.Verbs & ItemVerbs.CheckOut) != 0)
            {
                entries.Add(Entry(ItemMenuVerb.CheckOut, CommandTargets.SingleFile));
                entries.Add(Entry(ItemMenuVerb.CheckIn, CommandTargets.SingleFile));
                entries.Add(Entry(ItemMenuVerb.UndoCheckOut, CommandTargets.SingleFile));
            }
        }

        if (hasSelection && target.Connection.Provider.GetFeature<ICustomCommands>() is { } commands)
        {
            try
            {
                List<ItemId> ids = [];
                foreach (string path in request.Paths)
                {
                    ids.Add((await ResolveItemAsync(Locate(path).Target!, cancellationToken).ConfigureAwait(false)).Id);
                }

                foreach (ProviderCommand command in await commands.GetCommandsAsync(ids, cancellationToken).ConfigureAwait(false))
                {
                    ProviderCommand? offered = capabilities.IsReadOnly ? ReadOnlyCommand(command) : command;
                    if (offered is not null)
                    {
                        entries.Add(ToMenuEntry(offered, NextId));
                    }
                }
            }
            catch (StorageException exception)
            {
                _logger.LogDebug("The storage's commands could not be listed: {Kind}.", exception.Kind);
            }
        }

        entries.Add(Entry(ItemMenuVerb.DisconnectDrive, CommandTargets.AnyItems | CommandTargets.RootFolder));
        return new ItemMenuResult { Drive = capabilities, Entries = entries };
    }

    public async ValueTask<EngineResult> RefreshFolderAsync(string folderPath, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(folderPath);
        cancellationToken.ThrowIfCancellationRequested();
        if (CheckLock() is { } refused)
        {
            return EngineResult.Failure(refused);
        }

        (ItemTarget? target, EngineError? error) = Locate(folderPath);
        if (target is null)
        {
            return EngineResult.Failure(error!);
        }

        await RefreshFoldersAsync(target, [target.SeamPath], cancellationToken).ConfigureAwait(false);
        return EngineResult.Success;
    }

    // ------------------------------------------------------------------ trash

    public async ValueTask<EngineResult<TrashListing>> ListTrashAsync(TrashListRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await RunFeatureAsync<ITrashOperations, TrashListing>(request.Path, cancellationToken, async (target, trash) =>
        {
            ItemId? folder = null;
            if (!VfsPath.IsRoot(target.SeamPath))
            {
                folder = (await ResolveItemAsync(target, cancellationToken).ConfigureAwait(false)).Id;
            }

            await foreach (TrashPage page in trash.ListTrashAsync(
                new TrashListOptions { PageSize = request.PageSize, ContinuationToken = request.ContinuationToken, OriginalFolder = folder },
                cancellationToken).ConfigureAwait(false))
            {
                return new TrashListing(
                    [.. page.Entries.Select(entry => new TrashItem
                    {
                        Id = entry.Item.Id.Value,
                        Name = entry.Item.Name,
                        IsFolder = entry.Item.IsFolder,
                        Size = entry.Item.Size,
                        OriginalPath = entry.OriginalPath,
                        TrashedUtc = entry.TrashedUtc,
                        PurgeUtc = entry.PurgeUtc,
                        DeletedBy = entry.DeletedBy,
                    })],
                    page.ContinuationToken,
                    BuildCapabilities(target.Drive, target.Connection).IsReadOnly ? trash.SupportedActions & TrashActions.List : trash.SupportedActions);
            }

            return new TrashListing([], null, BuildCapabilities(target.Drive, target.Connection).IsReadOnly ? trash.SupportedActions & TrashActions.List : trash.SupportedActions);
        }).ConfigureAwait(false);
    }

    public async ValueTask<ItemOperationResult> RunTrashActionAsync(TrashActionRequest request, IProgress<ItemOperationProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (CheckLock() is { } refused)
        {
            return new ItemOperationResult { Error = refused, State = ItemOperationState.Failed };
        }

        (ItemTarget? target, EngineError? error) = Locate(request.Path);
        if (target is null)
        {
            return new ItemOperationResult { Error = error, State = ItemOperationState.Failed };
        }

        if (BuildCapabilities(target.Drive, target.Connection).IsReadOnly)
        {
            return new ItemOperationResult { Error = ReadOnlyError(target), State = ItemOperationState.Failed };
        }

        if (target.Connection.Provider.GetFeature<ITrashOperations>() is not { } trash)
        {
            return NotOffered();
        }

        if (request.Action == TrashActionKind.Empty)
        {
            try
            {
                progress?.Report(new ItemOperationProgress { State = ItemOperationState.Running, ItemsTotal = 1 });
                await trash.EmptyTrashAsync(cancellationToken).ConfigureAwait(false);
                progress?.Report(new ItemOperationProgress { State = ItemOperationState.Completed, ItemsTotal = 1, ItemsDone = 1 });
                return new ItemOperationResult { Total = 1, Succeeded = 1 };
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                return Failed(exception, target.Drive.Id, cancellationToken);
            }
        }

        ItemId? restoreParent = null;
        if (request.Action == TrashActionKind.Restore && request.RestoreTo is { } restoreTo)
        {
            (ItemTarget? destination, EngineError? destinationError) = Locate(restoreTo);
            if (destination is null || destination.Drive.Id != target.Drive.Id)
            {
                return new ItemOperationResult { Error = destinationError ?? EngineError.Create(EngineErrorKind.NotSupported, "The destination is on another drive."), State = ItemOperationState.Failed };
            }

            restoreParent = (await ResolveItemAsync(destination, cancellationToken).ConfigureAwait(false)).Id;
        }

        var tracker = new OperationTracker(request.ItemIds.Count, progress, _engine.Time);
        foreach (string id in request.ItemIds)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return tracker.Finish(ItemOperationState.Cancelled);
            }

            try
            {
                if (request.Action == TrashActionKind.Restore)
                {
                    await trash.RestoreAsync(new ItemId(id), new RestoreOptions { Parent = restoreParent, Conflict = request.Conflict }, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await trash.DeleteFromTrashAsync(new ItemId(id), cancellationToken).ConfigureAwait(false);
                }

                tracker.Succeeded(id);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return tracker.Finish(ItemOperationState.Cancelled);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                tracker.Failed(id, ToError(exception, target.Drive.Id));
            }
        }

        if (request.Action == TrashActionKind.Restore)
        {
            await RefreshFoldersAsync(target, [VfsPath.IsRoot(target.SeamPath) ? target.SeamPath : target.SeamPath], CancellationToken.None).ConfigureAwait(false);
        }

        return tracker.Finish(ItemOperationState.Completed);
    }

    // ------------------------------------------------------------------ revisions

    public async ValueTask<EngineResult<RevisionListing>> ListRevisionsAsync(string path, string? continuationToken, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        return await RunFeatureAsync<IRevisionOperations, RevisionListing>(path, cancellationToken, async (target, revisions) =>
        {
            StorageItem item = await ResolveItemAsync(target, cancellationToken).ConfigureAwait(false);
            await foreach (RevisionPage page in revisions.ListRevisionsAsync(item.Id, continuationToken, cancellationToken).ConfigureAwait(false))
            {
                bool readOnly = BuildCapabilities(target.Drive, target.Connection).IsReadOnly;
                return new RevisionListing
                {
                    Support = readOnly ? revisions.Support with { Actions = revisions.Support.Actions & RevisionActions.Download, CustomActions = [] } : revisions.Support,
                    FileName = item.Name,
                    Revisions = readOnly ? [.. page.Revisions.Select(revision => revision with { Actions = revision.Actions & RevisionActions.Download })] : page.Revisions,
                    ContinuationToken = page.ContinuationToken,
                };
            }

            return new RevisionListing
            {
                Support = BuildCapabilities(target.Drive, target.Connection).IsReadOnly
                    ? revisions.Support with { Actions = revisions.Support.Actions & RevisionActions.Download, CustomActions = [] }
                    : revisions.Support,
                FileName = item.Name,
            };
        }).ConfigureAwait(false);
    }

    public ValueTask<EngineResult<ObjectRetentionInfo>> GetObjectRetentionAsync(string path, string? versionId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        return RunFeatureAsync<IObjectRetentionOperations, ObjectRetentionInfo>(path, cancellationToken, async (target, retention) =>
        {
            StorageItem item = await ResolveItemAsync(target, cancellationToken).ConfigureAwait(false);
            if (item.IsFolder)
                throw new StorageException(StorageErrorKind.NotSupported, "Object retention applies to files.");
            return await retention.GetRetentionAsync(item.Id, versionId, cancellationToken).ConfigureAwait(false);
        });
    }

    public async ValueTask<ItemOperationResult> RunRevisionActionAsync(RevisionActionRequest request, IProgress<ItemOperationProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (CheckLock() is { } refused)
        {
            return new ItemOperationResult { Error = refused, State = ItemOperationState.Failed };
        }

        (ItemTarget? target, EngineError? error) = Locate(request.Path);
        if (target is null)
        {
            return new ItemOperationResult { Error = error, State = ItemOperationState.Failed };
        }

        if (request.Action != RevisionActionKind.Download && BuildCapabilities(target.Drive, target.Connection).IsReadOnly)
        {
            return new ItemOperationResult { Error = ReadOnlyError(target), State = ItemOperationState.Failed };
        }

        if (target.Connection.Provider.GetFeature<IRevisionOperations>() is not { } revisions)
        {
            return NotOffered();
        }

        if (request.Action != RevisionActionKind.DeleteAll && string.IsNullOrEmpty(request.RevisionId))
        {
            throw new ArgumentException("A version id is needed.", nameof(request));
        }

        try
        {
            StorageItem item = await ResolveItemAsync(target, cancellationToken).ConfigureAwait(false);
            progress?.Report(new ItemOperationProgress { State = ItemOperationState.Started, ItemsTotal = 1, CurrentSource = request.Path });
            string? message = null;
            string? saved = null;
            switch (request.Action)
            {
                case RevisionActionKind.Restore:
                    await revisions.RestoreRevisionAsync(item.Id, request.RevisionId!, cancellationToken).ConfigureAwait(false);
                    await RefreshFoldersAsync(target, [VfsPath.GetParent(target.SeamPath) ?? "\\"], CancellationToken.None).ConfigureAwait(false);
                    break;
                case RevisionActionKind.Delete:
                    await revisions.DeleteRevisionAsync(item.Id, request.RevisionId!, cancellationToken).ConfigureAwait(false);
                    break;
                case RevisionActionKind.DeleteAll:
                    await revisions.DeleteAllRevisionsAsync(item.Id, cancellationToken).ConfigureAwait(false);
                    break;
                case RevisionActionKind.Download:
                    string destination = RequireLocalPath(request.DestinationPath);
                    Stream content = await revisions.OpenRevisionReadAsync(item.Id, request.RevisionId!, 0, null, cancellationToken).ConfigureAwait(false);
                    await using (content.ConfigureAwait(false))
                    {
                        await WriteLocalFileAsync(content, target.Connection.Session, destination, null, progress, request.Path, cancellationToken).ConfigureAwait(false);
                    }

                    saved = destination;
                    break;
                case RevisionActionKind.Custom:
                    RevisionActionResult custom = await revisions.InvokeCustomActionAsync(
                        item.Id, request.RevisionId!, request.CustomActionKey ?? throw new ArgumentException("An action key is needed.", nameof(request)), cancellationToken).ConfigureAwait(false);
                    message = custom.Message;
                    break;
            }

            progress?.Report(new ItemOperationProgress { State = ItemOperationState.Completed, ItemsTotal = 1, ItemsDone = 1 });
            return new ItemOperationResult { Total = 1, Succeeded = 1, Message = message, SavedPath = saved };
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not ArgumentException)
        {
            return Failed(exception, target.Drive.Id, cancellationToken);
        }
    }

    // ------------------------------------------------------------------ links

    public async ValueTask<EngineResult<ItemLinks>> GetLinksAsync(string path, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        cancellationToken.ThrowIfCancellationRequested();
        if (CheckLock() is { } refused)
        {
            return EngineResult<ItemLinks>.Failure(refused);
        }

        (ItemTarget? target, EngineError? error) = Locate(path);
        if (target is null)
        {
            return EngineResult<ItemLinks>.Failure(error!);
        }

        try
        {
            StorageItem item = await ResolveItemAsync(target, cancellationToken).ConfigureAwait(false);
            if (target.Connection.Provider.GetFeature<IShareLinkOperations>() is { } links)
            {
                ItemLinks result = await links.GetLinksAsync(item.Id, cancellationToken).ConfigureAwait(false);
                if (BuildCapabilities(target.Drive, target.Connection).IsReadOnly is false)
                    result = ShareLinkRevocation.MarkListedLinks(result, links.Support, target.Connection.ShareLinkScope, item.Id);

                return EngineResult<ItemLinks>.Success(result with { WebUrl = result.WebUrl ?? item.WebUrl });
            }

            return item.WebUrl is not null
                ? EngineResult<ItemLinks>.Success(new ItemLinks { WebUrl = item.WebUrl })
                : EngineResult<ItemLinks>.Failure(EngineError.Create(EngineErrorKind.NotSupported, "The drive offers no links.", target.Drive.Id));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return EngineResult<ItemLinks>.Failure(ToError(exception, target.Drive.Id, cancellationToken));
        }
    }

    public ValueTask<EngineResult<ShareLink>> CreateShareLinkAsync(string path, ShareLinkRequest? request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        return RunFeatureAsync<IShareLinkOperations, ShareLink>(path, cancellationToken, async (target, links) =>
        {
            StorageItem item = await ResolveItemAsync(target, cancellationToken).ConfigureAwait(false);
            return await links.CreateShareLinkAsync(item.Id, request, cancellationToken).ConfigureAwait(false);
        }, requireWritable: true);
    }

    public async ValueTask<EngineResult> RevokeShareLinkAsync(string path, string? linkId, CancellationToken cancellationToken, string? revocationMarker = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        EngineResult<bool> result = await RunFeatureAsync<IShareLinkOperations, bool>(path, cancellationToken, async (target, links) =>
        {
            StorageItem item = await ResolveItemAsync(target, cancellationToken).ConfigureAwait(false);
            if (revocationMarker is not null)
                await ShareLinkRevocation.VerifyAsync(links, target.Connection.ShareLinkScope, item.Id, linkId, revocationMarker, cancellationToken).ConfigureAwait(false);
            await links.RevokeShareLinkAsync(item.Id, linkId, cancellationToken).ConfigureAwait(false);
            return true;
        }, requireWritable: true).ConfigureAwait(false);
        return result.Succeeded ? EngineResult.Success : EngineResult.Failure(result.Error!);
    }

    // ------------------------------------------------------------------ locks and check-out

    public ValueTask<EngineResult<ItemLockInfo>> LockAsync(string path, LockRequest? request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        return RunFeatureAsync<IFileLockOperations, ItemLockInfo>(path, cancellationToken, async (target, locks) =>
        {
            StorageItem item = await ResolveItemAsync(target, cancellationToken).ConfigureAwait(false);
            FileLock taken = await locks.LockAsync(item.Id, request, cancellationToken).ConfigureAwait(false);
            KeepAlive(target, locks, item.Id, taken, request);
            return ToLockInfo(taken, own: true);
        }, requireWritable: true);
    }

    public ValueTask<EngineResult<ItemLockInfo>> UnlockAsync(string path, bool breakForeignLock, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        return RunFeatureAsync<IFileLockOperations, ItemLockInfo>(path, cancellationToken, async (target, locks) =>
        {
            StorageItem item = await ResolveItemAsync(target, cancellationToken).ConfigureAwait(false);
            if (_locks.TryRemove((target.Drive.Id, item.Id.Value), out HeldLock? held))
            {
                held.Dispose();
                await locks.UnlockAsync(item.Id, held.Lock.Token, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                LockState state = await locks.GetLockStateAsync(item.Id, cancellationToken).ConfigureAwait(false);
                foreach (FileLock existing in state.Locks)
                {
                    if (existing.IsOwnedByCaller || (breakForeignLock && locks.Support.BreakLocks))
                    {
                        await locks.UnlockAsync(item.Id, existing.Token, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        throw StorageException.Locked(item.Id, existing.Owner);
                    }
                }
            }

            LockState after = await locks.GetLockStateAsync(item.Id, cancellationToken).ConfigureAwait(false);
            return after.IsLocked ? ToLockInfo(after.Locks[0], after.Locks[0].IsOwnedByCaller) : ItemLockInfo.Unlocked;
        }, requireWritable: true);
    }

    public ValueTask<EngineResult<CheckOutState>> RunCheckOutActionAsync(CheckOutActionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return RunFeatureAsync<ICheckOutOperations, CheckOutState>(request.Path, cancellationToken, async (target, checkOut) =>
        {
            StorageItem item = await ResolveItemAsync(target, cancellationToken).ConfigureAwait(false);
            switch (request.Action)
            {
                case CheckOutActionKind.CheckOut:
                    await checkOut.CheckOutAsync(item.Id, cancellationToken).ConfigureAwait(false);
                    break;
                case CheckOutActionKind.CheckIn:
                    await checkOut.CheckInAsync(item.Id, request.CheckIn, cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    await checkOut.UndoCheckOutAsync(item.Id, cancellationToken).ConfigureAwait(false);
                    break;
            }

            await RefreshFoldersAsync(target, [VfsPath.GetParent(target.SeamPath) ?? "\\"], CancellationToken.None).ConfigureAwait(false);
            return await checkOut.GetCheckOutStateAsync(item.Id, cancellationToken).ConfigureAwait(false);
        }, requireWritable: true);
    }

    // ------------------------------------------------------------------ commands

    public async ValueTask<ItemCommandResult> InvokeCommandAsync(ItemCommandRequest request, IProgress<ItemOperationProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (CheckLock() is { } refused)
        {
            return new ItemCommandResult { Error = refused };
        }

        if (request.Paths.Count == 0)
        {
            throw new ArgumentException("At least one path is needed.", nameof(request));
        }

        (ItemTarget? target, EngineError? error) = Locate(request.Paths[0]);
        if (target is null)
        {
            return new ItemCommandResult { Error = error };
        }

        if (target.Connection.Provider.GetFeature<ICustomCommands>() is not { } commands)
        {
            return new ItemCommandResult { Error = EngineError.Create(EngineErrorKind.NotSupported, "The drive offers no commands.", target.Drive.Id) };
        }

        try
        {
            var ids = new List<ItemId>(request.Paths.Count);
            foreach (string path in request.Paths)
            {
                (ItemTarget? item, EngineError? itemError) = Locate(path);
                if (item is null || item.Drive.Id != target.Drive.Id)
                {
                    return new ItemCommandResult { Error = itemError ?? EngineError.Create(EngineErrorKind.NotSupported, "All paths must lie on one drive.") };
                }

                ids.Add((await ResolveItemAsync(item, cancellationToken).ConfigureAwait(false)).Id);
            }

            if (BuildCapabilities(target.Drive, target.Connection).IsReadOnly)
            {
                ProviderCommand? command = FindCommand(
                    await commands.GetCommandsAsync(ids, cancellationToken).ConfigureAwait(false), request.CommandKey);
                if (command is null)
                {
                    return new ItemCommandResult { Error = EngineError.Create(EngineErrorKind.NotSupported, "The drive does not offer this command.", target.Drive.Id) };
                }

                if (command.Kind != ProviderCommandKind.Download)
                {
                    return new ItemCommandResult { Error = ReadOnlyError(target) };
                }
            }

            IProgress<BulkProgress>? bulkProgress = progress is null ? null : new InlineProgress<BulkProgress>(value => progress.Report(new ItemOperationProgress
            {
                State = value.State switch
                {
                    BulkOperationState.Preparing => ItemOperationState.Preparing,
                    BulkOperationState.Completed => ItemOperationState.Completed,
                    _ => ItemOperationState.Running,
                },
                ItemsTotal = value.ItemsTotal,
                ItemsDone = value.ItemsDone,
                BytesTotal = value.BytesTotal,
                BytesDone = value.BytesDone,
            }));

            ProviderCommandResult result = await commands.InvokeAsync(
                new ProviderCommandInvocation { CommandKey = request.CommandKey, Parameter = request.Parameter, Items = ids, Answer = request.Answer },
                bulkProgress,
                cancellationToken).ConfigureAwait(false);

            string? saved = null;
            if (result.Download is { } download)
            {
                await using (download.ConfigureAwait(false))
                {
                    string destination = RequireLocalPath(request.DestinationPath);
                    await WriteLocalFileAsync(download.Content, target.Connection.Session, destination, download.Length, progress, request.Paths[0], cancellationToken).ConfigureAwait(false);
                    saved = destination;
                }
            }

            var changed = new List<string>();
            if (result.ChangedFolders.Count > 0)
            {
                await RefreshFoldersAsync(target, [VfsPath.GetParent(target.SeamPath) ?? "\\"], CancellationToken.None).ConfigureAwait(false);
                changed.Add(target.Root.TrimEnd('\\') + (VfsPath.GetParent(target.SeamPath) ?? "\\"));
            }

            return new ItemCommandResult
            {
                MessageKey = result.MessageKey,
                Message = result.Message,
                Link = result.Link,
                SavedPath = saved,
                ChangedFolders = changed,
            };
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not ArgumentException)
        {
            return new ItemCommandResult { Error = ToError(exception, target.Drive.Id, cancellationToken) };
        }
    }

    public void Dispose()
    {
        foreach (HeldLock held in _locks.Values)
        {
            held.Dispose();
        }

        _locks.Clear();
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>The lock check of this view: <see langword="null"/> when the call may run.</summary>
    private EngineError? CheckLock() => _enforceLock ? _engine.Lock.Check(GuardedOperation.ItemOperations) : null;

    /// <summary>Finds the drive and the seam path of a full Windows path.</summary>
    /// <param name="windowsPath">The path.</param>
    /// <param name="allowOffline">
    /// True to address a mounted drive that lost its connection (the menu); otherwise such a drive is answered
    /// as a storage failure of kind <see cref="StorageErrorKind.Offline"/>.
    /// </param>
    private (ItemTarget? Target, EngineError? Error) Locate(string windowsPath, bool allowOffline = false)
    {
        string path = OperatingSystem.IsWindows() ? windowsPath.Replace('/', '\\') : windowsPath;
        IReadOnlyList<DriveRuntime> drives = _drives.GetOrderedRuntimes();
        foreach (DriveRuntime drive in drives)
        {
            DriveConnection? connection = drive.Connection;
            DriveMountInfo? mount = drive.Status.Mount;
            if (mount is null)
            {
                continue;
            }

            foreach (string root in GetRoots(mount))
            {
                if (!TrySplit(path, root, out string seamPath))
                {
                    continue;
                }

                if (connection is not { IsLive: true })
                {
                    return (null, EngineError.Create(EngineErrorKind.NotConnected, "The drive is not mounted.", drive.Id));
                }

                DriveState state = drive.Status.State;
                bool online = state is DriveState.Connected or DriveState.SavingPendingUploads;
                if (!online && !allowOffline)
                {
                    return (null, EngineError.FromStorage(
                        new StorageError { Kind = StorageErrorKind.Offline, Message = "The drive has lost its connection to the storage.", IsTransient = true },
                        drive.Id));
                }

                return (new ItemTarget(drive, connection, seamPath, root, online), null);
            }
        }

        // A drive that is not mounted is recognised by its stored letter or mount folder only.
        foreach (DriveRuntime drive in drives)
        {
            if (drive.Status.Mount is null && StoredRoot(drive.Definition.Mount) is { } stored && TrySplit(path, stored, out _))
            {
                return (null, EngineError.Create(EngineErrorKind.NotConnected, "The drive is not connected.", drive.Id));
            }
        }

        return (null, EngineError.Create(EngineErrorKind.DriveNotFound, "The path is on no drive of this product."));
    }

    /// <summary>Splits a full path into the part inside a root; false when the path does not lie below the root.</summary>
    private static bool TrySplit(string path, string root, out string seamPath)
    {
        if (!OperatingSystem.IsWindows() && root.StartsWith('/'))
        {
            return PosixMountPath.TryGetVolumePath(path, root, out seamPath);
        }

        string bare = root.TrimEnd('\\');
        if (bare.Length == 0 || !(path.Equals(bare, StringComparison.OrdinalIgnoreCase) || path.StartsWith(bare + "\\", StringComparison.OrdinalIgnoreCase)))
        {
            seamPath = string.Empty;
            return false;
        }

        string rest = path.Length > bare.Length ? path[bare.Length..].TrimEnd('\\') : string.Empty;
        seamPath = rest.Length == 0 ? "\\" : rest;
        return true;
    }

    /// <summary>The root a drive that is not mounted will have: its stored letter or mount folder; <see langword="null"/> when it has neither (a letter chosen at connect time).</summary>
    private static string? StoredRoot(DriveMountOptions mount) =>
        mount.IsLetterMount
            ? mount.Letter is { } letter ? char.ToUpperInvariant(letter) + ":\\" : null
            : string.IsNullOrWhiteSpace(mount.FolderPath) ? null : WithSeparator(mount.FolderPath);

    private static IReadOnlyList<string> GetRoots(DriveMountInfo mount)
    {
        var roots = new List<string> { WithSeparator(mount.RootPath) };
        if (mount.UncPath is { } unc)
        {
            roots.Add(WithSeparator(unc));
        }

        if (mount.FolderPath is { } folder)
        {
            roots.Add(WithSeparator(folder));
        }

        return roots;
    }

    private static string WithSeparator(string text)
    {
        char separator = !OperatingSystem.IsWindows() && text.StartsWith('/') ? '/' : '\\';
        return text.EndsWith(separator) ? text : text + separator;
    }

    private DriveItemCapabilities BuildCapabilities(DriveRuntime drive, DriveConnection connection)
    {
        IStorageProvider provider = connection.Provider;
        ProviderCapabilities capabilities = provider.Info.Capabilities;
        bool writable = drive.Status.Access == DriveAccessMode.ReadWrite && (capabilities & ProviderCapabilities.Write) != 0;
        ItemVerbs verbs = ItemVerbs.Download;
        if (writable)
        {
            verbs |= ItemVerbs.QuickMove | ItemVerbs.QuickDelete | ItemVerbs.Upload;
            if ((capabilities & ProviderCapabilities.ServerSideCopy) != 0)
            {
                verbs |= ItemVerbs.QuickCopy;
            }
        }

        // Some stores delete into a trash that their API cannot list or manage.
        // The Trash verb is for the usable menu, not for the delete destination.
        if (provider.GetFeature<ITrashOperations>() is { } trash
            && (trash.SupportedActions & TrashActions.List) != 0)
        {
            verbs |= ItemVerbs.Trash;
        }

        if (provider.GetFeature<IRevisionOperations>() is not null)
        {
            verbs |= ItemVerbs.Revisions;
        }

        ShareLinkSupport? shareLinks = provider.GetFeature<IShareLinkOperations>()?.Support;
        if (shareLinks is not null)
        {
            if (shareLinks.CreateLinks || shareLinks.ReadLinks)
            {
                verbs |= ItemVerbs.ShareLinks;
            }

            if (shareLinks.WebLinks)
            {
                verbs |= ItemVerbs.WebLink;
            }
        }

        if ((capabilities & ProviderCapabilities.WebLinks) != 0)
        {
            verbs |= ItemVerbs.WebLink;
        }

        if (provider.GetFeature<IFileLockOperations>() is not null && writable)
        {
            verbs |= ItemVerbs.Lock | ItemVerbs.Unlock;
        }

        if (provider.GetFeature<ICheckOutOperations>() is not null && writable)
        {
            verbs |= ItemVerbs.CheckOut | ItemVerbs.CheckIn;
        }

        if (provider.GetFeature<ICustomCommands>() is not null)
        {
            verbs |= ItemVerbs.Commands;
        }

        const ItemVerbs custom = ItemVerbs.Trash | ItemVerbs.Revisions | ItemVerbs.ShareLinks | ItemVerbs.WebLink
            | ItemVerbs.Lock | ItemVerbs.Unlock | ItemVerbs.CheckOut | ItemVerbs.CheckIn | ItemVerbs.Commands;
        return new DriveItemCapabilities
        {
            DriveId = drive.Id,
            IsReadOnly = !writable,
            CanCopyInternal = (verbs & ItemVerbs.QuickCopy) != 0,
            CanDeferExplorerConflicts = writable && provider.Info.Family == Drivio.Core.Providers.ProviderFamilies.WebDav
                && drive.Definition.Advanced.QuickOperations && _engine.CurrentSettings.QuickOperations.Enabled,
            CanCopyUpload = (verbs & ItemVerbs.Upload) != 0,
            CanMove = (verbs & ItemVerbs.QuickMove) != 0,
            CanDelete = (verbs & ItemVerbs.QuickDelete) != 0,
            CanDownload = true,
            HasCustomMenu = (verbs & custom) != 0,
            Verbs = verbs,
            ShareLinks = shareLinks,
            DefaultAction = _engine.CurrentSettings.QuickOperations.DefaultAction,
            ConflictPolicy = drive.Definition.Advanced.QuickOperationConflict,
            Roots = drive.Status.Mount is { } mount ? GetRoots(mount) : [],
        };
    }

    private async Task<ItemState> GetItemStateAsync(ItemTarget target, string path, ItemStateParts parts, DriveItemCapabilities capabilities, CancellationToken cancellationToken)
    {
        VfsResult<DirectoryEntry> lookup = await target.Connection.Session.Volume.LookupAsync(target.SeamPath, OperationContext.Engine, cancellationToken).ConfigureAwait(false);
        if (!lookup.IsSuccess)
        {
            return new ItemState
            {
                Path = path,
                Exists = false,
                IsRoot = VfsPath.IsRoot(target.SeamPath),
                Error = lookup.Status.IsNotFound() ? null : ToError(lookup.Status, target.Drive.Id),
            };
        }

        NodeInfo info = lookup.Value.Info;
        bool isFolder = info.IsDirectory;
        PendingUploadState? pending = null;
        if ((info.Flags & NodeFlags.PendingUpload) != 0)
        {
            pending = target.Connection.Session.Monitor.GetPendingUploads()
                .FirstOrDefault(upload => string.Equals(upload.Path, target.SeamPath, StringComparison.OrdinalIgnoreCase))?.State
                ?? PendingUploadState.Queued;
        }

        var state = new ItemState
        {
            Path = path,
            Exists = true,
            IsFolder = isFolder,
            IsRoot = VfsPath.IsRoot(target.SeamPath),
            Size = isFolder ? null : info.Size,
            ModifiedUtc = info.LastWriteTime == default ? null : info.LastWriteTime,
            IsLocalOnly = (info.Flags & NodeFlags.LocalOnly) != 0,
            PendingUpload = pending,
            Verbs = (parts & ItemStateParts.Verbs) != 0 ? ItemVerbsFor(capabilities.Verbs, isFolder) : ItemVerbs.None,
        };

        if ((parts & (ItemStateParts.Lock | ItemStateParts.CheckOut | ItemStateParts.WebLink)) == 0 || state.IsLocalOnly)
        {
            return state;
        }

        try
        {
            StorageItem item = await ResolveItemAsync(target, cancellationToken).ConfigureAwait(false);
            state = state with { IsNativeDocument = item.Kind == ItemKind.NativeDocument };
            IStorageProvider provider = target.Connection.Provider;
            if ((parts & ItemStateParts.Lock) != 0 && provider.GetFeature<IFileLockOperations>() is { } locks)
            {
                LockState lockState = await locks.GetLockStateAsync(item.Id, cancellationToken).ConfigureAwait(false);
                state = state with { Lock = lockState.IsLocked ? ToLockInfo(lockState.Locks[0], lockState.Locks[0].IsOwnedByCaller) : ItemLockInfo.Unlocked };
            }

            if ((parts & ItemStateParts.CheckOut) != 0 && provider.GetFeature<ICheckOutOperations>() is { } checkOut)
            {
                state = state with { CheckOut = await checkOut.GetCheckOutStateAsync(item.Id, cancellationToken).ConfigureAwait(false) };
            }

            if ((parts & ItemStateParts.WebLink) != 0)
            {
                Uri? web = item.WebUrl;
                if (web is null && provider.GetFeature<IShareLinkOperations>() is { Support.WebLinks: true } links)
                {
                    web = (await links.GetLinksAsync(item.Id, cancellationToken).ConfigureAwait(false)).WebUrl;
                }

                state = state with { WebUrl = web };
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            state = state with { Error = ToError(exception, target.Drive.Id) };
        }

        return state;
    }

    private static ItemVerbs ItemVerbsFor(ItemVerbs driveVerbs, bool isFolder) =>
        isFolder ? driveVerbs & ~(ItemVerbs.Revisions | ItemVerbs.Lock | ItemVerbs.Unlock | ItemVerbs.CheckOut | ItemVerbs.CheckIn) : driveVerbs;

    /// <summary>
    /// Finds the storage item behind a seam path: through the volume's own view of the drive, which knows the
    /// de-duplicated and case-collision names Windows sees, then - when the volume cannot tell, or its item has
    /// gone from the storage - through the storage name by name, decoding names that Windows shows encoded.
    /// </summary>
    private static async Task<StorageItem> ResolveItemAsync(ItemTarget target, CancellationToken cancellationToken)
    {
        IStorageProvider provider = target.Connection.Provider;
        VolumeItemReference? reference = await target.Connection.Session.ResolveItemAsync(target.SeamPath, cancellationToken).ConfigureAwait(false);
        if (reference is not null && await provider.TryGetItemAsync(reference.Id, cancellationToken).ConfigureAwait(false) is { } known)
        {
            return known;
        }

        return await WalkToItemAsync(provider, target.SeamPath, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Finds the storage item behind a seam path through the storage, one name at a time.</summary>
    private static async Task<StorageItem> WalkToItemAsync(IStorageProvider provider, string seamPath, CancellationToken cancellationToken)
    {
        StorageItem current = await provider.GetRootAsync(cancellationToken).ConfigureAwait(false);
        foreach (string segment in VfsPath.Split(seamPath))
        {
            if (!current.IsFolder)
            {
                throw new StorageException(StorageErrorKind.NotFound, "A folder on the way to the item is a file.");
            }

            StorageItem? next = WindowsNames.IsValid(segment)
                ? await provider.TryGetChildAsync(current.Id, segment, cancellationToken).ConfigureAwait(false)
                : null;
            if (next is null)
            {
                await foreach (StorageItem child in provider.ListAllAsync(current.Id, null, cancellationToken).ConfigureAwait(false))
                {
                    if (string.Equals(WindowsNames.Encode(child.Name), segment, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(child.Name, segment, StringComparison.OrdinalIgnoreCase))
                    {
                        next = child;
                        break;
                    }
                }
            }

            current = next ?? throw new StorageException(StorageErrorKind.NotFound, "The item does not exist.");
        }

        return current;
    }

    /// <summary>Which of the newer seams the session's implementation offers; cached per type.</summary>
    private static VolumeSeams SeamsOf(IVirtualVolumeSession session) =>
        SeamsByType.GetOrAdd(session.GetType(), static type =>
        {
            InterfaceMapping map = type.GetInterfaceMap(typeof(IVirtualVolumeSession));
            bool Implements(string name)
            {
                for (int index = 0; index < map.InterfaceMethods.Length; index++)
                {
                    if (map.InterfaceMethods[index].Name == name)
                    {
                        // A default interface member maps to itself; an implementation maps to the class's method.
                        return map.TargetMethods[index].DeclaringType != typeof(IVirtualVolumeSession);
                    }
                }

                return false;
            }

            return new VolumeSeams(Implements(nameof(IVirtualVolumeSession.ResolveItemAsync)), Implements(nameof(IVirtualVolumeSession.MarkStale)));
        });

    private async Task RefreshFoldersAsync(ItemTarget target, IEnumerable<string> folders, CancellationToken cancellationToken, bool recursive = false)
    {
        IVirtualVolumeSession session = target.Connection.Session;
        bool marksStale = SeamsOf(session).MarksStale;
        foreach (string folder in folders.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (marksStale)
            {
                try
                {
                    // The volume reads the listing again at the next look and tells Windows itself.
                    session.MarkStale(folder, recursive);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    _logger.LogDebug(exception, "A folder of drive {DriveId} could not be marked stale.", target.Drive.Id);
                }

                _engine.Notices.Raise(EngineNoticeKind.RefreshFolder, target.Drive.Id, path: folder);
                continue;
            }

            try
            {
                // Opening the folder makes the volume check it against the storage; the listing is then read anew.
                VfsResult<OpenResult> opened = await target.Connection.Session.Volume.OpenAsync(folder, new OpenRequest
                {
                    Disposition = CreateDisposition.Open,
                    GrantedAccess = FileAccessRights.ReadData | FileAccessRights.ReadAttributes,
                    Options = CreateOptions.DirectoryFile,
                    Caller = new OperationContext { Origin = OperationOrigin.ShellIntegration },
                }, cancellationToken).ConfigureAwait(false);
                if (opened.IsSuccess)
                {
                    IVirtualFile handle = opened.Value.File;
                    await using (handle.ConfigureAwait(false))
                    {
                        _ = await handle.ReadDirectoryAsync(DirectoryQuery.All, cancellationToken).ConfigureAwait(false);
                        _ = await handle.CleanupAsync(CleanupIntent.None, cancellationToken).ConfigureAwait(false);
                    }
                }

                await target.Connection.Mounted.RefreshShellAsync(folder, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
            {
                _logger.LogDebug(exception, "A folder of drive {DriveId} could not be refreshed.", target.Drive.Id);
            }

            _engine.Notices.Raise(EngineNoticeKind.RefreshFolder, target.Drive.Id, path: folder);
        }
    }

    private async ValueTask<EngineResult<T>> RunFeatureAsync<TFeature, T>(
        string path, CancellationToken cancellationToken, Func<ItemTarget, TFeature, Task<T>> action, bool requireWritable = false)
        where TFeature : class, IStorageFeature
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (CheckLock() is { } refused)
        {
            return EngineResult<T>.Failure(refused);
        }

        (ItemTarget? target, EngineError? error) = Locate(path);
        if (target is null)
        {
            return EngineResult<T>.Failure(error!);
        }

        if (requireWritable && BuildCapabilities(target.Drive, target.Connection).IsReadOnly)
        {
            return EngineResult<T>.Failure(ReadOnlyError(target));
        }

        if (target.Connection.Provider.GetFeature<TFeature>() is not { } feature)
        {
            return EngineResult<T>.Failure(EngineError.Create(EngineErrorKind.NotSupported, "The drive does not offer this operation.", target.Drive.Id));
        }

        try
        {
            return EngineResult<T>.Success(await action(target, feature).ConfigureAwait(false));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return EngineResult<T>.Failure(ToError(exception, target.Drive.Id, cancellationToken));
        }
    }

    private void KeepAlive(ItemTarget target, IFileLockOperations locks, ItemId item, FileLock taken, LockRequest? request)
    {
        var held = new HeldLock(taken, item);
        if (_locks.TryRemove((target.Drive.Id, item.Value), out HeldLock? previous))
        {
            previous.Dispose();
        }

        _locks[(target.Drive.Id, item.Value)] = held;
        if (taken.ExpiresUtc is not { } expires)
        {
            return;
        }

        TimeSpan lifetime = expires - _engine.Time.GetUtcNow();
        TimeSpan period = lifetime > TimeSpan.FromSeconds(10) ? lifetime / 2 : TimeSpan.FromSeconds(5);
        held.Refresh = _engine.Time.CreateTimer(async _ =>
        {
            if (target.Drive.Connection is not { IsLive: true } || !_locks.TryGetValue((target.Drive.Id, item.Value), out HeldLock? current) || current != held)
            {
                held.Dispose();
                _locks.TryRemove(new KeyValuePair<(Guid, string), HeldLock>((target.Drive.Id, item.Value), held));
                return;
            }

            try
            {
                held.Lock = await locks.RefreshLockAsync(item, held.Lock.Token, request?.Timeout, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogWarning("A lock taken on the user's request on drive {DriveId} could not be kept alive: {Message}.", target.Drive.Id, exception.Message);
            }
        }, null, period, period);
    }

    private static ItemLockInfo ToLockInfo(FileLock fileLock, bool own) => new()
    {
        IsLocked = true,
        IsOwnLock = own,
        Owner = fileLock.Owner,
        Scope = fileLock.Scope,
        ExpiresUtc = fileLock.ExpiresUtc,
    };

    private static ItemMenuEntry ToMenuEntry(ProviderCommand command, Func<string> nextId) => new()
    {
        Id = nextId(),
        Kind = command.Kind switch
        {
            ProviderCommandKind.Group => ItemMenuEntryKind.Group,
            ProviderCommandKind.Separator => ItemMenuEntryKind.Separator,
            _ => ItemMenuEntryKind.Command,
        },
        Verb = command.Kind switch
        {
            ProviderCommandKind.Download => ItemMenuVerb.ProviderDownload,
            ProviderCommandKind.CopyLink => ItemMenuVerb.CopyLink,
            ProviderCommandKind.OpenLink => ItemMenuVerb.OpenLink,
            ProviderCommandKind.Group or ProviderCommandKind.Separator => ItemMenuVerb.None,
            _ => ItemMenuVerb.ProviderCommand,
        },
        TitleKey = command.TitleKey,
        Title = command.Title,
        Targets = command.Targets,
        CommandKey = command.Key,
        Parameter = command.Parameter,
        Execution = command.Execution,
        Prompt = command.Prompt,
        Link = command.Link,
        Children = [.. command.Children.Select(child => ToMenuEntry(child, nextId))],
    };

    private static ProviderCommand? ReadOnlyCommand(ProviderCommand command)
    {
        if (command.Kind == ProviderCommandKind.Action)
        {
            return null;
        }

        if (command.Kind != ProviderCommandKind.Group)
        {
            return command;
        }

        ProviderCommand[] children = [.. command.Children.Select(ReadOnlyCommand).OfType<ProviderCommand>()];
        return children.Length == 0 ? null : command with { Children = children };
    }

    private static ProviderCommand? FindCommand(IReadOnlyList<ProviderCommand> commands, string key)
    {
        foreach (ProviderCommand command in commands)
        {
            if (string.Equals(command.Key, key, StringComparison.Ordinal))
            {
                return command;
            }

            if (FindCommand(command.Children, key) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    private static EngineError ReadOnlyError(ItemTarget target) => EngineError.FromStorage(
        new StorageError { Kind = StorageErrorKind.ReadOnly, Message = "The drive is write-protected." }, target.Drive.Id);

    private static string RequireLocalPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
        {
            throw new ArgumentException("An absolute local path is needed.", nameof(path));
        }

        return path;
    }

    private static async Task WriteLocalFileAsync(
        Stream content, IVirtualVolumeSession session, string destination, long? length, IProgress<ItemOperationProgress>? progress, string source, CancellationToken cancellationToken)
    {
        string temporary = destination + ".drivio-part";
        try
        {
            var buffer = new byte[TransferBudgetChunkBytes];
            long done = 0;
            await using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
            {
                int read;
                while ((read = await content.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await session.ReserveTransferAsync(TransferDirection.Download, read, cancellationToken).ConfigureAwait(false);
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    done += read;
                    progress?.Report(new ItemOperationProgress
                    {
                        State = ItemOperationState.Running,
                        ItemsTotal = 1,
                        BytesTotal = length ?? 0,
                        BytesDone = done,
                        CurrentSource = source,
                        CurrentDestination = destination,
                    });
                }
            }

            File.Move(temporary, destination, overwrite: true);
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A partial file that cannot be removed now is left for the user; nothing else depends on it.
        }
    }

    private static ItemOperationResult NotOffered() => new()
    {
        State = ItemOperationState.Failed,
        Error = EngineError.Create(EngineErrorKind.NotSupported, "The drive does not offer this operation."),
    };

    private static ItemOperationResult Failed(Exception exception, Guid driveId, CancellationToken cancellationToken) =>
        exception is OperationCanceledException && cancellationToken.IsCancellationRequested
            ? new ItemOperationResult { State = ItemOperationState.Cancelled, Total = 1, Skipped = 1 }
            : new ItemOperationResult
            {
                State = ItemOperationState.Failed,
                Total = 1,
                Failed = 1,
                Error = ToError(exception, driveId),
            };

    private static EngineError ToError(Exception exception, Guid driveId, CancellationToken cancellationToken = default) => exception switch
    {
        OperationCanceledException when cancellationToken.IsCancellationRequested => EngineError.Create(EngineErrorKind.Cancelled, "Cancelled.", driveId),
        StorageException storage => EngineError.FromStorage(storage.ToError(), driveId),
        IOException or UnauthorizedAccessException => EngineError.Create(EngineErrorKind.Unknown, exception.Message, driveId),
        _ => EngineError.FromException(exception, driveId),
    };

    private static EngineError ToError(VfsStatus status, Guid driveId)
    {
        StorageErrorKind kind = status switch
        {
            VfsStatus.ObjectNameNotFound or VfsStatus.ObjectPathNotFound or VfsStatus.NoSuchFile => StorageErrorKind.NotFound,
            VfsStatus.ObjectNameCollision => StorageErrorKind.AlreadyExists,
            VfsStatus.AccessDenied => StorageErrorKind.AccessDenied,
            VfsStatus.MediaWriteProtected => StorageErrorKind.ReadOnly,
            VfsStatus.SharingViolation or VfsStatus.FileLockConflict => StorageErrorKind.Locked,
            VfsStatus.DirectoryNotEmpty => StorageErrorKind.NotEmpty,
            VfsStatus.DiskFull or VfsStatus.DiskQuotaExceeded => StorageErrorKind.QuotaExceeded,
            VfsStatus.FileTooLarge => StorageErrorKind.TooLarge,
            VfsStatus.IoTimeout => StorageErrorKind.Timeout,
            _ when status.IsConnectivityFailure() => StorageErrorKind.Offline,
            _ when status.IsSignInRequired() => StorageErrorKind.AuthenticationRequired,
            _ => StorageErrorKind.Unknown,
        };
        return EngineError.FromStorage(new StorageError { Kind = kind, Message = "The drive answered " + status + "." }, driveId);
    }
}
