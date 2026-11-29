using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Drivio.Core.Storage;
using Drivio.Providers.Box.Api;
using Drivio.Providers.Box.Http;

namespace Drivio.Providers.Box;

internal sealed partial class BoxStorageProvider
{
    private const int SetTimesUnknown = 0;
    private const int SetTimesByUpdate = 1;
    private const int SetTimesByUpload = 2;

    /// <inheritdoc />
    public async ValueTask<StorageItem> GetRootAsync(CancellationToken cancellationToken)
    {
        Connection connection = Require();
        BoxItem root = await GetBoxItemAsync(connection, BoxRef.Root, BoxConstants.ItemFields, "Reading the root folder", cancellationToken).ConfigureAwait(false);
        return connection.Mapper.Map(root);
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetItemAsync(ItemId id, CancellationToken cancellationToken)
    {
        BoxRef reference = BoxIds.Parse(id, nameof(id));
        Connection connection = Require();
        BoxResult<BoxItem> result = await TryGetBoxItemAsync(connection, reference, BoxConstants.ItemFields, cancellationToken).ConfigureAwait(false);
        if (result.Error is { } error)
        {
            if (error.Status == 404 || BoxErrors.KindOf(error) == StorageErrorKind.NotFound)
            {
                return null;
            }

            throw BoxErrors.ToException(error, "Reading an item", id);
        }

        BoxItem item = result.Value!;
        return BoxMapper.IsActive(item) ? connection.Mapper.Map(item) : null;
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetChildAsync(ItemId folder, string name, CancellationToken cancellationToken)
    {
        BoxRef parent = BoxIds.Parse(folder, nameof(folder));
        ArgumentException.ThrowIfNullOrEmpty(name);
        Connection connection = Require();
        cancellationToken.ThrowIfCancellationRequested();
        if (parent.Type != BoxItemType.Folder || Names.Check(name) != NameProblem.None)
        {
            // A file has no children, and a name the service rejects cannot exist there.
            return null;
        }

        // The upload pre-check names the item that holds a name: one request instead of a listing.
        BoxResult<BoxItem> check = await PreflightAsync(connection, parent.Id, name, null, cancellationToken).ConfigureAwait(false);
        if (check.Error is not { } error)
        {
            return null;
        }

        if (error.IsNameConflict)
        {
            foreach (BoxConflict conflict in error.Conflicts)
            {
                BoxResult<BoxItem> found = await TryGetBoxItemAsync(connection, new BoxRef(conflict.Type, conflict.Id), BoxConstants.ItemFields, cancellationToken).ConfigureAwait(false);
                if (found.Ok && BoxMapper.IsActive(found.Value!) && string.Equals(found.Value!.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    return connection.Mapper.Map(found.Value!);
                }

                if (found.Error is { } lookupError && lookupError.Status != 404)
                {
                    throw BoxErrors.ToException(lookupError, "Reading an item", conflict.ItemId);
                }
            }

            return await FindByListingAsync(connection, folder, name, cancellationToken).ConfigureAwait(false);
        }

        StorageErrorKind kind = BoxErrors.KindOf(error);
        switch (kind)
        {
            case StorageErrorKind.NotFound or StorageErrorKind.InvalidName:
                return null;
            case StorageErrorKind.AccessDenied or StorageErrorKind.QuotaExceeded or StorageErrorKind.TooLarge or StorageErrorKind.Locked:
                // The pre-check also asks for the right to upload; a viewer finds the name by listing.
                BoxLog.LookupByListing(_logger, kind);
                return await FindByListingAsync(connection, folder, name, cancellationToken).ConfigureAwait(false);
            default:
                throw BoxErrors.ToException(error, "Looking up a name", folder);
        }
    }

    /// <inheritdoc />
    public IAsyncEnumerable<ItemPage> ListChildrenAsync(ItemId folder, ListOptions? options, CancellationToken cancellationToken)
    {
        BoxRef reference = BoxIds.Parse(folder, nameof(folder));
        return ListCoreAsync(reference, folder, options ?? ListOptions.Default, cancellationToken);
    }

    private async IAsyncEnumerable<ItemPage> ListCoreAsync(BoxRef reference, ItemId folder, ListOptions options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Connection connection = Require();
        cancellationToken.ThrowIfCancellationRequested();
        if (reference.Type != BoxItemType.Folder)
        {
            throw StorageException.WrongItemType(folder, ItemKind.Folder);
        }

        int limit = Math.Clamp(options.PageSize ?? BoxConstants.MaxPageSize, 1, BoxConstants.MaxPageSize);
        string? marker = options.ContinuationToken;
        do
        {
            string query = string.Create(
                CultureInfo.InvariantCulture,
                $"{reference.Path}/items?fields={BoxConstants.ItemFields}&limit={limit}&usemarker=true");
            if (!string.IsNullOrEmpty(marker))
            {
                query += "&marker=" + Uri.EscapeDataString(marker);
            }

            BoxResult<BoxItemPage> result = await connection.Http.TrySendAsync(
                HttpMethod.Get,
                _endpoints.ApiUri(query),
                null,
                BoxJsonContext.Default.BoxItemPage,
                cancellationToken).ConfigureAwait(false);
            if (result.Error is { } error)
            {
                if (error.Status == 400 && !string.IsNullOrEmpty(marker))
                {
                    throw new StorageException(StorageErrorKind.Conflict, "The listing cannot be continued from this position; it has to start again.")
                    {
                        ItemId = folder,
                        ProviderCode = error.Code,
                        ProviderMessage = error.Message,
                    };
                }

                throw BoxErrors.ToException(error, "Listing a folder", folder);
            }

            BoxItemPage page = result.Value!;
            var items = new List<StorageItem>(page.Entries?.Count ?? 0);
            foreach (BoxItem entry in page.Entries ?? [])
            {
                if (BoxMapper.TypeOf(entry) is not { } type || string.IsNullOrEmpty(entry.Id) || !BoxMapper.IsActive(entry))
                {
                    continue;
                }

                if (options.FoldersOnly && type != BoxItemType.Folder)
                {
                    continue;
                }

                items.Add(connection.Mapper.Map(entry));
            }

            string? next = string.IsNullOrEmpty(page.NextMarker) || page.NextMarker == marker ? null : page.NextMarker;
            yield return new ItemPage(items, next);
            marker = next;
        }
        while (marker is not null);
    }

    /// <inheritdoc />
    public async Task<StorageItem> CreateFolderAsync(ItemId parent, string name, CancellationToken cancellationToken)
    {
        BoxRef folder = BoxIds.Parse(parent, nameof(parent));
        ArgumentException.ThrowIfNullOrEmpty(name);
        Connection connection = Require();
        cancellationToken.ThrowIfCancellationRequested();
        if (folder.Type != BoxItemType.Folder)
        {
            throw StorageException.WrongItemType(parent, ItemKind.Folder);
        }

        CheckName(name);
        var body = new JsonObject { ["name"] = name, ["parent"] = new JsonObject { ["id"] = folder.Id } };
        BoxResult<BoxItem> result = await connection.Http.TrySendAsync(
            HttpMethod.Post,
            _endpoints.ApiUri("folders?fields=" + BoxConstants.ItemFields),
            body,
            BoxJsonContext.Default.BoxItem,
            cancellationToken).ConfigureAwait(false);
        if (result.Error is { } error)
        {
            if (error.IsNameConflict)
            {
                throw StorageException.AlreadyExists(parent, name);
            }

            throw BoxErrors.ToException(error, "Creating a folder", parent);
        }

        return connection.Mapper.Map(result.Value!);
    }

    /// <inheritdoc />
    public async Task<StorageItem> MoveAsync(ItemId item, ItemId newParent, string newName, MoveOptions? options, CancellationToken cancellationToken)
    {
        BoxRef source = BoxIds.Parse(item, nameof(item));
        BoxRef target = BoxIds.Parse(newParent, nameof(newParent));
        ArgumentException.ThrowIfNullOrEmpty(newName);
        options ??= MoveOptions.Default;
        Connection connection = Require();
        cancellationToken.ThrowIfCancellationRequested();
        if (source.IsRoot)
        {
            throw StorageException.AccessDenied("moving the root folder", item);
        }

        if (target.Type != BoxItemType.Folder)
        {
            throw StorageException.WrongItemType(newParent, ItemKind.Folder);
        }

        if (source == target)
        {
            throw StorageException.Conflict(item, "a folder cannot be moved into itself");
        }

        CheckName(newName);
        string name = newName;
        bool replaced = false;
        for (int attempt = 0; ; attempt++)
        {
            var body = new JsonObject { ["name"] = name, ["parent"] = new JsonObject { ["id"] = target.Id } };
            BoxResult<BoxItem> result = await connection.Http.TrySendAsync(
                HttpMethod.Put,
                _endpoints.ApiUri(source.Path + "?fields=" + BoxConstants.ItemFields),
                body,
                BoxJsonContext.Default.BoxItem,
                cancellationToken,
                request => IfMatch(request, options.IfVersion)).ConfigureAwait(false);
            if (result.Ok)
            {
                return connection.Mapper.Map(result.Value!);
            }

            BoxError error = result.Error!;
            if (!error.IsNameConflict)
            {
                throw BoxErrors.ToException(error, "Moving an item", item);
            }

            switch (options.Conflict)
            {
                case ConflictPolicy.Replace when !replaced:
                    await RemoveConflictAsync(connection, source, target, name, error, cancellationToken).ConfigureAwait(false);
                    replaced = true;
                    continue;
                case ConflictPolicy.Rename when attempt < BoxConstants.MaxRenameAttempts:
                    name = Candidate(newName, attempt + 1);
                    continue;
                default:
                    throw StorageException.AlreadyExists(newParent, name);
            }
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> CopyAsync(ItemId item, ItemId newParent, string newName, CopyOptions? options, CancellationToken cancellationToken)
    {
        BoxRef source = BoxIds.Parse(item, nameof(item));
        BoxRef target = BoxIds.Parse(newParent, nameof(newParent));
        ArgumentException.ThrowIfNullOrEmpty(newName);
        options ??= CopyOptions.Default;
        Connection connection = Require();
        cancellationToken.ThrowIfCancellationRequested();
        if (source.Type == BoxItemType.WebLink)
        {
            throw StorageException.NotSupported("copying a web link");
        }

        if (target.Type != BoxItemType.Folder)
        {
            throw StorageException.WrongItemType(newParent, ItemKind.Folder);
        }

        if (source == target)
        {
            throw StorageException.Conflict(item, "a folder cannot be copied into itself");
        }

        CheckName(newName);
        string name = newName;
        bool replaced = false;
        for (int attempt = 0; ; attempt++)
        {
            var body = new JsonObject { ["name"] = name, ["parent"] = new JsonObject { ["id"] = target.Id } };
            if (source.Type == BoxItemType.File && !string.IsNullOrEmpty(options.SourceRevisionId))
            {
                body["version"] = options.SourceRevisionId;
            }

            BoxResult<BoxItem> result = await connection.Http.TrySendAsync(
                HttpMethod.Post,
                _endpoints.ApiUri(source.Path + "/copy?fields=" + BoxConstants.ItemFields),
                body,
                BoxJsonContext.Default.BoxItem,
                cancellationToken).ConfigureAwait(false);
            if (result.Ok)
            {
                return connection.Mapper.Map(result.Value!);
            }

            BoxError error = result.Error!;
            if (!error.IsNameConflict)
            {
                throw BoxErrors.ToException(error, "Copying an item", item);
            }

            switch (options.Conflict)
            {
                case ConflictPolicy.Replace when !replaced:
                    await RemoveConflictAsync(connection, source, target, name, error, cancellationToken).ConfigureAwait(false);
                    replaced = true;
                    continue;
                case ConflictPolicy.Rename when attempt < BoxConstants.MaxRenameAttempts:
                    name = Candidate(newName, attempt + 1);
                    continue;
                default:
                    throw StorageException.AlreadyExists(newParent, name);
            }
        }
    }

    /// <inheritdoc />
    public async Task DeleteAsync(ItemId item, DeleteOptions? options, CancellationToken cancellationToken)
    {
        BoxRef reference = BoxIds.Parse(item, nameof(item));
        options ??= DeleteOptions.Default;
        Connection connection = Require();
        cancellationToken.ThrowIfCancellationRequested();
        if (reference.IsRoot)
        {
            throw StorageException.AccessDenied("deleting the root folder", item);
        }

        string path = reference.Type == BoxItemType.Folder
            ? reference.Path + (options.Recursive ? "?recursive=true" : "?recursive=false")
            : reference.Path;
        BoxResult<BoxItem> result = await connection.Http.TrySendAsync<BoxItem>(
            HttpMethod.Delete,
            _endpoints.ApiUri(path),
            null,
            null,
            cancellationToken,
            request => IfMatch(request, options.IfVersion)).ConfigureAwait(false);
        if (result.Error is { } error)
        {
            StorageErrorKind kind = BoxErrors.KindOf(error);
            if (kind != StorageErrorKind.NotFound)
            {
                throw BoxErrors.ToException(error, "Deleting an item", item);
            }

            // Gone already: deleting it again succeeds (and a permanent delete still empties it from the trash).
        }

        if (options.Mode == DeleteMode.Permanent)
        {
            await PurgeAsync(connection, reference, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Removes an item from the trash for good; an item that is not there is fine.</summary>
    internal async Task PurgeAsync(Connection connection, BoxRef reference, CancellationToken cancellationToken)
    {
        BoxResult<BoxItem> purge = await connection.Http.TrySendAsync<BoxItem>(
            HttpMethod.Delete,
            _endpoints.ApiUri(reference.Path + "/trash"),
            null,
            null,
            cancellationToken).ConfigureAwait(false);
        if (purge.Error is { } error && BoxErrors.KindOf(error) != StorageErrorKind.NotFound)
        {
            throw BoxErrors.ToException(error, "Removing an item from the trash", reference.ToItemId());
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> SetTimesAsync(ItemId item, DateTimeOffset? modifiedUtc, DateTimeOffset? createdUtc, CancellationToken cancellationToken)
    {
        BoxRef reference = BoxIds.Parse(item, nameof(item));
        Connection connection = Require();
        cancellationToken.ThrowIfCancellationRequested();
        if (modifiedUtc is not { } modified || reference.Type != BoxItemType.File)
        {
            // Creation times and the times of folders and web links cannot be changed on the service.
            throw StorageException.NotSupported(reference.Type == BoxItemType.File ? "setting the creation time" : "setting the times of a folder");
        }

        if (Volatile.Read(ref _setTimesMode) != SetTimesByUpload)
        {
            var body = new JsonObject { ["content_modified_at"] = BoxMapper.FormatTime(modified) };
            BoxResult<BoxItem> result = await connection.Http.TrySendAsync(
                HttpMethod.Put,
                _endpoints.ApiUri(reference.Path + "?fields=" + BoxConstants.ItemFields),
                body,
                BoxJsonContext.Default.BoxItem,
                cancellationToken).ConfigureAwait(false);
            if (result.Ok && BoxMapper.SameSecond(result.Value!.ContentModifiedAt, modified))
            {
                Volatile.Write(ref _setTimesMode, SetTimesByUpdate);
                return connection.Mapper.Map(result.Value!);
            }

            if (result.Error is { } error && !(error.Status == 400 && BoxErrors.KindOf(error) == StorageErrorKind.Unknown))
            {
                throw BoxErrors.ToException(error, "Setting the modification time", item);
            }

            // The service ignored or refused the field: from now on the time goes with a new version of the content.
            if (Interlocked.Exchange(ref _setTimesMode, SetTimesByUpload) != SetTimesByUpload)
            {
                BoxLog.SetTimesByUpload(_logger);
            }
        }

        return await SetTimesByUploadAsync(connection, reference, modified, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Stores the content of a file again as a new version that carries the wanted modification time.</summary>
    private async Task<StorageItem> SetTimesByUploadAsync(Connection connection, BoxRef reference, DateTimeOffset modified, CancellationToken cancellationToken)
    {
        BoxItem current = await GetBoxItemAsync(connection, reference, "size,etag", "Reading a file", cancellationToken).ConfigureAwait(false);
        long size = current.Size ?? 0;
        Stream content = await DownloadAsync(connection, reference, null, 0, null, cancellationToken).ConfigureAwait(false);
        await using (content.ConfigureAwait(false))
        {
            var options = new UploadOptions { ModifiedUtc = modified, IfVersion = current.Etag };
            return await UploadAsync(UploadTarget.Replace(reference.ToItemId()), content, size, options, null, cancellationToken).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------------------------------------------
    // Helpers

    /// <summary>
    /// The upload pre-check (<c>OPTIONS /files/content</c>): succeeds when a file of that name and size may be
    /// uploaded into the folder; a name conflict names the item that holds the name.
    /// </summary>
    internal Task<BoxResult<BoxItem>> PreflightAsync(Connection connection, string folderId, string name, long? size, CancellationToken cancellationToken)
    {
        var body = new JsonObject { ["name"] = name, ["parent"] = new JsonObject { ["id"] = folderId } };
        if (size is { } length)
        {
            body["size"] = length;
        }

        return connection.Http.TrySendAsync<BoxItem>(HttpMethod.Options, _endpoints.ApiUri("files/content"), body, null, cancellationToken);
    }

    /// <summary>Finds a child by listing its folder; for when the pre-check cannot answer.</summary>
    private async Task<StorageItem?> FindByListingAsync(Connection connection, ItemId folder, string name, CancellationToken cancellationToken)
    {
        BoxRef reference = BoxIds.Parse(folder);
        await foreach (ItemPage page in ListCoreAsync(reference, folder, ListOptions.Default, cancellationToken).ConfigureAwait(false))
        {
            foreach (StorageItem item in page.Items)
            {
                if (string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    return item;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// For the "replace" rule of a move or copy: removes the item that holds the destination name, to the
    /// trash. Only a file replaces a file (and a web link a web link); anything else is a wrong item type.
    /// </summary>
    private async Task RemoveConflictAsync(Connection connection, BoxRef source, BoxRef folder, string name, BoxError error, CancellationToken cancellationToken)
    {
        BoxConflict? conflict = error.Conflicts.Count > 0 ? error.Conflicts[0] : null;
        if (conflict is null)
        {
            StorageItem? holder = await TryGetChildAsync(folder.ToItemId(), name, cancellationToken).ConfigureAwait(false);
            if (holder is null || !BoxIds.TryParse(holder.Id, out BoxRef found))
            {
                throw StorageException.AlreadyExists(folder.ToItemId(), name);
            }

            conflict = new BoxConflict(found.Type, found.Id, holder.Name, holder.Version);
        }

        if (conflict.Type != source.Type || source.Type == BoxItemType.Folder)
        {
            throw StorageException.WrongItemType(conflict.ItemId, source.Type == BoxItemType.Folder ? ItemKind.Folder : ItemKind.File);
        }

        if (string.Equals(conflict.Id, source.Id, StringComparison.Ordinal))
        {
            throw StorageException.AlreadyExists(folder.ToItemId(), name);
        }

        BoxRef holderRef = new(conflict.Type, conflict.Id);
        BoxResult<BoxItem> deleted = await connection.Http.TrySendAsync<BoxItem>(
            HttpMethod.Delete,
            _endpoints.ApiUri(holderRef.Path),
            null,
            null,
            cancellationToken).ConfigureAwait(false);
        if (deleted.Error is { } deleteError && BoxErrors.KindOf(deleteError) != StorageErrorKind.NotFound)
        {
            throw BoxErrors.ToException(deleteError, "Replacing an item", conflict.ItemId);
        }
    }

    /// <summary>Adds <c>If-Match</c> when a version precondition is given.</summary>
    internal static void IfMatch(HttpRequestMessage request, string? version)
    {
        if (!string.IsNullOrEmpty(version))
        {
            request.Headers.TryAddWithoutValidation("If-Match", version);
        }
    }

    /// <summary>Fails with <see cref="StorageErrorKind.InvalidName"/> for a name the service rejects.</summary>
    internal static void CheckName(string name)
    {
        NameProblem problem = Names.Check(name);
        if (problem != NameProblem.None)
        {
            throw StorageException.InvalidName(name, problem.ToString());
        }
    }

    /// <summary>The <paramref name="number"/>-th alternative of a taken name: <c>report (2).txt</c>.</summary>
    internal static string Candidate(string name, int number)
    {
        int dot = name.LastIndexOf('.');
        string stem = dot > 0 ? name[..dot] : name;
        string extension = dot > 0 ? name[dot..] : string.Empty;
        string suffix = string.Create(CultureInfo.InvariantCulture, $" ({number})");
        int room = BoxConstants.MaxNameLength - suffix.Length - extension.Length;
        if (stem.Length > room)
        {
            stem = stem[..Math.Max(1, room)];
        }

        return stem + suffix + extension;
    }
}
