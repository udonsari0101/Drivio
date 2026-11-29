using Microsoft.Extensions.Logging;

namespace Drivio.Providers.GoogleCloudStorage;

/// <summary>
/// The log messages of the provider. Information-level messages name the bucket but never an object name, a
/// token or an upload session address; object names appear at Debug level only.
/// </summary>
internal static partial class GcsLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Information,
        Message = "Connected to bucket {Bucket} (location {Location}, storage class {StorageClass}, versioning {Versioning}, hierarchical namespace {Hierarchical}, requester pays {RequesterPays}).")]
    public static partial void Connected(ILogger logger, string bucket, string location, string storageClass, bool versioning, bool hierarchical, bool requesterPays);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "Disconnected from bucket {Bucket}.")]
    public static partial void Disconnected(ILogger logger, string bucket);

    [LoggerMessage(EventId = 3, Level = LogLevel.Debug, Message = "{Operation} answered HTTP {Status}; trying again in {DelaySeconds:0.###} s (retry {Attempt}).")]
    public static partial void Retrying(ILogger logger, string operation, int status, double delaySeconds, int attempt);

    [LoggerMessage(EventId = 4, Level = LogLevel.Debug, Message = "{Operation} {Name}")]
    public static partial void Request(ILogger logger, string operation, string name);

    [LoggerMessage(EventId = 5, Level = LogLevel.Warning, Message = "A folder that became empty could not be kept with a marker object.")]
    public static partial void KeepFolderFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 6, Level = LogLevel.Debug, Message = "The used space of the bucket could not be read from the monitoring service.")]
    public static partial void SpaceUnavailable(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7, Level = LogLevel.Debug, Message = "The signed-in account could not be read.")]
    public static partial void AccountUnavailable(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 8, Level = LogLevel.Warning, Message = "An abandoned upload session could not be cancelled; the service discards it after a week.")]
    public static partial void CancelFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 9, Level = LogLevel.Debug, Message = "Rewrite of {Name}: {Done} of {Total} bytes.")]
    public static partial void RewriteProgress(ILogger logger, string name, long done, long total);

    [LoggerMessage(EventId = 10, Level = LogLevel.Debug, Message = "The service kept {Committed} of {Sent} bytes of a chunk; sending the rest again.")]
    public static partial void PartialChunk(ILogger logger, long committed, long sent);

    [LoggerMessage(EventId = 11, Level = LogLevel.Debug, Message = "Folder rename {Source} -> {Destination}: operation running ({Percent} %).")]
    public static partial void RenameRunning(ILogger logger, string source, string destination, int percent);

    [LoggerMessage(EventId = 12, Level = LogLevel.Debug, Message = "Upload of {Name}: {Length} bytes in {Chunks} chunks.")]
    public static partial void ChunkedUpload(ILogger logger, string name, long length, int chunks);
}
