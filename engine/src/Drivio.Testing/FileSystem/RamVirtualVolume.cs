using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Drivio.Core.FileSystem;

namespace Drivio.Testing.FileSystem;

/// <summary>
/// An <see cref="IVirtualVolume"/> held entirely in memory, with the Windows semantics the file-system seam
/// promises: case-insensitive and case-preserving names (or case-sensitive ones), the six create
/// dispositions, share modes, delete-on-close and the delete disposition, rename with and without replace,
/// attributes and the four time stamps, allocation sizes, and directory listings with snapshots and
/// markers. It lets the driver adapter be tested without any storage behind it.
/// </summary>
/// <remarks>
/// <para>Every call completes synchronously unless <see cref="RamVolumeFaults.Delay"/> is set. Changes made
/// by callers other than <see cref="OperationOrigin.Kernel"/>, and the "remote" changes of
/// <see cref="CreateRemoteFile"/> and its siblings, are reported to the subscribed change receivers.</para>
/// <para>Thread-safe: one short-lived lock guards the tree; receivers are called outside it.</para>
/// </remarks>
public sealed class RamVirtualVolume : IVirtualVolume
{
    private readonly object _gate = new();
    private readonly List<Subscription> _subscriptions = [];
    private readonly HashSet<RamFile> _openHandles = [];
    private readonly List<VolumeMountInfo> _mounts = [];
    private readonly List<UnmountReason> _unmounts = [];
    private readonly StringComparer _comparer;
    private readonly ILogger _logger;
    private VolumeFacts _facts;
    private VolumeSpace _space = VolumeSpace.Unknown;
    private long _nextHandleId;
    private ulong _nextIndex;
    private bool _disposed;

    /// <summary>Creates an empty volume.</summary>
    /// <param name="options">The behaviour; <see langword="null"/> for the defaults.</param>
    public RamVirtualVolume(RamVolumeOptions? options = null)
    {
        Options = options ?? new RamVolumeOptions();
        Clock = Options.Clock ?? TimeProvider.System;
        _logger = Options.Logger ?? NullLogger.Instance;
        _comparer = VfsPath.GetComparer(Options.CaseSensitive);
        DateTimeOffset now = Clock.GetUtcNow();
        _facts = new VolumeFacts
        {
            Label = Options.Label,
            IsReadOnly = Options.IsReadOnly,
            CaseSensitiveSearch = Options.CaseSensitive,
            SerialNumber = VolumeFacts.CreateSerialNumber(Options.DriveId),
            CreationTime = now,
        };
        Root = new RamNode(this, string.Empty, isDirectory: true, ++_nextIndex, now);
    }

    /// <summary>The behaviour the volume was created with.</summary>
    public RamVolumeOptions Options { get; }

    /// <summary>Fault injection.</summary>
    public RamVolumeFaults Faults { get; } = new();

    /// <summary>The mounts reported through <see cref="OnMountedAsync"/>, oldest first.</summary>
    public IReadOnlyList<VolumeMountInfo> Mounts
    {
        get
        {
            lock (_gate)
            {
                return [.. _mounts];
            }
        }
    }

    /// <summary>The reasons reported through <see cref="OnUnmountedAsync"/>, oldest first.</summary>
    public IReadOnlyList<UnmountReason> Unmounts
    {
        get
        {
            lock (_gate)
            {
                return [.. _unmounts];
            }
        }
    }

    /// <summary>Raised after a program renamed the volume; the argument is the new label.</summary>
    public event EventHandler<string>? LabelChanged;

    /// <inheritdoc />
    public VolumeFacts Facts => Volatile.Read(ref _facts);

    /// <summary>True once the volume was disposed.</summary>
    public bool IsDisposed => Volatile.Read(ref _disposed);

    internal TimeProvider Clock { get; }

    internal object Gate => _gate;

    internal RamNode Root { get; }

    internal StringComparer Comparer => _comparer;

    internal bool IsReadOnly => Options.IsReadOnly;

    // ------------------------------------------------------------------ seam

    /// <inheritdoc />
    public VolumeSpace GetSpace() => Volatile.Read(ref _space);

    /// <inheritdoc />
    public ValueTask<VfsResult<VolumeSpace>> RefreshSpaceAsync(CancellationToken cancellationToken) =>
        Run<VolumeSpace>(RamVolumeOperation.Volume, cancellationToken, () =>
        {
            if (Options.CapacityBytes is not { } capacity)
            {
                return VfsStatus.NotSupported;
            }

            long used = UsedBytes();
            var space = new VolumeSpace { TotalBytes = capacity, UsedBytes = used, FreeBytes = Math.Max(0, capacity - used), AsOf = Clock.GetUtcNow() };
            Volatile.Write(ref _space, space);
            return space;
        });

    /// <inheritdoc />
    public VolumeUsage GetUsage()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return new VolumeUsage();
            }

            var files = new HashSet<RamNode>();
            var writers = new HashSet<RamNode>();
            foreach (RamFile handle in _openHandles)
            {
                if (!handle.Node.IsDirectory)
                {
                    files.Add(handle.Node);
                    if ((handle.GrantedAccess & FileAccessRights.AnyContentWrite) != 0)
                    {
                        writers.Add(handle.Node);
                    }
                }
            }

            return new VolumeUsage { OpenHandles = _openHandles.Count, OpenFiles = files.Count, FilesOpenForWrite = writers.Count };
        }
    }

    /// <inheritdoc />
    public ValueTask<VfsResult<VolumeFacts>> SetLabelAsync(string label, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(label);
        return Run<VolumeFacts>(RamVolumeOperation.Volume, cancellationToken, () =>
        {
            if (IsReadOnly)
            {
                return VfsStatus.MediaWriteProtected;
            }

            if (label.Length > EngineLimits.MaxVolumeLabelLength)
            {
                return VfsStatus.InvalidParameter;
            }

            VolumeFacts facts = Facts with { Label = label };
            Volatile.Write(ref _facts, facts);
            LabelChanged?.Invoke(this, label);
            return facts;
        });
    }

    /// <inheritdoc />
    public ValueTask<VfsResult<DirectoryEntry>> LookupAsync(string path, OperationContext caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        return Run<DirectoryEntry>(RamVolumeOperation.Lookup, cancellationToken, () =>
        {
            lock (_gate)
            {
                VfsStatus status = Resolve(path, out RamNode? parent, out RamNode? node, out _);
                if (status != VfsStatus.Success)
                {
                    return status;
                }

                if (node is null)
                {
                    return parent is null ? VfsStatus.ObjectPathNotFound : VfsStatus.ObjectNameNotFound;
                }

                return new DirectoryEntry(node.Name, node.ToInfo());
            }
        });
    }

    /// <inheritdoc />
    public ValueTask<VfsResult<OpenResult>> OpenAsync(string path, OpenRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(request);
        return Run<OpenResult>(RamVolumeOperation.Open, cancellationToken, () =>
        {
            List<VolumeChange> changes = [];
            VfsResult<OpenResult> result;
            lock (_gate)
            {
                result = OpenCore(path, request, changes);
            }

            Report(request.Caller, changes);
            return result;
        });
    }

    /// <inheritdoc />
    public ValueTask<VfsResult> FlushAsync(CancellationToken cancellationToken) =>
        Run(RamVolumeOperation.Flush, cancellationToken, () => VfsResult.Success);

    /// <inheritdoc />
    public IDisposable SubscribeChanges(IVolumeChangeSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        var subscription = new Subscription(this, sink);
        lock (_gate)
        {
            _subscriptions.Add(subscription);
        }

        return subscription;
    }

    /// <inheritdoc />
    public ValueTask<VfsResult> OnMountedAsync(VolumeMountInfo info, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(info);
        return Run(RamVolumeOperation.Volume, cancellationToken, () =>
        {
            lock (_gate)
            {
                _mounts.Add(info);
            }

            return VfsResult.Success;
        });
    }

    /// <inheritdoc />
    public ValueTask OnUnmountedAsync(UnmountReason reason)
    {
        lock (_gate)
        {
            _unmounts.Add(reason);
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposed = true;
            _subscriptions.Clear();
        }

        return ValueTask.CompletedTask;
    }

    // ------------------------------------------------------------------ test surface: direct access and "remote" changes

    /// <summary>Tells whether something exists at a seam path.</summary>
    /// <param name="path">A seam path.</param>
    /// <returns>True when a file or folder exists there.</returns>
    public bool Exists(string path)
    {
        lock (_gate)
        {
            return Resolve(path, out _, out RamNode? node, out _) == VfsStatus.Success && node is not null;
        }
    }

    /// <summary>Returns a file's content.</summary>
    /// <param name="path">A seam path.</param>
    /// <returns>A copy of the content, or <see langword="null"/> when no file exists there.</returns>
    public byte[]? ReadAllBytes(string path)
    {
        lock (_gate)
        {
            return Resolve(path, out _, out RamNode? node, out _) == VfsStatus.Success && node is { IsDirectory: false }
                ? node.Data.AsSpan(0, (int)node.Length).ToArray()
                : null;
        }
    }

    /// <summary>Returns an item's information.</summary>
    /// <param name="path">A seam path.</param>
    /// <returns>The information, or <see langword="null"/> when nothing exists there.</returns>
    public NodeInfo? GetInfo(string path)
    {
        lock (_gate)
        {
            return Resolve(path, out _, out RamNode? node, out _) == VfsStatus.Success ? node?.ToInfo() : null;
        }
    }

    /// <summary>The stored names of a folder's children, in listing order.</summary>
    /// <param name="path">A seam path of a folder.</param>
    /// <returns>The names; empty when there is no such folder.</returns>
    public IReadOnlyList<string> ListNames(string path)
    {
        lock (_gate)
        {
            return Resolve(path, out _, out RamNode? node, out _) == VfsStatus.Success && node is { IsDirectory: true }
                ? [.. node.SortedChildren().Select(child => child.Name)]
                : [];
        }
    }

    /// <summary>
    /// Creates or replaces a file, creating missing folders, as change detection would find it after another
    /// client wrote it; the receivers learn of it.
    /// </summary>
    /// <param name="path">A seam path.</param>
    /// <param name="content">The content.</param>
    public void CreateRemoteFile(string path, byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        List<VolumeChange> changes = [];
        lock (_gate)
        {
            string[] names = SplitChecked(path);
            RamNode folder = Root;
            string current = VfsPath.Root;
            for (int i = 0; i < names.Length - 1; i++)
            {
                current = VfsPath.Combine(current, names[i]);
                RamNode? next = folder.Find(names[i]);
                if (next is null)
                {
                    next = AddChild(folder, names[i], isDirectory: true, NodeAttributes.None);
                    changes.Add(VolumeChange.Added(current, isDirectory: true));
                }
                else if (!next.IsDirectory)
                {
                    throw new InvalidOperationException($"'{current}' is a file.");
                }

                folder = next;
            }

            RamNode? file = folder.Find(names[^1]);
            if (file is { IsDirectory: true })
            {
                throw new InvalidOperationException($"'{path}' is a folder.");
            }

            if (file is null)
            {
                file = AddChild(folder, names[^1], isDirectory: false, NodeAttributes.Archive);
                changes.Add(VolumeChange.Added(file.Path, isDirectory: false));
            }
            else
            {
                changes.Add(VolumeChange.Modified(file.Path));
            }

            file.SetContent(content);
            file.Touch(Clock.GetUtcNow(), write: true);
        }

        Deliver(changes);
    }

    /// <summary>Creates a folder and its missing parents, as change detection would find them; the receivers learn of it.</summary>
    /// <param name="path">A seam path.</param>
    public void CreateRemoteFolder(string path)
    {
        List<VolumeChange> changes = [];
        lock (_gate)
        {
            RamNode folder = Root;
            string current = VfsPath.Root;
            foreach (string name in SplitChecked(path))
            {
                current = VfsPath.Combine(current, name);
                RamNode? next = folder.Find(name);
                if (next is null)
                {
                    next = AddChild(folder, name, isDirectory: true, NodeAttributes.None);
                    changes.Add(VolumeChange.Added(current, isDirectory: true));
                }
                else if (!next.IsDirectory)
                {
                    throw new InvalidOperationException($"'{current}' is a file.");
                }

                folder = next;
            }
        }

        Deliver(changes);
    }

    /// <summary>Removes an item with everything below it, as change detection would find it gone; open handles on it then see it deleted.</summary>
    /// <param name="path">A seam path.</param>
    /// <returns>True when something was removed.</returns>
    public bool DeleteRemote(string path)
    {
        VolumeChange change;
        lock (_gate)
        {
            if (Resolve(path, out _, out RamNode? node, out _) != VfsStatus.Success || node is null || node == Root)
            {
                return false;
            }

            change = VolumeChange.Removed(node.Path, node.IsDirectory);
            RemoveNode(node);
        }

        Deliver([change]);
        return true;
    }

    /// <summary>Marks a file as locked by another user (writes then fail with <see cref="VfsStatus.FileLockConflict"/>) or releases it.</summary>
    /// <param name="path">A seam path.</param>
    /// <param name="locked">True to lock.</param>
    public void SetLockedByOther(string path, bool locked)
    {
        lock (_gate)
        {
            if (Resolve(path, out _, out RamNode? node, out _) != VfsStatus.Success || node is null)
            {
                throw new InvalidOperationException($"'{path}' does not exist.");
            }

            node.LockedByOther = locked;
        }
    }

    // ------------------------------------------------------------------ internals

    internal ValueTask<VfsResult<T>> Run<T>(RamVolumeOperation operation, CancellationToken cancellationToken, Func<VfsResult<T>> body)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return new ValueTask<VfsResult<T>>(VfsResult.Fail<T>(VfsStatus.Cancelled));
        }

        TimeSpan delay = Faults.Delay;
        return delay <= TimeSpan.Zero ? new ValueTask<VfsResult<T>>(Execute(operation, body)) : DelayedAsync(delay);

        async ValueTask<VfsResult<T>> DelayedAsync(TimeSpan wait)
        {
            try
            {
                await Task.Delay(wait, Clock, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return VfsStatus.Cancelled;
            }

            return Execute(operation, body);
        }
    }

    internal ValueTask<VfsResult> Run(RamVolumeOperation operation, CancellationToken cancellationToken, Func<VfsResult> body)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return new ValueTask<VfsResult>(VfsStatus.Cancelled);
        }

        TimeSpan delay = Faults.Delay;
        return delay <= TimeSpan.Zero ? new ValueTask<VfsResult>(Execute(operation, body)) : DelayedAsync(delay);

        async ValueTask<VfsResult> DelayedAsync(TimeSpan wait)
        {
            try
            {
                await Task.Delay(wait, Clock, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return VfsStatus.Cancelled;
            }

            return Execute(operation, body);
        }
    }

    /// <summary>Resolves a seam path. Fails only for unusable paths; a missing item is a success with a <see langword="null"/> node.</summary>
    /// <param name="path">The path.</param>
    /// <param name="parent">The containing folder, or <see langword="null"/> when a folder on the way is missing or a file (and for the root).</param>
    /// <param name="node">The item, or <see langword="null"/> when it does not exist.</param>
    /// <param name="name">The last component as typed.</param>
    internal VfsStatus Resolve(string path, out RamNode? parent, out RamNode? node, out string name)
    {
        parent = null;
        node = null;
        name = string.Empty;
        VfsStatus status = CheckPath(path);
        if (status != VfsStatus.Success)
        {
            return status;
        }

        if (VfsPath.IsRoot(path))
        {
            node = Root;
            return VfsStatus.Success;
        }

        string[] names = VfsPath.Split(path);
        RamNode current = Root;
        for (int i = 0; i < names.Length - 1; i++)
        {
            RamNode? next = current.Find(names[i]);
            if (next is not { IsDirectory: true })
            {
                name = names[^1];
                return VfsStatus.Success;
            }

            current = next;
        }

        parent = current;
        name = names[^1];
        node = current.Find(name);
        return VfsStatus.Success;
    }

    internal static VfsStatus CheckPath(string path)
    {
        if (VfsPath.HasStreamSuffix(path) && VfsPath.IsWellFormed(path))
        {
            return VfsStatus.ObjectNameInvalid;
        }

        if (!VfsPath.IsWellFormed(path))
        {
            return VfsStatus.ObjectPathInvalid;
        }

        foreach (string component in VfsPath.Split(path))
        {
            VfsStatus status = CheckName(component);
            if (status != VfsStatus.Success)
            {
                return status;
            }
        }

        return VfsStatus.Success;
    }

    internal static VfsStatus CheckName(string name)
    {
        WindowsNameProblems problems = WindowsNames.Check(name);
        if (problems == WindowsNameProblems.None)
        {
            return VfsStatus.Success;
        }

        return (problems & WindowsNameProblems.TooLong) != 0 ? VfsStatus.NameTooLong : VfsStatus.ObjectNameInvalid;
    }

    internal RamNode AddChild(RamNode folder, string name, bool isDirectory, NodeAttributes attributes)
    {
        var node = new RamNode(this, name, isDirectory, ++_nextIndex, Clock.GetUtcNow())
        {
            Attributes = isDirectory ? attributes & ~NodeAttributes.Directory : attributes,
        };
        folder.Attach(node);
        folder.Touch(Clock.GetUtcNow(), write: true);
        return node;
    }

    /// <summary>Takes an item and everything below it out of the tree.</summary>
    internal void RemoveNode(RamNode node)
    {
        RamNode? parent = node.Parent;
        parent?.Detach(node);
        parent?.Touch(Clock.GetUtcNow(), write: true);
        node.MarkDeleted();
    }

    internal long UsedBytes()
    {
        lock (_gate)
        {
            return Root.TotalBytes();
        }
    }

    /// <summary>Checks that the storage has room for <paramref name="newLength"/> bytes in a file of <paramref name="oldLength"/>.</summary>
    internal VfsStatus CheckRoom(long oldLength, long newLength)
    {
        if (Options.MaxFileSize is { } max && newLength > max)
        {
            return VfsStatus.FileTooLarge;
        }

        if (Options.CapacityBytes is { } capacity && newLength > oldLength && Root.TotalBytes() + (newLength - oldLength) > capacity)
        {
            return VfsStatus.DiskQuotaExceeded;
        }

        return VfsStatus.Success;
    }

    internal void Released(RamFile handle)
    {
        _openHandles.Remove(handle);
    }

    /// <summary>Reports changes made by a caller other than Windows itself.</summary>
    internal void Report(OperationContext caller, IReadOnlyList<VolumeChange> changes)
    {
        if (caller.Origin != OperationOrigin.Kernel && changes.Count > 0)
        {
            Deliver(changes);
        }
    }

    private void Deliver(IReadOnlyList<VolumeChange> changes)
    {
        if (changes.Count == 0)
        {
            return;
        }

        Subscription[] subscriptions;
        lock (_gate)
        {
            subscriptions = [.. _subscriptions];
        }

        VolumeChange[] batch = [.. changes];
        foreach (Subscription subscription in subscriptions)
        {
            subscription.Deliver(batch);
        }
    }

    private VfsResult<OpenResult> OpenCore(string path, OpenRequest request, List<VolumeChange> changes)
    {
        if ((request.Options & CreateOptions.OpenByFileId) != 0)
        {
            return VfsStatus.NotSupported;
        }

        VfsStatus status = Resolve(path, out RamNode? parent, out RamNode? node, out string name);
        if (status != VfsStatus.Success)
        {
            return status;
        }

        bool isRoot = node == Root;
        if (node is null && parent is null)
        {
            return VfsStatus.ObjectPathNotFound;
        }

        CreateDisposition disposition = request.Disposition;
        bool wantsDirectory = request.WantsDirectory;
        bool wantsFile = (request.Options & CreateOptions.NonDirectoryFile) != 0;
        bool deleteOnClose = (request.Options & CreateOptions.DeleteOnClose) != 0;

        if (IsReadOnly && (deleteOnClose || disposition is CreateDisposition.Supersede or CreateDisposition.Create
            or CreateDisposition.Overwrite or CreateDisposition.OverwriteIf || (disposition == CreateDisposition.OpenIf && node is null)))
        {
            return VfsStatus.MediaWriteProtected;
        }

        OpenOutcome outcome;
        if (node is null)
        {
            if (disposition is CreateDisposition.Open or CreateDisposition.Overwrite)
            {
                return VfsStatus.ObjectNameNotFound;
            }

            if (wantsDirectory && disposition is CreateDisposition.Supersede or CreateDisposition.OverwriteIf)
            {
                return VfsStatus.InvalidParameter;
            }

            if (_openHandles.Count >= Options.MaxOpenHandles)
            {
                return VfsStatus.TooManyOpenedFiles;
            }

            if (!wantsDirectory)
            {
                VfsStatus room = CheckRoom(0, request.AllocationSize);
                if (room != VfsStatus.Success)
                {
                    return room == VfsStatus.DiskQuotaExceeded ? VfsStatus.DiskFull : room;
                }
            }

            node = AddChild(parent!, name, wantsDirectory, wantsDirectory ? request.Attributes : request.Attributes | NodeAttributes.Archive);
            if (!wantsDirectory)
            {
                node.Reserved = request.AllocationSize;
            }

            outcome = OpenOutcome.Created;
            changes.Add(VolumeChange.Added(node.Path, wantsDirectory));
        }
        else
        {
            if (disposition == CreateDisposition.Create || (isRoot && disposition != CreateDisposition.Open && disposition != CreateDisposition.OpenIf))
            {
                return VfsStatus.ObjectNameCollision;
            }

            if (node.IsDirectory && disposition is CreateDisposition.Supersede)
            {
                return VfsStatus.ObjectNameCollision;
            }

            if (node.IsDirectory && (wantsFile || disposition is CreateDisposition.Overwrite or CreateDisposition.OverwriteIf))
            {
                return VfsStatus.FileIsADirectory;
            }

            if (!node.IsDirectory && wantsDirectory)
            {
                return VfsStatus.NotADirectory;
            }

            if (node.DeletePending)
            {
                return VfsStatus.DeletePending;
            }

            bool replacesContent = disposition is CreateDisposition.Supersede or CreateDisposition.Overwrite or CreateDisposition.OverwriteIf;
            bool readOnlyItem = (node.Attributes & NodeAttributes.ReadOnly) != 0;
            if (readOnlyItem && !node.IsDirectory && (replacesContent || request.WantsContentWrite))
            {
                return VfsStatus.AccessDenied;
            }

            if (deleteOnClose && (readOnlyItem || isRoot))
            {
                return VfsStatus.CannotDelete;
            }

            if (node.LockedByOther && (replacesContent || request.WantsContentWrite))
            {
                return VfsStatus.FileLockConflict;
            }

            if (Options.EnforceShareModes && !ShareAccessAllows(node, request))
            {
                return VfsStatus.SharingViolation;
            }

            if (_openHandles.Count >= Options.MaxOpenHandles)
            {
                return VfsStatus.TooManyOpenedFiles;
            }

            outcome = OpenOutcome.Opened;
            if (replacesContent)
            {
                VfsStatus room = CheckRoom(node.Length, request.AllocationSize);
                if (room == VfsStatus.FileTooLarge)
                {
                    return room;
                }

                bool supersede = disposition == CreateDisposition.Supersede;
                node.Truncate(Clock.GetUtcNow(), request.Attributes, replaceAttributes: supersede);
                node.Reserved = request.AllocationSize;
                outcome = supersede ? OpenOutcome.Superseded : OpenOutcome.Overwritten;
                changes.Add(VolumeChange.Modified(node.Path));
            }
        }

        var handle = new RamFile(this, node, ++_nextHandleId, request);
        _openHandles.Add(handle);
        node.Opened(handle);
        NodeInfo info = node.ToInfo();
        return new OpenResult { File = handle, Outcome = outcome, Info = info, NormalizedPath = node.Path };
    }

    private static bool ShareAccessAllows(RamNode node, OpenRequest request)
    {
        FileShareMode wantedShare = request.ShareAccess ?? (FileShareMode.Read | FileShareMode.Write | FileShareMode.Delete);
        FileAccessRights access = request.GrantedAccess;
        bool reads = (access & FileAccessRights.AnyContentRead) != 0;
        bool writes = (access & FileAccessRights.AnyContentWrite) != 0;
        bool deletes = (access & FileAccessRights.Delete) != 0;
        foreach (RamFile other in node.ActiveHandles)
        {
            FileShareMode otherShare = other.ShareAccess;
            FileAccessRights otherAccess = other.GrantedAccess;
            if ((reads && (otherShare & FileShareMode.Read) == 0)
                || (writes && (otherShare & FileShareMode.Write) == 0)
                || (deletes && (otherShare & FileShareMode.Delete) == 0)
                || ((otherAccess & FileAccessRights.AnyContentRead) != 0 && (wantedShare & FileShareMode.Read) == 0)
                || ((otherAccess & FileAccessRights.AnyContentWrite) != 0 && (wantedShare & FileShareMode.Write) == 0)
                || ((otherAccess & FileAccessRights.Delete) != 0 && (wantedShare & FileShareMode.Delete) == 0))
            {
                return false;
            }
        }

        return true;
    }

    private VfsResult<T> Execute<T>(RamVolumeOperation operation, Func<VfsResult<T>> body)
    {
        if (IsDisposed)
        {
            return VfsStatus.VolumeDismounted;
        }

        return Faults.Take(operation) is { } failure ? failure : body();
    }

    private VfsResult Execute(RamVolumeOperation operation, Func<VfsResult> body)
    {
        if (IsDisposed)
        {
            return VfsStatus.VolumeDismounted;
        }

        return Faults.Take(operation) is { } failure ? failure : body();
    }

    private static string[] SplitChecked(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (CheckPath(path) != VfsStatus.Success || VfsPath.IsRoot(path))
        {
            throw new ArgumentException($"'{path}' is not a usable seam path of an item.", nameof(path));
        }

        return VfsPath.Split(path);
    }

    private sealed class Subscription(RamVirtualVolume owner, IVolumeChangeSink sink) : IDisposable
    {
        private readonly object _deliveryGate = new();
        private bool _disposed;

        public void Deliver(IReadOnlyList<VolumeChange> batch)
        {
            lock (_deliveryGate)
            {
                if (_disposed)
                {
                    return;
                }

                try
                {
                    sink.OnVolumeChanged(batch);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    // The contract: an exception of a receiver is caught, logged and otherwise ignored.
                    owner._logger.LogWarning(exception, "A change receiver of the RAM volume failed; the batch of {Count} changes is dropped for it.", batch.Count);
                }
            }
        }

        public void Dispose()
        {
            lock (_deliveryGate)
            {
                _disposed = true;
            }

            lock (owner._gate)
            {
                owner._subscriptions.Remove(this);
            }
        }
    }
}
