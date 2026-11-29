using System.Runtime.CompilerServices;
using System.Text;
using Drivio.Core.Storage;

namespace Drivio.Providers.BackblazeB2;

internal sealed partial class B2NativeStorageProvider
{
    /// <inheritdoc />
    public ValueTask<StorageItem> GetRootAsync(CancellationToken cancellationToken)
    {
        _ = Client;
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(StorageItem.Folder(RootId, string.Empty));
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetItemAsync(ItemId id, CancellationToken cancellationToken)
    {
        if (id == RootId)
        {
            return await GetRootAsync(cancellationToken).ConfigureAwait(false);
        }

        if (id.IsEmpty || !id.Value.StartsWith("/", StringComparison.Ordinal))
        {
            return null;
        }

        string key = Key(id);
        if (id.Value.EndsWith("/", StringComparison.Ordinal))
        {
            B2FilePage page = await ListNamesAsync(key, delimiter: null, 1, null, cancellationToken).ConfigureAwait(false);
            B2File? first = page.Files.FirstOrDefault(file => file.FileName?.StartsWith(key, StringComparison.Ordinal) == true);
            return first is not null
                ? FolderItem(id, first.FileName == key && first.Action == "upload" ? first.ModifiedUtc : null)
                : null;
        }

        B2File? fileItem = await FindExactAsync(key, cancellationToken).ConfigureAwait(false);
        return fileItem is null ? null : FileItem(fileItem);
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetChildAsync(ItemId folder, string name, CancellationToken cancellationToken)
    {
        ItemId file = Child(folder, name);
        return await TryGetItemAsync(file, cancellationToken).ConfigureAwait(false)
            ?? await TryGetItemAsync(Child(folder, name, folder: true), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ItemPage> ListChildrenAsync(ItemId folder, ListOptions? options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        _ = Client;
        options ??= ListOptions.Default;
        string prefix = Key(folder);
        if (folder != RootId && !prefix.EndsWith("/", StringComparison.Ordinal))
        {
            throw StorageException.WrongItemType(folder, ItemKind.Folder);
        }

        int pageSize = Math.Clamp(options.PageSize ?? 1000, 1, 1000);
        string? cursor = Decode(options.ContinuationToken);
        bool first = cursor is null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            B2FilePage page = await ListNamesAsync(prefix, "/", pageSize, cursor, cancellationToken).ConfigureAwait(false);
            var items = new List<StorageItem>(page.Files.Count);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (B2File file in page.Files)
            {
                if (file.FileName is not { } key || !key.StartsWith(prefix, StringComparison.Ordinal) || key == prefix)
                {
                    continue;
                }

                string suffix = key[prefix.Length..];
                bool isFolder = file.Action == "folder" || suffix.EndsWith("/", StringComparison.Ordinal);
                string name = suffix.TrimEnd('/');
                if (name.Length == 0 || name.Contains('/') || !seen.Add(name))
                {
                    continue;
                }

                if (isFolder)
                {
                    items.Add(FolderItem(FromKey(key, folder: true), file.Action == "upload" ? file.ModifiedUtc : null));
                }
                else if (!options.FoldersOnly)
                {
                    items.Add(FileItem(file));
                }
            }

            if (first && page.Files.Count == 0 && folder != RootId
                && await FindExactAsync(prefix, cancellationToken).ConfigureAwait(false) is null)
            {
                throw StorageException.NotFound(folder);
            }

            first = false;
            string? next = page.NextFileName;
            yield return new ItemPage(items, next is null ? null : Encode(next));
            if (next is null)
            {
                yield break;
            }

            cursor = next;
        }
    }

    internal async Task<B2File?> FindExactAsync(string key, CancellationToken cancellationToken)
    {
        B2FilePage page = await ListNamesAsync(key, null, 1, null, cancellationToken).ConfigureAwait(false);
        return page.Files.FirstOrDefault(file => file.Action == "upload"
            && string.Equals(file.FileName, key, StringComparison.Ordinal));
    }

    internal Task<B2FilePage> ListNamesAsync(string prefix, string? delimiter, int count, string? start,
        CancellationToken cancellationToken) =>
        Client.CallAsync<B2FilePage>("b2_list_file_names",
            new { bucketId = BucketId, prefix, delimiter, maxFileCount = count, startFileName = start }, cancellationToken);

    internal StorageItem FileItem(B2File file)
    {
        string name = file.FileName ?? throw new StorageException(StorageErrorKind.NotSupported, "The B2 file has no name.");
        ItemId id = FromKey(name, folder: false);
        string? sha1 = file.ContentSha1;
        return new StorageItem
        {
            Id = id,
            ParentId = Parent(id),
            Name = BaseName(id),
            Kind = ItemKind.File,
            Size = file.ContentLength,
            ModifiedUtc = file.ModifiedUtc,
            Version = file.FileId,
            ContentVersion = file.FileId,
            MimeType = file.ContentType,
            Hashes = sha1 is { Length: 40 } && sha1.All(Uri.IsHexDigit)
                ? [new ContentHash(HashAlgorithms.Sha1, sha1.ToLowerInvariant())] : [],
            Flags = ItemFlags.Versioned,
        };
    }

    internal static StorageItem FolderItem(ItemId id, DateTimeOffset? modifiedUtc = null) =>
        StorageItem.Folder(id, BaseName(id), Parent(id), modifiedUtc);

    internal static ItemId Parent(ItemId id)
    {
        string path = id.Value.TrimEnd('/');
        int slash = path.LastIndexOf('/');
        return slash <= 0 ? RootId : new ItemId(path[..(slash + 1)]);
    }

    internal static string BaseName(ItemId id)
    {
        string path = id.Value.TrimEnd('/');
        return path[(path.LastIndexOf('/') + 1)..];
    }

    private static string Encode(string token) => Convert.ToBase64String(Encoding.UTF8.GetBytes(token));

    private static string? Decode(string? token)
    {
        if (token is null)
        {
            return null;
        }

        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(token));
        }
        catch (FormatException exception)
        {
            throw new StorageException(StorageErrorKind.Conflict, "The B2 listing cursor is invalid.", exception);
        }
    }
}
