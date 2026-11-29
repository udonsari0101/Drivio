using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;

namespace Drivio.Providers.PCloud;

/// <summary>
/// The log messages of the provider. Information-level messages name the data centre and the API host but
/// never an item name, a path, a token or a download address; item handles appear at Debug level only.
/// </summary>
internal static partial class PCloudLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Connected to pCloud at {Host} (region {Region}).")]
    public static partial void Connected(ILogger logger, string host, string region);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "The account answers in region {Region} ({Host}); the API host is remembered.")]
    public static partial void RegionFound(ILogger logger, string region, string host);

    [LoggerMessage(EventId = 3, Level = LogLevel.Debug, Message = "Region {Region} does not know the access token ({Code}); trying the next region.")]
    public static partial void RegionRejected(ILogger logger, string region, string? code);

    [LoggerMessage(EventId = 4, Level = LogLevel.Information, Message = "Disconnected from pCloud at {Host}.")]
    public static partial void Disconnected(ILogger logger, string host);

    [LoggerMessage(EventId = 5, Level = LogLevel.Debug, Message = "pCloud {Method} {Item}")]
    public static partial void Request(ILogger logger, string method, string item);

    [LoggerMessage(EventId = 6, Level = LogLevel.Debug, Message = "pCloud {Method} answered result {Result} ({Kind}).")]
    public static partial void RequestFailed(ILogger logger, string method, int result, StorageErrorKind kind);

    [LoggerMessage(EventId = 7, Level = LogLevel.Warning, Message = "The hidden file of an upload session could not be removed ({Kind}); it stays in the folder.")]
    public static partial void SessionCleanupFailed(ILogger logger, StorageErrorKind kind, Exception exception);

    [LoggerMessage(EventId = 8, Level = LogLevel.Debug, Message = "A download link of {Item} was no longer valid (HTTP {Status}); asking for a new one.")]
    public static partial void StaleLink(ILogger logger, string item, int status);

    [LoggerMessage(EventId = 9, Level = LogLevel.Debug, Message = "The content server {Host} could not be reached; trying the next one of the link.")]
    public static partial void ContentHostFailed(ILogger logger, string host, Exception exception);

    [LoggerMessage(EventId = 10, Level = LogLevel.Debug, Message = "The content server ignored the range request of {Item}; skipping to the offset.")]
    public static partial void RangeIgnored(ILogger logger, string item);

    [LoggerMessage(EventId = 11, Level = LogLevel.Warning, Message = "The stored API host is not one of the service's hosts and is ignored.")]
    public static partial void UnknownStoredHost(ILogger logger);

    [LoggerMessage(EventId = 12, Level = LogLevel.Debug, Message = "Upload session {Item}: part at {Offset} of {Length} bytes.")]
    public static partial void SessionPart(ILogger logger, string item, long offset, long length);

    [LoggerMessage(EventId = 13, Level = LogLevel.Warning, Message = "A file uploaded with the 'fail on existing name' rule arrived under another name and could not be removed again ({Kind}).")]
    public static partial void ConflictCleanupFailed(ILogger logger, StorageErrorKind kind, Exception exception);

    [LoggerMessage(EventId = 14, Level = LogLevel.Information, Message = "The change feed was reset by the service; cached state of the drive has to be dropped.")]
    public static partial void FeedReset(ILogger logger);

    [LoggerMessage(EventId = 15, Level = LogLevel.Warning, Message = "The account details could not be read after the sign-in ({Kind}); the drive learns them at connect.")]
    public static partial void AccountAfterSignInFailed(ILogger logger, StorageErrorKind kind, Exception exception);

    [LoggerMessage(EventId = 16, Level = LogLevel.Debug, Message = "A folder copied on the server could not be completed; the partial copy is removed.")]
    public static partial void FolderCopyRollback(ILogger logger, Exception exception);
}
