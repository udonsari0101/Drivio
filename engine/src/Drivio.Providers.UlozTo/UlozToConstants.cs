using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.UlozTo;

/// <summary>
/// Fixed values of the Uloz.to provider. Values the service's public API description (the OpenAPI document
/// served at <c>/v5/open-api/public</c>) or its resumable-upload guide state are marked "documented"; the
/// others are this provider's own choices.
/// </summary>
internal static class UlozToConstants
{
    /// <summary>The provider family.</summary>
    public const string Family = ProviderFamilies.UlozTo;

    /// <summary>The logger category of the provider; the shared HTTP pipeline logs below <c>uloz-to.http</c>.</summary>
    public const string LogCategory = "uloz-to";

    /// <summary>
    /// The key of the application registration that carries the service's API key (sent as <c>X-Auth-Token</c>):
    /// <see cref="ApplicationKeys.UlozTo"/>, which the catalogue entry names, so the engine passes it through
    /// <see cref="ProviderContext.Application"/>.
    /// </summary>
    public const string ApplicationKey = ApplicationKeys.UlozTo;

    /// <summary>The field of the registration that holds the API key (<see cref="ApplicationFieldKeys.ApiKey"/>; <see cref="ApiKeyFallbackFields"/> are read too).</summary>
    public const string ApiKeyField = ApplicationFieldKeys.ApiKey;

    /// <summary>
    /// Other registration fields an API key is accepted from, in order, when <see cref="ApiKeyField"/> is empty:
    /// registrations stored before the catalogue named the API-key field.
    /// </summary>
    public static readonly IReadOnlyList<string> ApiKeyFallbackFields = [ApplicationFieldKeys.ApplicationId, ApplicationFieldKeys.ClientId];

    /// <summary>Documented: the resumable upload accepts only these chunk sizes (4 MiB, 32 MiB, 128 MiB).</summary>
    public static readonly IReadOnlyList<long> ChunkSizes = [4L << 20, 32L << 20, 128L << 20];

    /// <summary>Files up to this size use 4 MiB chunks; a lost chunk stays cheap.</summary>
    public const long SmallChunkLimit = 512L << 20;

    /// <summary>Files up to this size use 32 MiB chunks; larger ones 128 MiB.</summary>
    public const long MediumChunkLimit = 32L << 30;

    /// <summary>
    /// The largest body sent in one request (the single-request upload of the service's upload guide). The guide
    /// states no limit, but such a body cannot be resumed; larger files go through the resumable upload.
    /// </summary>
    public const long MaxSimpleUploadSize = 64L << 20;

    /// <summary>Documented: the folder listing returns at most 500 entries per request (the file listing 1000).</summary>
    public const int MaxFolderPageSize = 500;

    /// <summary>Documented: the file listing returns at most 1000 entries per request.</summary>
    public const int MaxFilePageSize = 1000;

    /// <summary>Documented: bulk operations take at most 1000 slugs.</summary>
    public const int MaxBulkSlugs = 1000;

    /// <summary>How many requests the provider wants at once (the service rate-limits without publishing numbers).</summary>
    public const int MaxConcurrency = 4;

    /// <summary>The batch file id of the single file every upload batch of this provider carries.</summary>
    public const int BatchFileId = 1;

    /// <summary>
    /// A user session is renewed this long before the validity the service announced runs out: the engine's
    /// token refresh lead (<see cref="Drivio.Core.FileSystem.EngineLimits.TokenRefreshLeadSeconds"/>).
    /// </summary>
    public static readonly TimeSpan SessionRenewMargin = TimeSpan.FromSeconds(Drivio.Core.FileSystem.EngineLimits.TokenRefreshLeadSeconds);

    /// <summary>A download link is not reused when it expires within this margin.</summary>
    public static readonly TimeSpan LinkExpiryMargin = TimeSpan.FromMinutes(2);

    /// <summary>The longest a download link is reused, whatever validity the service announced.</summary>
    public static readonly TimeSpan MaxLinkReuse = TimeSpan.FromMinutes(60);

    /// <summary>How many download links are kept at most.</summary>
    public const int LinkCacheCapacity = 1024;

    /// <summary>An upload link is renewed when it expires within this margin.</summary>
    public static readonly TimeSpan UploadRenewMargin = TimeSpan.FromMinutes(30);

    /// <summary>First wait between two status polls of a finished resumable upload.</summary>
    public static readonly TimeSpan StatusPollFirstDelay = TimeSpan.FromMilliseconds(200);

    /// <summary>Longest wait between two status polls of a resumable upload.</summary>
    public static readonly TimeSpan StatusPollMaxDelay = TimeSpan.FromSeconds(2);

    /// <summary>The longest the service may take to assemble an uploaded file before the completion is reported as transient.</summary>
    public static readonly TimeSpan StatusPollLimit = TimeSpan.FromMinutes(10);

    /// <summary>How often the progress of a transfer is reported at most.</summary>
    public static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>How many alternative names a "keep both" rule tries before it gives up.</summary>
    public const int MaxRenameAttempts = 100;

    /// <summary>How many times connect asks for credentials after the service rejected them.</summary>
    public const int MaxCredentialPrompts = 3;

    /// <summary>The buffer of transfers.</summary>
    public const int TransferBufferSize = 64 * 1024;

    /// <summary>Documented: the "realm" every file of this API belongs to.</summary>
    public const string Realm = "ulozto";

    /// <summary>The address of the service's web interface, for the drive's address preview.</summary>
    public static readonly Uri WebUri = new("https://uloz.to/");

    /// <summary>
    /// What every connection to the service can do. The service keeps no versions, has no conditional writes,
    /// no way to set times and no locks; a folder rename plus move takes two calls; a folder cannot be copied.
    /// Files are addressed by slugs that survive rename and move.
    /// </summary>
    public const ProviderCapabilities Capabilities =
        ProviderCapabilities.RangedRead
        | ProviderCapabilities.Write
        | ProviderCapabilities.RealFolders
        | ProviderCapabilities.AtomicFileMove
        | ProviderCapabilities.ServerSideCopy
        | ProviderCapabilities.RecursiveDelete
        | ProviderCapabilities.UploadSessions
        | ProviderCapabilities.ResumableUpload
        | ProviderCapabilities.PersistentUploadSession
        | ProviderCapabilities.ContentHash
        | ProviderCapabilities.SpaceInfo
        | ProviderCapabilities.AccountInfo
        | ProviderCapabilities.Trash
        | ProviderCapabilities.PermanentDelete
        | ProviderCapabilities.StableIds;

    /// <summary>The limits of every connection.</summary>
    public static readonly ProviderLimits Limits = new()
    {
        MaxSimpleUploadSize = MaxSimpleUploadSize,
        MinPartSize = ChunkSizes[0],
        MaxPartSize = ChunkSizes[^1],
        PreferredPartSize = ChunkSizes[0],
        PartAlignment = ChunkSizes[0],
        MaxParallelParts = 1,
        MaxListPageSize = MaxFolderPageSize,
        MaxConcurrency = MaxConcurrency,
        TimestampResolution = TimeSpan.FromSeconds(1),
    };

    /// <summary>
    /// Documented: names are 1 to 255 characters. The backslash is refused by the service (stated by public
    /// clients of the service, not by its API description).
    /// </summary>
    public static readonly NameRules Names = new()
    {
        MaxLength = 255,
        ForbiddenChars = "\\",
    };

    /// <summary>The chunk size of a resumable upload of <paramref name="totalLength"/> bytes.</summary>
    /// <param name="totalLength">The file's size.</param>
    public static long ChooseChunkSize(long totalLength) =>
        totalLength <= SmallChunkLimit ? ChunkSizes[0] : totalLength <= MediumChunkLimit ? ChunkSizes[1] : ChunkSizes[2];
}
