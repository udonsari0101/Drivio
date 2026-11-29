using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Drivio.Core.Storage;
using Drivio.Providers.Mega.Api;
using Drivio.Providers.Mega.Crypto;
using Drivio.Providers.Mega.Tree;

namespace Drivio.Providers.Mega;

internal sealed partial class MegaStorageProvider
{
    /// <inheritdoc />
    public ValueTask<StorageItem> GetRootAsync(CancellationToken cancellationToken)
    {
        MegaConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        string root = connection.Tree.RootHandle;
        StorageItem item = connection.Tree.TryGetItem(root) ?? throw StorageException.NotFound(new ItemId(root));
        return ValueTask.FromResult(item);
    }

    /// <inheritdoc />
    public ValueTask<StorageItem?> TryGetItemAsync(ItemId id, CancellationToken cancellationToken)
    {
        MegaConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(id.IsEmpty ? null : connection.Tree.TryGetItem(id.Value));
    }

    /// <inheritdoc />
    public ValueTask<StorageItem?> TryGetChildAsync(ItemId folder, string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        MegaConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        MegaTree tree = connection.Tree;
        if (folder.IsEmpty || tree.GetVisible(folder.Value) is not { IsContainer: true })
        {
            return ValueTask.FromResult<StorageItem?>(null);
        }

        MegaNode? child = tree.FindChild(folder.Value, name);
        return ValueTask.FromResult(child is null ? null : tree.ToItem(child));
    }

    /// <inheritdoc />
    /// <remarks>
    /// Answered from the copy of the tree, in handle order; a continuation token is the last handle of the
    /// page before. With <see cref="ListOptions.Refresh"/> the copy first catches up with the change stream.
    /// </remarks>
    public async IAsyncEnumerable<ItemPage> ListChildrenAsync(ItemId folder, ListOptions? options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        MegaConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= ListOptions.Default;
        if (options.Refresh)
        {
            await SyncTreeAsync(connection, cancellationToken).ConfigureAwait(false);
        }

        MegaTree tree = connection.Tree;
        MegaNode parent = RequireVisible(tree, folder);
        if (parent.IsFile)
        {
            throw StorageException.WrongItemType(folder, ItemKind.Folder);
        }

        string? after = null;
        if (options.ContinuationToken is { } token)
        {
            string prefix = parent.Handle + ":";
            if (!token.StartsWith(prefix, StringComparison.Ordinal) || token.Length != prefix.Length + 8)
            {
                throw new StorageException(StorageErrorKind.Conflict, "The continuation token does not belong to this listing.") { ItemId = folder };
            }

            after = token[prefix.Length..];
        }

        int pageSize = Math.Clamp(options.PageSize ?? MegaConstants.MaxListPageSize, 1, MegaConstants.MaxListPageSize);
        List<MegaNode> children = tree.GetChildren(parent.Handle);
        var page = new List<StorageItem>(Math.Min(pageSize, children.Count));
        bool yielded = false;
        for (int index = 0; index < children.Count; index++)
        {
            MegaNode child = children[index];
            if ((after is not null && string.CompareOrdinal(child.Handle, after) <= 0) || (options.FoldersOnly && child.IsFile))
            {
                continue;
            }

            page.Add(tree.ToItem(child));
            if (page.Count == pageSize)
            {
                bool more = HasMore(children, index + 1, options.FoldersOnly);
                yielded = true;
                yield return new ItemPage(page, more ? parent.Handle + ":" + child.Handle : null);
                if (!more)
                {
                    yield break;
                }

                cancellationToken.ThrowIfCancellationRequested();
                page = new List<StorageItem>(pageSize);
            }
        }

        if (page.Count > 0 || !yielded)
        {
            yield return new ItemPage(page, null);
        }
    }

    private static bool HasMore(List<MegaNode> children, int from, bool foldersOnly)
    {
        for (int index = from; index < children.Count; index++)
        {
            if (!foldersOnly || !children[index].IsFile)
            {
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc />
    public async Task<StorageItem> CreateFolderAsync(ItemId parent, string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        MegaConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        CheckName(name);
        MegaTree tree = connection.Tree;
        MegaNode folder = RequireVisible(tree, parent);
        if (folder.IsFile)
        {
            throw StorageException.WrongItemType(parent, ItemKind.Folder);
        }

        RequireAdd(tree, folder);
        if (tree.FindChild(folder.Handle, name) is not null)
        {
            throw StorageException.AlreadyExists(parent, name);
        }

        byte[] key = MegaCrypto.NewFolderKey();
        var node = new JsonObject
        {
            ["h"] = "xxxxxxxx",
            ["t"] = MegaNodeType.Folder,
            ["a"] = MegaCrypto.EncryptAttributes(new JsonObject { ["n"] = name }, key),
            ["k"] = MegaCrypto.WrapKey(key, tree.Keys.MasterKey),
        };

        MegaNode created = await PutNodeAsync(connection, folder.Handle, node, key, MegaErrorContext.Item, cancellationToken).ConfigureAwait(false);
        return tree.ToItem(created);
    }

    /// <inheritdoc />
    public async Task<StorageItem> MoveAsync(ItemId item, ItemId newParent, string newName, MoveOptions? options, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(newName);
        MegaConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= MoveOptions.Default;
        MegaTree tree = connection.Tree;
        MegaNode node = RequireVisible(tree, item);
        if (string.Equals(node.Handle, tree.RootHandle, StringComparison.Ordinal))
        {
            throw StorageException.AccessDenied("move the root of the drive", item);
        }

        MegaNode target = RequireVisible(tree, newParent);
        if (target.IsFile)
        {
            throw StorageException.WrongItemType(newParent, ItemKind.Folder);
        }

        RequireModify(tree, node);
        RequireAdd(tree, target);
        if (tree.IsIncoming(node.Handle) != tree.IsIncoming(target.Handle)
            || tree.IsIncoming(node.Handle) && tree.GetIncomingShare(node.Handle)?.Share != tree.GetIncomingShare(target.Handle)?.Share)
        {
            throw StorageException.NotSupported("moving an item across an incoming share boundary");
        }
        if (node.IsContainer && tree.IsAtOrBelow(target.Handle, node.Handle))
        {
            throw StorageException.Conflict(item, "a folder cannot be moved into itself or below itself");
        }

        CheckName(newName);
        bool sameParent = string.Equals(node.Parent, target.Handle, StringComparison.Ordinal);
        bool sameName = string.Equals(node.Name, newName, StringComparison.Ordinal);
        if (sameParent && sameName)
        {
            return tree.ToItem(node);
        }

        string name = await ResolveConflictAsync(connection, target, newName, node, options.Conflict, cancellationToken).ConfigureAwait(false);
        MegaNode current = node;
        if (!string.Equals(node.Name, name, StringComparison.Ordinal))
        {
            current = await SetAttributesAsync(connection, node, attributes => attributes["n"] = name, cancellationToken).ConfigureAwait(false);
        }

        if (!sameParent)
        {
            try
            {
                current = await MoveNodeAsync(connection, current, target.Handle, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is StorageException or OperationCanceledException && !ReferenceEquals(current, node))
            {
                await UndoRenameAsync(connection, current, node).ConfigureAwait(false);
                throw;
            }
        }

        return tree.ToItem(current);
    }

    /// <inheritdoc />
    public async Task DeleteAsync(ItemId item, DeleteOptions? options, CancellationToken cancellationToken)
    {
        MegaConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= DeleteOptions.Default;
        MegaTree tree = connection.Tree;
        if (item.IsEmpty)
        {
            return;
        }

        if (string.Equals(item.Value, tree.RootHandle, StringComparison.Ordinal))
        {
            throw StorageException.AccessDenied("delete the root of the drive", item);
        }

        if (tree.GetVisible(item.Value) is not { } node)
        {
            // Gone already (deleted, in the rubbish bin, or never there).
            return;
        }

        RequireModify(tree, node);
        if (node.IsContainer && !options.Recursive && tree.HasChildren(node.Handle))
        {
            throw StorageException.NotEmpty(item);
        }

        if (tree.IsIncoming(node.Handle) && options.Mode != DeleteMode.Permanent)
        {
            throw StorageException.NotSupported("moving another account's item to this account's rubbish bin");
        }

        if (options.Mode == DeleteMode.Permanent)
        {
            await DeletePermanentlyAsync(connection, node.Handle, cancellationToken).ConfigureAwait(false);
            return;
        }

        await MoveToRubbishAsync(connection, node, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The modification time of a file lives in its fingerprint attribute; the sampled CRC part is kept
    /// (or computed from the content, for a file that has no fingerprint yet) and the time replaced.
    /// Folders have no modification time of their own on the service.
    /// </remarks>
    public async Task<StorageItem> SetTimesAsync(ItemId item, DateTimeOffset? modifiedUtc, DateTimeOffset? createdUtc, CancellationToken cancellationToken)
    {
        MegaConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        MegaTree tree = connection.Tree;
        MegaNode node = RequireVisible(tree, item);
        RequireModify(tree, node);
        if (modifiedUtc is not { } modified || !node.IsFile)
        {
            if (modifiedUtc is null && createdUtc is null)
            {
                return tree.ToItem(node);
            }

            throw StorageException.NotSupported(node.IsFile ? "setting the creation time" : "setting the time of a folder");
        }

        byte[] crc;
        if (!MegaFingerprint.TryDecode(node.Fingerprint, out byte[]? known, out _))
        {
            crc = await ComputeCrcAsync(node, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            crc = known;
        }

        string fingerprint = MegaFingerprint.Encode(crc, modified.ToUnixTimeSeconds());
        MegaNode updated = await SetAttributesAsync(connection, node, attributes => attributes["c"] = fingerprint, cancellationToken).ConfigureAwait(false);
        return tree.ToItem(updated);
    }

    // ------------------------------------------------------------------ shared steps

    /// <summary>
    /// Fails with <see cref="StorageErrorKind.AccessDenied"/> for the folders other accounts shared with this one
    /// (and everything in them): the drive reads them but does not change them.
    /// </summary>
    internal static void RequireOwn(MegaTree tree, MegaNode node)
    {
        if (tree.IsIncoming(node.Handle))
        {
            throw new StorageException(StorageErrorKind.AccessDenied, "The item belongs to a folder another account shared; this drive only reads it.")
            {
                ItemId = new ItemId(node.Handle),
            };
        }
    }

    /// <summary>Checks whether the account may add a child to this folder.</summary>
    internal static void RequireAdd(MegaTree tree, MegaNode folder)
    {
        if (tree.IncomingShareAccess(folder.Handle) is { } access && access < 1)
        {
            throw StorageException.AccessDenied("adding to a read-only incoming share", new ItemId(folder.Handle));
        }
    }

    /// <summary>Checks whether the account may change an existing node in an incoming share.</summary>
    internal static void RequireModify(MegaTree tree, MegaNode node)
    {
        if (tree.IncomingShareAccess(node.Handle) is { } access
            && (access < 2 || node.ShareAccess is not null))
        {
            throw StorageException.AccessDenied("changing an incoming share without full access", new ItemId(node.Handle));
        }
    }

    /// <summary>The visible node of a handle; fails as not found.</summary>
    internal static MegaNode RequireVisible(MegaTree tree, ItemId item) =>
        item.IsEmpty ? throw StorageException.NotFound(item) : tree.GetVisible(item.Value) ?? throw StorageException.NotFound(item);

    /// <summary>
    /// Applies a conflict rule for a name in a folder and returns the name to use. <paramref name="moving"/>
    /// is the item that will carry the name (it never conflicts with itself).
    /// </summary>
    internal async Task<string> ResolveConflictAsync(MegaConnection connection, MegaNode folder, string name, MegaNode? moving, ConflictPolicy policy, CancellationToken cancellationToken)
    {
        MegaTree tree = connection.Tree;
        List<MegaNode> taken = tree.FindChildren(folder.Handle, name);
        taken.RemoveAll(node => moving is not null && string.Equals(node.Handle, moving.Handle, StringComparison.Ordinal));
        if (taken.Count == 0)
        {
            return name;
        }

        switch (policy)
        {
            case ConflictPolicy.Fail:
                throw StorageException.AlreadyExists(new ItemId(folder.Handle), name);

            case ConflictPolicy.Rename:
                return FreeName(tree, folder.Handle, name);

            default:
                if (taken.Exists(node => node.IsContainer) || moving is { IsContainer: true })
                {
                    throw new StorageException(StorageErrorKind.WrongItemType, $"'{name}' cannot replace or be replaced by a folder.") { ItemId = new ItemId(folder.Handle) };
                }

                foreach (MegaNode existing in taken)
                {
                    RequireModify(tree, existing);
                    if (tree.IsIncoming(existing.Handle))
                    {
                        throw StorageException.NotSupported("replacing an incoming share item through the account rubbish bin");
                    }
                    await MoveToRubbishAsync(connection, existing, cancellationToken).ConfigureAwait(false);
                }

                return name;
        }
    }

    /// <summary>A name like <c>name (1).ext</c> that no child of the folder carries.</summary>
    internal static string FreeName(MegaTree tree, string folder, string name)
    {
        var names = new HashSet<string>(tree.GetChildren(folder).Select(node => node.Name ?? string.Empty), StringComparer.Ordinal);
        int dot = name.LastIndexOf('.');
        string stem = dot > 0 ? name[..dot] : name;
        string extension = dot > 0 ? name[dot..] : string.Empty;
        for (int number = 1; ; number++)
        {
            string candidate = string.Create(CultureInfo.InvariantCulture, $"{stem} ({number}){extension}");
            if (!names.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>Creates one node below a folder (<c>p</c>) and returns it as the service reports it.</summary>
    internal async Task<MegaNode> PutNodeAsync(MegaConnection connection, string parent, JsonObject node, byte[] nodeKey, MegaErrorContext context, CancellationToken cancellationToken)
    {
        MegaTree tree = connection.Tree;
        var command = new JsonObject { ["a"] = "p", ["t"] = parent, ["n"] = new JsonArray(node) };
        if (tree.IsIncoming(parent))
        {
            (string share, byte[] key) = tree.GetIncomingShare(parent)
                ?? throw new StorageException(StorageErrorKind.Integrity, "The incoming share key is unavailable.") { ItemId = new ItemId(parent) };
            // The p command uses an empty node-handle array: index zero refers to its first new node.
            command["cr"] = new JsonArray(
                new JsonArray(share),
                new JsonArray(),
                new JsonArray(0, 0, MegaCrypto.WrapKey(nodeKey, key)));
        }
        MegaNode created = await connection.Api.CommandAsync(
            command,
            context,
            result =>
            {
                MegaNode? first = null;
                foreach (JsonElement json in MegaJson.GetArray(result, "f"))
                {
                    MegaNode? added = tree.Upsert(json);
                    first ??= added;
                }

                return first ?? throw MegaApi.InvalidAnswer("p");
            },
            cancellationToken,
            parent).ConfigureAwait(false);

        if (!created.IsUsable)
        {
            throw new StorageException(StorageErrorKind.Integrity, "MEGA p: the new node does not open with the key it was given.") { ItemId = new ItemId(created.Handle) };
        }

        await SendShareKeysAsync(connection, [created], cancellationToken).ConfigureAwait(false);
        return created;
    }

    /// <summary>Changes the attributes of a node (<c>a</c>) and returns the node as now known.</summary>
    internal static async Task<MegaNode> SetAttributesAsync(MegaConnection connection, MegaNode node, Action<JsonObject> change, CancellationToken cancellationToken)
    {
        if (node.Key is null)
        {
            throw new StorageException(StorageErrorKind.AccessDenied, "The node cannot be changed: its key is unknown.") { ItemId = new ItemId(node.Handle) };
        }

        JsonObject attributes = node.Attributes?.DeepClone() as JsonObject ?? new JsonObject();
        if (node.Name is not null && attributes["n"] is null)
        {
            attributes["n"] = node.Name;
        }

        change(attributes);
        string encrypted = MegaCrypto.EncryptAttributes(attributes, node.Key);
        await connection.Api.CommandAsync(new JsonObject { ["a"] = "a", ["n"] = node.Handle, ["at"] = encrypted }, MegaErrorContext.Item, cancellationToken, node.Handle).ConfigureAwait(false);
        MegaNode current = connection.Tree.Get(node.Handle) ?? node;
        MegaNode updated = MegaKeyring.WithAttributes(current, encrypted);
        connection.Tree.Replace(updated);
        return updated;
    }

    /// <summary>Moves a node to another folder (<c>m</c>) and returns it in its new place.</summary>
    internal async Task<MegaNode> MoveNodeAsync(MegaConnection connection, MegaNode node, string target, CancellationToken cancellationToken)
    {
        await connection.Api.CommandAsync(new JsonObject { ["a"] = "m", ["n"] = node.Handle, ["t"] = target }, MegaErrorContext.Item, cancellationToken, node.Handle).ConfigureAwait(false);
        MegaNode current = connection.Tree.Get(node.Handle) ?? node;
        MegaNode moved = current with { Parent = target };
        connection.Tree.Replace(moved);
        await SendShareKeysAsync(connection, connection.Tree.GetSubtree(node.Handle), cancellationToken).ConfigureAwait(false);
        return moved;
    }

    /// <summary>Moves a node into the rubbish bin, recording where it came from (<c>rr</c>) so that it can be restored.</summary>
    internal async Task MoveToRubbishAsync(MegaConnection connection, MegaNode node, CancellationToken cancellationToken)
    {
        MegaTree tree = connection.Tree;
        string rubbish = tree.RubbishHandle;
        if (rubbish.Length == 0)
        {
            throw StorageException.NotSupported("the rubbish bin");
        }

        MegaNode current = node;
        if (node.Parent is { } parent && node.Key is not null)
        {
            current = await SetAttributesAsync(connection, node, attributes => attributes["rr"] = parent, cancellationToken).ConfigureAwait(false);
        }

        await connection.Api.CommandAsync(new JsonObject { ["a"] = "m", ["n"] = node.Handle, ["t"] = rubbish }, MegaErrorContext.Item, cancellationToken, node.Handle).ConfigureAwait(false);
        tree.Replace((tree.Get(node.Handle) ?? current) with { Parent = rubbish });
    }

    /// <summary>Removes a node and everything below it for good (<c>d</c>); a node that is already gone is no failure.</summary>
    internal static async Task DeletePermanentlyAsync(MegaConnection connection, string handle, CancellationToken cancellationToken)
    {
        try
        {
            await connection.Api.CommandAsync(new JsonObject { ["a"] = "d", ["n"] = handle }, MegaErrorContext.Item, cancellationToken, handle).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            // Removed by someone else in the meantime.
        }

        connection.Tree.Remove(handle);
    }

    /// <summary>
    /// Sends the keys of nodes that lie inside outgoing shares, encrypted with each share's key (<c>k</c>
    /// with <c>cr</c>), so that the people the folder is shared with can open them.
    /// </summary>
    internal async Task SendShareKeysAsync(MegaConnection connection, IReadOnlyList<MegaNode> nodes, CancellationToken cancellationToken)
    {
        if (nodes.Count == 0 || nodes[0].Parent is not { } parent)
        {
            return;
        }

        MegaTree tree = connection.Tree;
        List<(string Share, byte[] Key)> shares = tree.GetOutgoingShares(parent);
        if (shares.Count == 0)
        {
            return;
        }

        JsonArray request = BuildShareKeys(shares, nodes.Where(node => node.Key is not null && !node.IsAccountRoot).ToList());
        if (request.Count == 0)
        {
            return;
        }

        await connection.Api.CommandAsync(new JsonObject { ["a"] = "k", ["cr"] = request }, MegaErrorContext.Item, cancellationToken, nodes[0].Handle).ConfigureAwait(false);
        MegaLog.ShareKeysSent(_logger, nodes.Count, shares[0].Share);
    }

    /// <summary>
    /// The <c>cr</c> structure: the share handles, the node handles, then triples of share index, node index
    /// and the node key encrypted with that share's key.
    /// </summary>
    internal static JsonArray BuildShareKeys(IReadOnlyList<(string Share, byte[] Key)> shares, IReadOnlyList<MegaNode> nodes)
    {
        if (nodes.Count == 0)
        {
            return [];
        }

        var shareHandles = new JsonArray();
        foreach ((string share, _) in shares)
        {
            shareHandles.Add(share);
        }

        var nodeHandles = new JsonArray();
        foreach (MegaNode node in nodes)
        {
            nodeHandles.Add(node.Handle);
        }

        var keys = new JsonArray();
        for (int shareIndex = 0; shareIndex < shares.Count; shareIndex++)
        {
            for (int nodeIndex = 0; nodeIndex < nodes.Count; nodeIndex++)
            {
                keys.Add(shareIndex);
                keys.Add(nodeIndex);
                keys.Add(MegaCrypto.WrapKey(nodes[nodeIndex].Key!, shares[shareIndex].Key));
            }
        }

        return [shareHandles, nodeHandles, keys];
    }

    private async Task UndoRenameAsync(MegaConnection connection, MegaNode renamed, MegaNode original)
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30), _clock);
            await SetAttributesAsync(connection, renamed, attributes => attributes["n"] = original.Name, limit.Token).ConfigureAwait(false);
        }
        catch (StorageException exception)
        {
            MegaLog.RollbackFailed(_logger, exception.Kind, exception);
        }
        catch (OperationCanceledException exception)
        {
            MegaLog.RollbackFailed(_logger, StorageErrorKind.Timeout, exception);
        }
    }

    /// <summary>
    /// Brings the copy of the tree up to the end of the change stream: applies every pending batch of
    /// packets, or fetches the whole tree again when the stream asks for that.
    /// </summary>
    internal async Task SyncTreeAsync(MegaConnection connection, CancellationToken cancellationToken)
    {
        await connection.SyncGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await SyncTreeLockedAsync(connection, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            connection.SyncGate.Release();
        }
    }

    /// <summary><see cref="SyncTreeAsync"/> with the gate already held.</summary>
    internal async Task SyncTreeLockedAsync(MegaConnection connection, CancellationToken cancellationToken)
    {
        MegaTree tree = connection.Tree;
        for (int round = 0; round < 1000; round++)
        {
            string sequence = tree.Sequence;
            bool done;
            try
            {
                done = await connection.Api.PollChangesAsync(
                    sequence,
                    answer =>
                    {
                        string next = MegaJson.GetString(answer, "sn") ?? sequence;
                        if (MegaJson.GetString(answer, "w") is { Length: > 0 } wait && MegaJson.Get(answer, "a") is null)
                        {
                            connection.SetWaitAddress(sequence, Uri.TryCreate(wait, UriKind.Absolute, out Uri? address) ? address : null);
                            return true;
                        }

                        tree.Apply(MegaJson.Get(answer, "a") ?? default, sequence, next);
                        return false;
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            catch (StorageException exception) when (exception.Kind == StorageErrorKind.Conflict)
            {
                await ReloadTreeAsync(connection, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (done)
            {
                return;
            }
        }
    }

    /// <summary>Fetches the whole tree again (the change stream lost track).</summary>
    internal async Task ReloadTreeAsync(MegaConnection connection, CancellationToken cancellationToken)
    {
        await FetchTreeAsync(connection.Api, connection.Tree, cancellationToken).ConfigureAwait(false);
        MegaLog.TreeReloaded(_logger, connection.Tree.Count);
    }
}
