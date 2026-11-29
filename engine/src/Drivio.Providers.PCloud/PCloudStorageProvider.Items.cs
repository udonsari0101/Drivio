using System.Runtime.CompilerServices;
using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.PCloud;

internal sealed partial class PCloudStorageProvider
{
    /// <inheritdoc />
    public ValueTask<StorageItem> GetRootAsync(CancellationToken cancellationToken)
    {
        RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();

        // The root of every account is folder 0; it cannot disappear.
        return ValueTask.FromResult(StorageItem.Folder(PCloudIds.Root, string.Empty));
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetItemAsync(ItemId id, CancellationToken cancellationToken)
    {
        PCloudApi api = Api;
        cancellationToken.ThrowIfCancellationRequested();
        if (!PCloudIds.TryParse(id.Value, out bool isFolder, out long number))
        {
            return null;
        }

        try
        {
            if (isFolder)
            {
                PCloudEntry folder = await ListFolderAsync(api, number, foldersOnly: true, withContents: false, cancellationToken).ConfigureAwait(false);
                return folder.ToItem();
            }

            // checksumfile answers with the metadata and the standard digests in one call.
            (PCloudEntry file, IReadOnlyList<ContentHash> hashes) = await ChecksumAsync(api, number, cancellationToken).ConfigureAwait(false);
            return PCloudConstants.IsSessionFile(file.Name) ? null : file.ToItem(hashes);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetChildAsync(ItemId folder, string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        PCloudApi api = Api;
        cancellationToken.ThrowIfCancellationRequested();
        if (!PCloudIds.TryParse(folder.Value, out bool isFolder, out long folderId) || !isFolder || PCloudConstants.IsSessionFile(name))
        {
            return null;
        }

        PCloudEntry? child;
        try
        {
            child = await FindChildAsync(api, folderId, name, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            return null;
        }

        return child?.ToItem();
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ItemPage> ListChildrenAsync(ItemId folder, ListOptions? options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        PCloudApi api = Api;
        cancellationToken.ThrowIfCancellationRequested();
        options ??= ListOptions.Default;
        long folderId = FolderId(folder);
        if (options.ContinuationToken is not null)
        {
            // The service returns a folder in one answer; this provider never hands out continuation tokens.
            throw new StorageException(StorageErrorKind.Conflict, "The continuation token does not belong to this provider.") { ItemId = folder };
        }

        PCloudEntry listed = await ListFolderAsync(api, folderId, options.FoldersOnly, withContents: true, cancellationToken).ConfigureAwait(false);
        int pageSize = Math.Clamp(options.PageSize ?? PCloudConstants.MaxListPageSize, 1, PCloudConstants.MaxListPageSize);
        var page = new List<StorageItem>(Math.Min(pageSize, listed.Contents?.Count ?? 0));
        bool any = false;
        foreach (PCloudEntry entry in listed.Contents ?? [])
        {
            if ((options.FoldersOnly && !entry.IsFolder) || (!entry.IsFolder && PCloudConstants.IsSessionFile(entry.Name)))
            {
                continue;
            }

            page.Add(entry.ToItem());
            if (page.Count == pageSize)
            {
                any = true;
                yield return new ItemPage(page, null);
                cancellationToken.ThrowIfCancellationRequested();
                page = new List<StorageItem>(pageSize);
            }
        }

        if (page.Count > 0 || !any)
        {
            yield return new ItemPage(page, null);
        }
    }

    /// <summary>Lists a folder: its own metadata with (optionally) its children.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.NotFound"/> when the folder does not exist.</exception>
    internal static async Task<PCloudEntry> ListFolderAsync(PCloudApi api, long folderId, bool foldersOnly, bool withContents, CancellationToken cancellationToken)
    {
        var query = new PCloudQuery().Add("folderid", folderId);
        if (foldersOnly)
        {
            query.Flag("nofiles");
        }

        ItemId id = PCloudIds.Folder(folderId);
        JsonElement answer = await api.CallAsync("listfolder", query, cancellationToken, id).ConfigureAwait(false);
        return ReadMetadata(answer, "listfolder", withContents);
    }

    /// <summary>The child of a folder with exactly this name (the service compares names exactly), or <c>null</c>.</summary>
    internal static async Task<PCloudEntry?> FindChildAsync(PCloudApi api, long folderId, string name, CancellationToken cancellationToken)
    {
        PCloudEntry listed = await ListFolderAsync(api, folderId, foldersOnly: false, withContents: true, cancellationToken).ConfigureAwait(false);
        foreach (PCloudEntry entry in listed.Contents ?? [])
        {
            if (string.Equals(entry.Name, name, StringComparison.Ordinal))
            {
                return entry;
            }
        }

        return null;
    }

    /// <summary>The metadata of a file.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.NotFound"/> when the file does not exist.</exception>
    internal static async Task<PCloudEntry> StatAsync(PCloudApi api, long fileId, CancellationToken cancellationToken, PCloudErrorContext context = PCloudErrorContext.Item)
    {
        ItemId id = PCloudIds.File(fileId);
        JsonElement answer = await api.CallAsync("stat", new PCloudQuery().Add("fileid", fileId), cancellationToken, id, context).ConfigureAwait(false);
        return ReadMetadata(answer, "stat", withContents: false);
    }

    /// <summary>The metadata and the standard digests of a file.</summary>
    internal static async Task<(PCloudEntry File, IReadOnlyList<ContentHash> Hashes)> ChecksumAsync(PCloudApi api, long fileId, CancellationToken cancellationToken)
    {
        ItemId id = PCloudIds.File(fileId);
        JsonElement answer = await api.CallAsync("checksumfile", new PCloudQuery().Add("fileid", fileId), cancellationToken, id).ConfigureAwait(false);
        PCloudEntry entry = ReadMetadata(answer, "checksumfile", withContents: false);
        var hashes = new List<ContentHash>(3);
        foreach (string algorithm in (ReadOnlySpan<string>)[HashAlgorithms.Sha1, HashAlgorithms.Md5, HashAlgorithms.Sha256])
        {
            if (PCloudJson.GetString(answer, algorithm) is { Length: > 0 } value && IsHex(value))
            {
                hashes.Add(new ContentHash(algorithm, value.ToLowerInvariant()));
            }
        }

        return (entry, hashes);
    }

    /// <summary>Reads the <c>metadata</c> member of an answer (an object, or an array whose first entry is meant).</summary>
    internal static PCloudEntry ReadMetadata(JsonElement answer, string method, bool withContents)
    {
        JsonElement? metadata = PCloudJson.Get(answer, "metadata");
        if (metadata is { ValueKind: JsonValueKind.Array } array && array.GetArrayLength() > 0)
        {
            metadata = array[0];
        }

        return metadata is { } value && PCloudEntry.Parse(value, withContents) is { } entry
            ? entry
            : throw new StorageException(StorageErrorKind.Transient, $"pCloud {method}: the answer carries no metadata.") { ProviderCode = "invalid.response" };
    }

    private static bool IsHex(string value)
    {
        foreach (char c in value)
        {
            if (!char.IsAsciiHexDigit(c))
            {
                return false;
            }
        }

        return true;
    }
}
