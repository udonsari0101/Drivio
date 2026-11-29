using Drivio.Core.FileSystem;
using FspFileInfo = Fsp.Interop.FileInfo;

namespace Drivio.Mount.WinFsp.Adapter;

/// <summary>Conversions between the seam's records and the driver's structures. Pure.</summary>
internal static class FileInfoConverter
{
    private static readonly long FileTimeEpochTicks = new DateTime(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

    /// <summary>The value the driver uses for "leave the attributes unchanged".</summary>
    public const uint AttributesUnchanged = uint.MaxValue;

    /// <summary>Fills the driver's file information from a node.</summary>
    /// <param name="info">The node's information.</param>
    /// <param name="allocationUnit">The volume's allocation unit (used when the node reports a smaller allocation than its size).</param>
    /// <returns>The driver structure.</returns>
    public static FspFileInfo ToFileInfo(NodeInfo info, int allocationUnit)
    {
        ArgumentNullException.ThrowIfNull(info);

        long size = info.IsDirectory ? 0 : Math.Max(0, info.Size);
        long allocation = info.IsDirectory ? 0 : Math.Max(info.AllocationSize, 0);
        if (allocation < size)
            allocation = NodeInfo.RoundUpToAllocationUnit(size, allocationUnit);

        FspFileInfo result = default;
        result.FileAttributes = (uint)info.EffectiveAttributes;
        result.ReparseTag = 0;
        result.FileSize = (ulong)size;
        result.AllocationSize = (ulong)allocation;
        result.CreationTime = ToFileTime(info.CreationTime);
        result.LastAccessTime = ToFileTime(info.LastAccessTime);
        result.LastWriteTime = ToFileTime(info.LastWriteTime);
        result.ChangeTime = ToFileTime(info.ChangeTime);
        result.IndexNumber = info.IndexNumber;
        result.HardLinks = 0;
        return result;
    }

    /// <summary>Converts an instant to a Windows file time; instants before 1601 become 0.</summary>
    /// <param name="value">The instant.</param>
    /// <returns>100-nanosecond intervals since 1601-01-01 UTC.</returns>
    public static ulong ToFileTime(DateTimeOffset value)
    {
        long ticks = value.UtcTicks;
        return ticks <= FileTimeEpochTicks ? 0 : (ulong)(ticks - FileTimeEpochTicks);
    }

    /// <summary>
    /// Converts a time stamp of a "set basic information" request. 0 means "unchanged"; the values with
    /// the top bit set (Windows' "stop / resume updating" requests) are treated as "unchanged" too.
    /// </summary>
    /// <param name="fileTime">The driver value.</param>
    /// <returns>The instant, or <see langword="null"/> for "unchanged".</returns>
    public static DateTimeOffset? FromRequestTime(ulong fileTime)
    {
        if (fileTime == 0 || fileTime >= 0x8000_0000_0000_0000UL)
            return null;

        long ticks = (long)fileTime + FileTimeEpochTicks;
        if (ticks > DateTimeOffset.MaxValue.UtcTicks)
            return null;
        return new DateTimeOffset(ticks, TimeSpan.Zero);
    }

    /// <summary>Converts the attribute value of a "set basic information" request.</summary>
    /// <remarks>
    /// The driver sends all-ones for "unchanged" (it already turned the Windows "0 = unchanged" into that)
    /// and 0 when the program asked to clear every attribute (Windows' "normal"), which the seam spells
    /// <see cref="NodeAttributes.Normal"/>.
    /// </remarks>
    /// <param name="attributes">The driver value.</param>
    /// <returns>The attributes, or <see langword="null"/> for "unchanged".</returns>
    public static NodeAttributes? FromRequestAttributes(uint attributes) => attributes switch
    {
        AttributesUnchanged => null,
        0 => NodeAttributes.Normal,
        _ => (NodeAttributes)attributes,
    };

    /// <summary>Builds the seam's change request of a "set basic information" request.</summary>
    /// <param name="attributes">The attribute value.</param>
    /// <param name="creationTime">The creation time.</param>
    /// <param name="lastAccessTime">The last-access time.</param>
    /// <param name="lastWriteTime">The last-write time.</param>
    /// <param name="changeTime">The change time.</param>
    /// <returns>The request with the sentinels replaced by <see langword="null"/>.</returns>
    public static BasicInfo ToBasicInfo(uint attributes, ulong creationTime, ulong lastAccessTime, ulong lastWriteTime, ulong changeTime) => new()
    {
        Attributes = FromRequestAttributes(attributes),
        CreationTime = FromRequestTime(creationTime),
        LastAccessTime = FromRequestTime(lastAccessTime),
        LastWriteTime = FromRequestTime(lastWriteTime),
        ChangeTime = FromRequestTime(changeTime),
    };

    /// <summary>
    /// Translates the create options of a Windows open into the seam's <see cref="CreateOptions"/>.
    /// </summary>
    /// <remarks>
    /// <para>Every bit is passed through except <see cref="CreateOptions.OpenNoRecall"/>, which the adapter
    /// never forwards. Windows cannot tell a program that asks for "no recall" from one that merely asks for
    /// a security quality of service: the Win32 <c>CreateFile</c> flags <c>FILE_FLAG_OPEN_NO_RECALL</c> and
    /// <c>SECURITY_SQOS_PRESENT</c> are the same bit (0x00100000), and <c>CreateFile</c> turns that bit into
    /// <c>FILE_OPEN_NO_RECALL</c> for every file it opens. Every .NET <c>FileStream</c>, and every other
    /// program that protects itself against named-pipe impersonation that way, therefore arrives with the
    /// bit set although it wants the content. A volume that honours the bit (as the seam asks it to)
    /// would serve such opens from its cache only and fail every read of content that is not cached with
    /// <see cref="VfsStatus.FileNotAvailable"/> (<c>STATUS_FILE_NOT_AVAILABLE</c>, which programs see as
    /// Win32 error 32, "being used by another process").</para>
    /// <para>Programs that must not cause downloads (previews, thumbnails, scanners) are recognised by the
    /// volume's per-process policies and by the offline attribute it reports instead; callers that are not
    /// Windows programs (the engine, the Explorer integration) still pass <see cref="CreateOptions.OpenNoRecall"/>
    /// to the volume directly.</para>
    /// </remarks>
    /// <param name="createOptions">The driver's create options (the create disposition in the top byte is
    /// passed through and ignored by volumes, as the seam documents for unknown bits).</param>
    /// <returns>The seam's create options.</returns>
    public static CreateOptions ToCreateOptions(uint createOptions) =>
        (CreateOptions)createOptions & ~CreateOptions.OpenNoRecall;

    /// <summary>Translates the cleanup flags of the driver into the seam's intent.</summary>
    /// <param name="flags">The driver's flags.</param>
    /// <returns>The intent.</returns>
    public static CleanupIntent ToCleanupIntent(uint flags)
    {
        CleanupIntent intent = CleanupIntent.None;
        if ((flags & Fsp.FileSystemBase.CleanupDelete) != 0)
            intent |= CleanupIntent.Delete;
        if ((flags & Fsp.FileSystemBase.CleanupSetAllocationSize) != 0)
            intent |= CleanupIntent.SetAllocationSize;
        if ((flags & Fsp.FileSystemBase.CleanupSetArchiveBit) != 0)
            intent |= CleanupIntent.SetArchive;
        if ((flags & Fsp.FileSystemBase.CleanupSetLastAccessTime) != 0)
            intent |= CleanupIntent.SetLastAccessTime;
        if ((flags & Fsp.FileSystemBase.CleanupSetLastWriteTime) != 0)
            intent |= CleanupIntent.SetLastWriteTime;
        if ((flags & Fsp.FileSystemBase.CleanupSetChangeTime) != 0)
            intent |= CleanupIntent.SetChangeTime;
        return intent;
    }

    /// <summary>Converts a time limit to the driver's milliseconds: 0 stays 0, infinite becomes all-ones.</summary>
    /// <param name="value">The time limit.</param>
    /// <returns>Milliseconds for the driver.</returns>
    public static uint ToDriverMilliseconds(TimeSpan value)
    {
        if (value == Timeout.InfiniteTimeSpan)
            return uint.MaxValue;
        if (value <= TimeSpan.Zero)
            return 0;
        double milliseconds = Math.Ceiling(value.TotalMilliseconds);
        return milliseconds >= uint.MaxValue - 1 ? uint.MaxValue - 1 : (uint)milliseconds;
    }
}
