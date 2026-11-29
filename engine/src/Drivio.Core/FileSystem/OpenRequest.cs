namespace Drivio.Core.FileSystem;

/// <summary>
/// What to do depending on whether the item already exists. The numeric values are identical to the
/// Windows create-disposition constants.
/// </summary>
/// <remarks>
/// A volume implements all six. The WinFsp adapter itself only ever sends <see cref="Open"/> and
/// <see cref="Create"/>: the driver resolves the other dispositions in the kernel and expresses
/// "replace the content of an existing file" as an <see cref="Open"/> followed by
/// <see cref="IVirtualFile.OverwriteAsync"/>. Other callers (tests, the engine, the Explorer integration)
/// may use any member.
/// </remarks>
public enum CreateDisposition
{
    /// <summary>
    /// Replace the item if it exists, create it otherwise (0). An existing file is emptied and gets the
    /// requested attributes only. Refused for folders with <see cref="VfsStatus.ObjectNameCollision"/> when one exists.
    /// </summary>
    Supersede = 0,

    /// <summary>
    /// Open the existing item (1). Fails with <see cref="VfsStatus.ObjectNameNotFound"/> or
    /// <see cref="VfsStatus.ObjectPathNotFound"/> when it does not exist.
    /// </summary>
    Open = 1,

    /// <summary>
    /// Create a new item (2). Fails with <see cref="VfsStatus.ObjectNameCollision"/> when the name exists
    /// (compared with the volume's case rule).
    /// </summary>
    Create = 2,

    /// <summary>Open the item if it exists, create it otherwise (3).</summary>
    OpenIf = 3,

    /// <summary>
    /// Open the existing file and empty it (4). Fails like <see cref="Open"/> when it does not exist. The
    /// requested attributes are merged into the existing ones.
    /// </summary>
    Overwrite = 4,

    /// <summary>Like <see cref="Overwrite"/> if the file exists, like <see cref="Create"/> otherwise (5).</summary>
    OverwriteIf = 5,
}

/// <summary>
/// The access rights a program asked for and Windows granted. The numeric values are identical to the
/// Windows file access mask bits.
/// </summary>
/// <remarks>
/// The volume uses the rights to decide whether a handle can read or write content (which drives
/// downloads, write staging and the upload at cleanup) and for the per-process access policy. Windows has
/// already checked the rights against the volume's security descriptor.
/// </remarks>
[Flags]
public enum FileAccessRights : uint
{
    /// <summary>No right (a handle used only to query existence or to synchronise).</summary>
    None = 0,

    /// <summary>Read file content, or list a folder (0x1).</summary>
    ReadData = 0x0000_0001,

    /// <summary>Write file content anywhere, or create a file in a folder (0x2).</summary>
    WriteData = 0x0000_0002,

    /// <summary>Append to a file, or create a sub-folder in a folder (0x4).</summary>
    AppendData = 0x0000_0004,

    /// <summary>Read extended attributes (0x8). Granted but meaningless: the volume has none.</summary>
    ReadExtendedAttributes = 0x0000_0008,

    /// <summary>Write extended attributes (0x10). Granted but meaningless: the volume has none.</summary>
    WriteExtendedAttributes = 0x0000_0010,

    /// <summary>Execute a file, or traverse a folder (0x20). Execution reads content.</summary>
    Execute = 0x0000_0020,

    /// <summary>Delete children of a folder (0x40).</summary>
    DeleteChild = 0x0000_0040,

    /// <summary>Read attributes and time stamps (0x80).</summary>
    ReadAttributes = 0x0000_0080,

    /// <summary>Change attributes and time stamps (0x100).</summary>
    WriteAttributes = 0x0000_0100,

    /// <summary>Delete or rename the item (0x10000).</summary>
    Delete = 0x0001_0000,

    /// <summary>Read the security descriptor (0x20000).</summary>
    ReadControl = 0x0002_0000,

    /// <summary>Change the access control list (0x40000). Granted but every such change is refused.</summary>
    WriteDac = 0x0004_0000,

    /// <summary>Change the owner (0x80000). Granted but every such change is refused.</summary>
    WriteOwner = 0x0008_0000,

    /// <summary>Wait on the handle (0x100000).</summary>
    Synchronize = 0x0010_0000,

    /// <summary>The rights that read content: <see cref="ReadData"/> and <see cref="Execute"/>.</summary>
    AnyContentRead = ReadData | Execute,

    /// <summary>The rights that change content: <see cref="WriteData"/> and <see cref="AppendData"/>.</summary>
    AnyContentWrite = WriteData | AppendData,
}

/// <summary>
/// Which other opens the caller tolerates while its handle exists. The numeric values are identical to the
/// Windows share-access bits.
/// </summary>
[Flags]
public enum FileShareMode : uint
{
    /// <summary>Exclusive: no other open may read, write or delete.</summary>
    None = 0,

    /// <summary>Others may open the item for reading (0x1).</summary>
    Read = 0x1,

    /// <summary>Others may open the item for writing (0x2).</summary>
    Write = 0x2,

    /// <summary>Others may delete or rename the item (0x4).</summary>
    Delete = 0x4,
}

/// <summary>
/// The Windows create options of an open request. The numeric values are identical to the Windows
/// constants; bits not listed here are passed through unchanged and must be ignored by a volume.
/// </summary>
[Flags]
public enum CreateOptions : uint
{
    /// <summary>No option.</summary>
    None = 0,

    /// <summary>The item must be, or is to be created as, a folder (0x1).</summary>
    DirectoryFile = 0x0000_0001,

    /// <summary>Writes must reach stable storage before they complete (0x2). The volume treats it as "flush staging after every write".</summary>
    WriteThrough = 0x0000_0002,

    /// <summary>The caller promises to access the file front to back (0x4). A read-ahead hint.</summary>
    SequentialOnly = 0x0000_0004,

    /// <summary>The caller bypasses the Windows cache (0x8). No effect on the volume.</summary>
    NoIntermediateBuffering = 0x0000_0008,

    /// <summary>The item must not be a folder (0x40).</summary>
    NonDirectoryFile = 0x0000_0040,

    /// <summary>The caller does not understand extended attributes (0x200). No effect.</summary>
    NoExtendedAttributeKnowledge = 0x0000_0200,

    /// <summary>The caller will access the file at random positions (0x800). Disables read-ahead growth.</summary>
    RandomAccess = 0x0000_0800,

    /// <summary>
    /// Delete the item when the last handle is closed (0x1000). Windows turns this into a cleanup with
    /// <see cref="CleanupIntent.Delete"/>; a volume called by another kind of caller honours it itself.
    /// </summary>
    DeleteOnClose = 0x0000_1000,

    /// <summary>The path is a file identifier, not a name (0x2000). Not supported: <see cref="VfsStatus.NotSupported"/>.</summary>
    OpenByFileId = 0x0000_2000,

    /// <summary>The open is made by a backup or restore tool (0x4000). No effect.</summary>
    OpenForBackupIntent = 0x0000_4000,

    /// <summary>Do not compress (0x8000). No effect.</summary>
    NoCompression = 0x0000_8000,

    /// <summary>Open the reparse point itself rather than its target (0x200000). No effect while the volume has no reparse points.</summary>
    OpenReparsePoint = 0x0020_0000,

    /// <summary>
    /// Do not fetch content from remote storage because of this open (0x400000). The volume serves such a
    /// handle from the local cache only and fails reads of content that is not cached with
    /// <see cref="VfsStatus.FileNotAvailable"/>.
    /// </summary>
    /// <remarks>
    /// The driver adapter never forwards the Windows flag FILE_OPEN_NO_RECALL: Windows sets that bit for every
    /// open that asks for a security quality of service (SECURITY_SQOS_PRESENT), which includes every .NET
    /// <c>FileStream</c>, so it is no evidence that a program wants cached content only. Only callers that are
    /// not Windows programs - the engine itself and the file-manager integration - set this option, through
    /// the file-system seam.
    /// </remarks>
    OpenNoRecall = 0x0040_0000,
}

/// <summary>Who is calling the volume. Decides which behaviour rules and notifications apply.</summary>
public enum OperationOrigin
{
    /// <summary>
    /// A Windows program, through the kernel driver and the adapter. Per-process policies apply; changes
    /// made by such calls are already known to Windows and are not echoed as <see cref="VolumeChange"/>.
    /// </summary>
    Kernel = 0,

    /// <summary>
    /// The engine itself (maintenance, the tools flyout, recovery of staged uploads). No per-process policy
    /// applies; resulting changes are reported as <see cref="VolumeChange"/> so that Windows learns of them.
    /// </summary>
    Engine = 1,

    /// <summary>
    /// The Explorer integration acting for the user (quick copy, move, delete, trash, version commands).
    /// The access policy is evaluated for the process given in <see cref="OperationContext.ProcessId"/>
    /// (normally the file manager); resulting changes are reported as <see cref="VolumeChange"/>.
    /// </summary>
    ShellIntegration = 2,
}

/// <summary>The caller of a seam operation that is not bound to an already open handle.</summary>
/// <remarks>
/// The driver knows the calling process only while it serves a create or open (and a rename); the adapter
/// captures it there. Handle operations inherit the context of the open that produced the handle
/// (<see cref="IVirtualFile.Opener"/>).
/// </remarks>
public readonly record struct OperationContext
{
    /// <summary>
    /// Windows process id of the caller; 0 when unknown (kernel-internal requests, or the process could not
    /// be determined).
    /// </summary>
    public int ProcessId { get; init; }

    /// <summary>Who is calling; defaults to <see cref="OperationOrigin.Kernel"/>.</summary>
    public OperationOrigin Origin { get; init; }

    /// <summary>
    /// The identity of the calling process when the caller already resolved it; <see langword="null"/>
    /// otherwise, in which case the volume resolves <see cref="ProcessId"/> through its
    /// <see cref="IProcessResolver"/> if it needs the identity (policies, monitoring).
    /// </summary>
    public ProcessIdentity? Process { get; init; }

    /// <summary>The context of a call made by the engine itself.</summary>
    public static OperationContext Engine => new() { Origin = OperationOrigin.Engine };

    /// <summary>Creates the context of a Windows program calling through the driver.</summary>
    /// <param name="processId">Windows process id; 0 when unknown.</param>
    /// <returns>A context with <see cref="OperationOrigin.Kernel"/>.</returns>
    public static OperationContext FromProcess(int processId) => new() { ProcessId = processId };
}

/// <summary>
/// One request to open or create a file or folder, as it arrives from Windows.
/// </summary>
/// <remarks>
/// <para>Immutable. Only <see cref="Disposition"/> and <see cref="GrantedAccess"/> are always meaningful;
/// every other member has a neutral default that a volume must accept.</para>
/// <para>Two things Windows can attach to a create are deliberately absent: a security descriptor for the
/// new item and extended attributes. The volume stores neither, so the adapter drops them; the new item
/// gets the mount's fixed security descriptor like every other item.</para>
/// </remarks>
public sealed record OpenRequest
{
    /// <summary>What to do when the item exists or does not exist.</summary>
    public required CreateDisposition Disposition { get; init; }

    /// <summary>
    /// The rights the handle will have. Windows has already reduced the caller's wish to what the security
    /// descriptor allows.
    /// </summary>
    public required FileAccessRights GrantedAccess { get; init; }

    /// <summary>
    /// The share mode of the request, or <see langword="null"/> when the adapter cannot learn it (the
    /// public driver interface does not pass it). Share-mode conflicts between Windows handles are enforced
    /// by the driver in the kernel either way; a volume uses the value only as a hint (for example to
    /// recognise an editor that opens its document exclusively).
    /// </summary>
    public FileShareMode? ShareAccess { get; init; }

    /// <summary>The create options; see <see cref="CreateOptions"/>.</summary>
    public CreateOptions Options { get; init; }

    /// <summary>
    /// Attributes for a newly created item, and for <see cref="CreateDisposition.Supersede"/> /
    /// <see cref="CreateDisposition.Overwrite"/> the attributes to apply. Ignored when an existing item is
    /// merely opened. <see cref="NodeAttributes.Directory"/> is implied by
    /// <see cref="CreateOptions.DirectoryFile"/>, not by this value.
    /// </summary>
    public NodeAttributes Attributes { get; init; }

    /// <summary>
    /// Bytes the caller intends to write to a new or overwritten file; 0 when not stated. A hint: the
    /// volume may reserve cache space and fails early with <see cref="VfsStatus.DiskFull"/> when the cache
    /// disk can never hold that much, or with <see cref="VfsStatus.FileTooLarge"/> when the storage's
    /// size limit is exceeded. It does not change <see cref="NodeInfo.Size"/>.
    /// </summary>
    public long AllocationSize { get; init; }

    /// <summary>Who is opening; see <see cref="OperationContext"/>.</summary>
    public OperationContext Caller { get; init; }

    /// <summary>Shortcut for <see cref="OperationContext.ProcessId"/> of <see cref="Caller"/>.</summary>
    public int OpenerProcessId => Caller.ProcessId;

    /// <summary>True when the request asks for a folder (<see cref="CreateOptions.DirectoryFile"/>).</summary>
    public bool WantsDirectory => (Options & CreateOptions.DirectoryFile) != 0;

    /// <summary>True when the handle will be able to read content.</summary>
    public bool WantsContentRead => (GrantedAccess & FileAccessRights.AnyContentRead) != 0;

    /// <summary>True when the handle will be able to change content.</summary>
    public bool WantsContentWrite => (GrantedAccess & FileAccessRights.AnyContentWrite) != 0;
}

/// <summary>What an open request did. The numeric values are identical to the Windows "information" values of a create.</summary>
public enum OpenOutcome
{
    /// <summary>An existing file was replaced by a new one (0).</summary>
    Superseded = 0,

    /// <summary>An existing item was opened (1).</summary>
    Opened = 1,

    /// <summary>A new item was created (2).</summary>
    Created = 2,

    /// <summary>An existing file was opened and emptied (3).</summary>
    Overwritten = 3,
}

/// <summary>The successful answer to an <see cref="OpenRequest"/>.</summary>
public sealed record OpenResult
{
    /// <summary>
    /// The open handle. The receiver owns it and must close it with
    /// <see cref="IAsyncDisposable.DisposeAsync"/> exactly once, after a final
    /// <see cref="IVirtualFile.CleanupAsync"/>.
    /// </summary>
    public required IVirtualFile File { get; init; }

    /// <summary>What happened; see <see cref="OpenOutcome"/>.</summary>
    public required OpenOutcome Outcome { get; init; }

    /// <summary>
    /// The item's information at the moment the open completed (for a created or overwritten file: after
    /// creation or truncation). Equal to <see cref="IVirtualFile.Info"/> sampled at that moment.
    /// </summary>
    public required NodeInfo Info { get; init; }

    /// <summary>
    /// The full seam path of the item in its stored spelling (every component as stored, not as typed).
    /// The adapter reports it to Windows so that the volume is case-preserving. Equal to
    /// <see cref="IVirtualFile.Path"/> at that moment.
    /// </summary>
    public required string NormalizedPath { get; init; }
}
