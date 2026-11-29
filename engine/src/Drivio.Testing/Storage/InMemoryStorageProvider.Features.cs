using System.Globalization;
using System.Runtime.CompilerServices;
using Drivio.Core.Storage;

namespace Drivio.Testing.Storage;

public sealed partial class InMemoryStorageProvider
{
    /// <summary>Overrides the next bulk-delete result in a caller test; <see langword="null"/> uses the in-memory store.</summary>
    public Func<IReadOnlyList<ItemId>, BulkResult>? BulkDeleteResultOverride { get; set; }

    /// <summary>Overrides a bulk copy or move result in a caller test; <see langword="null"/> uses the in-memory store.</summary>
    public Func<BulkOperationKind, IReadOnlyList<ItemId>, ItemId, BulkTransferOptions?, IProgress<BulkProgress>?, BulkResult>? BulkTransferResultOverride { get; set; }

    /// <summary>The smallest valid PNG image (one transparent pixel): what the store "renders" as a thumbnail.</summary>
    private static readonly byte[] ThumbnailImage = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    /// <summary>Every feature interface of the provider seam, over the same store.</summary>
    private sealed class InMemoryFeatures(InMemoryStorageProvider owner) :
        ITrashOperations, IRevisionOperations, IShareLinkOperations, IFileLockOperations, ICheckOutOperations,
        IBulkOperations, IThumbnailSource, ICustomCommands
    {
        private const string PinAction = "keep";
        private const string DescribeCommand = "memory.describe";
        private const string ExportCommand = "memory.export";
        private const string OpenCommand = "memory.open";

        private InMemoryStore Store => owner._store;

        private InMemoryPersonality Personality => owner._personality;

        private object Gate => owner.Gate;

        // ------------------------------------------------------------------ trash

        TrashActions ITrashOperations.SupportedActions => Personality.TrashActions;

        async IAsyncEnumerable<TrashPage> ITrashOperations.ListTrashAsync(TrashListOptions? options, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            int pageSize = Math.Clamp(options?.PageSize ?? 100, 1, 1000);
            int offset = 0;
            if (options?.ContinuationToken is { } token && !int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out offset))
            {
                throw StorageException.Conflict(default, "the continuation token is no longer usable");
            }

            while (true)
            {
                await owner.EnterAsync(StorageOperation.Trash, cancellationToken).ConfigureAwait(false);
                Require(Personality.TrashActions, TrashActions.List, nameof(ITrashOperations.ListTrashAsync));
                TrashPage page;
                lock (Gate)
                {
                    MemNode? filter = options?.OriginalFolder is { } folder ? Store.Resolve(folder) : null;
                    var all = new List<MemNode>();
                    for (int i = Store.TrashBin.Count - 1; i >= 0; i--)
                    {
                        MemNode node = Store.TrashBin[i];
                        if (options?.OriginalFolder is null
                            || (filter is not null && node.OriginalParent is not null && InMemoryStore.IsSameOrBelow(node.OriginalParent, filter)))
                        {
                            all.Add(node);
                        }
                    }

                    List<TrashEntry> entries = [.. all.Skip(offset).Take(pageSize).Select(ToEntry)];
                    offset += entries.Count;
                    page = new TrashPage(entries, offset < all.Count ? offset.ToString(CultureInfo.InvariantCulture) : null);
                }

                yield return page;
                if (page.ContinuationToken is null)
                {
                    yield break;
                }
            }
        }

        async Task<StorageItem> ITrashOperations.RestoreAsync(ItemId trashedItem, RestoreOptions? options, CancellationToken cancellationToken)
        {
            await owner.EnterAsync(StorageOperation.Trash, cancellationToken).ConfigureAwait(false);
            Require(Personality.TrashActions, TrashActions.Restore, nameof(ITrashOperations.RestoreAsync));
            if ((options?.Parent is not null || options?.Name is not null) && (Personality.TrashActions & TrashActions.RestoreElsewhere) == 0)
            {
                throw StorageException.NotSupported("restoring to another place");
            }

            lock (Gate)
            {
                MemNode node = Store.ResolveTrashed(trashedItem) ?? throw StorageException.NotFound(trashedItem);
                MemNode? parent = options?.Parent is { } parentId ? Store.Resolve(parentId) : node.OriginalParent;
                if (parent is null || !parent.IsFolder || !Store.IsLive(parent))
                {
                    throw StorageException.NotFound(options?.Parent ?? trashedItem);
                }

                string name = options?.Name ?? node.Name;
                if (Store.FindChild(parent, name) is not null)
                {
                    name = (options?.Conflict ?? ConflictPolicy.Fail) switch
                    {
                        ConflictPolicy.Rename => owner.FreeName(parent, name),
                        ConflictPolicy.Replace => throw StorageException.NotSupported("replacing an item by a restore"),
                        _ => throw StorageException.AlreadyExists(new ItemId(Store.IdOf(parent)), name),
                    };
                }

                Store.TrashBin.Remove(node);
                node.TrashId = null;
                node.OriginalParent = null;
                node.OriginalPath = null;
                node.TrashedUtc = null;
                Store.Attach(node, parent, name);
                return owner.Item(node);
            }
        }

        async Task ITrashOperations.DeleteFromTrashAsync(ItemId trashedItem, CancellationToken cancellationToken)
        {
            await owner.EnterAsync(StorageOperation.Trash, cancellationToken).ConfigureAwait(false);
            Require(Personality.TrashActions, TrashActions.DeleteItem, nameof(ITrashOperations.DeleteFromTrashAsync));
            lock (Gate)
            {
                if (Store.ResolveTrashed(trashedItem) is { } node)
                {
                    Store.TrashBin.Remove(node);
                    Store.Forget(node);
                }
            }
        }

        async Task ITrashOperations.EmptyTrashAsync(CancellationToken cancellationToken)
        {
            await owner.EnterAsync(StorageOperation.Trash, cancellationToken).ConfigureAwait(false);
            Require(Personality.TrashActions, TrashActions.Empty, nameof(ITrashOperations.EmptyTrashAsync));
            lock (Gate)
            {
                foreach (MemNode node in Store.TrashBin)
                {
                    Store.Forget(node);
                }

                Store.TrashBin.Clear();
            }
        }

        // ------------------------------------------------------------------ versions

        RevisionSupport IRevisionOperations.Support { get; } = new()
        {
            Files = true,
            Actions = RevisionActions.Delete | RevisionActions.DeleteAll | RevisionActions.Restore | RevisionActions.Download | RevisionActions.Custom1,
            CustomActions = [new RevisionCustomAction(PinAction, "test.revision.keep", RevisionActions.Custom1)],
        };

        async IAsyncEnumerable<RevisionPage> IRevisionOperations.ListRevisionsAsync(
            ItemId item, string? continuationToken, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            const int PageSize = 50;
            int offset = 0;
            if (continuationToken is not null && !int.TryParse(continuationToken, NumberStyles.None, CultureInfo.InvariantCulture, out offset))
            {
                throw StorageException.Conflict(item, "the continuation token is no longer usable");
            }

            while (true)
            {
                await owner.EnterAsync(StorageOperation.Revisions, cancellationToken).ConfigureAwait(false);
                RevisionPage page;
                lock (Gate)
                {
                    MemNode node = ResolveFile(item);
                    var all = new List<Revision>(node.Revisions.Count + 1)
                    {
                        new()
                        {
                            Id = RevisionId(node.CurrentRevision),
                            ModifiedUtc = node.Modified,
                            Size = node.Content.LongLength,
                            Version = "v" + node.Version.ToString(CultureInfo.InvariantCulture),
                            Author = node.RevisionAuthor,
                            Comment = node.RevisionComment,
                            State = RevisionState.Current,
                            Actions = RevisionActions.Download | RevisionActions.Custom1,
                            IsPinned = node.CurrentRevisionPinned,
                        },
                    };
                    for (int i = node.Revisions.Count - 1; i >= 0; i--)
                    {
                        MemRevision revision = node.Revisions[i];
                        all.Add(new Revision
                        {
                            Id = RevisionId(revision.Id),
                            ModifiedUtc = revision.Modified,
                            Size = revision.Content.LongLength,
                            Version = "v" + revision.Version.ToString(CultureInfo.InvariantCulture),
                            Author = revision.Author,
                            Comment = revision.Comment,
                            Actions = RevisionActions.Delete | RevisionActions.Restore | RevisionActions.Download | RevisionActions.Custom1,
                            IsPinned = revision.Pinned,
                        });
                    }

                    List<Revision> part = [.. all.Skip(offset).Take(PageSize)];
                    offset += part.Count;
                    page = new RevisionPage(part, offset < all.Count ? offset.ToString(CultureInfo.InvariantCulture) : null);
                }

                yield return page;
                if (page.ContinuationToken is null)
                {
                    yield break;
                }
            }
        }

        async Task<Stream> IRevisionOperations.OpenRevisionReadAsync(ItemId item, string revisionId, long offset, long? length, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(revisionId);
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            await owner.EnterAsync(StorageOperation.Revisions, cancellationToken).ConfigureAwait(false);
            lock (Gate)
            {
                MemNode node = ResolveFile(item);
                byte[] content = revisionId == RevisionId(node.CurrentRevision) ? node.Content : FindRevision(node, revisionId, item).Content;
                return owner.OpenStream(content, offset, length);
            }
        }

        async Task<StorageItem> IRevisionOperations.RestoreRevisionAsync(ItemId item, string revisionId, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(revisionId);
            await owner.EnterAsync(StorageOperation.Revisions, cancellationToken).ConfigureAwait(false);
            lock (Gate)
            {
                owner.EnsureStoreWritable();
                MemNode node = ResolveFile(item);
                if (revisionId != RevisionId(node.CurrentRevision))
                {
                    MemRevision revision = FindRevision(node, revisionId, item);
                    owner.EnsureUnlocked(node, item, contentChange: true);
                    Store.EnsureRoom(revision.Content.LongLength - node.Content.LongLength);
                    Store.SetContent(node, revision.Content, Store.Now());
                    Store.RecordChange(ChangeKind.Upserted, node);
                }

                return owner.Item(node);
            }
        }

        async Task IRevisionOperations.DeleteRevisionAsync(ItemId item, string revisionId, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(revisionId);
            await owner.EnterAsync(StorageOperation.Revisions, cancellationToken).ConfigureAwait(false);
            lock (Gate)
            {
                owner.EnsureStoreWritable();
                MemNode node = ResolveFile(item);
                if (revisionId == RevisionId(node.CurrentRevision))
                {
                    throw StorageException.NotSupported("deleting the current version");
                }

                node.Revisions.Remove(FindRevision(node, revisionId, item));
            }
        }

        async Task IRevisionOperations.DeleteAllRevisionsAsync(ItemId item, CancellationToken cancellationToken)
        {
            await owner.EnterAsync(StorageOperation.Revisions, cancellationToken).ConfigureAwait(false);
            lock (Gate)
            {
                owner.EnsureStoreWritable();
                ResolveFile(item).Revisions.Clear();
            }
        }

        async Task<RevisionActionResult> IRevisionOperations.InvokeCustomActionAsync(
            ItemId item, string revisionId, string actionKey, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(revisionId);
            await owner.EnterAsync(StorageOperation.Revisions, cancellationToken).ConfigureAwait(false);
            if (actionKey != PinAction)
            {
                throw StorageException.NotSupported("the version action '" + actionKey + "'");
            }

            lock (Gate)
            {
                MemNode node = ResolveFile(item);
                bool pinned;
                if (revisionId == RevisionId(node.CurrentRevision))
                {
                    pinned = node.CurrentRevisionPinned = !node.CurrentRevisionPinned;
                }
                else
                {
                    MemRevision revision = FindRevision(node, revisionId, item);
                    pinned = revision.Pinned = !revision.Pinned;
                }

                return new RevisionActionResult(null, pinned ? "kept" : "released");
            }
        }

        // ------------------------------------------------------------------ links

        ShareLinkSupport IShareLinkOperations.Support => new()
        {
            WebLinks = Personality.WebLinks,
            ReadLinks = Personality.ShareLinks,
            CreateLinks = Personality.ShareLinks,
            RevokeLinks = Personality.ShareLinks,
            Audiences = Personality.ShareLinks ? [ShareLinkAudience.Anyone, ShareLinkAudience.Organization] : [],
            Roles = Personality.ShareLinks ? [ShareLinkRole.View, ShareLinkRole.Edit] : [],
            Expiration = Personality.ShareLinks,
            Password = Personality.ShareLinks,
        };

        async Task<ItemLinks> IShareLinkOperations.GetLinksAsync(ItemId item, CancellationToken cancellationToken)
        {
            await owner.EnterAsync(StorageOperation.ShareLinks, cancellationToken).ConfigureAwait(false);
            lock (Gate)
            {
                MemNode node = Store.Resolve(item) ?? throw StorageException.NotFound(item);
                return new ItemLinks
                {
                    WebUrl = Personality.WebLinks ? InMemoryStore.WebUrlOf(node) : null,
                    ShareLinks = Personality.ShareLinks ? [.. node.Links] : [],
                };
            }
        }

        async Task<ShareLink> IShareLinkOperations.CreateShareLinkAsync(ItemId item, ShareLinkRequest? request, CancellationToken cancellationToken)
        {
            request ??= new ShareLinkRequest();
            await owner.EnterAsync(StorageOperation.ShareLinks, cancellationToken).ConfigureAwait(false);
            if (!Personality.ShareLinks || request.Audience == ShareLinkAudience.ExistingAccess)
            {
                throw StorageException.NotSupported("this kind of share link");
            }

            lock (Gate)
            {
                MemNode node = Store.Resolve(item) ?? throw StorageException.NotFound(item);
                if (node.Permissions is { } granted && (granted & ItemPermissions.Share) == 0)
                {
                    throw StorageException.AccessDenied("share", item);
                }

                ShareLinkAudience audience = request.Audience == ShareLinkAudience.Default ? ShareLinkAudience.Anyone : request.Audience;
                ShareLinkRole role = request.Role == ShareLinkRole.Default ? ShareLinkRole.View : request.Role;
                if (request.ReuseExisting && node.Links.Find(link => link.Audience == audience && link.Role == role) is { } existing)
                {
                    return existing;
                }

                string id = "link-" + (++Store.Counter).ToString(CultureInfo.InvariantCulture);
                var created = new ShareLink
                {
                    Id = id,
                    Url = new Uri("https://storage.invalid/s/" + id),
                    Audience = audience,
                    Role = role,
                    ExpiresUtc = request.ExpiresUtc,
                    HasPassword = !string.IsNullOrEmpty(request.Password),
                };
                node.Links.Add(created);
                Store.Touch(node, content: false);
                Store.RecordChange(ChangeKind.Upserted, node);
                return created;
            }
        }

        async Task IShareLinkOperations.RevokeShareLinkAsync(ItemId item, string? linkId, CancellationToken cancellationToken)
        {
            await owner.EnterAsync(StorageOperation.ShareLinks, cancellationToken).ConfigureAwait(false);
            if (!Personality.ShareLinks)
            {
                throw StorageException.NotSupported("revoking a share link");
            }

            lock (Gate)
            {
                MemNode node = Store.Resolve(item) ?? throw StorageException.NotFound(item);
                if (node.Links.RemoveAll(link => linkId is null || link.Id == linkId) > 0)
                {
                    Store.Touch(node, content: false);
                    Store.RecordChange(ChangeKind.Upserted, node);
                }
            }
        }

        // ------------------------------------------------------------------ locks

        LockSupport IFileLockOperations.Support => new()
        {
            Exclusive = true,
            Shared = true,
            FolderLocks = true,
            Timeouts = true,
            MaxTimeout = TimeSpan.FromHours(1),
            ReadState = true,
            BreakLocks = Personality.BreakLocks,
        };

        async Task<LockState> IFileLockOperations.GetLockStateAsync(ItemId item, CancellationToken cancellationToken)
        {
            await owner.EnterAsync(StorageOperation.Locks, cancellationToken).ConfigureAwait(false);
            lock (Gate)
            {
                MemNode node = Store.Resolve(item) ?? throw StorageException.NotFound(item);
                List<FileLock> locks = [.. Covering(node).Select(pair => ToLock(pair.Holder, pair.Lock))];
                return locks.Count == 0 ? LockState.Unlocked : new LockState(locks);
            }
        }

        async Task<FileLock> IFileLockOperations.LockAsync(ItemId item, LockRequest? request, CancellationToken cancellationToken)
        {
            request ??= new LockRequest();
            await owner.EnterAsync(StorageOperation.Locks, cancellationToken).ConfigureAwait(false);
            lock (Gate)
            {
                owner.EnsureStoreWritable();
                MemNode node = Store.Resolve(item) ?? throw StorageException.NotFound(item);
                foreach ((MemNode _, MemLock held) in Covering(node))
                {
                    if (held.Scope == LockScope.Exclusive || request.Scope == LockScope.Exclusive)
                    {
                        throw StorageException.Locked(item, held.Owner);
                    }
                }

                var taken = new MemLock
                {
                    Token = "lock-" + (++Store.Counter).ToString(CultureInfo.InvariantCulture),
                    Owner = request.Owner ?? owner._options.Account.DisplayName,
                    Scope = request.Scope,
                    IncludeDescendants = request.IncludeDescendants && node.IsFolder,
                    Instance = owner._instance,
                    Expires = Store.Clock.GetUtcNow() + Lifetime(request.Timeout),
                };
                node.Locks.Add(taken);
                Store.Touch(node, content: false);
                Store.RecordChange(ChangeKind.Upserted, node);
                return ToLock(node, taken);
            }
        }

        async Task<FileLock> IFileLockOperations.RefreshLockAsync(ItemId item, string lockToken, TimeSpan? timeout, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(lockToken);
            await owner.EnterAsync(StorageOperation.Locks, cancellationToken).ConfigureAwait(false);
            lock (Gate)
            {
                MemNode node = Store.Resolve(item) ?? throw StorageException.NotFound(item);
                PurgeExpired(node);
                MemLock held = node.Locks.Find(candidate => candidate.Token == lockToken)
                    ?? throw StorageException.Conflict(item, "the lock no longer exists");
                held.Expires = Store.Clock.GetUtcNow() + Lifetime(timeout);
                return ToLock(node, held);
            }
        }

        async Task IFileLockOperations.UnlockAsync(ItemId item, string lockToken, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(lockToken);
            await owner.EnterAsync(StorageOperation.Locks, cancellationToken).ConfigureAwait(false);
            lock (Gate)
            {
                MemNode node = Store.Resolve(item) ?? throw StorageException.NotFound(item);
                PurgeExpired(node);
                int removed = node.Locks.RemoveAll(candidate => candidate.Token == lockToken && lockToken.Length > 0);
                if (removed == 0 && node.Locks.Exists(candidate => candidate.Instance != owner._instance))
                {
                    if (!Personality.BreakLocks)
                    {
                        throw StorageException.AccessDenied("remove the lock of another holder", item);
                    }

                    removed = node.Locks.RemoveAll(candidate => candidate.Instance != owner._instance);
                }

                if (removed > 0)
                {
                    Store.Touch(node, content: false);
                    Store.RecordChange(ChangeKind.Upserted, node);
                }
            }
        }

        // ------------------------------------------------------------------ check-out

        async Task<CheckOutState> ICheckOutOperations.GetCheckOutStateAsync(ItemId item, CancellationToken cancellationToken)
        {
            await owner.EnterAsync(StorageOperation.CheckOut, cancellationToken).ConfigureAwait(false);
            lock (Gate)
            {
                return ToState(Store.Resolve(item) ?? throw StorageException.NotFound(item));
            }
        }

        async Task<StorageItem> ICheckOutOperations.CheckOutAsync(ItemId item, CancellationToken cancellationToken)
        {
            await owner.EnterAsync(StorageOperation.CheckOut, cancellationToken).ConfigureAwait(false);
            lock (Gate)
            {
                owner.EnsureStoreWritable();
                MemNode node = Store.Resolve(item) ?? throw StorageException.NotFound(item);
                if (node.IsFolder || node.CheckedOutBy is not null)
                {
                    throw StorageException.CheckedOut(item, node.IsFolder ? "folders cannot be checked out" : "the item is already checked out by " + node.CheckedOutBy);
                }

                node.CheckedOutBy = owner._options.Account.DisplayName;
                node.CheckOutInstance = owner._instance;
                node.CheckOutSnapshot = node.Content;
                return Changed(node);
            }
        }

        async Task<StorageItem> ICheckOutOperations.CheckInAsync(ItemId item, CheckInRequest? request, CancellationToken cancellationToken)
        {
            await owner.EnterAsync(StorageOperation.CheckOut, cancellationToken).ConfigureAwait(false);
            lock (Gate)
            {
                MemNode node = HeldCheckOut(item);
                node.CheckedOutBy = null;
                node.CheckOutSnapshot = null;
                node.RevisionComment = request?.Comment ?? node.RevisionComment;
                return Changed(node);
            }
        }

        async Task<StorageItem> ICheckOutOperations.UndoCheckOutAsync(ItemId item, CancellationToken cancellationToken)
        {
            await owner.EnterAsync(StorageOperation.CheckOut, cancellationToken).ConfigureAwait(false);
            lock (Gate)
            {
                MemNode node = HeldCheckOut(item);
                if (node.CheckOutSnapshot is { } snapshot && !ReferenceEquals(snapshot, node.Content))
                {
                    node.Content = snapshot;
                    node.Hashes = null;
                    node.ContentVersion = node.Version;
                    if (node.Revisions.Count > 0)
                    {
                        node.Revisions.RemoveAt(node.Revisions.Count - 1);
                    }
                }

                node.CheckedOutBy = null;
                node.CheckOutSnapshot = null;
                return Changed(node);
            }
        }

        // ------------------------------------------------------------------ bulk operations

        BulkActions IBulkOperations.SupportedActions => Personality.BulkActions;

        Task<BulkResult> IBulkOperations.CopyAsync(
            IReadOnlyList<ItemId> items, ItemId destinationFolder, BulkTransferOptions? options, IProgress<BulkProgress>? progress, CancellationToken cancellationToken) =>
            TransferAsync(BulkOperationKind.Copy, items, destinationFolder, options, progress, cancellationToken);

        Task<BulkResult> IBulkOperations.MoveAsync(
            IReadOnlyList<ItemId> items, ItemId destinationFolder, BulkTransferOptions? options, IProgress<BulkProgress>? progress, CancellationToken cancellationToken) =>
            TransferAsync(BulkOperationKind.Move, items, destinationFolder, options, progress, cancellationToken);

        async Task<BulkResult> IBulkOperations.DeleteAsync(
            IReadOnlyList<ItemId> items, BulkDeleteOptions? options, IProgress<BulkProgress>? progress, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(items);
            await owner.EnterAsync(StorageOperation.Bulk, cancellationToken).ConfigureAwait(false);
            Require(Personality.BulkActions, BulkActions.Delete, nameof(IBulkOperations.DeleteAsync));
            if (owner.BulkDeleteResultOverride is { } resultOverride)
                return resultOverride(items);
            return Run(BulkOperationKind.Delete, items, progress, cancellationToken, item =>
            {
                owner.DeleteCore(item, recursive: true, options?.Mode ?? DeleteMode.Default, null);
                return (BulkItemOutcome.Succeeded, null);
            });
        }

        // ------------------------------------------------------------------ thumbnails

        int? IThumbnailSource.MaxPixelSize => 256;

        async Task<ThumbnailContent?> IThumbnailSource.OpenThumbnailAsync(ItemId item, ThumbnailRequest request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            await owner.EnterAsync(StorageOperation.Thumbnail, cancellationToken).ConfigureAwait(false);
            lock (Gate)
            {
                MemNode node = Store.Resolve(item) ?? throw StorageException.NotFound(item);
                return InMemoryStore.HasThumbnail(node)
                    ? new ThumbnailContent(new MemoryStream(ThumbnailImage, writable: false), "image/png", ThumbnailImage.Length)
                    : null;
            }
        }

        // ------------------------------------------------------------------ commands

        async Task<IReadOnlyList<ProviderCommand>> ICustomCommands.GetCommandsAsync(IReadOnlyList<ItemId> items, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(items);
            await owner.EnterAsync(StorageOperation.Commands, cancellationToken).ConfigureAwait(false);
            lock (Gate)
            {
                var commands = new List<ProviderCommand>
                {
                    new()
                    {
                        Key = DescribeCommand,
                        Kind = ProviderCommandKind.Action,
                        TitleKey = "test.command.describe",
                        Targets = CommandTargets.AnyItems | CommandTargets.RootFolder,
                    },
                };
                MemNode? single = items.Count == 1 ? Store.Resolve(items[0]) : null;
                if (single is { IsFolder: false })
                {
                    commands.Add(new ProviderCommand
                    {
                        Key = ExportCommand,
                        Kind = ProviderCommandKind.Download,
                        TitleKey = "test.command.export",
                        Targets = CommandTargets.SingleFile,
                        Parameter = "application/octet-stream",
                        Execution = CommandExecution.WithProgress,
                    });
                }

                if (single is not null && Personality.WebLinks)
                {
                    commands.Add(new ProviderCommand
                    {
                        Key = OpenCommand,
                        Kind = ProviderCommandKind.OpenLink,
                        TitleKey = "test.command.open",
                        Targets = CommandTargets.SingleItem,
                        Link = InMemoryStore.WebUrlOf(single),
                    });
                }

                return commands;
            }
        }

        async Task<ProviderCommandResult> ICustomCommands.InvokeAsync(
            ProviderCommandInvocation invocation, IProgress<BulkProgress>? progress, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(invocation);
            await owner.EnterAsync(StorageOperation.Commands, cancellationToken).ConfigureAwait(false);
            lock (Gate)
            {
                List<MemNode> nodes = [.. invocation.Items.Select(id => Store.Resolve(id) ?? throw StorageException.NotFound(id))];
                switch (invocation.CommandKey)
                {
                    case DescribeCommand:
                        long bytes = nodes.Sum(InMemoryStore.Sum);
                        return new ProviderCommandResult
                        {
                            Message = string.Create(CultureInfo.InvariantCulture, $"{nodes.Count} item(s), {bytes} bytes"),
                        };
                    case ExportCommand when nodes is [{ IsFolder: false } file]:
                        return new ProviderCommandResult
                        {
                            Download = new CommandDownload(
                                new MemoryStream(file.Content, writable: false), file.Name, invocation.Parameter, file.Content.LongLength),
                        };
                    default:
                        throw StorageException.NotSupported("the command '" + invocation.CommandKey + "' for this selection");
                }
            }
        }

        // ------------------------------------------------------------------ helpers

        private static void Require<TFlags>(TFlags supported, TFlags needed, string member)
            where TFlags : struct, Enum
        {
            if (!supported.HasFlag(needed))
            {
                throw StorageException.NotSupported(member);
            }
        }

        private MemNode ResolveFile(ItemId item)
        {
            MemNode node = Store.Resolve(item) ?? throw StorageException.NotFound(item);
            return node.IsFolder ? throw StorageException.NotSupported("versions of folders") : node;
        }

        private static MemRevision FindRevision(MemNode node, string revisionId, ItemId item) =>
            node.Revisions.Find(revision => RevisionId(revision.Id) == revisionId) ?? throw StorageException.NotFound(item);

        private TrashEntry ToEntry(MemNode node) => new()
        {
            Item = Store.ToItem(node, owner._root),
            OriginalParentId = node.OriginalParent is { } parent && Store.IsLive(parent) ? new ItemId(Store.IdOf(parent)) : null,
            OriginalPath = node.OriginalPath,
            TrashedUtc = node.TrashedUtc,
            DeletedBy = Personality.AccountInfo ? owner._options.Account.DisplayName : null,
        };

        private void PurgeExpired(MemNode node)
        {
            DateTimeOffset now = Store.Clock.GetUtcNow();
            node.Locks.RemoveAll(held => held.Expires is { } expires && expires <= now);
        }

        private List<(MemNode Holder, MemLock Lock)> Covering(MemNode node)
        {
            var result = new List<(MemNode, MemLock)>();
            for (MemNode? current = node; current is not null; current = current.Parent)
            {
                PurgeExpired(current);
                foreach (MemLock held in current.Locks)
                {
                    if (current == node || held.IncludeDescendants)
                    {
                        result.Add((current, held));
                    }
                }
            }

            return result;
        }

        private FileLock ToLock(MemNode holder, MemLock held) => new()
        {
            Token = held.Instance == owner._instance ? held.Token : string.Empty,
            Scope = held.Scope,
            Owner = held.Owner,
            ExpiresUtc = held.Expires,
            RootId = new ItemId(Store.IdOf(holder)),
            IncludesDescendants = held.IncludeDescendants,
            IsOwnedByCaller = held.Instance == owner._instance,
        };

        private static TimeSpan Lifetime(TimeSpan? wanted)
        {
            TimeSpan lifetime = wanted is { } asked && asked > TimeSpan.Zero ? asked : TimeSpan.FromMinutes(10);
            return lifetime > TimeSpan.FromHours(1) ? TimeSpan.FromHours(1) : lifetime;
        }

        private CheckOutState ToState(MemNode node) => new()
        {
            IsCheckedOut = node.CheckedOutBy is not null,
            IsCheckedOutByCaller = node.CheckedOutBy is not null && node.CheckOutInstance == owner._instance,
            CheckedOutBy = node.CheckedOutBy,
            CheckOutRequired = Personality.CheckOutRequired,
            IsVersioned = Personality.Revisions,
        };

        private MemNode HeldCheckOut(ItemId item)
        {
            MemNode node = Store.Resolve(item) ?? throw StorageException.NotFound(item);
            if (node.CheckedOutBy is null || node.CheckOutInstance != owner._instance)
            {
                throw StorageException.CheckedOut(item, "the caller does not hold the check-out");
            }

            return node;
        }

        private StorageItem Changed(MemNode node)
        {
            Store.Touch(node, content: false);
            Store.RecordChange(ChangeKind.Upserted, node);
            return owner.Item(node);
        }

        private async Task<BulkResult> TransferAsync(
            BulkOperationKind kind,
            IReadOnlyList<ItemId> items,
            ItemId destinationFolder,
            BulkTransferOptions? options,
            IProgress<BulkProgress>? progress,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(items);
            await owner.EnterAsync(StorageOperation.Bulk, cancellationToken).ConfigureAwait(false);
            Require(Personality.BulkActions, kind == BulkOperationKind.Copy ? BulkActions.Copy : BulkActions.Move, kind.ToString());
            BulkConflictPolicy policy = options?.Conflict ?? BulkConflictPolicy.Overwrite;
            lock (Gate)
            {
                owner.EnsureStoreWritable();
                owner.ResolveFolder(destinationFolder);
            }

            if (owner.BulkTransferResultOverride is { } resultOverride)
                return resultOverride(kind, items, destinationFolder, options, progress);

            return Run(kind, items, progress, cancellationToken, item =>
            {
                MemNode source = Store.Resolve(item) ?? throw StorageException.NotFound(item);
                MemNode destination = owner.ResolveFolder(destinationFolder);
                return TransferOne(kind, source, destination, policy);
            });
        }

        /// <summary>Copies or moves one item into a folder under a multi-item conflict rule; folders are merged under "overwrite".</summary>
        private (BulkItemOutcome Outcome, MemNode? Result) TransferOne(BulkOperationKind kind, MemNode source, MemNode destination, BulkConflictPolicy policy)
        {
            var sourceId = new ItemId(Store.IdOf(source));
            var destinationId = new ItemId(Store.IdOf(destination));
            MemNode? existing = Store.FindChild(destination, source.Name);
            if (existing == source)
            {
                return (BulkItemOutcome.Skipped, source);
            }

            if (existing is not null && policy == BulkConflictPolicy.Skip)
            {
                return (BulkItemOutcome.Skipped, null);
            }

            if (existing is { IsFolder: true } && source.IsFolder && policy == BulkConflictPolicy.Overwrite)
            {
                if (InMemoryStore.IsSameOrBelow(existing, source))
                {
                    throw StorageException.Conflict(sourceId, "a folder cannot be merged into itself");
                }

                foreach (MemNode child in source.Children.ToArray())
                {
                    TransferOne(kind, child, existing, policy);
                }

                if (kind == BulkOperationKind.Move)
                {
                    owner.DeleteCore(sourceId, recursive: true, DeleteMode.Permanent, null);
                }

                return (BulkItemOutcome.Succeeded, existing);
            }

            ConflictPolicy conflict = policy == BulkConflictPolicy.Rename ? ConflictPolicy.Rename : ConflictPolicy.Replace;
            if (kind == BulkOperationKind.Copy)
            {
                return (BulkItemOutcome.Succeeded, owner.CopyCore(sourceId, destinationId, source.Name, conflict, null, bulk: true));
            }

            if (source.IsFolder && InMemoryStore.IsSameOrBelow(destination, source))
            {
                throw StorageException.Conflict(sourceId, "a folder cannot be moved into itself");
            }

            owner.EnsureUnlocked(source, sourceId);
            string name = owner.ResolveCollision(destination, source.Name, conflict, source, source.IsFolder);
            Store.Relocate(source, destination, name);
            return (BulkItemOutcome.Succeeded, source);
        }

        /// <summary>Runs one action per requested item, recording the outcome of each and reporting progress.</summary>
        private BulkResult Run(
            BulkOperationKind kind,
            IReadOnlyList<ItemId> items,
            IProgress<BulkProgress>? progress,
            CancellationToken cancellationToken,
            Func<ItemId, (BulkItemOutcome Outcome, MemNode? Result)> action)
        {
            progress?.Report(new BulkProgress { Operation = kind, State = BulkOperationState.Preparing });
            progress?.Report(new BulkProgress { Operation = kind, State = BulkOperationState.Started, ItemsTotal = items.Count });
            var results = new List<BulkItemResult>(items.Count);
            for (int i = 0; i < items.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ItemId item = items[i];
                progress?.Report(new BulkProgress
                {
                    Operation = kind,
                    State = BulkOperationState.Running,
                    ItemsTotal = items.Count,
                    ItemsDone = i,
                    CurrentSource = item.Value,
                });
                try
                {
                    lock (Gate)
                    {
                        (BulkItemOutcome outcome, MemNode? node) = action(item);
                        results.Add(new BulkItemResult(item, outcome, node is not null && Store.IsLive(node) ? owner.Item(node) : null));
                    }
                }
                catch (StorageException exception)
                {
                    results.Add(new BulkItemResult(item, BulkItemOutcome.Failed, null, exception.ToError()));
                }
            }

            progress?.Report(new BulkProgress
            {
                Operation = kind,
                State = BulkOperationState.Completed,
                ItemsTotal = items.Count,
                ItemsDone = items.Count,
            });
            return new BulkResult(results);
        }
    }
}
