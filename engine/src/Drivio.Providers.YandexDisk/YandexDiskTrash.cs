using System.Runtime.CompilerServices;
using Drivio.Core.Storage;
using Drivio.Providers.YandexDisk.Api;

namespace Drivio.Providers.YandexDisk;

/// <summary>
/// The trash of the disk: listing (<c>trash:/</c>), restore (to the original place, under another name, or
/// into another folder by a move after the restore), deleting single items for good, and emptying it. The
/// handles of trashed items are their trash paths (<c>trash:/name_suffix</c>).
/// </summary>
/// <remarks>
/// The trash belongs to the whole account; the drive shows the whole disk, so every entry belongs to the drive.
/// Restore recreates missing parent folders (as the service documents). Thread-safe; follows the provider's
/// failure rules.
/// </remarks>
internal sealed class YandexDiskTrash : ITrashOperations
{
    private const string TrashFields =
        "path,type,_embedded.total,_embedded.items.name,_embedded.items.path,_embedded.items.type,_embedded.items.size,"
        + "_embedded.items.created,_embedded.items.modified,_embedded.items.md5,_embedded.items.sha256,"
        + "_embedded.items.mime_type,_embedded.items.origin_path,_embedded.items.deleted,_embedded.items.revision";

    private const string EntryFields = "name,path,type,size,created,modified,md5,sha256,origin_path,deleted";

    private const string TokenPrefix = "yt1:";

    private readonly YandexDiskStorageProvider _provider;

    public YandexDiskTrash(YandexDiskStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public TrashActions SupportedActions =>
        TrashActions.List | TrashActions.Restore | TrashActions.RestoreElsewhere | TrashActions.DeleteItem | TrashActions.Empty;

    /// <inheritdoc />
    public async IAsyncEnumerable<TrashPage> ListTrashAsync(TrashListOptions? options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        _provider.Enter(cancellationToken);
        options ??= new TrashListOptions();
        string? within = options.OriginalFolder is { } folder ? YandexPath.FromId(folder, nameof(options)) : null;
        int pageSize = Math.Clamp(options.PageSize ?? _provider.Options.DefaultPageSize, 1, YandexDiskStorageProvider.MaxListPageSize);
        long offset = ParseToken(options.ContinuationToken);
        YandexDiskApi api = _provider.Api;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            YandexResource root = await api.GetJsonAsync(
                HttpMethod.Get,
                api.Endpoint(
                    "trash/resources",
                    ("path", YandexPath.TrashRoot),
                    ("limit", YandexQuery.Number(pageSize)),
                    ("offset", YandexQuery.Number(offset)),
                    ("fields", TrashFields)),
                YandexJsonContext.Default.YandexResource,
                YandexOperationKind.TrashList,
                null,
                cancellationToken).ConfigureAwait(false);

            List<YandexResource> items = root.Embedded?.Items ?? [];
            var entries = new List<TrashEntry>(items.Count);
            foreach (YandexResource resource in items)
            {
                TrashEntry entry = ToEntry(resource);
                if (within is null
                    || (entry.OriginalParentId is { } parent && YandexPath.IsSelfOrBelow(within, parent.Value)))
                {
                    entries.Add(entry);
                }
            }

            offset += items.Count;
            long total = root.Embedded?.Total ?? offset;
            bool more = items.Count > 0 && offset < total;
            yield return new TrashPage(entries, more ? TokenPrefix + YandexQuery.Number(offset) : null);
            if (!more)
            {
                yield break;
            }
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> RestoreAsync(ItemId trashedItem, RestoreOptions? options, CancellationToken cancellationToken)
    {
        _provider.Enter(cancellationToken);
        string trashPath = YandexPath.TrashFromId(trashedItem, nameof(trashedItem));
        options ??= new RestoreOptions();
        string? destinationParent = options.Parent is { } parentId ? YandexPath.FromId(parentId, nameof(options)) : null;

        YandexResource entry = await _provider.StatResourceAsync(trashPath, EntryFields, cancellationToken, trash: true).ConfigureAwait(false)
            ?? throw StorageException.NotFound(trashedItem);
        string origin = YandexPath.Normalize(entry.OriginPath) is { } normalized && normalized.StartsWith(YandexPath.DiskRoot, StringComparison.Ordinal)
            ? normalized
            : throw YandexErrors.Malformed(YandexOperationKind.TrashRestore);
        string originalParent = YandexPath.Parent(origin);
        string originalName = YandexPath.Name(origin);
        string wantedName = options.Name ?? originalName;
        YandexDiskStorageProvider.CheckName(wantedName, destinationParent ?? originalParent);

        if (destinationParent is not null && !string.Equals(destinationParent, originalParent, StringComparison.Ordinal))
        {
            // Into another folder: back to the original folder under a free name, then moved where the caller wants it.
            string restored = await RestoreWithFreeNameAsync(trashedItem, trashPath, originalParent, wantedName, entry.IsFolder, cancellationToken).ConfigureAwait(false);
            return await _provider.MoveAsync(
                new ItemId(restored),
                new ItemId(destinationParent),
                wantedName,
                new MoveOptions { Conflict = options.Conflict },
                cancellationToken).ConfigureAwait(false);
        }

        string target = YandexPath.Child(originalParent, wantedName);
        switch (options.Conflict)
        {
            case ConflictPolicy.Rename:
                target = await RestoreWithFreeNameAsync(trashedItem, trashPath, originalParent, wantedName, entry.IsFolder, cancellationToken).ConfigureAwait(false);
                break;

            case ConflictPolicy.Replace:
                YandexResource? existing = await _provider.StatResourceAsync(target, "type", cancellationToken).ConfigureAwait(false);
                if (existing is not null && (existing.IsFolder || entry.IsFolder))
                {
                    throw StorageException.WrongItemType(new ItemId(target), ItemKind.File);
                }

                await RestoreOnceAsync(trashedItem, trashPath, target, wantedName, originalName, overwrite: existing is not null, cancellationToken).ConfigureAwait(false);
                break;

            default:
                await RestoreOnceAsync(trashedItem, trashPath, target, wantedName, originalName, overwrite: false, cancellationToken).ConfigureAwait(false);
                break;
        }

        _provider.Links.Invalidate(target);
        YandexResource restoredResource = await _provider.StatResourceAsync(target, YandexDiskStorageProvider.ItemFields, cancellationToken).ConfigureAwait(false)
            ?? throw new StorageException(StorageErrorKind.Transient, "The item was restored, but it cannot be read yet.") { ItemId = new ItemId(target) };
        return YandexDiskStorageProvider.ToItem(restoredResource, YandexOperationKind.TrashRestore);
    }

    /// <inheritdoc />
    public async Task DeleteFromTrashAsync(ItemId trashedItem, CancellationToken cancellationToken)
    {
        _provider.Enter(cancellationToken);
        string trashPath = YandexPath.TrashFromId(trashedItem, nameof(trashedItem));
        YandexDiskApi api = _provider.Api;
        try
        {
            await _provider.ExecuteAsync(
                HttpMethod.Delete,
                api.Endpoint("trash/resources", ("path", trashPath)),
                YandexOperationKind.TrashDelete,
                trashedItem,
                async token => await _provider.StatResourceAsync(trashPath, "type", token, trash: true).ConfigureAwait(false) is null,
                trashPath,
                cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            // No longer in the trash: what the call is for has happened.
        }
    }

    /// <inheritdoc />
    public async Task EmptyTrashAsync(CancellationToken cancellationToken)
    {
        _provider.Enter(cancellationToken);
        YandexDiskApi api = _provider.Api;

        // Without a path the request empties the whole trash of the account.
        await _provider.ExecuteAsync(
            HttpMethod.Delete,
            api.Endpoint("trash/resources"),
            YandexOperationKind.TrashDelete,
            null,
            IsEmptyAsync,
            YandexPath.TrashRoot,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Whether the trash holds nothing (the visible result of emptying it).</summary>
    private async Task<bool> IsEmptyAsync(CancellationToken cancellationToken)
    {
        YandexResource? root = await _provider.StatResourceAsync(YandexPath.TrashRoot, "_embedded.total", cancellationToken, trash: true, withChildCount: true).ConfigureAwait(false);
        return root?.Embedded?.Total == 0;
    }

    private static TrashEntry ToEntry(YandexResource resource)
    {
        string path = YandexPath.Normalize(resource.Path) is { } normalized && normalized.StartsWith(YandexPath.TrashRoot, StringComparison.Ordinal) && normalized != YandexPath.TrashRoot
            ? normalized
            : throw YandexErrors.Malformed(YandexOperationKind.TrashList);
        if (resource.Type is not ("dir" or "file"))
        {
            throw YandexErrors.Malformed(YandexOperationKind.TrashList);
        }

        string? origin = YandexPath.Normalize(resource.OriginPath) is { } originPath && originPath.StartsWith(YandexPath.DiskRoot, StringComparison.Ordinal)
            ? originPath
            : null;
        bool folder = resource.IsFolder;
        var hashes = new List<ContentHash>(2);
        if (!folder && resource.Sha256 is { Length: 64 } sha && sha.All(char.IsAsciiHexDigit))
        {
            hashes.Add(new ContentHash(HashAlgorithms.Sha256, sha.ToLowerInvariant()));
        }

        if (!folder && resource.Md5 is { Length: 32 } md5 && md5.All(char.IsAsciiHexDigit))
        {
            hashes.Add(new ContentHash(HashAlgorithms.Md5, md5.ToLowerInvariant()));
        }

        return new TrashEntry
        {
            Item = new StorageItem
            {
                Id = new ItemId(path),
                Name = resource.Name is { Length: > 0 } name ? name : origin is null ? YandexPath.Name(path) : YandexPath.Name(origin),
                Kind = folder ? ItemKind.Folder : ItemKind.File,
                Size = folder ? null : resource.Size,
                ModifiedUtc = resource.Modified?.ToUniversalTime(),
                CreatedUtc = resource.Created?.ToUniversalTime(),
                MimeType = folder ? null : resource.MimeType,
                Hashes = hashes,
                Flags = ItemFlags.Trashed,
            },
            OriginalParentId = origin is null ? null : new ItemId(YandexPath.Parent(origin)),
            OriginalPath = origin is null ? null : YandexPath.ToDisplay(origin),
            TrashedUtc = resource.Deleted?.ToUniversalTime(),
        };
    }

    private static long ParseToken(string? token)
    {
        if (token is null)
        {
            return 0;
        }

        if (token.StartsWith(TokenPrefix, StringComparison.Ordinal)
            && long.TryParse(token.AsSpan(TokenPrefix.Length), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long offset))
        {
            return offset;
        }

        throw StorageException.Conflict(new ItemId(YandexPath.TrashRoot), "the continuation token does not belong to this listing");
    }

    /// <summary>Restores into the original folder under the wanted name or, when that is taken, the first free numbered name.</summary>
    /// <returns>The restored item's path.</returns>
    private async Task<string> RestoreWithFreeNameAsync(ItemId trashedItem, string trashPath, string parent, string name, bool isFolder, CancellationToken cancellationToken)
    {
        string originalName = name;
        try
        {
            string target = YandexPath.Child(parent, name);
            await RestoreOnceAsync(trashedItem, trashPath, target, name, originalName: null, overwrite: false, cancellationToken).ConfigureAwait(false);
            return target;
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists)
        {
            foreach (string candidate in YandexPath.NumberedNames(originalName, isFolder, _provider.Options.MaxRenameAttempts))
            {
                string target = YandexPath.Child(parent, candidate);
                try
                {
                    await RestoreOnceAsync(trashedItem, trashPath, target, candidate, originalName: null, overwrite: false, cancellationToken).ConfigureAwait(false);
                    return target;
                }
                catch (StorageException taken) when (taken.Kind == StorageErrorKind.AlreadyExists)
                {
                    // Taken as well: the next number.
                }
            }

            throw StorageException.AlreadyExists(new ItemId(parent), name, exception);
        }
    }

    /// <summary>One restore request; the name is sent only when it differs from the original one.</summary>
    private async Task RestoreOnceAsync(
        ItemId trashedItem,
        string trashPath,
        string target,
        string name,
        string? originalName,
        bool overwrite,
        CancellationToken cancellationToken)
    {
        YandexDiskApi api = _provider.Api;
        string? nameParameter = string.Equals(name, originalName, StringComparison.Ordinal) ? null : name;
        try
        {
            await _provider.ExecuteAsync(
                HttpMethod.Put,
                api.Endpoint(
                    "trash/resources/restore",
                    ("path", trashPath),
                    ("name", nameParameter),
                    ("overwrite", YandexQuery.Bool(overwrite))),
                YandexOperationKind.TrashRestore,
                trashedItem,
                async token => await _provider.StatResourceAsync(target, "type", token).ConfigureAwait(false) is not null,
                trashPath,
                cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists)
        {
            throw StorageException.AlreadyExists(new ItemId(YandexPath.Parent(target)), name, exception);
        }
    }
}
