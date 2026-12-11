using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;
using Drivio.Core.Storage;
using Drivio.Vfs.Common;
using Drivio.Vfs.Metadata;

namespace Drivio.Vfs.Volume;

/// <summary>Crash-safe, per-drive metadata checkpoints and change-feed catch-up.</summary>
internal sealed partial class VfsVolume
{
    private const NodeFlags TransientMetadataFlags = NodeFlags.LocalOnly | NodeFlags.PendingUpload
        | NodeFlags.ContentCached | NodeFlags.ContentPartiallyCached | NodeFlags.DeletePending
        | NodeFlags.LockedByThisDrive;

    private readonly string? _metadataFingerprint;
    private readonly bool _metadataHasFeed;
    private readonly SemaphoreSlim _metadataWriteGate = new(1, 1);
    private string? _metadataCursor;
    private long _metadataRevision;
    private long _metadataSavedRevision;
    private bool _metadataRestored;

    internal bool MetadataRestored => _metadataRestored;

    internal string? MetadataCursor => Volatile.Read(ref _metadataCursor);

    internal void SetMetadataCursor(string? cursor)
    {
        Volatile.Write(ref _metadataCursor, cursor);
        MarkMetadataDirty();
    }

    private void MarkMetadataDirty()
    {
        if (_metadataFingerprint is not null)
        {
            Interlocked.Increment(ref _metadataRevision);
        }
    }

    /// <summary>Restores only validated, stable nodes; a malformed checkpoint is ignored as a whole.</summary>
    private bool TryRestoreMetadata(MetadataSnapshot snapshot)
    {
        IReadOnlyList<MetadataNodeSnapshot> entries = snapshot.Nodes;
        if (entries.Count == 0 || entries.Count > 1_000_000)
        {
            return false;
        }

        MetadataNodeSnapshot first = entries[0];
        if (first.Index != _root.Index || first.ParentIndex != 0 || !first.IsDirectory
            || first.Kind != NodeKind.Remote || first.Remote?.Id != _root.Id || first.Name != string.Empty)
        {
            return false;
        }

        var checkedEntries = new Dictionary<long, MetadataNodeSnapshot> { [first.Index] = first };
        var checkedIds = new HashSet<ItemId> { _root.Id };
        var checkedNames = new Dictionary<long, HashSet<string>>();
        foreach (MetadataNodeSnapshot entry in entries.Skip(1))
        {
            if (entry is null || entry.Index <= 0 || entry.ParentIndex <= 0
                || !checkedEntries.TryGetValue(entry.ParentIndex, out MetadataNodeSnapshot? parent)
                || !parent.IsDirectory || !checkedEntries.TryAdd(entry.Index, entry)
                || entry.Kind is not (NodeKind.Remote or NodeKind.Synthetic)
                || string.IsNullOrEmpty(entry.Name) || string.IsNullOrEmpty(entry.RemoteName)
                || entry.Remote is null || entry.Remote.Id.IsEmpty || entry.Remote.IsFolder != entry.IsDirectory
                || !checkedIds.Add(entry.Remote.Id)
                || entry.Kind == NodeKind.Synthetic && entry.Remote.WebUrl is null && SelectNativeExport(entry.Remote) is null)
            {
                return false;
            }

            if (!checkedNames.TryGetValue(entry.ParentIndex, out HashSet<string>? names))
            {
                checkedNames[entry.ParentIndex] = names = new HashSet<string>(_names);
            }

            if (!names.Add(entry.Name))
            {
                return false;
            }
        }

        var nodes = new Dictionary<long, VfsNode> { [_root.Index] = _root };
        ApplySnapshotFields(_root, first);
        foreach (MetadataNodeSnapshot entry in entries.Skip(1))
        {
            VfsNode parent = nodes[entry.ParentIndex];
            var node = new VfsNode(entry.Index, entry.IsDirectory, entry.Kind)
            {
                Parent = parent,
                Name = entry.Name,
                RemoteName = entry.RemoteName,
                Id = entry.Remote.Id,
                Remote = entry.Remote,
                SyntheticContent = entry.Kind == NodeKind.Synthetic && entry.Remote.WebUrl is { } webUrl ? BuildLinkFile(webUrl) : null,
            };
            ApplySnapshotFields(node, entry);
            parent.Children ??= new Dictionary<string, VfsNode>(_names);
            parent.Children.Add(node.Name, node);
            nodes.Add(entry.Index, node);
            _byId.Add(node.Id, node);
        }

        _nodeCount = nodes.Count;
        _nextIndex = nodes.Keys.Max();
        _metadataRestored = true;
        return true;
    }

    private void ApplySnapshotFields(VfsNode node, MetadataNodeSnapshot entry)
    {
        node.Attributes = entry.Attributes;
        node.PosixMode = entry.PosixMode is >= 0 and <= 0x1ff ? entry.PosixMode : null;
        node.Size = entry.Size;
        node.CreationTime = entry.CreationTime;
        node.LastAccessTime = entry.LastAccessTime;
        node.LastWriteTime = entry.LastWriteTime;
        node.ChangeTime = entry.ChangeTime;
        node.Flags = entry.Flags & ~TransientMetadataFlags;
        node.Listed = entry.IsDirectory && entry.Listed;
        node.ListedAt = entry.ListedAt;
        node.ListingLifetime = entry.ListingLifetime > TimeSpan.Zero ? entry.ListingLifetime : Options.Metadata.ListingLifetime;
        node.ListingStale = entry.ListingStale || entry.ListedAt > _time.GetUtcNow() + TimeSpan.FromMinutes(5);
        node.RequiresForegroundRefresh = entry.IsDirectory;
        if (node.Listed)
        {
            node.Children = new Dictionary<string, VfsNode>(_names);
        }
    }

    /// <summary>Replays every change since the checkpoint before the volume is exposed to callers.</summary>
    internal async Task CatchUpMetadataAsync(IChangeFeed feed, CancellationToken cancellationToken)
    {
        string cursor = MetadataCursor ?? throw new InvalidOperationException("The metadata checkpoint has no change cursor.");
        for (int page = 0; page < 10_000; page++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ChangeBatch batch = await CallAsync((_, ct) => feed.GetChangesAsync(cursor, ct), StorageContext.Lookup, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrEmpty(batch.NextCursor) || batch.HasMore && batch.NextCursor == cursor)
            {
                throw new InvalidDataException("The change feed did not advance its cursor.");
            }

            if (batch.ResetRequired)
            {
                DiscardRestoredMetadata();
            }
            else
            {
                ApplyChangeBatch(batch);
            }

            cursor = batch.NextCursor;
            SetMetadataCursor(cursor);
            if (!batch.HasMore)
            {
                RefreshRestoredFreshness();
                return;
            }
        }

        throw new InvalidDataException("The metadata change feed did not finish its catch-up within 10000 pages.");
    }

    private void RefreshRestoredFreshness()
    {
        // A successful catch-up establishes freshness at this connection. Changed folders stay stale.
        lock (_tree)
        {
            DateTimeOffset now = _time.GetUtcNow();
            var stack = new Stack<VfsNode>();
            stack.Push(_root);
            while (stack.TryPop(out VfsNode? node))
            {
                if (node.Listed && !node.ListingStale)
                {
                    node.ListedAt = now;
                }

                if (node.Children is { } children)
                {
                    foreach (VfsNode child in children.Values)
                    {
                        stack.Push(child);
                    }
                }
            }
        }

        MarkMetadataDirty();
    }

    /// <summary>Discards restored remote nodes when a cursor is invalid or a full feed reset is required.</summary>
    internal void DiscardRestoredMetadata()
    {
        lock (_tree)
        {
            _root.Children = null;
            _root.Listed = false;
            _root.ListingStale = false;
            _root.RequiresForegroundRefresh = false;
            _byId.Clear();
            _byId[_root.Id] = _root;
            _nodeCount = 1;
        }

        lock (_refreshGate)
        {
            foreach ((VfsNode folder, _) in _refreshQueue)
            {
                folder.RefreshQueued = false;
            }

            _refreshQueue.Clear();
            _refreshPerProcess.Clear();
        }

        _metadataRestored = false;
        MetadataSnapshotStore.Drop(_locations.IndexDirectory);
        MarkMetadataDirty();
    }

    /// <summary>Writes a self-contained checkpoint without holding the metadata lock during disk I/O.</summary>
    internal async Task FlushMetadataAsync(bool force = false)
    {
        if (_metadataFingerprint is null || _metadataHasFeed && MetadataCursor is null)
        {
            return;
        }

        if (!force && Volatile.Read(ref _metadataRevision) == Volatile.Read(ref _metadataSavedRevision))
        {
            return;
        }

        await _metadataWriteGate.WaitAsync().ConfigureAwait(false);
        try
        {
            long revision = Volatile.Read(ref _metadataRevision);
            if (!force && revision == Volatile.Read(ref _metadataSavedRevision))
            {
                return;
            }

            MetadataSnapshot snapshot = CaptureMetadataSnapshot();
            await Task.Run(() => MetadataSnapshotStore.Save(_locations.IndexDirectory, snapshot)).ConfigureAwait(false);
            Volatile.Write(ref _metadataSavedRevision, revision);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _logger.LogWarning(exception, "The metadata checkpoint of drive {DriveId} could not be written.", _driveId);
        }
        finally
        {
            _metadataWriteGate.Release();
        }
    }

    private MetadataSnapshot CaptureMetadataSnapshot()
    {
        lock (_tree)
        {
            var incomplete = new HashSet<long>();
            var stable = new HashSet<VfsNode>();
            var pending = new Stack<VfsNode>();
            pending.Push(_root);
            while (pending.TryPop(out VfsNode? node))
            {
                if (node != _root && (node.Kind is not (NodeKind.Remote or NodeKind.Synthetic)
                    || node.Remote is null || node.Id.IsEmpty || node.IsPinned || node.RemoteIdentityTransferred))
                {
                    if (node.Parent is { } parent)
                    {
                        incomplete.Add(parent.Index);
                    }

                    continue;
                }

                stable.Add(node);
                if (node.Children is { } children)
                {
                    foreach (VfsNode child in children.Values)
                    {
                        pending.Push(child);
                    }
                }
            }

            var entries = new List<MetadataNodeSnapshot>(stable.Count);
            pending.Push(_root);
            while (pending.TryPop(out VfsNode? node))
            {
                if (!stable.Contains(node))
                {
                    continue;
                }

                entries.Add(new MetadataNodeSnapshot
                {
                    Index = node.Index,
                    ParentIndex = node.Parent?.Index ?? 0,
                    IsDirectory = node.IsDirectory,
                    Kind = node.Kind,
                    Name = node.Name,
                    RemoteName = node.RemoteName,
                    Remote = node.Remote!,
                    Attributes = node.Attributes,
                    PosixMode = node.PosixMode,
                    Size = node.Size,
                    CreationTime = node.CreationTime,
                    LastAccessTime = node.LastAccessTime,
                    LastWriteTime = node.LastWriteTime,
                    ChangeTime = node.ChangeTime,
                    Flags = node.Flags & ~TransientMetadataFlags,
                    Listed = node.Listed && !incomplete.Contains(node.Index),
                    ListedAt = node.ListedAt,
                    ListingLifetime = node.ListingLifetime,
                    ListingStale = node.ListingStale,
                });

                if (node.Children is { } children)
                {
                    foreach (VfsNode child in children.Values)
                    {
                        pending.Push(child);
                    }
                }
            }

            return new MetadataSnapshot
            {
                DefinitionFingerprint = _metadataFingerprint!,
                RootId = _root.Id,
                ChangeCursor = MetadataCursor,
                SavedUtc = _time.GetUtcNow(),
                Nodes = entries,
            };
        }
    }
}
