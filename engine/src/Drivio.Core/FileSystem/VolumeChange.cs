namespace Drivio.Core.FileSystem;

/// <summary>What happened to an item. The numeric values are identical to the Windows directory-change action codes.</summary>
public enum ChangeAction
{
    /// <summary>The item appeared (1).</summary>
    Added = 1,

    /// <summary>The item disappeared (2).</summary>
    Removed = 2,

    /// <summary>The item's content or metadata changed (3).</summary>
    Modified = 3,

    /// <summary>
    /// The item was renamed or moved; this record carries the old path (4). Always immediately followed in
    /// the same batch by the <see cref="RenamedNewName"/> record of the same item.
    /// </summary>
    RenamedOldName = 4,

    /// <summary>The item was renamed or moved; this record carries the new path (5).</summary>
    RenamedNewName = 5,
}

/// <summary>
/// Which aspects of an item changed. The numeric values are identical to the Windows directory-change
/// filter bits, so a value can be handed to the driver with a plain cast.
/// </summary>
[Flags]
public enum ChangeFilter : uint
{
    /// <summary>Unspecified.</summary>
    None = 0,

    /// <summary>A file was added, removed or renamed (0x1).</summary>
    FileName = 0x0001,

    /// <summary>A folder was added, removed or renamed (0x2).</summary>
    DirectoryName = 0x0002,

    /// <summary>Attributes changed (0x4).</summary>
    Attributes = 0x0004,

    /// <summary>The size changed (0x8).</summary>
    Size = 0x0008,

    /// <summary>The last-write time changed (0x10).</summary>
    LastWrite = 0x0010,

    /// <summary>The last-access time changed (0x20).</summary>
    LastAccess = 0x0020,

    /// <summary>The creation time changed (0x40).</summary>
    Creation = 0x0040,

    /// <summary>The security descriptor changed (0x100). Never raised; listed for completeness.</summary>
    Security = 0x0100,
}

/// <summary>
/// One change to the volume's namespace that Windows does not know about yet.
/// </summary>
/// <param name="Path">
/// The full seam path of the item in stored spelling (for <see cref="ChangeAction.RenamedOldName"/>: the
/// path before the rename). At most <see cref="EngineLimits.MaxChangeNotificationPathLength"/> UTF-16
/// units; a volume does not report changes for longer paths individually but reports the nearest ancestor
/// folder that fits as <see cref="ChangeAction.Modified"/>.
/// </param>
/// <param name="Action">What happened.</param>
/// <param name="Filter">
/// Which aspects changed. For additions, removals and renames exactly one of
/// <see cref="ChangeFilter.FileName"/> and <see cref="ChangeFilter.DirectoryName"/> is set, according to
/// the kind of the item.
/// </param>
public readonly record struct VolumeChange(string Path, ChangeAction Action, ChangeFilter Filter)
{
    /// <summary>Creates the record for a new item.</summary>
    /// <param name="path">Full seam path of the item.</param>
    /// <param name="isDirectory">Whether the item is a folder.</param>
    /// <returns>An <see cref="ChangeAction.Added"/> record.</returns>
    public static VolumeChange Added(string path, bool isDirectory) =>
        new(path, ChangeAction.Added, NameFilter(isDirectory));

    /// <summary>Creates the record for a vanished item.</summary>
    /// <param name="path">Full seam path the item had.</param>
    /// <param name="isDirectory">Whether the item was a folder.</param>
    /// <returns>A <see cref="ChangeAction.Removed"/> record.</returns>
    public static VolumeChange Removed(string path, bool isDirectory) =>
        new(path, ChangeAction.Removed, NameFilter(isDirectory));

    /// <summary>Creates the record for an item whose size, times or attributes changed.</summary>
    /// <param name="path">Full seam path of the item.</param>
    /// <param name="filter">
    /// The aspects that changed; <see cref="ChangeFilter.None"/> is replaced by size, last-write time and
    /// attributes together.
    /// </param>
    /// <returns>A <see cref="ChangeAction.Modified"/> record.</returns>
    public static VolumeChange Modified(string path, ChangeFilter filter = ChangeFilter.None) =>
        new(path, ChangeAction.Modified, filter == ChangeFilter.None
            ? ChangeFilter.Size | ChangeFilter.LastWrite | ChangeFilter.Attributes
            : filter);

    /// <summary>Creates the pair of records for a renamed or moved item, in the required order.</summary>
    /// <param name="oldPath">Full seam path before.</param>
    /// <param name="newPath">Full seam path after.</param>
    /// <param name="isDirectory">Whether the item is a folder.</param>
    /// <returns>Two records: old name, then new name.</returns>
    public static VolumeChange[] Renamed(string oldPath, string newPath, bool isDirectory) =>
    [
        new(oldPath, ChangeAction.RenamedOldName, NameFilter(isDirectory)),
        new(newPath, ChangeAction.RenamedNewName, NameFilter(isDirectory)),
    ];

    private static ChangeFilter NameFilter(bool isDirectory) =>
        isDirectory ? ChangeFilter.DirectoryName : ChangeFilter.FileName;
}

/// <summary>
/// Receives the changes a volume reports through <see cref="IVirtualVolume.SubscribeChanges"/>.
/// Implemented by the driver adapter.
/// </summary>
public interface IVolumeChangeSink
{
    /// <summary>
    /// Delivers one batch of changes, in the order they happened.
    /// </summary>
    /// <remarks>
    /// Called on an arbitrary thread, never concurrently for the same subscription, and never while the
    /// volume holds a lock that a seam call could need - the receiver may call back into the volume. The
    /// receiver must return quickly (hand the batch to the driver or queue it) and must not throw; an
    /// exception is caught, logged and otherwise ignored by the volume. A batch is never empty and the list
    /// is not modified after the call.
    /// </remarks>
    /// <param name="changes">The changes; rename pairs are adjacent.</param>
    void OnVolumeChanged(IReadOnlyList<VolumeChange> changes);
}
