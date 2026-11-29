using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Drivio.Core.Storage;
using Drivio.Providers.Swift.Http;
using Drivio.Providers.Swift.Protocol;

namespace Drivio.Providers.Swift;

internal sealed partial class SwiftStorageProvider
{
    private const string TokenPrefix = "sw:";

    /// <inheritdoc />
    public ValueTask<StorageItem> GetRootAsync(CancellationToken cancellationToken)
    {
        RequireSession();
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(RootItem());
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetItemAsync(ItemId id, CancellationToken cancellationToken)
    {
        SwiftPaths.Validate(id, nameof(id));
        SwiftSession session = RequireSession();
        cancellationToken.ThrowIfCancellationRequested();
        if (SwiftPaths.IsRoot(id))
        {
            return RootItem();
        }

        if (!SwiftPaths.IsFolder(id))
        {
            ObjectHead? head = await HeadAsync(session, SwiftPaths.ToName(id), id, cancellationToken).ConfigureAwait(false);
            return head is null || head.IsDirectoryMarker ? null : head.ToItem(id);
        }

        StorageItem? folder = await ProbeFolderAsync(session, id, cancellationToken).ConfigureAwait(false);
        if (folder is null || folder.Has(ItemFlags.Implicit))
        {
            return folder;
        }

        // The most complete view: the marker may keep the modification time a program set.
        ObjectHead? marker = await HeadAsync(session, SwiftPaths.ToName(id), id, cancellationToken).ConfigureAwait(false);
        return marker?.KeptModified is { } kept ? folder with { ModifiedUtc = kept } : folder;
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetChildAsync(ItemId folder, string name, CancellationToken cancellationToken)
    {
        SwiftPaths.Validate(folder, nameof(folder));
        ArgumentException.ThrowIfNullOrEmpty(name);
        SwiftSession session = RequireSession();
        cancellationToken.ThrowIfCancellationRequested();
        if (!SwiftPaths.IsFolder(folder) || !SwiftPaths.IsListableName(name))
        {
            return null;
        }

        // A file and a folder of the same name can both exist in a container; the folder wins, deterministically.
        ItemId folderId = SwiftPaths.Child(folder, name, isFolder: true);
        ItemId fileId = SwiftPaths.Child(folder, name, isFolder: false);
        Task<StorageItem?> folderProbe = ProbePrefixAsync(session, folderId, cancellationToken);
        Task<ObjectHead?> fileProbe = HeadAsync(session, SwiftPaths.ToName(fileId), fileId, cancellationToken);
        await Task.WhenAll(folderProbe, fileProbe).ConfigureAwait(false);
        StorageItem? asFolder = await folderProbe.ConfigureAwait(false);
        ObjectHead? asFile = await fileProbe.ConfigureAwait(false);
        if (asFolder is not null)
        {
            return asFolder;
        }

        if (asFile is null)
        {
            return null;
        }

        // A folder marker of the older form: an object without '/' that carries the folder content type.
        return asFile.IsDirectoryMarker
            ? StorageItem.Folder(folderId, name, folder, asFile.KeptModified ?? asFile.LastModified)
            : asFile.ToItem(fileId);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ItemPage> ListChildrenAsync(ItemId folder, ListOptions? options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        SwiftPaths.Validate(folder, nameof(folder));
        SwiftSession session = RequireSession();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= ListOptions.Default;

        if (!SwiftPaths.IsFolder(folder))
        {
            ObjectHead? file = await HeadAsync(session, SwiftPaths.ToName(folder), folder, cancellationToken).ConfigureAwait(false);
            throw file is null ? StorageException.NotFound(folder) : StorageException.WrongItemType(folder, ItemKind.Folder);
        }

        string prefix = SwiftPaths.ToName(folder);
        int limit = Math.Clamp(options.PageSize ?? session.Info.ListingLimit, 1, session.Info.ListingLimit);
        string? marker = DecodeToken(options.ContinuationToken, folder);
        bool first = options.ContinuationToken is null;
        bool isRoot = SwiftPaths.IsRoot(folder);
        var folders = new HashSet<string>(StringComparer.Ordinal);
        SwiftLog.Request(_logger, "List", prefix);

        while (true)
        {
            List<SwiftObjectEntry> entries;
            try
            {
                entries = await ListObjectsAsync(session, session.Container, prefix, "/", marker, limit, folder, cancellationToken).ConfigureAwait(false);
            }
            catch (StorageException exception) when (marker is not null && exception.Kind == StorageErrorKind.Unknown && exception.ProviderCode == "400")
            {
                throw new StorageException(StorageErrorKind.Conflict, "The listing can no longer be continued; start again from the first page.", exception)
                {
                    ItemId = folder,
                    ProviderCode = exception.ProviderCode,
                };
            }

            var items = new List<StorageItem>(entries.Count);
            foreach (SwiftObjectEntry entry in entries)
            {
                if (ToChild(entry, prefix, folder, options.FoldersOnly, folders) is { } item)
                {
                    items.Add(item);
                }
            }

            if (first && entries.Count == 0 && !isRoot
                && await ProbeFolderAsync(session, folder, cancellationToken).ConfigureAwait(false) is null)
            {
                throw StorageException.NotFound(folder);
            }

            first = false;
            string? next = entries.Count >= limit ? LastName(entries) : null;
            yield return new ItemPage(items, next is null ? null : TokenPrefix + next);
            if (next is null)
            {
                yield break;
            }

            marker = next;
        }
    }

    // ------------------------------------------------------------------------------------------------------
    // Listings

    /// <summary>One page of a container listing in JSON; a missing container is <see cref="StorageErrorKind.NotFound"/>.</summary>
    internal async Task<List<SwiftObjectEntry>> ListObjectsAsync(
        SwiftSession session,
        string container,
        string prefix,
        string? delimiter,
        string? marker,
        int limit,
        ItemId? item,
        CancellationToken cancellationToken)
    {
        var query = new StringBuilder("format=json&limit=").Append(limit.ToString(CultureInfo.InvariantCulture));
        if (prefix.Length > 0)
        {
            query.Append("&prefix=").Append(Uri.EscapeDataString(prefix));
        }

        if (delimiter is not null)
        {
            query.Append("&delimiter=").Append(Uri.EscapeDataString(delimiter));
        }

        if (marker is not null)
        {
            query.Append("&marker=").Append(Uri.EscapeDataString(marker));
        }

        HttpResponseMessage response = await session.SendAsync(
            new SwiftRequest
            {
                Method = HttpMethod.Get,
                Path = SwiftPaths.ContainerPath(container),
                Query = query.ToString(),
                Operation = "Listing a folder",
                Item = item,
                ErrorContext = SwiftErrorContext.Container,
                Configure = message => message.Headers.Accept.ParseAdd("application/json"),
            },
            cancellationToken).ConfigureAwait(false);
        return await session.ReadJsonAsync(response, SwiftJsonContext.Default.ListSwiftObjectEntry, "Listing a folder", cancellationToken).ConfigureAwait(false) ?? [];
    }

    /// <summary>Every object whose name starts with <paramref name="prefix"/>, page by page, in name order.</summary>
    internal async IAsyncEnumerable<SwiftObjectEntry> EnumerateObjectsAsync(
        SwiftSession session,
        string container,
        string prefix,
        ItemId? item,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string? marker = null;
        int limit = session.Info.ListingLimit;
        while (true)
        {
            List<SwiftObjectEntry> entries = await ListObjectsAsync(session, container, prefix, null, marker, limit, item, cancellationToken).ConfigureAwait(false);
            foreach (SwiftObjectEntry entry in entries)
            {
                if (entry.Name is { } name && name.StartsWith(prefix, StringComparison.Ordinal))
                {
                    yield return entry;
                }
            }

            if (entries.Count < limit || LastName(entries) is not { } last)
            {
                yield break;
            }

            marker = last;
        }
    }

    private static string? LastName(List<SwiftObjectEntry> entries) =>
        entries.Count == 0 ? null : entries[^1].Name ?? entries[^1].Subdir;

    /// <summary>The item a delimiter-listing entry stands for below <paramref name="prefix"/>, or <c>null</c> when it is left out.</summary>
    private static StorageItem? ToChild(SwiftObjectEntry entry, string prefix, ItemId folder, bool foldersOnly, HashSet<string> folders)
    {
        if (entry.Subdir is { } subdir)
        {
            if (!subdir.StartsWith(prefix, StringComparison.Ordinal) || !subdir.EndsWith('/'))
            {
                return null;
            }

            string folderName = subdir[prefix.Length..^1];
            return SwiftPaths.IsListableName(folderName) && folders.Add(folderName)
                ? StorageItem.Folder(SwiftPaths.Child(folder, folderName, isFolder: true), folderName, folder)
                : null;
        }

        if (entry.Name is not { } objectName || !objectName.StartsWith(prefix, StringComparison.Ordinal) || objectName.Length == prefix.Length)
        {
            // The folder's own marker, or something outside the prefix.
            return null;
        }

        string name = objectName[prefix.Length..];
        if (!SwiftPaths.IsListableName(name))
        {
            return null;
        }

        (string? contentType, long? swiftBytes) = SwiftMetadata.SplitContentType(entry.ContentType);
        if (SwiftMetadata.IsDirectoryType(contentType) && (entry.Bytes ?? 0) == 0 && swiftBytes is null)
        {
            // A folder marker of the older form (no trailing '/').
            return folders.Add(name)
                ? StorageItem.Folder(SwiftPaths.Child(folder, name, isFolder: true), name, folder, SwiftMetadata.ParseListingTime(entry.LastModified))
                : null;
        }

        return foldersOnly ? null : FileItem(entry, SwiftPaths.Child(folder, name, isFolder: false), name, folder, contentType, swiftBytes);
    }

    /// <summary>The item of a listed object.</summary>
    internal static StorageItem FileItem(SwiftObjectEntry entry, ItemId id, string name, ItemId parent, string? contentType, long? swiftBytes)
    {
        bool large = entry.SloEtag is not null || swiftBytes is not null;
        string? version = SwiftPaths.NormalizeETag(entry.SloEtag) ?? SwiftPaths.NormalizeETag(entry.Hash);
        return new StorageItem
        {
            Id = id,
            ParentId = parent,
            Name = name,
            Kind = ItemKind.File,
            Size = swiftBytes ?? entry.Bytes,
            ModifiedUtc = SwiftMetadata.ParseListingTime(entry.LastModified),
            Version = version,
            ContentVersion = version,
            Hashes = !large && SwiftPaths.Md5FromETag(version) is { } md5 ? [md5] : [],
            MimeType = contentType,
        };
    }

    // ------------------------------------------------------------------------------------------------------
    // Lookups

    /// <summary>The state of an object of the drive's container, or <c>null</c> when there is none.</summary>
    internal Task<ObjectHead?> HeadAsync(SwiftSession session, string name, ItemId? item, CancellationToken cancellationToken) =>
        HeadAsync(session, session.Container, name, item, cancellationToken);

    /// <summary>The state of an object, or <c>null</c> when there is none.</summary>
    internal static async Task<ObjectHead?> HeadAsync(SwiftSession session, string container, string name, ItemId? item, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await session.SendAsync(
            new SwiftRequest
            {
                Method = HttpMethod.Head,
                Path = SwiftPaths.ObjectPath(container, name),
                Operation = "Reading object metadata",
                Item = item,
                Accept = [404],
            },
            cancellationToken).ConfigureAwait(false);
        return (int)response.StatusCode == 404 ? null : ObjectHead.From(response, name);
    }

    /// <summary>
    /// Whether objects live below a folder's prefix (its marker included) and the folder's item; <c>null</c>
    /// when nothing has the prefix. Does not look for a folder marker of the older form.
    /// </summary>
    private async Task<StorageItem?> ProbePrefixAsync(SwiftSession session, ItemId id, CancellationToken cancellationToken)
    {
        string prefix = SwiftPaths.ToName(id);
        List<SwiftObjectEntry> entries = await ListObjectsAsync(session, session.Container, prefix, null, null, 1, id, cancellationToken).ConfigureAwait(false);
        if (entries.Count == 0 || entries[0].Name is not { } firstName)
        {
            return null;
        }

        // The marker is the smallest name with the prefix, so it comes first when it exists.
        bool marker = string.Equals(firstName, prefix, StringComparison.Ordinal);
        return new StorageItem
        {
            Id = id,
            ParentId = SwiftPaths.ParentOf(id),
            Name = SwiftPaths.NameOf(id),
            Kind = ItemKind.Folder,
            ModifiedUtc = marker ? SwiftMetadata.ParseListingTime(entries[0].LastModified) : null,
            Flags = marker ? ItemFlags.None : ItemFlags.Implicit,
        };
    }

    /// <summary>
    /// Whether a folder exists - as a marker object, because objects live below its prefix, or as a marker of
    /// the older form - and its item; <c>null</c> when it does not.
    /// </summary>
    internal async Task<StorageItem?> ProbeFolderAsync(SwiftSession session, ItemId id, CancellationToken cancellationToken)
    {
        if (SwiftPaths.IsRoot(id))
        {
            return RootItem();
        }

        StorageItem? folder = await ProbePrefixAsync(session, id, cancellationToken).ConfigureAwait(false);
        if (folder is not null)
        {
            return folder;
        }

        string legacy = SwiftPaths.ToName(id).TrimEnd('/');
        ObjectHead? head = await HeadAsync(session, legacy, id, cancellationToken).ConfigureAwait(false);
        return head is { IsDirectoryMarker: true }
            ? StorageItem.Folder(id, SwiftPaths.NameOf(id), SwiftPaths.ParentOf(id), head.KeptModified ?? head.LastModified)
            : null;
    }

    /// <summary>Whether any object lives below a folder's prefix other than its own marker.</summary>
    internal async Task<bool> HasChildrenAsync(SwiftSession session, ItemId folder, CancellationToken cancellationToken)
    {
        string prefix = SwiftPaths.ToName(folder);
        List<SwiftObjectEntry> entries = await ListObjectsAsync(session, session.Container, prefix, null, null, 2, folder, cancellationToken).ConfigureAwait(false);
        return entries.Exists(entry => entry.Name is { } name && !string.Equals(name, prefix, StringComparison.Ordinal));
    }

    /// <summary>Whether a folder exists (the root always does).</summary>
    internal async Task<bool> FolderExistsAsync(SwiftSession session, ItemId folder, CancellationToken cancellationToken) =>
        SwiftPaths.IsRoot(folder) || await ProbeFolderAsync(session, folder, cancellationToken).ConfigureAwait(false) is not null;

    private static string? DecodeToken(string? token, ItemId folder)
    {
        if (token is null)
        {
            return null;
        }

        if (!token.StartsWith(TokenPrefix, StringComparison.Ordinal) || token.Length == TokenPrefix.Length)
        {
            throw new StorageException(StorageErrorKind.Conflict, "The listing token does not belong to this listing; start again from the first page.")
            {
                ItemId = folder,
            };
        }

        string marker = token[TokenPrefix.Length..];
        if (!marker.StartsWith(SwiftPaths.ToName(folder), StringComparison.Ordinal))
        {
            throw new StorageException(StorageErrorKind.Conflict, "The listing token belongs to another folder; start again from the first page.")
            {
                ItemId = folder,
            };
        }

        return marker;
    }
}
