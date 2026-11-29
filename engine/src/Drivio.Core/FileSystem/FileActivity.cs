using System.Text.Json.Serialization;

namespace Drivio.Core.FileSystem;

/// <summary>What is known about a Windows process that uses a drive. Immutable.</summary>
public sealed record ProcessIdentity
{
    /// <summary>The Windows process id. Ids are reused by Windows; <see cref="StartTime"/> tells instances apart.</summary>
    public required int ProcessId { get; init; }

    /// <summary>
    /// The file name of the process image with extension (<c>notepad.exe</c>), in the spelling Windows
    /// reports; <see langword="null"/> when it could not be determined (the process already exited, or is
    /// protected).
    /// </summary>
    public string? ImageName { get; init; }

    /// <summary>The full path of the process image; <see langword="null"/> when not determined.</summary>
    public string? ImagePath { get; init; }

    /// <summary>When the process started; <see langword="null"/> when not determined.</summary>
    public DateTimeOffset? StartTime { get; init; }

    /// <summary>The Windows session the process runs in; <see langword="null"/> when not determined.</summary>
    public int? SessionId { get; init; }

    /// <summary>The id of the parent process as recorded at creation; <see langword="null"/> when not determined.</summary>
    public int? ParentProcessId { get; init; }

    /// <summary>
    /// Whether the image carries a valid, trusted publisher signature; <see langword="null"/> when not
    /// checked.
    /// </summary>
    public bool? IsSignatureTrusted { get; init; }

    /// <summary>The image name, or <c>pid N</c> when the name is unknown. For logs and lists.</summary>
    [JsonIgnore]
    public string DisplayName => ImageName ?? $"pid {ProcessId}";
}

/// <summary>
/// Turns process ids into <see cref="ProcessIdentity"/> values. Implemented by the engine with Windows
/// facilities and handed to the volume; the volume calls it when a policy or the process monitor needs to
/// know who is calling.
/// </summary>
/// <remarks>
/// Implementations cache per process id and detect id reuse by comparing start times. Both members are
/// thread-safe, never throw and return quickly (they are called while a program waits for its open).
/// </remarks>
public interface IProcessResolver
{
    /// <summary>Resolves a process id.</summary>
    /// <param name="processId">The Windows process id; 0 or a negative value yields <see langword="null"/>.</param>
    /// <returns>
    /// The identity; with a <see langword="null"/> <see cref="ProcessIdentity.ImageName"/> when the process
    /// exists but cannot be inspected; <see langword="null"/> when no such process exists (any more).
    /// </returns>
    ProcessIdentity? Resolve(int processId);

    /// <summary>
    /// Returns the chain of parent processes, nearest first, as far as it can be established with certainty
    /// (a parent whose id was reused by a younger process ends the chain).
    /// </summary>
    /// <param name="processId">The Windows process id to start from.</param>
    /// <returns>The ancestors; empty when none can be established. Never <see langword="null"/>.</returns>
    IReadOnlyList<ProcessIdentity> GetAncestors(int processId);
}

/// <summary>The kind of operation a <see cref="FileActivity"/> describes.</summary>
public enum FileOperationKind
{
    /// <summary>A name was resolved without opening (existence or attribute probe).</summary>
    Lookup = 0,

    /// <summary>An existing file or folder was opened.</summary>
    Open = 1,

    /// <summary>A file or folder was created.</summary>
    Create = 2,

    /// <summary>An existing file was opened and emptied.</summary>
    Overwrite = 3,

    /// <summary>Content was read.</summary>
    Read = 4,

    /// <summary>Content was written.</summary>
    Write = 5,

    /// <summary>A flush was requested.</summary>
    Flush = 6,

    /// <summary>Attributes or time stamps were changed.</summary>
    SetBasicInfo = 7,

    /// <summary>The length or the reservation of a file was changed.</summary>
    SetLength = 8,

    /// <summary>The item was renamed or moved; <see cref="FileActivity.TargetPath"/> holds the new path.</summary>
    Rename = 9,

    /// <summary>The item was deleted.</summary>
    Delete = 10,

    /// <summary>A folder was listed.</summary>
    ListDirectory = 11,

    /// <summary>A handle was released by the program (cleanup); may include a synchronous upload.</summary>
    Cleanup = 12,

    /// <summary>A handle was closed for good.</summary>
    Close = 13,

    /// <summary>Content was fetched from the storage on behalf of a read.</summary>
    Download = 14,

    /// <summary>Content was sent to the storage.</summary>
    Upload = 15,

    /// <summary>A request was refused by the process access policy or a behaviour rule before anything else happened.</summary>
    AccessCheck = 16,
}

/// <summary>
/// One operation of one process on one item: the unit of the process monitor.
/// </summary>
/// <remarks>
/// Raised through <see cref="IVolumeObserver.OnFileActivity"/> after the operation finished, and only while
/// <see cref="MonitoringOptions.MonitorProcessAccess"/> is on. Consecutive reads or writes of one handle
/// may be merged into one event (their bytes summed, their durations added) when they follow each other
/// within <see cref="MonitoringOptions.ProgressInterval"/>. Immutable and serialisable.
/// </remarks>
public sealed record FileActivity
{
    /// <summary>When the operation finished.</summary>
    public required DateTimeOffset Timestamp { get; init; }

    /// <summary>The drive.</summary>
    public required Guid DriveId { get; init; }

    /// <summary>What was done.</summary>
    public required FileOperationKind Operation { get; init; }

    /// <summary>The seam path of the item in stored spelling (for a rename: the path before).</summary>
    public required string Path { get; init; }

    /// <summary>The new path of a rename; otherwise <see langword="null"/>.</summary>
    public string? TargetPath { get; init; }

    /// <summary>The Windows process id of the caller; 0 when unknown or when the engine itself acted.</summary>
    public int ProcessId { get; init; }

    /// <summary>The caller's image file name (<c>winword.exe</c>); <see langword="null"/> when unknown.</summary>
    public string? ProcessName { get; init; }

    /// <summary>Who called; see <see cref="OperationOrigin"/>.</summary>
    public OperationOrigin Origin { get; init; }

    /// <summary>The handle the operation went through (<see cref="IVirtualFile.HandleId"/>); 0 for path operations.</summary>
    public long HandleId { get; init; }

    /// <summary>Bytes read, written or transferred by the operation; 0 for operations without content.</summary>
    public long Bytes { get; init; }

    /// <summary>The file position of a read or write (of the first one, for merged events); otherwise <see langword="null"/>.</summary>
    public long? Offset { get; init; }

    /// <summary>How long the operation took, from arrival at the volume to its completion.</summary>
    public TimeSpan Duration { get; init; }

    /// <summary>The outcome.</summary>
    public VfsStatus Result { get; init; }

    /// <summary>
    /// The id of the behaviour rule (<see cref="FilePolicyRule.Id"/>) that shaped or refused the operation;
    /// <see langword="null"/> when none applied.
    /// </summary>
    public string? PolicyRuleId { get; init; }
}

/// <summary>One process that has a file open, with its read and write marks.</summary>
/// <param name="ProcessId">The Windows process id.</param>
/// <param name="ProcessName">The image file name; <see langword="null"/> when unknown.</param>
/// <param name="IsReading">True when the process holds a handle that can read content.</param>
/// <param name="IsWriting">True when the process holds a handle that can write content.</param>
public sealed record FileProcessUse(int ProcessId, string? ProcessName, bool IsReading, bool IsWriting);

/// <summary>The live figures of one open file, as shown in the process monitor.</summary>
public sealed record OpenFileActivity
{
    /// <summary>The seam path in stored spelling.</summary>
    public required string Path { get; init; }

    /// <summary>The file's current size in bytes.</summary>
    public long Size { get; init; }

    /// <summary>The processes that have the file open. Never <see langword="null"/>.</summary>
    public IReadOnlyList<FileProcessUse> Processes { get; init; } = [];

    /// <summary>True when any handle can read content.</summary>
    public bool IsReading { get; init; }

    /// <summary>True when any handle can write content.</summary>
    public bool IsWriting { get; init; }

    /// <summary>The end position of the most recent read, in bytes.</summary>
    public long ReadPosition { get; init; }

    /// <summary>The end position of the most recent write, in bytes.</summary>
    public long WritePosition { get; init; }

    /// <summary>Bytes of the file that are present in the local cache.</summary>
    public long DownloadedBytes { get; init; }

    /// <summary>Current download speed for this file in bytes per second; 0 when idle.</summary>
    public long DownloadBytesPerSecond { get; init; }

    /// <summary>Bytes of the current upload already sent; 0 when no upload is running.</summary>
    public long UploadedBytes { get; init; }

    /// <summary>Current upload speed for this file in bytes per second; 0 when idle.</summary>
    public long UploadBytesPerSecond { get; init; }
}

/// <summary>How many folders one program has waiting in the background listing-refresh queue.</summary>
/// <param name="ProcessName">The image file name of the program whose folder views caused the requests; <see langword="null"/> when unknown.</param>
/// <param name="QueuedFolders">Number of waiting folders.</param>
public sealed record ListingRefreshQueueEntry(string? ProcessName, int QueuedFolders);

/// <summary>
/// A snapshot of what is going on on one drive: the data behind the process monitor and the read / write
/// indicators of the drive row. Obtained from <see cref="IVolumeMonitor.GetActivitySnapshot"/>.
/// </summary>
public sealed record DriveActivitySnapshot
{
    /// <summary>The drive.</summary>
    public required Guid DriveId { get; init; }

    /// <summary>When the snapshot was taken.</summary>
    public required DateTimeOffset Timestamp { get; init; }

    /// <summary>
    /// True when process monitoring is on for the drive. When false, <see cref="Files"/> is empty and only
    /// the drive-level figures are meaningful.
    /// </summary>
    public bool MonitoringEnabled { get; init; }

    /// <summary>True when content was read from the drive within the last second (the "R" indicator).</summary>
    public bool IsReading { get; init; }

    /// <summary>True when content was written to the drive within the last second (the "W" indicator).</summary>
    public bool IsWriting { get; init; }

    /// <summary>The open files, most recently active first. Never <see langword="null"/>.</summary>
    public IReadOnlyList<OpenFileActivity> Files { get; init; } = [];

    /// <summary>Sum of all download speeds of the drive in bytes per second.</summary>
    public long DownloadBytesPerSecond { get; init; }

    /// <summary>Sum of all upload speeds of the drive in bytes per second.</summary>
    public long UploadBytesPerSecond { get; init; }

    /// <summary>Total number of folders waiting for a background listing refresh.</summary>
    public int QueuedListingRefreshes { get; init; }

    /// <summary>The same queue broken down by the program that caused the requests, largest first. Never <see langword="null"/>.</summary>
    public IReadOnlyList<ListingRefreshQueueEntry> ListingRefreshQueue { get; init; } = [];
}
