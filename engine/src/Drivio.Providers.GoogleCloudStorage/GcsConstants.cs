using Drivio.Core.Providers;

namespace Drivio.Providers.GoogleCloudStorage;

/// <summary>Protocol limits of the Cloud Storage JSON API and the defaults this package chose.</summary>
/// <remarks>
/// The protocol limits are those of the service's public documentation. Values marked "own default" are this
/// package's choice.
/// </remarks>
internal static class GcsConstants
{
    /// <summary>The provider family this package serves.</summary>
    public const string Family = ProviderFamilies.GoogleCloudStorage;

    /// <summary>The logger category of the provider; every category of this package starts with the family key.</summary>
    public const string LogCategory = ProviderFamilies.GoogleCloudStorage;

    /// <summary>Every chunk of a resumable upload except the last is a multiple of 256 KiB.</summary>
    public const long ChunkAlignment = 256L << 10;

    /// <summary>Own default: chunk size of resumable uploads (the service recommends at least 8 MiB): 16 MiB.</summary>
    public const long DefaultChunkSize = 16L << 20;

    /// <summary>Own default: the largest part an upload session holds in memory to send it again after an interruption: 64 MiB.</summary>
    public const long MaxBufferedPart = 64L << 20;

    /// <summary>Largest object: 5 TiB.</summary>
    public const long MaxObjectSize = 5L << 40;

    /// <summary>Own default: content up to this size is sent in one multipart request (metadata, checksums and bytes): 8 MiB.</summary>
    public const long SimpleUploadLimit = 8L << 20;

    /// <summary>Largest page of an object or folder listing.</summary>
    public const int MaxListResults = 1_000;

    /// <summary>Longest object name in UTF-8 bytes.</summary>
    public const int MaxObjectNameBytes = 1_024;

    /// <summary>Own default: requests the provider wants from all callers together.</summary>
    public const int MaxConcurrency = 16;

    /// <summary>Own default: objects one tree operation (folder copy, move or delete) works on at once.</summary>
    public const int TreeParallelism = 8;

    /// <summary>How long the service keeps a resumable upload session.</summary>
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(7);

    /// <summary>
    /// The custom metadata entry that keeps the modification time a program gave a file: whole seconds since
    /// 1970-01-01 UTC, the entry Google's own command-line tools write and read.
    /// </summary>
    public const string ModifiedTimeMetadata = "goog-reserved-file-mtime";

    /// <summary>A second entry other tools use for the same purpose (RFC 3339 text or seconds); read, never written.</summary>
    public const string AlternateModifiedTimeMetadata = "mtime";

    /// <summary>Own default: how often a request the service answered with 408, 429 or 5xx is sent again inside the provider.</summary>
    public const int MaxServiceRetries = 3;

    /// <summary>Own default: the first pause of the back-off after 408, 429 or 5xx; doubled for every further attempt.</summary>
    public static readonly TimeSpan FirstRetryDelay = TimeSpan.FromSeconds(1);

    /// <summary>Own default: the longest pause of the back-off.</summary>
    public static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(16);

    /// <summary>Own default: how often a chunk of a resumable upload is sent again after the service kept only part of it.</summary>
    public const int MaxChunkResends = 8;

    /// <summary>Own default: first pause between two polls of a long-running operation (folder rename).</summary>
    public static readonly TimeSpan FirstOperationPoll = TimeSpan.FromMilliseconds(250);

    /// <summary>Own default: longest pause between two polls of a long-running operation.</summary>
    public static readonly TimeSpan MaxOperationPoll = TimeSpan.FromSeconds(3);

    /// <summary>Own default: how long a used-space figure is reused before the monitoring service is asked again.</summary>
    public static readonly TimeSpan SpaceCacheLifetime = TimeSpan.FromMinutes(10);

    /// <summary>Own default: how long the monitoring service is not asked again after it refused (missing permission or scope).</summary>
    public static readonly TimeSpan SpaceRefusalBackoff = TimeSpan.FromMinutes(30);

    /// <summary>The time window searched for the newest bucket-size sample; the service measures once a day.</summary>
    public static readonly TimeSpan SpaceSampleWindow = TimeSpan.FromDays(3);

    /// <summary>The monitoring metric of the stored bytes of a bucket, per storage class and kind of data.</summary>
    public const string TotalBytesMetric = "storage.googleapis.com/storage/v2/total_bytes";

    /// <summary>Own default: shortest distance between two progress reports of one transfer.</summary>
    public static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>The largest error body that is read to classify a failure.</summary>
    public const int MaxErrorBodyBytes = 64 * 1024;

    /// <summary>The largest metadata answer that is read (listings included).</summary>
    public const int MaxJsonBodyBytes = 32 * 1024 * 1024;
}
