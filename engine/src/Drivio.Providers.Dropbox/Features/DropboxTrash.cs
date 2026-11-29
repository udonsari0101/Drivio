using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Drivio.Core.Storage;
using Drivio.Providers.Dropbox.Api;

namespace Drivio.Providers.Dropbox.Features;

/// <summary>
/// The deleted files of the account as the trash: the service keeps every deleted file for a while and lists
/// it with <c>include_deleted</c>; a deleted file comes back by restoring its last version
/// (<c>files/list_revisions</c> + <c>files/restore</c>), to its place or elsewhere. A deleted folder comes
/// back with the deleted files that were below it. Team accounts can also remove a deleted item for good
/// (<c>files/permanently_delete</c>). There is no request that empties the whole trash.
/// </summary>
/// <remarks>
/// The service does not say whether a deleted entry was a file or a folder; the version history tells (a
/// folder has none), so every listed entry costs one more request. Trash handles are <c>trash:</c> followed
/// by the lower-case path of the deleted item and are only meaningful to this interface.
/// </remarks>
internal sealed class DropboxTrash : ITrashOperations
{
    private const string Prefix = "trash:";
    private const int DefaultPageSize = 100;

    private readonly DropboxStorageProvider _provider;

    public DropboxTrash(DropboxStorageProvider provider, bool canPurge)
    {
        _provider = provider;
        SupportedActions = TrashActions.List | TrashActions.Restore | TrashActions.RestoreElsewhere
            | (canPurge ? TrashActions.DeleteItem : TrashActions.None);
    }

    /// <inheritdoc />
    public TrashActions SupportedActions { get; }

    /// <inheritdoc />
    public async IAsyncEnumerable<TrashPage> ListTrashAsync(TrashListOptions? options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        _provider.RequireConnected();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new TrashListOptions();
        string folder = options.OriginalFolder is { } original ? DropboxPaths.ToApi(original) : string.Empty;
        int pageSize = Math.Clamp(options.PageSize ?? DefaultPageSize, 1, DropboxConstants.MaxListLimit);

        JsonElement result;
        if (options.ContinuationToken is { Length: > 0 } token)
        {
            result = await ContinueAsync(token, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            try
            {
                result = await _provider.Api.CallAsync("files/list_folder", ListArgs(folder, pageSize), "Listing deleted files", null, cancellationToken).ConfigureAwait(false);
            }
            catch (DropboxApiException exception) when (exception.Kind is StorageErrorKind.NotFound or StorageErrorKind.WrongItemType)
            {
                // The folder itself is gone or is a file: nothing can be attributed to it.
                yield break;
            }
        }

        while (true)
        {
            var deleted = new List<DropboxEntry>();
            foreach (JsonElement entry in DropboxJson.Array(result, "entries"))
            {
                if (DropboxItems.ReadEntry(entry) is { IsDeleted: true } read)
                {
                    deleted.Add(read);
                }
            }

            var entries = new ConcurrentDictionary<int, TrashEntry>();
            await Parallel.ForEachAsync(
                Enumerable.Range(0, deleted.Count),
                new ParallelOptions { MaxDegreeOfParallelism = DropboxConstants.MaxConcurrency, CancellationToken = cancellationToken },
                async (index, token) =>
                {
                    if (await DescribeAsync(deleted[index], token).ConfigureAwait(false) is { } trashEntry)
                    {
                        entries[index] = trashEntry;
                    }
                }).ConfigureAwait(false);

            bool hasMore = DropboxJson.Boolean(result, "has_more");
            string? cursor = DropboxJson.String(result, "cursor");
            yield return new TrashPage([.. entries.OrderBy(pair => pair.Key).Select(pair => pair.Value)], hasMore ? cursor : null);
            if (!hasMore || cursor is null)
            {
                yield break;
            }

            result = await ContinueAsync(cursor, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> RestoreAsync(ItemId trashedItem, RestoreOptions? options, CancellationToken cancellationToken)
    {
        _provider.RequireWritable();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new RestoreOptions();
        string path = ParseHandle(trashedItem);
        string originalName = DropboxPaths.NameOf(path);
        string target;
        ItemId targetParent;
        if (options.Parent is not null || options.Name is not null)
        {
            targetParent = options.Parent ?? DropboxPaths.ParentOf(path) ?? DropboxPaths.RootId;
            string name = options.Name ?? originalName;
            DropboxPaths.CheckName(name);
            target = DropboxPaths.Child(targetParent, name);
            await _provider.EnsureFolderAsync(targetParent, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            targetParent = DropboxPaths.ParentOf(path) ?? DropboxPaths.RootId;
            target = path;
        }

        DeletedVersion version = await LastVersionAsync(path, trashedItem, cancellationToken).ConfigureAwait(false);
        if (!version.IsDeleted)
        {
            throw new StorageException(StorageErrorKind.NotFound, "The item is no longer among the deleted files.") { ItemId = trashedItem };
        }

        StorageItem? existing = await _provider.GetMetadataAsync(target, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            switch (options.Conflict)
            {
                case ConflictPolicy.Fail:
                    throw StorageException.AlreadyExists(targetParent, DropboxPaths.NameOf(target));
                case ConflictPolicy.Rename:
                    target = await _provider.FreeNameAsync(targetParent, DropboxPaths.NameOf(target), cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    if (existing.IsFolder || version.Rev is null)
                    {
                        throw StorageException.WrongItemType(existing.Id, ItemKind.File);
                    }

                    break;
            }
        }

        if (version.Rev is { } rev)
        {
            return await RestoreFileAsync(target, rev, trashedItem, cancellationToken).ConfigureAwait(false);
        }

        return await RestoreFolderAsync(path, target, trashedItem, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeleteFromTrashAsync(ItemId trashedItem, CancellationToken cancellationToken)
    {
        _provider.RequireWritable();
        cancellationToken.ThrowIfCancellationRequested();
        if (!SupportedActions.HasFlag(TrashActions.DeleteItem))
        {
            throw StorageException.NotSupported("removing a deleted item for good");
        }

        string path = ParseHandle(trashedItem);
        byte[] args = DropboxJson.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("path", path);
            writer.WriteBoolean("include_deleted", true);
            writer.WriteEndObject();
        });

        JsonElement metadata;
        try
        {
            metadata = await _provider.Api.CallAsync("files/get_metadata", args, "Reading a deleted item", trashedItem, cancellationToken).ConfigureAwait(false);
        }
        catch (DropboxApiException exception) when (exception.Kind is StorageErrorKind.NotFound or StorageErrorKind.WrongItemType)
        {
            return;
        }

        if (DropboxJson.Tag(metadata) != "deleted")
        {
            // Something lives at the path again; the deleted item is no longer in the trash as such.
            return;
        }

        try
        {
            await _provider.Api.CallAsync("files/permanently_delete", DropboxJson.Object("path", path), "Removing a deleted item for good", trashedItem, cancellationToken).ConfigureAwait(false);
        }
        catch (DropboxApiException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            // Already gone.
        }
    }

    /// <inheritdoc />
    public Task EmptyTrashAsync(CancellationToken cancellationToken) =>
        Task.FromException(StorageException.NotSupported("emptying the deleted files"));

    private static byte[] ListArgs(string folder, int limit) => DropboxJson.Write(writer =>
    {
        writer.WriteStartObject();
        writer.WriteString("path", folder);
        writer.WriteBoolean("recursive", true);
        writer.WriteBoolean("include_deleted", true);
        writer.WriteBoolean("include_mounted_folders", true);
        writer.WriteNumber("limit", limit);
        writer.WriteEndObject();
    });

    private async Task<JsonElement> ContinueAsync(string cursor, CancellationToken cancellationToken)
    {
        try
        {
            return await _provider.Api.CallAsync("files/list_folder/continue", DropboxJson.Object("cursor", cursor), "Listing deleted files", null, cancellationToken).ConfigureAwait(false);
        }
        catch (DropboxApiException exception) when (exception.Error.Has("reset") || exception.Error.Status == 400)
        {
            throw new StorageException(StorageErrorKind.Conflict, "The continuation of the trash listing is no longer valid.", exception) { ProviderCode = exception.ProviderCode };
        }
    }

    /// <summary>Describes one deleted entry; <c>null</c> when it is no longer deleted.</summary>
    private async Task<TrashEntry?> DescribeAsync(DropboxEntry deleted, CancellationToken cancellationToken)
    {
        var handle = new ItemId(Prefix + deleted.PathLower);
        DeletedVersion version;
        try
        {
            version = await LastVersionAsync(deleted.PathLower, handle, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            return null;
        }

        if (!version.IsDeleted)
        {
            return null;
        }

        return new TrashEntry
        {
            Item = new StorageItem
            {
                Id = handle,
                Name = deleted.Name,
                Kind = version.Rev is null ? ItemKind.Folder : ItemKind.File,
                Size = version.Size,
                ModifiedUtc = version.ModifiedUtc,
                Version = version.Rev,
                Flags = ItemFlags.Trashed,
            },
            OriginalParentId = DropboxPaths.ParentOf(deleted.PathLower),
            OriginalPath = deleted.PathLower,
            TrashedUtc = version.DeletedUtc,
        };
    }

    /// <summary>
    /// The last version of a deleted path: for a file its revision, for a folder (no history) no revision.
    /// </summary>
    private async Task<DeletedVersion> LastVersionAsync(string path, ItemId handle, CancellationToken cancellationToken)
    {
        byte[] args = DropboxJson.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("path", path);
            DropboxJson.WriteTag(writer, "mode", "path");
            writer.WriteNumber("limit", 1);
            writer.WriteEndObject();
        });

        JsonElement result;
        try
        {
            result = await _provider.Api.CallAsync("files/list_revisions", args, "Reading a deleted item", handle, cancellationToken).ConfigureAwait(false);
        }
        catch (DropboxApiException exception) when (exception.Kind == StorageErrorKind.WrongItemType)
        {
            // A folder, which has no history: it counts as deleted while nothing lives at its path.
            bool live = await _provider.GetMetadataAsync(path, cancellationToken).ConfigureAwait(false) is not null;
            return new DeletedVersion(!live, null, null, null, null);
        }

        JsonElement first = DropboxJson.Array(result, "entries").FirstOrDefault();
        bool isDeleted = DropboxJson.Boolean(result, "is_deleted");
        if (first.ValueKind != JsonValueKind.Object)
        {
            return new DeletedVersion(false, null, null, null, null);
        }

        return new DeletedVersion(
            isDeleted,
            DropboxJson.String(first, "rev"),
            DropboxJson.Int64(first, "size"),
            DropboxJson.Time(first, "client_modified"),
            DropboxJson.Time(result, "server_deleted"));
    }

    private async Task<StorageItem> RestoreFileAsync(string target, string rev, ItemId handle, CancellationToken cancellationToken)
    {
        byte[] args = DropboxJson.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("path", target);
            writer.WriteString("rev", rev);
            writer.WriteEndObject();
        });

        DropboxLog.Request(_provider.Logger, "files/restore", target);
        JsonElement result = await _provider.Api.CallAsync("files/restore", args, "Restoring a deleted file", handle, cancellationToken).ConfigureAwait(false);
        StorageItem item = DropboxItems.ReadItem(result, "Restoring a deleted file");
        _provider.Observe(item);
        return item;
    }

    /// <summary>
    /// Brings a deleted folder back: the folder, and every deleted file and folder that was below it, found
    /// in the deleted listing of the nearest folder that still exists.
    /// </summary>
    private async Task<StorageItem> RestoreFolderAsync(string path, string target, ItemId handle, CancellationToken cancellationToken)
    {
        string anchor = DropboxPaths.ParentOf(path) is { } parent ? DropboxPaths.ToApi(parent) : string.Empty;
        while (anchor.Length > 0 && await _provider.GetMetadataAsync(anchor, cancellationToken).ConfigureAwait(false) is not { IsFolder: true })
        {
            anchor = DropboxPaths.ParentOf(anchor) is { } up ? DropboxPaths.ToApi(up) : string.Empty;
        }

        var below = new List<DropboxEntry>();
        JsonElement result = await _provider.Api.CallAsync("files/list_folder", ListArgs(anchor, DropboxConstants.MaxListLimit), "Listing deleted files", handle, cancellationToken).ConfigureAwait(false);
        while (true)
        {
            foreach (JsonElement entry in DropboxJson.Array(result, "entries"))
            {
                if (DropboxItems.ReadEntry(entry) is { IsDeleted: true } read
                    && read.PathLower.Length > path.Length && DropboxPaths.IsSameOrBelow(path, read.PathLower))
                {
                    below.Add(read);
                }
            }

            if (!DropboxJson.Boolean(result, "has_more") || DropboxJson.String(result, "cursor") is not { } cursor)
            {
                break;
            }

            result = await ContinueAsync(cursor, cancellationToken).ConfigureAwait(false);
        }

        StorageItem folder = await EnsureRestoredFolderAsync(target, handle, cancellationToken).ConfigureAwait(false);
        foreach (DropboxEntry entry in below.OrderBy(e => e.PathLower.Length))
        {
            string destination = target + entry.PathLower[path.Length..];
            DeletedVersion version = await LastVersionAsync(entry.PathLower, handle, cancellationToken).ConfigureAwait(false);
            if (!version.IsDeleted)
            {
                continue;
            }

            if (version.Rev is { } rev)
            {
                await RestoreFileAsync(destination, rev, handle, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await EnsureRestoredFolderAsync(destination, handle, cancellationToken).ConfigureAwait(false);
            }
        }

        return folder;
    }

    private async Task<StorageItem> EnsureRestoredFolderAsync(string path, ItemId handle, CancellationToken cancellationToken)
    {
        if (await _provider.GetMetadataAsync(path, cancellationToken).ConfigureAwait(false) is { IsFolder: true } existing)
        {
            return existing;
        }

        byte[] args = DropboxJson.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("path", path);
            writer.WriteBoolean("autorename", false);
            writer.WriteEndObject();
        });
        JsonElement result = await _provider.Api.CallAsync("files/create_folder_v2", args, "Restoring a deleted folder", handle, cancellationToken).ConfigureAwait(false);
        JsonElement metadata = DropboxJson.Child(result, "metadata") ?? result;
        string lower = DropboxJson.String(metadata, "path_lower") ?? DropboxPaths.Lower(path);
        var folder = new StorageItem
        {
            Id = DropboxPaths.FromApi(lower),
            ParentId = DropboxPaths.ParentOf(lower),
            Name = DropboxJson.String(metadata, "name") ?? DropboxPaths.NameOf(path),
            Kind = ItemKind.Folder,
        };
        _provider.Observe(folder);
        return folder;
    }

    private static string ParseHandle(ItemId trashedItem)
    {
        string value = trashedItem.Value;
        if (!value.StartsWith(Prefix, StringComparison.Ordinal) || value.Length <= Prefix.Length + 1 || value[Prefix.Length] != '/')
        {
            throw new ArgumentException($"'{value}' is not a trash handle of the Dropbox provider.", nameof(trashedItem));
        }

        return value[Prefix.Length..];
    }

    /// <summary>What the history says about a deleted path.</summary>
    private sealed record DeletedVersion(bool IsDeleted, string? Rev, long? Size, DateTimeOffset? ModifiedUtc, DateTimeOffset? DeletedUtc);
}
