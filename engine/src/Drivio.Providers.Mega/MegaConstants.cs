using Drivio.Core.Providers;
using Drivio.Core.Storage;
using C = Drivio.Core.Storage.ProviderCapabilities;

namespace Drivio.Providers.Mega;

/// <summary>The fixed facts of the provider: hosts, capabilities, limits, naming rules and protocol constants.</summary>
internal static class MegaConstants
{
    /// <summary>The provider family.</summary>
    public const string Family = ProviderFamilies.Mega;

    /// <summary>The log category of the provider (starts with the family key, as the context asks).</summary>
    public const string LogCategory = Family + ".provider";

    /// <summary>The command interface of the service, used when the catalogue entry names no other.</summary>
    public static readonly Uri DefaultApiEndpoint = new("https://g.api.mega.co.nz/");

    /// <summary>The service's web interface, for the drive card.</summary>
    public static readonly Uri WebUri = new("https://mega.nz/");

    /// <summary>The address public links are built on.</summary>
    public const string LinkBase = "https://mega.nz/";

    /// <summary>What a connected account offers.</summary>
    public const C Capabilities = C.RangedRead | C.Write | C.RealFolders | C.AtomicFileMove | C.AtomicFolderMove
        | C.EmptyFiles | C.PermanentDelete | C.CaseSensitiveNames | C.DuplicateNames | C.RecursiveDelete
        | C.UploadSessions | C.ResumableUpload | C.SetModifiedTime | C.ModifiedTimeOnUpload | C.SpaceInfo
        | C.AccountInfo | C.Trash | C.ShareLinks | C.ChangeFeed | C.ChangeLongPoll | C.StableIds
        | C.ClientSideEncryption;

    /// <summary>The part size of upload sessions when the caller has no preference: 16 MiB.</summary>
    public const long PreferredPartSize = 16L << 20;

    /// <summary>The largest body of one request to an upload server; a part is sent in pieces of at most this size, cut at chunk boundaries.</summary>
    public const int MaxUploadRequestBytes = 8 << 20;

    /// <summary>The size of one block of a streaming transfer (encryption, decryption and progress steps).</summary>
    public const int TransferBlockSize = 64 * 1024;

    /// <summary>How many entries a listing page holds at most; listings are answered from the local copy of the tree.</summary>
    public const int MaxListPageSize = 1000;

    /// <summary>How long a download address handed out by the service is reused before a fresh one is asked for.</summary>
    public static readonly TimeSpan DownloadUrlLifetime = TimeSpan.FromMinutes(20);

    /// <summary>How often a request the service answered with "try again" (EAGAIN) is repeated, and the first pause.</summary>
    public const int MaxAgainAttempts = 4;

    /// <summary>The first pause after "try again"; it doubles with each attempt.</summary>
    public static readonly TimeSpan FirstAgainDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>How many times a rejected two-factor code or prompted password may be entered again.</summary>
    public const int MaxPromptAttempts = 3;

    /// <summary>The PBKDF2 iteration count of version-2 accounts.</summary>
    public const int Pbkdf2Iterations = 100_000;

    /// <summary>The length of a session id in bytes, as carried in the RSA-encrypted session answer.</summary>
    public const int SessionIdLength = 43;

    /// <summary>The upper bound of the wait for changes per request, below the transport's own limits.</summary>
    public static readonly TimeSpan MaxWaitRequest = TimeSpan.FromMinutes(5);

    /// <summary>Limits of a connected account.</summary>
    public static ProviderLimits Limits { get; } = new()
    {
        MaxSimpleUploadSize = null,
        MinPartSize = 1,
        PartAlignment = 1,
        PreferredPartSize = PreferredPartSize,
        MaxParallelParts = 1,
        MaxListPageSize = MaxListPageSize,
        MaxConcurrency = 4,
        TimestampResolution = TimeSpan.FromSeconds(1),
    };

    /// <summary>
    /// The naming rules: the service accepts any name that is not empty and contains no '/'; names are compared
    /// exactly and several children of one folder may carry the same name.
    /// </summary>
    public static NameRules Names { get; } = new()
    {
        MaxLength = 255,
        ForbidsControlChars = true,
    };

    /// <summary>
    /// The change feed is a cursor over the account's action packets with a server-held wait: a few seconds
    /// between checks are enough.
    /// </summary>
    public static ChangeDetectionHints ChangeDetection { get; } = new()
    {
        MinInterval = TimeSpan.FromSeconds(2),
        MaxInterval = TimeSpan.FromMinutes(5),
        CheckOnFolderOpen = false,
        BackgroundRefresh = true,
        LongPollTimeout = TimeSpan.FromSeconds(90),
    };
}

/// <summary>The node types of the service.</summary>
internal static class MegaNodeType
{
    /// <summary>A file.</summary>
    public const int File = 0;

    /// <summary>A folder.</summary>
    public const int Folder = 1;

    /// <summary>The root of the account's own files ("Cloud Drive").</summary>
    public const int Root = 2;

    /// <summary>The inbox of the account.</summary>
    public const int Inbox = 3;

    /// <summary>The rubbish bin of the account.</summary>
    public const int Rubbish = 4;
}
