using Drivio.Providers.OAuth;

namespace Drivio.Providers.YandexDisk;

/// <summary>
/// The service addresses and tunables of the Yandex Disk provider. The defaults are the public service as its
/// developer documentation describes it; tests replace the addresses with an in-process server.
/// </summary>
internal sealed record YandexDiskOptions
{
    /// <summary>The public service.</summary>
    public static YandexDiskOptions Default { get; } = new();

    /// <summary>The base address of the REST API, version 1, ending with '/'.</summary>
    public Uri ApiBase { get; init; } = new("https://cloud-api.yandex.net/v1/disk/");

    /// <summary>The authorisation server (consent page, token and revocation endpoints).</summary>
    public OAuthServiceDescription OAuth { get; init; } = OAuthServices.YandexDisk;

    /// <summary>
    /// Host names (and their sub-domains) of the service's download servers. A download address on one of them
    /// gets the access token, as the documentation asks; an address anywhere else is fetched without it.
    /// </summary>
    public IReadOnlyList<string> TokenHostSuffixes { get; init; } =
    [
        "yandex.ru", "yandex.net", "yandex.com", "yandex.com.tr", "yandex.kz", "yandex.by", "yandex.uz", "yandex.com.am",
    ];

    /// <summary>The first pause between two status requests of an asynchronous operation.</summary>
    public TimeSpan OperationPollInitialDelay { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>The longest pause between two status requests of an asynchronous operation.</summary>
    public TimeSpan OperationPollMaxDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How often in a row a status request of an asynchronous operation may fail for a reason that passes
    /// (rate limit, overload, broken connection) before waiting is given up. The operation runs on the server
    /// either way; the status is asked again after a growing pause.
    /// </summary>
    public int OperationPollMaxFailures { get; init; } = 8;

    /// <summary>
    /// How long a download address is reused for further ranged reads of the same file. Short, because the
    /// address names one version of the content; local changes drop it at once.
    /// </summary>
    public TimeSpan DownloadLinkLifetime { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How many numbered names ("name (2).ext", ...) are tried to keep both items on a name collision.</summary>
    public int MaxRenameAttempts { get; init; } = 100;

    /// <summary>The number of entries of a listing page when the caller asks for none.</summary>
    public int DefaultPageSize { get; init; } = YandexDiskStorageProvider.MaxListPageSize;
}
