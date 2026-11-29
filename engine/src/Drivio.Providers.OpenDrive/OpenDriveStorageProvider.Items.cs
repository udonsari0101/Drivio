using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;
using Drivio.Providers.OpenDrive.Api;

namespace Drivio.Providers.OpenDrive;

internal sealed partial class OpenDriveStorageProvider
{
    /// <inheritdoc />
    public ValueTask<StorageItem> GetRootAsync(CancellationToken cancellationToken)
    {
        _ = Api;
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(OpenDriveMapper.Root());
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetItemAsync(ItemId id, CancellationToken cancellationToken)
    {
        OpenDriveApi api = Api;
        cancellationToken.ThrowIfCancellationRequested();
        (OpenDriveItemType type, string nativeId) = OpenDriveIds.Parse(id);
        switch (type)
        {
            case OpenDriveItemType.Folder when OpenDriveIds.IsRoot(id):
                OdFolderPage page = await api.ListFolderAsync(OpenDriveConstants.RootFolderId, 0, 0, foldersOnly: true, id, cancellationToken).ConfigureAwait(false);
                return OpenDriveMapper.Root(page.DirUpdateTime);

            case OpenDriveItemType.Folder:
                OdFolder? folder = await api.FolderInfoAsync(nativeId, id, cancellationToken).ConfigureAwait(false);
                return folder is null || folder.Trashed is > 0 ? null : OpenDriveMapper.Folder(folder, null);

            case OpenDriveItemType.File:
                OdFile? file = await api.FileInfoAsync(nativeId, id, cancellationToken).ConfigureAwait(false);
                return file is null || file.Trashed is > 0 ? null : OpenDriveMapper.File(file, null);

            default:
                return null;
        }
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetChildAsync(ItemId folder, string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        OpenDriveApi api = Api;
        cancellationToken.ThrowIfCancellationRequested();
        if (OpenDriveIds.FolderId(folder) is not { } folderId)
        {
            return null;
        }

        (OdFolder? childFolder, OdFile? childFile, bool missing) = await api.ItemByNameAsync(folderId, name, folder, cancellationToken).ConfigureAwait(false);
        if (missing)
        {
            return null;
        }

        if (childFolder is not null && childFolder.Trashed is not > 0)
        {
            return OpenDriveMapper.Folder(childFolder, folder);
        }

        return childFile is not null && childFile.Trashed is not > 0 ? OpenDriveMapper.File(childFile, folder) : null;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Pages come from <c>folder/list.json</c> with an offset (100 entries a call, folders first). The service's
    /// directory update time travels with the continuation token: when it changes between two calls, the
    /// folder changed while it was read. Within one enumeration the rest is then taken from one full listing,
    /// without the entries already returned; a token from an earlier enumeration fails with
    /// <see cref="StorageErrorKind.Conflict"/> and the caller starts over.
    /// </remarks>
    public async IAsyncEnumerable<ItemPage> ListChildrenAsync(ItemId folder, ListOptions? options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        OpenDriveApi api = Api;
        cancellationToken.ThrowIfCancellationRequested();
        options ??= ListOptions.Default;
        (OpenDriveItemType type, string folderId) = OpenDriveIds.Parse(folder);
        if (type == OpenDriveItemType.File)
        {
            throw StorageException.WrongItemType(folder, ItemKind.Folder);
        }

        if (type != OpenDriveItemType.Folder)
        {
            throw StorageException.NotFound(folder);
        }

        int pageSize = Math.Clamp(options.PageSize ?? OpenDriveConstants.ListPageSize, 1, OpenDriveConstants.ListPageSize);
        long offset = 0;
        long? expected = null;
        bool resumed = false;
        if (options.ContinuationToken is { } token)
        {
            (expected, offset) = ParseListToken(folder, token);
            resumed = true;
        }

        var returned = new HashSet<ItemId>();
        while (true)
        {
            OdFolderPage page = await api.ListFolderAsync(folderId, offset, expected ?? 0, options.FoldersOnly, folder, cancellationToken).ConfigureAwait(false);
            if (page.ResponseType == 0)
            {
                // "Nothing changed since last_request_time" carries no entries; ask for the page itself.
                page = await api.ListFolderAsync(folderId, offset, 0, options.FoldersOnly, folder, cancellationToken).ConfigureAwait(false);
            }

            if (expected is { } before && page.DirUpdateTime != before)
            {
                if (resumed && returned.Count == 0)
                {
                    throw StorageException.Conflict(folder, "the folder changed since the listing was started");
                }

                OpenDriveLog.ListingChanged(_logger);
                await foreach (ItemPage rest in ListRemainderAsync(api, folder, folderId, options.FoldersOnly, pageSize, returned, cancellationToken).ConfigureAwait(false))
                {
                    yield return rest;
                }

                yield break;
            }

            expected = page.DirUpdateTime;
            List<StorageItem> items = [.. Map(page, folder, options.FoldersOnly)];
            long total = options.FoldersOnly ? page.TotalFolders : page.TotalFiles >= 0 && page.TotalFolders >= 0 ? page.TotalFiles + page.TotalFolders : -1;
            long next = offset + page.Count;
            bool more = page.Count > 0 && (total >= 0 ? next < total : page.Count >= OpenDriveConstants.ListPageSize);

            for (int start = 0; start < items.Count; start += pageSize)
            {
                int count = Math.Min(pageSize, items.Count - start);
                List<StorageItem> slice = items.GetRange(start, count);
                foreach (StorageItem item in slice)
                {
                    returned.Add(item.Id);
                }

                bool lastSlice = start + count >= items.Count;
                string? continuation = !lastSlice || more
                    ? string.Create(CultureInfo.InvariantCulture, $"{page.DirUpdateTime}:{offset + start + count}")
                    : null;
                yield return new ItemPage(slice, continuation);
            }

            if (!more)
            {
                yield break;
            }

            offset = next;
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> CreateFolderAsync(ItemId parent, string name, CancellationToken cancellationToken)
    {
        OpenDriveApi api = Api;
        cancellationToken.ThrowIfCancellationRequested();
        CheckName(name);
        string parentId = RequireFolder(parent);
        try
        {
            OdFolder created = await api.CreateFolderAsync(parentId, name, parent, cancellationToken).ConfigureAwait(false);
            return OpenDriveMapper.Folder(created, parent);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists)
        {
            throw StorageException.AlreadyExists(parent, name, exception);
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> MoveAsync(ItemId item, ItemId newParent, string newName, MoveOptions? options, CancellationToken cancellationToken)
    {
        OpenDriveApi api = Api;
        cancellationToken.ThrowIfCancellationRequested();
        options ??= MoveOptions.Default;
        CheckName(newName);
        if (OpenDriveIds.IsRoot(item))
        {
            throw StorageException.AccessDenied("moving the root folder", item);
        }

        string destinationId = RequireFolder(newParent);
        (OpenDriveItemType type, string id) = OpenDriveIds.Parse(item);
        return type switch
        {
            OpenDriveItemType.File => await MoveFileAsync(api, item, id, newParent, destinationId, newName, options.Conflict, cancellationToken).ConfigureAwait(false),
            OpenDriveItemType.Folder => await MoveFolderAsync(api, item, id, newParent, destinationId, newName, options.Conflict, cancellationToken).ConfigureAwait(false),
            _ => throw StorageException.NotFound(item),
        };
    }

    /// <inheritdoc />
    public async Task<StorageItem> CopyAsync(ItemId item, ItemId newParent, string newName, CopyOptions? options, CancellationToken cancellationToken)
    {
        OpenDriveApi api = Api;
        cancellationToken.ThrowIfCancellationRequested();
        options ??= CopyOptions.Default;
        CheckName(newName);
        string destinationId = RequireFolder(newParent);
        (OpenDriveItemType type, string id) = OpenDriveIds.Parse(item);
        switch (type)
        {
            case OpenDriveItemType.File:
                return await CopyFileAsync(api, item, options.SourceRevisionId ?? id, newParent, destinationId, newName, options.Conflict, cancellationToken).ConfigureAwait(false);

            case OpenDriveItemType.Folder:
                if (item == newParent)
                {
                    throw StorageException.Conflict(item, "a folder cannot be copied into itself");
                }

                string name = options.Conflict == ConflictPolicy.Rename
                    ? await FreeNameAsync(api, destinationId, newName, null, cancellationToken).ConfigureAwait(false)
                    : newName;
                try
                {
                    OdFolder copy = await api.MoveCopyFolderAsync(id, destinationId, move: false, name, item, cancellationToken)
                        .ConfigureAwait(false);
                    return OpenDriveMapper.Folder(copy, newParent);
                }
                catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists)
                {
                    throw options.Conflict == ConflictPolicy.Replace
                        ? StorageException.WrongItemType(newParent, ItemKind.File)
                        : StorageException.AlreadyExists(newParent, name, exception);
                }

            default:
                throw StorageException.NotFound(item);
        }
    }

    /// <inheritdoc />
    public async Task DeleteAsync(ItemId item, DeleteOptions? options, CancellationToken cancellationToken)
    {
        OpenDriveApi api = Api;
        cancellationToken.ThrowIfCancellationRequested();
        options ??= DeleteOptions.Default;
        if (OpenDriveIds.IsRoot(item))
        {
            throw StorageException.AccessDenied("deleting the root folder", item);
        }

        bool permanent = options.Mode == DeleteMode.Permanent;
        (OpenDriveItemType type, string id) = OpenDriveIds.Parse(item);
        try
        {
            switch (type)
            {
                case OpenDriveItemType.File:
                    await (permanent ? api.DeleteFileAsync(id, item, cancellationToken) : api.TrashFileAsync(id, item, cancellationToken)).ConfigureAwait(false);
                    return;

                case OpenDriveItemType.Folder:
                    if (!options.Recursive)
                    {
                        OdFolderPage page = await api.ListFolderAsync(id, 0, 0, foldersOnly: false, item, cancellationToken).ConfigureAwait(false);
                        if (page.Count > 0 || page.TotalFiles > 0 || page.TotalFolders > 0)
                        {
                            throw StorageException.NotEmpty(item);
                        }
                    }

                    await (permanent ? api.RemoveFolderAsync(id, item, cancellationToken) : api.TrashFolderAsync(id, item, cancellationToken)).ConfigureAwait(false);
                    return;

                default:
                    // A handle of the trash or of nothing: there is no live item to delete.
                    return;
            }
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            // Deleting something that no longer exists succeeds silently.
        }
    }

    /// <inheritdoc />
    /// <remarks>Files only: the modification time is set through <c>file/filesettings.json</c>; folders and creation times cannot be set.</remarks>
    public async Task<StorageItem> SetTimesAsync(ItemId item, DateTimeOffset? modifiedUtc, DateTimeOffset? createdUtc, CancellationToken cancellationToken)
    {
        OpenDriveApi api = Api;
        cancellationToken.ThrowIfCancellationRequested();
        if (modifiedUtc is not { } modified || OpenDriveIds.FileId(item) is not { } fileId)
        {
            throw StorageException.NotSupported(nameof(SetTimesAsync));
        }

        OdFile file = await api.SetFileModifiedAsync(fileId, modified, item, cancellationToken).ConfigureAwait(false);
        return OpenDriveMapper.File(file, null);
    }

    // ------------------------------------------------------------------------------------------------------
    // Move

    private async Task<StorageItem> MoveFileAsync(
        OpenDriveApi api,
        ItemId item,
        string fileId,
        ItemId newParent,
        string destinationId,
        string newName,
        ConflictPolicy conflict,
        CancellationToken cancellationToken)
    {
        string name = newName;
        if (conflict == ConflictPolicy.Rename)
        {
            name = await FreeNameAsync(api, destinationId, newName, fileId, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            OdFile moved = await api.MoveCopyFileAsync(fileId, destinationId, move: true, overwrite: conflict == ConflictPolicy.Replace, name, item, cancellationToken)
                .ConfigureAwait(false);
            return OpenDriveMapper.File(moved, newParent);
        }
        catch (StorageException exception) when (IsSameFolder(exception))
        {
            // The service moves nothing within one folder: that is a rename.
            return await RenameFileAsync(api, item, fileId, newParent, destinationId, name, conflict, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists)
        {
            throw conflict == ConflictPolicy.Replace
                ? StorageException.WrongItemType(newParent, ItemKind.File)
                : StorageException.AlreadyExists(newParent, name, exception);
        }
    }

    private async Task<StorageItem> RenameFileAsync(
        OpenDriveApi api,
        ItemId item,
        string fileId,
        ItemId parent,
        string parentId,
        string newName,
        ConflictPolicy conflict,
        CancellationToken cancellationToken)
    {
        OdFile current = await api.FileInfoAsync(fileId, item, cancellationToken).ConfigureAwait(false) is { Trashed: not > 0 } live
            ? live
            : throw StorageException.NotFound(item);
        if (string.Equals(current.Name, newName, StringComparison.Ordinal))
        {
            return OpenDriveMapper.File(current, parent);
        }

        try
        {
            return OpenDriveMapper.File(await api.RenameFileAsync(fileId, newName, item, cancellationToken).ConfigureAwait(false), parent);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists)
        {
            (OdFolder? folder, OdFile? file, _) = await api.ItemByNameAsync(parentId, newName, parent, cancellationToken).ConfigureAwait(false);
            if (file is not null && file.Id == fileId)
            {
                // Only the letter case changes and the service sees the old name as taken: rename in two steps.
                string interim = InterimName(newName);
                await api.RenameFileAsync(fileId, interim, item, cancellationToken).ConfigureAwait(false);
                return OpenDriveMapper.File(await api.RenameFileAsync(fileId, newName, item, cancellationToken).ConfigureAwait(false), parent);
            }

            if (conflict != ConflictPolicy.Replace)
            {
                throw StorageException.AlreadyExists(parent, newName, exception);
            }

            if (folder is not null || file is null)
            {
                throw StorageException.WrongItemType(parent, ItemKind.File);
            }

            // The name is taken by another file: it goes to the trash, then the rename is repeated.
            await api.TrashFileAsync(file.Id, OpenDriveIds.File(file.Id), cancellationToken).ConfigureAwait(false);
            return OpenDriveMapper.File(await api.RenameFileAsync(fileId, newName, item, cancellationToken).ConfigureAwait(false), parent);
        }
    }

    private async Task<StorageItem> MoveFolderAsync(
        OpenDriveApi api,
        ItemId item,
        string folderId,
        ItemId newParent,
        string destinationId,
        string newName,
        ConflictPolicy conflict,
        CancellationToken cancellationToken)
    {
        if (item == newParent)
        {
            throw StorageException.Conflict(item, "a folder cannot be moved into itself");
        }

        OdFolderPage self = await api.ListFolderAsync(folderId, 0, 0, foldersOnly: true, item, cancellationToken).ConfigureAwait(false);
        string currentName = self.Name ?? string.Empty;
        bool sameParent = string.Equals(self.ParentFolderId ?? OpenDriveConstants.RootFolderId, destinationId, StringComparison.Ordinal);
        if (sameParent && string.Equals(currentName, newName, StringComparison.Ordinal))
        {
            OdFolder? unchanged = await api.FolderInfoAsync(folderId, item, cancellationToken).ConfigureAwait(false);
            return unchanged is null ? throw StorageException.NotFound(item) : OpenDriveMapper.Folder(unchanged, newParent);
        }

        string name = conflict == ConflictPolicy.Rename
            ? await FreeNameAsync(api, destinationId, newName, folderId, cancellationToken).ConfigureAwait(false)
            : newName;
        try
        {
            OdFolder moved = sameParent
                ? await api.RenameFolderAsync(folderId, name, item, cancellationToken).ConfigureAwait(false)
                : await api.MoveCopyFolderAsync(folderId, destinationId, move: true, name, item, cancellationToken).ConfigureAwait(false);
            return OpenDriveMapper.Folder(moved, newParent);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists)
        {
            (OdFolder? folder, _, _) = await api.ItemByNameAsync(destinationId, name, newParent, cancellationToken).ConfigureAwait(false);
            if (sameParent && folder is not null && folder.Id == folderId)
            {
                string interim = InterimName(name);
                await api.RenameFolderAsync(folderId, interim, item, cancellationToken).ConfigureAwait(false);
                return OpenDriveMapper.Folder(await api.RenameFolderAsync(folderId, name, item, cancellationToken).ConfigureAwait(false), newParent);
            }

            throw conflict == ConflictPolicy.Replace
                ? StorageException.WrongItemType(newParent, ItemKind.File)
                : StorageException.AlreadyExists(newParent, name, exception);
        }
    }

    // ------------------------------------------------------------------------------------------------------
    // Copy

    private async Task<StorageItem> CopyFileAsync(
        OpenDriveApi api,
        ItemId item,
        string sourceId,
        ItemId newParent,
        string destinationId,
        string newName,
        ConflictPolicy conflict,
        CancellationToken cancellationToken)
    {
        string name = conflict == ConflictPolicy.Rename
            ? await FreeNameAsync(api, destinationId, newName, null, cancellationToken).ConfigureAwait(false)
            : newName;
        try
        {
            OdFile copy = await api.MoveCopyFileAsync(sourceId, destinationId, move: false, overwrite: conflict == ConflictPolicy.Replace, name, item, cancellationToken)
                .ConfigureAwait(false);
            return OpenDriveMapper.File(copy, newParent);
        }
        catch (StorageException exception) when (IsSameFolder(exception))
        {
            return await CopyWithinFolderAsync(api, item, sourceId, newParent, destinationId, name, conflict, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists)
        {
            throw conflict == ConflictPolicy.Replace
                ? StorageException.WrongItemType(newParent, ItemKind.File)
                : StorageException.AlreadyExists(newParent, name, exception);
        }
    }

    /// <summary>
    /// The service copies no file into its own folder ("You cannot move or copy file to same folder"): the copy
    /// is made in a temporary folder and then moved into place - two server-side calls, no data transfer.
    /// </summary>
    private async Task<StorageItem> CopyWithinFolderAsync(
        OpenDriveApi api,
        ItemId item,
        string sourceId,
        ItemId newParent,
        string destinationId,
        string name,
        ConflictPolicy conflict,
        CancellationToken cancellationToken)
    {
        if (conflict != ConflictPolicy.Replace)
        {
            (OdFolder? folder, OdFile? file, _) = await api.ItemByNameAsync(destinationId, name, newParent, cancellationToken).ConfigureAwait(false);
            if (folder is not null || file is not null)
            {
                throw StorageException.AlreadyExists(newParent, name);
            }
        }

        string stagingName = OpenDriveConstants.CopyStagingPrefix + Guid.NewGuid().ToString("N");
        OdFolder staging = await api.CreateFolderAsync(OpenDriveConstants.RootFolderId, stagingName, OpenDriveIds.Root, cancellationToken).ConfigureAwait(false);
        try
        {
            OdFile copy = await api.MoveCopyFileAsync(sourceId, staging.Id, move: false, overwrite: false, name, item, cancellationToken).ConfigureAwait(false);
            try
            {
                OdFile placed = await api.MoveCopyFileAsync(copy.Id, destinationId, move: true, overwrite: conflict == ConflictPolicy.Replace, name, OpenDriveIds.File(copy.Id), cancellationToken)
                    .ConfigureAwait(false);
                return OpenDriveMapper.File(placed, newParent);
            }
            catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists)
            {
                throw conflict == ConflictPolicy.Replace
                    ? StorageException.WrongItemType(newParent, ItemKind.File)
                    : StorageException.AlreadyExists(newParent, name, exception);
            }
        }
        finally
        {
            using var limit = new CancellationTokenSource(OpenDriveConstants.CleanupTimeout);
            try
            {
                await api.RemoveFolderAsync(staging.Id, OpenDriveIds.Folder(staging.Id), limit.Token).ConfigureAwait(false);
            }
            catch (StorageException exception) when (exception.Kind != StorageErrorKind.NotFound)
            {
                OpenDriveLog.CopyStagingCleanupFailed(_logger, exception.Kind, exception);
            }
            catch (StorageException)
            {
                // Gone already.
            }
            catch (OperationCanceledException exception)
            {
                OpenDriveLog.CopyStagingCleanupFailed(_logger, StorageErrorKind.Timeout, exception);
            }
        }
    }

    // ------------------------------------------------------------------------------------------------------
    // Helpers

    /// <summary>
    /// The first of "name", "name (2)", "name (3)", ... that no other item of the folder carries (the service
    /// compares names without regard to case).
    /// </summary>
    internal async Task<string> FreeNameAsync(OpenDriveApi api, string folderId, string name, string? exceptId, CancellationToken cancellationToken)
    {
        ItemId folder = OpenDriveIds.Folder(folderId);
        foreach (string candidate in NameCandidates(name))
        {
            (OdFolder? taken, OdFile? file, bool missing) = await api.ItemByNameAsync(folderId, candidate, folder, cancellationToken).ConfigureAwait(false);
            if (missing)
            {
                throw StorageException.NotFound(folder);
            }

            if ((taken is null || taken.Id == exceptId) && (file is null || file.Id == exceptId))
            {
                return candidate;
            }
        }

        throw StorageException.AlreadyExists(folder, name);
    }

    /// <summary>The name itself, then "stem (2).ext", "stem (3).ext", ...</summary>
    internal static IEnumerable<string> NameCandidates(string name)
    {
        yield return name;
        int dot = name.LastIndexOf('.');
        string stem = dot > 0 ? name[..dot] : name;
        string extension = dot > 0 ? name[dot..] : string.Empty;
        for (int number = 2; number <= OpenDriveConstants.MaxRenameAttempts + 1; number++)
        {
            yield return string.Create(CultureInfo.InvariantCulture, $"{stem} ({number}){extension}");
        }
    }

    /// <summary>Checks a new name against the service's rules.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidName"/>.</exception>
    internal static void CheckName(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        NameProblem problem = OpenDriveConstants.Names.Check(name);
        if (problem != NameProblem.None)
        {
            throw StorageException.InvalidName(name, problem.ToString());
        }

        // "or 4-byte UTF-8" (API guide 5.10): characters outside the basic multilingual plane.
        foreach (char c in name)
        {
            if (char.IsSurrogate(c))
            {
                throw StorageException.InvalidName(name, "the service refuses characters outside the basic multilingual plane");
            }
        }
    }

    private static string RequireFolder(ItemId handle) =>
        OpenDriveIds.Parse(handle) switch
        {
            (OpenDriveItemType.Folder, string id) => id,
            (OpenDriveItemType.File, _) => throw StorageException.WrongItemType(handle, ItemKind.Folder),
            _ => throw StorageException.NotFound(handle),
        };

    private static bool IsSameFolder(StorageException exception) =>
        exception.Kind == StorageErrorKind.AccessDenied
        && exception.ProviderMessage is { } message
        && message.Contains("same folder", StringComparison.OrdinalIgnoreCase);

    private static string InterimName(string name) => ".drivio-rename-" + Guid.NewGuid().ToString("N")[..12] + (name.Length > 200 ? string.Empty : "-" + name);

    private static (long DirUpdateTime, long Offset) ParseListToken(ItemId folder, string token)
    {
        int colon = token.IndexOf(':', StringComparison.Ordinal);
        if (colon > 0
            && long.TryParse(token.AsSpan(0, colon), NumberStyles.Integer, CultureInfo.InvariantCulture, out long time)
            && long.TryParse(token.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out long offset))
        {
            return (time, offset);
        }

        throw StorageException.Conflict(folder, "the continuation token is not one of this provider");
    }

    private static IEnumerable<StorageItem> Map(OdFolderPage page, ItemId folder, bool foldersOnly)
    {
        foreach (OdFolder child in page.Folders)
        {
            yield return OpenDriveMapper.Folder(child, folder);
        }

        if (!foldersOnly)
        {
            foreach (OdFile file in page.Files)
            {
                yield return OpenDriveMapper.File(file, folder);
            }
        }
    }

    private async IAsyncEnumerable<ItemPage> ListRemainderAsync(
        OpenDriveApi api,
        ItemId folder,
        string folderId,
        bool foldersOnly,
        int pageSize,
        HashSet<ItemId> returned,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        OdFolderPage all = await api.ListFolderAsync(folderId, null, 0, foldersOnly, folder, cancellationToken).ConfigureAwait(false);
        List<StorageItem> rest = [.. Map(all, folder, foldersOnly).Where(item => !returned.Contains(item.Id))];
        for (int start = 0; start < rest.Count; start += pageSize)
        {
            yield return new ItemPage(rest.GetRange(start, Math.Min(pageSize, rest.Count - start)), null);
        }

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            OpenDriveLog.Request(_logger, "Listing the rest of a changed folder", folder.Value);
        }
    }
}
