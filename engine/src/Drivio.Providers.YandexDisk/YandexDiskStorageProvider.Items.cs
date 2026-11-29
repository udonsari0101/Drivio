using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using Drivio.Core.Storage;
using Drivio.Providers.YandexDisk.Api;

namespace Drivio.Providers.YandexDisk;

internal sealed partial class YandexDiskStorageProvider
{
    /// <summary>The fields of a listing page the provider reads.</summary>
    private const string ListFields =
        "path,type,_embedded.total,_embedded.offset,_embedded.limit,"
        + "_embedded.items.name,_embedded.items.path,_embedded.items.type,_embedded.items.size,_embedded.items.created,"
        + "_embedded.items.modified,_embedded.items.md5,_embedded.items.sha256,_embedded.items.mime_type,"
        + "_embedded.items.resource_id,_embedded.items.revision,_embedded.items.public_url,_embedded.items.preview";

    /// <summary>The prefix of a listing's continuation token; the offset follows it.</summary>
    private const string TokenPrefix = "yd1:";

    // ------------------------------------------------------------------------------------------ reading items

    /// <inheritdoc />
    public async ValueTask<StorageItem> GetRootAsync(CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        YandexResource root = await StatResourceAsync(YandexPath.DiskRoot, ItemFields, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(YandexPath.RootId);
        return ToItem(root, YandexOperationKind.Stat);
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetItemAsync(ItemId id, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        string path = YandexPath.FromId(id, nameof(id));
        YandexResource? resource = await StatResourceAsync(path, ItemFields, cancellationToken).ConfigureAwait(false);
        return resource is null ? null : ToItem(resource, YandexOperationKind.Stat);
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetChildAsync(ItemId folder, string name, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        string parent = YandexPath.FromId(folder, nameof(folder));
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (!StoragePath.IsValidSegment(name))
        {
            // No item of the store can carry such a name.
            return null;
        }

        YandexResource? resource = await StatResourceAsync(YandexPath.Child(parent, name), ItemFields, cancellationToken).ConfigureAwait(false);
        return resource is null ? null : ToItem(resource, YandexOperationKind.Stat);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ItemPage> ListChildrenAsync(
        ItemId folder,
        ListOptions? options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        string path = YandexPath.FromId(folder, nameof(folder));
        options ??= ListOptions.Default;
        int pageSize = Math.Clamp(options.PageSize ?? _options.DefaultPageSize, 1, MaxListPageSize);
        long offset = ParseToken(options.ContinuationToken, folder);
        YandexDiskApi api = Api;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Uri address = api.Endpoint(
                "resources",
                ("path", path),
                ("limit", YandexQuery.Number(pageSize)),
                ("offset", YandexQuery.Number(offset)),
                ("sort", "name"),
                ("fields", ListFields));
            YandexResource resource;
            using (HttpRequestMessage request = YandexDiskApi.NewRequest(HttpMethod.Get, address))
            using (HttpResponseMessage response = await api.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode)
                {
                    StorageException failure = await api.FailureAsync(response, YandexOperationKind.List, folder, cancellationToken).ConfigureAwait(false);
                    throw failure.Kind == StorageErrorKind.NotFound ? StorageException.NotFound(folder, failure) : failure;
                }

                resource = await YandexDiskApi.ReadJsonAsync(response, YandexJsonContext.Default.YandexResource, YandexOperationKind.List, cancellationToken).ConfigureAwait(false);
            }

            if (!resource.IsFolder)
            {
                throw StorageException.WrongItemType(folder, ItemKind.Folder);
            }

            YandexResourceList? embedded = resource.Embedded;
            List<YandexResource> entries = embedded?.Items ?? [];
            var items = new List<StorageItem>(entries.Count);
            bool reachedFiles = false;
            foreach (YandexResource entry in entries)
            {
                StorageItem item = ToItem(entry, YandexOperationKind.List);
                if (options.FoldersOnly && !item.IsFolder)
                {
                    reachedFiles = true;
                    continue;
                }

                items.Add(item);
            }

            offset += entries.Count;
            long total = embedded?.Total ?? offset;

            // Folders come before files in every page, so a folders-only listing ends at the first file.
            bool more = entries.Count > 0 && offset < total && !reachedFiles;
            yield return new ItemPage(items, more ? TokenPrefix + YandexQuery.Number(offset) : null);
            if (!more)
            {
                yield break;
            }
        }
    }

    /// <summary>
    /// Reads one resource by path; <c>null</c> when nothing is there (also when a folder on the way is missing
    /// or is a file).
    /// </summary>
    internal async Task<YandexResource?> StatResourceAsync(string path, string fields, CancellationToken cancellationToken, bool trash = false, bool withChildCount = false)
    {
        YandexDiskApi api = Api;
        Uri address = api.Endpoint(
            trash ? "trash/resources" : "resources",
            ("path", path),
            ("limit", withChildCount ? "1" : null),
            ("fields", fields));
        using HttpRequestMessage request = YandexDiskApi.NewRequest(HttpMethod.Get, address);
        using HttpResponseMessage response = await api.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            StorageException failure = await api.FailureAsync(response, YandexOperationKind.Stat, new ItemId(path), cancellationToken).ConfigureAwait(false);
            if (failure.Kind == StorageErrorKind.NotFound)
            {
                return null;
            }

            throw failure;
        }

        return await YandexDiskApi.ReadJsonAsync(response, YandexJsonContext.Default.YandexResource, YandexOperationKind.Stat, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads an item by path; fails as a passing failure when it is not there although the service just reported it.</summary>
    private async Task<StorageItem> StatAfterChangeAsync(string path, YandexOperationKind operation, CancellationToken cancellationToken)
    {
        YandexResource resource = await StatResourceAsync(path, ItemFields, cancellationToken).ConfigureAwait(false)
            ?? throw new StorageException(StorageErrorKind.Transient, $"{YandexErrors.Describe(operation)} succeeded, but the result cannot be read yet.")
            {
                ItemId = new ItemId(path),
            };
        return ToItem(resource, operation);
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

        throw StorageException.Conflict(folder, "the continuation token does not belong to this listing");
    }

    // ------------------------------------------------------------------------------------------ changing items

    /// <inheritdoc />
    public async Task<StorageItem> CreateFolderAsync(ItemId parent, string name, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        string parentPath = YandexPath.FromId(parent, nameof(parent));
        CheckName(name, parentPath);
        string path = YandexPath.Child(parentPath, name);
        YandexDiskApi api = Api;
        using (HttpRequestMessage request = YandexDiskApi.NewRequest(HttpMethod.Put, api.Endpoint("resources", ("path", path))))
        using (HttpResponseMessage response = await api.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
        {
            if (!response.IsSuccessStatusCode)
            {
                StorageException failure = await api.FailureAsync(response, YandexOperationKind.CreateFolder, parent, cancellationToken).ConfigureAwait(false);
                throw failure.Kind switch
                {
                    StorageErrorKind.AlreadyExists => StorageException.AlreadyExists(parent, name, failure),
                    StorageErrorKind.NotFound => StorageException.NotFound(parent, failure),
                    _ => failure,
                };
            }
        }

        return await StatAfterChangeAsync(path, YandexOperationKind.CreateFolder, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<StorageItem> MoveAsync(ItemId item, ItemId newParent, string newName, MoveOptions? options, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        string source = YandexPath.FromId(item, nameof(item));
        string parent = YandexPath.FromId(newParent, nameof(newParent));
        ArgumentException.ThrowIfNullOrEmpty(newName);
        options ??= MoveOptions.Default;
        if (source == YandexPath.DiskRoot)
        {
            throw StorageException.AccessDenied("moving the root of the drive", item);
        }

        CheckName(newName, parent);
        string target = YandexPath.Child(parent, newName);
        if (target == source)
        {
            YandexResource current = await StatResourceAsync(source, ItemFields, cancellationToken).ConfigureAwait(false)
                ?? throw StorageException.NotFound(item);
            return ToItem(current, YandexOperationKind.Stat);
        }

        if (YandexPath.IsSelfOrBelow(source, parent))
        {
            throw StorageException.Conflict(item, "a folder cannot be moved into itself or below itself");
        }

        try
        {
            return await RelocateAsync(copy: false, source, parent, newName, options.Conflict, item, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _links.Invalidate(source);
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> CopyAsync(ItemId item, ItemId newParent, string newName, CopyOptions? options, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        string source = YandexPath.FromId(item, nameof(item));
        string parent = YandexPath.FromId(newParent, nameof(newParent));
        ArgumentException.ThrowIfNullOrEmpty(newName);
        options ??= CopyOptions.Default;
        CheckName(newName, parent);
        string target = YandexPath.Child(parent, newName);
        if (YandexPath.IsSelfOrBelow(source, parent))
        {
            throw StorageException.Conflict(item, "a folder cannot be copied into itself or below itself");
        }

        if (target == source && options.Conflict == ConflictPolicy.Replace)
        {
            throw StorageException.Conflict(item, "an item cannot replace itself");
        }

        return await RelocateAsync(copy: true, source, parent, newName, options.Conflict, item, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A server-side move or copy with the conflict rule applied: the request goes without overwriting first; a
    /// taken name then fails, is replaced (file onto file only) or gets a numbered name.
    /// </summary>
    private async Task<StorageItem> RelocateAsync(
        bool copy,
        string source,
        string parent,
        string name,
        ConflictPolicy conflict,
        ItemId item,
        CancellationToken cancellationToken)
    {
        YandexOperationKind operation = copy ? YandexOperationKind.Copy : YandexOperationKind.Move;
        string target = YandexPath.Child(parent, name);
        try
        {
            await RelocateOnceAsync(copy, source, target, overwrite: false, item, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists && conflict != ConflictPolicy.Fail)
        {
            YandexResource sourceResource = await StatResourceAsync(source, "type", cancellationToken).ConfigureAwait(false)
                ?? throw StorageException.NotFound(item, exception);
            if (conflict == ConflictPolicy.Replace)
            {
                YandexResource? existing = await StatResourceAsync(target, "type", cancellationToken).ConfigureAwait(false);
                if (sourceResource.IsFolder || existing?.IsFolder == true)
                {
                    throw StorageException.WrongItemType(new ItemId(target), ItemKind.File);
                }

                _links.Invalidate(target);
                await RelocateOnceAsync(copy, source, target, overwrite: existing is not null, item, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                target = await RelocateWithNumberedNameAsync(copy, source, parent, name, sourceResource.IsFolder, item, exception, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists)
        {
            throw StorageException.AlreadyExists(new ItemId(parent), name, exception);
        }

        _links.Invalidate(target);
        return await StatAfterChangeAsync(target, operation, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> RelocateWithNumberedNameAsync(
        bool copy,
        string source,
        string parent,
        string name,
        bool isFolder,
        ItemId item,
        StorageException taken,
        CancellationToken cancellationToken)
    {
        foreach (string candidate in YandexPath.NumberedNames(name, isFolder, _options.MaxRenameAttempts))
        {
            if (Names.Check(candidate) != NameProblem.None)
            {
                continue;
            }

            string target = YandexPath.Child(parent, candidate);
            try
            {
                await RelocateOnceAsync(copy, source, target, overwrite: false, item, cancellationToken).ConfigureAwait(false);
                return target;
            }
            catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists)
            {
                // Taken as well: the next number.
            }
        }

        throw StorageException.AlreadyExists(new ItemId(parent), name, taken);
    }

    /// <summary>One move or copy request; waits for its operation when it runs asynchronously.</summary>
    private async Task RelocateOnceAsync(bool copy, string source, string target, bool overwrite, ItemId item, CancellationToken cancellationToken)
    {
        YandexDiskApi api = Api;
        YandexOperationKind operation = copy ? YandexOperationKind.Copy : YandexOperationKind.Move;
        Uri address = api.Endpoint(
            copy ? "resources/copy" : "resources/move",
            ("from", source),
            ("path", target),
            ("overwrite", YandexQuery.Bool(overwrite)));
        await ExecuteAsync(
            HttpMethod.Post,
            address,
            operation,
            item,
            async token => await StatResourceAsync(target, "type", token).ConfigureAwait(false) is not null
                && (copy || await StatResourceAsync(source, "type", token).ConfigureAwait(false) is null),
            source,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeleteAsync(ItemId item, DeleteOptions? options, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        string path = YandexPath.FromId(item, nameof(item));
        options ??= DeleteOptions.Default;
        if (path == YandexPath.DiskRoot)
        {
            throw StorageException.AccessDenied("deleting the root of the drive", item);
        }

        if (!options.Recursive)
        {
            YandexResource? current = await StatResourceAsync(path, "type,_embedded.total", cancellationToken, withChildCount: true).ConfigureAwait(false);
            if (current is null)
            {
                return;
            }

            if (current.IsFolder && current.Embedded?.Total is > 0)
            {
                throw StorageException.NotEmpty(item);
            }
        }

        bool permanent = options.Mode == DeleteMode.Permanent;
        YandexDiskApi api = Api;
        try
        {
            await ExecuteAsync(
                HttpMethod.Delete,
                api.Endpoint("resources", ("path", path), ("permanently", YandexQuery.Bool(permanent))),
                YandexOperationKind.Delete,
                item,
                async token => await StatResourceAsync(path, "type", token).ConfigureAwait(false) is null,
                path,
                cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            // Already gone: what the delete is for has happened.
        }
        finally
        {
            _links.Invalidate(path);
        }
    }

    /// <summary>
    /// Sends a request without body whose answer is either final (200, 201, 204) or a link to an asynchronous
    /// operation (202), and waits for that operation.
    /// </summary>
    /// <returns>The status of the first answer.</returns>
    internal async Task<int> ExecuteAsync(
        HttpMethod method,
        Uri address,
        YandexOperationKind operation,
        ItemId? item,
        Func<CancellationToken, Task<bool>>? whenUnknown,
        string pathForLog,
        CancellationToken cancellationToken)
    {
        YandexDiskApi api = Api;
        YandexLink? link = null;
        int status;
        using (HttpRequestMessage request = YandexDiskApi.NewRequest(method, address))
        using (HttpResponseMessage response = await api.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
        {
            status = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                throw await api.FailureAsync(response, operation, item, cancellationToken).ConfigureAwait(false);
            }

            if (status == (int)HttpStatusCode.Accepted)
            {
                link = await YandexDiskApi.ReadJsonAsync(response, YandexJsonContext.Default.YandexLink, operation, cancellationToken).ConfigureAwait(false);
            }
        }

        if (link is not null)
        {
            Uri statusAddress = YandexDiskApi.LinkAddress(link, operation, "GET");
            YandexDiskLog.OperationStarted(_logger, YandexErrors.Describe(operation), pathForLog);
            await api.WaitForOperationAsync(statusAddress, operation, item, whenUnknown, cancellationToken).ConfigureAwait(false);
        }

        return status;
    }
}
