using System.Collections.Concurrent;
using Drivio.Core.Storage;
using Drivio.Providers.Swift.Protocol;

namespace Drivio.Providers.Swift;

internal sealed partial class SwiftStorageProvider
{
    /// <inheritdoc />
    public async Task<StorageItem> MoveAsync(ItemId item, ItemId newParent, string newName, MoveOptions? options, CancellationToken cancellationToken)
    {
        SwiftPaths.Validate(item, nameof(item));
        SwiftPaths.Validate(newParent, nameof(newParent));
        ArgumentException.ThrowIfNullOrEmpty(newName);
        SwiftSession session = RequireSession();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= MoveOptions.Default;
        TransferPlan plan = await PlanTransferAsync(session, item, newParent, newName, options.Conflict, options.IfVersion, cancellationToken).ConfigureAwait(false);
        if (plan.Unchanged)
        {
            return plan.Source;
        }

        return await MoveResolvedAsync(session, plan, progress: null, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<StorageItem> CopyAsync(ItemId item, ItemId newParent, string newName, CopyOptions? options, CancellationToken cancellationToken)
    {
        SwiftPaths.Validate(item, nameof(item));
        SwiftPaths.Validate(newParent, nameof(newParent));
        ArgumentException.ThrowIfNullOrEmpty(newName);
        SwiftSession session = RequireSession();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= CopyOptions.Default;
        TransferPlan plan = await PlanTransferAsync(session, item, newParent, newName, options.Conflict, ifVersion: null, cancellationToken).ConfigureAwait(false);
        if (plan.Unchanged)
        {
            // A copy onto the item itself: the name is taken by the source.
            switch (options.Conflict)
            {
                case ConflictPolicy.Replace:
                    return plan.Source;
                case ConflictPolicy.Rename:
                    bool isFolder = SwiftPaths.IsFolder(item);
                    string free = await FindFreeNameAsync(session, newParent, newName, isFolder, cancellationToken).ConfigureAwait(false);
                    plan = plan with { Destination = SwiftPaths.Child(newParent, free, isFolder), Unchanged = false };
                    break;
                default:
                    throw StorageException.AlreadyExists(newParent, newName);
            }
        }

        return await CopyResolvedAsync(session, plan, progress: null, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeleteAsync(ItemId item, DeleteOptions? options, CancellationToken cancellationToken)
    {
        SwiftPaths.Validate(item, nameof(item));
        SwiftSession session = RequireSession();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= DeleteOptions.Default;
        if (SwiftPaths.IsRoot(item))
        {
            throw StorageException.AccessDenied("deleting the root folder", item);
        }

        if (options.Mode == DeleteMode.Trash)
        {
            throw StorageException.NotSupported("moving items to a trash");
        }

        string name = SwiftPaths.ToName(item);
        if (!SwiftPaths.IsFolder(item))
        {
            ObjectHead? head = await HeadAsync(session, name, item, cancellationToken).ConfigureAwait(false);
            if (head is null || head.IsDirectoryMarker)
            {
                return;
            }

            CheckVersion(item, head, options.IfVersion);
            SwiftLog.Request(_logger, "Delete", name);
            if (head.IsLargeObject)
            {
                await DeleteLargeObjectAsync(session, head, item, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await DeleteObjectAsync(session, new ObjectRef(session.Container, name), item, cancellationToken).ConfigureAwait(false);
            }

            await KeepFolderAsync(session, SwiftPaths.ParentOf(item), cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!options.Recursive && await HasChildrenAsync(session, item, cancellationToken).ConfigureAwait(false))
        {
            throw StorageException.NotEmpty(item);
        }

        await DeleteTreeAsync(session, item, deleted: null, cancellationToken).ConfigureAwait(false);
        await KeepFolderAsync(session, SwiftPaths.ParentOf(item), cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------------------------------------------
    // Planning

    /// <summary>A checked copy or move: source, destination and what the destination replaces.</summary>
    /// <param name="Source">The source item.</param>
    /// <param name="Destination">The handle the item gets.</param>
    /// <param name="SourceHead">For a file: its state.</param>
    /// <param name="Replaced">For a file replacing another file: the state of the file it replaces.</param>
    /// <param name="Unchanged">Source and destination are the same.</param>
    internal sealed record TransferPlan(StorageItem Source, ItemId Destination, ObjectHead? SourceHead, ObjectHead? Replaced, bool Unchanged);

    /// <summary>
    /// Checks a copy or move and resolves its destination: source and destination folder exist, the
    /// destination is not inside the source, the name is valid, and the conflict rule is applied.
    /// </summary>
    internal async Task<TransferPlan> PlanTransferAsync(
        SwiftSession session,
        ItemId item,
        ItemId newParent,
        string newName,
        ConflictPolicy conflict,
        string? ifVersion,
        CancellationToken cancellationToken)
    {
        if (SwiftPaths.IsRoot(item))
        {
            throw StorageException.AccessDenied("moving or copying the root folder", item);
        }

        if (!SwiftPaths.IsFolder(newParent))
        {
            throw StorageException.WrongItemType(newParent, ItemKind.Folder);
        }

        bool isFolder = SwiftPaths.IsFolder(item);
        session.CheckNewName(newParent, newName, isFolder);
        ItemId destination = SwiftPaths.Child(newParent, newName, isFolder);
        if (isFolder && SwiftPaths.IsSelfOrBelow(item, newParent))
        {
            throw StorageException.Conflict(item, "a folder cannot be moved or copied into itself");
        }

        ObjectHead? head = null;
        StorageItem source;
        if (isFolder)
        {
            source = await ProbeFolderAsync(session, item, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        }
        else
        {
            head = await HeadAsync(session, SwiftPaths.ToName(item), item, cancellationToken).ConfigureAwait(false);
            if (head is null || head.IsDirectoryMarker)
            {
                throw StorageException.NotFound(item);
            }

            CheckVersion(item, head, ifVersion);
            source = head.ToItem(item);
        }

        if (destination == item)
        {
            return new TransferPlan(source, destination, head, null, Unchanged: true);
        }

        ItemId folderThereId = SwiftPaths.Child(newParent, newName, isFolder: true);
        ItemId fileThereId = SwiftPaths.Child(newParent, newName, isFolder: false);
        Task<bool> parentExists = FolderExistsAsync(session, newParent, cancellationToken);
        Task<StorageItem?> folderThere = ProbePrefixAsync(session, folderThereId, cancellationToken);
        Task<ObjectHead?> fileThere = HeadAsync(session, SwiftPaths.ToName(fileThereId), fileThereId, cancellationToken);
        await Task.WhenAll(parentExists, folderThere, fileThere).ConfigureAwait(false);
        if (!await parentExists.ConfigureAwait(false))
        {
            throw StorageException.NotFound(newParent);
        }

        ObjectHead? replaced = await fileThere.ConfigureAwait(false);
        bool folderTaken = (await folderThere.ConfigureAwait(false) is not null || replaced is { IsDirectoryMarker: true }) && folderThereId != item;
        if (replaced is { IsDirectoryMarker: true } || fileThereId == item)
        {
            replaced = null;
        }

        if (folderTaken || replaced is not null)
        {
            switch (conflict)
            {
                case ConflictPolicy.Fail:
                    throw StorageException.AlreadyExists(newParent, newName);

                case ConflictPolicy.Rename:
                    string free = await FindFreeNameAsync(session, newParent, newName, isFolder, cancellationToken).ConfigureAwait(false);
                    return new TransferPlan(source, SwiftPaths.Child(newParent, free, isFolder), head, null, Unchanged: false);

                default:
                    if (isFolder || folderTaken)
                    {
                        // Replacing a folder, or replacing something with a folder, is not a replace.
                        throw StorageException.WrongItemType(folderTaken ? folderThereId : item, isFolder ? ItemKind.File : ItemKind.Folder);
                    }

                    break;
            }
        }

        return new TransferPlan(source, destination, head, replaced, Unchanged: false);
    }

    // ------------------------------------------------------------------------------------------------------
    // Execution

    /// <summary>Counts what a tree operation did, for bulk progress.</summary>
    internal sealed class TreeProgress
    {
        private long _items;
        private long _bytes;

        public TreeProgress(Action<long, long>? onChange) => OnChange = onChange;

        public Action<long, long>? OnChange { get; }

        public void Add(long items, long bytes)
        {
            long totalItems = Interlocked.Add(ref _items, items);
            long totalBytes = Interlocked.Add(ref _bytes, bytes);
            OnChange?.Invoke(totalItems, totalBytes);
        }
    }

    /// <summary>
    /// Moves a planned item: a file by copying its object (a large object's manifest only, so that the segments
    /// stay shared) and deleting the source object; a folder object by object, then its markers.
    /// </summary>
    internal async Task<StorageItem> MoveResolvedAsync(SwiftSession session, TransferPlan plan, TreeProgress? progress, CancellationToken cancellationToken)
    {
        ItemId item = plan.Source.Id;
        ItemId destination = plan.Destination;
        string sourceName = SwiftPaths.ToName(item);
        string destinationName = SwiftPaths.ToName(destination);
        SwiftLog.Request(_logger, "Move", sourceName + " -> " + destinationName);
        if (!SwiftPaths.IsFolder(item))
        {
            IReadOnlyList<ObjectRef>? replaced = await CaptureSegmentsAsync(session, plan.Replaced, cancellationToken).ConfigureAwait(false);
            await CopyObjectAsync(
                session,
                new ObjectRef(session.Container, sourceName),
                new ObjectRef(session.Container, destinationName),
                manifestOnly: true,
                item,
                cancellationToken).ConfigureAwait(false);
            await DeleteObjectAsync(session, new ObjectRef(session.Container, sourceName), item, cancellationToken).ConfigureAwait(false);
            await ReleaseSegmentsAsync(session, replaced, keep: null).ConfigureAwait(false);
            progress?.Add(1, plan.Source.Size ?? 0);
            await KeepFolderAsync(session, SwiftPaths.ParentOf(item), cancellationToken).ConfigureAwait(false);
            return Relocated(plan.Source, destination);
        }

        List<SwiftObjectEntry> objects = await CollectTreeAsync(session, item, cancellationToken).ConfigureAwait(false);
        ObjectHead? legacy = await LegacyMarkerAsync(session, item, cancellationToken).ConfigureAwait(false);
        var copied = new ConcurrentBag<ObjectRef>();
        await Parallel.ForEachAsync(
            objects,
            new ParallelOptions { MaxDegreeOfParallelism = SwiftConstants.TreeParallelism, CancellationToken = cancellationToken },
            async (entry, token) =>
            {
                string target = destinationName + entry.Name![sourceName.Length..];
                await CopyObjectAsync(session, new ObjectRef(session.Container, entry.Name), new ObjectRef(session.Container, target), manifestOnly: true, item, token)
                    .ConfigureAwait(false);
                copied.Add(new ObjectRef(session.Container, entry.Name));
                progress?.Add(1, entry.Bytes ?? 0);
            }).ConfigureAwait(false);

        if (legacy is not null)
        {
            await PutMarkerAsync(session, destination, legacy.KeptModified, cancellationToken).ConfigureAwait(false);
            copied.Add(new ObjectRef(session.Container, legacy.Name));
        }

        await DeleteObjectsAsync(session, [.. copied], null, cancellationToken).ConfigureAwait(false);
        await KeepFolderAsync(session, SwiftPaths.ParentOf(item), cancellationToken).ConfigureAwait(false);
        return plan.Source with
        {
            Id = destination,
            ParentId = SwiftPaths.ParentOf(destination),
            Name = SwiftPaths.NameOf(destination),
            Flags = plan.Source.Flags & ~ItemFlags.Implicit,
        };
    }

    /// <summary>
    /// Copies a planned item on the server: a file in one copy request up to the object limit, a larger
    /// static large object segment by segment; a folder object by object.
    /// </summary>
    internal async Task<StorageItem> CopyResolvedAsync(SwiftSession session, TransferPlan plan, TreeProgress? progress, CancellationToken cancellationToken)
    {
        ItemId item = plan.Source.Id;
        ItemId destination = plan.Destination;
        string sourceName = SwiftPaths.ToName(item);
        string destinationName = SwiftPaths.ToName(destination);
        SwiftLog.Request(_logger, "Copy", sourceName + " -> " + destinationName);
        if (!SwiftPaths.IsFolder(item))
        {
            ObjectHead head = plan.SourceHead ?? await HeadAsync(session, sourceName, item, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
            IReadOnlyList<ObjectRef>? replaced = await CaptureSegmentsAsync(session, plan.Replaced, cancellationToken).ConfigureAwait(false);
            string? etag = await CopyContentAsync(session, head, destination, cancellationToken).ConfigureAwait(false);
            await ReleaseSegmentsAsync(session, replaced, keep: null).ConfigureAwait(false);
            progress?.Add(1, head.Length);
            StorageItem copy = Relocated(plan.Source, destination);
            bool large = head.Length > session.Info.MaxFileSize;
            return copy with
            {
                Version = etag ?? copy.Version,
                ContentVersion = etag ?? copy.ContentVersion,
                Hashes = !large && SwiftPaths.Md5FromETag(etag) is { } md5 ? [md5] : large ? [] : copy.Hashes,
            };
        }

        List<SwiftObjectEntry> objects = await CollectTreeAsync(session, item, cancellationToken).ConfigureAwait(false);
        ObjectHead? legacy = await LegacyMarkerAsync(session, item, cancellationToken).ConfigureAwait(false);
        await Parallel.ForEachAsync(
            objects,
            new ParallelOptions { MaxDegreeOfParallelism = SwiftConstants.TreeParallelism, CancellationToken = cancellationToken },
            async (entry, token) =>
            {
                ItemId target = SwiftPaths.FromName(destinationName + entry.Name![sourceName.Length..], isFolder: false);
                (_, long? swiftBytes) = SwiftMetadata.SplitContentType(entry.ContentType);
                long size = swiftBytes ?? entry.Bytes ?? 0;
                if (size > session.Info.MaxFileSize)
                {
                    ObjectHead head = await HeadAsync(session, entry.Name, null, token).ConfigureAwait(false) ?? throw StorageException.NotFound(SwiftPaths.FromName(entry.Name, false));
                    await CopyContentAsync(session, head, target, token).ConfigureAwait(false);
                }
                else
                {
                    await CopyObjectAsync(session, new ObjectRef(session.Container, entry.Name), new ObjectRef(session.Container, SwiftPaths.ToName(target)), manifestOnly: false, item, token)
                        .ConfigureAwait(false);
                }

                progress?.Add(1, size);
            }).ConfigureAwait(false);

        if (legacy is not null || objects.Count == 0 || !objects.Exists(entry => string.Equals(entry.Name, sourceName, StringComparison.Ordinal)))
        {
            // The copy gets a marker of its own where the source has none (or one of the older form).
            await PutMarkerAsync(session, destination, legacy?.KeptModified, cancellationToken).ConfigureAwait(false);
        }

        return StorageItem.Folder(destination, SwiftPaths.NameOf(destination), SwiftPaths.ParentOf(destination), Now());
    }

    /// <summary>Copies the content of one object: one copy request up to the object limit, segment by segment above it.</summary>
    private async Task<string?> CopyContentAsync(SwiftSession session, ObjectHead head, ItemId destination, CancellationToken cancellationToken)
    {
        if (head.Length <= session.Info.MaxFileSize)
        {
            return await CopyObjectAsync(
                session,
                new ObjectRef(session.Container, head.Name),
                new ObjectRef(session.Container, SwiftPaths.ToName(destination)),
                manifestOnly: false,
                destination,
                cancellationToken).ConfigureAwait(false);
        }

        if (!head.StaticLargeObject)
        {
            throw StorageException.TooLarge(head.Length, session.Info.MaxFileSize);
        }

        return await CopyLargeObjectAsync(session, head, destination, cancellationToken).ConfigureAwait(false);
    }

    private static StorageItem Relocated(StorageItem source, ItemId destination) => source with
    {
        Id = destination,
        ParentId = SwiftPaths.ParentOf(destination),
        Name = SwiftPaths.NameOf(destination),
    };

    // ------------------------------------------------------------------------------------------------------
    // Trees

    /// <summary>Every object below a folder's prefix (its marker included), in name order.</summary>
    internal async Task<List<SwiftObjectEntry>> CollectTreeAsync(SwiftSession session, ItemId folder, CancellationToken cancellationToken)
    {
        var objects = new List<SwiftObjectEntry>();
        await foreach (SwiftObjectEntry entry in EnumerateObjectsAsync(session, session.Container, SwiftPaths.ToName(folder), folder, cancellationToken).ConfigureAwait(false))
        {
            objects.Add(entry);
        }

        return objects;
    }

    /// <summary>The folder marker of the older form (name without '/', folder content type) of a folder, when there is one.</summary>
    internal async Task<ObjectHead?> LegacyMarkerAsync(SwiftSession session, ItemId folder, CancellationToken cancellationToken)
    {
        string legacy = SwiftPaths.ToName(folder).TrimEnd('/');
        ObjectHead? head = await HeadAsync(session, legacy, folder, cancellationToken).ConfigureAwait(false);
        return head is { IsDirectoryMarker: true } ? head : null;
    }

    /// <summary>
    /// Deletes a folder with everything below it: plain objects in bulk, large objects with their segments,
    /// and the folder's markers of both forms. Reports the number of deleted objects.
    /// </summary>
    internal async Task DeleteTreeAsync(SwiftSession session, ItemId folder, Action<int>? deleted, CancellationToken cancellationToken)
    {
        List<SwiftObjectEntry> objects = await CollectTreeAsync(session, folder, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<ObjectHead> large = await FindLargeObjectsAsync(session, objects, cancellationToken).ConfigureAwait(false);
        var largeNames = new HashSet<string>(large.Select(head => head.Name), StringComparer.Ordinal);
        List<ObjectRef> plain = [.. objects.Where(entry => !largeNames.Contains(entry.Name!)).Select(entry => new ObjectRef(session.Container, entry.Name!))];
        ObjectHead? legacy = await LegacyMarkerAsync(session, folder, cancellationToken).ConfigureAwait(false);
        if (legacy is not null)
        {
            plain.Add(new ObjectRef(session.Container, legacy.Name));
        }

        foreach (ObjectHead head in large)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await DeleteLargeObjectAsync(session, head, null, cancellationToken).ConfigureAwait(false);
            deleted?.Invoke(1);
        }

        await DeleteObjectsAsync(session, plain, deleted, cancellationToken).ConfigureAwait(false);
    }
}
