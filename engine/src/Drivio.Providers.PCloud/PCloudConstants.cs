using System.Text.RegularExpressions;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.PCloud;

/// <summary>Fixed values of the pCloud provider, taken from the service's public developer documentation where it states them.</summary>
internal static partial class PCloudConstants
{
    /// <summary>The provider family.</summary>
    public const string Family = ProviderFamilies.PCloud;

    /// <summary>The logger category of the provider; the shared sign-in library logs below <c>pcloud.oauth</c> and <c>pcloud.http</c>.</summary>
    public const string LogCategory = "pcloud";

    /// <summary>The folder id of every account's root folder (documented: "The root folder of every user always has folderid of 0").</summary>
    public const long RootFolderId = 0;

    /// <summary>The part size the provider asks for: the documented interface states no limit of a write; 16 MiB keeps a lost part cheap.</summary>
    public const long PreferredPartSize = 16L << 20;

    /// <summary>The page size of the listings this provider cuts (the service returns a folder in one answer).</summary>
    public const int MaxListPageSize = 1000;

    /// <summary>How many requests the provider wants at once from all callers together.</summary>
    public const int MaxConcurrency = 6;

    /// <summary>How many change entries one <c>diff</c> call asks for at most.</summary>
    public const int DiffLimit = 1000;

    /// <summary>The longest time the service holds a blocking <c>diff</c> request (it answers after about a minute at the latest).</summary>
    public static readonly TimeSpan LongPollTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Time kept between the end of a blocking request and the drive's request time limit.</summary>
    public static readonly TimeSpan LongPollMargin = TimeSpan.FromSeconds(5);

    /// <summary>The longest a download link is reused for reads of the same file version.</summary>
    public static readonly TimeSpan LinkLifetime = TimeSpan.FromMinutes(30);

    /// <summary>A link is not reused when it expires within this margin.</summary>
    public static readonly TimeSpan LinkExpiryMargin = TimeSpan.FromMinutes(1);

    /// <summary>How many download links are kept at most.</summary>
    public const int LinkCacheCapacity = 512;

    /// <summary>How often the progress of a transfer is reported at most.</summary>
    public static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>How many alternative names a "keep both" rule tries before it gives up.</summary>
    public const int MaxRenameAttempts = 100;

    /// <summary>The buffer of transfers.</summary>
    public const int TransferBufferSize = 64 * 1024;

    /// <summary>The <c>file_open</c> flags of the session uploads: create (0x0040) and write (0x0002).</summary>
    public const string OpenCreateWrite = "0x0042";

    /// <summary>The <c>file_open</c> flag of a write to an existing file: write (0x0002).</summary>
    public const string OpenWrite = "0x0002";

    /// <summary>The address of the service's web interface, for the drive's address preview.</summary>
    public static readonly Uri WebUri = new("https://my.pcloud.com/");

    /// <summary>
    /// What every connection to the service can do. The service has no conditional writes, no way to set a
    /// time on an existing item and no server-held locks; everything else in the list is part of its
    /// documented interface.
    /// </summary>
    public const ProviderCapabilities Capabilities =
        ProviderCapabilities.RangedRead
        | ProviderCapabilities.Write
        | ProviderCapabilities.CaseSensitiveNames
        | ProviderCapabilities.RealFolders
        | ProviderCapabilities.AtomicFileMove
        | ProviderCapabilities.AtomicFolderMove
        | ProviderCapabilities.MoveOverwrite
        | ProviderCapabilities.EmptyFiles
        | ProviderCapabilities.PermanentDelete
        | ProviderCapabilities.ServerSideCopy
        | ProviderCapabilities.ServerSideFolderCopy
        | ProviderCapabilities.RecursiveDelete
        | ProviderCapabilities.UploadSessions
        | ProviderCapabilities.ResumableUpload
        | ProviderCapabilities.PersistentUploadSession
        | ProviderCapabilities.ModifiedTimeOnUpload
        | ProviderCapabilities.ContentHash
        | ProviderCapabilities.SpaceInfo
        | ProviderCapabilities.AccountInfo
        | ProviderCapabilities.Trash
        | ProviderCapabilities.Revisions
        | ProviderCapabilities.ShareLinks
        | ProviderCapabilities.ChangeFeed
        | ProviderCapabilities.ChangeLongPoll
        | ProviderCapabilities.StableIds;

    /// <summary>The naming rules: the service refuses '\' in names; names are compared exactly.</summary>
    public static readonly NameRules Names = new()
    {
        MaxLength = 255,
        ForbiddenChars = "\\",
        ForbidsControlChars = true,
    };

    /// <summary>The limits of a connection.</summary>
    public static readonly ProviderLimits Limits = new()
    {
        MaxFileSize = null,
        MaxSimpleUploadSize = null,
        MinPartSize = 1,
        MaxPartSize = null,
        PreferredPartSize = PreferredPartSize,
        PartAlignment = 1,
        MaxParts = null,
        MaxParallelParts = 1,
        UploadSessionLifetime = null,
        MaxListPageSize = MaxListPageSize,
        MaxConcurrency = MaxConcurrency,
        TimestampResolution = TimeSpan.FromSeconds(1),
    };

    /// <summary>The change detection the provider recommends: a cursor feed with a server-held wait.</summary>
    public static readonly ChangeDetectionHints ChangeDetection = new()
    {
        MinInterval = TimeSpan.FromSeconds(5),
        MaxInterval = TimeSpan.FromMinutes(5),
        CheckOnFolderOpen = false,
        BackgroundRefresh = true,
        LongPollTimeout = LongPollTimeout,
    };

    /// <summary>The prefix of the hidden files that hold the content of an upload session until it completes.</summary>
    public const string SessionFilePrefix = ".drivio-upload-";

    /// <summary>The suffix of the session files.</summary>
    public const string SessionFileSuffix = ".partial";

    /// <summary>The name of a new session file.</summary>
    public static string NewSessionFileName() => SessionFilePrefix + Guid.NewGuid().ToString("N") + SessionFileSuffix;

    /// <summary>Whether a name is one of the session files this provider creates; such files are left out of every listing.</summary>
    public static bool IsSessionFile(string? name) => name is not null && SessionFilePattern().IsMatch(name);

    [GeneratedRegex(@"^\.drivio-upload-[0-9a-f]{32}\.partial$", RegexOptions.CultureInvariant)]
    private static partial Regex SessionFilePattern();
}
