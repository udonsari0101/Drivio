using Drivio.Core.FileSystem;

namespace Drivio.Testing.FileSystem;

/// <summary>One open handle of a <see cref="RamVirtualVolume"/>.</summary>
internal sealed class RamFile : IVirtualFile
{
    private readonly RamVirtualVolume _volume;
    private readonly bool _deleteOnClose;
    private List<DirectoryEntry>? _snapshot;
    private List<VolumeChange>? _changes;
    private string _lastPath;
    private NodeInfo _lastInfo;
    private bool _cleanedUp;
    private bool _disposed;
    private bool _explicitWriteTime;

    public RamFile(RamVirtualVolume volume, RamNode node, long handleId, OpenRequest request)
    {
        _volume = volume;
        Node = node;
        HandleId = handleId;
        Opener = request.Caller;
        GrantedAccess = request.GrantedAccess;
        ShareAccess = request.ShareAccess ?? (FileShareMode.Read | FileShareMode.Write | FileShareMode.Delete);
        IsDirectory = node.IsDirectory;
        _deleteOnClose = (request.Options & CreateOptions.DeleteOnClose) != 0;
        _lastPath = node.Path;
        _lastInfo = node.ToInfo();
    }

    public RamNode Node { get; }

    public FileShareMode ShareAccess { get; }

    public long HandleId { get; }

    public string Path
    {
        get
        {
            lock (_volume.Gate)
            {
                if (!Node.Deleted)
                {
                    _lastPath = Node.Path;
                }

                return _lastPath;
            }
        }
    }

    public bool IsDirectory { get; }

    public NodeInfo Info
    {
        get
        {
            lock (_volume.Gate)
            {
                if (!Node.Deleted && !_disposed)
                {
                    _lastInfo = Node.ToInfo();
                }

                return _lastInfo;
            }
        }
    }

    public OperationContext Opener { get; }

    public FileAccessRights GrantedAccess { get; }

    public ValueTask<VfsResult<NodeInfo>> GetInfoAsync(CancellationToken cancellationToken) =>
        Run<NodeInfo>(RamVolumeOperation.Info, cancellationToken, () => Node.ToInfo());

    public ValueTask<VfsResult<int>> ReadAsync(Memory<byte> buffer, long offset, CancellationToken cancellationToken) =>
        Run<int>(RamVolumeOperation.Read, cancellationToken, () =>
        {
            if (IsDirectory)
            {
                return VfsStatus.FileIsADirectory;
            }

            if (offset < 0)
            {
                return VfsStatus.InvalidParameter;
            }

            if ((GrantedAccess & FileAccessRights.AnyContentRead) == 0)
            {
                return VfsStatus.AccessDenied;
            }

            if (buffer.Length == 0)
            {
                return 0;
            }

            if (offset >= Node.Length)
            {
                return VfsStatus.EndOfFile;
            }

            int read = Node.Read(buffer.Span, offset);
            Node.LastAccessTime = _volume.Clock.GetUtcNow();
            return read;
        });

    public ValueTask<VfsResult<WriteResult>> WriteAsync(ReadOnlyMemory<byte> data, long offset, WriteMode mode, CancellationToken cancellationToken) =>
        Run<WriteResult>(RamVolumeOperation.Write, cancellationToken, () =>
        {
            if (_volume.IsReadOnly)
            {
                return VfsStatus.MediaWriteProtected;
            }

            if (IsDirectory)
            {
                return VfsStatus.FileIsADirectory;
            }

            if (mode != WriteMode.Append && offset < 0)
            {
                return VfsStatus.InvalidParameter;
            }

            FileAccessRights needed = mode switch
            {
                WriteMode.Append => FileAccessRights.AnyContentWrite,
                WriteMode.Normal => FileAccessRights.WriteData,
                _ => FileAccessRights.None,
            };
            if (needed != FileAccessRights.None && (GrantedAccess & needed) == 0)
            {
                return VfsStatus.AccessDenied;
            }

            if (Node.LockedByOther)
            {
                return VfsStatus.FileLockConflict;
            }

            if (data.Length == 0)
            {
                return new WriteResult(0, Node.ToInfo());
            }

            long start = mode == WriteMode.Append ? Node.Length : offset;
            int count = data.Length;
            if (mode == WriteMode.Constrained)
            {
                count = start >= Node.Length ? 0 : (int)Math.Min(count, Node.Length - start);
                if (count == 0)
                {
                    return new WriteResult(0, Node.ToInfo());
                }
            }

            long end = start + count;
            if (end > Array.MaxLength)
            {
                return VfsStatus.FileTooLarge;
            }

            VfsStatus room = _volume.CheckRoom(Node.Length, Math.Max(end, Node.Length));
            if (room != VfsStatus.Success)
            {
                return room;
            }

            Node.Write(data.Span[..count], start);
            Modified();
            return new WriteResult(count, Node.ToInfo());
        });

    public ValueTask<VfsResult<NodeInfo>> OverwriteAsync(NodeAttributes attributes, bool replaceAttributes, long allocationSize, CancellationToken cancellationToken) =>
        Run<NodeInfo>(RamVolumeOperation.Write, cancellationToken, () =>
        {
            VfsStatus status = CheckContentChange(FileAccessRights.AnyContentWrite);
            if (status != VfsStatus.Success)
            {
                return status;
            }

            if ((Node.Attributes & NodeAttributes.ReadOnly) != 0)
            {
                return VfsStatus.AccessDenied;
            }

            if (_volume.Options.MaxFileSize is { } max && allocationSize > max)
            {
                return VfsStatus.FileTooLarge;
            }

            Node.Truncate(_volume.Clock.GetUtcNow(), attributes, replaceAttributes);
            Node.Reserved = Math.Max(0, allocationSize);
            _explicitWriteTime = false;
            return Node.ToInfo();
        });

    public ValueTask<VfsResult<NodeInfo>> SetLengthAsync(long length, CancellationToken cancellationToken) =>
        Run<NodeInfo>(RamVolumeOperation.Write, cancellationToken, () => SetLengthCore(length));

    public ValueTask<VfsResult<NodeInfo>> SetAllocationSizeAsync(long allocationSize, CancellationToken cancellationToken) =>
        Run<NodeInfo>(RamVolumeOperation.Write, cancellationToken, () =>
        {
            if (allocationSize < 0)
            {
                return VfsStatus.InvalidParameter;
            }

            if (allocationSize < Node.Length)
            {
                return SetLengthCore(allocationSize);
            }

            VfsStatus status = CheckContentChange(FileAccessRights.None);
            if (status != VfsStatus.Success)
            {
                return status;
            }

            Node.Reserved = allocationSize;
            return Node.ToInfo();
        });

    public ValueTask<VfsResult<NodeInfo>> SetBasicInfoAsync(BasicInfo info, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(info);
        return Run<NodeInfo>(RamVolumeOperation.Info, cancellationToken, () =>
        {
            if (_volume.IsReadOnly)
            {
                return VfsStatus.MediaWriteProtected;
            }

            if (info.IsEmpty)
            {
                return Node.ToInfo();
            }

            const NodeAttributes Changeable = NodeAttributes.ReadOnly | NodeAttributes.Hidden | NodeAttributes.System | NodeAttributes.Archive
                | NodeAttributes.Temporary | NodeAttributes.NotContentIndexed | NodeAttributes.Offline;
            if (info.Attributes is { } attributes)
            {
                Node.Attributes = attributes == NodeAttributes.Normal ? NodeAttributes.None : attributes & Changeable;
            }

            if (info.CreationTime is { } created)
            {
                Node.CreationTime = created;
            }

            if (info.LastAccessTime is { } accessed)
            {
                Node.LastAccessTime = accessed;
            }

            if (info.LastWriteTime is { } written)
            {
                Node.LastWriteTime = written;
                _explicitWriteTime = true;
            }

            Node.ChangeTime = info.ChangeTime ?? _volume.Clock.GetUtcNow();
            Report(VolumeChange.Modified(Node.Path, ChangeFilter.Attributes | ChangeFilter.LastWrite | ChangeFilter.Creation | ChangeFilter.LastAccess));
            return Node.ToInfo();
        });
    }

    public ValueTask<VfsResult<NodeInfo>> FlushAsync(CancellationToken cancellationToken) =>
        Run<NodeInfo>(RamVolumeOperation.Flush, cancellationToken, () => Node.ToInfo());

    public ValueTask<VfsResult> CanDeleteAsync(CancellationToken cancellationToken) =>
        RunPlain(RamVolumeOperation.Delete, cancellationToken, () => CanDeleteCore());

    public ValueTask<VfsResult> SetDeleteOnCleanupAsync(bool deleteOnCleanup, CancellationToken cancellationToken) =>
        RunPlain(RamVolumeOperation.Delete, cancellationToken, () =>
        {
            if (deleteOnCleanup)
            {
                VfsStatus status = CanDeleteCore();
                if (status != VfsStatus.Success)
                {
                    return status;
                }
            }

            Node.DeletePending = deleteOnCleanup;
            return VfsResult.Success;
        });

    public ValueTask<VfsResult> RenameAsync(string newPath, bool replaceIfExists, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(newPath);
        return RunPlain(RamVolumeOperation.Rename, cancellationToken, () =>
        {
            if (_volume.IsReadOnly)
            {
                return VfsStatus.MediaWriteProtected;
            }

            VfsStatus status = _volume.Resolve(newPath, out RamNode? parent, out RamNode? existing, out string name);
            if (status != VfsStatus.Success)
            {
                return status;
            }

            if (Node == _volume.Root || VfsPath.IsRoot(newPath))
            {
                return VfsStatus.AccessDenied;
            }

            if (parent is null)
            {
                return VfsStatus.ObjectPathNotFound;
            }

            if (IsDirectory && parent.IsSameOrBelow(Node))
            {
                return VfsStatus.AccessDenied;
            }

            if (Node.LockedByOther)
            {
                return VfsStatus.FileLockConflict;
            }

            string oldPath = Node.Path;
            var changes = new List<VolumeChange>();
            if (existing == Node)
            {
                if (string.Equals(Node.Name, name, StringComparison.Ordinal))
                {
                    return VfsResult.Success;
                }

                parent.Rename(Node, name);
            }
            else
            {
                if (existing is not null)
                {
                    if (existing.IsDirectory)
                    {
                        return VfsStatus.AccessDenied;
                    }

                    if (!replaceIfExists)
                    {
                        return VfsStatus.ObjectNameCollision;
                    }

                    if (existing.ActiveHandles.Count > 0 || (existing.Attributes & NodeAttributes.ReadOnly) != 0 || existing.LockedByOther)
                    {
                        return existing.LockedByOther ? VfsStatus.FileLockConflict : VfsStatus.AccessDenied;
                    }

                    changes.Add(VolumeChange.Removed(existing.Path, isDirectory: false));
                    _volume.RemoveNode(existing);
                }

                RamNode oldParent = Node.Parent!;
                oldParent.Detach(Node);
                oldParent.Touch(_volume.Clock.GetUtcNow(), write: true);
                Node.Name = name;
                parent.Attach(Node);
                parent.Touch(_volume.Clock.GetUtcNow(), write: true);
            }

            Node.ChangeTime = _volume.Clock.GetUtcNow();
            changes.AddRange(VolumeChange.Renamed(oldPath, Node.Path, IsDirectory));
            Report([.. changes]);
            return VfsResult.Success;
        });
    }

    public ValueTask<VfsResult<DirectoryPage>> ReadDirectoryAsync(DirectoryQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return Run<DirectoryPage>(RamVolumeOperation.Directory, cancellationToken, () =>
        {
            if (!IsDirectory)
            {
                return VfsStatus.NotADirectory;
            }

            if (query.MaxEntries < 0)
            {
                return VfsStatus.InvalidParameter;
            }

            if ((GrantedAccess & (FileAccessRights.ReadData | FileAccessRights.Execute | FileAccessRights.Synchronize)) == 0 && GrantedAccess != FileAccessRights.None)
            {
                return VfsStatus.AccessDenied;
            }

            if (query.Marker is null || _snapshot is null)
            {
                _snapshot = [.. Node.SortedChildren().Select(child => new DirectoryEntry(child.Name, child.ToInfo()))];
            }

            StringComparer comparer = _volume.Comparer;
            int start = 0;
            if (query.Marker is { } marker && marker is not ("." or ".."))
            {
                while (start < _snapshot.Count && RamNode.CompareNames(comparer, _snapshot[start].Name, marker) <= 0)
                {
                    start++;
                }
            }

            bool ignoreCase = !_volume.Options.CaseSensitive;
            var entries = new List<DirectoryEntry>();
            int index = start;
            for (; index < _snapshot.Count; index++)
            {
                DirectoryEntry entry = _snapshot[index];
                if (query.Pattern is { } pattern && !WindowsWildcard.IsMatch(pattern, entry.Name, ignoreCase))
                {
                    continue;
                }

                if (query.MaxEntries > 0 && entries.Count == query.MaxEntries)
                {
                    break;
                }

                entries.Add(entry);
            }

            bool end = true;
            for (int rest = index; rest < _snapshot.Count; rest++)
            {
                if (query.Pattern is not { } remainingPattern || WindowsWildcard.IsMatch(remainingPattern, _snapshot[rest].Name, ignoreCase))
                {
                    end = false;
                    break;
                }
            }

            return new DirectoryPage { Entries = entries, EndOfDirectory = end };
        });
    }

    public ValueTask<VfsResult<DirectoryEntry>> GetChildAsync(string name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(name);
        return Run<DirectoryEntry>(RamVolumeOperation.Directory, cancellationToken, () =>
        {
            if (!IsDirectory)
            {
                return VfsStatus.NotADirectory;
            }

            if (name.Length == 0 || name.Contains(VfsPath.Separator, StringComparison.Ordinal))
            {
                return VfsStatus.ObjectNameInvalid;
            }

            VfsStatus status = RamVirtualVolume.CheckName(name);
            if (status != VfsStatus.Success)
            {
                return status;
            }

            RamNode? child = Node.Find(name);
            return child is null ? VfsStatus.ObjectNameNotFound : new DirectoryEntry(child.Name, child.ToInfo());
        });
    }

    public ValueTask<VfsResult> CleanupAsync(CleanupIntent intent, CancellationToken cancellationToken) =>
        RunPlain(RamVolumeOperation.Cleanup, cancellationToken, () =>
        {
            if (_cleanedUp)
            {
                return VfsResult.Success;
            }

            DateTimeOffset now = _volume.Clock.GetUtcNow();
            if (!_volume.IsReadOnly)
            {
                if ((intent & CleanupIntent.SetArchive) != 0 && !IsDirectory)
                {
                    Node.Attributes |= NodeAttributes.Archive;
                }

                if ((intent & CleanupIntent.SetLastAccessTime) != 0)
                {
                    Node.LastAccessTime = now;
                }

                if ((intent & CleanupIntent.SetLastWriteTime) != 0)
                {
                    Node.LastWriteTime = now;
                }

                if ((intent & CleanupIntent.SetChangeTime) != 0)
                {
                    Node.ChangeTime = now;
                }

                if ((intent & CleanupIntent.SetAllocationSize) != 0)
                {
                    Node.Reserved = 0;
                }
            }

            bool delete = (intent & CleanupIntent.Delete) != 0;
            if (!delete && Opener.Origin != OperationOrigin.Kernel && (_deleteOnClose || Node.DeletePending))
            {
                // A caller other than Windows: the volume honours delete-on-close and the delete mark itself.
                VfsStatus allowed = CanDeleteCore();
                if (allowed != VfsStatus.Success)
                {
                    Finish();
                    return allowed;
                }

                Node.DeletePending = true;
                delete = Node.ActiveHandles.Count == 1;
            }

            if (delete)
            {
                VfsStatus allowed = CanDeleteCore();
                if (allowed != VfsStatus.Success)
                {
                    Finish();
                    return allowed;
                }

                string path = Node.Path;
                _volume.RemoveNode(Node);
                Finish();
                Report(VolumeChange.Removed(path, IsDirectory));
                return VfsResult.Success;
            }

            Finish();
            return VfsResult.Success;
        });

    public ValueTask DisposeAsync()
    {
        lock (_volume.Gate)
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }

            if (!_cleanedUp)
            {
                // Closed without a cleanup (allowed for opens that changed nothing): release the share access.
                Finish();
            }

            _lastInfo = Node.ToInfo();
            _disposed = true;
            _snapshot = null;
            _volume.Released(this);
            if (Node.DeletePending && Node.ActiveHandles.Count == 0 && !Node.Deleted && Opener.Origin != OperationOrigin.Kernel)
            {
                _volume.RemoveNode(Node);
            }
        }

        return ValueTask.CompletedTask;
    }

    private ValueTask<VfsResult<T>> Run<T>(RamVolumeOperation operation, CancellationToken cancellationToken, Func<VfsResult<T>> body) =>
        _volume.Run(operation, cancellationToken, () =>
        {
            var changes = new List<VolumeChange>();
            VfsResult<T> result;
            lock (_volume.Gate)
            {
                if (_disposed)
                {
                    return VfsStatus.FileClosed;
                }

                if (Node.Deleted)
                {
                    return VfsStatus.FileDeleted;
                }

                _changes = changes;
                try
                {
                    result = body();
                }
                finally
                {
                    _changes = null;
                }
            }

            _volume.Report(Opener, changes);
            return result;
        });

    private ValueTask<VfsResult> RunPlain(RamVolumeOperation operation, CancellationToken cancellationToken, Func<VfsResult> body) =>
        _volume.Run(operation, cancellationToken, () =>
        {
            var changes = new List<VolumeChange>();
            VfsResult result;
            lock (_volume.Gate)
            {
                if (_disposed)
                {
                    return VfsStatus.FileClosed;
                }

                if (Node.Deleted)
                {
                    return VfsStatus.FileDeleted;
                }

                _changes = changes;
                try
                {
                    result = body();
                }
                finally
                {
                    _changes = null;
                }
            }

            _volume.Report(Opener, changes);
            return result;
        });

    private VfsStatus CheckContentChange(FileAccessRights needed)
    {
        if (_volume.IsReadOnly)
        {
            return VfsStatus.MediaWriteProtected;
        }

        if (IsDirectory)
        {
            return VfsStatus.FileIsADirectory;
        }

        if (needed != FileAccessRights.None && (GrantedAccess & needed) == 0)
        {
            return VfsStatus.AccessDenied;
        }

        return Node.LockedByOther ? VfsStatus.FileLockConflict : VfsStatus.Success;
    }

    private VfsResult<NodeInfo> SetLengthCore(long length)
    {
        if (length < 0)
        {
            return VfsStatus.InvalidParameter;
        }

        VfsStatus status = CheckContentChange(FileAccessRights.WriteData);
        if (status != VfsStatus.Success)
        {
            return status;
        }

        if (length == Node.Length)
        {
            return Node.ToInfo();
        }

        if (length > Array.MaxLength)
        {
            return VfsStatus.FileTooLarge;
        }

        VfsStatus room = _volume.CheckRoom(Node.Length, length);
        if (room != VfsStatus.Success)
        {
            return room;
        }

        Node.SetLength(length);
        Modified();
        return Node.ToInfo();
    }

    private VfsStatus CanDeleteCore()
    {
        if (_volume.IsReadOnly)
        {
            return VfsStatus.MediaWriteProtected;
        }

        if (Node == _volume.Root)
        {
            return VfsStatus.CannotDelete;
        }

        if (IsDirectory && Node.ChildCount > 0)
        {
            return VfsStatus.DirectoryNotEmpty;
        }

        if ((Node.Attributes & NodeAttributes.ReadOnly) != 0)
        {
            return VfsStatus.AccessDenied;
        }

        return Node.LockedByOther ? VfsStatus.FileLockConflict : VfsStatus.Success;
    }

    private void Modified()
    {
        DateTimeOffset now = _volume.Clock.GetUtcNow();
        Node.Attributes |= NodeAttributes.Archive;
        Node.Touch(now, write: !_explicitWriteTime);
        Report(VolumeChange.Modified(Node.Path, ChangeFilter.Size | ChangeFilter.LastWrite));
    }

    private void Finish()
    {
        _cleanedUp = true;
        Node.CleanedUp(this);
    }

    /// <summary>Collects changes of the running call (under the volume's lock); they are delivered after the lock is released.</summary>
    private void Report(params VolumeChange[] changes) => _changes?.AddRange(changes);
}
