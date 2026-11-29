using Drivio.Core.Providers;

namespace Drivio.Providers.S3;

/// <summary>Protocol limits of the S3 interface and the defaults this package chose.</summary>
/// <remarks>
/// The protocol limits are those of the public S3 interface documentation; S3-compatible services keep the
/// same numbers or larger ones. Values marked "own default" are this package's choice.
/// </remarks>
internal static class S3Constants
{
    /// <summary>The provider family this package serves.</summary>
    public const string Family = ProviderFamilies.S3;

    /// <summary>The logger category of the provider; every category of this package starts with the family key.</summary>
    public const string LogCategory = "s3";

    /// <summary>Region used for signing when nothing better is known (the region of the classic global endpoint).</summary>
    public const string FallbackRegion = "us-east-1";

    /// <summary>Smallest part of a multipart upload except the last one: 5 MiB.</summary>
    public const long MinPartSize = 5L << 20;

    /// <summary>Largest part of a multipart upload: 5 GiB.</summary>
    public const long MaxPartSize = 5L << 30;

    /// <summary>Largest number of parts of one multipart upload.</summary>
    public const int MaxParts = 10_000;

    /// <summary>Largest object: 5 TiB.</summary>
    public const long MaxObjectSize = 5L << 40;

    /// <summary>Largest object a single copy request copies; larger objects are copied part by part.</summary>
    public const long MaxSingleCopySize = 5L << 30;

    /// <summary>Own default: part size of uploads when the drive states none: 16 MiB.</summary>
    public const long DefaultPartSize = 16L << 20;

    /// <summary>Own default: parts of one upload in flight at once.</summary>
    public const int DefaultParallelParts = 4;

    /// <summary>Largest accepted value of the parallel-transfers setting.</summary>
    public const int MaxParallelParts = 16;

    /// <summary>Own default: part size of a server-side multipart copy, before it is raised to respect <see cref="MaxParts"/>: 512 MiB.</summary>
    public const long CopyPartSize = 512L << 20;

    /// <summary>Largest page of a listing and largest batch of a multi-object delete.</summary>
    public const int MaxKeysPerRequest = 1_000;

    /// <summary>Longest object key in UTF-8 bytes.</summary>
    public const int MaxKeyBytes = 1_024;

    /// <summary>Own default: requests the provider wants from all callers together.</summary>
    public const int MaxConcurrency = 16;

    /// <summary>Own default: copies or deletes one tree operation runs at once.</summary>
    public const int TreeParallelism = 8;

    /// <summary>Own default: connections the provider keeps to one server.</summary>
    public const int MaxConnectionsPerServer = 48;

    /// <summary>
    /// Name of the user metadata entry (sent as <c>x-amz-meta-mtime</c>) that keeps the modification time a
    /// program gave a file: seconds since 1970-01-01 UTC with an optional fraction, the convention other S3
    /// tools read as well.
    /// </summary>
    public const string ModifiedTimeMetadata = "mtime";

    /// <summary>The source modification-time metadata shared with native Backblaze B2 clients (Unix milliseconds).</summary>
    public const string B2ModifiedTimeMetadata = "src_last_modified_millis";

    /// <summary>The suffix of directory bucket names.</summary>
    public const string DirectoryBucketSuffix = "--x-s3";

    /// <summary>Own default: how long the bucket picker waits for one region of a sweep.</summary>
    public static readonly TimeSpan RegionProbeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Own default: regions probed at once during a sweep.</summary>
    public const int RegionSweepParallelism = 6;

    /// <summary>Own default: shortest distance between two progress reports of one transfer.</summary>
    public static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(250);
}
