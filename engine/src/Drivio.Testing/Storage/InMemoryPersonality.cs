using Drivio.Core.Storage;

namespace Drivio.Testing.Storage;

/// <summary>How the in-memory store hands out item handles.</summary>
public enum InMemoryAddressing
{
    /// <summary>Handles are remote paths; a move or rename gives the item and everything below it new handles.</summary>
    Path = 0,

    /// <summary>Handles are opaque identifiers issued by the store.</summary>
    Id = 1,
}

/// <summary>
/// The shape of the storage an <see cref="InMemoryStorageProvider"/> imitates: how items are addressed, how
/// names are matched, which optional members and features exist, and the limits that go with them.
/// </summary>
/// <remarks>
/// A personality is plain data. The provider derives its <see cref="ProviderInfo"/> from it and behaves
/// accordingly: a member whose switch is off answers as the contract prescribes for a missing capability.
/// The presets (<see cref="PathAddressed"/>, <see cref="IdAddressed"/>, <see cref="CaseInsensitive"/>,
/// <see cref="ObjectStore"/>, <see cref="LegacyFileTransfer"/>, <see cref="Minimal"/>, <see cref="Full"/>)
/// imitate the main provider shapes; sizes in them are scaled down so that tests stay quick.
/// </remarks>
public sealed record InMemoryPersonality
{
    /// <summary>A short name for test output.</summary>
    public string Name { get; init; } = "custom";

    /// <summary>Path handles or identifier handles.</summary>
    public InMemoryAddressing Addressing { get; init; }

    /// <summary>Names differing only in letter case are different items.</summary>
    public bool CaseSensitiveNames { get; init; } = true;

    /// <summary>Several children of one folder may carry the same name. Needs <see cref="InMemoryAddressing.Id"/>.</summary>
    public bool DuplicateNames { get; init; }

    /// <summary>Identifier handles survive rename and move. Needs <see cref="InMemoryAddressing.Id"/>; without it a move re-issues the identifiers of the subtree.</summary>
    public bool StableIds { get; init; }

    /// <summary>The store refuses every change.</summary>
    public bool ReadOnly { get; init; }

    /// <summary>A read can start at any offset.</summary>
    public bool RangedRead { get; init; } = true;

    /// <summary>Reported as <see cref="ProviderCapabilities.RandomWrite"/>; enables <see cref="IRandomWriteOperations.WriteAtAsync"/> and <see cref="IRandomWriteOperations.SetLengthAsync"/>.</summary>
    public bool RandomWrite { get; init; }

    /// <summary>Reported as <see cref="ProviderCapabilities.Append"/>; enables <see cref="IRandomWriteOperations.AppendAsync"/>.</summary>
    public bool Append { get; init; }

    /// <summary>Reported as <see cref="ProviderCapabilities.RealFolders"/>.</summary>
    public bool RealFolders { get; init; } = true;

    /// <summary>Reported as <see cref="ProviderCapabilities.AtomicFileMove"/>.</summary>
    public bool AtomicFileMove { get; init; } = true;

    /// <summary>Reported as <see cref="ProviderCapabilities.AtomicFolderMove"/>.</summary>
    public bool AtomicFolderMove { get; init; } = true;

    /// <summary>Reported as <see cref="ProviderCapabilities.MoveOverwrite"/>.</summary>
    public bool MoveOverwrite { get; init; } = true;

    /// <summary>Reported as <see cref="ProviderCapabilities.RecursiveDelete"/>.</summary>
    public bool RecursiveDelete { get; init; } = true;

    /// <summary>A file of length zero can be stored.</summary>
    public bool EmptyFiles { get; init; } = true;

    /// <summary>Files can be copied on the server.</summary>
    public bool ServerSideCopy { get; init; }

    /// <summary>Folders can be copied on the server, with everything below.</summary>
    public bool ServerSideFolderCopy { get; init; }

    /// <summary>A one-shot upload works without a length.</summary>
    public bool UploadUnknownLength { get; init; }

    /// <summary>Upload sessions exist.</summary>
    public bool UploadSessions { get; init; }

    /// <summary>A session continues after a dropped connection.</summary>
    public bool ResumableUpload { get; init; }

    /// <summary>A session has a resume token and can be re-attached by another provider instance on the same store.</summary>
    public bool PersistentUploadSession { get; init; }

    /// <summary>Parts of a session may be sent concurrently and out of order.</summary>
    public bool ParallelParts { get; init; }

    /// <summary>The part size every session dictates; <see langword="null"/> lets the caller choose.</summary>
    public long? SessionPartSize { get; init; }

    /// <summary>The <c>IfVersion</c> options of upload, move and delete are enforced.</summary>
    public bool ConditionalWrite { get; init; }

    /// <summary>Items carry a version token. Without it <see cref="StorageItem.Version"/> is <see langword="null"/> and preconditions are ignored.</summary>
    public bool ItemVersions { get; init; } = true;

    /// <summary>Files carry a separate content version next to the item version.</summary>
    public bool SeparateContentVersion { get; init; }

    /// <summary>The modification time of an existing item can be set.</summary>
    public bool SetModifiedTime { get; init; }

    /// <summary>The creation time of an existing item can be set (and is taken from an upload).</summary>
    public bool SetCreatedTime { get; init; }

    /// <summary>An upload stores the modification time it is given.</summary>
    public bool ModifiedTimeOnUpload { get; init; }

    /// <summary>Items report a creation time.</summary>
    public bool ReportsCreatedTime { get; init; } = true;

    /// <summary>The digest algorithms reported for files (<see cref="Drivio.Core.Storage.HashAlgorithms.Md5"/>, <c>Sha1</c>, <c>Sha256</c>); empty for none.</summary>
    public IReadOnlyList<string> HashAlgorithms { get; init; } = [];

    /// <summary>Capacity figures are reported.</summary>
    public bool SpaceInfo { get; init; }

    /// <summary>The signed-in account is reported.</summary>
    public bool AccountInfo { get; init; }

    /// <summary>The store has a trash and <see cref="ITrashOperations"/>.</summary>
    public bool Trash { get; init; }

    /// <summary>With <see cref="Trash"/>: the ordinary delete lands in the trash.</summary>
    public bool DeleteGoesToTrash { get; init; } = true;

    /// <summary>What the trash offers. Default: everything.</summary>
    public TrashActions TrashActions { get; init; } =
        TrashActions.List | TrashActions.Restore | TrashActions.RestoreElsewhere | TrashActions.DeleteItem | TrashActions.Empty;

    /// <summary><see cref="DeleteMode.Permanent"/> works.</summary>
    public bool PermanentDelete { get; init; } = true;

    /// <summary>Earlier versions are kept: <see cref="IRevisionOperations"/>.</summary>
    public bool Revisions { get; init; }

    /// <summary>Share links exist: <see cref="IShareLinkOperations"/>.</summary>
    public bool ShareLinks { get; init; }

    /// <summary>Items have a web address.</summary>
    public bool WebLinks { get; init; }

    /// <summary>Server-side locks exist: <see cref="IFileLockOperations"/>.</summary>
    public bool Locking { get; init; }

    /// <summary>With <see cref="Locking"/>: this account may remove locks of others.</summary>
    public bool BreakLocks { get; init; }

    /// <summary>Check-out and check-in exist: <see cref="ICheckOutOperations"/>.</summary>
    public bool CheckOut { get; init; }

    /// <summary>With <see cref="CheckOut"/>: files accept new content only while checked out by the caller.</summary>
    public bool CheckOutRequired { get; init; }

    /// <summary>Multi-item operations exist: <see cref="IBulkOperations"/>.</summary>
    public bool BulkOperations { get; init; }

    /// <summary>Which multi-item operations exist. Default: all three.</summary>
    public BulkActions BulkActions { get; init; } = BulkActions.Copy | BulkActions.Move | BulkActions.Delete;

    /// <summary>Thumbnails exist for image files: <see cref="IThumbnailSource"/>.</summary>
    public bool Thumbnails { get; init; }

    /// <summary>Service commands exist: <see cref="ICustomCommands"/>.</summary>
    public bool CustomCommands { get; init; }

    /// <summary>A change feed exists.</summary>
    public bool ChangeFeed { get; init; }

    /// <summary>The feed's wait returns as soon as something changed.</summary>
    public bool ChangeLongPoll { get; init; }

    /// <summary>Feed entries carry the item's current state.</summary>
    public bool ChangesIncludeItems { get; init; } = true;

    /// <summary>The largest number of changes in one batch of the feed.</summary>
    public int ChangeBatchSize { get; init; } = 100;

    /// <summary>A folder's version changes with its direct children.</summary>
    public bool FolderVersion { get; init; }

    /// <summary>A folder's version changes with anything below it.</summary>
    public bool RecursiveFolderVersion { get; init; }

    /// <summary>A listing can be resumed with a continuation token.</summary>
    public bool ListContinuation { get; init; } = true;

    /// <summary>The page size of a listing that does not ask for one.</summary>
    public int DefaultListPageSize { get; init; } = 200;

    /// <summary>The numeric limits reported and enforced.</summary>
    public ProviderLimits Limits { get; init; } = ProviderLimits.Default;

    /// <summary>The naming rules reported and enforced.</summary>
    public NameRules Names { get; init; } = NameRules.Default;

    /// <summary>The change-detection recommendation reported.</summary>
    public ChangeDetectionHints ChangeDetection { get; init; } = ChangeDetectionHints.Default;

    /// <summary>Path handles, exact names, atomic moves, server-side copy, settable times, locks, capacity and in-place writes (ranges, appends, length changes); time stamps of whole seconds. No sessions, no change feed.</summary>
    public static InMemoryPersonality PathAddressed { get; } = new()
    {
        Name = "path-addressed",
        Addressing = InMemoryAddressing.Path,
        RandomWrite = true,
        Append = true,
        ServerSideCopy = true,
        ServerSideFolderCopy = true,
        UploadUnknownLength = true,
        ConditionalWrite = true,
        SetModifiedTime = true,
        ModifiedTimeOnUpload = true,
        SpaceInfo = true,
        Locking = true,
        Limits = ProviderLimits.Default with { TimestampResolution = TimeSpan.FromSeconds(1), MaxListPageSize = 1000 },
    };

    /// <summary>Identifier handles that survive moves, duplicate names, sessions that can be resumed, change feed with long poll, trash, versions, links, thumbnails, account and capacity.</summary>
    public static InMemoryPersonality IdAddressed { get; } = new()
    {
        Name = "id-addressed",
        Addressing = InMemoryAddressing.Id,
        DuplicateNames = true,
        StableIds = true,
        ServerSideCopy = true,
        UploadSessions = true,
        ResumableUpload = true,
        PersistentUploadSession = true,
        SeparateContentVersion = true,
        SetModifiedTime = true,
        SetCreatedTime = true,
        ModifiedTimeOnUpload = true,
        HashAlgorithms = [Drivio.Core.Storage.HashAlgorithms.Md5, Drivio.Core.Storage.HashAlgorithms.Sha256],
        SpaceInfo = true,
        AccountInfo = true,
        Trash = true,
        Revisions = true,
        ShareLinks = true,
        WebLinks = true,
        Thumbnails = true,
        CustomCommands = true,
        ChangeFeed = true,
        ChangeLongPoll = true,
        Limits = ProviderLimits.Default with
        {
            MaxSimpleUploadSize = 1L << 20,
            MinPartSize = 64L << 10,
            PartAlignment = 64L << 10,
            PreferredPartSize = 512L << 10,
            UploadSessionLifetime = TimeSpan.FromDays(7),
            TimestampResolution = TimeSpan.FromMilliseconds(1),
            MaxListPageSize = 1000,
            MaxConcurrency = 8,
        },
        ChangeDetection = ChangeDetectionHints.Default with { MinInterval = TimeSpan.FromSeconds(2) },
    };

    /// <summary>Identifier handles, names matched without regard to case and no duplicates, stricter name rules, conditional writes, aligned session parts, check-out, bulk operations.</summary>
    public static InMemoryPersonality CaseInsensitive { get; } = new()
    {
        Name = "case-insensitive",
        Addressing = InMemoryAddressing.Id,
        CaseSensitiveNames = false,
        StableIds = true,
        ServerSideCopy = true,
        ServerSideFolderCopy = true,
        UploadSessions = true,
        ResumableUpload = true,
        PersistentUploadSession = true,
        SessionPartSize = 320L << 10,
        ConditionalWrite = true,
        SetModifiedTime = true,
        SetCreatedTime = true,
        ModifiedTimeOnUpload = true,
        HashAlgorithms = [Drivio.Core.Storage.HashAlgorithms.Sha1],
        SpaceInfo = true,
        AccountInfo = true,
        Trash = true,
        TrashActions = TrashActions.List | TrashActions.Restore | TrashActions.DeleteItem,
        Revisions = true,
        ShareLinks = true,
        WebLinks = true,
        Locking = true,
        CheckOut = true,
        BulkOperations = true,
        ChangeFeed = true,
        FolderVersion = true,
        RecursiveFolderVersion = true,
        Limits = ProviderLimits.Default with
        {
            MaxSimpleUploadSize = 4L << 20,
            MinPartSize = 320L << 10,
            PartAlignment = 320L << 10,
            PreferredPartSize = 640L << 10,
            MaxFileSize = 1L << 40,
            UploadSessionLifetime = TimeSpan.FromDays(1),
            TimestampResolution = TimeSpan.FromSeconds(1),
            MaxListPageSize = 200,
        },
        Names = NameRules.Default with
        {
            MaxLength = 255,
            MaxPathLength = 400,
            ForbiddenChars = "\"*:<>?\\|",
            ReservedNames = ["CON", "PRN", "AUX", "NUL", ".lock", "desktop.ini"],
            ForbiddenPatterns = ["~$*"],
            AllowsLeadingOrTrailingSpaceOrDot = false,
        },
    };

    /// <summary>A flat key space: path handles, exact names, no atomic moves, parallel multi-part sessions with a minimum part size and a part limit, digests, bulk delete. No times to set, no capacity.</summary>
    public static InMemoryPersonality ObjectStore { get; } = new()
    {
        Name = "object-store",
        Addressing = InMemoryAddressing.Path,
        RealFolders = false,
        AtomicFileMove = false,
        AtomicFolderMove = false,
        MoveOverwrite = false,
        RecursiveDelete = false,
        ServerSideCopy = true,
        UploadSessions = true,
        ResumableUpload = true,
        PersistentUploadSession = true,
        ParallelParts = true,
        ConditionalWrite = true,
        ReportsCreatedTime = false,
        HashAlgorithms = [Drivio.Core.Storage.HashAlgorithms.Md5],
        BulkOperations = true,
        BulkActions = BulkActions.Delete,
        Limits = ProviderLimits.Default with
        {
            MaxSimpleUploadSize = 2L << 20,
            MinPartSize = 256L << 10,
            MaxPartSize = 8L << 20,
            PreferredPartSize = 1L << 20,
            MaxParts = 10_000,
            MaxParallelParts = 4,
            TimestampResolution = TimeSpan.FromSeconds(1),
            MaxListPageSize = 1000,
            MaxConcurrency = 16,
        },
        Names = NameRules.Default with { MaxLength = 1024, MaxUtf8Bytes = 1024, MaxPathLength = 1024, ForbidsControlChars = false },
    };

    /// <summary>The least capable writable shape: path handles, whole-file reads only, no copy, no sessions, no digests, no capacity; settable modification time in whole seconds.</summary>
    public static InMemoryPersonality LegacyFileTransfer { get; } = new()
    {
        Name = "legacy-file-transfer",
        Addressing = InMemoryAddressing.Path,
        RangedRead = false,
        MoveOverwrite = false,
        RecursiveDelete = false,
        UploadUnknownLength = true,
        ItemVersions = false,
        SetModifiedTime = true,
        ReportsCreatedTime = false,
        ListContinuation = false,
        Limits = ProviderLimits.Default with { TimestampResolution = TimeSpan.FromSeconds(1), MaxConcurrency = 2 },
    };

    /// <summary>Nothing optional at all: listing, whole-file reads with ranges, one-shot uploads of known length, folders, move, delete.</summary>
    public static InMemoryPersonality Minimal { get; } = new()
    {
        Name = "minimal",
        Addressing = InMemoryAddressing.Path,
        EmptyFiles = false,
        PermanentDelete = true,
    };

    /// <summary>Every optional member and feature switched on, with identifier handles; what the fake engine uses.</summary>
    public static InMemoryPersonality Full { get; } = IdAddressed with
    {
        Name = "full",
        DuplicateNames = false,
        ServerSideFolderCopy = true,
        UploadUnknownLength = true,
        ConditionalWrite = true,
        Locking = true,
        BreakLocks = true,
        CheckOut = true,
        BulkOperations = true,
        FolderVersion = true,
    };

    /// <summary>The capability flags this personality reports.</summary>
    /// <returns>The flags, exactly those whose switch is on.</returns>
    public ProviderCapabilities GetCapabilities()
    {
        ProviderCapabilities flags = ProviderCapabilities.None;
        Add(RangedRead, ProviderCapabilities.RangedRead);
        Add(!ReadOnly, ProviderCapabilities.Write);
        Add(CaseSensitiveNames, ProviderCapabilities.CaseSensitiveNames);
        Add(DuplicateNames, ProviderCapabilities.DuplicateNames);
        Add(RealFolders, ProviderCapabilities.RealFolders);
        Add(AtomicFileMove, ProviderCapabilities.AtomicFileMove);
        Add(AtomicFolderMove, ProviderCapabilities.AtomicFolderMove);
        Add(MoveOverwrite, ProviderCapabilities.MoveOverwrite);
        Add(ServerSideCopy, ProviderCapabilities.ServerSideCopy);
        Add(ServerSideCopy && ServerSideFolderCopy, ProviderCapabilities.ServerSideFolderCopy);
        Add(RecursiveDelete, ProviderCapabilities.RecursiveDelete);
        Add(EmptyFiles, ProviderCapabilities.EmptyFiles);
        Add(UploadUnknownLength, ProviderCapabilities.UploadUnknownLength);
        Add(UploadSessions, ProviderCapabilities.UploadSessions);
        Add(UploadSessions && ResumableUpload, ProviderCapabilities.ResumableUpload);
        Add(UploadSessions && PersistentUploadSession, ProviderCapabilities.PersistentUploadSession);
        Add(UploadSessions && ParallelParts, ProviderCapabilities.ParallelParts);
        Add(RandomWrite, ProviderCapabilities.RandomWrite);
        Add(Append, ProviderCapabilities.Append);
        Add(ConditionalWrite && ItemVersions, ProviderCapabilities.ConditionalWrite);
        Add(SetModifiedTime, ProviderCapabilities.SetModifiedTime);
        Add(SetCreatedTime, ProviderCapabilities.SetCreatedTime);
        Add(ModifiedTimeOnUpload, ProviderCapabilities.ModifiedTimeOnUpload);
        Add(HashAlgorithms.Count > 0, ProviderCapabilities.ContentHash);
        Add(SpaceInfo, ProviderCapabilities.SpaceInfo);
        Add(AccountInfo, ProviderCapabilities.AccountInfo);
        Add(Trash, ProviderCapabilities.Trash);
        Add(PermanentDelete || !Trash, ProviderCapabilities.PermanentDelete);
        Add(Revisions, ProviderCapabilities.Revisions);
        Add(ShareLinks, ProviderCapabilities.ShareLinks);
        Add(WebLinks, ProviderCapabilities.WebLinks);
        Add(Locking, ProviderCapabilities.Locking);
        Add(CheckOut, ProviderCapabilities.CheckOut);
        Add(BulkOperations, ProviderCapabilities.BulkOperations);
        Add(Thumbnails, ProviderCapabilities.Thumbnails);
        Add(CustomCommands, ProviderCapabilities.CustomCommands);
        Add(ChangeFeed, ProviderCapabilities.ChangeFeed);
        Add(ChangeFeed && ChangeLongPoll, ProviderCapabilities.ChangeLongPoll);
        Add(FolderVersion && ItemVersions, ProviderCapabilities.FolderVersion);
        Add(RecursiveFolderVersion && ItemVersions, ProviderCapabilities.RecursiveFolderVersion);
        Add(Addressing == InMemoryAddressing.Id && StableIds, ProviderCapabilities.StableIds);
        return flags;

        void Add(bool condition, ProviderCapabilities flag)
        {
            if (condition)
            {
                flags |= flag;
            }
        }
    }

    /// <summary>Checks that the switches do not contradict each other.</summary>
    /// <exception cref="ArgumentException">Duplicate names or stable identifiers are combined with path handles, or a limit is unusable.</exception>
    public void Validate()
    {
        if (Addressing == InMemoryAddressing.Path && (DuplicateNames || StableIds))
        {
            throw new ArgumentException("Duplicate names and stable identifiers need identifier handles.");
        }

        if (DefaultListPageSize < 1 || Limits.MaxListPageSize < 1 || ChangeBatchSize < 1)
        {
            throw new ArgumentException("Page and batch sizes must be positive.");
        }

        foreach (string algorithm in HashAlgorithms)
        {
            if (algorithm is not (Drivio.Core.Storage.HashAlgorithms.Md5 or Drivio.Core.Storage.HashAlgorithms.Sha1
                or Drivio.Core.Storage.HashAlgorithms.Sha256))
            {
                throw new ArgumentException($"The in-memory store cannot compute '{algorithm}' digests.");
            }
        }
    }

    /// <summary>Returns <see cref="Name"/>, so that a personality reads well as test data.</summary>
    public override string ToString() => Name;
}
