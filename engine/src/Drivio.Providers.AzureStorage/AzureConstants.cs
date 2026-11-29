using Drivio.Core.Providers;

namespace Drivio.Providers.AzureStorage;

/// <summary>
/// Fixed values of the Azure Storage provider, taken from the public documentation of the Blob and File
/// REST interfaces (service version <see cref="ApiVersion"/>).
/// </summary>
internal static class AzureConstants
{
    /// <summary>The provider family key.</summary>
    public const string Family = ProviderFamilies.AzureStorage;

    /// <summary>The logger category of the provider; categories start with the family key.</summary>
    public const string LogCategory = "azure-storage";

    /// <summary>
    /// The REST service version sent with every request. 2022-11-02 is the first version with
    /// <c>x-ms-allow-trailing-dot</c> on the File service; it also has blob versions (2019-12-12), 5000 MiB
    /// blocks and single uploads (2019-12-12), extended directory listings (2020-04-08), the rename operation
    /// (2021-04-10) and optional SMB properties on file and directory writes (2021-06-08).
    /// </summary>
    public const string ApiVersion = "2022-11-02";

    /// <summary>The host suffix of the global cloud, used when an entry names none.</summary>
    public const string DefaultEndpointSuffix = "core.windows.net";

    /// <summary>The host label of the Blob service.</summary>
    public const string BlobService = "blob";

    /// <summary>The host label of the File service.</summary>
    public const string FileService = "file";

    /// <summary>
    /// The user-metadata entry that keeps a blob's modification time (RFC 3339, UTC, seven fractional digits);
    /// the same name other tools use for the purpose.
    /// </summary>
    public const string ModifiedTimeMetadata = "mtime";

    /// <summary>The user-metadata entry that marks a zero-byte blob as a directory (Hadoop and Data Lake convention).</summary>
    public const string FolderMetadata = "hdi_isfolder";

    /// <summary>Largest page of every listing (<c>maxresults</c>).</summary>
    public const int MaxListResults = 5000;

    /// <summary>Largest body of one Put Blob request: 5000 MiB.</summary>
    public const long MaxPutBlobSize = 5000L * 1024 * 1024;

    /// <summary>Largest block of a block blob: 4000 MiB.</summary>
    public const long MaxBlockSize = 4000L * 1024 * 1024;

    /// <summary>Most committed blocks of one block blob.</summary>
    public const int MaxBlocks = 50_000;

    /// <summary>Largest block blob: 50,000 blocks of 4000 MiB.</summary>
    public const long MaxBlobSize = MaxBlockSize * MaxBlocks;

    /// <summary>Uploads of known length up to this size go in one Put Blob request; larger ones in blocks.</summary>
    public const long SingleUploadThreshold = 32L << 20;

    /// <summary>The block size uploads use unless the file needs larger blocks.</summary>
    public const long DefaultBlockSize = 8L << 20;

    /// <summary>Parts sent at once by one upload.</summary>
    public const int DefaultParallelParts = 4;

    /// <summary>Largest range of one Put Range request on the File service: 4 MiB.</summary>
    public const long MaxRangeSize = 4L << 20;

    /// <summary>Largest file of a file share: 4 TiB.</summary>
    public const long MaxShareFileSize = 4L << 40;

    /// <summary>The part size of upload sessions on file shares.</summary>
    public const long DefaultFilePartSize = 8L << 20;

    /// <summary>Requests the provider wants at most from all callers together.</summary>
    public const int MaxConcurrency = 8;

    /// <summary>Requests at once while copying, moving or deleting a tree item by item.</summary>
    public const int TreeParallelism = 8;

    /// <summary>Sockets to one host.</summary>
    public const int MaxConnectionsPerServer = 32;

    /// <summary>Longest blob name, in characters.</summary>
    public const int MaxBlobNameLength = 1024;

    /// <summary>Longest file or directory name on a share, in characters.</summary>
    public const int MaxFileNameLength = 255;

    /// <summary>Longest path on a share, in characters.</summary>
    public const int MaxFilePathLength = 2048;

    /// <summary>How long the Blob service keeps uncommitted blocks.</summary>
    public static readonly TimeSpan UncommittedBlockLifetime = TimeSpan.FromDays(7);

    /// <summary>First pause while waiting for a pending server-side copy; it doubles up to <see cref="CopyPollMaximum"/>.</summary>
    public static readonly TimeSpan CopyPollFirst = TimeSpan.FromMilliseconds(100);

    /// <summary>Longest pause between two looks at a pending server-side copy.</summary>
    public static readonly TimeSpan CopyPollMaximum = TimeSpan.FromSeconds(5);

    /// <summary>A difference between the request time and the server's clock above which the request is repeated once with the server's time.</summary>
    public static readonly TimeSpan ClockSkewTolerance = TimeSpan.FromMinutes(10);

    /// <summary>Longest time cleaning up after a failed upload may take (a temporary file, best effort).</summary>
    public static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Containers looked at to find out whether the account keeps blob versions.</summary>
    public const int VersioningProbeContainers = 10;
}
