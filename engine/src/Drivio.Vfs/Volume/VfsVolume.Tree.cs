using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;
using Drivio.Core.Storage;
using Drivio.Vfs.Common;
using Drivio.Vfs.Metadata;
using Drivio.Vfs.Policy;

namespace Drivio.Vfs.Volume;

/// <summary>The metadata tree: path resolution, folder listings, name presentation, node information.</summary>
internal sealed partial class VfsVolume
{
    private const string LinkFileExtension = ".url";

    /// <summary>Chooses the provider's preferred usable export without asking the provider to download it.</summary>
    private static ExportFormat? SelectNativeExport(StorageItem item) => item.ExportFormats.FirstOrDefault(format =>
        !string.IsNullOrWhiteSpace(format.MimeType)
        && format.Extension is { Length: > 1 and <= 16 }
        && format.Extension[0] == '.'
        && format.Extension.AsSpan(1).ToArray().All(c => char.IsAsciiLetterOrDigit(c) || c == '.'));

    private readonly Dictionary<VfsNode, Task> _listings = [];

    // A remote delete detaches the child locally before the provider removes it. A listing
    // overlapping either end of that window may still contain the detached child.
    private readonly Dictionary<VfsNode, int> _pendingDeletes = [];
    private readonly HashSet<VfsNode> _invalidListings = [];

    private sealed class PendingDelete(VfsVolume volume, VfsNode parent) : IDisposable
    {
        public void Dispose()
        {
            lock (volume._tree)
            {
                if (--volume._pendingDeletes[parent] == 0)
                    volume._pendingDeletes.Remove(parent);
            }
        }
    }

    private PendingDelete BeginDeleteLocked(VfsNode parent)
    {
        _pendingDeletes[parent] = _pendingDeletes.GetValueOrDefault(parent) + 1;
        if (_listings.ContainsKey(parent))
            _invalidListings.Add(parent);
        return new PendingDelete(this, parent);
    }

    /// <summary>Nodes taken out of the tree while handles were still open on them (guarded by <c>_tree</c>).</summary>
    private readonly HashSet<VfsNode> _detachedOpen = [];

    /// <summary>Nodes renamed only locally whose remote item stayed where it was (guarded by <c>_tree</c>).</summary>
    private readonly List<VfsNode> _deferredNodes = [];

    // ------------------------------------------------------------------ paths

    /// <summary>Checks a seam path and splits it into components.</summary>
    internal static VfsStatus ParsePath(string path, out string[] components)
    {
        ArgumentNullException.ThrowIfNull(path);
        components = [];
        if (!VfsPath.IsWellFormed(path))
            return VfsStatus.ObjectPathInvalid;
        if (path.Length > EngineLimits.MaxVolumePathLength)
            return VfsStatus.NameTooLong;

        components = VfsPath.Split(path);
        foreach (string component in components)
        {
            if (component.Length > EngineLimits.MaxComponentLength)
                return VfsStatus.NameTooLong;
            foreach (char c in component)
            {
                if (WindowsNames.IsIllegalCharacter(c))
                    return VfsStatus.ObjectNameInvalid;
            }
        }

        return VfsStatus.Success;
    }

    /// <summary>The current seam path of a node (stored spelling).</summary>
    internal string GetPath(VfsNode node)
    {
        lock (_tree)
            return GetPathLocked(node);
    }

    private static string GetPathLocked(VfsNode node)
    {
        if (node.Parent is null)
            return VfsPath.Root;
        var parts = new Stack<string>();
        for (VfsNode? current = node; current?.Parent is not null; current = current.Parent)
            parts.Push(current.Name);
        return VfsPath.Root + string.Join(VfsPath.Separator, parts);
    }

    /// <summary>
    /// Resolves the components of a path to a node. Folders on the way are listed as needed. The last
    /// component is resolved with the behaviour-rule decision given (cached metadata only, report not found).
    /// </summary>
    internal async ValueTask<(VfsStatus Status, VfsNode? Node)> ResolveAsync(
        string[] components,
        int count,
        FilePolicyDecision lastDecision,
        CancellationToken cancellationToken)
    {
        VfsNode node = _root;
        for (int i = 0; i < count; i++)
        {
            bool last = i == count - 1;
            if (!node.IsDirectory)
                return (VfsStatus.ObjectPathNotFound, null);

            if (last && lastDecision.Has(FilePolicyEffects.ReportNotFound))
                return (VfsStatus.ObjectNameNotFound, null);

            bool cachedOnly = last && lastDecision.Has(FilePolicyEffects.CachedMetadataOnly);
            VfsNode? child = await FindChildAsync(node, components[i], cachedOnly, cancellationToken).ConfigureAwait(false);
            if (child is null)
                return (last ? VfsStatus.ObjectNameNotFound : VfsStatus.ObjectPathNotFound, null);
            node = child;
        }

        return (VfsStatus.Success, node);
    }

    /// <summary>Finds a child by Windows name, listing the folder when its content is not known.</summary>
    internal async ValueTask<VfsNode?> FindChildAsync(VfsNode folder, string name, bool cachedOnly, CancellationToken cancellationToken)
    {
        DateTimeOffset now = _time.GetUtcNow();
        bool needsListing;
        lock (_tree)
        {
            folder.LastUsed = now;
            bool expired = folder.Listed && IsListingExpired(folder, now);
            if ((!expired || cachedOnly) && folder.Children is not null && folder.Children.TryGetValue(name, out VfsNode? known) && !known.Removed)
                return known;
            if (folder.Negative is not null && folder.Negative.TryGetValue(name, out DateTimeOffset until))
            {
                if (until > now)
                    return null;
                folder.Negative.Remove(name);
            }

            needsListing = !folder.Listed || expired;
            if (cachedOnly)
                return null;
        }

        if (needsListing)
        {
            bool hadListing;
            lock (_tree)
                hadListing = folder.Listed;
            try
            {
                await EnsureListingAsync(folder, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (hadListing && ex is StorageException or VfsException && !cancellationToken.IsCancellationRequested)
            {
                // The refresh failed: the last known listing answers (and the folder is refreshed again later).
                _logger.LogDebug("A folder refresh failed ({Type}); the cached listing answers.", ex.GetType().Name);
                lock (_tree)
                {
                    folder.ListingStale = true;
                    return folder.Children is not null && folder.Children.TryGetValue(name, out VfsNode? cached) && !cached.Removed ? cached : null;
                }
            }
        }

        lock (_tree)
        {
            if (folder.Children is not null && folder.Children.TryGetValue(name, out VfsNode? child) && !child.Removed)
                return child;

            TimeSpan negative = Options.Metadata.NegativeLookupLifetime;
            if (negative > TimeSpan.Zero)
            {
                folder.Negative ??= new Dictionary<string, DateTimeOffset>(_names);
                folder.Negative[name] = _time.GetUtcNow() + negative;
            }

            return null;
        }
    }

    private bool IsListingExpired(VfsNode folder, DateTimeOffset now) =>
        folder.ListingStale || now - folder.ListedAt >= folder.ListingLifetime;

    /// <summary>
    /// Makes sure a folder's listing may be served: lists in the foreground when it was never listed (or the
    /// refresh mode is foreground), otherwise queues a background refresh of an expired listing.
    /// </summary>
    internal async ValueTask EnsureListingAsync(VfsNode folder, CancellationToken cancellationToken, bool forceForeground = false, CallerInfo? caller = null, bool skipFresh = false)
    {
        Task listing;
        lock (_tree)
        {
            DateTimeOffset now = _time.GetUtcNow();
            if (folder.Listed && !IsListingExpired(folder, now) && (!forceForeground || skipFresh))
                return;

            bool background = folder.Listed && !forceForeground
                && !folder.RequiresForegroundRefresh
                && Options.Metadata.ListingRefresh == ListingRefreshMode.Background
                && ProviderInfo.ChangeDetection.BackgroundRefresh;
            if (background)
            {
                QueueRefreshLocked(folder, caller);
                return;
            }

            if (!_listings.TryGetValue(folder, out Task? running))
            {
                if (_pendingDeletes.ContainsKey(folder))
                    _invalidListings.Add(folder);
                running = ListFolderAsync(folder);
                _listings[folder] = running;
                // The listing belongs to the volume and can finish after every caller has cancelled.
                _ = running.ContinueWith(static failed => _ = failed.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }

            listing = running;
        }

        await listing.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task ListFolderAsync(VfsNode folder)
    {
        await Task.Yield();
        try
        {
            ItemId id = await EnsureIdAsync(folder, Lifetime).ConfigureAwait(false);
            List<StorageItem> items = await ListAllAsync(id, Lifetime).ConfigureAwait(false);
            List<VolumeChange> changes;
            lock (_tree)
            {
                if (_invalidListings.Contains(folder))
                {
                    folder.ListingStale = true;
                    return;
                }
                changes = MergeListingLocked(folder, items);
            }
            MarkMetadataDirty();
            if (changes.Count > 0)
            {
                Interlocked.Increment(ref _changesFound);
                _hub.Changes(changes);
            }
            EnforceMetadataBudget();
        }
        finally
        {
            lock (_tree)
            {
                _listings.Remove(folder);
                _invalidListings.Remove(folder);
            }
        }
    }

    /// <summary>Reads every page of a folder, restarting once when a continuation token expired.</summary>
    private async Task<List<StorageItem>> ListAllAsync(ItemId folder, CancellationToken cancellationToken)
    {
        int restarts = 0;
        while (true)
        {
            try
            {
                return await CallAsync(async (provider, ct) =>
                {
                    var items = new List<StorageItem>();
                    var options = new ListOptions { PageSize = provider.Info.Limits.MaxListPageSize };
                    await foreach (ItemPage page in provider.ListChildrenAsync(folder, options, ct).ConfigureAwait(false))
                        items.AddRange(page.Items);
                    return items;
                }, StorageContext.Lookup, cancellationToken).ConfigureAwait(false);
            }
            catch (StorageException ex) when (ex.Kind == StorageErrorKind.Conflict && restarts++ < 1)
            {
                _logger.LogDebug("A folder listing was restarted because its continuation expired.");
            }
        }
    }

    /// <summary>Returns the storage handle of a node, re-resolving it by name when it may be dead.</summary>
    internal async ValueTask<ItemId> EnsureIdAsync(VfsNode node, CancellationToken cancellationToken)
    {
        VfsNode? parent = null;
        ItemId parentId = default;
        string remoteName;
        lock (_tree)
        {
            if (!node.Id.IsEmpty && !node.IdStale)
                return node.Id;
            if (node.Parent is null)
                return node.Id;
            if (node.Kind is NodeKind.New or NodeKind.LocalOnly or NodeKind.Synthetic)
                throw new VfsException(VfsStatus.ObjectNameNotFound, "The item does not exist in the storage.");
            if (node.DeferredRemote is { } deferred)
            {
                parentId = deferred.ParentId;
                remoteName = deferred.Name;
            }
            else
            {
                parent = node.Parent;
                remoteName = node.RemoteName;
            }
        }

        if (parent is not null)
            parentId = await EnsureIdAsync(parent, cancellationToken).ConfigureAwait(false);
        StorageItem? item = await CallAsync((p, ct) => p.TryGetChildAsync(parentId, remoteName, ct).AsTask(), StorageContext.Lookup, cancellationToken).ConfigureAwait(false)
            ?? throw new StorageException(StorageErrorKind.NotFound, "The item no longer exists in the storage.");
        lock (_tree)
        {
            SetIdLocked(node, item.Id);
            node.IdStale = false;
            node.Remote = item;
        }

        return item.Id;
    }

    private void SetIdLocked(VfsNode node, ItemId id)
    {
        if (!node.Id.IsEmpty && _byId.TryGetValue(node.Id, out VfsNode? current) && ReferenceEquals(current, node))
            _byId.Remove(node.Id);
        node.Id = id;
        if (!id.IsEmpty)
            _byId[id] = node;
    }

    // ------------------------------------------------------------------ listing merge

    /// <summary>
    /// Merges a fresh listing into a folder: matches items to existing nodes (by handle, then by remote name),
    /// keeps local items, presents names, drops vanished items and returns the differences as changes.
    /// </summary>
    private List<VolumeChange> MergeListingLocked(VfsNode folder, List<StorageItem> items)
    {
        DateTimeOffset now = _time.GetUtcNow();
        bool firstListing = !folder.Listed;
        string folderPath = GetPathLocked(folder);
        var changes = new List<VolumeChange>();
        Dictionary<string, VfsNode> previous = folder.Children ?? new Dictionary<string, VfsNode>(_names);

        var unmatchedByRemoteName = new Dictionary<string, List<VfsNode>>(StringComparer.Ordinal);
        foreach (VfsNode child in previous.Values)
        {
            if (child.Kind == NodeKind.Remote && child.DeferredRemote is null)
            {
                if (!unmatchedByRemoteName.TryGetValue(child.RemoteName, out List<VfsNode>? list))
                    unmatchedByRemoteName[child.RemoteName] = list = [];
                list.Add(child);
            }
        }

        // Files this volume is creating right now. A listing taken while such a file's upload runs already holds
        // the uploaded item; the local node stands for it (in a storage where a name exists once per folder, an
        // item of that name is this upload, or the conflict the upload is about to resolve). A second node would
        // show the file twice, the second time under a substituted name ("name (2)").
        Dictionary<string, VfsNode>? creating = null;
        if (!ProviderInfo.Can(ProviderCapabilities.DuplicateNames))
        {
            foreach (VfsNode child in previous.Values)
            {
                if (child.Kind == NodeKind.New && !child.Removed && child.DeferredRemote is null && !child.IsDirectory)
                {
                    creating ??= new Dictionary<string, VfsNode>(ProviderInfo.Can(ProviderCapabilities.CaseSensitiveNames) ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
                    creating.TryAdd(child.RemoteName, child);
                }
            }
        }

        var candidates = new List<NameCandidate>();
        var candidateNodes = new List<VfsNode?>();
        var matched = new HashSet<VfsNode>();
        foreach (StorageItem item in items)
        {
            if (item.Has(ItemFlags.Trashed) || string.IsNullOrEmpty(item.Name))
                continue;
            if (creating is not null && creating.ContainsKey(item.Name) && !(_byId.TryGetValue(item.Id, out VfsNode? known) && ReferenceEquals(known.Parent, folder) && !known.Removed))
                continue;

            string presented = item.Name;
            if (item.Kind == ItemKind.Link)
                continue;
            if (item.Kind == ItemKind.NativeDocument)
            {
                if (item.WebUrl is not null)
                    presented = item.Name + LinkFileExtension;
                else if (SelectNativeExport(item) is { } export)
                    presented = item.Name + export.Extension;
                else
                    continue;
            }

            // An item whose remote location is held by a node renamed only locally stays with that node.
            if (_byId.TryGetValue(item.Id, out VfsNode? byId) && byId.DeferredRemote is not null)
            {
                byId.Remote = item;
                continue;
            }

            VfsNode? node = null;
            if (byId is not null && !byId.Removed && ReferenceEquals(byId.Parent, folder) && byId.DeferredRemote is null)
                node = byId;
            else if (unmatchedByRemoteName.TryGetValue(item.Name, out List<VfsNode>? sameName))
                node = sameName.FirstOrDefault(n => !matched.Contains(n) && (n.Id.IsEmpty || n.Id == item.Id || !ProviderInfo.Can(ProviderCapabilities.StableIds)));

            if (node is not null)
                matched.Add(node);
            candidates.Add(new NameCandidate(item, presented));
            candidateNodes.Add(node);
        }

        // Local items keep their names and win every collision.
        var reserved = new List<string>();
        var survivors = new Dictionary<string, VfsNode>(_names);
        foreach (VfsNode child in previous.Values)
        {
            if (matched.Contains(child) || child.Removed)
                continue;
            if (child.Kind is NodeKind.New or NodeKind.LocalOnly || child.Kind == NodeKind.Synthetic && child.Remote is null
                || child.DeferredRemote is not null || HasPendingUpload(child))
            {
                survivors[child.Name] = child;
                reserved.Add(child.Name);
            }
        }

        string?[] names = NameMapper.Assign(candidates, reserved, Options.Names, _names);
        var next = new Dictionary<string, VfsNode>(survivors, _names);
        for (int i = 0; i < candidates.Count; i++)
        {
            StorageItem item = candidates[i].Item;
            string? name = names[i];
            VfsNode? node = candidateNodes[i];
            if (name is null)
            {
                // Left out of the volume (illegal name with "hide", or a collision with "show first only").
                if (node is not null)
                    matched.Remove(node);
                continue;
            }

            bool isNew = node is null;
            if (node is null)
            {
                node = new VfsNode(NextIndex(), item.IsFolder, item.Kind == ItemKind.NativeDocument ? NodeKind.Synthetic : NodeKind.Remote)
                {
                    Parent = folder,
                    ListingLifetime = Options.Metadata.ListingLifetime,
                    LastUsed = now,
                };
                _nodeCount++;
            }

            string oldName = node.Name;

            node.Name = name;
            node.RemoteName = item.Name;
            SetIdLocked(node, item.Id);
            node.IdStale = false;
            if (item.Kind == ItemKind.NativeDocument)
            {
                node.SyntheticContent = item.WebUrl is { } webUrl ? BuildLinkFile(webUrl) : null;
                node.Flags |= NodeFlags.Synthetic;
            }

            (bool contentChanged, bool visibleChanged) = ApplyReportedItemLocked(node, item, keepLocalTimes: HasPendingUpload(node), fromListing: true);
            if (!string.Equals(name, candidates[i].RemoteName, StringComparison.Ordinal))
                node.Flags |= NodeFlags.NameSubstituted;
            else
                node.Flags &= ~NodeFlags.NameSubstituted;
            next[name] = node;

            if (firstListing)
                continue;

            string path = VfsPath.Combine(folderPath, name);
            if (isNew)
            {
                changes.Add(VolumeChange.Added(path, node.IsDirectory));
            }
            else if (!_names.Equals(oldName, name) || !string.Equals(oldName, name, StringComparison.Ordinal))
            {
                changes.AddRange(VolumeChange.Renamed(VfsPath.Combine(folderPath, oldName), path, node.IsDirectory));
            }
            else if (!node.IsDirectory && (contentChanged || visibleChanged))
            {
                changes.Add(VolumeChange.Modified(path));
                if (contentChanged)
                    InvalidateContentLocked(node);
            }
        }

        foreach (VfsNode child in previous.Values.ToArray())
        {
            if (child.Removed || (next.TryGetValue(child.Name, out VfsNode? kept) && ReferenceEquals(kept, child)))
                continue;
            if (matched.Contains(child) && next.Values.Contains(child))
                continue;
            RemoveSubtreeLocked(child);
            if (!firstListing)
                changes.Add(VolumeChange.Removed(VfsPath.Combine(folderPath, child.Name), child.IsDirectory));
        }

        folder.Children = next;
        folder.Negative = null;
        TimeSpan baseLifetime = Options.Metadata.ListingLifetime;
        if (!folder.Listed || changes.Count > 0 || !Options.Metadata.AdaptiveListingLifetime)
        {
            folder.ListingLifetime = baseLifetime;
        }
        else
        {
            TimeSpan grown = folder.ListingLifetime <= TimeSpan.Zero ? baseLifetime : folder.ListingLifetime * 2;
            folder.ListingLifetime = grown > Options.Metadata.MaxListingLifetime ? Options.Metadata.MaxListingLifetime : grown;
        }

        folder.Listed = true;
        folder.ListedAt = now;
        if (folder.LastUsed < now)
            folder.LastUsed = now;
        folder.ListingStale = false;
        folder.RequiresForegroundRefresh = false;
        return changes;
    }

    private static byte[] BuildLinkFile(Uri url) =>
        System.Text.Encoding.UTF8.GetBytes("[InternetShortcut]\r\nURL=" + url.AbsoluteUri + "\r\n");

    private static bool HasPendingUpload(VfsNode node)
    {
        FileState? state = node.File;
        if (state is null)
            return false;
        lock (state.Gate)
            return state.Upload is not null;
    }

    /// <summary>Takes a node and everything below it out of the tree.</summary>
    private void RemoveSubtreeLocked(VfsNode node)
    {
        var stack = new Stack<VfsNode>();
        stack.Push(node);
        while (stack.Count > 0)
        {
            VfsNode current = stack.Pop();
            if (current.Removed)
                continue;
            current.Removed = true;
            _nodeCount--;
            if (!current.Id.IsEmpty && _byId.TryGetValue(current.Id, out VfsNode? indexed) && ReferenceEquals(indexed, current))
                _byId.Remove(current.Id);
            if (current.Children is not null)
            {
                foreach (VfsNode child in current.Children.Values)
                    stack.Push(child);
            }

            if (!current.IsDirectory)
                InvalidateContentLocked(current);
            if (current.File is { } state)
            {
                bool open;
                lock (state.Gate)
                    open = state.Handles.Count > 0;
                if (open)
                    _detachedOpen.Add(current);
            }
        }

        if (node.Parent?.Children is { } siblings && siblings.TryGetValue(node.Name, out VfsNode? same) && ReferenceEquals(same, node))
            siblings.Remove(node.Name);
    }

    /// <summary>Drops cached content of a file whose remote version changed (unless a handle still uses it).</summary>
    private void InvalidateContentLocked(VfsNode node)
    {
        if (node.Id.IsEmpty)
            return;
        bool inUse = node.File is { } state && state.IsBusy;
        if (!inUse)
            _content.Discard(node.Id);
    }

    /// <summary>
    /// Applies what a listing, the change feed or a look-up reports of an item the tree already knows, and tells
    /// what changed. The content is compared with the remote facts seen last (<see cref="VfsNode.Remote"/>:
    /// content version, version, size and modification time), never with the node's local times, so that the
    /// storage's echo of the drive's own upload is not taken for a remote change (the freshly cached copy stays).
    /// Where the storage keeps a modification time that its listings cannot report
    /// (<see cref="ProviderCapabilities.ModifiedTimeNotInListings"/>), a listed time neither counts as a change
    /// nor replaces the time seen last for the same content. Called under the tree lock.
    /// </summary>
    /// <param name="node">The node.</param>
    /// <param name="item">What the storage reports.</param>
    /// <param name="keepLocalTimes">True while the file has unsent changes (its local times and size win).</param>
    /// <param name="fromListing">True for a listing or a change-feed entry, false for a look-up of the item itself.</param>
    /// <returns>Whether the remote content changed (cached content is outdated) and whether what Windows shows changed.</returns>
    private (bool ContentChanged, bool VisibleChanged) ApplyReportedItemLocked(VfsNode node, StorageItem item, bool keepLocalTimes, bool fromListing)
    {
        StorageItem? previous = node.Remote;
        bool listedTimeOnly = fromListing && ProviderInfo.Can(ProviderCapabilities.ModifiedTimeNotInListings);
        bool sameContent = previous is null || IsSameRemoteContent(previous, item, listedTimeOnly);
        if (sameContent && listedTimeOnly && previous is not null)
        {
            // The listing carries the time the storage stamped, not the kept one a look-up or the upload reported.
            item = item with
            {
                ModifiedUtc = previous.ModifiedUtc ?? item.ModifiedUtc,
                CreatedUtc = previous.CreatedUtc ?? item.CreatedUtc,
            };
        }

        long oldSize = node.Size;
        DateTimeOffset oldWrite = node.LastWriteTime;
        NodeAttributes oldAttributes = node.Attributes;
        ApplyRemoteMetadata(node, item, keepLocalTimes);
        if (sameContent && previous is { Kind: ItemKind.NativeDocument, WebUrl: null }
            && item is { Kind: ItemKind.NativeDocument, WebUrl: null }
            && SelectNativeExport(previous) == SelectNativeExport(item))
        {
            // The listing still cannot report export length. Keep the size measured by an earlier open.
            node.Size = oldSize;
        }
        bool contentChanged = !sameContent;

        // A time the storage keeps rounded to its resolution, and the archive bit Windows sets on every write,
        // are not worth telling Windows about.
        TimeSpan resolution = ProviderInfo.Limits.TimestampResolution;
        bool timeChanged = (oldWrite - node.LastWriteTime).Duration() >= (resolution > TimeSpan.Zero ? resolution : TimeSpan.FromTicks(1));
        bool attributesChanged = ((oldAttributes ^ node.Attributes) & ~NodeAttributes.Archive) != 0;
        bool visibleChanged = contentChanged || oldSize != node.Size || timeChanged || attributesChanged;
        return (contentChanged, visibleChanged);
    }

    /// <summary>True when two reports of an item describe the same content.</summary>
    /// <param name="previous">The facts seen last.</param>
    /// <param name="current">The new report.</param>
    /// <param name="ignoreTime">True when the new report's time is not comparable (a listing of a storage that keeps times only in item metadata).</param>
    private static bool IsSameRemoteContent(StorageItem previous, StorageItem current, bool ignoreTime)
    {
        bool sameSize = previous.Size is not { } before || current.Size is not { } now || before == now;
        if (previous.ContentVersion is { } previousContent && current.ContentVersion is { } currentContent)
            return sameSize && string.Equals(previousContent, currentContent, StringComparison.Ordinal);
        if (previous.Version is { } previousVersion && current.Version is { } currentVersion)
            return sameSize && string.Equals(previousVersion, currentVersion, StringComparison.Ordinal);
        if (!sameSize)
            return false;
        if (ignoreTime || previous.ModifiedUtc is not { } previousTime || current.ModifiedUtc is not { } currentTime)
            return true;
        return previousTime == currentTime;
    }

    /// <summary>Copies the remote facts of an item onto a node.</summary>
    private void ApplyRemoteMetadata(VfsNode node, StorageItem item, bool keepLocalTimes)
    {
        node.Remote = item;
        if (keepLocalTimes)
            return;

        DateTimeOffset fallback = Facts.CreationTime == DateTimeOffset.UnixEpoch ? _time.GetUtcNow() : Facts.CreationTime;
        DateTimeOffset write = item.ModifiedUtc ?? item.CreatedUtc ?? fallback;
        node.LastWriteTime = write;
        node.CreationTime = item.CreatedUtc ?? write;
        node.LastAccessTime = item.AccessedUtc ?? write;
        node.ChangeTime = write;
        node.Size = item.Kind == ItemKind.NativeDocument ? (node.SyntheticContent?.LongLength ?? 0) : item.IsFolder ? 0 : item.Size ?? 0;

        NodeAttributes attributes = NodeAttributes.None;
        bool remoteReadOnly = item.Has(ItemFlags.ReadOnly) || (!item.IsFolder && !item.Allows(ItemPermissions.Write));
        if (remoteReadOnly)
            attributes |= NodeAttributes.ReadOnly;
        if (item.Has(ItemFlags.Hidden) || (Options.Names.HideDotFiles && WindowsNames.IsDotFile(item.Name)))
            attributes |= NodeAttributes.Hidden;
        if (item.Has(ItemFlags.System))
            attributes |= NodeAttributes.System;
        if (item.Has(ItemFlags.ArchiveAttribute))
            attributes |= NodeAttributes.Archive;
        if (item.Kind == ItemKind.NativeDocument)
            attributes |= NodeAttributes.ReadOnly;
        node.Attributes = attributes;

        node.Flags = remoteReadOnly ? node.Flags | NodeFlags.RemoteReadOnly : node.Flags & ~NodeFlags.RemoteReadOnly;
        node.Flags = item.Has(ItemFlags.Locked) ? node.Flags | NodeFlags.LockedByOther : node.Flags & ~NodeFlags.LockedByOther;
        if (node.File?.HeldLock is not null)
            node.Flags = (node.Flags | NodeFlags.LockedByThisDrive) & ~NodeFlags.LockedByOther;
        if (item.Kind != ItemKind.NativeDocument && item.Size is null && !item.IsFolder)
            node.Flags |= NodeFlags.SizeEstimated;
    }

    /// <summary>Adds a node under a folder (creating the children table of a folder that was never listed).</summary>
    private void AttachLocked(VfsNode parent, VfsNode node, string name)
    {
        parent.Children ??= new Dictionary<string, VfsNode>(_names);
        node.Parent = parent;
        node.Name = name;
        node.Removed = false;
        parent.Children[name] = node;
        parent.Negative?.Remove(name);
        if (!node.Id.IsEmpty)
            _byId[node.Id] = node;
        _nodeCount++;
    }

    /// <summary>Takes a node out of its folder without touching what is below it.</summary>
    private void DetachLocked(VfsNode node)
    {
        if (node.Parent?.Children is { } siblings && siblings.TryGetValue(node.Name, out VfsNode? same) && ReferenceEquals(same, node))
            siblings.Remove(node.Name);
        _nodeCount--;
    }

    /// <summary>Marks every listing as due for a refresh (after a reconnect or a reset of the change feed).</summary>
    private void MarkAllListingsStale()
    {
        lock (_tree)
            MarkAllListingsStaleLocked();
    }

    private void MarkAllListingsStaleLocked()
    {
        var stack = new Stack<VfsNode>();
        stack.Push(_root);
        while (stack.Count > 0)
        {
            VfsNode node = stack.Pop();
            if (!node.IsDirectory)
                continue;
            node.ListingStale = true;
            node.RequiresForegroundRefresh = true;
            if (node.Children is not null)
            {
                foreach (VfsNode child in node.Children.Values)
                    stack.Push(child);
            }
        }
    }

    /// <summary>Releases listings of idle folders and, over the item budget, the least recently used ones.</summary>
    private void EnforceMetadataBudget()
    {
        MetadataOptions options = Options.Metadata;
        DateTimeOffset now = _time.GetUtcNow();
        lock (_tree)
        {
            bool overBudget = _nodeCount > options.MaxCachedItems;
            if (!overBudget && !options.ReleaseIdleListings)
                return;

            var folders = new List<VfsNode>();
            var stack = new Stack<VfsNode>();
            stack.Push(_root);
            while (stack.Count > 0)
            {
                VfsNode node = stack.Pop();
                if (!node.IsDirectory || node.Children is null)
                    continue;
                if (node.Listed && node.Parent is not null)
                    folders.Add(node);
                foreach (VfsNode child in node.Children.Values)
                    stack.Push(child);
            }

            foreach (VfsNode folder in folders.OrderBy(f => f.LastUsed))
            {
                bool idle = options.ReleaseIdleListings && now - folder.LastUsed >= options.IdleListingThreshold;
                if (!idle && _nodeCount <= options.MaxCachedItems)
                    break;
                if (folder.Removed || !folder.Listed || SubtreePinnedLocked(folder))
                    continue;

                foreach (VfsNode child in folder.Children!.Values.ToArray())
                    RemoveSubtreeLocked(child);
                folder.Children = null;
                folder.Listed = false;
                folder.Negative = null;
            }
        }
    }

    private static bool SubtreePinnedLocked(VfsNode folder)
    {
        var stack = new Stack<VfsNode>();
        stack.Push(folder);
        while (stack.Count > 0)
        {
            VfsNode node = stack.Pop();
            if (!ReferenceEquals(node, folder) && node.IsPinned)
                return true;
            if (node.Children is not null)
            {
                foreach (VfsNode child in node.Children.Values)
                    stack.Push(child);
            }
        }

        return false;
    }

    // ------------------------------------------------------------------ node information

    /// <summary>Builds what Windows sees of a node, for a caller whose behaviour rules may ask for "offline".</summary>
    internal NodeInfo BuildInfo(VfsNode node, bool reportOffline = false)
    {
        lock (_tree)
            return BuildInfoLocked(node, reportOffline);
    }

    internal NodeInfo BuildInfoLocked(VfsNode node, bool reportOffline)
    {
        NodeAttributes attributes = node.Attributes & ~NodeAttributes.Directory;
        NodeFlags flags = node.Flags;
        long size = node.Size;

        if (node.IsDirectory)
        {
            attributes |= NodeAttributes.Directory;
            size = 0;
        }
        else
        {
            if (!Options.Presentation.AllowPreviews || reportOffline)
                attributes |= NodeAttributes.Offline;

            if (node.File is { } state)
            {
                lock (state.Gate)
                {
                    if (state.Staged is { } staged)
                        size = staged.Size;
                    if (state.Upload is not null)
                        flags |= NodeFlags.PendingUpload;
                }
            }

            if (node.Kind == NodeKind.New)
                flags |= NodeFlags.PendingUpload;
            if (node.Kind == NodeKind.LocalOnly)
                flags |= NodeFlags.LocalOnly;
            if (node.Kind == NodeKind.Synthetic)
                flags |= NodeFlags.Synthetic;

            if (node.Kind == NodeKind.Remote && !node.Id.IsEmpty && _content.TryGet(node.Id) is { } entry)
            {
                if (entry.Size == size && entry.IsComplete)
                    flags |= NodeFlags.ContentCached;
                else if (entry.PresentBytes > 0)
                    flags |= NodeFlags.ContentPartiallyCached;
            }
        }

        if (node.DeletePending)
            flags |= NodeFlags.DeletePending;

        int unit = AllocationUnit;
        return new NodeInfo
        {
            Attributes = attributes,
            Size = size,
            AllocationSize = node.IsDirectory ? 0 : NodeInfo.RoundUpToAllocationUnit(size, unit),
            PosixMode = _posixModes.HasOverrides ? _posixModes.Get(GetPathLocked(node)) : null,
            CreationTime = node.CreationTime,
            LastAccessTime = node.LastAccessTime,
            LastWriteTime = node.LastWriteTime,
            ChangeTime = node.ChangeTime,
            IndexNumber = (ulong)node.Index,
            Flags = flags,
        };
    }

    /// <summary>The information of the volume root.</summary>
    internal NodeInfo RootInfo => BuildInfo(_root);

    /// <summary>Folders whose listings are known and recently used: what re-listing change detection looks at.</summary>
    private List<VfsNode> FoldersInUse(TimeSpan window)
    {
        DateTimeOffset now = _time.GetUtcNow();
        var result = new List<VfsNode>();
        lock (_tree)
        {
            var stack = new Stack<VfsNode>();
            stack.Push(_root);
            while (stack.Count > 0)
            {
                VfsNode node = stack.Pop();
                if (!node.IsDirectory || !node.Listed || node.Children is null)
                    continue;
                if (now - node.LastUsed <= window || node.Parent is null)
                    result.Add(node);
                foreach (VfsNode child in node.Children.Values)
                {
                    if (child.IsDirectory)
                        stack.Push(child);
                }
            }
        }

        return result;
    }

    /// <summary>Every file state that exists (open files and files with unsent changes).</summary>
    private List<FileState> OpenStates()
    {
        var result = new List<FileState>();
        lock (_tree)
        {
            var stack = new Stack<VfsNode>();
            stack.Push(_root);
            while (stack.Count > 0)
            {
                VfsNode node = stack.Pop();
                if (node.File is { } state)
                    result.Add(state);
                if (node.Children is not null)
                {
                    foreach (VfsNode child in node.Children.Values)
                        stack.Push(child);
                }
            }

            foreach (VfsNode orphan in _detachedOpen)
            {
                if (orphan.File is { } state && !result.Contains(state))
                    result.Add(state);
            }
        }

        return result;
    }
}
