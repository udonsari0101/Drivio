using System.Globalization;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Drivio.Core.Storage;
using Drivio.Providers.SugarSync.Http;
using Drivio.Providers.SugarSync.Xml;

namespace Drivio.Providers.SugarSync;

internal sealed partial class SugarSyncStorageProvider
{
    private const string TopLevelTokenPrefix = "top:";

    // ------------------------------------------------------------------------------------------ stat

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetItemAsync(ItemId id, CancellationToken cancellationToken)
    {
        Connection connection = Require();
        SugarSyncHandle handle = SugarSyncHandle.Parse(id);
        cancellationToken.ThrowIfCancellationRequested();
        return await FetchItemAsync(connection, handle, includeTrashed: false, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetChildAsync(ItemId folder, string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        Connection connection = Require();
        SugarSyncHandle handle = SugarSyncHandle.Parse(folder);
        cancellationToken.ThrowIfCancellationRequested();
        if (handle.IsFile)
        {
            return null;
        }

        try
        {
            IReadOnlyList<StorageItem> children = await ListAllChildrenAsync(connection, handle, cancellationToken).ConfigureAwait(false);
            if (!handle.IsRoot)
            {
                connection.Children.Store(handle.Path, children);
            }

            return PickByName(children, name);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public IAsyncEnumerable<ItemPage> ListChildrenAsync(ItemId folder, ListOptions? options, CancellationToken cancellationToken)
    {
        Connection connection = Require();
        SugarSyncHandle handle = SugarSyncHandle.Parse(folder);
        return ListChildrenCoreAsync(connection, handle, options ?? ListOptions.Default, cancellationToken);
    }

    private async IAsyncEnumerable<ItemPage> ListChildrenCoreAsync(
        Connection connection,
        SugarSyncHandle folder,
        ListOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        int pageSize = Math.Clamp(options.PageSize ?? SugarSyncConstants.MaxPageSize, 1, SugarSyncConstants.MaxPageSize);
        if (folder.IsRoot)
        {
            int index = 0;
            if (options.ContinuationToken is { } token
                && (!token.StartsWith(TopLevelTokenPrefix, StringComparison.Ordinal)
                    || !int.TryParse(token.AsSpan(TopLevelTokenPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out index)))
            {
                throw new StorageException(StorageErrorKind.Conflict, "The continuation token does not belong to this listing.") { ItemId = SugarSyncHandle.RootId };
            }

            TopLevel top = await ComposeTopLevelAsync(connection, cancellationToken).ConfigureAwait(false);
            if (index > top.Items.Count)
            {
                throw new StorageException(StorageErrorKind.Conflict, "The continuation token is no longer usable.") { ItemId = SugarSyncHandle.RootId };
            }

            do
            {
                int count = Math.Min(pageSize, top.Items.Count - index);
                StorageItem[] items = [.. top.Items.Skip(index).Take(count)];
                index += count;
                yield return new ItemPage(items, index < top.Items.Count ? TopLevelTokenPrefix + index.ToString(CultureInfo.InvariantCulture) : null);
            }
            while (index < top.Items.Count);

            yield break;
        }

        if (folder.IsFile)
        {
            throw StorageException.WrongItemType(folder.ToItemId(), ItemKind.Folder);
        }

        int start = 0;
        if (options.ContinuationToken is { } continuation
            && (!int.TryParse(continuation, NumberStyles.None, CultureInfo.InvariantCulture, out start) || start < 0))
        {
            throw new StorageException(StorageErrorKind.Conflict, "The continuation token does not belong to this listing.") { ItemId = folder.ToItemId() };
        }

        ItemId parent = folder.ToItemId();
        while (true)
        {
            SsPage page = await ReadPageAsync(connection, folder.Path + "/contents", start, pageSize, options.FoldersOnly, parent, cancellationToken).ConfigureAwait(false);
            var items = new List<StorageItem>(page.Entries.Count);
            foreach (SsEntry entry in page.Entries)
            {
                if (ToItem(connection, folder, entry) is { } item && (!options.FoldersOnly || item.IsFolder))
                {
                    items.Add(item);
                }
            }

            bool more = page.HasMore && page.End >= start && page.Entries.Count > 0;
            string? next = more ? (page.End + 1).ToString(CultureInfo.InvariantCulture) : null;
            yield return new ItemPage(items, next);
            if (next is null)
            {
                yield break;
            }

            start = page.End + 1;
        }
    }

    // ------------------------------------------------------------------------------------------ create folder

    /// <inheritdoc />
    public async Task<StorageItem> CreateFolderAsync(ItemId parent, string name, CancellationToken cancellationToken)
    {
        Connection connection = Require();
        SugarSyncHandle folder = SugarSyncHandle.Parse(parent);
        CheckName(name);
        cancellationToken.ThrowIfCancellationRequested();
        if (folder.IsFile)
        {
            throw StorageException.WrongItemType(parent, ItemKind.Folder);
        }

        if (folder.Mode == ShareMode.ReadOnly)
        {
            throw StorageException.ReadOnly("the folder belongs to a share that may only be read");
        }

        (_, IReadOnlyList<StorageItem> taken) = await FindTakenAsync(connection, folder, name, null, cancellationToken).ConfigureAwait(false);
        if (taken.Count > 0)
        {
            throw StorageException.AlreadyExists(parent, name);
        }

        const string Operation = "Creating a folder";
        bool top = folder.IsRoot;
        using HttpResponseMessage response = await connection.Client.SendAsync(
            new SugarSyncRequest
            {
                Method = HttpMethod.Post,
                Uri = connection.Endpoints.Resolve(top ? connection.SyncFoldersPath : folder.Path),
                Operation = Operation,
                Item = parent,
                ErrorContext = SugarSyncErrorContext.Name,
                ReadOnlyShare = folder.Mode == ShareMode.ReadOnly,
                Content = SugarSyncClient.Xml(top ? SugarSyncXml.CreateSyncFolder(name) : SugarSyncXml.CreateFolder(name)),
            },
            cancellationToken).ConfigureAwait(false);
        string path = connection.Client.CreatedPath(response, Operation);
        var handle = new SugarSyncHandle(path, folder.Mode);
        StorageItem created = SugarSyncMapper.Folder(name, handle, folder.ToItemId(), null, shareRoot: false);
        if (top)
        {
            connection.TopLevel = connection.TopLevel.WithOwn(path, created);
        }
        else
        {
            connection.Children.Added(folder.Path, created);
        }

        return created;
    }

    // ------------------------------------------------------------------------------------------ move

    /// <inheritdoc />
    public async Task<StorageItem> MoveAsync(ItemId item, ItemId newParent, string newName, MoveOptions? options, CancellationToken cancellationToken)
    {
        Connection connection = Require();
        SugarSyncHandle source = SugarSyncHandle.Parse(item);
        SugarSyncHandle target = SugarSyncHandle.Parse(newParent);
        CheckName(newName);
        options ??= MoveOptions.Default;
        cancellationToken.ThrowIfCancellationRequested();
        CheckChangeable(connection, source, "moved or renamed");
        if (target.IsFile)
        {
            throw StorageException.WrongItemType(newParent, ItemKind.Folder);
        }

        if (target.Mode == ShareMode.ReadOnly || source.Mode == ShareMode.ReadOnly)
        {
            throw StorageException.ReadOnly("the item or the destination belongs to a share that may only be read");
        }

        StorageItem current = await FetchItemAsync(connection, source, includeTrashed: false, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(item);
        bool sameParent = current.ParentId == newParent;
        if (sameParent && string.Equals(current.Name, newName, StringComparison.Ordinal))
        {
            return current;
        }

        if (target.IsRoot && !sameParent)
        {
            throw StorageException.AccessDenied("only sync folders live at the top level; items cannot be moved there", item);
        }

        if (source.IsFolder && !target.IsRoot && await IsSameOrBelowAsync(connection, target, source.Path, cancellationToken).ConfigureAwait(false))
        {
            throw StorageException.Conflict(item, "a folder cannot be moved into itself or below itself");
        }

        (IReadOnlyList<StorageItem> siblings, IReadOnlyList<StorageItem> taken) =
            await FindTakenAsync(connection, target, newName, source.Path, cancellationToken).ConfigureAwait(false);
        string name = newName;
        StorageItem? replaced = null;
        if (taken.Count > 0)
        {
            switch (options.Conflict)
            {
                case ConflictPolicy.Fail:
                    throw StorageException.AlreadyExists(newParent, newName);
                case ConflictPolicy.Rename:
                    name = SugarSyncMapper.FreeName(newName, siblings.Select(other => other.Name), newParent);
                    break;
                default:
                    replaced = PickNewest(taken);
                    if (replaced.IsFolder || current.IsFolder)
                    {
                        throw StorageException.WrongItemType(replaced.Id, current.Kind);
                    }

                    break;
            }
        }

        if (replaced is not null)
        {
            await DeleteResourceAsync(connection, SugarSyncHandle.Parse(replaced.Id), cancellationToken).ConfigureAwait(false);
        }

        const string Operation = "Moving an item";
        await connection.Client.SendAndCloseAsync(
            new SugarSyncRequest
            {
                Method = HttpMethod.Put,
                Uri = connection.Endpoints.Resolve(source.Path),
                Operation = Operation,
                Item = item,
                ErrorContext = SugarSyncErrorContext.Name,
                ReadOnlyShare = source.Mode == ShareMode.ReadOnly,
                Content = SugarSyncClient.Xml(SugarSyncXml.Move(source.IsFolder, name, sameParent ? null : connection.Address(target.Path))),
            },
            cancellationToken).ConfigureAwait(false);

        connection.Children.Removed(source.Path);
        var moved = new SugarSyncHandle(source.Path, sameParent ? source.Mode : target.Mode);
        StorageItem? result = await FetchItemAsync(connection, moved, includeTrashed: false, cancellationToken).ConfigureAwait(false);
        if (result is not null && !target.IsRoot)
        {
            connection.Children.Added(target.Path, result);
        }

        return result ?? throw StorageException.NotFound(item);
    }

    // ------------------------------------------------------------------------------------------ copy

    /// <inheritdoc />
    public async Task<StorageItem> CopyAsync(ItemId item, ItemId newParent, string newName, CopyOptions? options, CancellationToken cancellationToken)
    {
        Connection connection = Require();
        SugarSyncHandle source = SugarSyncHandle.Parse(item);
        SugarSyncHandle target = SugarSyncHandle.Parse(newParent);
        CheckName(newName);
        options ??= CopyOptions.Default;
        cancellationToken.ThrowIfCancellationRequested();
        if (source.IsFolder)
        {
            throw StorageException.NotSupported("copying a folder on the server");
        }

        if (target.IsFile)
        {
            throw StorageException.WrongItemType(newParent, ItemKind.Folder);
        }

        if (target.IsRoot)
        {
            throw StorageException.AccessDenied("files cannot be stored at the top level", newParent);
        }

        if (target.Mode == ShareMode.ReadOnly)
        {
            throw StorageException.ReadOnly("the destination belongs to a share that may only be read");
        }

        (IReadOnlyList<StorageItem> siblings, IReadOnlyList<StorageItem> taken) =
            await FindTakenAsync(connection, target, newName, null, cancellationToken).ConfigureAwait(false);
        string name = newName;
        StorageItem? replaced = null;
        if (taken.Count > 0)
        {
            switch (options.Conflict)
            {
                case ConflictPolicy.Fail:
                    throw StorageException.AlreadyExists(newParent, newName);
                case ConflictPolicy.Rename:
                    name = SugarSyncMapper.FreeName(newName, siblings.Select(other => other.Name), newParent);
                    break;
                default:
                    replaced = PickNewest(taken);
                    if (replaced.IsFolder)
                    {
                        throw StorageException.WrongItemType(replaced.Id, ItemKind.File);
                    }

                    if (SugarSyncHandle.Parse(replaced.Id).Path == source.Path)
                    {
                        // Copying a file onto itself changes nothing.
                        return replaced;
                    }

                    break;
            }
        }

        StorageItem copy;
        if (options.SourceRevisionId is { } revision)
        {
            copy = await _revisions.CopyRevisionAsync(connection, source, revision, target, name, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            const string Operation = "Copying a file";
            using HttpResponseMessage response = await connection.Client.SendAsync(
                new SugarSyncRequest
                {
                    Method = HttpMethod.Post,
                    Uri = connection.Endpoints.Resolve(target.Path),
                    Operation = Operation,
                    Item = item,
                    ErrorContext = SugarSyncErrorContext.Name,
                    ReadOnlyShare = target.Mode == ShareMode.ReadOnly,
                    Content = SugarSyncClient.Xml(SugarSyncXml.CopyFile(connection.Address(source.Path), name)),
                },
                cancellationToken).ConfigureAwait(false);
            var created = new SugarSyncHandle(connection.Client.CreatedPath(response, Operation), target.Mode);
            copy = await FetchItemAsync(connection, created, includeTrashed: false, cancellationToken).ConfigureAwait(false)
                ?? throw new StorageException(StorageErrorKind.Transient, "The copy was made but cannot be read yet.") { ItemId = created.ToItemId() };
        }

        if (replaced is not null)
        {
            await DeleteResourceAsync(connection, SugarSyncHandle.Parse(replaced.Id), cancellationToken).ConfigureAwait(false);
        }

        connection.Children.Added(target.Path, copy);
        return copy;
    }

    // ------------------------------------------------------------------------------------------ delete

    /// <inheritdoc />
    public async Task DeleteAsync(ItemId item, DeleteOptions? options, CancellationToken cancellationToken)
    {
        Connection connection = Require();
        SugarSyncHandle handle = SugarSyncHandle.Parse(item);
        options ??= DeleteOptions.Default;
        cancellationToken.ThrowIfCancellationRequested();
        CheckChangeable(connection, handle, "deleted");
        if (handle.Mode == ShareMode.ReadOnly)
        {
            throw StorageException.ReadOnly("the item belongs to a share that may only be read");
        }

        if (handle.IsFolder && !options.Recursive)
        {
            SsPage first;
            try
            {
                first = await ReadPageAsync(connection, handle.Path + "/contents", 0, 1, foldersOnly: false, item, cancellationToken).ConfigureAwait(false);
            }
            catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
            {
                return;
            }

            if (first.Entries.Count > 0)
            {
                throw StorageException.NotEmpty(item);
            }
        }

        if (options.Mode == DeleteMode.Trash)
        {
            await MoveToTrashAsync(connection, handle, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (handle.IsFolder)
        {
            int removed = await DeleteTreeAsync(connection, handle, cancellationToken).ConfigureAwait(false);
            if (removed > 0)
            {
                SugarSyncLog.TreeDeleted(_logger, removed);
            }
        }

        await DeleteResourceAsync(connection, handle, cancellationToken).ConfigureAwait(false);
        if (connection.TopLevel.Own.Contains(handle.Path))
        {
            connection.TopLevel = connection.TopLevel.Without(handle.Path);
        }
    }

    /// <summary>Moves an item into the "Deleted Files" folder, where it can be recovered; an item already there stays.</summary>
    internal async Task MoveToTrashAsync(Connection connection, SugarSyncHandle handle, CancellationToken cancellationToken)
    {
        string deleted = connection.DeletedPath
            ?? throw StorageException.NotSupported("deleting into the trash: the account names no Deleted Files folder");
        StorageItem? current = await FetchItemAsync(connection, handle, includeTrashed: true, cancellationToken).ConfigureAwait(false);
        if (current is null || current.ParentId == new SugarSyncHandle(deleted, handle.Mode).ToItemId() || current.ParentId == new SugarSyncHandle(deleted, ShareMode.Own).ToItemId())
        {
            return;
        }

        const string Operation = "Moving an item to the Deleted Files folder";
        await connection.Client.SendAndCloseAsync(
            new SugarSyncRequest
            {
                Method = HttpMethod.Put,
                Uri = connection.Endpoints.Resolve(handle.Path),
                Operation = Operation,
                Item = handle.ToItemId(),
                ReadOnlyShare = handle.Mode == ShareMode.ReadOnly,
                Accept = [404],
                Content = SugarSyncClient.Xml(SugarSyncXml.Reparent(handle.IsFolder, connection.Address(deleted))),
            },
            cancellationToken).ConfigureAwait(false);
        connection.Children.Removed(handle.Path);
        if (connection.TopLevel.Own.Contains(handle.Path))
        {
            connection.TopLevel = connection.TopLevel.Without(handle.Path);
        }
    }

    /// <summary>
    /// Deletes everything below a folder for good, from the bottom up: the service deletes a folder without
    /// its content. Returns the number of items removed.
    /// </summary>
    internal async Task<int> DeleteTreeAsync(Connection connection, SugarSyncHandle folder, CancellationToken cancellationToken)
    {
        var children = new List<SugarSyncHandle>();
        try
        {
            await foreach (SsEntry entry in ListEntriesAsync(connection, folder.Path + "/contents", foldersOnly: false, folder.ToItemId(), cancellationToken).ConfigureAwait(false))
            {
                if (connection.Endpoints.ToPath(entry.File?.Ref ?? entry.Collection?.Ref) is { } path)
                {
                    children.Add(folder.WithPath(path));
                }
            }
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            return 0;
        }

        int removed = 0;
        foreach (SugarSyncHandle child in children.Where(child => child.IsFolder))
        {
            removed += await DeleteTreeAsync(connection, child, cancellationToken).ConfigureAwait(false);
            await DeleteResourceAsync(connection, child, cancellationToken).ConfigureAwait(false);
            removed++;
        }

        SugarSyncHandle[] files = [.. children.Where(child => child.IsFile)];
        await Parallel.ForEachAsync(
            files,
            new ParallelOptions { MaxDegreeOfParallelism = SugarSyncConstants.MaxConcurrency, CancellationToken = cancellationToken },
            async (file, token) => await DeleteResourceAsync(connection, file, token).ConfigureAwait(false)).ConfigureAwait(false);
        return removed + files.Length;
    }

    /// <summary>Deletes one resource for good; one that is gone already counts as deleted.</summary>
    internal static async Task DeleteResourceAsync(Connection connection, SugarSyncHandle handle, CancellationToken cancellationToken)
    {
        await connection.Client.SendAndCloseAsync(
            new SugarSyncRequest
            {
                Method = HttpMethod.Delete,
                Uri = connection.Endpoints.Resolve(handle.Path),
                Operation = handle.IsFile ? "Deleting a file" : "Deleting a folder",
                Item = handle.ToItemId(),
                ReadOnlyShare = handle.Mode == ShareMode.ReadOnly,
                Accept = [404],
            },
            cancellationToken).ConfigureAwait(false);
        connection.Children.Removed(handle.Path);
    }

    // ------------------------------------------------------------------------------------------ times

    /// <inheritdoc />
    public async Task<StorageItem> SetTimesAsync(ItemId item, DateTimeOffset? modifiedUtc, DateTimeOffset? createdUtc, CancellationToken cancellationToken)
    {
        Connection connection = Require();
        SugarSyncHandle handle = SugarSyncHandle.Parse(item);
        cancellationToken.ThrowIfCancellationRequested();
        if (modifiedUtc is not { } modified || handle.IsFolder)
        {
            throw StorageException.NotSupported(handle.IsFolder ? "setting the times of a folder" : "setting the creation time");
        }

        if (handle.Mode == ShareMode.ReadOnly)
        {
            throw StorageException.ReadOnly("the file belongs to a share that may only be read");
        }

        await connection.Client.SendAndCloseAsync(
            new SugarSyncRequest
            {
                Method = HttpMethod.Put,
                Uri = connection.Endpoints.Resolve(handle.Path),
                Operation = "Setting the modification time of a file",
                Item = item,
                Content = SugarSyncClient.Xml(SugarSyncXml.LastModified(modified)),
            },
            cancellationToken).ConfigureAwait(false);

        StorageItem result = await FetchItemAsync(connection, handle, includeTrashed: false, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(item);
        if (result.ModifiedUtc is not { } reported || (reported - modified).Duration() >= TimeSpan.FromSeconds(1))
        {
            WarnModifiedTimeNotApplied();
        }

        return result;
    }

    // ------------------------------------------------------------------------------------------ helpers

    /// <summary>
    /// Reads an item; <c>null</c> when it does not exist, or when it lies in the "Deleted Files" folder and
    /// <paramref name="includeTrashed"/> is not set.
    /// </summary>
    internal async Task<StorageItem?> FetchItemAsync(Connection connection, SugarSyncHandle handle, bool includeTrashed, CancellationToken cancellationToken)
    {
        if (handle.IsRoot)
        {
            return RootItem;
        }

        string operation = handle.IsFile ? "Reading a file" : "Reading a folder";
        using HttpResponseMessage response = await connection.Client.SendAsync(
            new SugarSyncRequest
            {
                Method = HttpMethod.Get,
                Uri = connection.Endpoints.Resolve(handle.Path),
                Operation = operation,
                Item = handle.ToItemId(),
                Accept = [404],
            },
            cancellationToken).ConfigureAwait(false);
        if ((int)response.StatusCode == 404)
        {
            return null;
        }

        XDocument document = await SugarSyncClient.ReadXmlAsync(response, operation, cancellationToken).ConfigureAwait(false);
        if (handle.IsFile)
        {
            SsFile file = SugarSyncXml.ReadFile(document, operation);
            string? parent = connection.Endpoints.ToPath(file.Parent);
            if (!includeTrashed && IsTrashFolder(connection, parent))
            {
                return null;
            }

            return SugarSyncMapper.File(file, handle, ParentOf(connection, handle, parent));
        }

        SsCollection folder = SugarSyncXml.ReadFolder(document, operation);
        string? folderParent = connection.Endpoints.ToPath(folder.Parent);
        if (!includeTrashed && IsTrashFolder(connection, folderParent))
        {
            return null;
        }

        bool shareRoot = connection.TopLevel.Shares.ContainsKey(handle.Path);
        return SugarSyncMapper.Folder(folder.Name, handle, ParentOf(connection, handle, folderParent), folder.TimeCreated, shareRoot);
    }

    /// <summary>Reads the folder resource.</summary>
    internal static async Task<SsCollection> ReadFolderAsync(Connection connection, SugarSyncHandle handle, CancellationToken cancellationToken)
    {
        const string Operation = "Reading a folder";
        XDocument document = await connection.Client.GetXmlAsync(
            new SugarSyncRequest { Method = HttpMethod.Get, Uri = connection.Endpoints.Resolve(handle.Path), Operation = Operation, Item = handle.ToItemId() },
            cancellationToken).ConfigureAwait(false);
        return SugarSyncXml.ReadFolder(document, Operation);
    }

    /// <summary>Every child of a folder (or of the top level), following all pages.</summary>
    internal async Task<IReadOnlyList<StorageItem>> ListAllChildrenAsync(Connection connection, SugarSyncHandle folder, CancellationToken cancellationToken)
    {
        if (folder.IsRoot)
        {
            return (await ComposeTopLevelAsync(connection, cancellationToken).ConfigureAwait(false)).Items;
        }

        var items = new List<StorageItem>();
        await foreach (SsEntry entry in ListEntriesAsync(connection, folder.Path + "/contents", foldersOnly: false, folder.ToItemId(), cancellationToken).ConfigureAwait(false))
        {
            if (ToItem(connection, folder, entry) is { } item)
            {
                items.Add(item);
            }
        }

        return items;
    }

    /// <summary>
    /// The children of a folder and those whose name matches <paramref name="name"/> without regard to case
    /// (other than the item at <paramref name="excludePath"/>), for a write decision. The children come from the
    /// short-lived copy when one exists; a match found there is checked against a fresh listing, so that a name
    /// is never reported taken because the copy was old.
    /// </summary>
    internal async Task<(IReadOnlyList<StorageItem> Siblings, IReadOnlyList<StorageItem> Taken)> FindTakenAsync(
        Connection connection,
        SugarSyncHandle folder,
        string name,
        string? excludePath,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<StorageItem>? cached = folder.IsRoot ? null : connection.Children.TryGet(folder.Path);
        IReadOnlyList<StorageItem> siblings = cached ?? await ListAllChildrenAsync(connection, folder, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<StorageItem> taken = Matching(siblings);
        if (taken.Count > 0 && cached is not null)
        {
            siblings = await ListAllChildrenAsync(connection, folder, cancellationToken).ConfigureAwait(false);
            taken = Matching(siblings);
        }

        if (!folder.IsRoot && (cached is null || taken.Count > 0))
        {
            connection.Children.Store(folder.Path, siblings);
        }

        return (siblings, taken);

        IReadOnlyList<StorageItem> Matching(IReadOnlyList<StorageItem> items) =>
            [.. FindByName(items, name).Where(other => excludePath is null || SugarSyncHandle.Parse(other.Id).Path != excludePath)];
    }

    /// <summary>The item of a listing entry; <c>null</c> for an entry without a usable address.</summary>
    internal static StorageItem? ToItem(Connection connection, SugarSyncHandle folder, SsEntry entry)
    {
        if (entry.File is { } file)
        {
            return connection.Endpoints.ToPath(file.Ref) is { } path && path.StartsWith("/file/", StringComparison.Ordinal)
                ? SugarSyncMapper.File(file, folder.WithPath(path), folder.ToItemId())
                : null;
        }

        if (entry.Collection is { } collection && connection.Endpoints.ToPath(collection.Ref) is { } folderPath && !folderPath.StartsWith("/file/", StringComparison.Ordinal))
        {
            return SugarSyncMapper.Folder(collection.Name, folder.WithPath(folderPath), folder.ToItemId(), collection.TimeCreated, shareRoot: false);
        }

        return null;
    }

    /// <summary>The children whose name matches without regard to case.</summary>
    internal static IReadOnlyList<StorageItem> FindByName(IReadOnlyList<StorageItem> children, string name) =>
        [.. children.Where(child => string.Equals(child.Name, name, StringComparison.OrdinalIgnoreCase))];

    /// <summary>One child of the name, deterministically: the exact spelling first, then the most recently modified.</summary>
    internal static StorageItem? PickByName(IReadOnlyList<StorageItem> children, string name)
    {
        IReadOnlyList<StorageItem> matches = FindByName(children, name);
        if (matches.Count == 0)
        {
            return null;
        }

        IReadOnlyList<StorageItem> exact = [.. matches.Where(child => string.Equals(child.Name, name, StringComparison.Ordinal))];
        return PickNewest(exact.Count > 0 ? exact : matches);
    }

    private static StorageItem PickNewest(IReadOnlyList<StorageItem> candidates)
    {
        StorageItem best = candidates[0];
        foreach (StorageItem candidate in candidates)
        {
            if ((candidate.ModifiedUtc ?? DateTimeOffset.MinValue) > (best.ModifiedUtc ?? DateTimeOffset.MinValue))
            {
                best = candidate;
            }
        }

        return best;
    }

    /// <summary>
    /// The parent handle of an item: the top level for the top-level folders and the received shares (and for
    /// any item whose parent is not a folder - a workspace or the account), the parent folder otherwise.
    /// </summary>
    internal static ItemId ParentOf(Connection connection, SugarSyncHandle handle, string? parentPath)
    {
        TopLevel top = connection.TopLevel;
        if (top.Shares.ContainsKey(handle.Path) || top.Own.Contains(handle.Path)
            || parentPath is null || !parentPath.StartsWith("/folder/", StringComparison.Ordinal))
        {
            return SugarSyncHandle.RootId;
        }

        return handle.WithPath(parentPath).ToItemId();
    }

    private static bool IsTrashFolder(Connection connection, string? path) =>
        path is not null && string.Equals(path, connection.DeletedPath, StringComparison.Ordinal);

    /// <summary>Whether <paramref name="folder"/> is the item at <paramref name="itemPath"/> or lies below it.</summary>
    private async Task<bool> IsSameOrBelowAsync(Connection connection, SugarSyncHandle folder, string itemPath, CancellationToken cancellationToken)
    {
        string? current = folder.Path;
        for (int depth = 0; current is not null && depth < SugarSyncConstants.MaxAncestorDepth; depth++)
        {
            if (string.Equals(current, itemPath, StringComparison.Ordinal))
            {
                return true;
            }

            TopLevel top = connection.TopLevel;
            if (top.Own.Contains(current) || top.Shares.ContainsKey(current))
            {
                return false;
            }

            SsCollection info;
            try
            {
                info = await ReadFolderAsync(connection, folder.WithPath(current), cancellationToken).ConfigureAwait(false);
            }
            catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
            {
                return false;
            }

            string? parent = connection.Endpoints.ToPath(info.Parent);
            current = parent is not null && parent.StartsWith("/folder/", StringComparison.Ordinal) ? parent : null;
        }

        return false;
    }

    /// <summary>Refuses changes to the top level, the trash folder and the folders of received shares.</summary>
    private static void CheckChangeable(Connection connection, SugarSyncHandle handle, string what)
    {
        if (handle.IsRoot)
        {
            throw StorageException.AccessDenied($"the top level cannot be {what}", handle.ToItemId());
        }

        if (string.Equals(handle.Path, connection.DeletedPath, StringComparison.Ordinal))
        {
            throw StorageException.AccessDenied($"the Deleted Files folder cannot be {what}", handle.ToItemId());
        }

        if (connection.TopLevel.Shares.ContainsKey(handle.Path))
        {
            throw StorageException.AccessDenied($"the folder of a received share cannot be {what}", handle.ToItemId());
        }
    }

    /// <summary>Checks a new name against the naming rules.</summary>
    /// <exception cref="ArgumentException">The name is empty.</exception>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidName"/>.</exception>
    internal static void CheckName(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        NameProblem problem = Names.Check(name);
        if (problem != NameProblem.None)
        {
            throw StorageException.InvalidName(name, problem.ToString());
        }
    }
}
