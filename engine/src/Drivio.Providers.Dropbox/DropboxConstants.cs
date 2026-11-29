using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.Dropbox;

/// <summary>The numbers of the Dropbox HTTP API v2 the provider plans with, from the service's developer documentation.</summary>
internal static class DropboxConstants
{
    /// <summary>The provider family key.</summary>
    public const string Family = ProviderFamilies.Dropbox;

    /// <summary>Category prefix of the provider's loggers.</summary>
    public const string LogCategory = ProviderFamilies.Dropbox;

    /// <summary>Largest body of one request to the content host: <c>files/upload</c> and every upload-session request (150 MiB).</summary>
    public const long MaxRequestBodySize = 150L * 1024 * 1024;

    /// <summary>Largest file an upload session can assemble (350 GB).</summary>
    public const long MaxFileSize = 350L * 1024 * 1024 * 1024;

    /// <summary>The part size the provider asks callers to use: a multiple of 4 MiB, the block size of the service.</summary>
    public const long PreferredPartSize = 48L * 1024 * 1024;

    /// <summary>The block size of the service's content hash (4 MiB).</summary>
    public const int ContentHashBlockSize = 4 * 1024 * 1024;

    /// <summary>How long the service keeps an upload session.</summary>
    public static readonly TimeSpan UploadSessionLifetime = TimeSpan.FromDays(7);

    /// <summary>Largest <c>limit</c> of <c>files/list_folder</c>.</summary>
    public const int MaxListLimit = 2000;

    /// <summary>Largest <c>limit</c> of <c>files/list_revisions</c>.</summary>
    public const int MaxRevisions = 100;

    /// <summary>Largest number of entries of one batch request (copy, move, delete).</summary>
    public const int MaxBatchEntries = 1000;

    /// <summary>Simultaneous requests the provider wants from all callers together.</summary>
    public const int MaxConcurrency = 8;

    /// <summary>Shortest server-side wait of <c>files/list_folder/longpoll</c>.</summary>
    public static readonly TimeSpan LongpollMinimum = TimeSpan.FromSeconds(30);

    /// <summary>Longest server-side wait of <c>files/list_folder/longpoll</c>.</summary>
    public static readonly TimeSpan LongpollMaximum = TimeSpan.FromSeconds(480);

    /// <summary>The random delay the service may add to a long poll.</summary>
    public static readonly TimeSpan LongpollJitter = TimeSpan.FromSeconds(90);

    /// <summary>The first pause between two polls of an asynchronous job; doubles up to <see cref="JobPollMaximumDelay"/>.</summary>
    public static readonly TimeSpan JobPollInitialDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>The longest pause between two polls of an asynchronous job.</summary>
    public static readonly TimeSpan JobPollMaximumDelay = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long a folder this provider saw recently counts as existing, so that uploads and creates into it
    /// need no extra lookup (the service would create a missing parent instead of failing).
    /// </summary>
    public static readonly TimeSpan KnownFolderLifetime = TimeSpan.FromSeconds(30);

    /// <summary>Largest edge of a thumbnail the service renders.</summary>
    public const int MaxThumbnailEdge = 2048;

    /// <summary>The longest service text kept in <see cref="StorageException.ProviderMessage"/>.</summary>
    public const int MaxProviderTextLength = 300;

    /// <summary>The digest algorithm the service reports.</summary>
    public const string HashAlgorithm = HashAlgorithms.DropboxContentHash;

    /// <summary>The scope a token needs to change content; a token that names its scopes without it is read-only.</summary>
    public const string WriteScope = "files.content.write";
}
