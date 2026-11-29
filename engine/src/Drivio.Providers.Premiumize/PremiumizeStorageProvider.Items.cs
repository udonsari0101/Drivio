using System.Runtime.CompilerServices;
using Drivio.Core.Storage;
using Drivio.Providers.Premiumize.Api;

namespace Drivio.Providers.Premiumize;

internal sealed partial class PremiumizeStorageProvider
{
    /// <inheritdoc />
    public ValueTask<StorageItem> GetRootAsync(CancellationToken cancellationToken)
    {
        RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();

        // The root of the account cannot disappear.
        return ValueTask.FromResult(StorageItem.Folder(PremiumizeIds.Root, string.Empty));
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetItemAsync(ItemId id, CancellationToken cancellationToken)
    {
        PremiumizeConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        if (!PremiumizeIds.TryParse(id, out bool isFolder, out string native))
        {
            return null;
        }

        try
        {
            if (isFolder)
            {
                if (IsRoot(connection, native))
                {
                    return StorageItem.Folder(PremiumizeIds.Root, string.Empty);
                }

                PremiumizeFolder folder = await connection.Api.ListFolderAsync(native, breadcrumbs: false, cancellationToken).ConfigureAwait(false);
                return new StorageItem
                {
                    Id = PremiumizeIds.Folder(native),
                    ParentId = folder.ParentId is null ? null : FolderHandle(connection, folder.ParentId),
                    Name = folder.Name ?? string.Empty,
                    Kind = ItemKind.Folder,
                    ChildCount = folder.VisibleCount,
                };
            }

            PremiumizeEntry file = await connection.Api.GetItemAsync(native, cancellationToken).ConfigureAwait(false);
            return PremiumizeConstants.IsWorkFile(file.Name) ? null : file.ToItem(ParentOf(connection, file));
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetChildAsync(ItemId folder, string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        PremiumizeConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        if (!PremiumizeIds.TryParse(folder, out bool isFolder, out string folderId) || !isFolder || PremiumizeConstants.IsWorkFile(name))
        {
            return null;
        }

        PremiumizeFolder listed;
        try
        {
            listed = await connection.Api.ListFolderAsync(Normalize(connection, folderId), breadcrumbs: false, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            return null;
        }

        return listed.Find(name)?.ToItem(FolderHandle(connection, folderId));
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ItemPage> ListChildrenAsync(ItemId folder, ListOptions? options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        PremiumizeConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= ListOptions.Default;
        string folderId = FolderId(folder);
        if (options.ContinuationToken is not null)
        {
            // The service returns a folder in one answer; this provider never hands out continuation tokens.
            throw new StorageException(StorageErrorKind.Conflict, "The continuation token does not belong to this provider.") { ItemId = folder };
        }

        PremiumizeFolder listed = await connection.Api.ListFolderAsync(Normalize(connection, folderId), breadcrumbs: false, cancellationToken).ConfigureAwait(false);
        ItemId parent = FolderHandle(connection, folderId);
        int pageSize = Math.Clamp(options.PageSize ?? PremiumizeConstants.MaxListPageSize, 1, PremiumizeConstants.MaxListPageSize);
        var page = new List<StorageItem>(Math.Min(pageSize, listed.Entries.Count));
        bool any = false;
        foreach (PremiumizeEntry entry in listed.Entries)
        {
            if ((options.FoldersOnly && !entry.IsFolder) || PremiumizeConstants.IsWorkFile(entry.Name))
            {
                continue;
            }

            page.Add(entry.ToItem(parent));
            if (page.Count == pageSize)
            {
                any = true;
                yield return new ItemPage(page, null);
                cancellationToken.ThrowIfCancellationRequested();
                page = new List<StorageItem>(pageSize);
            }
        }

        if (page.Count > 0 || !any)
        {
            yield return new ItemPage(page, null);
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> CreateFolderAsync(ItemId parent, string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        PremiumizeConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        CheckName(name);
        string parentId = Normalize(connection, FolderId(parent));

        // The service's own rule for a taken name is not documented: the provider checks first.
        PremiumizeFolder listed = await connection.Api.ListFolderAsync(parentId, breadcrumbs: false, cancellationToken).ConfigureAwait(false);
        if (listed.Find(name) is not null)
        {
            throw StorageException.AlreadyExists(parent, name);
        }

        string id = await connection.Api.CreateFolderAsync(parentId, name, cancellationToken).ConfigureAwait(false);
        return StorageItem.Folder(PremiumizeIds.Folder(id), name, FolderHandle(connection, parentId));
    }

    /// <inheritdoc />
    public async Task<StorageItem> MoveAsync(ItemId item, ItemId newParent, string newName, MoveOptions? options, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(newName);
        PremiumizeConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        CheckName(newName);
        options ??= MoveOptions.Default;
        (bool isFolder, string id) = ParseId(item);
        string targetId = Normalize(connection, FolderId(newParent));
        if (isFolder && IsRoot(connection, id))
        {
            throw StorageException.AccessDenied("move the root folder", item);
        }

        // Where the item is now (the service's answers say it; the handle does not).
        string currentParentId;
        string currentName;
        PremiumizeEntry? file = null;
        if (isFolder)
        {
            PremiumizeFolder self = await connection.Api.ListFolderAsync(id, breadcrumbs: false, cancellationToken).ConfigureAwait(false);
            currentParentId = Normalize(connection, self.ParentId);
            currentName = self.Name ?? string.Empty;
        }
        else
        {
            file = await connection.Api.GetItemAsync(id, cancellationToken).ConfigureAwait(false);
            currentParentId = Normalize(connection, file.FolderId);
            currentName = file.Name;
        }

        PremiumizeFolder target;
        if (isFolder)
        {
            if (string.Equals(targetId, id, StringComparison.Ordinal))
            {
                throw StorageException.Conflict(item, "a folder cannot be moved into itself");
            }

            target = await connection.Api.ListFolderAsync(targetId, breadcrumbs: true, cancellationToken).ConfigureAwait(false);
            if (target.Breadcrumbs.Contains(id, StringComparer.Ordinal))
            {
                throw StorageException.Conflict(item, "a folder cannot be moved below itself");
            }
        }
        else
        {
            target = await connection.Api.ListFolderAsync(targetId, breadcrumbs: false, cancellationToken).ConfigureAwait(false);
        }

        bool sameParent = string.Equals(currentParentId, targetId, StringComparison.Ordinal);
        if (sameParent && string.Equals(currentName, newName, StringComparison.Ordinal))
        {
            return Moved(connection, isFolder, id, file, currentName, targetId);
        }

        string name = newName;
        PremiumizeEntry? replaced = null;
        if (target.Find(newName, except: id) is { } existing)
        {
            switch (options.Conflict)
            {
                case ConflictPolicy.Fail:
                    throw StorageException.AlreadyExists(newParent, newName);
                case ConflictPolicy.Rename:
                    name = target.FreeName(newName);
                    break;
                default:
                    if (existing.IsFolder || isFolder)
                    {
                        // Files replace files; nothing replaces a folder, and a folder replaces nothing.
                        throw StorageException.WrongItemType(PremiumizeIds.For(existing.IsFolder, existing.Id), ItemKind.File);
                    }

                    replaced = existing;
                    break;
            }
        }

        // A file that is replaced steps aside under a hidden name first, so that it is never lost if the move fails.
        string? asideName = null;
        if (replaced is not null)
        {
            asideName = PremiumizeConstants.NewReplacedName();
            await connection.Api.RenameAsync(false, replaced.Id, asideName, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await RelocateAsync(connection, isFolder, id, currentName, sameParent, target, replaced?.Id, targetId, name, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (replaced is not null && exception is StorageException or OperationCanceledException)
        {
            await RestoreReplacedAsync(connection, replaced.Id, replaced.Name).ConfigureAwait(false);
            throw;
        }

        if (replaced is not null)
        {
            await DeleteReplacedAsync(connection, replaced.Id).ConfigureAwait(false);
        }

        return Moved(connection, isFolder, id, file, name, targetId);
    }

    /// <summary>
    /// Puts an item into the target folder under its new name: a rename in place, or a paste (move) followed by
    /// a rename. The name the item carries while it travels must be free in the target; when it is not, the
    /// item travels under a hidden work name.
    /// </summary>
    private static async Task RelocateAsync(
        PremiumizeConnection connection,
        bool isFolder,
        string id,
        string currentName,
        bool sameParent,
        PremiumizeFolder target,
        string? replacedId,
        string targetId,
        string name,
        CancellationToken cancellationToken)
    {
        if (sameParent)
        {
            await connection.Api.RenameAsync(isFolder, id, name, cancellationToken).ConfigureAwait(false);
            return;
        }

        string pasteTarget = targetId.Length > 0 ? targetId : await RootIdAsync(connection, cancellationToken).ConfigureAwait(false);
        PremiumizeEntry? blocking = target.Find(currentName, except: id);
        bool travelsUnderOwnName = blocking is null
            || string.Equals(blocking.Id, replacedId, StringComparison.Ordinal);
        string travelName = currentName;
        if (!travelsUnderOwnName)
        {
            travelName = PremiumizeConstants.NewMovingName();
            await connection.Api.RenameAsync(isFolder, id, travelName, cancellationToken).ConfigureAwait(false);
        }

        await connection.Api.PasteAsync(pasteTarget, isFolder, id, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(travelName, name, StringComparison.Ordinal))
        {
            await connection.Api.RenameAsync(isFolder, id, name, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The root's own id, which <c>folder/paste</c> needs as its target; learned at connect or now.</summary>
    private static async Task<string> RootIdAsync(PremiumizeConnection connection, CancellationToken cancellationToken)
    {
        if (connection.RootId is { } known)
        {
            return known;
        }

        PremiumizeFolder root = await connection.Api.ListFolderAsync(string.Empty, breadcrumbs: false, cancellationToken).ConfigureAwait(false);
        if (!PremiumizeIds.IsValidId(root.FolderId))
        {
            throw new StorageException(StorageErrorKind.NotSupported, "Premiumize.me does not name the id of the root folder; items cannot be moved into it.");
        }

        connection.RootId = root.FolderId;
        return root.FolderId!;
    }

    private static StorageItem Moved(PremiumizeConnection connection, bool isFolder, string id, PremiumizeEntry? file, string name, string targetId) =>
        isFolder || file is null
            ? StorageItem.Folder(PremiumizeIds.Folder(id), name, FolderHandle(connection, targetId))
            : (file with { Name = name }).ToItem(FolderHandle(connection, targetId));

    /// <inheritdoc />
    public async Task DeleteAsync(ItemId item, DeleteOptions? options, CancellationToken cancellationToken)
    {
        PremiumizeConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= DeleteOptions.Default;
        if (options.Mode == DeleteMode.Trash)
        {
            throw StorageException.NotSupported("delete into the trash");
        }

        if (!PremiumizeIds.TryParse(item, out bool isFolder, out string id))
        {
            // Not a handle of this provider: nothing of it exists.
            return;
        }

        if (isFolder && IsRoot(connection, id))
        {
            throw StorageException.AccessDenied("delete the root folder", item);
        }

        try
        {
            if (isFolder && !options.Recursive)
            {
                // The service's folder delete always takes the content with it: the provider checks first.
                PremiumizeFolder listed = await connection.Api.ListFolderAsync(id, breadcrumbs: false, cancellationToken).ConfigureAwait(false);
                if (listed.VisibleCount > 0)
                {
                    throw StorageException.NotEmpty(item);
                }
            }

            // Every delete of the service is permanent: it has no trash.
            await connection.Api.DeleteAsync(isFolder, id, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            // Already gone.
        }

        if (!isFolder)
        {
            _links.Remove(id);
        }
    }

    /// <summary>The handle of the folder an <c>item/details</c> answer names; <c>null</c> when it names none.</summary>
    private static ItemId? ParentOf(PremiumizeConnection connection, PremiumizeEntry entry) =>
        entry.FolderId is null ? null : FolderHandle(connection, entry.FolderId);

    /// <summary>Gives a file that stepped aside for a replacement its name back, after the replacement failed.</summary>
    private async Task RestoreReplacedAsync(PremiumizeConnection connection, string id, string name)
    {
        try
        {
            await connection.Api.RenameAsync(false, id, name, CancellationToken.None).ConfigureAwait(false);
        }
        catch (StorageException exception)
        {
            PremiumizeLog.ReplacedRestoreFailed(_logger, exception.Kind, exception);
        }
        catch (ObjectDisposedException exception)
        {
            // The provider was disposed while the replacement failed: the original failure is the one to report.
            PremiumizeLog.ReplacedRestoreFailed(_logger, StorageErrorKind.Unknown, exception);
        }
    }

    /// <summary>Removes a file that was replaced, once its replacement is in place.</summary>
    private async Task DeleteReplacedAsync(PremiumizeConnection connection, string id)
    {
        try
        {
            await connection.Api.DeleteAsync(false, id, CancellationToken.None).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind != StorageErrorKind.NotFound)
        {
            PremiumizeLog.ReplacedCleanupFailed(_logger, exception.Kind, exception);
        }
        catch (StorageException)
        {
            // Already gone.
        }

        _links.Remove(id);
    }
}
