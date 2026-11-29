using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;
using Drivio.Core.Storage;
using Drivio.Vfs.Metadata;
using Drivio.Vfs.Policy;

namespace Drivio.Vfs.Volume;

/// <summary>The engine's item operations: resolving a seam path to its storage item, marking folders stale.</summary>
internal sealed partial class VfsVolume
{
    /// <inheritdoc/>
    public async ValueTask<VolumeItemReference?> ResolveItemAsync(string path, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        cancellationToken.ThrowIfCancellationRequested();
        if (IsDisposed || ParsePath(path, out string[] components) != VfsStatus.Success)
            return null;

        try
        {
            // The tree answers with the names it shows (substituted for duplicates, for names Windows cannot
            // show, for names that differ only in case); a folder that is not known yet is listed once.
            (VfsStatus status, VfsNode? node) = await ResolveAsync(components, components.Length, FilePolicyDecision.Standard, cancellationToken).ConfigureAwait(false);
            if (status != VfsStatus.Success || node is null)
                return null;

            bool stale;
            lock (_tree)
                stale = node.IdStale && node.Kind == NodeKind.Remote;
            if (stale)
                await EnsureIdAsync(node, cancellationToken).ConfigureAwait(false);

            lock (_tree)
                return ReferenceLocked(node);
        }
        catch (Exception ex) when (ex is StorageException or VfsException && !cancellationToken.IsCancellationRequested)
        {
            // The engine falls back to resolving the path through the provider, which reports the failure itself.
            _logger.LogDebug("A path of drive {DriveId} could not be resolved from the tree ({Type}).", _driveId, ex.GetType().Name);
            return null;
        }
    }

    /// <summary>The storage item behind a node, or <see langword="null"/> when the node has none (yet).</summary>
    private VolumeItemReference? ReferenceLocked(VfsNode node)
    {
        if (node.Removed && !ReferenceEquals(node, _root))
            return null;
        if (node.Id.IsEmpty || node.Kind is NodeKind.New or NodeKind.LocalOnly)
            return null;
        if (node.Kind == NodeKind.Synthetic && node.Remote is null)
            return null;

        if (node.DeferredRemote is { } deferred)
        {
            // Renamed only here: the item is still where the storage has it.
            return new VolumeItemReference(node.Id, deferred.ParentId, deferred.Name, node.IsDirectory, node.Remote?.Version);
        }

        ItemId? parentId = node.Parent is { Id.IsEmpty: false } parent ? parent.Id : null;
        string remoteName = ReferenceEquals(node, _root) ? node.Remote?.Name ?? node.RemoteName : node.RemoteName;
        return new VolumeItemReference(node.Id, parentId, remoteName, node.IsDirectory, node.Remote?.Version);
    }

    /// <inheritdoc/>
    public void MarkStale(string folderPath, bool recursive)
    {
        ArgumentNullException.ThrowIfNull(folderPath);
        if (IsDisposed || ParsePath(folderPath, out string[] components) != VfsStatus.Success)
            return;

        string reported;
        lock (_tree)
        {
            VfsNode? node = FindKnownLocked(components);
            if (node is null)
                return;

            // A file names its folder: that is the listing that changed.
            VfsNode folder = node.IsDirectory ? node : node.Parent ?? _root;
            var stack = new Stack<VfsNode>();
            stack.Push(folder);
            while (stack.Count > 0)
            {
                VfsNode current = stack.Pop();
                current.ListingStale = true;
                current.Negative = null;
                if (current.Listed && Options.Metadata.ListingRefresh == ListingRefreshMode.Background && ProviderInfo.ChangeDetection.BackgroundRefresh)
                    QueueRefreshLocked(current, null);
                if (!recursive || current.Children is null)
                    continue;
                foreach (VfsNode child in current.Children.Values)
                {
                    if (child.IsDirectory && !child.Removed)
                        stack.Push(child);
                }
            }

            reported = GetPathLocked(folder);
        }

        _logger.LogDebug("A folder of drive {DriveId} was marked for a fresh listing (recursive: {Recursive}).", _driveId, recursive);

        // Windows reads the folder again when it learns that it changed.
        _hub.Changes([VolumeChange.Modified(reported)]);
    }

    /// <summary>The node a path names in the tree as it is known now (no listing), or <see langword="null"/>.</summary>
    private VfsNode? FindKnownLocked(string[] components)
    {
        VfsNode node = _root;
        foreach (string component in components)
        {
            if (!node.IsDirectory || node.Children is null || !node.Children.TryGetValue(component, out VfsNode? child) || child.Removed)
                return null;
            node = child;
        }

        return node;
    }
}
