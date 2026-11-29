using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Drivio.Core.Storage;
using Drivio.Providers.Box.Api;
using Drivio.Providers.Box.Http;

namespace Drivio.Providers.Box.Features;

/// <summary>
/// The account's trash: list (filtered by original folder on this side), restore (to the original place or
/// elsewhere, under another name), remove one item for good, and empty - which the service offers only item by
/// item, so it removes every listed item in turn.
/// </summary>
internal sealed class BoxTrash : ITrashOperations
{
    private const int EmptyParallelism = 4;
    private readonly BoxStorageProvider _provider;

    public BoxTrash(BoxStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public TrashActions SupportedActions =>
        TrashActions.List | TrashActions.Restore | TrashActions.RestoreElsewhere | TrashActions.DeleteItem | TrashActions.Empty;

    /// <inheritdoc />
    public IAsyncEnumerable<TrashPage> ListTrashAsync(TrashListOptions? options, CancellationToken cancellationToken) =>
        ListCoreAsync(options ?? new TrashListOptions(), cancellationToken);

    private async IAsyncEnumerable<TrashPage> ListCoreAsync(TrashListOptions options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        BoxStorageProvider.Connection connection = _provider.Require();
        cancellationToken.ThrowIfCancellationRequested();
        string? filter = null;
        if (options.OriginalFolder is { } folder)
        {
            BoxRef reference = BoxIds.Parse(folder, nameof(options));
            filter = reference.IsRoot ? null : reference.Id;
        }

        int limit = Math.Clamp(options.PageSize ?? BoxConstants.MaxPageSize, 1, BoxConstants.MaxPageSize);
        string? marker = options.ContinuationToken;
        do
        {
            string query = string.Create(CultureInfo.InvariantCulture, $"folders/trash/items?fields={BoxConstants.TrashFields}&limit={limit}&usemarker=true");
            if (!string.IsNullOrEmpty(marker))
            {
                query += "&marker=" + Uri.EscapeDataString(marker);
            }

            BoxItemPage page = await connection.Http.SendAsync(
                HttpMethod.Get,
                _provider.Endpoints.ApiUri(query),
                null,
                BoxJsonContext.Default.BoxItemPage,
                "Listing the trash",
                null,
                cancellationToken).ConfigureAwait(false);

            var entries = new List<TrashEntry>(page.Entries?.Count ?? 0);
            foreach (BoxItem item in page.Entries ?? [])
            {
                if (BoxMapper.TypeOf(item) is null || string.IsNullOrEmpty(item.Id))
                {
                    continue;
                }

                List<BoxItem> ancestors = Ancestors(item);
                if (filter is not null && !ancestors.Exists(ancestor => string.Equals(ancestor.Id, filter, StringComparison.Ordinal)))
                {
                    continue;
                }

                entries.Add(new TrashEntry
                {
                    Item = connection.Mapper.Map(item, trashed: true),
                    OriginalParentId = ancestors.Count > 0 ? BoxIds.ToItemId(BoxItemType.Folder, ancestors[^1].Id!) : null,
                    OriginalPath = OriginalPath(ancestors, item.Name),
                    TrashedUtc = item.TrashedAt?.ToUniversalTime(),
                    PurgeUtc = item.PurgedAt?.ToUniversalTime(),
                });
            }

            string? next = string.IsNullOrEmpty(page.NextMarker) || page.NextMarker == marker ? null : page.NextMarker;
            yield return new TrashPage(entries, next);
            marker = next;
        }
        while (marker is not null);
    }

    /// <inheritdoc />
    public async Task<StorageItem> RestoreAsync(ItemId trashedItem, RestoreOptions? options, CancellationToken cancellationToken)
    {
        BoxRef reference = BoxIds.ParseTrashed(trashedItem, nameof(trashedItem));
        options ??= new RestoreOptions();
        BoxStorageProvider.Connection connection = _provider.Require();
        cancellationToken.ThrowIfCancellationRequested();
        if (options.Conflict == ConflictPolicy.Replace)
        {
            throw StorageException.NotSupported("restoring over an existing item");
        }

        string? parentId = null;
        if (options.Parent is { } parent)
        {
            BoxRef folder = BoxIds.Parse(parent, nameof(options));
            if (folder.Type != BoxItemType.Folder)
            {
                throw StorageException.WrongItemType(parent, ItemKind.Folder);
            }

            parentId = folder.Id;
        }

        if (options.Name is { } wanted)
        {
            BoxStorageProvider.CheckName(wanted);
        }

        string? baseName = options.Name;
        for (int attempt = 0; ; attempt++)
        {
            string? name = attempt == 0 ? options.Name : BoxStorageProvider.Candidate(baseName!, attempt);
            var body = new JsonObject();
            if (name is not null)
            {
                body["name"] = name;
            }

            if (parentId is not null)
            {
                body["parent"] = new JsonObject { ["id"] = parentId };
            }

            BoxResult<BoxItem> result = await connection.Http.TrySendAsync(
                HttpMethod.Post,
                _provider.Endpoints.ApiUri(reference.Path + "?fields=" + BoxConstants.ItemFields),
                body,
                BoxJsonContext.Default.BoxItem,
                cancellationToken).ConfigureAwait(false);
            if (result.Ok)
            {
                return connection.Mapper.Map(result.Value!);
            }

            BoxError error = result.Error!;
            if (error.IsNameConflict && options.Conflict == ConflictPolicy.Rename && attempt < BoxConstants.MaxRenameAttempts)
            {
                if (baseName is null)
                {
                    BoxItem trashed = await GetTrashedAsync(connection, reference, cancellationToken).ConfigureAwait(false);
                    baseName = trashed.Name ?? "restored";
                }

                continue;
            }

            if (error.IsNameConflict)
            {
                throw new StorageException(StorageErrorKind.AlreadyExists, "The name of the restored item is taken at its destination.")
                {
                    ItemId = trashedItem,
                    ProviderCode = error.Code,
                };
            }

            throw BoxErrors.ToException(error, "Restoring an item from the trash", trashedItem);
        }
    }

    /// <inheritdoc />
    public async Task DeleteFromTrashAsync(ItemId trashedItem, CancellationToken cancellationToken)
    {
        BoxRef reference = BoxIds.ParseTrashed(trashedItem, nameof(trashedItem));
        BoxStorageProvider.Connection connection = _provider.Require();
        cancellationToken.ThrowIfCancellationRequested();
        await _provider.PurgeAsync(connection, reference with { Trashed = false }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task EmptyTrashAsync(CancellationToken cancellationToken)
    {
        BoxStorageProvider.Connection connection = _provider.Require();
        cancellationToken.ThrowIfCancellationRequested();
        int removed = 0;
        var purged = new HashSet<BoxRef>();
        while (true)
        {
            // Every round lists the first page again: purging changes the positions of a paged listing.
            var batch = new List<BoxRef>();
            await foreach (TrashPage page in ListCoreAsync(new TrashListOptions(), cancellationToken).ConfigureAwait(false))
            {
                foreach (TrashEntry entry in page.Entries)
                {
                    batch.Add(BoxIds.ParseTrashed(entry.Item.Id) with { Trashed = false });
                }

                break;
            }

            if (batch.Count == 0)
            {
                break;
            }

            if (batch.Exists(reference => !purged.Add(reference)))
            {
                // The service still lists what it confirmed as removed: stop instead of going round in circles.
                throw new StorageException(StorageErrorKind.Transient, "The trash still lists items that were removed; emptying it can be repeated later.");
            }

            await Parallel.ForEachAsync(
                batch,
                new ParallelOptions { MaxDegreeOfParallelism = EmptyParallelism, CancellationToken = cancellationToken },
                async (reference, token) => await _provider.PurgeAsync(connection, reference, token).ConfigureAwait(false)).ConfigureAwait(false);
            removed += batch.Count;
        }

        BoxLog.TrashEmptied(_provider.Logger, removed);
    }

    private async Task<BoxItem> GetTrashedAsync(BoxStorageProvider.Connection connection, BoxRef reference, CancellationToken cancellationToken) =>
        await connection.Http.SendAsync(
            HttpMethod.Get,
            _provider.Endpoints.ApiUri(reference.Path + "/trash?fields=name,parent"),
            null,
            BoxJsonContext.Default.BoxItem,
            "Reading an item in the trash",
            reference.ToTrashId(),
            cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// The folders a trashed item was deleted from, from the root down: the path collection without the trash
    /// itself, completed by the parent when the path does not end with it.
    /// </summary>
    private static List<BoxItem> Ancestors(BoxItem item)
    {
        var result = new List<BoxItem>();
        foreach (BoxItem entry in item.PathCollection?.Entries ?? [])
        {
            if (!string.IsNullOrEmpty(entry.Id) && entry.Id != BoxConstants.TrashFolderId)
            {
                result.Add(entry);
            }
        }

        if (item.Parent is { Id: { Length: > 0 } parentId } parent && parentId != BoxConstants.TrashFolderId
            && (result.Count == 0 || result[^1].Id != parentId))
        {
            result.Add(parent);
        }

        return result;
    }

    private static string? OriginalPath(List<BoxItem> ancestors, string? name)
    {
        if (name is null)
        {
            return null;
        }

        var segments = new List<string>();
        foreach (BoxItem ancestor in ancestors)
        {
            if (ancestor.Id != BoxConstants.RootFolderId && !string.IsNullOrEmpty(ancestor.Name))
            {
                segments.Add(ancestor.Name);
            }
        }

        segments.Add(name);
        return string.Join('/', segments);
    }
}
