using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.OpenDrive;

/// <summary>
/// The fixed numbers of the provider: transfer sizes, paging, time limits. Values that come from the public
/// API guide of the service say so; the others are the provider's own choices.
/// </summary>
internal static class OpenDriveConstants
{
    /// <summary>The family key.</summary>
    public const string Family = ProviderFamilies.OpenDrive;

    /// <summary>The category of every logger of the provider; it starts with the family key.</summary>
    public const string LogCategory = ProviderFamilies.OpenDrive;

    /// <summary>
    /// Items per call of a paged folder or trash listing: the API answers at most 100 entries when the
    /// <c>offset</c> parameter is present (API guide 5.6).
    /// </summary>
    public const int ListPageSize = 100;

    /// <summary>
    /// The chunk size of uploads: 12 MiB "work with every speed limit" (API guide 12.5). Smaller when the
    /// account's upload speed limit demands it, smaller again when the service names a maximum.
    /// </summary>
    public const int DefaultChunkSize = 12 << 20;

    /// <summary>The smallest chunk the provider sends (except the last one of a file).</summary>
    public const int MinChunkSize = 256 << 10;

    /// <summary>Chunks are rounded down to this many bytes when they are derived from a speed limit.</summary>
    public const int ChunkAlignment = 64 << 10;

    /// <summary>
    /// Seconds one chunk request may take on an account with an upload speed limit, including the delay the
    /// limit adds (API guide 12.5: 900 seconds). The provider plans for 80 % of it.
    /// </summary>
    public const int ChunkRequestSeconds = 900;

    /// <summary>The response header that names the largest chunk the service accepts (API guide 12.5, 413).</summary>
    public const string MaxChunkSizeHeader = "X-OD-Max-Chunk-Size";

    /// <summary>How long the service keeps an upload that receives no data (API guide 12.7).</summary>
    public static readonly TimeSpan UploadIdleLifetime = TimeSpan.FromHours(12);

    /// <summary>Simultaneous requests the provider wants from all callers together.</summary>
    public const int MaxConcurrency = 4;

    /// <summary>Sockets per host: enough for parallel ranged reads while open streams pin a socket each.</summary>
    public const int MaxConnectionsPerServer = 16;

    /// <summary>Upload progress is reported at most this often.</summary>
    public static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>The longest name the service accepts (API guide 5.10, 4.16).</summary>
    public const int MaxNameLength = 255;

    /// <summary>Characters the service refuses in names, besides '/' (API guide 5.10).</summary>
    public const string ForbiddenNameCharacters = "\\:*?\"<>|";

    /// <summary>How many free names the "keep both" rule tries before it gives up.</summary>
    public const int MaxRenameAttempts = 100;

    /// <summary>How often a sign-in asks again for a two-step verification code after a rejected one.</summary>
    public const int MaxCodeAttempts = 3;

    /// <summary>
    /// A session that answered within this time is considered alive by a keep-alive that is not forced; older
    /// ones are checked with the service.
    /// </summary>
    public static readonly TimeSpan KeepAliveInterval = TimeSpan.FromMinutes(5);

    /// <summary>Time limit of the clean-up that follows a failed or cancelled upload.</summary>
    public static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The largest edge of a thumbnail the service renders (API guide 4.6).</summary>
    public const int ThumbnailMaxPixels = 256;

    /// <summary>The longest error body that is read.</summary>
    public const int MaxErrorBodyBytes = 16 * 1024;

    /// <summary>The name prefix of the temporary folder a copy inside one folder passes through.</summary>
    public const string CopyStagingPrefix = ".drivio-copy-";

    /// <summary>The handle text of the account's root folder ("0" in the API).</summary>
    public const string RootFolderId = "0";

    /// <summary>
    /// What a connection to the service can do, before the account's version setting is known.
    /// <see cref="ProviderCapabilities.Revisions"/> is added when the account keeps versions.
    /// </summary>
    public const ProviderCapabilities BaseCapabilities =
        ProviderCapabilities.RangedRead
        | ProviderCapabilities.Write
        | ProviderCapabilities.RealFolders
        | ProviderCapabilities.AtomicFileMove
        | ProviderCapabilities.AtomicFolderMove
        | ProviderCapabilities.EmptyFiles
        | ProviderCapabilities.PermanentDelete
        | ProviderCapabilities.ServerSideCopy
        | ProviderCapabilities.ServerSideFolderCopy
        | ProviderCapabilities.RecursiveDelete
        | ProviderCapabilities.UploadSessions
        | ProviderCapabilities.ResumableUpload
        | ProviderCapabilities.SetModifiedTime
        | ProviderCapabilities.ModifiedTimeOnUpload
        | ProviderCapabilities.ContentHash
        | ProviderCapabilities.SpaceInfo
        | ProviderCapabilities.AccountInfo
        | ProviderCapabilities.Trash
        | ProviderCapabilities.ShareLinks
        | ProviderCapabilities.Thumbnails
        | ProviderCapabilities.FolderVersion
        | ProviderCapabilities.StableIds;

    /// <summary>The naming rules of the service.</summary>
    public static NameRules Names { get; } = new()
    {
        MaxLength = MaxNameLength,
        ForbiddenChars = ForbiddenNameCharacters,
        ForbidsControlChars = true,
        AllowsLeadingOrTrailingSpaceOrDot = false,
    };
}
