using System.Runtime.CompilerServices;
using System.Text.Json;
using Drivio.Core.Storage;
using Drivio.Providers.Dropbox.Api;

namespace Drivio.Providers.Dropbox;

internal sealed partial class DropboxStorageProvider
{
    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetItemAsync(ItemId id, CancellationToken cancellationToken)
    {
        RequireConnected();
        cancellationToken.ThrowIfCancellationRequested();
        string path = DropboxPaths.ToApi(id);
        if (path.Length == 0)
        {
            return DropboxItems.Root;
        }

        return await GetMetadataAsync(path, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetChildAsync(ItemId folder, string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        RequireConnected();
        cancellationToken.ThrowIfCancellationRequested();
        if (!StoragePath.IsValidSegment(name) || name.Contains('\\', StringComparison.Ordinal))
        {
            // No item of this store can carry such a name.
            return null;
        }

        return await GetMetadataAsync(DropboxPaths.Child(folder, name), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ItemPage> ListChildrenAsync(
        ItemId folder,
        ListOptions? options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        RequireConnected();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= ListOptions.Default;
        string path = DropboxPaths.ToApi(folder);
        int pageSize = Math.Clamp(options.PageSize ?? DropboxConstants.MaxListLimit, 1, DropboxConstants.MaxListLimit);

        JsonElement result;
        if (options.ContinuationToken is { Length: > 0 } token)
        {
            result = await ContinueListingAsync(token, folder, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            byte[] args = DropboxJson.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("path", path);
                writer.WriteBoolean("recursive", false);
                writer.WriteBoolean("include_deleted", false);
                writer.WriteBoolean("include_mounted_folders", true);
                writer.WriteBoolean("include_non_downloadable_files", true);
                writer.WriteNumber("limit", pageSize);
                writer.WriteEndObject();
            });
            DropboxLog.Request(_logger, "files/list_folder", path);
            result = await Api.CallAsync("files/list_folder", args, "Listing a folder", folder, cancellationToken).ConfigureAwait(false);
        }

        RememberFolder(path);
        bool firstPage = true;
        while (true)
        {
            var items = new List<StorageItem>();
            foreach (JsonElement entry in DropboxJson.Array(result, "entries"))
            {
                if (DropboxItems.ReadEntry(entry, path) is { Item: { } item })
                {
                    Observe(item);
                    if (!options.FoldersOnly || item.IsFolder)
                    {
                        items.Add(item);
                    }
                }
            }

            bool hasMore = DropboxJson.Boolean(result, "has_more");
            string? cursor = DropboxJson.String(result, "cursor");
            if (hasMore && string.IsNullOrEmpty(cursor))
            {
                throw new StorageException(StorageErrorKind.Transient, "Listing a folder: the service announced more entries without a cursor.") { ItemId = folder };
            }

            // The service treats its limit as approximate; pages never exceed the size that was asked for.
            if (items.Count == 0)
            {
                if (firstPage || hasMore)
                {
                    yield return new ItemPage([], hasMore ? cursor : null);
                }
            }
            else
            {
                for (int start = 0; start < items.Count; start += pageSize)
                {
                    int count = Math.Min(pageSize, items.Count - start);
                    bool last = start + count >= items.Count;
                    yield return new ItemPage(items.GetRange(start, count), last && hasMore ? cursor : null);
                }
            }

            if (!hasMore)
            {
                yield break;
            }

            cancellationToken.ThrowIfCancellationRequested();
            firstPage = false;
            result = await ContinueListingAsync(cursor!, folder, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Reads the metadata of a path; <c>null</c> when nothing lives there.</summary>
    internal async Task<StorageItem?> GetMetadataAsync(string path, CancellationToken cancellationToken)
    {
        if (path.Length == 0)
        {
            return DropboxItems.Root;
        }

        byte[] args = DropboxJson.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("path", path);
            writer.WriteBoolean("include_deleted", false);
            writer.WriteEndObject();
        });

        DropboxLog.Request(_logger, "files/get_metadata", path);
        JsonElement result;
        try
        {
            result = await Api.CallAsync("files/get_metadata", args, "Reading an item", null, cancellationToken).ConfigureAwait(false);
        }
        catch (DropboxApiException exception) when (exception.Kind is StorageErrorKind.NotFound or StorageErrorKind.WrongItemType or StorageErrorKind.InvalidName)
        {
            // Nothing there, a file where a folder was expected on the way, or a name the store cannot hold.
            return null;
        }

        if (DropboxItems.ReadEntry(result) is not { Item: { } item })
        {
            return null;
        }

        Observe(item);
        return item;
    }

    private async Task<JsonElement> ContinueListingAsync(string cursor, ItemId folder, CancellationToken cancellationToken)
    {
        try
        {
            return await Api.CallAsync("files/list_folder/continue", DropboxJson.Object("cursor", cursor), "Continuing a folder listing", folder, cancellationToken).ConfigureAwait(false);
        }
        catch (DropboxApiException exception) when (exception.Error.Has("reset") || exception.Error.Status == 400)
        {
            // The cursor expired or is not a cursor at all: the caller lists again from the first page.
            throw new StorageException(StorageErrorKind.Conflict, "The continuation of the listing is no longer valid.", exception)
            {
                ItemId = folder,
                ProviderCode = exception.ProviderCode,
            };
        }
    }
}
