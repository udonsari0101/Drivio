using System.Globalization;
using System.Runtime.CompilerServices;
using Drivio.Core.Storage;
using Drivio.Providers.MailRuCloud.Api;

namespace Drivio.Providers.MailRuCloud;

internal sealed partial class MailRuStorageProvider
{
    private const string TokenPrefix = "offset:";

    /// <inheritdoc />
    public ValueTask<StorageItem> GetRootAsync(CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        return ValueTask.FromResult(RootItem());
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetItemAsync(ItemId id, CancellationToken cancellationToken)
    {
        (MailRuApi api, _) = Enter(cancellationToken);
        string path = MailRuPath.FromId(id, nameof(id));
        return path == MailRuPath.Root ? RootItem() : await StatAsync(api, path, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetChildAsync(ItemId folder, string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        (MailRuApi api, _) = Enter(cancellationToken);
        string parent = MailRuPath.FromId(folder, nameof(folder));
        if (!StoragePath.IsValidSegment(name) || Names.Check(name) != NameProblem.None)
        {
            // A name the store cannot hold names nothing there.
            return null;
        }

        StorageItem? item = await StatAsync(api, MailRuPath.Combine(parent, name), cancellationToken).ConfigureAwait(false);

        // The service answers for the path; make sure it lives in the folder that was asked about.
        return item is not null && item.ParentId is { } actual && MailRuPath.SameItem(actual.Value, parent) ? item : null;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ItemPage> ListChildrenAsync(ItemId folder, ListOptions? options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        (MailRuApi api, _) = Enter(cancellationToken);
        string path = MailRuPath.FromId(folder, nameof(folder));
        options ??= ListOptions.Default;
        int size = Math.Clamp(options.PageSize ?? NativePageSize, 1, MaxListPageSize);
        long offset = ParseToken(options.ContinuationToken, folder);
        while (true)
        {
            MailRuItem? page;
            try
            {
                page = await api.ListAsync(path, offset, size, cancellationToken).ConfigureAwait(false);
            }
            catch (StorageException exception) when (exception.Kind is StorageErrorKind.InvalidName or StorageErrorKind.Unknown)
            {
                // A file's path may be refused in other words than "not found" (inferred): find out what lives there.
                StorageException reason = await MissingFolderAsync(api, path, folder, cancellationToken).ConfigureAwait(false);
                if (reason.Kind == StorageErrorKind.WrongItemType)
                {
                    throw reason;
                }

                throw;
            }

            if (page is null)
            {
                throw await MissingFolderAsync(api, path, folder, cancellationToken).ConfigureAwait(false);
            }

            if ((page.Kind ?? page.Type) is { } kind && !string.Equals(kind, "folder", StringComparison.OrdinalIgnoreCase))
            {
                throw StorageException.WrongItemType(folder, ItemKind.Folder);
            }

            List<MailRuItem> entries = page.List ?? [];
            var items = new List<StorageItem>(entries.Count);
            foreach (MailRuItem entry in entries)
            {
                if (entry.Name is not { Length: > 0 } name || !StoragePath.IsValidSegment(name))
                {
                    continue;
                }

                StorageItem item = ToItem(entry, MailRuPath.Combine(path, name));
                if (!options.FoldersOnly || item.IsFolder)
                {
                    items.Add(item);
                }
            }

            offset += entries.Count;
            long? total = page.Count is { } count ? (count.Folders ?? 0) + (count.Files ?? 0) : null;
            bool more = entries.Count > 0 && (total is { } known ? offset < known : entries.Count >= size);
            yield return new ItemPage(items, more ? TokenPrefix + offset.ToString(CultureInfo.InvariantCulture) : null);
            if (!more)
            {
                yield break;
            }
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> CreateFolderAsync(ItemId parent, string name, CancellationToken cancellationToken)
    {
        CheckName(name);
        (MailRuApi api, _) = Enter(cancellationToken);
        string parentPath = MailRuPath.FromId(parent, nameof(parent));
        await RequireFolderAsync(api, parentPath, parent, cancellationToken).ConfigureAwait(false);

        string path = MailRuPath.Combine(parentPath, name);
        using MailRuResult result = await api.AddFolderAsync(path, MailRuApi.ConflictStrict, cancellationToken).ConfigureAwait(false);
        if (!result.Ok)
        {
            throw result.Error.Code == "exists" ? StorageException.AlreadyExists(parent, name) : result.ToException("folder/add", parent);
        }

        string created = MailRuPath.Normalize(await MailRuApi.ReadBodyTextAsync(result.Response!, "folder/add", cancellationToken).ConfigureAwait(false)) ?? path;
        return new StorageItem
        {
            Id = MailRuPath.ToId(created),
            ParentId = MailRuPath.ToId(MailRuPath.Parent(created) ?? parentPath),
            Name = MailRuPath.Name(created),
            Kind = ItemKind.Folder,
            WebUrl = api.Endpoints.WebAddress(created),
            ChildCount = 0,
        };
    }

    /// <inheritdoc />
    public async Task<StorageItem> MoveAsync(ItemId item, ItemId newParent, string newName, MoveOptions? options, CancellationToken cancellationToken)
    {
        CheckName(newName);
        (MailRuApi api, _) = Enter(cancellationToken);
        options ??= MoveOptions.Default;
        string source = MailRuPath.FromId(item, nameof(item));
        string destination = MailRuPath.FromId(newParent, nameof(newParent));
        if (source == MailRuPath.Root)
        {
            throw StorageException.AccessDenied("move the root of the drive", item);
        }

        string sourceParent = MailRuPath.Parent(source)!;
        string sourceName = MailRuPath.Name(source);
        bool sameFolder = MailRuPath.SameItem(sourceParent, destination);
        if (sameFolder && string.Equals(sourceName, newName, StringComparison.Ordinal))
        {
            return await StatAsync(api, source, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        }

        if (MailRuPath.IsSelfOrBelow(destination, source))
        {
            throw StorageException.Conflict(item, "a folder cannot be moved into itself or below itself");
        }

        StorageItem moving = await StatAsync(api, source, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        if (!sameFolder)
        {
            await RequireFolderAsync(api, destination, newParent, cancellationToken).ConfigureAwait(false);
        }

        // Letter case alone does not make another name on this store.
        bool caseOnly = sameFolder && MailRuPath.SameItem(sourceName, newName);
        string conflict = await PrepareTargetAsync(api, moving, destination, newParent, newName, options.Conflict, caseOnly, cancellationToken).ConfigureAwait(false);

        string current = source;
        if (sameFolder)
        {
            current = await RenameStepAsync(api, current, newName, conflict, newParent, cancellationToken).ConfigureAwait(false);
        }
        else if (string.Equals(sourceName, newName, StringComparison.Ordinal))
        {
            current = await MoveStepAsync(api, current, destination, conflict, newParent, newName, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // file/move keeps the name: when the old name is taken at the destination, park the item under a
            // temporary name first. Then move, then give it its new name.
            bool parked = false;
            if (!MailRuPath.SameItem(sourceName, newName)
                && await StatAsync(api, MailRuPath.Combine(destination, sourceName), cancellationToken).ConfigureAwait(false) is not null)
            {
                current = await RenameStepAsync(api, current, TemporaryName(sourceName), MailRuApi.ConflictStrict, newParent, cancellationToken).ConfigureAwait(false);
                parked = true;
            }

            try
            {
                current = await MoveStepAsync(api, current, destination, MailRuApi.ConflictStrict, newParent, MailRuPath.Name(current), cancellationToken).ConfigureAwait(false);
            }
            catch (StorageException) when (parked)
            {
                await UndoParkingAsync(api, current, sourceName).ConfigureAwait(false);
                throw;
            }

            current = await RenameStepAsync(api, current, newName, conflict, newParent, cancellationToken).ConfigureAwait(false);
        }

        return await StatAsync(api, current, cancellationToken).ConfigureAwait(false)
            ?? (moving with
            {
                Id = MailRuPath.ToId(current),
                ParentId = newParent,
                Name = MailRuPath.Name(current),
                WebUrl = api.Endpoints.WebAddress(current),
            });
    }

    /// <inheritdoc />
    public async Task<StorageItem> CopyAsync(ItemId item, ItemId newParent, string newName, CopyOptions? options, CancellationToken cancellationToken)
    {
        CheckName(newName);
        (MailRuApi api, _) = Enter(cancellationToken);
        options ??= CopyOptions.Default;
        string source = MailRuPath.FromId(item, nameof(item));
        string destination = MailRuPath.FromId(newParent, nameof(newParent));
        if (source == MailRuPath.Root)
        {
            throw StorageException.NotSupported("copying the root of the drive");
        }

        StorageItem original = await StatAsync(api, source, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        if (original.IsFolder)
        {
            throw StorageException.NotSupported("copying a folder on Mail.ru Cloud");
        }

        await RequireFolderAsync(api, destination, newParent, cancellationToken).ConfigureAwait(false);
        string target = MailRuPath.Combine(destination, newName);
        if (MailRuPath.SameItem(source, target) && options.Conflict != ConflictPolicy.Rename)
        {
            // A copy onto itself: refused, or - replacing - already done.
            return options.Conflict == ConflictPolicy.Fail ? throw StorageException.AlreadyExists(newParent, newName) : original;
        }

        StorageItem? existing = await StatAsync(api, target, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            switch (options.Conflict)
            {
                case ConflictPolicy.Fail:
                    throw StorageException.AlreadyExists(newParent, newName);
                case ConflictPolicy.Replace when existing.IsFolder:
                    throw StorageException.WrongItemType(existing.Id, ItemKind.File);
            }
        }

        // The copy keeps the source's name and gets a free one from the service when it is taken; it is renamed
        // into place afterwards.
        string copy;
        using (MailRuResult result = await api.CopyAsync(source, destination, MailRuApi.ConflictRename, cancellationToken).ConfigureAwait(false))
        {
            if (!result.Ok)
            {
                throw result.IsNotFound ? StorageException.NotFound(item) : result.ToException("file/copy", item);
            }

            copy = MailRuPath.Normalize(await MailRuApi.ReadBodyTextAsync(result.Response!, "file/copy", cancellationToken).ConfigureAwait(false))
                ?? MailRuPath.Combine(destination, MailRuPath.Name(source));
        }

        if (!string.Equals(MailRuPath.Name(copy), newName, StringComparison.Ordinal))
        {
            try
            {
                if (options.Conflict == ConflictPolicy.Replace && existing is not null && !MailRuPath.SameItem(existing.Id.Value, copy))
                {
                    await RemoveAsync(api, existing.Id.Value, existing.Id, cancellationToken).ConfigureAwait(false);
                }

                string conflict = options.Conflict == ConflictPolicy.Rename ? MailRuApi.ConflictRename : MailRuApi.ConflictStrict;
                copy = await RenameStepAsync(api, copy, newName, conflict, newParent, cancellationToken).ConfigureAwait(false);
            }
            catch (StorageException)
            {
                await CleanupAsync(api, copy).ConfigureAwait(false);
                throw;
            }
        }

        return await StatAsync(api, copy, cancellationToken).ConfigureAwait(false)
            ?? (original with
            {
                Id = MailRuPath.ToId(copy),
                ParentId = newParent,
                Name = MailRuPath.Name(copy),
                Flags = original.Flags & ~ItemFlags.Shared,
                WebUrl = api.Endpoints.WebAddress(copy),
            });
    }

    /// <inheritdoc />
    public async Task DeleteAsync(ItemId item, DeleteOptions? options, CancellationToken cancellationToken)
    {
        (MailRuApi api, _) = Enter(cancellationToken);
        options ??= DeleteOptions.Default;
        string path = MailRuPath.FromId(item, nameof(item));
        if (path == MailRuPath.Root)
        {
            throw StorageException.AccessDenied("delete the root of the drive", item);
        }

        if (options.Mode == DeleteMode.Permanent)
        {
            throw StorageException.NotSupported("deleting for good past the Mail.ru Cloud trash");
        }

        StorageItem? existing = await StatAsync(api, path, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            return;
        }

        if (existing.IsFolder && !options.Recursive && await HasChildrenAsync(api, path, existing, cancellationToken).ConfigureAwait(false))
        {
            throw StorageException.NotEmpty(item);
        }

        await RemoveAsync(api, path, item, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------------------------------ helpers

    /// <summary>The item at a path, or <c>null</c> when nothing lives there.</summary>
    internal async Task<StorageItem?> StatAsync(MailRuApi api, string path, CancellationToken cancellationToken)
    {
        if (path == MailRuPath.Root)
        {
            return RootItem();
        }

        MailRuItem? item = await api.GetItemAsync(path, cancellationToken).ConfigureAwait(false);
        return item is null ? null : ToItem(item, path);
    }

    /// <summary>Removes an item into the trash; an item that is already gone counts as removed.</summary>
    internal static async Task RemoveAsync(MailRuApi api, string path, ItemId item, CancellationToken cancellationToken)
    {
        using MailRuResult result = await api.RemoveAsync(path, cancellationToken).ConfigureAwait(false);
        if (!result.Ok && !result.IsNotFound)
        {
            throw result.ToException("file/remove", item);
        }
    }

    /// <summary>Fails unless a folder exists at the path: <see cref="StorageErrorKind.NotFound"/> or <see cref="StorageErrorKind.WrongItemType"/>.</summary>
    private async Task RequireFolderAsync(MailRuApi api, string path, ItemId id, CancellationToken cancellationToken)
    {
        if (path == MailRuPath.Root)
        {
            return;
        }

        StorageItem folder = await StatAsync(api, path, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(id);
        if (!folder.IsFolder)
        {
            throw StorageException.WrongItemType(id, ItemKind.Folder);
        }
    }

    /// <summary>Why a folder could not be listed: it is a file, or it does not exist.</summary>
    private async Task<StorageException> MissingFolderAsync(MailRuApi api, string path, ItemId id, CancellationToken cancellationToken)
    {
        StorageItem? item = await StatAsync(api, path, cancellationToken).ConfigureAwait(false);
        return item is { IsFolder: false } ? StorageException.WrongItemType(id, ItemKind.Folder) : StorageException.NotFound(id);
    }

    private static async Task<bool> HasChildrenAsync(MailRuApi api, string path, StorageItem folder, CancellationToken cancellationToken)
    {
        if (folder.ChildCount is { } known)
        {
            return known > 0;
        }

        MailRuItem? page = await api.ListAsync(path, 0, 1, cancellationToken).ConfigureAwait(false);
        if (page is null)
        {
            return false;
        }

        return page.Count is { } count ? (count.Folders ?? 0) + (count.Files ?? 0) > 0 : page.List is { Count: > 0 };
    }

    /// <summary>
    /// Applies the conflict rule to the destination name of a move: fails, removes the item in the way (to the
    /// trash), or leaves the choice of a free name to the service. Returns the conflict rule of the last step.
    /// </summary>
    private async Task<string> PrepareTargetAsync(
        MailRuApi api,
        StorageItem moving,
        string destination,
        ItemId destinationId,
        string newName,
        ConflictPolicy policy,
        bool caseOnly,
        CancellationToken cancellationToken)
    {
        if (policy == ConflictPolicy.Rename)
        {
            return MailRuApi.ConflictRename;
        }

        if (caseOnly)
        {
            return MailRuApi.ConflictStrict;
        }

        StorageItem? existing = await StatAsync(api, MailRuPath.Combine(destination, newName), cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            return MailRuApi.ConflictStrict;
        }

        if (policy == ConflictPolicy.Fail)
        {
            throw StorageException.AlreadyExists(destinationId, newName);
        }

        if (existing.IsFolder || moving.IsFolder)
        {
            throw StorageException.WrongItemType(existing.Id, ItemKind.File);
        }

        await RemoveAsync(api, existing.Id.Value, existing.Id, cancellationToken).ConfigureAwait(false);
        return MailRuApi.ConflictStrict;
    }

    private static async Task<string> RenameStepAsync(MailRuApi api, string path, string name, string conflict, ItemId parent, CancellationToken cancellationToken)
    {
        using MailRuResult result = await api.RenameAsync(path, name, conflict, cancellationToken).ConfigureAwait(false);
        if (!result.Ok)
        {
            throw result.Error.Code == "exists"
                ? StorageException.AlreadyExists(parent, name)
                : result.IsNotFound ? StorageException.NotFound(MailRuPath.ToId(path)) : result.ToException("file/rename", MailRuPath.ToId(path));
        }

        return MailRuPath.Normalize(await MailRuApi.ReadBodyTextAsync(result.Response!, "file/rename", cancellationToken).ConfigureAwait(false))
            ?? MailRuPath.Combine(MailRuPath.Parent(path)!, name);
    }

    private static async Task<string> MoveStepAsync(MailRuApi api, string path, string folder, string conflict, ItemId folderId, string name, CancellationToken cancellationToken)
    {
        using MailRuResult result = await api.MoveAsync(path, folder, conflict, cancellationToken).ConfigureAwait(false);
        if (!result.Ok)
        {
            throw result.Error.Code == "exists"
                ? StorageException.AlreadyExists(folderId, name)
                : result.IsNotFound ? StorageException.NotFound(MailRuPath.ToId(path)) : result.ToException("file/move", MailRuPath.ToId(path));
        }

        return MailRuPath.Normalize(await MailRuApi.ReadBodyTextAsync(result.Response!, "file/move", cancellationToken).ConfigureAwait(false))
            ?? MailRuPath.Combine(folder, MailRuPath.Name(path));
    }

    /// <summary>A name no other item has: the original with a random marker.</summary>
    private static string TemporaryName(string name)
    {
        string marker = ".drivio-" + Guid.NewGuid().ToString("N")[..12];
        return name.Length + marker.Length <= Names.MaxLength ? name + marker : marker[1..];
    }

    /// <summary>Gives a parked item its old name back after the move failed; a failure of that is logged, not thrown.</summary>
    private async Task UndoParkingAsync(MailRuApi api, string parked, string originalName)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            using MailRuResult result = await api.RenameAsync(parked, originalName, MailRuApi.ConflictStrict, timeout.Token).ConfigureAwait(false);
            if (!result.Ok)
            {
                MailRuLog.CleanupFailed(_logger, MailRuErrors.Classify(result.Error), result.ToException("file/rename", null));
            }
        }
        catch (Exception exception) when (exception is StorageException or OperationCanceledException)
        {
            MailRuLog.CleanupFailed(_logger, exception is StorageException storage ? storage.Kind : StorageErrorKind.Timeout, exception);
        }
    }

    /// <summary>Removes a leftover copy; a failure of that is logged, not thrown.</summary>
    private async Task CleanupAsync(MailRuApi api, string path)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await RemoveAsync(api, path, MailRuPath.ToId(path), timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is StorageException or OperationCanceledException)
        {
            MailRuLog.CleanupFailed(_logger, exception is StorageException storage ? storage.Kind : StorageErrorKind.Timeout, exception);
        }
    }

    private static long ParseToken(string? token, ItemId folder)
    {
        if (token is null)
        {
            return 0;
        }

        if (token.StartsWith(TokenPrefix, StringComparison.Ordinal)
            && long.TryParse(token.AsSpan(TokenPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out long offset))
        {
            return offset;
        }

        throw StorageException.Conflict(folder, "the continuation token of the listing is not usable");
    }
}
