using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.DirectCloud;

/// <summary>
/// Fixed facts of the service's REST interface for third-party applications, taken from its public API
/// reference (the OpenAPI document "DirectCloud API Reference for 3rd Party", version 1.2.0).
/// </summary>
internal static class DirectCloudConstants
{
    /// <summary>The provider family key.</summary>
    public const string Family = ProviderFamilies.DirectCloud;

    /// <summary>The log category of the provider.</summary>
    public const string LogCategory = Family;

    /// <summary>
    /// The API server of the public documentation: the reference names <c>https://{API_SERVER_DOMAIN}.directcloud.jp</c>
    /// with <c>api</c> as the production domain (the development server <c>dapi</c> is not for customers). A
    /// catalogue entry may name another base through <see cref="PresetKeys.ApiEndpoint"/>.
    /// </summary>
    public const string DefaultApiBase = "https://api.directcloud.jp";

    /// <summary>The language parameter sent with every call. English answers keep the error texts stable for mapping.</summary>
    public const string Language = "eng";

    /// <summary>The header that carries the access token.</summary>
    public const string AccessTokenHeader = "access_token";

    /// <summary>The device headers every call from an application (not a browser) must carry.</summary>
    public const string DeviceIdHeader = "device_id";

    /// <inheritdoc cref="DeviceIdHeader"/>
    public const string DeviceNameHeader = "device_name";

    /// <inheritdoc cref="DeviceIdHeader"/>
    public const string OsVersionHeader = "os_version";

    /// <inheritdoc cref="DeviceIdHeader"/>
    public const string AppVersionHeader = "app_version";

    /// <summary>The device name sent: the product, never the machine's own name.</summary>
    public const string DeviceName = "Drivio";

    /// <summary>The operating system named in <see cref="OsVersionHeader"/>.</summary>
    public const string OsVersion = "Windows";

    // -------------------------------------------------------------------------------------- paths

    public const string TokenPath = "/openapi/jauth/token";

    public const string TokenExpirePath = "/openapi/jauth/tokenExpire";

    public const string FoldersIndexPath = "/openapp/v1/folders/index";

    public const string FoldersCreatePath = "/openapp/v1/folders/create/";

    public const string FoldersRenamePath = "/openapp/v1/folders/rename/";

    public const string FoldersDeletePath = "/openapp/v1/folders/delete/";

    public const string FoldersMovePath = "/openapp/v1/folders/move/";

    public const string FoldersQuotaPath = "/openapp/v1/folders/quota/";

    public const string FilesIndexPath = "/openapp/v1/files/index/";

    public const string FilesUploadPath = "/openapp/v1/files/upload/";

    public const string FilesRenamePath = "/openapp/v1/files/rename/";

    public const string FilesDownloadPath = "/openapp/v1/files/download/";

    public const string FilesDeletePath = "/openapp/v1/files/delete/";

    public const string FilesMovePath = "/openapp/v1/files/move/";

    public const string LinksCreatePath = "/openapp/v1/links/create";

    // -------------------------------------------------------------------------------------- limits

    /// <summary>The largest <c>limit</c> of a file listing (documented maximum; more is an error).</summary>
    public const int MaxFilePageSize = 1000;

    /// <summary>Folder names must be shorter than 190 characters (documented error "smaller than 190 characters").</summary>
    public const int MaxFolderNameLength = 189;

    /// <summary>A download address is valid for one minute (documented); it is reused for a shorter time.</summary>
    public static readonly TimeSpan DownloadLinkReuse = TimeSpan.FromSeconds(40);

    /// <summary>An access token lives 60 days (documented); a new one is fetched this long before it runs out.</summary>
    public static readonly TimeSpan TokenRenewalMargin = TimeSpan.FromHours(24);

    /// <summary>How long the sign-out at disposal may take before it is given up.</summary>
    public static readonly TimeSpan SignOutTimeout = TimeSpan.FromSeconds(5);

    /// <summary>How often progress is reported at most.</summary>
    public static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>Copy buffer of uploads and skipped download ranges.</summary>
    public const int TransferBufferSize = 81920;

    /// <summary>The longest service message kept in a failure.</summary>
    public const int MaxMessageLength = 300;

    /// <summary>Simultaneous requests the provider wants at most.</summary>
    public const int MaxConcurrency = 4;

    /// <summary>
    /// What a connected account can do through the documented interface. <see cref="ProviderCapabilities.Trash"/>
    /// is set because every delete lands in the service's trash, where it stays recoverable; that trash
    /// offers no action through the interface (<see cref="DirectCloudTrash"/>). Absent on purpose: server-side
    /// copy, revisions, chunked uploads and setting times (no documented call); stable handles (a folder's
    /// node changes when it moves, see <see cref="DirectCloudIds"/>); permanent delete (no way past the
    /// trash); a cursor change feed (only push webhooks exist).
    /// </summary>
    public const ProviderCapabilities Capabilities =
        ProviderCapabilities.RangedRead
        | ProviderCapabilities.Write
        | ProviderCapabilities.RealFolders
        | ProviderCapabilities.AtomicFileMove
        | ProviderCapabilities.AtomicFolderMove
        | ProviderCapabilities.EmptyFiles
        | ProviderCapabilities.RecursiveDelete
        | ProviderCapabilities.SpaceInfo
        | ProviderCapabilities.AccountInfo
        | ProviderCapabilities.ShareLinks
        | ProviderCapabilities.Trash;

    /// <summary>The limits of the interface; the largest file depends on the contract and is learned at connect where the service tells.</summary>
    public static ProviderLimits Limits { get; } = new()
    {
        MaxFileSize = null,
        MaxSimpleUploadSize = null,
        MaxListPageSize = MaxFilePageSize,
        MaxConcurrency = MaxConcurrency,
        TimestampResolution = TimeSpan.FromSeconds(1),
    };

    /// <summary>The naming rules: no documented character restrictions; folder names are further limited when created.</summary>
    public static NameRules Names { get; } = NameRules.Default with
    {
        MaxLength = 255,
        ForbidsControlChars = true,
    };

    /// <summary>
    /// The service limits the number of folder and file listing requests per month by contract (documented),
    /// so re-listing is kept less frequent than the defaults.
    /// </summary>
    public static ChangeDetectionHints ChangeDetection { get; } = ChangeDetectionHints.Default with
    {
        MinInterval = TimeSpan.FromSeconds(30),
        MaxInterval = TimeSpan.FromMinutes(10),
    };
}
