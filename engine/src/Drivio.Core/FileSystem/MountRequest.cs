using System.Diagnostics.CodeAnalysis;

namespace Drivio.Core.FileSystem;

/// <summary>Where in the Windows namespace a volume is attached.</summary>
public enum MountTargetKind
{
    /// <summary>A drive letter (<c>R:</c>).</summary>
    DriveLetter = 0,

    /// <summary>An empty folder on a local disk; the volume's root appears as the content of that folder.</summary>
    Folder = 1,
}

/// <summary>In which direction free drive letters are tried when the letter is chosen automatically.</summary>
public enum DriveLetterSearchOrder
{
    /// <summary>From Z downwards (the default: the highest free letter).</summary>
    Descending = 0,

    /// <summary>From A upwards (the lowest free letter that is not excluded).</summary>
    Ascending = 1,
}

/// <summary>How the volume presents itself to Windows.</summary>
public enum MountAppearance
{
    /// <summary>
    /// A network drive: the volume has a UNC name (<see cref="MountOptions.UncPrefix"/>), appears under
    /// network locations and is reported with the "remote" drive type.
    /// </summary>
    NetworkDrive = 0,

    /// <summary>
    /// A local disk: no UNC name, appears under devices and drives and is reported with the "fixed" drive
    /// type. Some programs only work with this appearance.
    /// </summary>
    LocalDisk = 1,
}

/// <summary>Who can see the mount.</summary>
public enum MountScope
{
    /// <summary>
    /// Only the Windows user who owns the drive, in that user's own logon sessions. Services, other accounts
    /// and tasks that run without the user being signed in do not see it.
    /// </summary>
    Private = 0,

    /// <summary>
    /// Every account, every session and every service of the machine; the drive can be shared on the local
    /// network with the ordinary Windows sharing and can be mounted before anybody signs in.
    /// </summary>
    Public = 1,
}

/// <summary>The technique behind a <see cref="MountAppearance.LocalDisk"/> mount.</summary>
public enum LocalDiskVariant
{
    /// <summary>The volume device of the file-system driver, attached directly. The default.</summary>
    Standard = 0,

    /// <summary>
    /// A disk device announced through the plug-and-play manager, for programs that insist on a disk that
    /// Windows' device tree knows. Reserved: a mounter that cannot do it reports
    /// <see cref="MountAvailability.NotImplemented"/> for it.
    /// </summary>
    PlugAndPlay = 1,
}

/// <summary>How the volume's letter-case rule is advertised to Windows.</summary>
public enum CaseSensitivity
{
    /// <summary>Advertise what the volume declares (<see cref="VolumeFacts.CaseSensitiveSearch"/>). The default.</summary>
    FromVolume = 0,

    /// <summary>
    /// Require a volume whose lookups ignore case. A mount of a case-sensitive volume is refused with
    /// <see cref="MountErrorKind.InvalidOptions"/> - the rule is a property of the volume and cannot be
    /// changed by the mount.
    /// </summary>
    Insensitive = 1,

    /// <summary>Require a case-sensitive volume; refused in the same way for a volume that ignores case.</summary>
    Sensitive = 2,
}

/// <summary>
/// One combination of mount target, appearance and scope; the unit in which a mounter states what it can
/// do (<see cref="MounterCapabilities"/>).
/// </summary>
/// <param name="Target">Letter or folder.</param>
/// <param name="Appearance">Network drive or local disk.</param>
/// <param name="Scope">Private or public.</param>
public readonly record struct MountKind(MountTargetKind Target, MountAppearance Appearance, MountScope Scope)
{
    /// <summary>
    /// All eight combinations, in a fixed order (target, then appearance, then scope, each in enum order).
    /// The list is immutable.
    /// </summary>
    public static IReadOnlyList<MountKind> All { get; } = Array.AsReadOnly(new[]
    {
        new MountKind(MountTargetKind.DriveLetter, MountAppearance.NetworkDrive, MountScope.Private),
        new MountKind(MountTargetKind.DriveLetter, MountAppearance.NetworkDrive, MountScope.Public),
        new MountKind(MountTargetKind.DriveLetter, MountAppearance.LocalDisk, MountScope.Private),
        new MountKind(MountTargetKind.DriveLetter, MountAppearance.LocalDisk, MountScope.Public),
        new MountKind(MountTargetKind.Folder, MountAppearance.NetworkDrive, MountScope.Private),
        new MountKind(MountTargetKind.Folder, MountAppearance.NetworkDrive, MountScope.Public),
        new MountKind(MountTargetKind.Folder, MountAppearance.LocalDisk, MountScope.Private),
        new MountKind(MountTargetKind.Folder, MountAppearance.LocalDisk, MountScope.Public),
    });
}

/// <summary>The requested mount point: a specific drive letter, "any free letter", or a folder.</summary>
public sealed record MountTarget
{
    /// <summary>Letter or folder.</summary>
    public MountTargetKind Kind { get; init; }

    /// <summary>
    /// For <see cref="MountTargetKind.DriveLetter"/>: the letter, <c>'A'</c> to <c>'Z'</c> (upper case), or
    /// <see langword="null"/> to let the mounter choose a free one (see <see cref="AutoLetterOrder"/> and
    /// <see cref="AutoLetterExclusions"/>). Ignored for folder mounts.
    /// </summary>
    public char? Letter { get; init; }

    /// <summary>
    /// For <see cref="MountTargetKind.Folder"/>: the absolute path of the folder on a local disk
    /// (<c>C:\Mounts\Photos</c>), without a trailing backslash. The folder must be empty, or must not exist
    /// while its parent does; the mounter creates what is missing and removes at unmount what it created.
    /// Ignored for letter mounts.
    /// </summary>
    public string? FolderPath { get; init; }

    /// <summary>Search direction for an automatic letter. Default: <see cref="DriveLetterSearchOrder.Descending"/>.</summary>
    public DriveLetterSearchOrder AutoLetterOrder { get; init; } = DriveLetterSearchOrder.Descending;

    /// <summary>
    /// Letters never chosen automatically, as a string of upper-case letters. Default <c>"ABC"</c>. A
    /// letter requested explicitly through <see cref="Letter"/> is not affected.
    /// </summary>
    public string AutoLetterExclusions { get; init; } = "ABC";

    /// <summary>Creates a target for a specific drive letter.</summary>
    /// <param name="letter">The letter in either case; stored in upper case. Validity is checked by <see cref="MountRequestValidator"/>.</param>
    /// <returns>A letter target.</returns>
    public static MountTarget ForLetter(char letter) =>
        new() { Kind = MountTargetKind.DriveLetter, Letter = char.ToUpperInvariant(letter) };

    /// <summary>Creates a target that lets the mounter pick a free drive letter.</summary>
    /// <param name="order">Search direction.</param>
    /// <returns>A letter target without a letter.</returns>
    public static MountTarget ForAnyLetter(DriveLetterSearchOrder order = DriveLetterSearchOrder.Descending) =>
        new() { Kind = MountTargetKind.DriveLetter, AutoLetterOrder = order };

    /// <summary>Creates a folder target.</summary>
    /// <param name="folderPath">Absolute local path; must not be <see langword="null"/>. Trailing backslashes are removed (a drive root keeps its backslash).</param>
    /// <returns>A folder target.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="folderPath"/> is <see langword="null"/>.</exception>
    public static MountTarget ForFolder(string folderPath)
    {
        ArgumentNullException.ThrowIfNull(folderPath);
        string trimmed = folderPath.Length > 3 ? folderPath.TrimEnd('\\') : folderPath;
        return new MountTarget { Kind = MountTargetKind.Folder, FolderPath = trimmed };
    }
}

/// <summary>
/// The UNC name of a network-drive mount: <c>\\Server\Share</c>. Programs can reach the volume through this
/// name as well as through the drive letter.
/// </summary>
/// <remarks>
/// Both parts are single name components: not empty, no backslash or slash, no character that is illegal in
/// a Windows name (<see cref="WindowsNames.IsIllegalCharacter"/>), no leading or trailing space. Together,
/// in the form <c>\Server\Share</c>, they are at most <see cref="EngineLimits.MaxUncPrefixLength"/> UTF-16
/// units long. Two mounted volumes cannot share a prefix (compared ignoring case). The server part does not
/// name a real machine; nothing is resolved or contacted.
/// </remarks>
public sealed record UncPrefix
{
    /// <summary>The server part, without backslashes.</summary>
    public required string Server { get; init; }

    /// <summary>The share part, without backslashes.</summary>
    public required string Share { get; init; }

    /// <summary>True when both parts and their combined length satisfy the rules in the type remarks.</summary>
    public bool IsValid =>
        IsValidComponent(Server) && IsValidComponent(Share)
        && Server.Length + Share.Length + 2 <= EngineLimits.MaxUncPrefixLength;

    /// <summary>Returns the driver form with one leading backslash.</summary>
    /// <returns><c>\Server\Share</c>.</returns>
    public string ToPrefixString() => $@"\{Server}\{Share}";

    /// <summary>Returns the form programs use.</summary>
    /// <returns><c>\\Server\Share</c>, without a trailing backslash.</returns>
    public string ToUncPath() => $@"\\{Server}\{Share}";

    /// <summary>Returns <see cref="ToUncPath"/>.</summary>
    /// <returns><c>\\Server\Share</c>.</returns>
    public override string ToString() => ToUncPath();

    /// <summary>Builds a prefix from two texts if they are valid as they are.</summary>
    /// <param name="server">The server part.</param>
    /// <param name="share">The share part.</param>
    /// <param name="prefix">The prefix when the method returns <see langword="true"/>.</param>
    /// <returns><see langword="true"/> when the result satisfies <see cref="IsValid"/>.</returns>
    public static bool TryCreate(string? server, string? share, [NotNullWhen(true)] out UncPrefix? prefix)
    {
        prefix = null;
        if (server is null || share is null)
            return false;

        var candidate = new UncPrefix { Server = server, Share = share };
        if (!candidate.IsValid)
            return false;

        prefix = candidate;
        return true;
    }

    /// <summary>
    /// Builds a valid prefix from free text, for example from a drive's label: both parts are passed
    /// through <see cref="SanitizeComponent"/>, and the share part is shortened if the whole would exceed
    /// <see cref="EngineLimits.MaxUncPrefixLength"/>.
    /// </summary>
    /// <param name="server">Text for the server part; must not be <see langword="null"/>.</param>
    /// <param name="share">Text for the share part, typically the volume label; must not be <see langword="null"/>.</param>
    /// <returns>A prefix that satisfies <see cref="IsValid"/>.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static UncPrefix FromText(string server, string share)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(share);

        string cleanServer = SanitizeComponent(server);
        if (cleanServer.Length > 63)
            cleanServer = SanitizeComponent(cleanServer[..63]);

        string cleanShare = SanitizeComponent(share);
        int room = EngineLimits.MaxUncPrefixLength - 2 - cleanServer.Length;
        if (cleanShare.Length > room)
            cleanShare = SanitizeComponent(cleanShare[..room]);

        return new UncPrefix { Server = cleanServer, Share = cleanShare };
    }

    /// <summary>
    /// Returns the default server part for a Windows account: <see cref="EngineLimits.DefaultUncServerNamePrefix"/>,
    /// a hyphen, and the sanitised account name (for example <c>Drivio-Alex</c>).
    /// </summary>
    /// <param name="windowsUserName">The account name without domain; must not be <see langword="null"/>.</param>
    /// <returns>A valid server part.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="windowsUserName"/> is <see langword="null"/>.</exception>
    public static string GetDefaultServerName(string windowsUserName)
    {
        ArgumentNullException.ThrowIfNull(windowsUserName);
        return SanitizeComponent($"{EngineLimits.DefaultUncServerNamePrefix}-{windowsUserName}");
    }

    /// <summary>
    /// Turns free text into a valid prefix component: every illegal character becomes an underscore,
    /// leading and trailing spaces and full stops are removed, and an empty result becomes a single
    /// underscore.
    /// </summary>
    /// <param name="text">Any text; must not be <see langword="null"/>.</param>
    /// <returns>A component for which the per-component rules of the type remarks hold.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="text"/> is <see langword="null"/>.</exception>
    public static string SanitizeComponent(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        Span<char> buffer = text.Length <= 256 ? stackalloc char[text.Length] : new char[text.Length];
        for (int i = 0; i < text.Length; i++)
            buffer[i] = WindowsNames.IsIllegalCharacter(text[i]) ? '_' : text[i];

        ReadOnlySpan<char> trimmed = ((ReadOnlySpan<char>)buffer).Trim(" .");
        return trimmed.Length == 0 ? "_" : trimmed.ToString();
    }

    private static bool IsValidComponent(string? component)
    {
        if (string.IsNullOrEmpty(component) || component[0] == ' ' || component[^1] == ' ')
            return false;

        foreach (char c in component)
        {
            if (WindowsNames.IsIllegalCharacter(c))
                return false;
        }

        return true;
    }
}

/// <summary>Time limits of the mounter and the adapter.</summary>
/// <remarks>All values must be positive; <see cref="DriverRequest"/> may be <see langword="null"/>.</remarks>
public sealed record MountTimeouts
{
    /// <summary>
    /// Limit for a whole <see cref="IVolumeMounter.MountAsync"/> call, after which the mount is undone and
    /// reported as <see cref="MountErrorKind.Timeout"/>. Default
    /// <see cref="EngineLimits.DefaultMountTimeoutMilliseconds"/>.
    /// </summary>
    public TimeSpan Mount { get; init; } = TimeSpan.FromMilliseconds(EngineLimits.DefaultMountTimeoutMilliseconds);

    /// <summary>
    /// Limit for <see cref="IMountedVolume.UnmountAsync"/>, not counting the optional flush. Default
    /// <see cref="EngineLimits.DefaultUnmountTimeoutMilliseconds"/>.
    /// </summary>
    public TimeSpan Unmount { get; init; } = TimeSpan.FromMilliseconds(EngineLimits.DefaultUnmountTimeoutMilliseconds);

    /// <summary>
    /// How long the mounter waits for the file-system driver to become available (for example right after
    /// its installation or at system start) before it gives up with
    /// <see cref="MountErrorKind.DriverFailure"/>. Default
    /// <see cref="EngineLimits.DriverAvailabilityWaitMilliseconds"/>.
    /// </summary>
    public TimeSpan DriverAvailability { get; init; } = TimeSpan.FromMilliseconds(EngineLimits.DriverAvailabilityWaitMilliseconds);

    /// <summary>
    /// How long the mounter waits for the mounted volume to answer through its mount point before it
    /// announces the drive to the shell regardless. Default
    /// <see cref="EngineLimits.DefaultVolumeReadyProbeTimeoutMilliseconds"/>.
    /// </summary>
    public TimeSpan VolumeReadyProbe { get; init; } = TimeSpan.FromMilliseconds(EngineLimits.DefaultVolumeReadyProbeTimeoutMilliseconds);

    /// <summary>
    /// Hard limit for a driver request that the adapter cannot complete later (everything except reads,
    /// writes and listings that are enabled in <see cref="AdapterOptions.DeferredCompletion"/>; cleanup and
    /// close are exempt because they may carry an upload). When it elapses the adapter cancels the volume
    /// call and answers <see cref="VfsStatus.IoTimeout"/>. Default
    /// <see cref="EngineLimits.DefaultSynchronousOperationTimeoutMilliseconds"/>.
    /// </summary>
    public TimeSpan SynchronousOperation { get; init; } = TimeSpan.FromMilliseconds(EngineLimits.DefaultSynchronousOperationTimeoutMilliseconds);

    /// <summary>
    /// How long the driver waits for the answer to one request before it fails the request on its own;
    /// <see langword="null"/> uses the driver's default. Must be longer than any upload that may run inside
    /// a cleanup when uploads are synchronous.
    /// </summary>
    public TimeSpan? DriverRequest { get; init; }
}

/// <summary>
/// What Windows is allowed to remember about the volume without asking, and the related driver switches
/// ("cache manager and file-information timeout settings").
/// </summary>
public sealed record KernelCacheOptions
{
    /// <summary>
    /// How long Windows may reuse a file's information (attributes, sizes, times) without asking the
    /// volume. <see cref="TimeSpan.Zero"/>: never. <see cref="Timeout.InfiniteTimeSpan"/>: indefinitely,
    /// which also switches the Windows cache manager on for the volume (file content is then cached and
    /// memory-mapped by Windows; writes reach the volume as <see cref="WriteMode.Constrained"/> writes, and
    /// the close of a handle can arrive long after the program closed the file). With any caching the
    /// volume's own changes become visible to Windows through <see cref="VolumeChange"/> reports. Default
    /// <see cref="EngineLimits.DefaultFileInfoTimeoutMilliseconds"/>.
    /// </summary>
    public TimeSpan FileInfoTimeout { get; init; } = TimeSpan.FromMilliseconds(EngineLimits.DefaultFileInfoTimeoutMilliseconds);

    /// <summary>Same for folder listings; <see langword="null"/> follows <see cref="FileInfoTimeout"/>.</summary>
    public TimeSpan? DirectoryInfoTimeout { get; init; }

    /// <summary>Same for volume information (label, sizes); <see langword="null"/> follows <see cref="FileInfoTimeout"/>.</summary>
    public TimeSpan? VolumeInfoTimeout { get; init; }

    /// <summary>Same for security descriptors; <see langword="null"/> follows <see cref="FileInfoTimeout"/>.</summary>
    public TimeSpan? SecurityTimeout { get; init; }

    /// <summary>
    /// When true, Windows writes out and drops its cached content of a file as soon as the last handle is
    /// cleaned up, so that nothing arrives after cleanup. Only meaningful with the cache manager on.
    /// Default false.
    /// </summary>
    public bool FlushAndPurgeOnCleanup { get; init; }

    /// <summary>
    /// When true (the default), the driver sends a cleanup only for opens that modified the file, set the
    /// delete mark or need time-stamp updates; purely reading opens go straight to close. Saves one request
    /// per read-only open.
    /// </summary>
    public bool CleanupOnlyWhenModified { get; init; } = true;

    /// <summary>True when the settings switch the Windows cache manager on.</summary>
    public bool UsesCacheManager => FileInfoTimeout == Timeout.InfiniteTimeSpan;
}

/// <summary>How the adapter obtains folder listings for the driver.</summary>
public enum DirectoryReadMode
{
    /// <summary>
    /// The adapter fetches the complete listing once per scan into a driver buffer owned by the handle and
    /// serves every continuation from that buffer. The default; fastest for folders with thousands of entries.
    /// </summary>
    Buffered = 0,

    /// <summary>
    /// The adapter asks the volume for each part with the driver's marker
    /// (<see cref="DirectoryQuery.Marker"/>). Uses less memory for huge folders.
    /// </summary>
    Seekable = 1,
}

/// <summary>Request classes the adapter may answer after its callback returned ("pending").</summary>
[Flags]
public enum DeferredCompletion
{
    /// <summary>Every request is answered inside its callback; a slow volume call blocks a dispatcher thread.</summary>
    None = 0,

    /// <summary>Reads that have to wait for a download.</summary>
    Read = 1 << 0,

    /// <summary>Writes that have to wait (for existing content, or for cache space).</summary>
    Write = 1 << 1,

    /// <summary>Folder listings that have to wait for the storage.</summary>
    ReadDirectory = 1 << 2,

    /// <summary>All three.</summary>
    All = Read | Write | ReadDirectory,
}

/// <summary>How the driver serialises requests before they reach the adapter.</summary>
public enum OperationGuard
{
    /// <summary>Requests for different files run in parallel; conflicting requests for one file are serialised. The default.</summary>
    PerFile = 0,

    /// <summary>One volume-wide reader/writer guard. Simpler, slower; for diagnosis.</summary>
    VolumeWide = 1,
}

/// <summary>Behaviour switches of the driver adapter that are independent of the volume.</summary>
public sealed record AdapterOptions
{
    /// <summary>How listings are fetched. Default <see cref="DirectoryReadMode.Buffered"/>.</summary>
    public DirectoryReadMode DirectoryReadMode { get; init; } = DirectoryReadMode.Buffered;

    /// <summary>
    /// When true, wildcard patterns of directory queries are passed to the volume
    /// (<see cref="DirectoryQuery.Pattern"/>); when false (the default) Windows filters and the volume
    /// always returns everything.
    /// </summary>
    public bool PassDirectoryPattern { get; init; }

    /// <summary>
    /// When true (the default), a directory query for one exact name is answered with
    /// <see cref="IVirtualFile.GetChildAsync"/> instead of a listing.
    /// </summary>
    public bool PassSingleNameQueries { get; init; } = true;

    /// <summary>
    /// Which request classes may be completed after the callback returned. Default
    /// <see cref="DeferredCompletion.Read"/>, the one that keeps dispatcher threads free during downloads.
    /// </summary>
    public DeferredCompletion DeferredCompletion { get; init; } = DeferredCompletion.Read;

    /// <summary>How the driver serialises requests. Default <see cref="OperationGuard.PerFile"/>.</summary>
    public OperationGuard Guard { get; init; } = OperationGuard.PerFile;

    /// <summary>
    /// When true (the default), queries for an item's security descriptor are answered with the mount's
    /// fixed descriptor (<see cref="MountOptions.FileSecurityDescriptorSddl"/>); when false they are
    /// answered with <see cref="VfsStatus.InvalidDeviceRequest"/>.
    /// </summary>
    public bool AnswerSecurityQueries { get; init; } = true;

    /// <summary>
    /// When true, requests from kernel-mode components are accepted; needed for sharing a public local
    /// disk on the network (<see cref="MountOptions.LanShare"/>). Default false.
    /// </summary>
    public bool AllowKernelModeOpens { get; init; }

    /// <summary>
    /// When true, the volume is asked to honour POSIX-style delete and rename (an open target may be
    /// replaced or removed). Default false: Windows semantics.
    /// </summary>
    public bool PosixDeleteAndRename { get; init; }

    /// <summary>
    /// When true, requests that arrive before the adapter is ready are rejected instead of queued.
    /// Default false.
    /// </summary>
    public bool RejectRequestsBeforeReady { get; init; }
}

/// <summary>An icon inside a file, as Windows icon references are written.</summary>
/// <param name="ResourcePath">Absolute path of an <c>.ico</c>, <c>.exe</c> or <c>.dll</c> file that stays available while the drive is mounted.</param>
/// <param name="Index">Zero-based icon index inside the file (0 for an <c>.ico</c>); a negative value is a resource id.</param>
public sealed record DriveIcon(string ResourcePath, int Index = 0);

/// <summary>What the mounter does so that the file manager shows the drive properly.</summary>
public sealed record ShellPresentation
{
    /// <summary>
    /// When true (the default), the mounter waits until the volume answers through its mount point (at most
    /// <see cref="MountTimeouts.VolumeReadyProbe"/>) and then tells the shell and all top-level windows that
    /// a drive arrived, so that it appears at once. Done in every logon session the letter was defined in.
    /// </summary>
    public bool AnnounceMount { get; init; } = true;

    /// <summary>When true (the default), the removal of the drive is announced in the same way at unmount.</summary>
    public bool AnnounceUnmount { get; init; } = true;

    /// <summary>
    /// When true (the default), file-manager windows that show a location on the drive are closed at
    /// unmount, so that no window is left pointing at a missing drive.
    /// </summary>
    public bool CloseExplorerWindowsOnUnmount { get; init; } = true;

    /// <summary>
    /// The icon to register for the drive letter in the current user's settings; <see langword="null"/>
    /// registers none and leaves an existing registration alone. Letter mounts only.
    /// </summary>
    public DriveIcon? Icon { get; init; }

    /// <summary>
    /// When true (the default), the effective volume label is also registered as the file manager's display
    /// label for the drive (per user), which is what the file manager shows for network drives.
    /// </summary>
    public bool RegisterLabel { get; init; } = true;

    /// <summary>
    /// The display label to register instead of the effective volume label, for example a name the user
    /// gave the drive in the file manager earlier; <see langword="null"/> uses the volume label.
    /// </summary>
    public string? DisplayLabel { get; init; }

    /// <summary>
    /// When true (the default), the icon and label registrations made by this mount are removed at unmount.
    /// </summary>
    public bool RemoveRegistrationsOnUnmount { get; init; } = true;

    /// <summary>
    /// When true (the default), the mounter watches the file manager's display label of the drive and
    /// raises <see cref="IMountedVolume.DisplayLabelChanged"/> when the user renames the drive there. (For a
    /// network drive such a rename is stored by the file manager itself and never reaches the volume.)
    /// </summary>
    public bool WatchDisplayLabel { get; init; } = true;
}

/// <summary>In which logon sessions a drive letter is defined.</summary>
/// <remarks>
/// Drive letters belong to a logon session. A user who can elevate has two (standard and elevated), and
/// programs in one do not see letters defined in the other.
/// </remarks>
public sealed record SessionMappingOptions
{
    /// <summary>
    /// When true (the default), a private letter mount is also defined in the owner's other logon session
    /// (the elevated one when the host runs unelevated, and the reverse), if the mounter has the means
    /// (<see cref="MounterCapabilities.CanMapLinkedLogonSession"/>). Failure to do so is a warning, not a
    /// mount failure.
    /// </summary>
    public bool IncludeLinkedLogonSession { get; init; } = true;

    /// <summary>
    /// When true (the default), a letter that already points at this volume's device is accepted as is
    /// instead of being reported as in use (it is a leftover of this same mount attempt or of a helper).
    /// </summary>
    public bool AcceptExistingMapping { get; init; } = true;
}

/// <summary>Sharing of a public local-disk mount on the local network through Windows file sharing.</summary>
/// <remarks>
/// Requires <see cref="MountScope.Public"/>, <see cref="MountAppearance.LocalDisk"/>,
/// <see cref="AdapterOptions.AllowKernelModeOpens"/> and a mounter that reports
/// <see cref="MounterCapabilities.CanShareOnLan"/>. The share is created after the mount and removed before
/// the unmount.
/// </remarks>
public sealed record LanShareOptions
{
    /// <summary>The share name other machines use; a single name component, not empty.</summary>
    public required string ShareName { get; init; }

    /// <summary>Optional remark shown next to the share.</summary>
    public string? Description { get; init; }

    /// <summary>Largest number of simultaneous connections; <see langword="null"/> for no limit.</summary>
    public int? MaxConnections { get; init; }
}

/// <summary>Diagnostic switches of a mount.</summary>
public sealed record MountDiagnostics
{
    /// <summary>
    /// Absolute path of a file that receives the driver's request trace; <see langword="null"/> (the
    /// default) disables the trace. The trace contains item names.
    /// </summary>
    public string? DriverTracePath { get; init; }
}

/// <summary>
/// How a volume is to be presented and served: everything about a mount except the mount point itself.
/// </summary>
/// <remarks>
/// Immutable. The defaults give a private network drive on a letter with the volume's own label, name and
/// case rule. See <see cref="MountRequestValidator"/> for the consistency rules.
/// </remarks>
public sealed record MountOptions
{
    /// <summary>Permission bits FUSE reports for regular files.</summary>
    public int PosixFileMode { get; init; } = 0x180;

    /// <summary>Permission bits FUSE reports for directories.</summary>
    public int PosixDirectoryMode { get; init; } = 0x1C0;

    /// <summary>Network drive or local disk. Default <see cref="MountAppearance.NetworkDrive"/>.</summary>
    public MountAppearance Appearance { get; init; } = MountAppearance.NetworkDrive;

    /// <summary>
    /// The UNC name of a network-drive mount. Required for <see cref="MountAppearance.NetworkDrive"/>;
    /// must be <see langword="null"/> for <see cref="MountAppearance.LocalDisk"/>.
    /// </summary>
    public UncPrefix? UncPrefix { get; init; }

    /// <summary>Private or public. Default <see cref="MountScope.Private"/>.</summary>
    public MountScope Scope { get; init; } = MountScope.Private;

    /// <summary>Technique for a local-disk mount. Default <see cref="LocalDiskVariant.Standard"/>; ignored for network drives.</summary>
    public LocalDiskVariant LocalDiskVariant { get; init; } = LocalDiskVariant.Standard;

    /// <summary>
    /// Mount read-only. The volume is advertised as read-only and, if the volume itself is not read-only
    /// (<see cref="VolumeFacts.IsReadOnly"/>), the adapter refuses every changing request with
    /// <see cref="VfsStatus.MediaWriteProtected"/> before it reaches the volume.
    /// </summary>
    public bool ReadOnly { get; init; }

    /// <summary>The volume label to report; <see langword="null"/> uses <see cref="VolumeFacts.Label"/>.</summary>
    public string? VolumeLabel { get; init; }

    /// <summary>
    /// The file-system name to report; <see langword="null"/> uses <see cref="VolumeFacts.FileSystemName"/>.
    /// At most <see cref="EngineLimits.MaxFileSystemNameLength"/> UTF-16 units, not empty.
    /// </summary>
    public string? FileSystemName { get; init; }

    /// <summary>
    /// A user-declared total capacity in bytes that replaces whatever the storage reports;
    /// <see langword="null"/> for none. When given: positive and at most
    /// <see cref="EngineLimits.MaxCapacityOverrideGigabytes"/> GiB (see <see cref="CapacityFromGigabytes"/>
    /// for the form's unit). Applied by the adapter to every capacity answer through
    /// <see cref="VolumeSpace.ToReported"/>; the volume itself never applies it.
    /// </summary>
    public long? CapacityOverrideBytes { get; init; }

    /// <summary>Converts the drive form's capacity value to bytes.</summary>
    /// <param name="gigabytes">
    /// The capacity in GiB, or <see langword="null"/> / a value below
    /// <see cref="EngineLimits.MinCapacityOverrideGigabytes"/> for "not set".
    /// </param>
    /// <returns>
    /// The byte count (1 GiB = 1,073,741,824 bytes), capped at
    /// <see cref="EngineLimits.MaxCapacityOverrideGigabytes"/> GiB; <see langword="null"/> for "not set".
    /// </returns>
    public static long? CapacityFromGigabytes(int? gigabytes) =>
        gigabytes is >= EngineLimits.MinCapacityOverrideGigabytes
            ? (long)Math.Min(gigabytes.Value, EngineLimits.MaxCapacityOverrideGigabytes) << 30
            : null;

    /// <summary>How the case rule is advertised. Default <see cref="CaseSensitivity.FromVolume"/>.</summary>
    public CaseSensitivity CaseSensitivity { get; init; } = CaseSensitivity.FromVolume;

    /// <summary>
    /// Number of driver dispatcher threads; 0 (the default,
    /// <see cref="EngineLimits.DefaultDispatcherThreadCount"/>) lets the driver decide. Never negative.
    /// Because slow reads are completed later, the count does not limit the number of reads in flight.
    /// </summary>
    public int DispatcherThreadCount { get; init; } = EngineLimits.DefaultDispatcherThreadCount;

    /// <summary>Time limits.</summary>
    public MountTimeouts Timeouts { get; init; } = new();

    /// <summary>What Windows may cache.</summary>
    public KernelCacheOptions KernelCache { get; init; } = new();

    /// <summary>Adapter switches.</summary>
    public AdapterOptions Adapter { get; init; } = new();

    /// <summary>Icon, label and announcements.</summary>
    public ShellPresentation Shell { get; init; } = new();

    /// <summary>Logon sessions the letter is defined in.</summary>
    public SessionMappingOptions Sessions { get; init; } = new();

    /// <summary>
    /// The security descriptor reported for every file and folder, in SDDL text; <see langword="null"/>
    /// (the default) lets the mounter build the standard one: owned by the drive's owner, full control for
    /// the owner, the operating system and the local administrators group - and, for
    /// <see cref="MountScope.Public"/>, modify rights for authenticated users. Descriptors are never stored
    /// per item and cannot be changed by programs.
    /// </summary>
    public string? FileSecurityDescriptorSddl { get; init; }

    /// <summary>
    /// The security descriptor of the mount point itself (who may reach the volume at all), in SDDL text;
    /// <see langword="null"/> uses the driver's default for the scope.
    /// </summary>
    public string? MountPointSecurityDescriptorSddl { get; init; }

    /// <summary>Network sharing of the mount; <see langword="null"/> (the default) for none.</summary>
    public LanShareOptions? LanShare { get; init; }

    /// <summary>Diagnostic switches.</summary>
    public MountDiagnostics Diagnostics { get; init; } = new();

    /// <summary>
    /// Returns the label to report to Windows: <see cref="VolumeLabel"/> or the volume's own, truncated to
    /// <see cref="EngineLimits.MaxVolumeLabelLength"/> UTF-16 units (a surrogate pair is not split).
    /// </summary>
    /// <param name="facts">The volume's facts; must not be <see langword="null"/>.</param>
    /// <returns>The effective label; may be empty.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="facts"/> is <see langword="null"/>.</exception>
    public string GetEffectiveLabel(VolumeFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);

        string label = VolumeLabel ?? facts.Label;
        if (label.Length <= EngineLimits.MaxVolumeLabelLength)
            return label;

        int length = EngineLimits.MaxVolumeLabelLength;
        if (char.IsHighSurrogate(label[length - 1]))
            length--;
        return label[..length];
    }

    /// <summary>Returns the file-system name to report: <see cref="FileSystemName"/> or the volume's own.</summary>
    /// <param name="facts">The volume's facts; must not be <see langword="null"/>.</param>
    /// <returns>The effective name.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="facts"/> is <see langword="null"/>.</exception>
    public string GetEffectiveFileSystemName(VolumeFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        return FileSystemName ?? facts.FileSystemName;
    }

    /// <summary>Tells whether the mount is read-only: by this option or by the volume's own fact.</summary>
    /// <param name="facts">The volume's facts; must not be <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when changing requests are refused.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="facts"/> is <see langword="null"/>.</exception>
    public bool IsEffectivelyReadOnly(VolumeFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        return ReadOnly || facts.IsReadOnly;
    }
}

/// <summary>Everything a mounter needs to mount one volume.</summary>
public sealed record MountRequest
{
    /// <summary>
    /// The drive the mount belongs to. A mounter refuses a second mount for the same id while the first
    /// exists (<see cref="MountErrorKind.AlreadyMounted"/>).
    /// </summary>
    public required Guid DriveId { get; init; }

    /// <summary>The requested mount point.</summary>
    public required MountTarget Target { get; init; }

    /// <summary>Presentation and behaviour.</summary>
    public MountOptions Options { get; init; } = new();

    /// <summary>
    /// Security identifier (SID text) of the Windows user who owns the drive; <see langword="null"/> means
    /// the user the mounting process runs as. Only a mounter that runs as a service for several users needs
    /// a value: it decides in whose sessions a private letter is defined and who owns the items.
    /// </summary>
    public string? OwnerSid { get; init; }

    /// <summary>The kind of mount this request asks for.</summary>
    public MountKind Kind => new(Target.Kind, Options.Appearance, Options.Scope);
}

/// <summary>
/// The consistency rules of a <see cref="MountRequest"/> that can be checked without touching the system.
/// Pure and thread-safe; shared by the form validation of the UI and by every mounter.
/// </summary>
public static class MountRequestValidator
{
    /// <summary>
    /// Checks a request.
    /// </summary>
    /// <remarks>
    /// Rules, in the order they are checked; the first violation is returned:
    /// <list type="number">
    /// <item><description>Letter target: <see cref="MountTarget.Letter"/> is <see langword="null"/> or between <c>'A'</c> and
    /// <c>'Z'</c>; <see cref="MountTarget.AutoLetterExclusions"/> contains only such letters
    /// (<see cref="MountErrorKind.InvalidMountPoint"/>).</description></item>
    /// <item><description>Folder target: <see cref="MountTarget.FolderPath"/> is an absolute path on a lettered disk
    /// (<c>X:\...</c>), not a UNC path and not a drive root (<see cref="MountErrorKind.InvalidMountPoint"/>).</description></item>
    /// <item><description>Network drive: <see cref="MountOptions.UncPrefix"/> is present and valid; local disk: it is absent
    /// (<see cref="MountErrorKind.InvalidUncPrefix"/>).</description></item>
    /// <item><description><see cref="MountOptions.FileSystemName"/>, when given, is 1 to
    /// <see cref="EngineLimits.MaxFileSystemNameLength"/> units long; <see cref="MountOptions.CapacityOverrideBytes"/>,
    /// when given, is positive and not above <see cref="EngineLimits.MaxCapacityOverrideGigabytes"/> GiB;
    /// <see cref="MountOptions.DispatcherThreadCount"/> is not negative; all time
    /// limits are positive; kernel cache timeouts are zero, positive or infinite
    /// (<see cref="MountErrorKind.InvalidOptions"/>).</description></item>
    /// <item><description><see cref="MountOptions.LanShare"/>, when given, has a non-empty share name and comes with a public
    /// local-disk mount and <see cref="AdapterOptions.AllowKernelModeOpens"/>
    /// (<see cref="MountErrorKind.InvalidOptions"/>).</description></item>
    /// <item><description>When <paramref name="facts"/> is given: <see cref="MountOptions.CaseSensitivity"/> does not
    /// contradict <see cref="VolumeFacts.CaseSensitiveSearch"/> (<see cref="MountErrorKind.InvalidOptions"/>).</description></item>
    /// </list>
    /// Whether the mount kind is possible in the current process, whether the letter is free and whether
    /// the folder is usable are not checked here; see <see cref="IVolumeMounter.PreflightAsync"/>.
    /// </remarks>
    /// <param name="request">The request; must not be <see langword="null"/>.</param>
    /// <param name="facts">The facts of the volume to be mounted, when already known; otherwise <see langword="null"/>.</param>
    /// <returns><see langword="null"/> when the request is consistent; otherwise the first problem.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is <see langword="null"/>.</exception>
    public static MountError? Validate(MountRequest request, VolumeFacts? facts = null)
    {
        ArgumentNullException.ThrowIfNull(request);

        MountTarget target = request.Target;
        MountOptions options = request.Options;

        if (target.Kind == MountTargetKind.DriveLetter)
        {
            if (target.Letter is { } letter && !IsDriveLetter(letter))
                return Invalid(MountErrorKind.InvalidMountPoint, $"'{letter}' is not a drive letter between A and Z.");

            foreach (char excluded in target.AutoLetterExclusions ?? string.Empty)
            {
                if (!IsDriveLetter(excluded))
                    return Invalid(MountErrorKind.InvalidMountPoint, "The letter exclusion list may contain only the letters A to Z.");
            }
        }
        else if (target.Kind == MountTargetKind.Folder)
        {
            string? folder = target.FolderPath;
            if (folder is null || folder.Length < 4 || !IsDriveLetter(char.ToUpperInvariant(folder[0]))
                || folder[1] != ':' || folder[2] != '\\' || folder.Contains('/'))
            {
                return Invalid(MountErrorKind.InvalidMountPoint, "A folder mount point must be an absolute path below a drive root, such as C:\\Mounts\\Name.");
            }
        }
        else
        {
            return Invalid(MountErrorKind.InvalidMountPoint, "Unknown mount target kind.");
        }

        if (options.Appearance == MountAppearance.NetworkDrive)
        {
            if (options.UncPrefix is null)
                return Invalid(MountErrorKind.InvalidUncPrefix, "A network-drive mount needs a UNC prefix.");
            if (!options.UncPrefix.IsValid)
                return Invalid(MountErrorKind.InvalidUncPrefix, "The UNC prefix has an empty or invalid part, or is too long.");
        }
        else if (options.UncPrefix is not null)
        {
            return Invalid(MountErrorKind.InvalidUncPrefix, "A local-disk mount must not have a UNC prefix.");
        }

        if (options.FileSystemName is { } fileSystemName
            && (fileSystemName.Length == 0 || fileSystemName.Length > EngineLimits.MaxFileSystemNameLength))
        {
            return Invalid(MountErrorKind.InvalidOptions, "The file-system name must be 1 to 15 characters long.");
        }

        if (options.CapacityOverrideBytes is <= 0 or > ((long)EngineLimits.MaxCapacityOverrideGigabytes << 30))
            return Invalid(MountErrorKind.InvalidOptions, "A declared capacity must be positive and at most 1,000,000 GiB.");
        if (options.DispatcherThreadCount < 0)
            return Invalid(MountErrorKind.InvalidOptions, "The dispatcher thread count must not be negative.");

        MountTimeouts timeouts = options.Timeouts;
        if (timeouts.Mount <= TimeSpan.Zero || timeouts.Unmount <= TimeSpan.Zero
            || timeouts.DriverAvailability <= TimeSpan.Zero
            || timeouts.VolumeReadyProbe <= TimeSpan.Zero || timeouts.SynchronousOperation <= TimeSpan.Zero
            || timeouts.DriverRequest is { } driverRequest && driverRequest <= TimeSpan.Zero)
        {
            return Invalid(MountErrorKind.InvalidOptions, "Every time limit must be positive.");
        }

        KernelCacheOptions cache = options.KernelCache;
        if (!IsCacheTimeout(cache.FileInfoTimeout) || !IsCacheTimeout(cache.DirectoryInfoTimeout)
            || !IsCacheTimeout(cache.VolumeInfoTimeout) || !IsCacheTimeout(cache.SecurityTimeout))
        {
            return Invalid(MountErrorKind.InvalidOptions, "A kernel cache timeout must be zero, positive or infinite.");
        }

        if (options.LanShare is { } share)
        {
            if (string.IsNullOrWhiteSpace(share.ShareName) || share.MaxConnections is <= 0)
                return Invalid(MountErrorKind.InvalidOptions, "A network share needs a name and, if limited, a positive connection limit.");
            if (options.Scope != MountScope.Public || options.Appearance != MountAppearance.LocalDisk
                || !options.Adapter.AllowKernelModeOpens)
            {
                return Invalid(MountErrorKind.InvalidOptions, "Network sharing requires a public local-disk mount that accepts kernel-mode opens.");
            }
        }

        if (facts is not null)
        {
            bool contradiction = options.CaseSensitivity switch
            {
                CaseSensitivity.Insensitive => facts.CaseSensitiveSearch,
                CaseSensitivity.Sensitive => !facts.CaseSensitiveSearch,
                _ => false,
            };
            if (contradiction)
                return Invalid(MountErrorKind.InvalidOptions, "The requested case rule contradicts the volume's own.");
        }

        return null;
    }

    private static bool IsDriveLetter(char c) => c is >= 'A' and <= 'Z';

    private static bool IsCacheTimeout(TimeSpan? value) =>
        value is null || value.Value >= TimeSpan.Zero || value.Value == Timeout.InfiniteTimeSpan;

    private static MountError Invalid(MountErrorKind kind, string message) => new() { Kind = kind, Message = message };
}
