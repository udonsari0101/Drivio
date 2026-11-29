using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;
using Drivio.Providers.Mega.Api;
using Drivio.Providers.Mega.Session;

namespace Drivio.Providers.Mega.Tree;

/// <summary>
/// The provider's copy of the account's node tree. The service hands out the whole tree at once (<c>f</c>)
/// together with the position in its action-packet stream (<c>sn</c>); afterwards the copy is kept current
/// from the answers to the provider's own commands and from the packets of the stream. Thread-safe: one
/// lock guards nodes, child index, keys and position.
/// </summary>
/// <remarks>
/// <para>
/// Nodes whose parent is a file are earlier versions of that file; they are kept but never listed. Nodes
/// whose key cannot be opened are kept (so that their children stay attached) but never listed.
/// </para>
/// <para>
/// The drive shows the cloud drive. The tops of incoming shares (folders other accounts shared with this
/// one) are shown as further children of the cloud drive, flagged as shared with the account and read-only:
/// their content opens with the share keys, and the provider does not change folders of other accounts.
/// </para>
/// </remarks>
internal sealed class MegaTree
{
    private readonly Lock _gate = new();
    private readonly MegaKeyring _keys;
    private readonly ILogger _logger;
    private readonly Dictionary<string, MegaNode> _nodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _children = new(StringComparer.Ordinal);
    private readonly HashSet<string> _incomingTops = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _users = new(StringComparer.Ordinal);
    private string _sequence = string.Empty;
    private string _root = string.Empty;
    private string _rubbish = string.Empty;
    private string _inbox = string.Empty;

    public MegaTree(MegaSession session, ILogger logger)
    {
        _keys = new MegaKeyring(session);
        _logger = logger;
    }

    /// <summary>The account's keys (read under the tree's lock only).</summary>
    public MegaKeyring Keys => _keys;

    /// <summary>The handle of the cloud drive.</summary>
    public string RootHandle
    {
        get
        {
            lock (_gate)
            {
                return _root;
            }
        }
    }

    /// <summary>The handle of the rubbish bin.</summary>
    public string RubbishHandle
    {
        get
        {
            lock (_gate)
            {
                return _rubbish;
            }
        }
    }

    /// <summary>The position in the action-packet stream the copy reflects.</summary>
    public string Sequence
    {
        get
        {
            lock (_gate)
            {
                return _sequence;
            }
        }
    }

    /// <summary>The number of nodes held.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _nodes.Count;
            }
        }
    }

    /// <summary>Replaces the whole copy with the answer of <c>f</c>.</summary>
    /// <exception cref="StorageException">The answer has no cloud drive or no position.</exception>
    public void Load(JsonElement answer)
    {
        string sequence = MegaJson.GetString(answer, "sn") ?? throw MegaApi.InvalidAnswer("f");
        lock (_gate)
        {
            _nodes.Clear();
            _children.Clear();
            _incomingTops.Clear();
            _users.Clear();
            _keys.ClearShareKeys();
            _root = _rubbish = _inbox = string.Empty;

            foreach (JsonElement user in MegaJson.GetArray(answer, "u"))
            {
                if (MegaJson.GetString(user, "u") is { Length: > 0 } handle && MegaJson.GetString(user, "m") is { Length: > 0 } email)
                {
                    _users[handle] = email;
                }
            }

            foreach (JsonElement entry in MegaJson.GetArray(answer, "ok"))
            {
                if (MegaJson.GetString(entry, "h") is { } handle
                    && !_keys.AddOwnShareKey(handle, MegaJson.GetString(entry, "k"), MegaJson.GetString(entry, "ha")))
                {
                    MegaLog.ShareKeyRejected(_logger, handle);
                }
            }

            // Keys of incoming shares sit on their top nodes; they must be known before any node below opens.
            JsonElement[] nodes = [.. MegaJson.GetArray(answer, "f")];
            foreach (JsonElement json in nodes)
            {
                if (MegaJson.GetString(json, "h") is { Length: 8 } handle && MegaJson.GetString(json, "su") is { Length: > 0 }
                    && MegaJson.GetString(json, "sk") is { Length: > 0 } shareKey)
                {
                    _keys.AddIncomingShareKey(handle, shareKey);
                }
            }

            foreach (JsonElement json in nodes)
            {
                UpsertLocked(json);
            }

            foreach (JsonElement share in MegaJson.GetArray(answer, "s"))
            {
                if (MegaJson.GetString(share, "h") is { } handle && _nodes.TryGetValue(handle, out MegaNode? node))
                {
                    _nodes[handle] = node with { IsOutShare = true };
                }
            }

            foreach (JsonElement link in MegaJson.GetArray(answer, "ph"))
            {
                if (MegaJson.GetString(link, "h") is { } handle && MegaJson.GetString(link, "ph") is { } publicHandle
                    && _nodes.TryGetValue(handle, out MegaNode? node))
                {
                    _nodes[handle] = node with { PublicHandle = publicHandle };
                }
            }

            if (_root.Length == 0)
            {
                throw new StorageException(StorageErrorKind.Transient, "MEGA f: the answer has no cloud drive.") { ProviderCode = "invalid.response" };
            }

            _sequence = sequence;
        }
    }

    /// <summary>The node with this handle, or <c>null</c>.</summary>
    public MegaNode? Get(string handle)
    {
        lock (_gate)
        {
            return _nodes.GetValueOrDefault(handle);
        }
    }

    /// <summary>
    /// The node as an item of the drive: <c>null</c> unless it is the cloud drive or a usable node below it
    /// (not in the rubbish bin, not an earlier version).
    /// </summary>
    public MegaNode? GetVisible(string handle)
    {
        lock (_gate)
        {
            return _nodes.TryGetValue(handle, out MegaNode? node) && IsVisibleLocked(node) ? node : null;
        }
    }

    /// <summary>The listable children of a folder: usable, not earlier versions; ordered by handle.</summary>
    public List<MegaNode> GetChildren(string handle)
    {
        lock (_gate)
        {
            var list = new List<MegaNode>();
            if (!_nodes.TryGetValue(handle, out MegaNode? parent) || parent.IsFile)
            {
                return list;
            }

            if (_children.TryGetValue(handle, out HashSet<string>? children))
            {
                foreach (string child in children)
                {
                    if (_nodes.TryGetValue(child, out MegaNode? node) && node.IsUsable && !node.IsAccountRoot)
                    {
                        list.Add(node);
                    }
                }
            }

            if (string.Equals(handle, _root, StringComparison.Ordinal))
            {
                AddIncomingTopsLocked(list);
            }

            list.Sort(static (left, right) => string.CompareOrdinal(left.Handle, right.Handle));
            return list;
        }
    }

    /// <summary>Whether a folder has any listable child.</summary>
    public bool HasChildren(string handle)
    {
        lock (_gate)
        {
            if (string.Equals(handle, _root, StringComparison.Ordinal) && _incomingTops.Count > 0)
            {
                return true;
            }

            if (!_children.TryGetValue(handle, out HashSet<string>? children))
            {
                return false;
            }

            foreach (string child in children)
            {
                if (_nodes.TryGetValue(child, out MegaNode? node) && node.IsUsable)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// The child of a folder with exactly this name; with several, the most recently modified (then the
    /// greatest handle). <c>null</c> when there is none.
    /// </summary>
    public MegaNode? FindChild(string folder, string name)
    {
        MegaNode? best = null;
        foreach (MegaNode node in FindChildren(folder, name))
        {
            if (best is null || node.EffectiveModifiedUnix > best.EffectiveModifiedUnix
                || (node.EffectiveModifiedUnix == best.EffectiveModifiedUnix && string.CompareOrdinal(node.Handle, best.Handle) > 0))
            {
                best = node;
            }
        }

        return best;
    }

    /// <summary>Every listable child of a folder with exactly this name, without listing the whole folder.</summary>
    public List<MegaNode> FindChildren(string folder, string name)
    {
        lock (_gate)
        {
            var found = new List<MegaNode>();
            if (!_nodes.TryGetValue(folder, out MegaNode? parent) || parent.IsFile)
            {
                return found;
            }

            if (_children.TryGetValue(folder, out HashSet<string>? children))
            {
                foreach (string child in children)
                {
                    if (_nodes.TryGetValue(child, out MegaNode? node) && node.IsUsable && !node.IsAccountRoot
                        && string.Equals(node.Name, name, StringComparison.Ordinal))
                    {
                        found.Add(node);
                    }
                }
            }

            if (string.Equals(folder, _root, StringComparison.Ordinal))
            {
                foreach (string top in _incomingTops)
                {
                    if (_nodes.TryGetValue(top, out MegaNode? node) && node.IsUsable && string.Equals(node.Name, name, StringComparison.Ordinal))
                    {
                        found.Add(node);
                    }
                }
            }

            return found;
        }
    }

    /// <summary>Whether <paramref name="handle"/> is <paramref name="ancestor"/> or lies below it.</summary>
    public bool IsAtOrBelow(string handle, string ancestor)
    {
        lock (_gate)
        {
            return IsAtOrBelowLocked(handle, ancestor);
        }
    }

    /// <summary>Whether the node is the top of an incoming share or lies below one.</summary>
    public bool IsIncoming(string handle)
    {
        lock (_gate)
        {
            return _nodes.TryGetValue(handle, out MegaNode? node) && IsInIncomingLocked(node);
        }
    }

    /// <summary>The inherited access level of an incoming share, or null for an owned node.</summary>
    public int? IncomingShareAccess(string handle)
    {
        lock (_gate)
        {
            return _nodes.TryGetValue(handle, out MegaNode? node) ? IncomingShareAccessLocked(node) : null;
        }
    }

    /// <summary>The incoming share and its key for a node below it. An absent key cannot safely receive new nodes.</summary>
    public (string Share, byte[] Key)? GetIncomingShare(string handle)
    {
        lock (_gate)
        {
            string? current = handle;
            for (int depth = 0; current is not null && depth < 10_000; depth++)
            {
                if (!_nodes.TryGetValue(current, out MegaNode? node))
                {
                    break;
                }

                if (node.ShareAccess is not null)
                {
                    return _keys.GetShareKey(current) is { } key ? (current, key) : null;
                }

                current = node.Parent;
            }

            return null;
        }
    }

    /// <summary>Whether the node lies in the rubbish bin (below it, not the bin itself).</summary>
    public bool IsInRubbish(string handle)
    {
        lock (_gate)
        {
            return _rubbish.Length > 0 && !string.Equals(handle, _rubbish, StringComparison.Ordinal) && IsAtOrBelowLocked(handle, _rubbish);
        }
    }

    /// <summary>
    /// The outgoing shares the node lies in (itself or an ancestor), with their keys: new nodes below them
    /// need their keys encrypted with each share key.
    /// </summary>
    public List<(string Share, byte[] Key)> GetOutgoingShares(string handle)
    {
        lock (_gate)
        {
            var shares = new List<(string, byte[])>();
            string? current = handle;
            for (int depth = 0; current is not null && depth < 10_000; depth++)
            {
                if (!_nodes.TryGetValue(current, out MegaNode? node))
                {
                    break;
                }

                if (node.IsOutShare && _keys.GetShareKey(current) is { } key)
                {
                    shares.Add((current, key));
                }

                current = node.Parent;
            }

            return shares;
        }
    }

    /// <summary>The handles of a node and everything below it, top first.</summary>
    public List<MegaNode> GetSubtree(string handle)
    {
        lock (_gate)
        {
            var result = new List<MegaNode>();
            var pending = new Stack<string>();
            pending.Push(handle);
            while (pending.Count > 0)
            {
                string current = pending.Pop();
                if (!_nodes.TryGetValue(current, out MegaNode? node))
                {
                    continue;
                }

                result.Add(node);
                if (_children.TryGetValue(current, out HashSet<string>? children))
                {
                    foreach (string child in children)
                    {
                        pending.Push(child);
                    }
                }
            }

            return result;
        }
    }

    /// <summary>Adds or replaces a node from a node object of the service and returns it as decoded.</summary>
    public MegaNode? Upsert(JsonElement json)
    {
        lock (_gate)
        {
            return UpsertLocked(json);
        }
    }

    /// <summary>Replaces a node with a locally changed copy (same handle).</summary>
    public void Replace(MegaNode node)
    {
        lock (_gate)
        {
            if (_nodes.TryGetValue(node.Handle, out MegaNode? previous))
            {
                Unlink(previous);
            }

            _nodes[node.Handle] = node;
            Link(node);
        }
    }

    /// <summary>Removes a node and everything below it.</summary>
    public void Remove(string handle)
    {
        lock (_gate)
        {
            RemoveLocked(handle);
        }
    }

    /// <summary>Marks a node as the top of an outgoing share with its key, or removes the mark.</summary>
    public void SetOutShare(string handle, byte[]? key)
    {
        lock (_gate)
        {
            if (key is not null)
            {
                _keys.AddOwnShareKey(handle, Crypto.MegaCrypto.WrapKey(key, _keys.MasterKey), null);
            }

            if (_nodes.TryGetValue(handle, out MegaNode? node))
            {
                _nodes[handle] = node with { IsOutShare = key is not null || node.IsOutShare };
            }
        }
    }

    /// <summary>Records or removes the public handle of a node.</summary>
    public void SetPublicHandle(string handle, string? publicHandle)
    {
        lock (_gate)
        {
            if (_nodes.TryGetValue(handle, out MegaNode? node))
            {
                _nodes[handle] = node with { PublicHandle = publicHandle };
            }
        }
    }

    /// <summary>The share key of a share's top node, when known.</summary>
    public byte[]? GetShareKey(string handle)
    {
        lock (_gate)
        {
            return _keys.GetShareKey(handle);
        }
    }

    /// <summary>
    /// Applies a batch of action packets and moves the copy to <paramref name="nextSequence"/>, but only when
    /// the copy is at <paramref name="expectedSequence"/> (otherwise another caller applied them already).
    /// Returns the handles the packets touched, in order, or <c>null</c> when nothing was applied.
    /// </summary>
    public List<string>? Apply(JsonElement packets, string expectedSequence, string nextSequence)
    {
        lock (_gate)
        {
            if (!string.Equals(_sequence, expectedSequence, StringComparison.Ordinal))
            {
                return null;
            }

            List<string> touched = Touched(packets, apply: true);
            _sequence = nextSequence;
            MegaLog.PacketsApplied(_logger, packets.ValueKind == JsonValueKind.Array ? packets.GetArrayLength() : 0);
            return touched;
        }
    }

    /// <summary>The handles a batch of packets touches, without applying it.</summary>
    public List<string> Touched(JsonElement packets)
    {
        lock (_gate)
        {
            return Touched(packets, apply: false);
        }
    }

    /// <summary>Builds the item of a node (under the lock, for consistent flags).</summary>
    public StorageItem ToItem(MegaNode node, bool trashed = false)
    {
        lock (_gate)
        {
            return ToItemLocked(node, trashed);
        }
    }

    /// <summary>The item of a node in the drive, or <c>null</c> when it is not visible there.</summary>
    public StorageItem? TryGetItem(string handle)
    {
        lock (_gate)
        {
            return _nodes.TryGetValue(handle, out MegaNode? node) && IsVisibleLocked(node) ? ToItemLocked(node, trashed: false) : null;
        }
    }

    /// <summary>The direct children of the rubbish bin that are usable.</summary>
    public List<MegaNode> GetTrash()
    {
        string rubbish = RubbishHandle;
        return rubbish.Length == 0 ? [] : GetChildren(rubbish);
    }

    // ------------------------------------------------------------------ inside the lock

    private bool IsVisibleLocked(MegaNode node)
    {
        if (string.Equals(node.Handle, _root, StringComparison.Ordinal))
        {
            return true;
        }

        return node.IsUsable && !node.IsAccountRoot && !IsVersionLocked(node)
            && (IsAtOrBelowLocked(node.Handle, _root) || IsInIncomingLocked(node));
    }

    private bool IsInIncomingLocked(MegaNode node)
    {
        MegaNode? current = node;
        for (int depth = 0; current is not null && depth < 10_000; depth++)
        {
            if (_incomingTops.Contains(current.Handle))
            {
                return true;
            }

            current = current.Parent is { } parent ? _nodes.GetValueOrDefault(parent) : null;
        }

        return false;
    }

    private void AddIncomingTopsLocked(List<MegaNode> list)
    {
        foreach (string top in _incomingTops)
        {
            if (_nodes.TryGetValue(top, out MegaNode? node) && node.IsUsable)
            {
                list.Add(node);
            }
        }
    }

    private bool IsVersionLocked(MegaNode node) =>
        node.Parent is { } parent && _nodes.TryGetValue(parent, out MegaNode? owner) && owner.IsFile;

    private bool IsAtOrBelowLocked(string handle, string ancestor)
    {
        string? current = handle;
        for (int depth = 0; current is not null && depth < 10_000; depth++)
        {
            if (string.Equals(current, ancestor, StringComparison.Ordinal))
            {
                return true;
            }

            current = _nodes.TryGetValue(current, out MegaNode? node) ? node.Parent : null;
        }

        return false;
    }

    private MegaNode? UpsertLocked(JsonElement json)
    {
        MegaNode? node = _keys.Decode(json, handle => _nodes.GetValueOrDefault(handle));
        if (node is null)
        {
            return null;
        }

        if (!node.IsUsable)
        {
            MegaLog.UndecryptableNode(_logger, node.Handle, node.Key is null ? "no key" : "attributes");
        }

        switch (node.Type)
        {
            case MegaNodeType.Root:
                _root = node.Handle;
                break;
            case MegaNodeType.Rubbish:
                _rubbish = node.Handle;
                break;
            case MegaNodeType.Inbox:
                _inbox = node.Handle;
                break;
        }

        if (_nodes.TryGetValue(node.Handle, out MegaNode? previous))
        {
            Unlink(previous);
        }

        _nodes[node.Handle] = node;
        Link(node);
        if (node.ShareAccess is not null && !string.Equals(node.Owner, _keys.UserHandle, StringComparison.Ordinal))
        {
            _incomingTops.Add(node.Handle);
        }

        return node;
    }

    private void Link(MegaNode node)
    {
        if (node.Parent is null)
        {
            return;
        }

        if (!_children.TryGetValue(node.Parent, out HashSet<string>? children))
        {
            children = new HashSet<string>(StringComparer.Ordinal);
            _children[node.Parent] = children;
        }

        children.Add(node.Handle);
    }

    private void Unlink(MegaNode node)
    {
        if (node.Parent is not null && _children.TryGetValue(node.Parent, out HashSet<string>? children))
        {
            children.Remove(node.Handle);
            if (children.Count == 0)
            {
                _children.Remove(node.Parent);
            }
        }
    }

    private void RemoveLocked(string handle)
    {
        if (!_nodes.TryGetValue(handle, out MegaNode? top))
        {
            return;
        }

        Unlink(top);
        var pending = new Stack<string>();
        pending.Push(handle);
        while (pending.Count > 0)
        {
            string current = pending.Pop();
            _nodes.Remove(current);
            _incomingTops.Remove(current);
            if (_children.Remove(current, out HashSet<string>? children))
            {
                foreach (string child in children)
                {
                    pending.Push(child);
                }
            }
        }
    }

    private List<string> Touched(JsonElement packets, bool apply)
    {
        var touched = new List<string>();
        if (packets.ValueKind != JsonValueKind.Array)
        {
            return touched;
        }

        foreach (JsonElement packet in packets.EnumerateArray())
        {
            switch (MegaJson.GetString(packet, "a"))
            {
                case "t":
                    if (MegaJson.Get(packet, "t") is { } tree)
                    {
                        foreach (JsonElement json in MegaJson.GetArray(tree, "f"))
                        {
                            if (MegaJson.GetString(json, "h") is { Length: 8 } handle)
                            {
                                touched.Add(handle);
                                if (apply)
                                {
                                    UpsertLocked(json);
                                }
                            }
                        }
                    }

                    break;

                case "u":
                    if (MegaJson.GetString(packet, "n") is { Length: 8 } updated)
                    {
                        touched.Add(updated);
                        if (apply && _nodes.TryGetValue(updated, out MegaNode? node))
                        {
                            if (MegaJson.GetString(packet, "k") is { Length: > 0 } key && !node.IsAccountRoot)
                            {
                                node = node with { EncryptedKey = key, Key = _keys.OpenNodeKey(key, node.IsFile) ?? node.Key };
                            }

                            if (MegaJson.GetInt64(packet, "ts") is { } timestamp)
                            {
                                node = node with { Timestamp = timestamp };
                            }

                            if (MegaJson.GetString(packet, "at") is { Length: > 0 } attributes)
                            {
                                node = MegaKeyring.WithAttributes(node, attributes);
                            }

                            _nodes[updated] = node;
                        }
                    }

                    break;

                case "d":
                    if (MegaJson.GetString(packet, "n") is { Length: 8 } deleted)
                    {
                        touched.Add(deleted);

                        // A move arrives as the removal ("m": 1) followed by the node in its new place: the node
                        // and everything below it stay, the following "t" packet re-parents it.
                        if (apply && MegaJson.GetInt32(packet, "m") != 1)
                        {
                            RemoveLocked(deleted);
                        }
                    }

                    break;

                case "s" or "s2":
                    if (MegaJson.GetString(packet, "n") is { Length: 8 } shared)
                    {
                        touched.Add(shared);
                        if (apply)
                        {
                            ApplyShareLocked(packet, shared);
                        }
                    }

                    break;

                case "ph":
                    if (MegaJson.GetString(packet, "h") is { Length: 8 } exported)
                    {
                        touched.Add(exported);
                        if (apply && _nodes.TryGetValue(exported, out MegaNode? node))
                        {
                            bool removed = MegaJson.GetInt32(packet, "d") == 1;
                            _nodes[exported] = node with { PublicHandle = removed ? null : MegaJson.GetString(packet, "ph") };
                        }
                    }

                    break;

                default:
                    // Contacts, user attributes, file attributes and the rest do not change the tree.
                    break;
            }
        }

        return touched;
    }

    private void ApplyShareLocked(JsonElement packet, string handle)
    {
        string? owner = MegaJson.GetString(packet, "o");
        bool removed = MegaJson.Get(packet, "r") is null;
        if (string.Equals(owner, _keys.UserHandle, StringComparison.Ordinal))
        {
            // An outgoing share of the account was created, changed or removed.
            if (MegaJson.GetString(packet, "ok") is { } ownKey)
            {
                _keys.AddOwnShareKey(handle, ownKey, MegaJson.GetString(packet, "ha"));
            }

            if (_nodes.TryGetValue(handle, out MegaNode? node))
            {
                _nodes[handle] = node with { IsOutShare = !removed };
            }

            return;
        }

        if (removed)
        {
            // An incoming share was withdrawn: its nodes are no longer reachable.
            RemoveLocked(handle);
            return;
        }

        if (MegaJson.GetString(packet, "k") is { } shareKey)
        {
            _keys.AddIncomingShareKey(handle, shareKey);
        }
    }

    private StorageItem ToItemLocked(MegaNode node, bool trashed)
    {
        bool isRoot = string.Equals(node.Handle, _root, StringComparison.Ordinal);
        ItemFlags flags = ItemFlags.None;
        if (node.IsOutShare || node.PublicHandle is not null)
        {
            flags |= ItemFlags.Shared | ItemFlags.ShareRoot;
        }

        if (trashed)
        {
            flags |= ItemFlags.Trashed;
        }

        ItemPermissions? permissions = null;
        bool incomingTop = _incomingTops.Contains(node.Handle);
        if (IncomingShareAccessLocked(node) is { } access)
        {
            flags |= ItemFlags.SharedWithMe;
            if (node.ShareAccess is not null)
            {
                flags |= ItemFlags.ShareRoot;
            }

            permissions = ItemPermissions.Read | ItemPermissions.ListChildren | ItemPermissions.Copy;
            if (access >= 1 && node.IsContainer)
            {
                permissions |= ItemPermissions.AddChildren;
            }

            if (access >= 2 && node.ShareAccess is null)
            {
                permissions |= ItemPermissions.Write | ItemPermissions.Rename | ItemPermissions.Move | ItemPermissions.Delete;
            }

            if (access == 0 || access == 1 && node.IsFile)
            {
                flags |= ItemFlags.ReadOnly;
            }
        }

        if (node.IsFile && _children.TryGetValue(node.Handle, out HashSet<string>? versions) && versions.Count > 0)
        {
            flags |= ItemFlags.Versioned;
        }

        DateTimeOffset? modified = node.IsAccountRoot && node.Timestamp == 0 ? null : DateTimeOffset.FromUnixTimeSeconds(node.EffectiveModifiedUnix);
        return new StorageItem
        {
            Id = new ItemId(node.Handle),
            ParentId = isRoot ? null : incomingTop && _root.Length > 0 ? new ItemId(_root) : node.Parent is null ? null : new ItemId(node.Parent),
            Name = isRoot || node.IsAccountRoot ? string.Empty : node.Name ?? string.Empty,
            Kind = node.IsFile ? ItemKind.File : ItemKind.Folder,
            Size = node.IsFile ? node.Size : null,
            ModifiedUtc = modified,
            CreatedUtc = node.Timestamp > 0 ? DateTimeOffset.FromUnixTimeSeconds(node.Timestamp) : null,
            Version = Version(node),
            ContentVersion = node.IsFile ? node.Handle : null,
            Flags = flags,
            Permissions = permissions,
            Owner = node.ShareUser is { } sharer ? _users.GetValueOrDefault(sharer, sharer) : null,
        };
    }

    private int? IncomingShareAccessLocked(MegaNode node)
    {
        MegaNode? current = node;
        for (int depth = 0; current is not null && depth < 10_000; depth++)
        {
            if (current.ShareAccess is { } access)
            {
                return access;
            }

            current = current.Parent is { } parent ? _nodes.GetValueOrDefault(parent) : null;
        }

        return null;
    }

    /// <summary>
    /// The change token of a node: content (the handle - a file's content never changes under its handle),
    /// place and attributes.
    /// </summary>
    private static string Version(MegaNode node)
    {
        string material = node.Parent + "|" + node.EncryptedAttributes + "|" + node.Size.ToString(CultureInfo.InvariantCulture);
        ulong hash = 14695981039346656037UL;
        foreach (byte value in Encoding.UTF8.GetBytes(material))
        {
            hash = (hash ^ value) * 1099511628211UL;
        }

        return node.Handle + "." + hash.ToString("x16", CultureInfo.InvariantCulture);
    }
}
