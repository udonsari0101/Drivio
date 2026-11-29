namespace Drivio.Core.Storage;

/// <summary>
/// What one connected provider instance can do. The virtual file system, the upload queue and the user
/// interface adapt to these flags instead of probing with try/catch.
/// </summary>
/// <remarks>
/// Flags describe the connected instance, not the provider family: the same WebDAV provider reports
/// <see cref="Locking"/> for one server and not for another. Every optional member of
/// <see cref="IStorageProvider"/> and every feature obtained through
/// <see cref="IStorageProvider.GetFeature{TFeature}"/> names the flag that gates it.
/// </remarks>
[Flags]
public enum ProviderCapabilities : long
{
    /// <summary>Nothing beyond listing and whole-file download.</summary>
    None = 0,

    // ---- reading

    /// <summary>A read can start at any offset without transferring the bytes before it.</summary>
    RangedRead = 1L << 0,

    // ---- writing in general

    /// <summary>
    /// The store accepts changes at all (upload, create folder, move, delete). Absent for stores, shares or
    /// credentials that are read-only by nature; the drive is then mounted write-protected.
    /// </summary>
    Write = 1L << 1,

    // ---- namespace semantics

    /// <summary>Names differing only by letter case are distinct items.</summary>
    CaseSensitiveNames = 1L << 2,

    /// <summary>Several children of one folder may carry the same name. The resolver must disambiguate them.</summary>
    DuplicateNames = 1L << 3,

    /// <summary>Folders exist on their own, also when empty. Absent for flat key spaces where folders are prefixes kept alive by marker objects.</summary>
    RealFolders = 1L << 4,

    /// <summary>Renaming or moving a file is one server-side operation (no copy-then-delete).</summary>
    AtomicFileMove = 1L << 5,

    /// <summary>Renaming or moving a folder is one server-side operation. Absent means the provider copies and deletes object by object.</summary>
    AtomicFolderMove = 1L << 6,

    /// <summary>A move may replace an existing destination in the same server-side operation (<see cref="ConflictPolicy.Replace"/> without a prior delete).</summary>
    MoveOverwrite = 1L << 7,

    /// <summary><see cref="IStorageProvider.CopyAsync"/> copies a file on the server.</summary>
    ServerSideCopy = 1L << 8,

    /// <summary><see cref="IStorageProvider.CopyAsync"/> also copies a folder with everything below it in one call.</summary>
    ServerSideFolderCopy = 1L << 9,

    /// <summary>Deleting a folder with <see cref="DeleteOptions.Recursive"/> removes its content in one server-side operation.</summary>
    RecursiveDelete = 1L << 10,

    /// <summary>A file of length zero can be stored. Absent means creating an empty file must be deferred until data exists.</summary>
    EmptyFiles = 1L << 11,

    // ---- upload mechanics

    /// <summary><see cref="IStorageProvider.UploadAsync"/> works without knowing the length in advance.</summary>
    UploadUnknownLength = 1L << 12,

    /// <summary><see cref="IStorageProvider.BeginUploadAsync"/> is implemented (chunked, multi-part or session upload).</summary>
    UploadSessions = 1L << 13,

    /// <summary>An upload session can continue after a dropped connection within the same process.</summary>
    ResumableUpload = 1L << 14,

    /// <summary>
    /// An upload session survives a process restart: <see cref="IUploadSession.ResumeToken"/> is not
    /// <c>null</c> and <see cref="IStorageProvider.ResumeUploadAsync"/> can re-attach to it.
    /// </summary>
    PersistentUploadSession = 1L << 15,

    /// <summary>Parts of one upload session may be sent concurrently and out of order.</summary>
    ParallelParts = 1L << 16,

    /// <summary>
    /// Bytes of an existing remote file can be rewritten in place, and its length changed, without re-sending
    /// the rest: <see cref="IRandomWriteOperations.WriteAtAsync"/> and
    /// <see cref="IRandomWriteOperations.SetLengthAsync"/> are available.
    /// </summary>
    RandomWrite = 1L << 17,

    /// <summary>
    /// Bytes can be appended to an existing remote file without re-sending the rest:
    /// <see cref="IRandomWriteOperations.AppendAsync"/> is available.
    /// </summary>
    Append = 1L << 18,

    /// <summary>Upload, move and delete can be made conditional on <see cref="StorageItem.Version"/> through the <c>IfVersion</c> option.</summary>
    ConditionalWrite = 1L << 19,

    // ---- timestamps

    /// <summary><see cref="IStorageProvider.SetTimesAsync"/> can change the modification time of an existing item.</summary>
    SetModifiedTime = 1L << 20,

    /// <summary><see cref="IStorageProvider.SetTimesAsync"/> can change the creation time of an existing item.</summary>
    SetCreatedTime = 1L << 21,

    /// <summary>The modification time given in <see cref="UploadOptions.ModifiedUtc"/> is stored together with the upload.</summary>
    ModifiedTimeOnUpload = 1L << 22,

    // ---- metadata

    /// <summary>Items carry at least one content digest (<see cref="StorageItem.Hashes"/>).</summary>
    ContentHash = 1L << 23,

    /// <summary><see cref="IStorageProvider.GetSpaceAsync"/> can report at least one of total, used or free space.</summary>
    SpaceInfo = 1L << 24,

    /// <summary><see cref="IStorageProvider.GetAccountAsync"/> reports the signed-in account.</summary>
    AccountInfo = 1L << 25,

    /// <summary>Items carry Unix ownership and permission bits (<see cref="StorageItem.Unix"/>).</summary>
    UnixPermissions = 1L << 26,

    /// <summary>The whole content is encrypted and decrypted by the provider on this machine; transfers cost noticeably more CPU.</summary>
    ClientSideEncryption = 1L << 27,

    // ---- deletion

    /// <summary>
    /// The service has a trash. An ordinary delete (<see cref="DeleteMode.Default"/>) may land there, and
    /// <see cref="ITrashOperations"/> is available. A service whose deletes always land in a trash that its
    /// interface can neither list nor restore still sets this flag (deleted items stay recoverable in the
    /// service) and returns an <see cref="ITrashOperations"/> whose <see cref="ITrashOperations.SupportedActions"/>
    /// is <see cref="TrashActions.None"/>.
    /// </summary>
    Trash = 1L << 28,

    /// <summary><see cref="DeleteMode.Permanent"/> can bypass the trash. Always set for stores without a trash.</summary>
    PermanentDelete = 1L << 29,

    // ---- optional features (see IStorageFeature)

    /// <summary>Earlier versions of items can be listed and acted on: <see cref="IRevisionOperations"/> is available.</summary>
    Revisions = 1L << 30,

    /// <summary>Share links can be read or created: <see cref="IShareLinkOperations"/> is available.</summary>
    ShareLinks = 1L << 31,

    /// <summary>Items have an address in the service's web interface (<see cref="StorageItem.WebUrl"/>, <see cref="IShareLinkOperations.GetLinksAsync"/>).</summary>
    WebLinks = 1L << 32,

    /// <summary>Server-side locks exist: <see cref="IFileLockOperations"/> is available.</summary>
    Locking = 1L << 33,

    /// <summary>Check-out and check-in exist: <see cref="ICheckOutOperations"/> is available.</summary>
    CheckOut = 1L << 34,

    /// <summary>Multi-item server-side copy, move or delete exists: <see cref="IBulkOperations"/> is available.</summary>
    BulkOperations = 1L << 35,

    /// <summary>The service renders thumbnails or previews: <see cref="IThumbnailSource"/> is available.</summary>
    Thumbnails = 1L << 36,

    /// <summary>Cloud-native documents appear as <see cref="ItemKind.NativeDocument"/> and can be exported.</summary>
    NativeDocuments = 1L << 37,

    /// <summary>The provider offers service-specific commands: <see cref="ICustomCommands"/> is available.</summary>
    CustomCommands = 1L << 38,

    // ---- change detection

    /// <summary>A cursor-based change feed for everything below the root exists: <see cref="IStorageProvider.Changes"/> is not <c>null</c>.</summary>
    ChangeFeed = 1L << 39,

    /// <summary>The server can hold a request open until something changes (<see cref="IChangeFeed.WaitForChangesAsync"/> does not merely delay).</summary>
    ChangeLongPoll = 1L << 40,

    /// <summary>A folder's <see cref="StorageItem.Version"/> changes when one of its direct children is added, removed or changed.</summary>
    FolderVersion = 1L << 41,

    /// <summary>A folder's <see cref="StorageItem.Version"/> changes when anything at any depth below it changes.</summary>
    RecursiveFolderVersion = 1L << 42,

    // ---- addressing

    /// <summary>Handles are native identifiers and stay valid across rename and move. Absent means a move invalidates the handles of the item and of everything below it.</summary>
    StableIds = 1L << 43,

    // ---- timestamps (continued)

    /// <summary>
    /// A modification time kept with an upload (<see cref="ModifiedTimeOnUpload"/>) or set with
    /// <see cref="IStorageProvider.SetTimesAsync"/> is reported only by <see cref="IStorageProvider.TryGetItemAsync"/>
    /// and <see cref="IStorageProvider.TryGetChildAsync"/>; listings report the time the store itself wrote the
    /// item (object stores that keep the time in object metadata, which listings do not return). A caller that
    /// must show the kept time takes it from a single-item lookup or from what it set, and does not treat the
    /// difference in a listing as a remote change. Absent means listings and lookups report the same time.
    /// </summary>
    ModifiedTimeNotInListings = 1L << 44,

    /// <summary>Read-only object-version retention metadata can be queried through <see cref="IObjectRetentionOperations"/>.</summary>
    ObjectRetention = 1L << 45,
}

/// <summary>
/// Numeric limits of one connected provider instance, used to plan transfers and listings.
/// All sizes are bytes. <c>null</c> means "no known limit".
/// </summary>
public sealed record ProviderLimits
{
    /// <summary>The limits of a provider that states none: sequential one-shot uploads, four concurrent requests, one-second time stamps.</summary>
    public static ProviderLimits Default { get; } = new();

    /// <summary>Largest file the store accepts.</summary>
    public long? MaxFileSize { get; init; }

    /// <summary>
    /// Largest body the one-shot <see cref="IStorageProvider.UploadAsync"/> accepts. Above this an upload
    /// session is mandatory. <c>null</c> means one-shot uploads have no limit of their own.
    /// </summary>
    public long? MaxSimpleUploadSize { get; init; }

    /// <summary>Smallest allowed size of every part except the last one.</summary>
    public long MinPartSize { get; init; } = 1;

    /// <summary>Largest allowed size of a part.</summary>
    public long? MaxPartSize { get; init; }

    /// <summary>
    /// The part size the provider wants callers to use: the service's recommendation, the user's chunk-size
    /// setting, or a default the provider chose. Always a multiple of <see cref="PartAlignment"/> and within
    /// <see cref="MinPartSize"/> and <see cref="MaxPartSize"/>. <c>null</c> when the provider has no preference.
    /// A session may still dictate its own size through <see cref="IUploadSession.PartSize"/>.
    /// </summary>
    public long? PreferredPartSize { get; init; }

    /// <summary>Every part except the last must be a multiple of this many bytes.</summary>
    public long PartAlignment { get; init; } = 1;

    /// <summary>Largest number of parts in one upload session.</summary>
    public int? MaxParts { get; init; }

    /// <summary>How many parts of one session may be in flight at once; 1 without <see cref="ProviderCapabilities.ParallelParts"/>. Reflects the user's parallelism setting where one exists.</summary>
    public int MaxParallelParts { get; init; } = 1;

    /// <summary>How long an idle upload session is kept by the service; <c>null</c> when unknown or unlimited.</summary>
    public TimeSpan? UploadSessionLifetime { get; init; }

    /// <summary>Largest page the listing accepts in <see cref="ListOptions.PageSize"/>.</summary>
    public int MaxListPageSize { get; init; } = 1000;

    /// <summary>
    /// Upper bound of simultaneous requests the provider wants from all callers together. The provider-neutral
    /// layer queues above it; a provider must still tolerate a brief overshoot.
    /// </summary>
    public int MaxConcurrency { get; init; } = 4;

    /// <summary>Granularity of modification times in listings. Two times closer than this are indistinguishable.</summary>
    public TimeSpan TimestampResolution { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The largest part size that satisfies these limits and does not exceed <paramref name="wanted"/>:
    /// clamped to <see cref="MinPartSize"/> and <see cref="MaxPartSize"/>, then rounded down to
    /// <see cref="PartAlignment"/> (but never below one alignment unit or the minimum).
    /// </summary>
    /// <param name="wanted">The size the caller would like, in bytes; values below 1 are treated as 1.</param>
    public long ClampPartSize(long wanted)
    {
        long alignment = Math.Max(1, PartAlignment);
        long minimum = Math.Max(1, MinPartSize);
        long size = Math.Max(wanted, minimum);
        if (MaxPartSize is { } maximum && size > maximum)
        {
            size = maximum;
        }

        long aligned = size / alignment * alignment;
        if (aligned < minimum)
        {
            aligned = (minimum + alignment - 1) / alignment * alignment;
        }

        return Math.Max(aligned, alignment);
    }
}

/// <summary>Why a name is not acceptable to a store; result of <see cref="NameRules.Check"/>.</summary>
public enum NameProblem
{
    /// <summary>The name is acceptable.</summary>
    None = 0,

    /// <summary>The name is empty.</summary>
    Empty,

    /// <summary>The name is "." or "..".</summary>
    DotName,

    /// <summary>The name is longer than <see cref="NameRules.MaxLength"/> or <see cref="NameRules.MaxUtf8Bytes"/>.</summary>
    TooLong,

    /// <summary>The name contains one of <see cref="NameRules.ForbiddenChars"/> or a control character the store rejects.</summary>
    ForbiddenCharacter,

    /// <summary>The name is one of <see cref="NameRules.ReservedNames"/>.</summary>
    ReservedName,

    /// <summary>The name matches one of <see cref="NameRules.ForbiddenPatterns"/>.</summary>
    ForbiddenPattern,

    /// <summary>The name starts with a space, or ends with a space or a dot, and the store rejects that.</summary>
    LeadingOrTrailingCharacter,
}

/// <summary>
/// The naming rules of a store, beyond what <see cref="ProviderCapabilities.CaseSensitiveNames"/> and
/// <see cref="ProviderCapabilities.DuplicateNames"/> say. These are the store's own rules; what Windows
/// allows, and how names that Windows cannot show are substituted, is decided by the virtual file system.
/// </summary>
public sealed record NameRules
{
    /// <summary>Rules of a store that accepts any non-empty name up to 255 characters without '/'.</summary>
    public static NameRules Default { get; } = new();

    /// <summary>Longest name in UTF-16 code units.</summary>
    public int MaxLength { get; init; } = 255;

    /// <summary>Longest name in UTF-8 bytes, for stores that count bytes; <c>null</c> when only <see cref="MaxLength"/> applies.</summary>
    public int? MaxUtf8Bytes { get; init; }

    /// <summary>Longest full path (or object key) in UTF-16 code units; <c>null</c> when unlimited or unknown.</summary>
    public int? MaxPathLength { get; init; }

    /// <summary>Characters the store rejects anywhere in a name. '/' is always rejected and need not be listed.</summary>
    public string ForbiddenChars { get; init; } = string.Empty;

    /// <summary>Whether characters below U+0020 and U+007F are rejected.</summary>
    public bool ForbidsControlChars { get; init; } = true;

    /// <summary>Whole names the store rejects; compared without regard to case.</summary>
    public IReadOnlyList<string> ReservedNames { get; init; } = [];

    /// <summary>
    /// Wildcard patterns of names the store refuses to keep ('*' any run of characters, '?' one character),
    /// compared without regard to case - for example the temporary-file patterns some services reject.
    /// </summary>
    public IReadOnlyList<string> ForbiddenPatterns { get; init; } = [];

    /// <summary>
    /// Whether a name may start with a space, or end with a space or a dot. The three cases can be decided
    /// one by one with <see cref="AllowsLeadingSpace"/>, <see cref="AllowsTrailingSpace"/> and
    /// <see cref="AllowsTrailingDot"/>; this flag is the answer for every case those leave <c>null</c>.
    /// </summary>
    public bool AllowsLeadingOrTrailingSpaceOrDot { get; init; } = true;

    /// <summary>Whether a name may start with a space; <c>null</c> to follow <see cref="AllowsLeadingOrTrailingSpaceOrDot"/>.</summary>
    public bool? AllowsLeadingSpace { get; init; }

    /// <summary>Whether a name may end with a space; <c>null</c> to follow <see cref="AllowsLeadingOrTrailingSpaceOrDot"/>.</summary>
    public bool? AllowsTrailingSpace { get; init; }

    /// <summary>Whether a name may end with a dot; <c>null</c> to follow <see cref="AllowsLeadingOrTrailingSpaceOrDot"/>.</summary>
    public bool? AllowsTrailingDot { get; init; }

    /// <summary>
    /// Checks one name against these rules. Pure; no allocation for acceptable names.
    /// </summary>
    /// <param name="name">The candidate name exactly as it would be sent to the store.</param>
    /// <returns><see cref="NameProblem.None"/> when acceptable, otherwise the first problem found.</returns>
    public NameProblem Check(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return NameProblem.Empty;
        }

        if (name is "." or "..")
        {
            return NameProblem.DotName;
        }

        if (name.Length > MaxLength)
        {
            return NameProblem.TooLong;
        }

        if (MaxUtf8Bytes is { } maxBytes && System.Text.Encoding.UTF8.GetByteCount(name) > maxBytes)
        {
            return NameProblem.TooLong;
        }

        foreach (char c in name)
        {
            if (c == '/' || ForbiddenChars.Contains(c) || (ForbidsControlChars && (c < ' ' || c == '\u007F')))
            {
                return NameProblem.ForbiddenCharacter;
            }
        }

        if ((name[0] == ' ' && !(AllowsLeadingSpace ?? AllowsLeadingOrTrailingSpaceOrDot))
            || (name[^1] == ' ' && !(AllowsTrailingSpace ?? AllowsLeadingOrTrailingSpaceOrDot))
            || (name[^1] == '.' && !(AllowsTrailingDot ?? AllowsLeadingOrTrailingSpaceOrDot)))
        {
            return NameProblem.LeadingOrTrailingCharacter;
        }

        foreach (string reserved in ReservedNames)
        {
            if (string.Equals(reserved, name, StringComparison.OrdinalIgnoreCase))
            {
                return NameProblem.ReservedName;
            }
        }

        foreach (string pattern in ForbiddenPatterns)
        {
            if (MatchesWildcard(pattern, name))
            {
                return NameProblem.ForbiddenPattern;
            }
        }

        return NameProblem.None;
    }

    /// <summary><c>true</c> when <see cref="Check"/> finds no problem.</summary>
    public bool IsValid(string? name) => Check(name) == NameProblem.None;

    /// <summary>
    /// Case-insensitive wildcard match over the whole of <paramref name="text"/>: '*' matches any run of
    /// characters (also none), '?' exactly one.
    /// </summary>
    public static bool MatchesWildcard(string pattern, string text)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        ArgumentNullException.ThrowIfNull(text);

        int p = 0;
        int t = 0;
        int starPattern = -1;
        int starText = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(text[t])) && pattern[p] != '*')
            {
                p++;
                t++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                starPattern = p++;
                starText = t;
            }
            else if (starPattern >= 0)
            {
                p = starPattern + 1;
                t = ++starText;
            }
            else
            {
                return false;
            }
        }

        while (p < pattern.Length && pattern[p] == '*')
        {
            p++;
        }

        return p == pattern.Length;
    }
}

/// <summary>
/// How the provider-neutral layer should look for remote changes on this store when the user leaves the
/// refresh interval on "automatic". These are recommendations by the provider; the user's per-drive options
/// take precedence.
/// </summary>
public sealed record ChangeDetectionHints
{
    /// <summary>
    /// Recommendations for a store without special knowledge: re-list between every 10 seconds and every
    /// 5 minutes, also on folder open, and no opinion about the length of the background queue.
    /// </summary>
    public static ChangeDetectionHints Default { get; } = new();

    /// <summary>
    /// Shortest sensible interval between two checks (change-feed polls or folder re-listings). Providers
    /// with a cheap cursor feed lower it to a few seconds.
    /// </summary>
    public TimeSpan MinInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Longest interval the adaptive schedule may stretch to while nothing changes.</summary>
    public TimeSpan MaxInterval { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Whether a folder should also be re-checked when an application opens it.</summary>
    public bool CheckOnFolderOpen { get; init; } = true;

    /// <summary>Whether cached listings should be refreshed in the background while the cached copy is served.</summary>
    public bool BackgroundRefresh { get; init; } = true;

    /// <summary>
    /// How many background refresh requests may wait before the oldest are dropped and the user is warned.
    /// <c>null</c> (the default) means the provider has no recommendation and the engine default applies
    /// (<c>EngineLimits.DefaultListingRefreshQueueLimit</c>); a provider states a number only when its
    /// service calls for a shorter or longer queue.
    /// </summary>
    public int? BackgroundQueueLimit { get; init; }

    /// <summary>How long <see cref="IChangeFeed.WaitForChangesAsync"/> should be allowed to block per call on services with long-poll.</summary>
    public TimeSpan LongPollTimeout { get; init; } = TimeSpan.FromSeconds(90);
}

/// <summary>
/// Capabilities, limits and naming rules of one provider instance. The value returned before
/// <see cref="IStorageProvider.ConnectAsync"/> completes is the family's typical profile; after a successful
/// connect it is final for that connection and reflects the server that was found and the drive's settings.
/// </summary>
public sealed record ProviderInfo
{
    /// <summary>Key of the provider family that serves the store, for example <c>webdav</c> or <c>s3</c>.</summary>
    public required string Family { get; init; }

    /// <summary>Key of the catalogue entry the drive was created from, for example <c>synology-webdav</c>; <c>null</c> when the provider was built outside the catalogue (tests).</summary>
    public string? StorageKey { get; init; }

    /// <summary>What the instance can do.</summary>
    public ProviderCapabilities Capabilities { get; init; }

    /// <summary>Numeric limits for planning transfers and listings.</summary>
    public ProviderLimits Limits { get; init; } = ProviderLimits.Default;

    /// <summary>The store's naming rules.</summary>
    public NameRules Names { get; init; } = NameRules.Default;

    /// <summary>The provider's recommendation for automatic change detection.</summary>
    public ChangeDetectionHints ChangeDetection { get; init; } = ChangeDetectionHints.Default;

    /// <summary>
    /// The digest algorithms (names from <see cref="HashAlgorithms"/>) the store reports for files, most
    /// useful first; empty without <see cref="ProviderCapabilities.ContentHash"/>.
    /// </summary>
    public IReadOnlyList<string> ContentHashAlgorithms { get; init; } = [];

    /// <summary>
    /// Free-form description of the server that was detected at connect time (product, version, platform),
    /// for diagnostics and the drive's details view; <c>null</c> when nothing was detected. Not a string key.
    /// </summary>
    public string? ServerDescription { get; init; }

    /// <summary>
    /// Which of the drive's addresses this connection uses: 0 for the primary address, n for the n-th
    /// alternate address. <c>null</c> for storage kinds without an address of their own (cloud accounts,
    /// object stores with a fixed endpoint) and before the first successful connect. Final after each
    /// <see cref="IStorageProvider.ConnectAsync"/>; the engine copies it into the drive's status.
    /// </summary>
    public int? AddressIndex { get; init; }

    /// <summary>
    /// The address the connection was actually made to, as <c>host:port</c> without scheme, path or
    /// credentials; <c>null</c> under the same conditions as <see cref="AddressIndex"/>.
    /// </summary>
    public string? Address { get; init; }

    /// <summary>Whether every flag in <paramref name="capabilities"/> is present.</summary>
    public bool Can(ProviderCapabilities capabilities) => (Capabilities & capabilities) == capabilities;

    /// <summary><c>true</c> when the store cannot be changed (<see cref="ProviderCapabilities.Write"/> is absent).</summary>
    public bool IsReadOnly => !Can(ProviderCapabilities.Write);
}
