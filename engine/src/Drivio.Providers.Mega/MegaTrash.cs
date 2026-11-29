using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Drivio.Core.Storage;
using Drivio.Providers.Mega.Api;
using Drivio.Providers.Mega.Tree;

namespace Drivio.Providers.Mega;

/// <summary>
/// The account's rubbish bin. An ordinary delete moves the item there and records the folder it came from
/// in the item's <c>rr</c> attribute (as the service's own clients do); the trash lists the bin's direct
/// children, restores an item to that folder (or another one) and removes the <c>rr</c> record, removes one
/// item for good (<c>d</c>) and empties the whole bin (<c>dr</c>, which covers the whole account).
/// </summary>
internal sealed class MegaTrash : ITrashOperations
{
    private readonly MegaStorageProvider _provider;

    public MegaTrash(MegaStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public TrashActions SupportedActions =>
        TrashActions.List | TrashActions.Restore | TrashActions.RestoreElsewhere | TrashActions.DeleteItem | TrashActions.Empty;

    /// <inheritdoc />
    public async IAsyncEnumerable<TrashPage> ListTrashAsync(TrashListOptions? options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        MegaConnection connection = _provider.RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        await Task.CompletedTask.ConfigureAwait(false);
        options ??= new TrashListOptions();
        MegaTree tree = connection.Tree;
        string? after = options.ContinuationToken;
        if (after is not null && after.Length != 8)
        {
            throw new StorageException(StorageErrorKind.Conflict, "The continuation token does not belong to the trash listing.");
        }

        int pageSize = Math.Clamp(options.PageSize ?? MegaConstants.MaxListPageSize, 1, MegaConstants.MaxListPageSize);
        var entries = new List<TrashEntry>();
        foreach (MegaNode node in tree.GetTrash())
        {
            if (after is not null && string.CompareOrdinal(node.Handle, after) <= 0)
            {
                continue;
            }

            if (options.OriginalFolder is { } folder && (node.RestoreParent is null || !tree.IsAtOrBelow(node.RestoreParent, folder.Value)))
            {
                continue;
            }

            entries.Add(ToEntry(tree, node));
        }

        if (entries.Count == 0)
        {
            yield return new TrashPage([], null);
            yield break;
        }

        for (int start = 0; start < entries.Count; start += pageSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            List<TrashEntry> page = entries.GetRange(start, Math.Min(pageSize, entries.Count - start));
            bool more = start + pageSize < entries.Count;
            yield return new TrashPage(page, more ? page[^1].Item.Id.Value : null);
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> RestoreAsync(ItemId trashedItem, RestoreOptions? options, CancellationToken cancellationToken)
    {
        MegaConnection connection = _provider.RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new RestoreOptions();
        MegaTree tree = connection.Tree;
        if (trashedItem.IsEmpty || tree.Get(trashedItem.Value) is not { IsUsable: true } node || !tree.IsInRubbish(node.Handle))
        {
            throw StorageException.NotFound(trashedItem);
        }

        if (options.Conflict == ConflictPolicy.Replace)
        {
            throw StorageException.NotSupported("restoring over an existing item");
        }

        string? destination = options.Parent?.Value ?? node.RestoreParent;
        if (destination is null || tree.GetVisible(destination) is not { IsContainer: true } folder)
        {
            throw new StorageException(StorageErrorKind.NotFound, "The folder the item was deleted from no longer exists; choose another one.") { ItemId = trashedItem };
        }

        MegaStorageProvider.RequireOwn(tree, folder);
        string name = options.Name ?? node.Name!;
        MegaStorageProvider.CheckName(name);
        name = await _provider.ResolveConflictAsync(connection, folder, name, null, options.Conflict, cancellationToken).ConfigureAwait(false);
        MegaNode current = await MegaStorageProvider.SetAttributesAsync(
            connection,
            node,
            attributes =>
            {
                attributes.Remove("rr");
                attributes["n"] = name;
            },
            cancellationToken).ConfigureAwait(false);
        MegaNode restored = await _provider.MoveNodeAsync(connection, current, folder.Handle, cancellationToken).ConfigureAwait(false);
        return tree.ToItem(restored);
    }

    /// <inheritdoc />
    public async Task DeleteFromTrashAsync(ItemId trashedItem, CancellationToken cancellationToken)
    {
        MegaConnection connection = _provider.RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        if (trashedItem.IsEmpty || !connection.Tree.IsInRubbish(trashedItem.Value))
        {
            return;
        }

        await MegaStorageProvider.DeletePermanentlyAsync(connection, trashedItem.Value, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task EmptyTrashAsync(CancellationToken cancellationToken)
    {
        MegaConnection connection = _provider.RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        await connection.Api.CommandAsync(new JsonObject { ["a"] = "dr" }, MegaErrorContext.Item, cancellationToken).ConfigureAwait(false);
        foreach (MegaNode node in connection.Tree.GetTrash())
        {
            connection.Tree.Remove(node.Handle);
        }
    }

    private static TrashEntry ToEntry(MegaTree tree, MegaNode node) => new()
    {
        Item = tree.ToItem(node, trashed: true) with { ParentId = null },
        OriginalParentId = node.RestoreParent is { } parent ? new ItemId(parent) : null,
        OriginalPath = node.RestoreParent is { } folder ? PathOf(tree, folder) : null,
    };

    /// <summary>The display path of a folder of the drive ('/'-separated, relative to the cloud drive), or <c>null</c> when it is not in the drive.</summary>
    private static string? PathOf(MegaTree tree, string handle)
    {
        var names = new Stack<string>();
        string? current = handle;
        string root = tree.RootHandle;
        for (int depth = 0; current is not null && depth < 10_000; depth++)
        {
            if (string.Equals(current, root, StringComparison.Ordinal))
            {
                return string.Join('/', names);
            }

            if (tree.Get(current) is not { Name: { } name } node)
            {
                return null;
            }

            names.Push(name);
            current = node.Parent;
        }

        return null;
    }
}
