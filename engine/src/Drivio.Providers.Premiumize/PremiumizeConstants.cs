using System.Text.RegularExpressions;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.Premiumize;

/// <summary>
/// Fixed values of the Premiumize.me provider. Where the service's public API documentation states a value it
/// is used; everything else is this provider's own choice and says so.
/// </summary>
internal static partial class PremiumizeConstants
{
    /// <summary>The provider family.</summary>
    public const string Family = ProviderFamilies.Premiumize;

    /// <summary>The logger category of the provider; the shared sign-in library logs below <c>premiumize.oauth</c> and <c>premiumize.http</c>.</summary>
    public const string LogCategory = "premiumize";

    /// <summary>The page size of the listings this provider cuts (the service returns a folder in one answer).</summary>
    public const int MaxListPageSize = 1000;

    /// <summary>How many requests the provider wants at once from all callers together (own choice; the documentation states no limit).</summary>
    public const int MaxConcurrency = 4;

    /// <summary>The longest a download link is reused for reads of the same file.</summary>
    public static readonly TimeSpan LinkLifetime = TimeSpan.FromMinutes(30);

    /// <summary>How many download links are kept at most.</summary>
    public const int LinkCacheCapacity = 512;

    /// <summary>How often the progress of a transfer is reported at most.</summary>
    public static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>The buffer of transfers.</summary>
    public const int TransferBufferSize = 64 * 1024;

    /// <summary>
    /// How often the folder of an upload is listed again when the uploaded file does not show up at once (the
    /// upload server may hand the file to the storage a moment after it answered), and the pauses between.
    /// </summary>
    public static readonly TimeSpan[] UploadSettleDelays = [TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)];

    /// <summary>The longest service message kept in a failure.</summary>
    public const int MaxMessageLength = 300;

    /// <summary>The address of the service's web interface, for the drive's address preview.</summary>
    public static readonly Uri WebUri = new("https://www.premiumize.me/");

    /// <summary>
    /// What every connection to the service can do: the documented interface lists folders and files by id,
    /// downloads through the links it hands out, uploads one file per request, creates, renames, moves
    /// (<c>folder/paste</c>) and deletes. It has no copy, no trash, no versions, no share links the drive could
    /// use, no way to set times or to make a write conditional, and no change feed. Names are compared without
    /// regard to case. <see cref="ProviderCapabilities.SpaceInfo"/> is added at connect when the account
    /// reports the space in use (<see cref="PremiumizeStorageProvider"/>).
    /// </summary>
    public const ProviderCapabilities BaseCapabilities =
        ProviderCapabilities.RangedRead
        | ProviderCapabilities.Write
        | ProviderCapabilities.RealFolders
        | ProviderCapabilities.AtomicFileMove
        | ProviderCapabilities.AtomicFolderMove
        | ProviderCapabilities.PermanentDelete
        | ProviderCapabilities.RecursiveDelete
        | ProviderCapabilities.AccountInfo
        | ProviderCapabilities.StableIds;

    /// <summary>
    /// The naming rules: names of at most 255 characters without '\' or '"'. The documentation states none of
    /// this; the values are the ones widely used clients of the API apply.
    /// </summary>
    public static readonly NameRules Names = new()
    {
        MaxLength = 255,
        ForbiddenChars = "\\\"",
        ForbidsControlChars = true,
    };

    /// <summary>The limits of a connection: one request per upload, no part sizes.</summary>
    public static readonly ProviderLimits Limits = new()
    {
        MaxFileSize = null,
        MaxSimpleUploadSize = null,
        MinPartSize = 1,
        MaxPartSize = null,
        PreferredPartSize = null,
        PartAlignment = 1,
        MaxParts = null,
        MaxParallelParts = 1,
        UploadSessionLifetime = null,
        MaxListPageSize = MaxListPageSize,
        MaxConcurrency = MaxConcurrency,
        TimestampResolution = TimeSpan.FromSeconds(1),
    };

    /// <summary>The change detection the provider recommends: re-listing, as the service has no change feed.</summary>
    public static readonly ChangeDetectionHints ChangeDetection = ChangeDetectionHints.Default;

    /// <summary>The prefix of the hidden files an upload or a replacement uses until it completes.</summary>
    public const string WorkFilePrefix = ".drivio-";

    /// <summary>The suffix of the work files.</summary>
    public const string WorkFileSuffix = ".partial";

    /// <summary>The name of a new upload in progress.</summary>
    public static string NewUploadName() => WorkFilePrefix + "upload-" + Guid.NewGuid().ToString("N") + WorkFileSuffix;

    /// <summary>The name a file that is being replaced carries until the replacement is in place.</summary>
    public static string NewReplacedName() => WorkFilePrefix + "replaced-" + Guid.NewGuid().ToString("N") + WorkFileSuffix;

    /// <summary>The name a file carries while it moves between folders under a name that is free in both.</summary>
    public static string NewMovingName() => WorkFilePrefix + "moving-" + Guid.NewGuid().ToString("N") + WorkFileSuffix;

    /// <summary>Whether a name is one of the work files this provider creates; such files are left out of every listing and lookup.</summary>
    public static bool IsWorkFile(string? name) => name is not null && WorkFilePattern().IsMatch(name);

    [GeneratedRegex(@"^\.drivio-(upload|replaced|moving)-[0-9a-f]{32}\.partial$", RegexOptions.CultureInvariant)]
    private static partial Regex WorkFilePattern();
}
