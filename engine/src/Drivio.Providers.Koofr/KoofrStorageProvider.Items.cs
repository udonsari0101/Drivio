using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using Drivio.Core.Storage;
using Drivio.Providers.Koofr.Api;

namespace Drivio.Providers.Koofr;

internal sealed partial class KoofrStorageProvider
{
    // ------------------------------------------------------------------------------------------ lookups

    /// <inheritdoc />
    public async ValueTask<StorageItem> GetRootAsync(CancellationToken cancellationToken)
    {
        (KoofrApi api, Connection connection) = Enter(cancellationToken);
        if (connection.RootMountId is not { } root)
        {
            return VirtualRootItem();
        }

        KoofrPlace place = await GetPlaceAsync(api, root, fresh: true, cancellationToken).ConfigureAwait(false)
            ?? throw new StorageException(StorageErrorKind.NotFound, "The Koofr place the drive is rooted at no longer exists.")
            {
                ItemId = KoofrHandle.MountRoot(root).ToItemId(),
                SettingKey = KoofrSettingKeys.Mount,
            };
        return PlaceItem(place, connection);
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetItemAsync(ItemId id, CancellationToken cancellationToken)
    {
        (KoofrApi api, Connection connection) = Enter(cancellationToken);
        KoofrHandle handle = Resolve(id, connection, nameof(id));
        return await StatAsync(api, connection, handle, cancellationToken, freshPlace: true).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetChildAsync(ItemId folder, string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        (KoofrApi api, Connection connection) = Enter(cancellationToken);
        KoofrHandle parent = Resolve(folder, connection, nameof(folder));
        if (!StoragePath.IsValidSegment(name))
        {
            return null;
        }

        if (parent.IsVirtualRoot)
        {
            KoofrPlaces places = Places;
            KoofrPlace? place = places.FindByName(name);
            if (place is null || _clock.GetUtcNow() - places.FetchedUtc > PlacesLifetime)
            {
                place = (await RefreshPlacesAsync(api, cancellationToken).ConfigureAwait(false)).FindByName(name);
            }

            return place is null ? null : PlaceItem(place, connection);
        }

        return await StatAsync(api, connection, parent.Child(name), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The service delivers a folder in one answer; the pages are cut from it here. A continuation token is the
    /// position after the page and the number of entries the folder had: when the folder no longer has that
    /// many entries the token is refused as <see cref="StorageErrorKind.Conflict"/> and the caller starts over.
    /// </remarks>
    public async IAsyncEnumerable<ItemPage> ListChildrenAsync(ItemId folder, ListOptions? options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        (KoofrApi api, Connection connection) = Enter(cancellationToken);
        options ??= ListOptions.Default;
        KoofrHandle handle = Resolve(folder, connection, nameof(folder));
        int pageSize = Math.Clamp(options.PageSize ?? MaxListPageSize, 1, MaxListPageSize);
        (int offset, int? expectedTotal) = ParseContinuation(options.ContinuationToken, folder);

        List<StorageItem> items;
        if (handle.IsVirtualRoot)
        {
            KoofrPlaces places = await RefreshPlacesAsync(api, cancellationToken).ConfigureAwait(false);
            items = places.Ordered.Select(place => PlaceItem(place, connection)).ToList();
        }
        else
        {
            items = await ListFolderAsync(api, handle, cancellationToken).ConfigureAwait(false);
        }

        if (options.FoldersOnly)
        {
            items = items.Where(item => item.IsFolder).ToList();
        }

        if (expectedTotal is { } total && (total != items.Count || offset > items.Count))
        {
            throw StorageException.Conflict(folder, "the folder changed since the listing started");
        }

        if (items.Count == 0)
        {
            yield return ItemPage.Empty;
            yield break;
        }

        for (int start = offset; start < items.Count; start += pageSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = Math.Min(pageSize, items.Count - start);
            int next = start + count;
            string? token = next < items.Count
                ? string.Create(CultureInfo.InvariantCulture, $"{next}/{items.Count}")
                : null;
            yield return new ItemPage(items.GetRange(start, count), token);
        }
    }

    private static (int Offset, int? Total) ParseContinuation(string? token, ItemId folder)
    {
        if (token is null)
        {
            return (0, null);
        }

        int slash = token.IndexOf('/', StringComparison.Ordinal);
        if (slash > 0
            && int.TryParse(token.AsSpan(0, slash), NumberStyles.None, CultureInfo.InvariantCulture, out int offset)
            && int.TryParse(token.AsSpan(slash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int total)
            && offset <= total)
        {
            return (offset, total);
        }

        throw StorageException.Conflict(folder, "the continuation token is not one of this provider");
    }

    private async Task<List<StorageItem>> ListFolderAsync(KoofrApi api, KoofrHandle handle, CancellationToken cancellationToken)
    {
        KoofrPlace place = await RequirePlaceAsync(api, handle, cancellationToken).ConfigureAwait(false);
        using HttpResponseMessage response = await api.ListAsync(handle.MountId!, handle.Path, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw await ClassifyItemFailureAsync(api, response, "files/list", handle, ItemKind.Folder, cancellationToken).ConfigureAwait(false);
        }

        List<KoofrFile> files = await api.ReadListAsync(response, cancellationToken).ConfigureAwait(false);
        var items = new List<StorageItem>(files.Count);
        foreach (KoofrFile file in files)
        {
            if (StoragePath.IsValidSegment(file.Name))
            {
                items.Add(ToItem(handle.Child(file.Name), file, place));
            }
        }

        return items;
    }

    /// <summary>
    /// The failure of a request about one item that the service refused: a missing item is
    /// <see cref="StorageErrorKind.NotFound"/>, an item of the other kind <see cref="StorageErrorKind.WrongItemType"/>;
    /// anything else keeps the service's own meaning. The item is looked up again to tell.
    /// </summary>
    private async Task<StorageException> ClassifyItemFailureAsync(
        KoofrApi api,
        HttpResponseMessage response,
        string operation,
        KoofrHandle handle,
        ItemKind expected,
        CancellationToken cancellationToken)
    {
        ItemId id = handle.ToItemId();
        StorageException failure = await api.FailureAsync(response, operation, id, cancellationToken).ConfigureAwait(false);
        int status = (int)response.StatusCode;
        if (status is not (400 or 404 or 405 or 409 or 410) && failure.Kind is not StorageErrorKind.NotFound)
        {
            return failure;
        }

        KoofrFile? current = handle.IsMountRoot
            ? new KoofrFile { Type = "dir" }
            : await api.GetInfoAsync(handle.MountId!, handle.Path, cancellationToken).ConfigureAwait(false);
        if (current is null)
        {
            return StorageException.NotFound(id, failure);
        }

        bool isFolder = IsFolder(current);
        if (isFolder != (expected == ItemKind.Folder))
        {
            return StorageException.WrongItemType(id, expected);
        }

        return failure;
    }

    // ------------------------------------------------------------------------------------------ create

    /// <inheritdoc />
    public async Task<StorageItem> CreateFolderAsync(ItemId parent, string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        (KoofrApi api, Connection connection) = Enter(cancellationToken);
        KoofrHandle folder = Resolve(parent, connection, nameof(parent));
        if (folder.IsVirtualRoot)
        {
            throw StorageException.AccessDenied("create a folder next to the Koofr places", parent);
        }

        CheckName(name);
        KoofrPlace place = await RequirePlaceAsync(api, folder, cancellationToken).ConfigureAwait(false);
        EnsureWritable(place);
        KoofrHandle target = folder.Child(name);

        // The API is not documented to refuse a taken name; the contract wants a clear "already exists".
        if (await api.GetInfoAsync(target.MountId!, target.Path, cancellationToken).ConfigureAwait(false) is not null)
        {
            throw StorageException.AlreadyExists(parent, name);
        }

        using HttpResponseMessage response = await api.CreateFolderAsync(folder.MountId!, folder.Path, name, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            int status = (int)response.StatusCode;
            if (status is 400 or 409 && await api.GetInfoAsync(target.MountId!, target.Path, cancellationToken).ConfigureAwait(false) is not null)
            {
                throw StorageException.AlreadyExists(parent, name);
            }

            throw await ClassifyItemFailureAsync(api, response, "files/folder", folder, ItemKind.Folder, cancellationToken).ConfigureAwait(false);
        }

        return new StorageItem
        {
            Id = target.ToItemId(),
            ParentId = parent,
            Name = name,
            Kind = ItemKind.Folder,
            Flags = place.ItemFlags,
            Permissions = place.Permissions,
            ContainerId = place.ContainerId,
        };
    }

    // ------------------------------------------------------------------------------------------ move and copy

    /// <inheritdoc />
    public Task<StorageItem> MoveAsync(ItemId item, ItemId newParent, string newName, MoveOptions? options, CancellationToken cancellationToken) =>
        RelocateAsync(move: true, item, newParent, newName, (options ?? MoveOptions.Default).Conflict, cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    /// Copies files and whole folders on the server, also between places. An earlier version cannot be copied
    /// (<see cref="CopyOptions.SourceRevisionId"/>): the API has no such request.
    /// </remarks>
    public Task<StorageItem> CopyAsync(ItemId item, ItemId newParent, string newName, CopyOptions? options, CancellationToken cancellationToken)
    {
        options ??= CopyOptions.Default;
        if (options.SourceRevisionId is { } revision && !string.Equals(revision, KoofrRevisions.CurrentRevisionId, StringComparison.Ordinal))
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromException<StorageItem>(StorageException.NotSupported("copying an earlier version of a Koofr file"));
        }

        return RelocateAsync(move: false, item, newParent, newName, options.Conflict, cancellationToken);
    }

    /// <summary>
    /// Move (rename when the folder stays) or copy, with the conflict rule applied here: the service itself
    /// gives a taken destination name a new one (and reports it), which is the rule "keep both".
    /// </summary>
    private async Task<StorageItem> RelocateAsync(bool move, ItemId item, ItemId newParent, string newName, ConflictPolicy policy, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(newName);
        (KoofrApi api, Connection connection) = Enter(cancellationToken);
        KoofrHandle source = Resolve(item, connection, nameof(item));
        KoofrHandle parent = Resolve(newParent, connection, nameof(newParent));
        string verb = move ? "move" : "copy";
        if (source.IsVirtualRoot || source.IsMountRoot)
        {
            throw StorageException.AccessDenied(verb + " a Koofr place", item);
        }

        if (parent.IsVirtualRoot)
        {
            throw StorageException.AccessDenied(verb + " an item next to the Koofr places", newParent);
        }

        CheckName(newName);
        KoofrPlace sourcePlace = await RequirePlaceAsync(api, source, cancellationToken).ConfigureAwait(false);
        KoofrPlace targetPlace = await RequirePlaceAsync(api, parent, cancellationToken).ConfigureAwait(false);
        if (move)
        {
            EnsureWritable(sourcePlace);
        }

        EnsureWritable(targetPlace);
        KoofrHandle destination = parent.Child(newName);
        if (move && destination == source)
        {
            return await StatAsync(api, connection, source, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        }

        if (source.IsSameOrAncestorOf(parent))
        {
            throw StorageException.Conflict(item, $"a folder cannot be {(move ? "moved" : "copied")} into itself");
        }

        StorageItem current = await StatAsync(api, connection, source, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        bool sameItem = move && source.SameItem(destination);
        bool keepBoth = false;
        if (!sameItem)
        {
            StorageItem? existing = await StatAsync(api, connection, destination, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                switch (policy)
                {
                    case ConflictPolicy.Fail:
                        throw StorageException.AlreadyExists(newParent, newName);
                    case ConflictPolicy.Replace:
                        if (existing.IsFolder || current.IsFolder)
                        {
                            throw StorageException.WrongItemType(existing.Id, ItemKind.File);
                        }

                        KoofrHandle taken = KoofrHandle.TryParse(existing.Id, out KoofrHandle parsed) ? parsed : destination;
                        if (taken.SameItem(source))
                        {
                            throw StorageException.Conflict(item, "a file cannot be replaced by a copy of itself");
                        }

                        await RemoveExistingAsync(api, taken, cancellationToken).ConfigureAwait(false);
                        break;
                    default:
                        keepBoth = true;
                        break;
                }
            }
        }

        bool rename = move && !keepBoth && source.Parent == parent;
        using HttpResponseMessage response = rename
            ? await api.RenameAsync(source.MountId!, source.Path, newName, cancellationToken).ConfigureAwait(false)
            : await api.CopyOrMoveAsync(move, source.MountId!, source.Path, parent.MountId!, destination.Path, cancellationToken).ConfigureAwait(false);
        string operation = rename ? "files/rename" : move ? "files/move" : "files/copy";
        if (!response.IsSuccessStatusCode)
        {
            throw await RelocationFailureAsync(api, response, operation, source, parent, destination, policy, cancellationToken).ConfigureAwait(false);
        }

        string resultName = (rename ? null : await api.ReadNameResultAsync(response, cancellationToken).ConfigureAwait(false)) ?? newName;
        if (!StoragePath.IsValidSegment(resultName))
        {
            resultName = newName;
        }

        KoofrHandle result = parent.Child(resultName);
        if (!keepBoth && !sameItem && !string.Equals(resultName, newName, StringComparison.OrdinalIgnoreCase))
        {
            // The destination was taken between the check and the request, and the service kept both.
            KoofrLog.UnexpectedRename(_logger);
            if (move)
            {
                await UndoMoveAsync(api, result, source, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await RemoveLeftoverAsync(api, result, cancellationToken).ConfigureAwait(false);
            }

            throw StorageException.AlreadyExists(newParent, newName);
        }

        if (move)
        {
            return current with
            {
                Id = result.ToItemId(),
                ParentId = newParent,
                Name = resultName,
                Flags = (current.Flags & ~ItemFlags.ReadOnly) | targetPlace.ItemFlags,
                Permissions = targetPlace.Permissions,
                ContainerId = targetPlace.ContainerId,
            };
        }

        return await StatAsync(api, connection, result, cancellationToken).ConfigureAwait(false)
            ?? current with
            {
                Id = result.ToItemId(),
                ParentId = newParent,
                Name = resultName,
                Flags = targetPlace.ItemFlags,
                Permissions = targetPlace.Permissions,
                ContainerId = targetPlace.ContainerId,
            };
    }

    private async Task<StorageException> RelocationFailureAsync(
        KoofrApi api,
        HttpResponseMessage response,
        string operation,
        KoofrHandle source,
        KoofrHandle parent,
        KoofrHandle destination,
        ConflictPolicy policy,
        CancellationToken cancellationToken)
    {
        StorageException failure = await api.FailureAsync(response, operation, source.ToItemId(), cancellationToken).ConfigureAwait(false);
        int status = (int)response.StatusCode;
        if (status is 404 or 410 || failure.Kind == StorageErrorKind.NotFound)
        {
            bool sourceThere = await api.GetInfoAsync(source.MountId!, source.Path, cancellationToken).ConfigureAwait(false) is not null;
            return StorageException.NotFound(sourceThere ? parent.ToItemId() : source.ToItemId(), failure);
        }

        if (status is 400 or 409 || failure.Kind == StorageErrorKind.AlreadyExists)
        {
            if (await api.GetInfoAsync(destination.MountId!, destination.Path, cancellationToken).ConfigureAwait(false) is not null && policy != ConflictPolicy.Rename)
            {
                return StorageException.AlreadyExists(parent.ToItemId(), destination.Name, failure);
            }

            if (!parent.IsMountRoot && await api.GetInfoAsync(parent.MountId!, parent.Path, cancellationToken).ConfigureAwait(false) is { } target && !IsFolder(target))
            {
                return StorageException.WrongItemType(parent.ToItemId(), ItemKind.Folder);
            }
        }

        return failure;
    }

    /// <summary>Removes the item a replacing move or copy takes the place of; already gone is fine.</summary>
    private async Task RemoveExistingAsync(KoofrApi api, KoofrHandle existing, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await api.RemoveAsync(existing.MountId!, existing.Path, onlyIfEmpty: false, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode && response.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.Gone))
        {
            throw await api.FailureAsync(response, "files/remove", existing.ToItemId(), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Best effort: removes a copy the service made under an unwanted name.</summary>
    private async Task RemoveLeftoverAsync(KoofrApi api, KoofrHandle leftover, CancellationToken cancellationToken)
    {
        try
        {
            await RemoveExistingAsync(api, leftover, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception)
        {
            KoofrLog.CleanupFailed(_logger, exception.Kind, exception);
        }
    }

    /// <summary>Best effort: moves an item the service placed under an unwanted name back where it came from.</summary>
    private async Task UndoMoveAsync(KoofrApi api, KoofrHandle moved, KoofrHandle original, CancellationToken cancellationToken)
    {
        try
        {
            using HttpResponseMessage response = await api.CopyOrMoveAsync(true, moved.MountId!, moved.Path, original.MountId!, original.Path, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw await api.FailureAsync(response, "files/move", moved.ToItemId(), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (StorageException exception)
        {
            KoofrLog.CleanupFailed(_logger, exception.Kind, exception);
        }
    }

    // ------------------------------------------------------------------------------------------ delete

    /// <inheritdoc />
    /// <remarks>
    /// Removing a folder removes everything below it in the same call; a folder that must be empty is removed
    /// with the service's own condition (<c>removeIfEmpty</c>), so nothing added meanwhile is lost. Deleted items
    /// go to the service's trash: <see cref="DeleteMode.Default"/> and <see cref="DeleteMode.Trash"/> use the
    /// same call, while <see cref="DeleteMode.Permanent"/> is not offered.
    /// </remarks>
    public async Task DeleteAsync(ItemId item, DeleteOptions? options, CancellationToken cancellationToken)
    {
        (KoofrApi api, Connection connection) = Enter(cancellationToken);
        options ??= DeleteOptions.Default;
        KoofrHandle handle = Resolve(item, connection, nameof(item));
        if (handle.IsVirtualRoot || handle.IsMountRoot)
        {
            throw StorageException.AccessDenied(handle.IsVirtualRoot || connection.RootMountId is not null ? "delete the root of the drive" : "delete a Koofr place", item);
        }

        if (options.Mode == DeleteMode.Permanent)
        {
            throw StorageException.NotSupported("deleting past the Koofr trash");
        }

        KoofrPlace place = await RequirePlaceAsync(api, handle, cancellationToken).ConfigureAwait(false);
        EnsureWritable(place);

        bool onlyIfEmpty = false;
        if (!options.Recursive)
        {
            KoofrFile? current = await api.GetInfoAsync(handle.MountId!, handle.Path, cancellationToken).ConfigureAwait(false);
            if (current is null)
            {
                return;
            }

            onlyIfEmpty = IsFolder(current);
        }

        using HttpResponseMessage response = await api.RemoveAsync(handle.MountId!, handle.Path, onlyIfEmpty, cancellationToken).ConfigureAwait(false);
        if (response.IsSuccessStatusCode || response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return;
        }

        if (onlyIfEmpty && response.StatusCode == HttpStatusCode.Conflict)
        {
            throw StorageException.NotEmpty(item);
        }

        throw await api.FailureAsync(response, "files/remove", item, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------------------------------ space and account

    /// <inheritdoc />
    /// <remarks>
    /// The capacity of the place the drive is rooted at, or of the account's own storage when the drive shows
    /// every place; the service reports mebibytes.
    /// </remarks>
    public async Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken)
    {
        (KoofrApi api, Connection connection) = Enter(cancellationToken);
        string? mountId = connection.RootMountId ?? Places.Primary?.Id;
        if (mountId is null)
        {
            return null;
        }

        KoofrPlace? place = await GetPlaceAsync(api, mountId, fresh: true, cancellationToken).ConfigureAwait(false);
        if (place is null)
        {
            return null;
        }

        long? total = place.Mount.SpaceTotal is >= 0 and < long.MaxValue / Mebibyte ? place.Mount.SpaceTotal * Mebibyte : null;
        long? used = place.Mount.SpaceUsed is >= 0 and < long.MaxValue / Mebibyte ? place.Mount.SpaceUsed * Mebibyte : null;
        long? free = total is { } t && used is { } u ? Math.Max(0, t - u) : null;
        return new SpaceInfo(total, used, free);
    }

    /// <inheritdoc />
    public async Task<AccountInfo?> GetAccountAsync(CancellationToken cancellationToken)
    {
        (KoofrApi api, _) = Enter(cancellationToken);
        KoofrUser user = await api.GetUserAsync(cancellationToken).ConfigureAwait(false);
        return ToAccount(user);
    }
}
