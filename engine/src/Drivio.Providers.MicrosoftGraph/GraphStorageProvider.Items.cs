using System.Runtime.CompilerServices;
using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.MicrosoftGraph;

internal sealed partial class GraphStorageProvider
{
    /// <inheritdoc />
    public async ValueTask<StorageItem> GetRootAsync(CancellationToken cancellationToken)
    {
        GraphConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        if (connection.Kind != GraphRootKind.Folder)
        {
            return VirtualRoot(connection);
        }

        GraphRef root = connection.Root!.Value;
        JsonElement? item = await Client.TryGetJsonAsync(ItemAddress(root), "GET root", root.ToItemId(), cancellationToken).ConfigureAwait(false);
        if (item is not { } found || GraphJson.IsDeleted(found))
        {
            throw new StorageException(StorageErrorKind.NotFound, "The folder the drive is rooted at no longer exists.") { ItemId = root.ToItemId() };
        }

        return ReadAnswer(connection, found, root.DriveId);
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetItemAsync(ItemId id, CancellationToken cancellationToken)
    {
        GraphConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        if (id == connection.RootId && connection.Kind != GraphRootKind.Folder)
        {
            return VirtualRoot(connection);
        }

        if (!GraphIds.TryParse(id, out GraphRef reference)
            || (connection.Shortcuts.TryGetValue(id, out GraphShortcut? shortcut) && shortcut.Removed))
        {
            return null;
        }

        return await GetItemAsync(connection, reference, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetChildAsync(ItemId folder, string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        GraphConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        if (GraphIds.IsVirtual(folder))
        {
            if (folder != connection.RootId)
            {
                return null;
            }

            await foreach (ItemPage page in ListVirtualAsync(connection, foldersOnly: false, cancellationToken).ConfigureAwait(false))
            {
                StorageItem? match = page.Items
                    .Where(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(item => item.ModifiedUtc ?? DateTimeOffset.MinValue)
                    .FirstOrDefault();
                if (match is not null)
                {
                    return match;
                }
            }

            return null;
        }

        if (!GraphIds.TryParse(folder, out GraphRef parent) || Names.Check(name) != NameProblem.None)
        {
            // Nothing can live under a name the service refuses to store.
            return null;
        }

        JsonElement? item = await Client.TryGetJsonAsync(
            Client.Resolve(GraphPaths.ChildPath(parent, name) + "?$select=" + GraphConstants.ItemSelect),
            "GET child",
            folder,
            cancellationToken).ConfigureAwait(false);
        if (item is not { } found || GraphJson.IsDeleted(found))
        {
            return null;
        }

        return ReadAnswer(connection, found, parent.DriveId);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ItemPage> ListChildrenAsync(ItemId folder, ListOptions? options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        GraphConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= ListOptions.Default;
        if (GraphIds.IsVirtual(folder))
        {
            if (folder != connection.RootId)
            {
                throw StorageException.NotFound(folder);
            }

            await foreach (ItemPage page in ListVirtualAsync(connection, options.FoldersOnly, cancellationToken).ConfigureAwait(false))
            {
                yield return page;
            }

            yield break;
        }

        if (!GraphIds.TryParse(folder, out GraphRef parent))
        {
            throw StorageException.NotFound(folder);
        }

        Uri address;
        if (options.ContinuationToken is { } token)
        {
            address = GraphPaths.UnpackToken(token, folder) is { } link && Client.IsApiAddress(link)
                ? link
                : throw new StorageException(StorageErrorKind.Conflict, "The listing cannot be resumed from this token; start from the first page.") { ItemId = folder };
        }
        else
        {
            int top = Math.Clamp(options.PageSize ?? GraphConstants.MaxPageSize, 1, GraphConstants.MaxPageSize);
            address = Client.Resolve(parent.Path + "/children?$top=" + top.ToString(System.Globalization.CultureInfo.InvariantCulture) + "&$select=" + GraphConstants.ItemSelect);
        }

        bool first = options.ContinuationToken is null;
        await foreach ((IReadOnlyList<JsonElement> values, Uri? next) in Client.GetPagesAsync(address, "GET children", folder, cancellationToken).ConfigureAwait(false))
        {
            if (first && values.Count == 0 && next is null)
            {
                // An empty answer is also what a file gives; tell the two apart.
                StorageItem? self = await GetItemAsync(connection, parent, cancellationToken).ConfigureAwait(false);
                if (self is null)
                {
                    throw StorageException.NotFound(folder);
                }

                if (!self.IsFolder)
                {
                    throw StorageException.WrongItemType(folder, ItemKind.Folder);
                }
            }

            first = false;
            var items = new List<StorageItem>(values.Count);
            foreach (JsonElement value in values)
            {
                if (GraphJson.IsDeleted(value))
                {
                    continue;
                }

                StorageItem item = ReadAnswer(connection, value, parent.DriveId, parentOverride: folder);
                if (!options.FoldersOnly || item.IsFolder)
                {
                    items.Add(item);
                }
            }

            yield return new ItemPage(items, next is null ? null : GraphPaths.PackToken(folder, next));
        }
    }

    // ------------------------------------------------------------------------------------------------------
    // Helpers for the other parts

    /// <summary>The API address of an item with the provider's selection.</summary>
    internal Uri ItemAddress(GraphRef reference, string? select = null) =>
        Client.Resolve(reference.Path + "?$select=" + (select ?? GraphConstants.ItemSelect));

    /// <summary>Reads an item; <c>null</c> when it does not exist or is deleted.</summary>
    internal async Task<StorageItem?> GetItemAsync(GraphConnection connection, GraphRef reference, CancellationToken cancellationToken, string? select = null)
    {
        JsonElement? item = await Client.TryGetJsonAsync(ItemAddress(reference, select), "GET item", reference.ToItemId(), cancellationToken).ConfigureAwait(false);
        if (item is not { } found || GraphJson.IsDeleted(found))
        {
            return null;
        }

        return ReadAnswer(connection, found, reference.DriveId);
    }

    /// <summary>Reads an item that must exist.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.NotFound"/> when it does not.</exception>
    internal async Task<StorageItem> RequireItemAsync(GraphConnection connection, GraphRef reference, CancellationToken cancellationToken, string? select = null) =>
        await GetItemAsync(connection, reference, cancellationToken, select).ConfigureAwait(false) ?? throw StorageException.NotFound(reference.ToItemId());

    /// <summary>Reads an item from an answer of the service and places it in the mount's tree.</summary>
    internal StorageItem ReadAnswer(GraphConnection connection, JsonElement answer, string driveId, ItemId? parentOverride = null)
    {
        StorageItem item = GraphJson.ReadItem(answer, driveId, connection.MainDriveId, parentOverride);
        if (item.Kind != ItemKind.Link && GraphJson.TryGetShortcut(answer, driveId) is { } local)
        {
            connection.Shortcuts[item.Id] = new GraphShortcut(local, item.ParentId, item.Name);
        }

        return Normalize(connection, item);
    }

    /// <summary>
    /// Places an item read from the service in the mount's tree: the root has no parent and no name, the root
    /// folders of a site's libraries hang below the virtual root under the library's name, and the top-level
    /// shared items hang below the shared-with-me root.
    /// </summary>
    internal StorageItem Normalize(GraphConnection connection, StorageItem item)
    {
        if (item.Id == connection.RootId)
        {
            return item with { ParentId = null, Name = string.Empty };
        }

        if (connection.Kind == GraphRootKind.SiteLibraries)
        {
            foreach (GraphLibrary library in connection.Libraries)
            {
                if (library.Id == item.Id)
                {
                    return item with { ParentId = GraphIds.SiteRoot, Name = library.Name, ContainerId = library.Drive.Id };
                }
            }
        }

        if (connection.Kind == GraphRootKind.SharedWithMe && connection.SharedTops.ContainsKey(item.Id))
        {
            return item with { ParentId = GraphIds.SharedRoot, Flags = item.Flags | ItemFlags.SharedWithMe | ItemFlags.ShareRoot };
        }

        if (connection.Shortcuts.TryGetValue(item.Id, out GraphShortcut? shortcut) && shortcut.Parent is { } parent && item.ParentId != parent)
        {
            // The item itself, read by its own handle, is placed where its shortcut is.
            return item with { ParentId = parent, Name = shortcut.Name, Flags = item.Flags | ItemFlags.SharedWithMe };
        }

        return item;
    }

    /// <summary>Whether a handle is a folder the mount shows as fixed: the root, or a library of the site.</summary>
    internal static bool IsFixedFolder(GraphConnection connection, ItemId id) =>
        id == connection.RootId || connection.Libraries.Any(library => library.Id == id);

    private static StorageItem VirtualRoot(GraphConnection connection) => new()
    {
        Id = connection.RootId,
        Name = string.Empty,
        Kind = ItemKind.Folder,
        WebUrl = GraphJson.TryUri(connection.Site?.WebUrl),
    };

    private async IAsyncEnumerable<ItemPage> ListVirtualAsync(GraphConnection connection, bool foldersOnly, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (connection.Kind == GraphRootKind.SiteLibraries)
        {
            var libraries = connection.Libraries
                .Select(library => new StorageItem
                {
                    Id = library.Id,
                    ParentId = GraphIds.SiteRoot,
                    Name = library.Name,
                    Kind = ItemKind.Folder,
                    WebUrl = library.Drive.WebUrl,
                    ContainerId = library.Drive.Id,
                    Owner = library.Drive.Owner,
                })
                .ToList();
            yield return new ItemPage(libraries, null);
            yield break;
        }

        // Shared with the account: every entry stands for an item of another drive.
        await foreach ((IReadOnlyList<JsonElement> values, Uri? _) in Client.GetPagesAsync(
            Client.Resolve("me/drive/sharedWithMe?allowexternal=true"),
            "GET sharedWithMe",
            GraphIds.SharedRoot,
            cancellationToken).ConfigureAwait(false))
        {
            var items = new List<StorageItem>(values.Count);
            foreach (JsonElement value in values)
            {
                if (GraphJson.IsDeleted(value) || value.GetObject("remoteItem") is null)
                {
                    continue;
                }

                StorageItem item = GraphJson.ReadItem(value, connection.AccountDrive?.Id ?? string.Empty, connection.MainDriveId, parentOverride: GraphIds.SharedRoot);
                if (item.Kind == ItemKind.Link)
                {
                    continue;
                }

                item = item with { Flags = item.Flags | ItemFlags.SharedWithMe | ItemFlags.ShareRoot };
                connection.SharedTops.TryAdd(item.Id, 0);
                if (!foldersOnly || item.IsFolder)
                {
                    items.Add(item);
                }
            }

            yield return new ItemPage(items, null);
        }
    }
}
