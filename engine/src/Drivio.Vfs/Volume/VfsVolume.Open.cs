using System.Globalization;
using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;
using Drivio.Core.Storage;
using Drivio.Vfs.Common;
using Drivio.Vfs.Content;
using Drivio.Vfs.Metadata;
using Drivio.Vfs.Policy;
using Drivio.Vfs.Upload;

namespace Drivio.Vfs.Volume;

/// <summary>Lookup, open and create.</summary>
internal sealed partial class VfsVolume
{
    private int _openDirectoryHandles;
    private long _localCounter;

    // ------------------------------------------------------------------ lookup

    public async ValueTask<VfsResult<DirectoryEntry>> LookupAsync(string path, OperationContext caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (IsDisposed)
            return VfsStatus.VolumeDismounted;
        VfsStatus parsed = ParsePath(path, out string[] components);
        if (parsed != VfsStatus.Success)
            return parsed;

        long started = _time.GetTimestamp();
        CallerInfo who = _policy.Resolve(caller);
        try
        {
            if (components.Length == 0)
                return new DirectoryEntry(string.Empty, RootInfo);

            string name = components[^1];
            if (IsMarkerName(name))
            {
                (VfsStatus status, VfsNode? folder) = await ResolveAsync(components, components.Length - 1, FilePolicyDecision.Standard, cancellationToken).ConfigureAwait(false);
                if (status != VfsStatus.Success || folder is null || !folder.IsDirectory)
                    return VfsStatus.ObjectPathNotFound;
                byte[]? marker = GetMarkerContent(folder);
                if (marker is null)
                    return VfsStatus.ObjectNameNotFound;
                return new DirectoryEntry(EngineLimits.ShellMarkerFileName, BuildMarkerInfo(marker));
            }

            FilePolicyDecision decision = _policy.Evaluate(who, name, isDirectory: false, PolicyOperations.Lookup);
            if (decision.Has(FilePolicyEffects.DenyAccess))
                return Refused(who, path, FileOperationKind.Lookup, decision);
            if (!await _policy.CheckAccessAsync(who, ProcessAccessKind.Read, path, cancellationToken).ConfigureAwait(false))
                return Refused(who, path, FileOperationKind.Lookup, decision);

            (VfsStatus result, VfsNode? node) = await ResolveAsync(components, components.Length, decision, cancellationToken).ConfigureAwait(false);
            if (result != VfsStatus.Success || node is null)
            {
                RecordMetadataActivity(who, FileOperationKind.Lookup, path, result, started, decision);
                return result;
            }

            if (node.IsDirectory)
            {
                FilePolicyDecision folderDecision = _policy.Evaluate(who, name, isDirectory: true, PolicyOperations.Lookup);
                if (folderDecision.Has(FilePolicyEffects.DenyAccess))
                    return Refused(who, path, FileOperationKind.Lookup, folderDecision);
                if (folderDecision.Has(FilePolicyEffects.ReportNotFound))
                    return VfsStatus.ObjectNameNotFound;
                decision = folderDecision;
            }

            DirectoryEntry entry;
            lock (_tree)
                entry = new DirectoryEntry(node.Name, BuildInfoLocked(node, decision.Has(FilePolicyEffects.ReportOffline)));
            RecordMetadataActivity(who, FileOperationKind.Lookup, path, VfsStatus.Success, started, decision);
            return entry;
        }
        catch (Exception ex)
        {
            return Fail(ex, StorageContext.Lookup);
        }
    }

    // ------------------------------------------------------------------ open and create

    public async ValueTask<VfsResult<OpenResult>> OpenAsync(string path, OpenRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(request);
        if (IsDisposed)
            return VfsStatus.VolumeDismounted;
        VfsStatus parsed = ParsePath(path, out string[] components);
        if (parsed != VfsStatus.Success)
            return parsed;
        if ((request.Options & CreateOptions.OpenByFileId) != 0)
            return VfsStatus.NotSupported;

        CreateDisposition disposition = request.Disposition;
        if (IsReadOnly && ((request.Options & CreateOptions.DeleteOnClose) != 0
            || disposition is CreateDisposition.Supersede or CreateDisposition.Create or CreateDisposition.Overwrite or CreateDisposition.OverwriteIf))
        {
            return VfsStatus.MediaWriteProtected;
        }

        CallerInfo who = _policy.Resolve(request.Caller);
        long started = _time.GetTimestamp();
        IDisposable? pathLock = null;
        try
        {
            pathLock = await _pathLocks.AcquireAsync(path, cancellationToken).ConfigureAwait(false);

            if (components.Length == 0)
                return OpenRoot(request, who);

            string name = components[^1];
            if (IsMarkerName(name))
                return await OpenMarkerAsync(components, request, who, cancellationToken).ConfigureAwait(false);

            (VfsStatus parentStatus, VfsNode? parent) = await ResolveAsync(components, components.Length - 1, FilePolicyDecision.Standard, cancellationToken).ConfigureAwait(false);
            if (parentStatus != VfsStatus.Success || parent is null || !parent.IsDirectory)
                return VfsStatus.ObjectPathNotFound;

            bool wantsDirectory = request.WantsDirectory;
            FilePolicyDecision lookupDecision = _policy.Evaluate(who, name, wantsDirectory, PolicyOperations.Open);
            if (lookupDecision.Has(FilePolicyEffects.DenyAccess))
                return Refused(who, path, FileOperationKind.Open, lookupDecision);

            VfsNode? existing = lookupDecision.Has(FilePolicyEffects.ReportNotFound)
                ? FindLocalOnlyChild(parent, name)
                : await FindChildAsync(parent, name, lookupDecision.Has(FilePolicyEffects.CachedMetadataOnly), cancellationToken).ConfigureAwait(false);

            if (existing is null)
            {
                if (disposition is CreateDisposition.Open or CreateDisposition.Overwrite)
                {
                    RecordMetadataActivity(who, FileOperationKind.Open, path, VfsStatus.ObjectNameNotFound, started, lookupDecision);
                    return VfsStatus.ObjectNameNotFound;
                }

                if (IsReadOnly)
                    return VfsStatus.MediaWriteProtected;
                return await CreateAsync(parent, name, path, request, who, started, cancellationToken).ConfigureAwait(false);
            }

            if (disposition == CreateDisposition.Create)
                return VfsStatus.ObjectNameCollision;
            if (existing.DeletePending)
                return VfsStatus.DeletePending;
            if (wantsDirectory && !existing.IsDirectory)
                return VfsStatus.NotADirectory;
            if ((request.Options & CreateOptions.NonDirectoryFile) != 0 && existing.IsDirectory)
                return VfsStatus.FileIsADirectory;

            bool overwrite = disposition is CreateDisposition.Overwrite or CreateDisposition.OverwriteIf or CreateDisposition.Supersede;
            if (overwrite && existing.IsDirectory)
                return disposition == CreateDisposition.Supersede ? VfsStatus.ObjectNameCollision : VfsStatus.FileIsADirectory;

            return await OpenExistingAsync(existing, path, request, who, overwrite, started, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return Fail(ex, StorageContext.Lookup);
        }
        finally
        {
            pathLock?.Dispose();
        }
    }

    private VfsNode? FindLocalOnlyChild(VfsNode parent, string name)
    {
        lock (_tree)
        {
            return parent.Children is not null && parent.Children.TryGetValue(name, out VfsNode? child) && !child.Removed && child.Kind == NodeKind.LocalOnly
                ? child
                : null;
        }
    }

    private VfsResult<OpenResult> OpenRoot(OpenRequest request, CallerInfo who)
    {
        switch (request.Disposition)
        {
            case CreateDisposition.Create:
                return VfsStatus.ObjectNameCollision;
            case CreateDisposition.Supersede:
            case CreateDisposition.Overwrite:
            case CreateDisposition.OverwriteIf:
                return VfsStatus.FileIsADirectory;
        }

        if ((request.Options & CreateOptions.NonDirectoryFile) != 0)
            return VfsStatus.FileIsADirectory;
        if ((request.Options & CreateOptions.DeleteOnClose) != 0)
            return VfsStatus.CannotDelete;

        VfsFileHandle handle = RegisterHandle(_root, request, who, FilePolicyDecision.Standard);
        return new OpenResult { File = handle, Outcome = OpenOutcome.Opened, Info = RootInfo, NormalizedPath = VfsPath.Root };
    }

    private async ValueTask<VfsResult<OpenResult>> OpenExistingAsync(
        VfsNode node,
        string path,
        OpenRequest request,
        CallerInfo who,
        bool overwrite,
        long started,
        CancellationToken cancellationToken)
    {
        string name;
        lock (_tree)
            name = node.Name;
        FilePolicyDecision decision = _policy.Evaluate(who, name, node.IsDirectory, PolicyOperations.Open);
        if (decision.Has(FilePolicyEffects.DenyAccess))
            return Refused(who, path, FileOperationKind.Open, decision);

        bool wantsWrite = request.WantsContentWrite || overwrite || (request.Options & CreateOptions.DeleteOnClose) != 0;
        if (!await _policy.CheckAccessAsync(who, wantsWrite ? ProcessAccessKind.Write : ProcessAccessKind.Read, path, cancellationToken).ConfigureAwait(false))
            return Refused(who, path, FileOperationKind.Open, decision);

        FileState? openingState = null;
        if (wantsWrite && !node.IsDirectory)
        {
            if (node.Kind == NodeKind.Synthetic)
                return VfsStatus.AccessDenied;
            FilePolicyDecision writeDecision = _policy.Evaluate(who, name, false, PolicyOperations.Write);
            if (writeDecision.Has(FilePolicyEffects.DenyWrite) || writeDecision.Has(FilePolicyEffects.DenyAccess) || decision.Has(FilePolicyEffects.DenyWrite))
                return Refused(who, path, FileOperationKind.Open, writeDecision);
            bool remoteReadOnly;
            lock (_tree)
                remoteReadOnly = (node.Flags & NodeFlags.RemoteReadOnly) != 0;
            if (remoteReadOnly)
                return VfsStatus.AccessDenied;
            if (overwrite && IsReadOnly)
                return VfsStatus.MediaWriteProtected;

            openingState = GetOrCreateState(node);
            lock (openingState.Gate)
                openingState.PendingWriteOpens++;
            VfsStatus lockStatus;
            try
            {
                lockStatus = await AcquireFileLockAsync(node, who, name, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                CompleteWriteOpen(node, openingState);
                throw;
            }
            if (lockStatus != VfsStatus.Success)
            {
                CompleteWriteOpen(node, openingState);
                return lockStatus;
            }
        }

        NativeExportFile? nativeExport = null;
        try
        {
            OpenOutcome outcome = OpenOutcome.Opened;
            if (overwrite)
            {
                bool replace = request.Disposition == CreateDisposition.Supersede;
                VfsStatus status = OverwriteNode(node, request.Attributes, replace, request.AllocationSize, who);
                if (status != VfsStatus.Success)
                {
                    if (node.File is { } failedState)
                        ReleaseFileLockIfIdle(node, failedState);
                    return status;
                }
                outcome = replace ? OpenOutcome.Superseded : OpenOutcome.Overwritten;
            }

            bool exportable;
            lock (_tree)
                exportable = node.Kind == NodeKind.Synthetic && node.Remote is { Kind: ItemKind.NativeDocument, WebUrl: null };
            if (exportable && request.WantsContentRead)
            {
                FilePolicyDecision readDecision = _policy.Evaluate(who, name, false, PolicyOperations.Read);
                if (readDecision.Has(FilePolicyEffects.DenyAccess) || readDecision.Has(FilePolicyEffects.DenyContentRead))
                    return Refused(who, path, FileOperationKind.Open, readDecision);
                if (decision.Has(FilePolicyEffects.DenyContentRead))
                    return Refused(who, path, FileOperationKind.Open, decision);
                if ((request.Options & CreateOptions.OpenNoRecall) != 0
                    || readDecision.Has(FilePolicyEffects.CachedContentOnly)
                    || decision.Has(FilePolicyEffects.CachedContentOnly))
                    return VfsStatus.FileNotAvailable;
                (NativeExportFile file, StorageItem source, ExportFormat format) = await ExportNativeDocumentAsync(node, cancellationToken).ConfigureAwait(false);
                nativeExport = file;
                bool changed;
                lock (_tree)
                {
                    if (node.Removed || node.Remote is not { } current
                        || !IsSameRemoteContent(source, current, ignoreTime: false)
                        || SelectNativeExport(current) != format)
                    {
                        return VfsStatus.FileInvalid;
                    }

                    changed = node.Size != file.Length;
                    node.Size = file.Length;
                }

                if (changed)
                {
                    MarkMetadataDirty();
                    _hub.Changes([VolumeChange.Modified(path)]);
                }
            }

            VfsFileHandle handle = RegisterHandle(node, request, who, decision);
            handle.NativeExport = nativeExport;
            nativeExport = null;
            NodeInfo info;
            string normalized;
            lock (_tree)
            {
                info = BuildInfoLocked(node, decision.Has(FilePolicyEffects.ReportOffline));
                normalized = GetPathLocked(node);
            }
            if (handle.NativeExport is { } openedExport)
            {
                info = info with
                {
                    Size = openedExport.Length,
                    AllocationSize = NodeInfo.RoundUpToAllocationUnit(openedExport.Length, AllocationUnit),
                };
                handle.NativeExportInfo = info;
            }

            if (node.IsDirectory && Options.ChangeDetection.CheckOnDirectoryOpen && Options.ChangeDetection.Enabled)
                CheckFolderOnOpen(node, who);

            RecordActivity(handle, overwrite ? FileOperationKind.Overwrite : FileOperationKind.Open, normalized, 0, null, VfsStatus.Success, started);
            return new OpenResult { File = handle, Outcome = outcome, Info = info, NormalizedPath = normalized };
        }
        finally
        {
            nativeExport?.Dispose();
            if (openingState is not null)
                CompleteWriteOpen(node, openingState);
        }
    }

    private void CompleteWriteOpen(VfsNode node, FileState state)
    {
        UploadRecord? pending;
        lock (state.Gate)
        {
            state.PendingWriteOpens = Math.Max(0, state.PendingWriteOpens - 1);
            pending = state.PendingWriteOpens == 0 && state.Writers == 0 ? state.Upload : null;
        }

        if (pending is { UploadedGeneration: >= 0, Finished: false })
            QueueUpload(pending);
        ReleaseFileLockIfIdle(node, state);
    }

    private async ValueTask<VfsResult<OpenResult>> CreateAsync(
        VfsNode parent,
        string name,
        string path,
        OpenRequest request,
        CallerInfo who,
        long started,
        CancellationToken cancellationToken)
    {
        WindowsNameProblems problems = WindowsNames.Check(name);
        if ((problems & WindowsNameProblems.TooLong) != 0)
            return VfsStatus.NameTooLong;
        if (problems != WindowsNameProblems.None)
            return VfsStatus.ObjectNameInvalid;

        bool wantsDirectory = request.WantsDirectory;
        FilePolicyDecision decision = _policy.Evaluate(who, name, wantsDirectory, PolicyOperations.Create);
        if (decision.Has(FilePolicyEffects.DenyAccess) || decision.Has(FilePolicyEffects.DenyWrite))
            return Refused(who, path, FileOperationKind.Create, decision);
        if (!await _policy.CheckAccessAsync(who, ProcessAccessKind.Write, path, cancellationToken).ConfigureAwait(false))
            return Refused(who, path, FileOperationKind.Create, decision);

        bool keepLocal = !wantsDirectory && decision.Has(FilePolicyEffects.KeepLocal);
        if (!keepLocal)
        {
            NameProblem remoteProblem = ProviderInfo.Names.Check(name);
            if (remoteProblem == NameProblem.TooLong)
                return VfsStatus.NameTooLong;
            if (remoteProblem != NameProblem.None)
                return VfsStatus.ObjectNameInvalid;
            if (ProviderInfo.Names.MaxPathLength is { } maxPath && path.Length > maxPath)
                return VfsStatus.NameTooLong;
        }

        if (!wantsDirectory && request.AllocationSize > 0)
        {
            if (ProviderInfo.Limits.MaxFileSize is { } maxSize && request.AllocationSize > maxSize && !keepLocal)
                return VfsStatus.FileTooLarge;
            if (_disk.FreeBytes is { } free && free - request.AllocationSize < _disk.MinFreeBytes)
                return VfsStatus.DiskFull;
        }

        DateTimeOffset now = _time.GetUtcNow();
        VfsNode node;
        if (wantsDirectory)
        {
            ItemId parentId = await EnsureIdAsync(parent, cancellationToken).ConfigureAwait(false);
            StorageItem created;
            try
            {
                created = await CallAsync((p, ct) => p.CreateFolderAsync(parentId, name, ct), StorageContext.Change, cancellationToken, retries: 0).ConfigureAwait(false);
            }
            catch (StorageException ex) when (ex.Kind == StorageErrorKind.AlreadyExists)
            {
                MarkStale(parent);
                return VfsStatus.ObjectNameCollision;
            }

            node = new VfsNode(NextIndex(), isDirectory: true, NodeKind.Remote)
            {
                RemoteName = created.Name,
                Listed = true,
                ListedAt = now,
                ListingLifetime = Options.Metadata.ListingLifetime,
                Children = new Dictionary<string, VfsNode>(_names),
                LastUsed = now,
            };
            lock (_tree)
            {
                node.Id = created.Id;
                ApplyRemoteMetadata(node, created, keepLocalTimes: false);
                AttachLocked(parent, node, name);
            }
        }
        else
        {
            NodeAttributes attributes = (request.Attributes & ~(NodeAttributes.Directory | NodeAttributes.Normal)) | NodeAttributes.Archive;
            if (Options.Names.HideDotFiles && WindowsNames.IsDotFile(name))
                attributes |= NodeAttributes.Hidden;

            node = new VfsNode(NextIndex(), isDirectory: false, keepLocal ? NodeKind.LocalOnly : NodeKind.New)
            {
                RemoteName = name,
                Attributes = attributes,
                CreationTime = now,
                LastAccessTime = now,
                LastWriteTime = now,
                ChangeTime = now,
                PolicyRuleId = keepLocal ? decision.RuleId : null,
            };
            if (keepLocal)
                node.Flags |= NodeFlags.LocalOnly;
            if (decision.Has(FilePolicyEffects.HideFromListing))
                node.Flags |= NodeFlags.HiddenFromListing;

            var state = new FileState();
            node.File = state;
            if (keepLocal)
            {
                string file = Path.Combine(_locations.LocalDirectory, Interlocked.Increment(ref _localCounter).ToString(CultureInfo.InvariantCulture) + "-" + node.Index.ToString(CultureInfo.InvariantCulture) + ".dat");
                state.Staged = StagedContent.Open(file, 0, 0, null, truncateFile: true);
                lock (_tree)
                    AttachLocked(parent, node, name);
            }
            else
            {
                lock (_tree)
                    AttachLocked(parent, node, name);
                CreateUploadRecord(node, state, who, PendingUploadCauses.CreatedOrOverwritten, baseItem: null, size: 0, baseLimit: 0);
            }
        }

        lock (_tree)
            parent.LastUsed = now;

        string normalized = GetPath(node);
        ReportLocalChange(who, VolumeChange.Added(normalized, wantsDirectory));
        VfsFileHandle handle = RegisterHandle(node, request, who, decision);
        RecordActivity(handle, FileOperationKind.Create, normalized, 0, null, VfsStatus.Success, started);
        return new OpenResult { File = handle, Outcome = OpenOutcome.Created, Info = BuildInfo(node), NormalizedPath = normalized };
    }

    /// <summary>Empties an existing file (overwrite or supersede).</summary>
    private VfsStatus OverwriteNode(VfsNode node, NodeAttributes attributes, bool replaceAttributes, long allocationSize, CallerInfo who)
    {
        if (ProviderInfo.Limits.MaxFileSize is { } max && allocationSize > max && node.Kind != NodeKind.LocalOnly)
            return VfsStatus.FileTooLarge;

        FileState state = GetOrCreateState(node);
        StagedContent staged = EnsureStaged(node, state, who, truncate: true, PendingUploadCauses.CreatedOrOverwritten);
        staged.SetLength(0);
        CancelDownloads(state, TransferStopReason.Resized);

        DateTimeOffset now = _time.GetUtcNow();
        lock (_tree)
        {
            NodeAttributes given = attributes & ~(NodeAttributes.Directory | NodeAttributes.Normal);
            node.Attributes = replaceAttributes ? given | NodeAttributes.Archive : node.Attributes | given | NodeAttributes.Archive;
            node.LastWriteTime = now;
            node.ChangeTime = now;
            node.Size = 0;
        }

        TouchUpload(state, PendingUploadCauses.CreatedOrOverwritten);
        return VfsStatus.Success;
    }

    internal FileState GetOrCreateState(VfsNode node)
    {
        lock (_tree)
            return node.File ??= new FileState();
    }

    private VfsFileHandle RegisterHandle(VfsNode node, OpenRequest request, CallerInfo who, FilePolicyDecision decision)
    {
        var handle = new VfsFileHandle(this, node, NextHandleId(), request, who, decision);
        if (node.IsDirectory)
        {
            Interlocked.Increment(ref _openDirectoryHandles);
            return handle;
        }

        FileState state = GetOrCreateState(node);
        lock (state.Gate)
        {
            if (state.Handles.Count == 0)
            {
                state.OpenedAt = _time.GetTimestamp();
                lock (_activeFilesGate)
                    _activeFiles[state] = node;
            }
            state.Handles.Add(handle);
            if (handle.CanWrite)
                state.Writers++;
        }

        if (handle.CanWrite)
        {
            UploadRecord? record;
            lock (state.Gate)
                record = state.Upload;
            if (record is not null)
                SetUploadState(record, PendingUploadState.Editing, clearDue: true);
        }

        return handle;
    }

    // ------------------------------------------------------------------ the marker file of the Explorer integration

    private bool IsMarkerName(string name) =>
        Options.ShellIntegration.Enabled && string.Equals(name, EngineLimits.ShellMarkerFileName, StringComparison.OrdinalIgnoreCase);

    private byte[]? GetMarkerContent(VfsNode folder)
    {
        if (_markerSource is null)
            return null;
        VolumeMountInfo? mount;
        lock (_stateGate)
            mount = _mount;
        if (mount is null)
            return null;
        try
        {
            ReadOnlyMemory<byte> content = _markerSource.GetMarkerContent(mount, ReferenceEquals(folder, _root));
            if (content.IsEmpty)
                return null;
            return content.Length > EngineLimits.ShellMarkerMaxBytes ? content[..EngineLimits.ShellMarkerMaxBytes].ToArray() : content.ToArray();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The marker source failed; the folder has no marker.");
            return null;
        }
    }

    private NodeInfo BuildMarkerInfo(byte[] content) => new()
    {
        Attributes = NodeAttributes.Hidden | NodeAttributes.ReadOnly | NodeAttributes.System,
        Size = content.LongLength,
        AllocationSize = NodeInfo.RoundUpToAllocationUnit(content.LongLength, AllocationUnit),
        CreationTime = Facts.CreationTime,
        LastAccessTime = Facts.CreationTime,
        LastWriteTime = Facts.CreationTime,
        ChangeTime = Facts.CreationTime,
        IndexNumber = 0,
        Flags = NodeFlags.Synthetic | NodeFlags.HiddenFromListing,
    };

    private async ValueTask<VfsResult<OpenResult>> OpenMarkerAsync(string[] components, OpenRequest request, CallerInfo who, CancellationToken cancellationToken)
    {
        (VfsStatus status, VfsNode? folder) = await ResolveAsync(components, components.Length - 1, FilePolicyDecision.Standard, cancellationToken).ConfigureAwait(false);
        if (status != VfsStatus.Success || folder is null || !folder.IsDirectory)
            return VfsStatus.ObjectPathNotFound;
        byte[]? content = GetMarkerContent(folder);
        if (content is null)
            return request.Disposition is CreateDisposition.Open or CreateDisposition.Overwrite ? VfsStatus.ObjectNameNotFound : VfsStatus.AccessDenied;
        if (request.Disposition != CreateDisposition.Open && request.Disposition != CreateDisposition.OpenIf)
            return request.Disposition == CreateDisposition.Create ? VfsStatus.ObjectNameCollision : VfsStatus.AccessDenied;
        if (request.WantsContentWrite || (request.Options & CreateOptions.DeleteOnClose) != 0)
            return VfsStatus.AccessDenied;
        if (request.WantsDirectory)
            return VfsStatus.NotADirectory;

        var marker = new VfsNode(0, isDirectory: false, NodeKind.Synthetic)
        {
            Name = EngineLimits.ShellMarkerFileName,
            RemoteName = EngineLimits.ShellMarkerFileName,
            Parent = folder,
            SyntheticContent = content,
            Size = content.LongLength,
            Attributes = NodeAttributes.Hidden | NodeAttributes.ReadOnly | NodeAttributes.System,
            Flags = NodeFlags.Synthetic | NodeFlags.HiddenFromListing,
            CreationTime = Facts.CreationTime,
            LastAccessTime = Facts.CreationTime,
            LastWriteTime = Facts.CreationTime,
            ChangeTime = Facts.CreationTime,
            Removed = true,
        };
        var handle = new VfsFileHandle(this, marker, NextHandleId(), request, who, FilePolicyDecision.Standard) { IsMarker = true };
        string folderPath = GetPath(folder);
        return new OpenResult
        {
            File = handle,
            Outcome = OpenOutcome.Opened,
            Info = BuildMarkerInfo(content),
            NormalizedPath = VfsPath.Combine(folderPath, EngineLimits.ShellMarkerFileName),
        };
    }

    // ------------------------------------------------------------------ collaboration locks

    private async ValueTask<VfsStatus> AcquireFileLockAsync(VfsNode node, CallerInfo who, string name, CancellationToken cancellationToken)
    {
        FileLockOptions options = Options.FileLocks;
        if (!options.Enabled || node.IsDirectory)
            return VfsStatus.Success;
        if (_policy.Evaluate(who, name, false, PolicyOperations.Open).Has(FilePolicyEffects.SkipFileLock))
            return VfsStatus.Success;

        await RefreshStaleIdAsync(node, cancellationToken).ConfigureAwait(false);
        ItemId id;
        lock (_tree)
        {
            if (node.Kind != NodeKind.Remote || node.Id.IsEmpty)
                return VfsStatus.Success;
            id = node.Id;
        }

        FileState state = GetOrCreateState(node);
        lock (state.Gate)
        {
            if (state.HeldLock is not null)
                return VfsStatus.Success;
        }

        IFileLockOperations? locks = ProviderInfo.Can(ProviderCapabilities.Locking) ? _provider.Current.GetFeature<IFileLockOperations>() : null;
        if (locks is null)
            return await AcquireCheckOutAsync(node, state, id, who, cancellationToken).ConfigureAwait(false);

        string path = GetPath(node);
        try
        {
            FileLock taken = await CallAsync((_, ct) => locks.LockAsync(id, new LockRequest { Timeout = options.LeaseDuration }, ct), StorageContext.Lock, cancellationToken, retries: 1).ConfigureAwait(false);
            lock (state.Gate)
                state.HeldLock = taken;
            RememberHeldLock(id, path, taken);
            lock (_tree)
                node.Flags = (node.Flags | NodeFlags.LockedByThisDrive) & ~NodeFlags.LockedByOther;

            // Taking a lock may change the item's version; changes made under the lock are based on the new one.
            try
            {
                StorageItem? current = await CallAsync((p, ct) => p.TryGetItemAsync(id, ct).AsTask(), StorageContext.Handle, cancellationToken, retries: 1).ConfigureAwait(false);
                if (current is not null)
                {
                    lock (_tree)
                        ApplyRemoteMetadata(node, current, keepLocalTimes: HasPendingUpload(node));
                }
            }
            catch (StorageException ex)
            {
                _logger.LogDebug("The item could not be read after locking ({Kind}).", ex.Kind);
            }

            return VfsStatus.Success;
        }
        catch (StorageException ex) when (ex.Kind is StorageErrorKind.Locked or StorageErrorKind.CheckedOut)
        {
            lock (_tree)
                node.Flags |= NodeFlags.LockedByOther;
            var arguments = new Dictionary<string, string>(StringComparer.Ordinal);
            if (ex.ProviderMessage is { Length: > 0 } owner)
                arguments[FileSystemStringKeys.Arguments.Owner] = owner;
            _hub.Notification(EngineNotification.Create(EngineNotificationKind.FileLockedByOther, _driveId, _time) with
            {
                Path = path,
                Status = VfsStatus.SharingViolation,
                ProcessId = who.ProcessId,
                ProcessName = who.ImageName,
                Arguments = arguments,
            });
            return VfsStatus.SharingViolation;
        }
        catch (StorageException ex)
        {
            VfsStatus status = StatusMapper.Map(ex.Kind, StorageContext.Lock);
            _hub.Notification(EngineNotification.Create(EngineNotificationKind.FileLockFailed, _driveId, _time) with
            {
                Path = path,
                Status = status,
                Arguments = new Dictionary<string, string>(StringComparer.Ordinal) { [FileSystemStringKeys.Arguments.Operation] = "lock" },
            });
            _logger.LogWarning("A collaboration lock could not be taken ({Kind}); the file is opened without it.", ex.Kind);
            return VfsStatus.Success;
        }
    }

    /// <summary>Releases the collaboration lock of a file whose last writer left and whose upload is done.</summary>
    private void ReleaseFileLockIfIdle(VfsNode node, FileState state)
    {
        ReleaseCheckOutIfIdle(node, state);
        FileLock? held;
        ItemId id;
        lock (state.Gate)
        {
            if (state.HeldLock is null || state.Writers > 0 || state.Upload is not null)
                return;
            held = state.HeldLock;
            state.HeldLock = null;
        }

        lock (_tree)
        {
            id = node.Id;
            node.Flags &= ~NodeFlags.LockedByThisDrive;
        }

        IFileLockOperations? locks = _provider.Current.GetFeature<IFileLockOperations>();
        if (locks is null || id.IsEmpty)
        {
            ForgetHeldLock(id);
            return;
        }

        string path = GetPath(node);
        RunBackground(async ct =>
        {
            try
            {
                await CallAsync((_, c) => locks.UnlockAsync(id, held.Token, c), StorageContext.Lock, ct, retries: 2).ConfigureAwait(false);
                ForgetHeldLock(id);
            }
            catch (StorageException ex) when (LockIsGone(ex))
            {
                // Expired or broken meanwhile: nothing is left to release.
                ForgetHeldLock(id);
            }
            catch (Exception ex) when (ex is StorageException or VfsException)
            {
                // The record stays, so that the lock is released at the next connection.
                _hub.Notification(EngineNotification.Create(EngineNotificationKind.FileLockReleaseFailed, _driveId, _time) with
                {
                    Path = path,
                    Status = StatusMapper.Map(ex, StorageContext.Lock),
                    Arguments = new Dictionary<string, string>(StringComparer.Ordinal) { [FileSystemStringKeys.Arguments.Operation] = "unlock" },
                });
            }
        });
    }

    // ------------------------------------------------------------------ refusals

    private VfsStatus Refused(CallerInfo who, string path, FileOperationKind operation, FilePolicyDecision decision)
    {
        if (Options.Monitoring.MonitorProcessAccess && !decision.Has(FilePolicyEffects.SuppressActivity))
        {
            _hub.FileActivity(new FileActivity
            {
                Timestamp = _time.GetUtcNow(),
                DriveId = _driveId,
                Operation = FileOperationKind.AccessCheck,
                Path = path,
                ProcessId = who.ProcessId,
                ProcessName = who.ImageName,
                Origin = who.Origin,
                Result = VfsStatus.AccessDenied,
                PolicyRuleId = decision.RuleId,
            });
        }

        _logger.LogDebug("Operation {Operation} was refused for process {ProcessId} by rule {Rule}.", operation, who.ProcessId, decision.RuleId);
        return VfsStatus.AccessDenied;
    }

    private void MarkStale(VfsNode folder)
    {
        lock (_tree)
        {
            folder.ListingStale = true;
            folder.Negative = null;
        }
    }

    /// <summary>Reports a change made by a caller other than Windows itself (Windows already knows its own).</summary>
    internal void ReportLocalChange(CallerInfo who, params VolumeChange[] changes)
    {
        if (who.Origin == OperationOrigin.Kernel || changes.Length == 0)
            return;
        _hub.Changes(changes);
    }
}
