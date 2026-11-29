using Drivio.Core.FileSystem;

namespace Drivio.Mount.WinFsp.Adapter;

/// <summary>
/// The adapter's state of one open: the volume's handle, the opener, and the listing of a folder handle.
/// This object is what the driver hands back as "file descriptor" with every request on the open.
/// </summary>
internal sealed class OpenDescriptor
{
    private readonly object _listingGate = new();
    private int _closed;
    private int _cleanedUp;
    private Task<VfsResult<IReadOnlyList<DirectoryEntry>>>? _listingLoad;

    /// <summary>Creates the descriptor of a successful open.</summary>
    /// <param name="file">The volume's handle.</param>
    /// <param name="processId">The process that opened it; 0 when unknown.</param>
    /// <param name="isRoot">True for the root folder (no dot entries in its listing).</param>
    public OpenDescriptor(IVirtualFile file, int processId, bool isRoot)
    {
        File = file;
        ProcessId = processId;
        IsRoot = isRoot;
        Number = file.HandleId;
    }

    /// <summary>The descriptor number (the volume's handle id): positive and unique for the life of the volume.</summary>
    public long Number { get; }

    /// <summary>The volume's handle.</summary>
    public IVirtualFile File { get; }

    /// <summary>The process captured at create / open.</summary>
    public int ProcessId { get; }

    /// <summary>True for a handle on the root folder.</summary>
    public bool IsRoot { get; }

    /// <summary>True after the driver closed the descriptor.</summary>
    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    /// <summary>True after the cleanup of the descriptor ran.</summary>
    public bool IsCleanedUp => Volatile.Read(ref _cleanedUp) != 0;

    /// <summary>The driver's directory buffer of a folder handle in buffered mode; created on first use.</summary>
    public Fsp.FileSystemBase.DirectoryBuffer? DirectoryBuffer { get; private set; }

    /// <summary>The complete listing (with dot entries) served from the directory buffer, once loaded.</summary>
    public IReadOnlyList<DirectoryEntry>? Listing { get; set; }

    /// <summary>The entries the next enumeration of the driver's base loop hands out.</summary>
    public IReadOnlyList<DirectoryEntry>? PreparedEntries { get; set; }

    /// <summary>The listing whose entries the directory buffer currently holds.</summary>
    public IReadOnlyList<DirectoryEntry>? BufferedListing { get; set; }

    /// <summary>Drops the directory buffer so that the next fill starts from an empty one. Call under <see cref="ListingGate"/>.</summary>
    public void ResetDirectoryBuffer()
    {
        DirectoryBuffer?.Dispose();
        DirectoryBuffer = null;
        BufferedListing = null;
    }

    /// <summary>Serialises the synchronous fill steps of directory queries on this handle.</summary>
    public object ListingGate => _listingGate;

    /// <summary>Marks the descriptor as cleaned up.</summary>
    /// <returns><see langword="true"/> the first time.</returns>
    public bool MarkCleanedUp() => Interlocked.Exchange(ref _cleanedUp, 1) == 0;

    /// <summary>Marks the descriptor as closed and releases its directory buffer.</summary>
    /// <returns><see langword="true"/> the first time.</returns>
    public bool MarkClosed()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return false;

        lock (_listingGate)
        {
            DirectoryBuffer?.Dispose();
            DirectoryBuffer = null;
            Listing = null;
            PreparedEntries = null;
            _listingLoad = null;
        }

        return true;
    }

    /// <summary>Returns the directory buffer of the handle, creating it when needed. Call under <see cref="ListingGate"/>.</summary>
    /// <returns>The buffer.</returns>
    public Fsp.FileSystemBase.DirectoryBuffer GetOrCreateDirectoryBuffer() => DirectoryBuffer ??= new Fsp.FileSystemBase.DirectoryBuffer();

    /// <summary>
    /// Returns the running or completed load of the complete listing, starting one when <paramref name="restart"/>
    /// is set or none exists. Shared by concurrent queries on the same handle.
    /// </summary>
    /// <param name="restart">True when the driver restarts the scan.</param>
    /// <param name="start">Starts a new load.</param>
    /// <returns>The load.</returns>
    public Task<VfsResult<IReadOnlyList<DirectoryEntry>>> GetListingLoad(bool restart, Func<Task<VfsResult<IReadOnlyList<DirectoryEntry>>>> start)
    {
        lock (_listingGate)
        {
            if (restart || _listingLoad is null || (_listingLoad.IsCompleted && !_listingLoad.Result.IsSuccess))
                _listingLoad = start();
            return _listingLoad;
        }
    }
}
