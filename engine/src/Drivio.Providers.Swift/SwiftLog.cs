using Microsoft.Extensions.Logging;

namespace Drivio.Providers.Swift;

/// <summary>
/// The log messages of the provider. Information-level messages name the region, the storage host and the
/// container but never an object name, a token, a password or the account path; object names appear at
/// Debug level only.
/// </summary>
internal static partial class SwiftLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Information,
        Message = "Connected to {StorageKey} at {Host} (region {Region}, container {Container}, large objects {LargeObjects}, bulk delete {BulkDelete}).")]
    public static partial void Connected(ILogger logger, string storageKey, string host, string region, string container, string largeObjects, string bulkDelete);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "Signed in to the identity service at {Host}; the token is valid for {Lifetime}.")]
    public static partial void SignedIn(ILogger logger, string host, TimeSpan lifetime);

    [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "The object store rejected the token; signing in again.")]
    public static partial void TokenRejected(ILogger logger);

    [LoggerMessage(EventId = 4, Level = LogLevel.Information, Message = "The container was found in region {Region}.")]
    public static partial void RegionDiscovered(ILogger logger, string region);

    [LoggerMessage(EventId = 5, Level = LogLevel.Debug, Message = "Region {Region} did not answer the probe.")]
    public static partial void RegionProbeFailed(ILogger logger, string region, Exception exception);

    [LoggerMessage(EventId = 6, Level = LogLevel.Warning, Message = "The stored region {Region} is not in the service catalogue any more; looking for the container in every region.")]
    public static partial void StoredRegionUnknown(ILogger logger, string region);

    [LoggerMessage(EventId = 7, Level = LogLevel.Debug, Message = "The cluster publishes no discovery document; documented defaults apply.")]
    public static partial void InfoUnavailable(ILogger logger, Exception? exception);

    [LoggerMessage(EventId = 8, Level = LogLevel.Warning, Message = "The cluster does not accept bulk deletes ({Reason}); deleting objects one by one from now on.")]
    public static partial void BulkDeleteUnsupported(ILogger logger, string reason);

    [LoggerMessage(EventId = 9, Level = LogLevel.Warning, Message = "Segments of a replaced or deleted large object could not be removed; they stay in the segment container.")]
    public static partial void SegmentCleanupFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 10, Level = LogLevel.Warning, Message = "A folder that became empty could not be kept with a marker object.")]
    public static partial void KeepFolderFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 11, Level = LogLevel.Debug, Message = "{Operation} {Name}")]
    public static partial void Request(ILogger logger, string operation, string name);

    [LoggerMessage(EventId = 12, Level = LogLevel.Debug, Message = "Upload of {Name}: {Length} bytes in {Segments} segments.")]
    public static partial void LargeUpload(ILogger logger, string name, long length, int segments);

    [LoggerMessage(EventId = 13, Level = LogLevel.Warning, Message = "Segments of an abandoned upload could not be removed; they stay in the segment container.")]
    public static partial void AbortFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 14, Level = LogLevel.Information, Message = "Disconnected from {Host}.")]
    public static partial void Disconnected(ILogger logger, string host);

    [LoggerMessage(EventId = 15, Level = LogLevel.Debug, Message = "The identity service failed transiently ({Kind}); trying once more.")]
    public static partial void SignInRetry(ILogger logger, string kind);

    [LoggerMessage(EventId = 16, Level = LogLevel.Debug, Message = "The token expires within the refresh lead; renewing it.")]
    public static partial void TokenRenewing(ILogger logger);
}
