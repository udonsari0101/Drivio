using System.Globalization;
using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;
using Drivio.Core.Storage;
using Drivio.Vfs.Common;
using Drivio.Vfs.Content;
using Drivio.Vfs.Metadata;
using Drivio.Vfs.Monitoring;
using Drivio.Vfs.Policy;
using Drivio.Vfs.Upload;

namespace Drivio.Vfs.Volume;

/// <summary>
/// Rename and move, including the save sequences of editors: local-only scratch files that become the
/// document, renames of the original to a scratch name that are kept local (the remote item keeps its
/// identity and receives the new content), and rename-with-replace onto an existing file.
/// </summary>
internal sealed partial class VfsVolume
{
    internal async ValueTask<VfsResult> RenameAsync(VfsFileHandle handle, string newPath, bool replaceIfExists, CancellationToken cancellationToken)
    {
        if (IsReadOnly)
            return VfsStatus.MediaWriteProtected;
        VfsStatus parsed = ParsePath(newPath, out string[] components);
        if (parsed != VfsStatus.Success)
            return parsed;
        VfsNode node = handle.Node;
        if (ReferenceEquals(node, _root) || handle.IsMarker || node.Kind == NodeKind.Synthetic || components.Length == 0)
            return VfsStatus.AccessDenied;

        string newName = components[^1];
        WindowsNameProblems problems = WindowsNames.Check(newName);
        if ((problems & WindowsNameProblems.TooLong) != 0)
            return VfsStatus.NameTooLong;
        if (problems != WindowsNameProblems.None)
            return VfsStatus.ObjectNameInvalid;

        string oldPath;
        lock (_tree)
        {
            if (node.Removed && node.Kind != NodeKind.LocalOnly)
                return VfsStatus.FileDeleted;
            oldPath = GetPathLocked(node);
        }

        long started = _time.GetTimestamp();
        try
        {
            using IDisposable locks = await _pathLocks.AcquireManyAsync([oldPath, newPath], _names, cancellationToken).ConfigureAwait(false);
            VfsStatus status = await RenameLockedAsync(handle, node, oldPath, newPath, components, newName, replaceIfExists, cancellationToken).ConfigureAwait(false);
            RecordActivity(handle, FileOperationKind.Rename, oldPath, 0, null, status, started, newPath);
            return status;
        }
        catch (Exception ex)
        {
            return Fail(ex, StorageContext.Change);
        }
    }

    private async ValueTask<VfsStatus> RenameLockedAsync(
        VfsFileHandle handle,
        VfsNode node,
        string oldPath,
        string newPath,
        string[] components,
        string newName,
        bool replace,
        CancellationToken cancellationToken)
    {
        CallerInfo who = handle.Caller;
        (VfsStatus parentStatus, VfsNode? targetParent) = await ResolveAsync(components, components.Length - 1, FilePolicyDecision.Standard, cancellationToken).ConfigureAwait(false);
        if (parentStatus != VfsStatus.Success || targetParent is null || !targetParent.IsDirectory)
            return VfsStatus.ObjectPathNotFound;

        string oldName;
        VfsNode? oldParent;
        lock (_tree)
        {
            if (node.IsDirectory)
            {
                for (VfsNode? walk = targetParent; walk is not null; walk = walk.Parent)
                {
                    if (ReferenceEquals(walk, node))
                        return VfsStatus.AccessDenied;
                }
            }

            oldName = node.Name;
            oldParent = node.Parent;
        }

        bool sameParent = ReferenceEquals(oldParent, targetParent);
        if (sameParent && string.Equals(oldName, newName, StringComparison.Ordinal))
            return VfsStatus.Success;

        bool isDirectory = node.IsDirectory;
        FilePolicyDecision oldDecision = _policy.Evaluate(who, oldName, isDirectory, PolicyOperations.Rename);
        FilePolicyDecision newDecision = _policy.Evaluate(who, newName, isDirectory, PolicyOperations.Rename);
        if (oldDecision.Has(FilePolicyEffects.DenyAccess) || oldDecision.Has(FilePolicyEffects.DenyWrite)
            || newDecision.Has(FilePolicyEffects.DenyAccess) || newDecision.Has(FilePolicyEffects.DenyWrite))
        {
            return Refused(who, oldPath, FileOperationKind.Rename, newDecision.Has(FilePolicyEffects.DenyAccess) ? newDecision : oldDecision);
        }

        if (!await _policy.CheckAccessAsync(who, ProcessAccessKind.Write, oldPath, cancellationToken).ConfigureAwait(false))
            return VfsStatus.AccessDenied;

        FilePolicyDecision createDecision = _policy.Evaluate(who, newName, isDirectory, PolicyOperations.Create);
        bool keepLocalTarget = !isDirectory && createDecision.Has(FilePolicyEffects.KeepLocal);
        bool safeSave = !isDirectory && (createDecision.Has(FilePolicyEffects.SafeSaveReplace) || newDecision.Has(FilePolicyEffects.SafeSaveReplace));
        if (!keepLocalTarget)
        {
            NameProblem remoteProblem = ProviderInfo.Names.Check(newName);
            if (remoteProblem == NameProblem.TooLong)
                return VfsStatus.NameTooLong;
            if (remoteProblem != NameProblem.None)
                return VfsStatus.ObjectNameInvalid;
        }

        bool caseOnly = sameParent && _names.Equals(oldName, newName);
        VfsNode? target = caseOnly ? null : await FindChildAsync(targetParent, newName, cachedOnly: false, cancellationToken).ConfigureAwait(false);
        if (target is not null && ReferenceEquals(target, node))
            target = null;
        if (target is not null)
        {
            if (!replace)
                return VfsStatus.ObjectNameCollision;
            if (target.IsDirectory || isDirectory)
                return VfsStatus.AccessDenied;
            if (IsUploadRunning(target))
                return VfsStatus.SharingViolation;
        }

        if (IsUploadRunning(node))
            return VfsStatus.SharingViolation;

        NodeKind kind;
        RemoteLocation? deferred;
        lock (_tree)
        {
            kind = node.Kind;
            deferred = node.DeferredRemote;
        }

        FileState? state = node.File;
        UploadRecord? record = null;
        if (state is not null)
        {
            lock (state.Gate)
                record = state.Upload;
        }

        var changes = new List<VolumeChange>();
        bool queue = false;

        switch (kind)
        {
            case NodeKind.LocalOnly when keepLocalTarget:
                await RemoveReplacedTargetAsync(target, who, changes, deleteRemote: true, cancellationToken).ConfigureAwait(false);
                MoveLocally(node, targetParent, newName);
                break;

            case NodeKind.LocalOnly:
            {
                (StorageItem? identity, VfsNode? holder) = await FindIdentityAsync(target, targetParent, newName, cancellationToken).ConfigureAwait(false);
                await RemoveReplacedTargetAsync(target, who, changes, deleteRemote: identity is null, cancellationToken).ConfigureAwait(false);
                if (holder is not null)
                    ReleaseIdentity(holder);
                MoveLocally(node, targetParent, newName);
                PromoteToUpload(node, state!, who, identity);
                queue = true;
                break;
            }

            case NodeKind.New when keepLocalTarget:
                await RemoveReplacedTargetAsync(target, who, changes, deleteRemote: true, cancellationToken).ConfigureAwait(false);
                MoveLocally(node, targetParent, newName);
                if (record is not null)
                    DemoteToLocal(node, state!, record);
                break;

            case NodeKind.New:
            {
                (StorageItem? identity, VfsNode? holder) = await FindIdentityAsync(target, targetParent, newName, cancellationToken).ConfigureAwait(false);
                await RemoveReplacedTargetAsync(target, who, changes, deleteRemote: identity is null, cancellationToken).ConfigureAwait(false);
                if (holder is not null)
                    ReleaseIdentity(holder);
                MoveLocally(node, targetParent, newName);
                if (identity is not null)
                    AdoptIdentity(node, record, identity);
                queue = record is not null;
                break;
            }

            default:
                VfsStatus remoteStatus = await RenameRemoteAsync(node, record, deferred, targetParent, newName, target, keepLocalTarget, safeSave, who, changes, cancellationToken).ConfigureAwait(false);
                if (remoteStatus != VfsStatus.Success)
                    return remoteStatus;
                queue = record is not null && target is not null;
                break;
        }

        // Pending uploads below a moved folder follow it; a waiting deferred upload waits again from now.
        foreach (UploadRecord pending in UploadsSnapshot())
        {
            if (pending.Node is { } pendingNode && IsSameOrBelow(pendingNode, node))
            {
                lock (pending.Gate)
                {
                    if (pending.DueAt is not null)
                        pending.DueAt = _time.GetTimestamp() + DeferredDelayTicks();
                }

                SaveRecord(pending);
                pending.Transfer?.SetPath(GetPath(pendingNode));
                _hub.PendingUploadChanged(pending.ToPending(_driveId));
            }
        }

        string finalPath = GetPath(node);
        _posixModes.ChangePath(oldPath, finalPath);
        changes.AddRange(VolumeChange.Renamed(oldPath, finalPath, isDirectory));
        ReportLocalChange(who, [.. changes]);

        if (queue && state is not null)
        {
            UploadRecord? toUpload;
            bool released;
            lock (state.Gate)
            {
                toUpload = state.Upload;
                released = state.Writers == 0;
            }

            if (toUpload is not null && released)
            {
                if (ModeFor(toUpload) == UploadMode.Deferred)
                    ScheduleDeferred(toUpload);
                else
                    QueueUpload(toUpload);
            }
        }

        return VfsStatus.Success;
    }

    private static bool IsUploadRunning(VfsNode node)
    {
        if (node.File?.Upload is not { } record)
            return false;
        lock (record.Gate)
            return record.Running;
    }

    private bool IsSameOrBelow(VfsNode node, VfsNode ancestor)
    {
        lock (_tree)
        {
            for (VfsNode? walk = node; walk is not null; walk = walk.Parent)
            {
                if (ReferenceEquals(walk, ancestor))
                    return true;
            }
        }

        return false;
    }

    /// <summary>The remote item a file renamed into a place takes over: the replaced file's, or the one held back by an editor's deferred rename.</summary>
    private async ValueTask<(StorageItem? Identity, VfsNode? Holder)> FindIdentityAsync(VfsNode? target, VfsNode targetParent, string newName, CancellationToken cancellationToken)
    {
        if (target is not null)
        {
            lock (_tree)
            {
                if (target.Kind == NodeKind.Remote && !target.Id.IsEmpty && target.Remote is { IsFile: true } item && !target.RemoteIdentityTransferred)
                    return (item, null);
            }

            return (null, null);
        }

        ItemId parentId = await EnsureIdAsync(targetParent, cancellationToken).ConfigureAwait(false);
        VfsNode? holder = FindDeferredHolder(parentId, newName);
        if (holder is not null)
        {
            lock (_tree)
                return (holder.Remote, holder);
        }

        return (null, null);
    }

    private VfsNode? FindDeferredHolder(ItemId parentId, string remoteName)
    {
        StringComparison comparison = ProviderInfo.Can(ProviderCapabilities.CaseSensitiveNames) ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        lock (_tree)
        {
            foreach (VfsNode candidate in _deferredNodes)
            {
                if (candidate.DeferredRemote is { } location && location.ParentId == parentId && string.Equals(location.Name, remoteName, comparison) && candidate.Remote is not null)
                    return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// A node renamed only locally gives its remote item to the file that replaced it. It keeps its content
    /// locally when that is completely cached; otherwise it is left without content (editors delete it next).
    /// </summary>
    private void ReleaseIdentity(VfsNode holder)
    {
        ItemId id;
        long size;
        lock (_tree)
        {
            id = holder.Id;
            size = holder.Size;
            holder.DeferredRemote = null;
            _deferredNodes.Remove(holder);
            holder.RemoteIdentityTransferred = true;
            if (_byId.TryGetValue(id, out VfsNode? indexed) && ReferenceEquals(indexed, holder))
                _byId.Remove(id);
            holder.Id = default;
        }

        CacheEntry? entry = _content.TryGet(id);
        if (entry is not null && entry.Size == size && entry.IsComplete)
        {
            try
            {
                string file = Path.Combine(_locations.LocalDirectory, Interlocked.Increment(ref _localCounter).ToString(CultureInfo.InvariantCulture) + "-" + holder.Index.ToString(CultureInfo.InvariantCulture) + ".dat");
                entry.Persist(closeFile: false);
                File.Copy(entry.DataPath, file, overwrite: true);
                var valid = new RangeSet();
                valid.Add(0, size);
                StagedContent local = StagedContent.Open(file, size, 0, valid, truncateFile: false);
                FileState state = GetOrCreateState(holder);
                lock (state.Gate)
                    state.Staged ??= local;
                lock (_tree)
                {
                    holder.Kind = NodeKind.LocalOnly;
                    holder.Flags |= NodeFlags.LocalOnly;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "The old version of a replaced file could not be kept locally.");
            }
        }
    }

    /// <summary>Removes the file a rename replaces; deletes it in the storage unless its identity is reused.</summary>
    private async ValueTask RemoveReplacedTargetAsync(VfsNode? target, CallerInfo who, List<VolumeChange> changes, bool deleteRemote, CancellationToken cancellationToken)
    {
        if (target is null)
            return;

        if (deleteRemote)
            await RefreshStaleIdAsync(target, cancellationToken).ConfigureAwait(false);

        string path;
        ItemId remoteId;
        bool remote;
        lock (_tree)
        {
            path = GetPathLocked(target);
            remote = target.Kind == NodeKind.Remote && !target.Id.IsEmpty && !target.RemoteIdentityTransferred;
            remoteId = target.Id;
            RemoveSubtreeLocked(target);
            _deferredNodes.Remove(target);
        }

        if (target.File is { } state)
        {
            UploadRecord? record;
            StagedContent? local = null;
            lock (state.Gate)
            {
                record = state.Upload;
                if (record is null && state.Staged is { } staged)
                {
                    local = staged;
                    state.Staged = null;
                }
            }

            if (record is not null)
                DiscardRecord(record, TransferStopReason.MergedByRename, revertNode: false);
            local?.Delete();
        }

        changes.Add(VolumeChange.Removed(path, isDirectory: false));
        if (remote && deleteRemote)
        {
            _content.Discard(remoteId);
            DeleteMode mode = DeleteModeFor();
            try
            {
                await CallAsync((p, ct) => p.DeleteAsync(remoteId, new DeleteOptions { Mode = mode }, ct), StorageContext.Change, cancellationToken).ConfigureAwait(false);
            }
            catch (StorageException ex) when (ex.Kind == StorageErrorKind.NotFound)
            {
                // Already gone.
            }
        }
    }

    /// <summary>Moves a node in the tree (no storage call).</summary>
    private void MoveLocally(VfsNode node, VfsNode targetParent, string newName)
    {
        lock (_tree)
        {
            VfsNode? oldParent = node.Parent;
            DetachLocked(node);
            AttachLocked(targetParent, node, newName);
            node.RemoteName = newName;
            node.Flags &= ~NodeFlags.NameSubstituted;
            node.ChangeTime = _time.GetUtcNow();
            if (Options.Names.HideDotFiles && WindowsNames.IsDotFile(newName))
                node.Attributes |= NodeAttributes.Hidden;
            oldParent?.Negative?.Clear();
        }
    }

    /// <summary>A local-only file became an ordinary file: its content moves to staging and is uploaded.</summary>
    private void PromoteToUpload(VfsNode node, FileState state, CallerInfo who, StorageItem? identity)
    {
        long id = _journal.Allocate();
        string dataPath = _journal.GetDataPath(id);
        StagedContent? local;
        lock (state.Gate)
            local = state.Staged;
        StagedContent staged = local ?? StagedContent.CreateUpload(dataPath, 0, 0);
        if (local is not null)
            local.MoveToStaging(dataPath);
        long size = staged.Size;

        DateTimeOffset now = _time.GetUtcNow();
        string path;
        string remoteName;
        string? parentId;
        lock (_tree)
        {
            node.Kind = identity is null ? NodeKind.New : NodeKind.Remote;
            node.Flags &= ~NodeFlags.LocalOnly;
            node.PolicyRuleId = null;
            if (identity is not null)
            {
                SetIdLocked(node, identity.Id);
                node.Remote = identity;
            }

            path = GetPathLocked(node);
            remoteName = node.RemoteName;
            parentId = node.Parent is { Id.IsEmpty: false } parent ? parent.Id.Value : null;
        }

        var data = new UploadRecordData
        {
            UploadId = id,
            Path = path,
            RemoteName = remoteName,
            RemoteParentId = parentId,
            RemoteItemId = identity?.Id.Value,
            BaseVersion = identity?.Version,
            BaseContentVersion = identity?.EffectiveContentVersion,
            RemoteSize = identity?.Size,
            RemoteModifiedTime = identity?.ModifiedUtc,
            LocalSize = size,
            LocalModifiedTime = now,
            ProcessId = who.ProcessId,
            ProcessName = who.ImageName,
            Causes = PendingUploadCauses.CreatedOrOverwritten | PendingUploadCauses.Written,
            AddedAt = now,
            State = PendingUploadState.Queued,
            BaseLimit = 0,
        };
        var record = new UploadRecord(data) { Node = node, Staged = staged };
        lock (state.Gate)
        {
            state.Staged = staged;
            state.Upload = record;
        }

        lock (_uploadsGate)
            _uploads[id] = record;
        SaveRecord(record);
        _hub.PendingUploadChanged(record.ToPending(_driveId));
    }

    /// <summary>A new file was renamed to a name that is kept only locally: it leaves the upload set.</summary>
    private void DemoteToLocal(VfsNode node, FileState state, UploadRecord record)
    {
        lock (record.Gate)
        {
            record.Finished = true;
            record.Data.State = PendingUploadState.Discarded;
        }

        lock (_uploadsGate)
            _uploads.Remove(record.UploadId);
        record.Transfer?.Cancelled(TransferStopReason.MergedByRename);

        StagedContent? staged;
        lock (state.Gate)
        {
            staged = state.Staged;
            state.Staged = null;
            state.Upload = null;
        }

        if (staged is not null)
        {
            long size = staged.Size;
            staged.Dispose();
            string file = Path.Combine(_locations.LocalDirectory, Interlocked.Increment(ref _localCounter).ToString(CultureInfo.InvariantCulture) + "-" + node.Index.ToString(CultureInfo.InvariantCulture) + ".dat");
            File.Move(staged.DataPath, file, overwrite: true);
            var valid = new RangeSet();
            valid.Add(0, size);
            lock (state.Gate)
                state.Staged = StagedContent.Open(file, size, 0, valid, truncateFile: false);
        }

        _journal.DeleteRecord(record.UploadId);
        lock (_tree)
        {
            node.Kind = NodeKind.LocalOnly;
            node.Flags |= NodeFlags.LocalOnly;
        }

        _hub.PendingUploadChanged(record.ToPending(_driveId));
    }

    /// <summary>A file with unsent content takes over a remote item: its upload replaces that item's content.</summary>
    private void AdoptIdentity(VfsNode node, UploadRecord? record, StorageItem identity)
    {
        lock (_tree)
        {
            node.Kind = NodeKind.Remote;
            SetIdLocked(node, identity.Id);
            node.Remote = identity;
        }

        if (record is null)
            return;
        lock (record.Gate)
        {
            // A flush to the former path does not commit this generation at the
            // destination. A later close must still write the adopted identity.
            if (record.LastUploadedItem?.Id != identity.Id)
            {
                record.UploadedGeneration = -1;
                record.LastUploadedItem = null;
            }
            record.Data.RemoteItemId = identity.Id.Value;
            record.Data.BaseVersion = identity.Version;
            record.Data.BaseContentVersion = identity.EffectiveContentVersion;
            record.Data.RemoteSize = identity.Size;
            record.Data.RemoteModifiedTime = identity.ModifiedUtc;
            record.JournalDirty = true;
        }
    }

    /// <summary>Renames or moves an item that exists in the storage.</summary>
    private async ValueTask<VfsStatus> RenameRemoteAsync(
        VfsNode node,
        UploadRecord? record,
        RemoteLocation? deferred,
        VfsNode targetParent,
        string newName,
        VfsNode? target,
        bool keepLocalTarget,
        bool safeSave,
        CallerInfo who,
        List<VolumeChange> changes,
        CancellationToken cancellationToken)
    {
        ItemId targetParentId = await EnsureIdAsync(targetParent, cancellationToken).ConfigureAwait(false);
        StringComparison remoteComparison = ProviderInfo.Can(ProviderCapabilities.CaseSensitiveNames) ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

        // Renamed back to where the item still is in the storage: only the local name changes.
        if (deferred is not null && deferred.ParentId == targetParentId && string.Equals(deferred.Name, newName, remoteComparison) && target is null)
        {
            MoveLocally(node, targetParent, newName);
            lock (_tree)
            {
                node.DeferredRemote = null;
                _deferredNodes.Remove(node);
                node.RemoteName = deferred.Name;
            }

            return VfsStatus.Success;
        }

        // An editor renames the original to a scratch name: keep the remote item where it is, so that the
        // new version saved in its place can replace its content and keep its identity.
        if (safeSave && keepLocalTarget && !node.IsDirectory && target is null && record is null)
        {
            ItemId parentId;
            string remoteName;
            lock (_tree)
            {
                parentId = node.Parent?.Id ?? default;
                remoteName = node.RemoteName;
            }

            if (deferred is null)
                parentId = node.Parent is { } parent ? await EnsureIdAsync(parent, cancellationToken).ConfigureAwait(false) : parentId;
            MoveLocally(node, targetParent, newName);
            lock (_tree)
            {
                node.DeferredRemote ??= new RemoteLocation(parentId, remoteName);
                if (!_deferredNodes.Contains(node))
                    _deferredNodes.Add(node);
            }

            return VfsStatus.Success;
        }

        VfsNode? holder = target is null ? FindDeferredHolder(targetParentId, newName) : null;
        if (target is not null || holder is not null)
        {
            VfsNode replaced = target ?? holder!;
            StorageItem? replacedItem;
            bool replacedRemote;
            lock (_tree)
            {
                replacedRemote = replaced.Kind == NodeKind.Remote && !replaced.Id.IsEmpty && !replaced.RemoteIdentityTransferred;
                replacedItem = replaced.Remote;
            }

            // On POSIX, a successful descriptor flush can precede the final
            // release. Move that committed file atomically instead of deleting
            // the uploaded source and scheduling another write at the target.
            if (record is not null && target is not null && replacedRemote
                && ProviderInfo.Can(ProviderCapabilities.MoveOverwrite))
            {
                bool sent;
                lock (record.Gate)
                    sent = record.LastUploadedItem is not null && record.Staged is { } staged
                        && record.UploadedGeneration == staged.Generation;
                if (sent)
                    return await MoveRemoteAsync(node, targetParent, targetParentId, newName, ConflictPolicy.Replace,
                        cancellationToken, (target, who, changes)).ConfigureAwait(false);
            }

            if (record is not null && replacedRemote && replacedItem is not null)
            {
                // Unsent content replaces the target's content; this item's own remote copy goes away.
                ItemId ownId;
                lock (_tree)
                    ownId = node.Id;
                if (target is not null)
                    await RemoveReplacedTargetAsync(target, who, changes, deleteRemote: false, cancellationToken).ConfigureAwait(false);
                else
                    ReleaseIdentity(holder!);
                MoveLocally(node, targetParent, newName);
                lock (_tree)
                {
                    node.DeferredRemote = null;
                    _deferredNodes.Remove(node);
                }

                AdoptIdentity(node, record, replacedItem);
                if (!ownId.IsEmpty && ownId != replacedItem.Id)
                {
                    _content.Discard(ownId);
                    DeleteMode mode = DeleteModeFor();
                    RunBackground(async ct =>
                    {
                        try
                        {
                            await CallAsync((p, c) => p.DeleteAsync(ownId, new DeleteOptions { Mode = mode }, c), StorageContext.Change, ct).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is StorageException or VfsException)
                        {
                            _logger.LogWarning("The previous copy of a replaced file could not be deleted ({Type}).", ex.GetType().Name);
                        }
                    });
                }

                return VfsStatus.Success;
            }

            if (!replacedRemote)
            {
                if (target is not null)
                    await RemoveReplacedTargetAsync(target, who, changes, deleteRemote: false, cancellationToken).ConfigureAwait(false);
                return await MoveRemoteAsync(node, targetParent, targetParentId, newName, ConflictPolicy.Fail, cancellationToken).ConfigureAwait(false);
            }

            // A plain remote file replaces another remote file.
            ItemId replacedId;
            lock (_tree)
                replacedId = replaced.Id;
            bool atomicOverwrite = ProviderInfo.Can(ProviderCapabilities.MoveOverwrite);
            if (target is not null && atomicOverwrite)
            {
                return await MoveRemoteAsync(node, targetParent, targetParentId, newName, ConflictPolicy.Replace, cancellationToken,
                    (target, who, changes)).ConfigureAwait(false);
            }

            if (target is not null)
                await RemoveReplacedTargetAsync(target, who, changes, deleteRemote: true, cancellationToken).ConfigureAwait(false);
            else
                ReleaseIdentity(holder!);
            _content.Discard(replacedId);
            return await MoveRemoteAsync(node, targetParent, targetParentId, newName,
                atomicOverwrite ? ConflictPolicy.Replace : ConflictPolicy.Fail, cancellationToken).ConfigureAwait(false);
        }

        return await MoveRemoteAsync(node, targetParent, targetParentId, newName, ConflictPolicy.Fail, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Moves an item in the storage and in the tree; path-addressed handles below a moved folder are re-resolved later.</summary>
    private async ValueTask<VfsStatus> MoveRemoteAsync(VfsNode node, VfsNode targetParent, ItemId targetParentId,
        string newName, ConflictPolicy conflict, CancellationToken cancellationToken,
        (VfsNode Target, CallerInfo Caller, List<VolumeChange> Changes)? replaceAfterMove = null)
    {
        ItemId id = await EnsureIdAsync(node, cancellationToken).ConfigureAwait(false);
        UploadRecord? pending = node.File?.Upload;
        string? priorVersion = null;
        if (pending is not null && ProviderInfo.Can(ProviderCapabilities.ConditionalWrite))
        {
            lock (pending.Gate)
                priorVersion = pending.Data.BaseVersion;
        }

        StorageItem moved;
        try
        {
            moved = await CallAsync((p, ct) => p.MoveAsync(id, targetParentId, newName,
                new MoveOptions { Conflict = conflict, IfVersion = priorVersion }, ct),
                StorageContext.Change, cancellationToken, retries: 1).ConfigureAwait(false);
        }
        catch (StorageException ex) when (ex.Kind == StorageErrorKind.AlreadyExists)
        {
            MarkStale(targetParent);
            return VfsStatus.ObjectNameCollision;
        }
        catch (StorageException ex) when (ex.Kind == StorageErrorKind.NotFound)
        {
            lock (_tree)
            {
                if (node.Parent is { } parent)
                    parent.ListingStale = true;
            }

            return VfsStatus.FileDeleted;
        }

        if (replaceAfterMove is { } replace)
        {
            ItemId replacedId;
            lock (_tree)
                replacedId = replace.Target.Id;
            await RemoveReplacedTargetAsync(replace.Target, replace.Caller, replace.Changes, deleteRemote: false, cancellationToken).ConfigureAwait(false);
            _content.Discard(replacedId);
        }

        bool stable = ProviderInfo.Can(ProviderCapabilities.StableIds);
        string newPath;
        MoveLocally(node, targetParent, newName);
        lock (_tree)
        {
            node.DeferredRemote = null;
            _deferredNodes.Remove(node);
            SetIdLocked(node, moved.Id);
            node.IdStale = false;
            node.RemoteName = moved.Name;
            ApplyRemoteMetadata(node, moved, keepLocalTimes: HasPendingUpload(node) || !node.IsDirectory);
            if (!stable && node.IsDirectory)
                MarkDescendantsStaleLocked(node);
            newPath = GetPathLocked(node);
        }

        if (id != moved.Id)
            _content.Rekey(id, moved.Id, newPath);

        if (node.File?.Upload is { } record)
        {
            lock (record.Gate)
            {
                if (record.Data.RemoteItemId is not null)
                {
                    record.Data.RemoteItemId = moved.Id.Value;
                    if (record.LastUploadedItem?.Id == id)
                        record.LastUploadedItem = moved;
                    if ((ReferenceEquals(record, pending) && priorVersion is not null && record.Data.BaseVersion == priorVersion)
                        || (moved.ContentVersion is not null && moved.ContentVersion == record.Data.BaseContentVersion))
                    {
                        record.Data.BaseVersion = moved.Version;
                        record.Data.BaseContentVersion = moved.EffectiveContentVersion;
                        record.Data.RemoteModifiedTime = moved.ModifiedUtc;
                        record.JournalDirty = true;
                    }
                }
            }
        }

        return VfsStatus.Success;
    }

    private static void MarkDescendantsStaleLocked(VfsNode folder)
    {
        if (folder.Children is null)
            return;
        var stack = new Stack<VfsNode>(folder.Children.Values);
        while (stack.Count > 0)
        {
            VfsNode node = stack.Pop();
            node.IdStale = true;
            if (node.Children is not null)
            {
                foreach (VfsNode child in node.Children.Values)
                    stack.Push(child);
            }
        }
    }
}
