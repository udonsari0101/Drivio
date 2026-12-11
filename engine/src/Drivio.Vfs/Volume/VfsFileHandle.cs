using Drivio.Core.FileSystem;
using Drivio.Vfs.Content;
using Drivio.Vfs.Metadata;
using Drivio.Vfs.Policy;

namespace Drivio.Vfs.Volume;

/// <summary>
/// One open handle. Holds what was decided at open (caller, rights, behaviour rules) and the per-handle
/// state (read pattern, listing snapshot); every operation is carried out by the volume.
/// </summary>
internal sealed class VfsFileHandle : IVirtualFile
{
    private readonly VfsVolume _volume;
    private int _disposed;
    private int _cleanedUp;

    public VfsFileHandle(VfsVolume volume, VfsNode node, long handleId, OpenRequest request, CallerInfo caller, FilePolicyDecision decision)
    {
        _volume = volume;
        Node = node;
        HandleId = handleId;
        Caller = caller;
        Opener = caller.ToContext();
        GrantedAccess = request.GrantedAccess;
        IsDirectory = node.IsDirectory;
        Decision = decision;
        CanRead = (request.GrantedAccess & FileAccessRights.AnyContentRead) != 0;
        CanWrite = !node.IsDirectory && (request.GrantedAccess & FileAccessRights.AnyContentWrite) != 0;
        CachedOnly = (request.Options & CreateOptions.OpenNoRecall) != 0;
        WriteThrough = (request.Options & CreateOptions.WriteThrough) != 0;
        RandomAccessHint = (request.Options & CreateOptions.RandomAccess) != 0;
        SequentialHint = (request.Options & CreateOptions.SequentialOnly) != 0;
        DeleteOnClose = (request.Options & CreateOptions.DeleteOnClose) != 0 && caller.Origin != OperationOrigin.Kernel;
        LastInfo = node.IsDirectory ? new NodeInfo { Attributes = NodeAttributes.Directory } : new NodeInfo();
    }

    public long HandleId { get; }

    public string Path => IsMarker ? _volume.GetMarkerPath(Node) : _volume.GetPath(Node);

    public bool IsDirectory { get; }

    public NodeInfo Info
    {
        get
        {
            if (Volatile.Read(ref _disposed) != 0)
                return LastInfo;
            LastInfo = _volume.GetHandleInfo(this);
            return LastInfo;
        }
    }

    public OperationContext Opener { get; }

    public FileAccessRights GrantedAccess { get; }

    internal VfsNode Node { get; }

    internal CallerInfo Caller { get; }

    internal FilePolicyDecision Decision { get; }

    internal bool CanRead { get; }

    internal bool CanWrite { get; }

    internal bool CachedOnly { get; }

    internal bool WriteThrough { get; }

    internal bool RandomAccessHint { get; }

    internal bool SequentialHint { get; }

    internal bool DeleteOnClose { get; }

    internal bool IsMarker { get; init; }

    /// <summary>The exported bytes fixed at this open; absent for metadata-only opens and ordinary files.</summary>
    internal NativeExportFile? NativeExport { get; set; }

    /// <summary>The information returned at this export open, unaffected by later listing changes.</summary>
    internal NodeInfo? NativeExportInfo { get; set; }

    internal NodeInfo LastInfo { get; private set; }

    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    internal bool CleanedUp => Volatile.Read(ref _cleanedUp) != 0;

    /// <summary>True once content was changed through this handle.</summary>
    internal bool Modified { get; set; }

    /// <summary>True once this handle no longer counts as a writer of its file (cleanup or close released it).</summary>
    internal bool WriterReleased { get; set; }

    /// <summary>True when the final upload of a cleanup failed and the close must try again.</summary>
    internal bool CleanupUploadFailed { get; set; }

    // Read pattern (guarded by ReadGate).
    internal Lock ReadGate { get; } = new();

    internal long LastReadEnd { get; set; } = -1;

    internal long ReadAhead { get; set; }

    internal int RepositionGeneration { get; set; }

    // Listing snapshot (guarded by ReadGate).
    internal List<DirectoryEntry>? Snapshot { get; set; }

    internal bool SnapshotFromCache { get; set; }

    // Activity accumulation for the process monitor (guarded by ReadGate).
    internal PendingActivity? Accumulated { get; set; }

    public ValueTask<VfsResult<NodeInfo>> GetInfoAsync(CancellationToken cancellationToken) =>
        Guard() is { } status ? Failed<NodeInfo>(status) : _volume.GetInfoAsync(this, cancellationToken);

    public ValueTask<VfsResult<int>> ReadAsync(Memory<byte> buffer, long offset, CancellationToken cancellationToken) =>
        Guard() is { } status ? Failed<int>(status) : _volume.ReadAsync(this, buffer, offset, cancellationToken);

    public ValueTask<VfsResult<WriteResult>> WriteAsync(ReadOnlyMemory<byte> data, long offset, WriteMode mode, CancellationToken cancellationToken) =>
        Guard() is { } status ? Failed<WriteResult>(status) : _volume.WriteAsync(this, data, offset, mode, cancellationToken);

    public ValueTask<VfsResult<NodeInfo>> OverwriteAsync(NodeAttributes attributes, bool replaceAttributes, long allocationSize, CancellationToken cancellationToken) =>
        Guard() is { } status ? Failed<NodeInfo>(status) : _volume.OverwriteAsync(this, attributes, replaceAttributes, allocationSize, cancellationToken);

    public ValueTask<VfsResult<NodeInfo>> SetLengthAsync(long length, CancellationToken cancellationToken) =>
        Guard() is { } status ? Failed<NodeInfo>(status) : _volume.SetLengthAsync(this, length, allocationOnly: false, cancellationToken);

    public ValueTask<VfsResult<NodeInfo>> SetAllocationSizeAsync(long allocationSize, CancellationToken cancellationToken) =>
        Guard() is { } status ? Failed<NodeInfo>(status) : _volume.SetLengthAsync(this, allocationSize, allocationOnly: true, cancellationToken);

    public ValueTask<VfsResult<NodeInfo>> SetBasicInfoAsync(BasicInfo info, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(info);
        return Guard() is { } status ? Failed<NodeInfo>(status) : _volume.SetBasicInfoAsync(this, info, cancellationToken);
    }

    public ValueTask<VfsResult<NodeInfo>> FlushAsync(CancellationToken cancellationToken) =>
        Guard() is { } status ? Failed<NodeInfo>(status) : _volume.FlushHandleAsync(this, cancellationToken);

    public ValueTask<VfsResult<NodeInfo>> FlushClosingDescriptorAsync(CancellationToken cancellationToken) =>
        Guard() is { } status ? Failed<NodeInfo>(status) : _volume.FlushHandleAsync(this, cancellationToken, closingDescriptor: true);

    public ValueTask<VfsResult<NodeInfo>> SyncAsync(CancellationToken cancellationToken) =>
        Guard() is { } status ? Failed<NodeInfo>(status) : _volume.FlushHandleAsync(this, cancellationToken, syncToStorage: true);

    public ValueTask<VfsResult> CanDeleteAsync(CancellationToken cancellationToken) =>
        Guard() is { } status ? ValueTask.FromResult<VfsResult>(status) : _volume.CanDeleteAsync(this, cancellationToken);

    public ValueTask<VfsResult> SetDeleteOnCleanupAsync(bool deleteOnCleanup, CancellationToken cancellationToken) =>
        Guard() is { } status ? ValueTask.FromResult<VfsResult>(status) : _volume.SetDeleteOnCleanupAsync(this, deleteOnCleanup, cancellationToken);

    public ValueTask<VfsResult> RenameAsync(string newPath, bool replaceIfExists, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(newPath);
        return Guard() is { } status ? ValueTask.FromResult<VfsResult>(status) : _volume.RenameAsync(this, newPath, replaceIfExists, cancellationToken);
    }

    public ValueTask<VfsResult<DirectoryPage>> ReadDirectoryAsync(DirectoryQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return Guard() is { } status ? Failed<DirectoryPage>(status) : _volume.ReadDirectoryAsync(this, query, cancellationToken);
    }

    public ValueTask<VfsResult<DirectoryEntry>> GetChildAsync(string name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(name);
        return Guard() is { } status ? Failed<DirectoryEntry>(status) : _volume.GetChildAsync(this, name, cancellationToken);
    }

    public ValueTask<VfsResult> CleanupAsync(CleanupIntent intent, CancellationToken cancellationToken)
    {
        if (Guard() is { } status)
            return ValueTask.FromResult<VfsResult>(status);
        if (Interlocked.Exchange(ref _cleanedUp, 1) != 0)
            return ValueTask.FromResult(VfsResult.Success);
        return _volume.CleanupAsync(this, intent, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try
        {
            LastInfo = _volume.GetHandleInfo(this);
        }
        catch (Exception)
        {
            // The last values stay; closing never throws.
        }

        await _volume.CloseAsync(this).ConfigureAwait(false);
    }

    private VfsStatus? Guard()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return VfsStatus.FileClosed;
        if (_volume.IsDisposed)
            return VfsStatus.VolumeDismounted;
        return null;
    }

    private static ValueTask<VfsResult<T>> Failed<T>(VfsStatus status) => ValueTask.FromResult<VfsResult<T>>(status);
}

/// <summary>Reads or writes of one handle merged into one process-monitor event.</summary>
internal sealed class PendingActivity
{
    public required FileOperationKind Operation { get; init; }

    public required string Path { get; init; }

    public long Offset { get; init; }

    public long Bytes { get; set; }

    public TimeSpan Duration { get; set; }

    public long FirstTimestamp { get; init; }

    public VfsStatus Result { get; set; }
}
