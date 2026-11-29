using Drivio.Core.FileSystem;
using Drivio.Core.Providers;

namespace Drivio.Providers.Swift;

/// <summary>Protocol limits of OpenStack Swift and Keystone v2, and the defaults this package chose.</summary>
/// <remarks>
/// The protocol values are the documented defaults of the Swift object store (its <c>/info</c> document
/// replaces them when the cluster publishes one). Values marked "own default" are this package's choice.
/// </remarks>
internal static class SwiftConstants
{
    /// <summary>The provider family this package serves.</summary>
    public const string Family = ProviderFamilies.Swift;

    /// <summary>The logger category of the provider; every category of this package starts with the family key.</summary>
    public const string LogCategory = "swift";

    /// <summary>The service type of the object store in a Keystone service catalogue.</summary>
    public const string ObjectStoreType = "object-store";

    /// <summary>The header that carries the token of every storage request.</summary>
    public const string AuthTokenHeader = "X-Auth-Token";

    /// <summary>Largest object one PUT stores (Swift's default <c>max_file_size</c>: 5 GiB + 2 bytes).</summary>
    public const long DefaultMaxFileSize = 5_368_709_122;

    /// <summary>Largest page of a container or account listing (Swift's default <c>container_listing_limit</c>).</summary>
    public const int DefaultListingLimit = 10_000;

    /// <summary>Longest object name in UTF-8 bytes (Swift's default <c>max_object_name_length</c>).</summary>
    public const int DefaultMaxObjectNameBytes = 1_024;

    /// <summary>Longest container name in UTF-8 bytes.</summary>
    public const int MaxContainerNameBytes = 256;

    /// <summary>Most segments of one static large object when the cluster does not say (Swift's default <c>max_manifest_segments</c>).</summary>
    public const int DefaultMaxManifestSegments = 1_000;

    /// <summary>Smallest segment except the last when the cluster does not say: 1 MiB, the value of older Swift releases.</summary>
    public const long ConservativeMinSegmentSize = 1L << 20;

    /// <summary>Most objects one bulk-delete request names when the cluster does not say (Swift's default <c>max_deletes_per_request</c>).</summary>
    public const int DefaultMaxDeletesPerRequest = 10_000;

    /// <summary>Own default: objects one bulk-delete request names at most, so that request bodies stay small.</summary>
    public const int BulkDeleteBatchSize = 1_000;

    /// <summary>Own default: segment size of large objects when the drive states none: 64 MiB.</summary>
    public const long DefaultSegmentSize = 64L << 20;

    /// <summary>Smallest segment size the chunk-size setting may choose: 1 MiB.</summary>
    public const long MinSegmentSetting = 1L << 20;

    /// <summary>Own default: segments of one upload in flight at once.</summary>
    public const int DefaultParallelParts = 4;

    /// <summary>Largest accepted value of the parallel-transfers setting.</summary>
    public const int MaxParallelParts = 16;

    /// <summary>Own default: requests the provider wants from all callers together.</summary>
    public const int MaxConcurrency = 16;

    /// <summary>Own default: copies or deletes one tree operation runs at once.</summary>
    public const int TreeParallelism = 8;

    /// <summary>Own default: connections the provider keeps to one server.</summary>
    public const int MaxConnectionsPerServer = 48;

    /// <summary>
    /// Name of the user metadata entry (sent as <c>X-Object-Meta-Mtime</c>) that keeps the modification time a
    /// program gave a file: seconds since 1970-01-01 UTC with an optional fraction, the convention of the
    /// Swift command-line client and of other Swift tools.
    /// </summary>
    public const string ModifiedTimeMetadata = "Mtime";

    /// <summary>The prefix of user metadata headers of objects.</summary>
    public const string ObjectMetaPrefix = "X-Object-Meta-";

    /// <summary>The content type of folder marker objects (the convention of the Swift tools).</summary>
    public const string DirectoryContentType = "application/directory";

    /// <summary>The suffix of the container that keeps the segments of large objects (the convention of the Swift tools).</summary>
    public const string SegmentContainerSuffix = "_segments";

    /// <summary>The name of the marker object that tells an upload session is open, below the session's segment prefix.</summary>
    public const string SessionMarkerName = "session";

    /// <summary>Own default: how long the discovery document of the cluster may take.</summary>
    public static readonly TimeSpan InfoTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Own default: how long the region probe of one region may take.</summary>
    public static readonly TimeSpan RegionProbeTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Own default: shortest distance between two progress reports of one transfer.</summary>
    public static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>How long before its expiry a token is renewed (section 15: token refresh lead).</summary>
    public static readonly TimeSpan TokenRefreshLead = TimeSpan.FromSeconds(EngineLimits.TokenRefreshLeadSeconds);

    /// <summary>Pause between the two sign-in attempts of one connect (section 15).</summary>
    public static readonly TimeSpan AuthenticationRetryDelay = TimeSpan.FromMilliseconds(EngineLimits.AuthenticationRetryDelayMilliseconds);

    /// <summary>Sign-in attempts inside one connect when the identity service fails transiently (section 15).</summary>
    public const int AuthenticationAttempts = EngineLimits.AuthenticationAttemptsPerConnect;
}
