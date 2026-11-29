using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.UlozTo;

/// <summary>One page of the service's folder listing (<c>folder-list</c>).</summary>
internal sealed record UlozToFolderPage(IReadOnlyList<UlozToFolder> Folders, long Total);

/// <summary>One page of the service's file listing (<c>file-list</c>).</summary>
internal sealed record UlozToFilePage(IReadOnlyList<UlozToFile> Files, long Total);

internal sealed partial class UlozToStorageProvider
{
    // ------------------------------------------------------------------ reading the tree

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetItemAsync(ItemId id, CancellationToken cancellationToken)
    {
        UlozToConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        if (!UlozToIds.TryParse(id, out bool isFolder, out string slug))
        {
            return null;
        }

        if (isFolder)
        {
            UlozToFolder? folder = await GetFolderAsync(connection, slug, cancellationToken).ConfigureAwait(false);
            return folder is { IsTrashed: false } ? folder.ToItem(connection.RootSlug) : null;
        }

        UlozToFile? file = await GetFileAsync(connection, slug, cancellationToken).ConfigureAwait(false);
        if (file is not { IsLive: true })
        {
            return null;
        }

        // The digest comes with a download link (the file entity has none); the link is kept for reads.
        string? md5 = _links.GetDigest(slug);
        if (md5 is null && file.ExpireDownload is null)
        {
            try
            {
                md5 = (await GetLinkAsync(connection, slug, fresh: false, cancellationToken).ConfigureAwait(false)).Md5;
            }
            catch (StorageException exception) when (exception.Kind is StorageErrorKind.ContentUnavailable or StorageErrorKind.AccessDenied or StorageErrorKind.NotFound)
            {
                UlozToLog.DigestUnavailable(_logger, id.Value, exception.Kind);
            }
        }

        return file.ToItem(md5);
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetChildAsync(ItemId folder, string name, CancellationToken cancellationToken)
    {
        UlozToConnection connection = RequireConnection();
        ArgumentException.ThrowIfNullOrEmpty(name);
        cancellationToken.ThrowIfCancellationRequested();
        if (!UlozToIds.TryParse(folder, out bool isFolder, out string slug) || !isFolder)
        {
            return null;
        }

        try
        {
            return await FindChildAsync(connection, slug, name, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            return null;
        }
    }

    /// <summary>
    /// The child named <paramref name="name"/> (exact spelling first, then without regard to case), found
    /// with the listings' name search; a folder wins over a file, and of several files the most recently
    /// modified. Fails as not found when the folder does not exist.
    /// </summary>
    internal async Task<StorageItem?> FindChildAsync(UlozToConnection connection, string folderSlug, string name, CancellationToken cancellationToken)
    {
        UlozToFolder? folderMatch = null;
        for (long offset = 0; ;)
        {
            UlozToFolderPage page = await ListFoldersAsync(connection, folderSlug, offset, UlozToConstants.MaxFolderPageSize, "ok", 0, name, cancellationToken).ConfigureAwait(false);
            foreach (UlozToFolder candidate in page.Folders)
            {
                if (candidate.IsTrashed || !string.Equals(candidate.ParentSlug ?? folderSlug, folderSlug, StringComparison.Ordinal))
                {
                    continue;
                }

                if (string.Equals(candidate.Name, name, StringComparison.Ordinal))
                {
                    return candidate.ToItem(connection.RootSlug);
                }

                if (folderMatch is null && string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    folderMatch = candidate;
                }
            }

            offset += page.Folders.Count;
            if (page.Folders.Count == 0 || offset >= page.Total)
            {
                break;
            }
        }

        if (folderMatch is not null)
        {
            return folderMatch.ToItem(connection.RootSlug);
        }

        UlozToFile? exact = null;
        UlozToFile? loose = null;
        for (long offset = 0; ;)
        {
            UlozToFilePage page = await ListFilesAsync(connection, folderSlug, offset, UlozToConstants.MaxFilePageSize, "ok", 0, name, cancellationToken).ConfigureAwait(false);
            foreach (UlozToFile candidate in page.Files)
            {
                if (!candidate.IsLive || !string.Equals(candidate.FolderSlug ?? folderSlug, folderSlug, StringComparison.Ordinal))
                {
                    continue;
                }

                if (string.Equals(candidate.Name, name, StringComparison.Ordinal))
                {
                    exact = Newer(exact, candidate);
                }
                else if (string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    loose = Newer(loose, candidate);
                }
            }

            offset += page.Files.Count;
            if (page.Files.Count == 0 || offset >= page.Total)
            {
                break;
            }
        }

        UlozToFile? match = exact ?? loose;
        return match?.ToItem(_links.GetDigest(match.Slug));

        static UlozToFile Newer(UlozToFile? kept, UlozToFile candidate) =>
            kept is null || (candidate.LastModified ?? candidate.Uploaded) > (kept.LastModified ?? kept.Uploaded) ? candidate : kept;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Folders come first, then files, each through the service's offset paging (500 folders, 1000 files per
    /// request at most). The continuation token is <c>d:{offset}</c> or <c>f:{offset}</c>.
    /// </remarks>
    public async IAsyncEnumerable<ItemPage> ListChildrenAsync(ItemId folder, ListOptions? options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        UlozToConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= ListOptions.Default;
        string slug = FolderSlug(folder);
        int pageSize = Math.Clamp(options.PageSize ?? UlozToConstants.MaxFolderPageSize, 1, UlozToConstants.MaxFolderPageSize);
        (bool files, long offset) = ParseToken(options.ContinuationToken);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        bool yielded = false;

        if (!files)
        {
            while (true)
            {
                UlozToFolderPage page = await ListFoldersAsync(connection, slug, offset, pageSize, "ok", 0, null, cancellationToken, folder).ConfigureAwait(false);
                offset += page.Folders.Count;
                bool last = page.Folders.Count == 0 || offset >= page.Total;
                var items = new List<StorageItem>(page.Folders.Count);
                foreach (UlozToFolder child in page.Folders)
                {
                    if (!child.IsTrashed && seen.Add("d" + child.Slug))
                    {
                        items.Add(child.ToItem(connection.RootSlug));
                    }
                }

                string? next = last ? (options.FoldersOnly ? null : "f:0") : Token("d", offset);
                if (items.Count > 0)
                {
                    yielded = true;
                    yield return new ItemPage(items, next);
                }

                if (last)
                {
                    break;
                }
            }

            offset = 0;
        }

        if (!options.FoldersOnly)
        {
            while (true)
            {
                UlozToFilePage page = await ListFilesAsync(connection, slug, offset, pageSize, "ok", 0, null, cancellationToken, folder).ConfigureAwait(false);
                offset += page.Files.Count;
                bool last = page.Files.Count == 0 || offset >= page.Total;
                var items = new List<StorageItem>(page.Files.Count);
                foreach (UlozToFile child in page.Files)
                {
                    if (child.IsLive && seen.Add("f" + child.Slug))
                    {
                        items.Add(child.ToItem(_links.GetDigest(child.Slug)));
                    }
                }

                if (items.Count > 0)
                {
                    yielded = true;
                    yield return new ItemPage(items, last ? null : Token("f", offset));
                }

                if (last)
                {
                    break;
                }
            }
        }

        if (!yielded)
        {
            yield return ItemPage.Empty;
        }

        static string Token(string phase, long position) => phase + ":" + position.ToString(CultureInfo.InvariantCulture);
    }

    private static (bool Files, long Offset) ParseToken(string? token)
    {
        if (token is null)
        {
            return (false, 0);
        }

        if (token.Length > 2 && token[1] == ':' && token[0] is 'd' or 'f'
            && long.TryParse(token.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out long offset))
        {
            return (token[0] == 'f', offset);
        }

        throw new StorageException(StorageErrorKind.Conflict, "The continuation token of the listing is not one this provider issued.");
    }

    // ------------------------------------------------------------------ service calls of the tree

    /// <summary><c>GET /v6/user/{login}/folder/{slug}</c>; <c>null</c> when the folder does not exist.</summary>
    internal async Task<UlozToFolder?> GetFolderAsync(UlozToConnection connection, string slug, CancellationToken cancellationToken)
    {
        (bool ok, JsonElement? answer) = await connection.Api.TrySendAsync(
            new UlozToRequest(HttpMethod.Get, $"v6/{connection.UserPath}/folder/{UlozToApi.Segment(slug)}", "GET folder") { Item = UlozToIds.Folder(slug) },
            cancellationToken,
            StorageErrorKind.NotFound).ConfigureAwait(false);
        if (!ok)
        {
            return null;
        }

        return answer is { } element ? UlozToFolder.Read(element) ?? throw UlozToErrors.InvalidResponse("GET folder", "is not a folder") : null;
    }

    /// <summary><c>GET /v7/file/{slug}/private</c>; <c>null</c> when the file does not exist.</summary>
    internal async Task<UlozToFile?> GetFileAsync(UlozToConnection connection, string slug, CancellationToken cancellationToken, string? uploadToken = null)
    {
        (bool ok, JsonElement? answer) = await connection.Api.TrySendAsync(
            new UlozToRequest(HttpMethod.Get, $"v7/file/{UlozToApi.Segment(slug)}/private", "GET file") { Item = UlozToIds.File(slug), UploadToken = uploadToken },
            cancellationToken,
            StorageErrorKind.NotFound,
            StorageErrorKind.ContentUnavailable).ConfigureAwait(false);
        if (!ok)
        {
            return null;
        }

        return answer is { } element ? UlozToFile.Read(element) ?? throw UlozToErrors.InvalidResponse("GET file", "is not a file") : null;
    }

    /// <summary>One page of <c>GET /v9/user/{login}/folder/{slug}/folder-list</c>.</summary>
    internal async Task<UlozToFolderPage> ListFoldersAsync(
        UlozToConnection connection,
        string slug,
        long offset,
        int limit,
        string? status,
        int depth,
        string? search,
        CancellationToken cancellationToken,
        ItemId? item = null)
    {
        var query = new List<KeyValuePair<string, string>>
        {
            UlozToApi.Q("offset", offset),
            UlozToApi.Q("limit", Math.Clamp(limit, 1, UlozToConstants.MaxFolderPageSize)),
            UlozToApi.Q("sort", "name"),
        };
        if (status is not null)
        {
            query.Add(UlozToApi.Q("status", status));
        }

        if (depth != 0)
        {
            query.Add(UlozToApi.Q("depth", depth));
        }

        if (search is not null)
        {
            query.Add(UlozToApi.Q("search_query", search));
        }

        JsonElement answer = await connection.Api.SendAsync(
            new UlozToRequest(HttpMethod.Get, $"v9/{connection.UserPath}/folder/{UlozToApi.Segment(slug)}/folder-list", "GET folder list")
            {
                Query = query,
                Item = item ?? UlozToIds.Folder(slug),
            },
            cancellationToken).ConfigureAwait(false) ?? throw UlozToErrors.InvalidResponse("GET folder list", "is empty");

        var folders = new List<UlozToFolder>();
        foreach (JsonElement element in UlozToJson.GetArray(answer, "subfolders"))
        {
            if (UlozToFolder.Read(element) is { } folder && !string.Equals(folder.Slug, slug, StringComparison.Ordinal))
            {
                folders.Add(folder);
            }
        }

        return new UlozToFolderPage(folders, Total(answer, offset, folders.Count));
    }

    /// <summary>One page of <c>GET /v8/user/{login}/folder/{slug}/file-list</c>.</summary>
    internal async Task<UlozToFilePage> ListFilesAsync(
        UlozToConnection connection,
        string slug,
        long offset,
        int limit,
        string? status,
        int depth,
        string? search,
        CancellationToken cancellationToken,
        ItemId? item = null)
    {
        var query = new List<KeyValuePair<string, string>>
        {
            UlozToApi.Q("offset", offset),
            UlozToApi.Q("limit", Math.Clamp(limit, 1, UlozToConstants.MaxFilePageSize)),
            UlozToApi.Q("sort", "name"),
        };
        if (status is not null)
        {
            query.Add(UlozToApi.Q("status", status));
        }

        if (depth != 0)
        {
            query.Add(UlozToApi.Q("depth", depth));
        }

        if (search is not null)
        {
            query.Add(UlozToApi.Q("search_query", search));
        }

        JsonElement answer = await connection.Api.SendAsync(
            new UlozToRequest(HttpMethod.Get, $"v8/{connection.UserPath}/folder/{UlozToApi.Segment(slug)}/file-list", "GET file list")
            {
                Query = query,
                Item = item ?? UlozToIds.Folder(slug),
            },
            cancellationToken).ConfigureAwait(false) ?? throw UlozToErrors.InvalidResponse("GET file list", "is empty");

        var files = new List<UlozToFile>();
        foreach (JsonElement element in UlozToJson.GetArray(answer, "items"))
        {
            if (UlozToFile.Read(element) is { } file)
            {
                files.Add(file);
            }
        }

        return new UlozToFilePage(files, Total(answer, offset, files.Count));
    }

    /// <summary>The total count of a listing from its <c>metadata</c>; without one, a short page ends the listing.</summary>
    private static long Total(JsonElement answer, long offset, int count) =>
        UlozToJson.GetObject(answer, "metadata") is { } metadata && UlozToJson.GetInt64(metadata, "items_count") is { } total
            ? total
            : offset + count;

    // ------------------------------------------------------------------ changing the tree

    /// <inheritdoc />
    public async Task<StorageItem> CreateFolderAsync(ItemId parent, string name, CancellationToken cancellationToken)
    {
        UlozToConnection connection = RequireConnection();
        ArgumentException.ThrowIfNullOrEmpty(name);
        cancellationToken.ThrowIfCancellationRequested();
        string parentSlug = FolderSlug(parent);
        CheckName(name);
        if (await FindChildAsync(connection, parentSlug, name, cancellationToken).ConfigureAwait(false) is not null)
        {
            throw StorageException.AlreadyExists(parent, name);
        }

        return await CreateFolderCoreAsync(connection, parentSlug, name, cancellationToken).ConfigureAwait(false);
    }

    private async Task<StorageItem> CreateFolderCoreAsync(UlozToConnection connection, string parentSlug, string name, CancellationToken cancellationToken)
    {
        byte[] body = UlozToJson.Write(writer =>
        {
            writer.WriteString("name", name);
            writer.WriteString("parent_folder_slug", parentSlug);
        });
        JsonElement answer = await connection.Api.SendAsync(
            new UlozToRequest(HttpMethod.Post, $"v6/{connection.UserPath}/folder", "POST folder") { Json = body, Item = UlozToIds.Folder(parentSlug) },
            cancellationToken).ConfigureAwait(false) ?? throw UlozToErrors.InvalidResponse("POST folder", "is empty");
        UlozToFolder folder = UlozToFolder.Read(answer) ?? throw UlozToErrors.InvalidResponse("POST folder", "is not a folder");
        return folder.ToItem(connection.RootSlug);
    }

    /// <inheritdoc />
    public async Task<StorageItem> MoveAsync(ItemId item, ItemId newParent, string newName, MoveOptions? options, CancellationToken cancellationToken)
    {
        UlozToConnection connection = RequireConnection();
        ArgumentException.ThrowIfNullOrEmpty(newName);
        cancellationToken.ThrowIfCancellationRequested();
        options ??= MoveOptions.Default;
        (bool isFolder, string slug) = ParseId(item);
        string targetSlug = FolderSlug(newParent);
        CheckName(newName);
        if (isFolder && string.Equals(slug, connection.RootSlug, StringComparison.Ordinal))
        {
            throw StorageException.AccessDenied("move the root folder", item);
        }

        return isFolder
            ? await MoveFolderAsync(connection, item, slug, targetSlug, newName, options.Conflict, cancellationToken).ConfigureAwait(false)
            : await MoveFileAsync(connection, item, slug, targetSlug, newName, options.Conflict, cancellationToken).ConfigureAwait(false);
    }

    private async Task<StorageItem> MoveFileAsync(UlozToConnection connection, ItemId item, string slug, string targetSlug, string newName, ConflictPolicy conflict, CancellationToken cancellationToken)
    {
        UlozToFile file = await GetFileAsync(connection, slug, cancellationToken).ConfigureAwait(false) is { IsLive: true } live
            ? live
            : throw StorageException.NotFound(item);
        if (string.Equals(file.FolderSlug, targetSlug, StringComparison.Ordinal) && string.Equals(file.Name, newName, StringComparison.Ordinal))
        {
            return file.ToItem(_links.GetDigest(slug));
        }

        StorageItem? taken = await FindChildAsync(connection, targetSlug, newName, cancellationToken).ConfigureAwait(false);
        StorageItem? replaced = null;
        if (taken is not null && taken.Id != item)
        {
            switch (conflict)
            {
                case ConflictPolicy.Fail:
                    throw StorageException.AlreadyExists(UlozToIds.Folder(targetSlug), newName);
                case ConflictPolicy.Rename:
                    newName = await FreeNameAsync(connection, targetSlug, newName, cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    if (taken.IsFolder)
                    {
                        throw StorageException.WrongItemType(taken.Id, ItemKind.File);
                    }

                    // The service may keep two files of one name; the old one goes to the trash first so that the
                    // name is free, and comes back when the move fails.
                    await TrashFileAsync(connection, FileSlug(taken.Id), cancellationToken).ConfigureAwait(false);
                    replaced = taken;
                    break;
            }
        }

        try
        {
            byte[] body = UlozToJson.Write(writer =>
            {
                if (!string.Equals(file.Name, newName, StringComparison.Ordinal))
                {
                    writer.WriteString("name", newName);
                }

                if (!string.Equals(file.FolderSlug, targetSlug, StringComparison.Ordinal))
                {
                    writer.WriteString("folder_slug", targetSlug);
                }
            });
            UlozToFile moved = await UpdateFileAsync(connection, slug, body, null, cancellationToken).ConfigureAwait(false);
            return moved.ToItem(_links.GetDigest(slug));
        }
        catch (StorageException) when (replaced is not null)
        {
            await RestoreAfterFailureAsync(connection, FileSlug(replaced.Id)).ConfigureAwait(false);
            throw;
        }
    }

    private async Task RestoreAfterFailureAsync(UlozToConnection connection, string slug)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await connection.Api.SendAsync(
                new UlozToRequest(HttpMethod.Post, $"v5/file/private/trash-restore/file/{UlozToApi.Segment(slug)}", "POST trash restore") { Item = UlozToIds.File(slug) },
                timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is StorageException or OperationCanceledException)
        {
            UlozToLog.ReplaceRollbackFailed(_logger, (exception as StorageException)?.Kind ?? StorageErrorKind.Timeout, exception);
        }
    }

    /// <summary><c>PATCH /v8/file/{slug}/private</c> with the given body.</summary>
    internal async Task<UlozToFile> UpdateFileAsync(UlozToConnection connection, string slug, byte[] body, string? uploadToken, CancellationToken cancellationToken)
    {
        JsonElement answer = await connection.Api.SendAsync(
            new UlozToRequest(HttpMethod.Patch, $"v8/file/{UlozToApi.Segment(slug)}/private", "PATCH file")
            {
                Json = body,
                Item = UlozToIds.File(slug),
                UploadToken = uploadToken,
            },
            cancellationToken).ConfigureAwait(false) ?? throw UlozToErrors.InvalidResponse("PATCH file", "is empty");
        return UlozToFile.Read(answer) ?? throw UlozToErrors.InvalidResponse("PATCH file", "is not a file");
    }

    private async Task<StorageItem> MoveFolderAsync(UlozToConnection connection, ItemId item, string slug, string targetSlug, string newName, ConflictPolicy conflict, CancellationToken cancellationToken)
    {
        UlozToFolder folder = await GetFolderAsync(connection, slug, cancellationToken).ConfigureAwait(false) is { IsTrashed: false } live
            ? live
            : throw StorageException.NotFound(item);
        bool sameParent = string.Equals(folder.ParentSlug, targetSlug, StringComparison.Ordinal);
        if (sameParent && string.Equals(folder.Name, newName, StringComparison.Ordinal))
        {
            return folder.ToItem(connection.RootSlug);
        }

        if (!sameParent)
        {
            await CheckNotBelowAsync(connection, item, slug, targetSlug, cancellationToken).ConfigureAwait(false);
        }

        StorageItem? taken = await FindChildAsync(connection, targetSlug, newName, cancellationToken).ConfigureAwait(false);
        if (taken is not null && taken.Id != item)
        {
            switch (conflict)
            {
                case ConflictPolicy.Fail:
                    throw StorageException.AlreadyExists(UlozToIds.Folder(targetSlug), newName);
                case ConflictPolicy.Rename:
                    newName = await FreeNameAsync(connection, targetSlug, newName, cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    throw StorageException.WrongItemType(taken.Id, taken.IsFolder ? ItemKind.File : ItemKind.Folder);
            }
        }

        bool rename = !string.Equals(folder.Name, newName, StringComparison.Ordinal);
        if (sameParent)
        {
            await RenameFolderAsync(connection, slug, newName, cancellationToken).ConfigureAwait(false);
        }
        else if (!rename)
        {
            await MoveFolderCoreAsync(connection, slug, targetSlug, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // Two calls: the folder must never meet a sibling of the same name on its way (the service refuses
            // a move onto a taken name), so it travels under whichever name is free where it is.
            if (await FindChildAsync(connection, targetSlug, folder.Name, cancellationToken).ConfigureAwait(false) is null)
            {
                await MoveFolderCoreAsync(connection, slug, targetSlug, cancellationToken).ConfigureAwait(false);
                await RenameFolderAsync(connection, slug, newName, cancellationToken).ConfigureAwait(false);
            }
            else if (await FindChildAsync(connection, folder.ParentSlug ?? connection.RootSlug, newName, cancellationToken).ConfigureAwait(false) is null)
            {
                await RenameFolderAsync(connection, slug, newName, cancellationToken).ConfigureAwait(false);
                await MoveFolderCoreAsync(connection, slug, targetSlug, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                string transit = newName + " ~" + Guid.NewGuid().ToString("N")[..8];
                await RenameFolderAsync(connection, slug, transit, cancellationToken).ConfigureAwait(false);
                await MoveFolderCoreAsync(connection, slug, targetSlug, cancellationToken).ConfigureAwait(false);
                await RenameFolderAsync(connection, slug, newName, cancellationToken).ConfigureAwait(false);
            }
        }

        UlozToFolder moved = await GetFolderAsync(connection, slug, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        return moved.ToItem(connection.RootSlug);
    }

    /// <summary>Fails with <see cref="StorageErrorKind.Conflict"/> when <paramref name="targetSlug"/> is the folder itself or lies below it.</summary>
    private async Task CheckNotBelowAsync(UlozToConnection connection, ItemId item, string slug, string targetSlug, CancellationToken cancellationToken)
    {
        string? current = targetSlug;
        for (int depth = 0; current is not null && depth < 1000; depth++)
        {
            if (string.Equals(current, slug, StringComparison.Ordinal))
            {
                throw StorageException.Conflict(item, "a folder cannot be moved into itself or below itself");
            }

            if (string.Equals(current, connection.RootSlug, StringComparison.Ordinal))
            {
                return;
            }

            UlozToFolder? folder = await GetFolderAsync(connection, current, cancellationToken).ConfigureAwait(false);
            if (folder is null || folder.IsTrashed)
            {
                throw StorageException.NotFound(UlozToIds.Folder(targetSlug));
            }

            current = folder.ParentSlug;
        }
    }

    private async Task RenameFolderAsync(UlozToConnection connection, string slug, string name, CancellationToken cancellationToken)
    {
        byte[] body = UlozToJson.Write(writer => writer.WriteString("name", name));
        await connection.Api.SendAsync(
            new UlozToRequest(HttpMethod.Patch, $"v7/{connection.UserPath}/folder/{UlozToApi.Segment(slug)}", "PATCH folder") { Json = body, Item = UlozToIds.Folder(slug) },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task MoveFolderCoreAsync(UlozToConnection connection, string slug, string targetSlug, CancellationToken cancellationToken)
    {
        byte[] body = UlozToJson.Write(writer =>
        {
            UlozToJson.WriteStrings(writer, "slugs", [slug]);
            writer.WriteString("parent_folder_slug", targetSlug);
        });
        await connection.Api.SendAsync(
            new UlozToRequest(HttpMethod.Patch, $"v6/{connection.UserPath}/folder-list/parent-folder", "PATCH folder parent") { Json = body, Item = UlozToIds.Folder(slug) },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A name that is free in the folder: <c>name (2).ext</c>, <c>name (3).ext</c>, ...</summary>
    internal async Task<string> FreeNameAsync(UlozToConnection connection, string folderSlug, string name, CancellationToken cancellationToken)
    {
        string stem = Path.GetFileNameWithoutExtension(name);
        string extension = Path.GetExtension(name);
        if (stem.Length == 0)
        {
            (stem, extension) = (name, string.Empty);
        }

        for (int index = 2; index < UlozToConstants.MaxRenameAttempts + 2; index++)
        {
            string candidate = string.Create(CultureInfo.InvariantCulture, $"{stem} ({index}){extension}");
            if (await FindChildAsync(connection, folderSlug, candidate, cancellationToken).ConfigureAwait(false) is null)
            {
                return candidate;
            }
        }

        throw StorageException.AlreadyExists(UlozToIds.Folder(folderSlug), name);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Files only: <c>POST /v8/file-list/copy</c> copies into the destination folder under the source's name,
    /// and a different name is set afterwards.
    /// </remarks>
    public async Task<StorageItem> CopyAsync(ItemId item, ItemId newParent, string newName, CopyOptions? options, CancellationToken cancellationToken)
    {
        UlozToConnection connection = RequireConnection();
        ArgumentException.ThrowIfNullOrEmpty(newName);
        cancellationToken.ThrowIfCancellationRequested();
        options ??= CopyOptions.Default;
        (bool isFolder, string slug) = ParseId(item);
        if (isFolder)
        {
            throw StorageException.NotSupported("copying a folder");
        }

        string targetSlug = FolderSlug(newParent);
        CheckName(newName);
        if (await GetFileAsync(connection, slug, cancellationToken).ConfigureAwait(false) is not { IsLive: true })
        {
            throw StorageException.NotFound(item);
        }

        StorageItem? taken = await FindChildAsync(connection, targetSlug, newName, cancellationToken).ConfigureAwait(false);
        StorageItem? replaced = null;
        if (taken is not null)
        {
            switch (options.Conflict)
            {
                case ConflictPolicy.Fail:
                    throw StorageException.AlreadyExists(newParent, newName);
                case ConflictPolicy.Rename:
                    newName = await FreeNameAsync(connection, targetSlug, newName, cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    if (taken.IsFolder)
                    {
                        throw StorageException.WrongItemType(taken.Id, ItemKind.File);
                    }

                    replaced = taken;
                    break;
            }
        }

        byte[] body = UlozToJson.Write(writer =>
        {
            UlozToJson.WriteStrings(writer, "slugs", [slug]);
            writer.WriteString("folder_slug", targetSlug);
        });
        JsonElement answer = await connection.Api.SendAsync(
            new UlozToRequest(HttpMethod.Post, "v8/file-list/copy", "POST copy") { Json = body, Item = item },
            cancellationToken).ConfigureAwait(false) ?? throw UlozToErrors.InvalidResponse("POST copy", "is empty");
        UlozToFile copy = (answer.ValueKind == JsonValueKind.Array ? answer.EnumerateArray().Select(UlozToFile.Read).FirstOrDefault(file => file is not null) : null)
            ?? throw UlozToErrors.InvalidResponse("POST copy", "names no copy");

        if (replaced is not null)
        {
            await ReplaceCleanupAsync(connection, replaced).ConfigureAwait(false);
        }

        if (!string.Equals(copy.Name, newName, StringComparison.Ordinal))
        {
            copy = await UpdateFileAsync(connection, copy.Slug, UlozToJson.Write(writer => writer.WriteString("name", newName)), null, cancellationToken).ConfigureAwait(false);
        }

        if (_links.GetDigest(slug) is { } md5)
        {
            _links.SetDigest(copy.Slug, md5);
        }

        return copy.ToItem(_links.GetDigest(copy.Slug));
    }

    /// <summary>Moves a file that new content replaced to the trash; a failure is logged, both files then stay.</summary>
    internal async Task ReplaceCleanupAsync(UlozToConnection connection, StorageItem replaced)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            await TrashFileAsync(connection, FileSlug(replaced.Id), timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is StorageException or OperationCanceledException)
        {
            UlozToLog.ReplaceCleanupFailed(_logger, (exception as StorageException)?.Kind ?? StorageErrorKind.Timeout, exception);
        }
    }

    // ------------------------------------------------------------------ delete

    /// <inheritdoc />
    /// <remarks>
    /// Documented service behaviour: deleting a live file moves it to the trash and deleting a trashed file
    /// removes it for good; deleting a folder removes the folder structure and moves its files to the trash.
    /// The state is read first, so that a repeated ordinary delete never purges what is already in the trash.
    /// </remarks>
    public async Task DeleteAsync(ItemId item, DeleteOptions? options, CancellationToken cancellationToken)
    {
        UlozToConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= DeleteOptions.Default;
        (bool isFolder, string slug) = ParseId(item);
        bool permanent = options.Mode == DeleteMode.Permanent;
        if (!isFolder)
        {
            UlozToFile? file = await GetFileAsync(connection, slug, cancellationToken).ConfigureAwait(false);
            if (file is null || file.IsIncomplete)
            {
                return;
            }

            if (!file.IsInTrash)
            {
                await DeleteFileOnceAsync(connection, slug, cancellationToken).ConfigureAwait(false);
            }

            if (permanent)
            {
                await DeleteFileOnceAsync(connection, slug, cancellationToken).ConfigureAwait(false);
            }

            _links.Remove(slug);
            return;
        }

        if (string.Equals(slug, connection.RootSlug, StringComparison.Ordinal))
        {
            throw StorageException.AccessDenied("delete the root folder", item);
        }

        UlozToFolder? folder = await GetFolderAsync(connection, slug, cancellationToken).ConfigureAwait(false);
        if (folder is null || folder.Status == "del")
        {
            return;
        }

        if (folder.IsTrashed)
        {
            if (permanent)
            {
                await PurgeFolderAsync(connection, slug, "trash", cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        if (!options.Recursive && !await IsEmptyAsync(connection, slug, cancellationToken).ConfigureAwait(false))
        {
            throw StorageException.NotEmpty(item);
        }

        if (permanent)
        {
            // Purge the files first (the folder delete would only move them to the trash), then the folders.
            await PurgeFilesBelowAsync(connection, slug, "ok", cancellationToken).ConfigureAwait(false);
            await DeleteFolderOnceAsync(connection, slug, cancellationToken).ConfigureAwait(false);
            await PurgeFolderAsync(connection, slug, "trash", cancellationToken).ConfigureAwait(false);
            return;
        }

        await DeleteFolderOnceAsync(connection, slug, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> IsEmptyAsync(UlozToConnection connection, string slug, CancellationToken cancellationToken)
    {
        UlozToFolderPage folders = await ListFoldersAsync(connection, slug, 0, 1, "ok", 0, null, cancellationToken).ConfigureAwait(false);
        if (folders.Folders.Any(folder => !folder.IsTrashed))
        {
            return false;
        }

        UlozToFilePage files = await ListFilesAsync(connection, slug, 0, 1, "ok", 0, null, cancellationToken).ConfigureAwait(false);
        return !files.Files.Any(file => file.IsLive);
    }

    /// <summary>Moves a live file to the trash (state checked first; nothing happens to a file already there).</summary>
    internal async Task TrashFileAsync(UlozToConnection connection, string slug, CancellationToken cancellationToken)
    {
        if (await GetFileAsync(connection, slug, cancellationToken).ConfigureAwait(false) is { IsLive: true })
        {
            await DeleteFileOnceAsync(connection, slug, cancellationToken).ConfigureAwait(false);
        }

        _links.Remove(slug);
    }

    /// <summary><c>DELETE /v6/file/{slug}/private</c>; a file that is gone counts as deleted.</summary>
    internal async Task DeleteFileOnceAsync(UlozToConnection connection, string slug, CancellationToken cancellationToken)
    {
        await connection.Api.TrySendAsync(
            new UlozToRequest(HttpMethod.Delete, $"v6/file/{UlozToApi.Segment(slug)}/private", "DELETE file") { Item = UlozToIds.File(slug) },
            cancellationToken,
            StorageErrorKind.NotFound).ConfigureAwait(false);
    }

    /// <summary><c>DELETE /v5/user/{login}/folder/{slug}</c>; a folder that is gone counts as deleted.</summary>
    internal async Task DeleteFolderOnceAsync(UlozToConnection connection, string slug, CancellationToken cancellationToken)
    {
        await connection.Api.TrySendAsync(
            new UlozToRequest(HttpMethod.Delete, $"v5/{connection.UserPath}/folder/{UlozToApi.Segment(slug)}", "DELETE folder") { Item = UlozToIds.Folder(slug) },
            cancellationToken,
            StorageErrorKind.NotFound).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes a trashed folder for good: the files below it (in the trash) are purged with the bulk delete,
    /// then the folder is deleted once more. The second folder delete mirrors the documented behaviour of
    /// files (inferred for folders).
    /// </summary>
    internal async Task PurgeFolderAsync(UlozToConnection connection, string slug, string fileStatus, CancellationToken cancellationToken)
    {
        await PurgeFilesBelowAsync(connection, slug, fileStatus, cancellationToken).ConfigureAwait(false);
        await DeleteFolderOnceAsync(connection, slug, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Purges every file at any depth below a folder that has the given status: trashed files need one bulk
    /// delete, live files two (the first moves them to the trash).
    /// </summary>
    private async Task PurgeFilesBelowAsync(UlozToConnection connection, string slug, string status, CancellationToken cancellationToken)
    {
        var purgedBefore = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            UlozToFilePage page = await ListFilesAsync(connection, slug, 0, UlozToConstants.MaxFilePageSize, status, -1, null, cancellationToken).ConfigureAwait(false);
            string[] slugs = [.. page.Files.Where(file => !file.IsIncomplete).Select(file => file.Slug)];
            if (slugs.Length == 0)
            {
                return;
            }

            if (slugs.Any(purgedBefore.Contains))
            {
                // The listing still shows files that were deleted: never loop on a service that keeps them.
                throw new StorageException(StorageErrorKind.Transient, "Uloz.to kept files that were deleted for good; the purge can be repeated later.")
                {
                    ItemId = UlozToIds.Folder(slug),
                };
            }

            purgedBefore.UnionWith(slugs);
            int rounds = status == "ok" ? 2 : 1;
            for (int round = 0; round < rounds; round++)
            {
                await BulkDeleteFilesAsync(connection, slugs, cancellationToken).ConfigureAwait(false);
            }

            foreach (string purged in slugs)
            {
                _links.Remove(purged);
            }

            if (page.Files.Count < UlozToConstants.MaxFilePageSize && page.Total <= page.Files.Count)
            {
                return;
            }
        }
    }

    /// <summary><c>DELETE /v5/file-list/private</c> for up to 1000 files.</summary>
    internal async Task BulkDeleteFilesAsync(UlozToConnection connection, IReadOnlyList<string> slugs, CancellationToken cancellationToken)
    {
        for (int start = 0; start < slugs.Count; start += UlozToConstants.MaxBulkSlugs)
        {
            IEnumerable<string> chunk = slugs.Skip(start).Take(UlozToConstants.MaxBulkSlugs);
            byte[] body = UlozToJson.Write(writer => UlozToJson.WriteStrings(writer, "slugs", chunk));
            await connection.Api.SendAsync(
                new UlozToRequest(HttpMethod.Delete, "v5/file-list/private", "DELETE file list") { Json = body },
                cancellationToken).ConfigureAwait(false);
        }
    }
}
