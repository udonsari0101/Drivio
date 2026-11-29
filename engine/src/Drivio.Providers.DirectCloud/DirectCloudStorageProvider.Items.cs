using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.DirectCloud;

/// <summary>One page of a file listing: the files, and whether the service said it was the last page.</summary>
internal readonly record struct DirectCloudFilePage(IReadOnlyList<DirectCloudFile> Files, int EntryCount, bool LastPage);

internal sealed partial class DirectCloudStorageProvider
{
    /// <inheritdoc />
    public ValueTask<StorageItem> GetRootAsync(CancellationToken cancellationToken)
    {
        RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(RootItem());
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetItemAsync(ItemId id, CancellationToken cancellationToken)
    {
        DirectCloudApi api = Api;
        cancellationToken.ThrowIfCancellationRequested();
        if (!DirectCloudIds.TryParse(id, out DirectCloudRef parsed))
        {
            return null;
        }

        switch (parsed.Type)
        {
            case DirectCloudItemType.Root:
                return RootItem();
            case DirectCloudItemType.Folder:
                DirectCloudFolder? folder = await TryStatFolderAsync(api, parsed, checkName: true, cancellationToken).ConfigureAwait(false);
                return folder?.ToItem(ParentOf(folder.ParentNode));
            default:
                DirectCloudFile? file = await TryStatFileAsync(api, parsed.Node, parsed.Seq, parsed.Name, cancellationToken).ConfigureAwait(false);
                return file?.ToItem(ParentOf(file.Node));
        }
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetChildAsync(ItemId folder, string name, CancellationToken cancellationToken)
    {
        DirectCloudApi api = Api;
        ArgumentException.ThrowIfNullOrEmpty(name);
        cancellationToken.ThrowIfCancellationRequested();
        if (!DirectCloudIds.TryParse(folder, out DirectCloudRef parsed) || parsed.Type == DirectCloudItemType.File)
        {
            return null;
        }

        if (parsed.Type == DirectCloudItemType.Root)
        {
            (IReadOnlyList<DirectCloudFolder> top, _) = await ReadTopLevelAsync(api, cancellationToken).ConfigureAwait(false);
            return PickByName(top, name, entry => entry.Name)?.ToItem(DirectCloudIds.Root);
        }

        DirectCloudChild? child;
        try
        {
            child = await FindChildAsync(api, parsed.Node, name, null, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            return null;
        }

        return child switch
        {
            { Folder: { } found } => found.ToItem(folder),
            { File: { } found } => found.ToItem(folder),
            _ => null,
        };
    }

    /// <inheritdoc />
    /// <remarks>
    /// Sub-folders come first (the service lists them in one answer), then the files page by page
    /// (<c>limit</c> up to 1,000 and <c>offset</c>, sorted by name). A continuation token is the position in
    /// that combined sequence together with the folder's node; a token of another folder or of another
    /// folder filter is a conflict.
    /// </remarks>
    public async IAsyncEnumerable<ItemPage> ListChildrenAsync(ItemId folder, ListOptions? options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        DirectCloudApi api = Api;
        cancellationToken.ThrowIfCancellationRequested();
        options ??= ListOptions.Default;
        DirectCloudRef parsed = DirectCloudIds.Parse(folder);
        if (parsed.Type == DirectCloudItemType.File)
        {
            throw StorageException.WrongItemType(folder, ItemKind.Folder);
        }

        int pageSize = Math.Clamp(options.PageSize ?? DirectCloudConstants.MaxFilePageSize, 1, DirectCloudConstants.MaxFilePageSize);
        bool foldersOnly = options.FoldersOnly || parsed.Type == DirectCloudItemType.Root;
        long index = ReadCursor(options.ContinuationToken, folder, parsed, options.FoldersOnly);

        IReadOnlyList<DirectCloudFolder> folders = parsed.Type == DirectCloudItemType.Root
            ? (await ReadTopLevelAsync(api, cancellationToken).ConfigureAwait(false)).Folders
            : await ListFoldersAsync(api, parsed.Node, folder, cancellationToken).ConfigureAwait(false);
        ItemId parentOfEntries = folder;
        var seenFiles = new HashSet<long>();
        bool first = true;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var items = new List<StorageItem>(Math.Min(pageSize, 256));
            while (index < folders.Count && items.Count < pageSize)
            {
                items.Add(folders[(int)index].ToItem(parentOfEntries));
                index++;
            }

            bool more;
            if (foldersOnly)
            {
                more = index < folders.Count;
            }
            else if (items.Count < pageSize)
            {
                long offset = index - folders.Count;
                DirectCloudFilePage page = await ListFilesAsync(api, parsed.Node, offset, pageSize - items.Count, folder, cancellationToken).ConfigureAwait(false);
                foreach (DirectCloudFile file in page.Files)
                {
                    if (seenFiles.Add(file.FileSeq))
                    {
                        items.Add(file.ToItem(parentOfEntries));
                    }
                }

                index += page.EntryCount;
                more = !page.LastPage && page.EntryCount > 0;
            }
            else
            {
                more = true;
            }

            // A page without entries is only delivered as the answer for an empty folder.
            if (items.Count > 0 || first)
            {
                yield return new ItemPage(items, more ? WriteCursor(index, parsed, options.FoldersOnly) : null);
            }

            first = false;
            if (!more)
            {
                yield break;
            }
        }
    }

    // ------------------------------------------------------------------------------------------------------
    // Listing and lookup helpers

    /// <summary>The sub-folders of a folder (one answer; the service does not page folder listings).</summary>
    internal async Task<IReadOnlyList<DirectCloudFolder>> ListFoldersAsync(DirectCloudApi api, string node, ItemId? item, CancellationToken cancellationToken)
    {
        JsonElement answer = await api.GetAsync(
            DirectCloudConstants.FoldersIndexPath + "/" + DirectCloudTransport.Segment(node),
            null,
            "folder listing",
            DirectCloudCallKind.Lookup,
            item,
            cancellationToken).ConfigureAwait(false);
        var folders = new List<DirectCloudFolder>();
        foreach (JsonElement entry in Lists(answer))
        {
            if (DirectCloudFolder.Read(entry, node) is { } folder)
            {
                Remember(folder);
                folders.Add(folder);
            }
        }

        return folders;
    }

    /// <summary>One page of the files of a folder, sorted by name.</summary>
    internal static async Task<DirectCloudFilePage> ListFilesAsync(DirectCloudApi api, string node, long offset, int limit, ItemId? item, CancellationToken cancellationToken)
    {
        int size = Math.Clamp(limit, 1, DirectCloudConstants.MaxFilePageSize);
        JsonElement answer = await api.GetAsync(
            DirectCloudConstants.FilesIndexPath + DirectCloudTransport.Segment(node),
            [
                new("sort", "+name"),
                new("limit", size.ToString(CultureInfo.InvariantCulture)),
                new("offset", Math.Max(0, offset).ToString(CultureInfo.InvariantCulture)),
            ],
            "file listing",
            DirectCloudCallKind.Lookup,
            item,
            cancellationToken).ConfigureAwait(false);
        var files = new List<DirectCloudFile>();
        int entries = 0;
        foreach (JsonElement entry in Lists(answer))
        {
            entries++;
            if (DirectCloudFile.Read(entry, node) is { } file)
            {
                files.Add(file);
            }
        }

        bool last;
        if (DirectCloudJson.Find(answer, "lastpage") is { } flag && flag.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            last = flag.GetBoolean();
        }
        else if (DirectCloudJson.Find(answer, "total") is { } totalValue && DirectCloudJson.AsString(totalValue) is { } totalText
            && long.TryParse(totalText, NumberStyles.Integer, CultureInfo.InvariantCulture, out long total))
        {
            last = offset + size >= total;
        }
        else
        {
            last = entries < size;
        }

        return new DirectCloudFilePage(files, entries, last);
    }

    /// <summary>
    /// The child of a folder with the given name, compared without regard to case (an exact match wins), or
    /// <c>null</c>. Folders first, then the file pages. Items with the given sequence numbers are ignored
    /// (the item being renamed). Fails as not found when the folder does not exist.
    /// </summary>
    internal async Task<DirectCloudChild?> FindChildAsync(DirectCloudApi api, string node, string name, (long? FileSeq, long? DirSeq)? ignore, CancellationToken cancellationToken)
    {
        IReadOnlyList<DirectCloudFolder> folders = await ListFoldersAsync(api, node, null, cancellationToken).ConfigureAwait(false);
        DirectCloudFolder? folder = PickByName(
            folders.Where(candidate => ignore?.DirSeq != candidate.DirSeq),
            name,
            candidate => candidate.Name);
        if (folder is not null)
        {
            return new DirectCloudChild(folder, null);
        }

        DirectCloudFile? match = null;
        long offset = 0;
        while (true)
        {
            DirectCloudFilePage page = await ListFilesAsync(api, node, offset, DirectCloudConstants.MaxFilePageSize, null, cancellationToken).ConfigureAwait(false);
            foreach (DirectCloudFile file in page.Files)
            {
                if (ignore?.FileSeq == file.FileSeq || !string.Equals(file.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (string.Equals(file.Name, name, StringComparison.Ordinal))
                {
                    return new DirectCloudChild(null, file);
                }

                match ??= file;
            }

            offset += page.EntryCount;
            if (page.LastPage || page.EntryCount == 0)
            {
                return match is null ? null : new DirectCloudChild(null, match);
            }
        }
    }

    /// <summary>The names of every child of a folder (for choosing a free name).</summary>
    internal async Task<HashSet<string>> ListNamesAsync(DirectCloudApi api, string node, CancellationToken cancellationToken)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (DirectCloudFolder folder in await ListFoldersAsync(api, node, null, cancellationToken).ConfigureAwait(false))
        {
            names.Add(folder.Name);
        }

        long offset = 0;
        while (true)
        {
            DirectCloudFilePage page = await ListFilesAsync(api, node, offset, DirectCloudConstants.MaxFilePageSize, null, cancellationToken).ConfigureAwait(false);
            foreach (DirectCloudFile file in page.Files)
            {
                names.Add(file.Name);
            }

            offset += page.EntryCount;
            if (page.LastPage || page.EntryCount == 0)
            {
                return names;
            }
        }
    }

    /// <summary>
    /// The details of a file (<c>GET files/index/{node}/{file_seq}</c>), or <c>null</c> when it is gone - or,
    /// with <paramref name="expectedName"/>, when it no longer has that name (the handle is dead).
    /// </summary>
    internal static async Task<DirectCloudFile?> TryStatFileAsync(DirectCloudApi api, string node, long fileSeq, string? expectedName, CancellationToken cancellationToken)
    {
        ItemId id = DirectCloudIds.File(fileSeq, node, expectedName ?? "?");
        JsonElement answer;
        try
        {
            answer = await api.GetAsync(
                DirectCloudConstants.FilesIndexPath + DirectCloudTransport.Segment(node) + "/" + fileSeq.ToString(CultureInfo.InvariantCulture),
                null,
                "file details",
                DirectCloudCallKind.Lookup,
                id,
                cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            return null;
        }

        DirectCloudFile? file = DirectCloudFile.Read(DirectCloudJson.Body(answer), node);
        if (file is null || file.FileSeq != fileSeq || (expectedName is not null && !string.Equals(file.Name, expectedName, StringComparison.Ordinal)))
        {
            return null;
        }

        return file;
    }

    /// <summary>The details of a file that must exist (under <paramref name="expectedName"/> when given).</summary>
    internal static async Task<DirectCloudFile> StatFileAsync(DirectCloudApi api, string node, long fileSeq, string? expectedName, CancellationToken cancellationToken) =>
        await TryStatFileAsync(api, node, fileSeq, expectedName, cancellationToken).ConfigureAwait(false)
        ?? throw StorageException.NotFound(DirectCloudIds.File(fileSeq, node, expectedName ?? "?"));

    /// <summary>
    /// The details of a folder, or <c>null</c> when it is gone or no longer where its handle says - or, with
    /// <paramref name="checkName"/>, no longer has the handle's name. System folders of the top level are
    /// looked up in the top-level listing.
    /// </summary>
    internal async Task<DirectCloudFolder?> TryStatFolderAsync(DirectCloudApi api, DirectCloudRef folder, bool checkName, CancellationToken cancellationToken)
    {
        if (folder.IsTopLevel)
        {
            (IReadOnlyList<DirectCloudFolder> top, _) = await ReadTopLevelAsync(api, cancellationToken).ConfigureAwait(false);
            return top.FirstOrDefault(entry =>
                entry.DirSeq == folder.Seq
                && string.Equals(entry.Node, folder.Node, StringComparison.Ordinal)
                && (!checkName || string.Equals(entry.Name, folder.Name, StringComparison.Ordinal)));
        }

        ItemId id = DirectCloudIds.Folder(folder.Seq, folder.Node, folder.ParentNode, folder.Name);
        JsonElement answer;
        try
        {
            answer = await api.GetAsync(
                DirectCloudConstants.FoldersIndexPath + "/" + DirectCloudTransport.Segment(folder.ParentNode) + "/" + folder.Seq.ToString(CultureInfo.InvariantCulture),
                null,
                "folder details",
                DirectCloudCallKind.Lookup,
                id,
                cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            return null;
        }

        DirectCloudFolder? found = DirectCloudFolder.Read(DirectCloudJson.Body(answer), folder.ParentNode);
        if (found is null || found.DirSeq != folder.Seq || !string.Equals(found.Node, folder.Node, StringComparison.Ordinal))
        {
            // Another folder, or this one under a new node: the handle is dead.
            return null;
        }

        found = found with { ParentNode = folder.ParentNode };
        Remember(found);
        return checkName && !string.Equals(found.Name, folder.Name, StringComparison.Ordinal) ? null : found;
    }

    /// <summary>The details of a folder that must exist.</summary>
    internal async Task<DirectCloudFolder> StatFolderAsync(DirectCloudApi api, DirectCloudRef folder, bool checkName, CancellationToken cancellationToken) =>
        await TryStatFolderAsync(api, folder, checkName, cancellationToken).ConfigureAwait(false)
        ?? throw StorageException.NotFound(DirectCloudIds.Folder(folder.Seq, folder.Node, folder.ParentNode, folder.Name));

    /// <summary>A sub-folder of a folder by its <c>dir_seq</c>, or <c>null</c>.</summary>
    internal async Task<DirectCloudFolder?> FindFolderBySeqAsync(DirectCloudApi api, string parentNode, long dirSeq, CancellationToken cancellationToken)
    {
        IReadOnlyList<DirectCloudFolder> folders = await ListFoldersAsync(api, parentNode, null, cancellationToken).ConfigureAwait(false);
        return folders.FirstOrDefault(folder => folder.DirSeq == dirSeq);
    }

    /// <summary>The entry whose name matches exactly, else one that matches without regard to case.</summary>
    private static T? PickByName<T>(IEnumerable<T> entries, string name, Func<T, string> nameOf)
        where T : class
    {
        T? loose = null;
        foreach (T entry in entries)
        {
            string candidate = nameOf(entry);
            if (string.Equals(candidate, name, StringComparison.Ordinal))
            {
                return entry;
            }

            if (loose is null && string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase))
            {
                loose = entry;
            }
        }

        return loose;
    }

    private static StorageItem RootItem() => StorageItem.Folder(DirectCloudIds.Root, string.Empty);

    private static string WriteCursor(long index, DirectCloudRef folder, bool foldersOnly) =>
        string.Create(CultureInfo.InvariantCulture, $"{index}:{(foldersOnly ? 'F' : 'A')}:{folder.Node}");

    private static long ReadCursor(string? token, ItemId folder, DirectCloudRef parsed, bool foldersOnly)
    {
        if (token is null)
        {
            return 0;
        }

        string[] parts = token.Split(':', 3);
        if (parts.Length != 3
            || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out long index)
            || parts[1] != (foldersOnly ? "F" : "A")
            || !string.Equals(parts[2], parsed.Node, StringComparison.Ordinal))
        {
            throw StorageException.Conflict(folder, "the continuation token belongs to another listing");
        }

        return index;
    }
}
