using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;

namespace Drivio.Providers.Premiumize;

/// <summary>
/// The log messages of the provider. Information-level messages never name an item, a path, the account, a
/// token, a download link or an upload address; item handles appear at Debug level only.
/// </summary>
internal static partial class PremiumizeLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Connected to Premiumize.me at {Host} (space reported: {SpaceReported}).")]
    public static partial void Connected(ILogger logger, string host, bool spaceReported);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "Disconnected from Premiumize.me at {Host}.")]
    public static partial void Disconnected(ILogger logger, string host);

    [LoggerMessage(EventId = 3, Level = LogLevel.Debug, Message = "Premiumize.me {Method} {Item}")]
    public static partial void Request(ILogger logger, string method, string item);

    [LoggerMessage(EventId = 4, Level = LogLevel.Debug, Message = "Premiumize.me {Method} failed with {Code} ({Kind}).")]
    public static partial void RequestFailed(ILogger logger, string method, string code, StorageErrorKind kind);

    [LoggerMessage(EventId = 5, Level = LogLevel.Debug, Message = "Premiumize.me {Method}: the access token was refused; it is refreshed once.")]
    public static partial void TokenRejected(ILogger logger, string method);

    [LoggerMessage(EventId = 6, Level = LogLevel.Debug, Message = "A download link of {Item} was no longer valid (HTTP {Status}); asking for a new one.")]
    public static partial void StaleLink(ILogger logger, string item, int status);

    [LoggerMessage(EventId = 7, Level = LogLevel.Debug, Message = "The content server ignored the range request of {Item}; skipping to the offset.")]
    public static partial void RangeIgnored(ILogger logger, string item);

    [LoggerMessage(EventId = 8, Level = LogLevel.Debug, Message = "The upload into {Folder} is not listed yet; listing again after {DelayMs} ms.")]
    public static partial void UploadNotListedYet(ILogger logger, string folder, double delayMs);

    [LoggerMessage(EventId = 9, Level = LogLevel.Warning, Message = "A work file of an unfinished upload or move could not be removed ({Kind}); it stays hidden in the folder.")]
    public static partial void WorkFileCleanupFailed(ILogger logger, StorageErrorKind kind, Exception exception);

    [LoggerMessage(EventId = 10, Level = LogLevel.Warning, Message = "A replaced file could not be removed after its replacement was in place ({Kind}); it stays hidden in the folder.")]
    public static partial void ReplacedCleanupFailed(ILogger logger, StorageErrorKind kind, Exception exception);

    [LoggerMessage(EventId = 11, Level = LogLevel.Warning, Message = "A replacement failed and the replaced file could not get its name back ({Kind}); it is hidden under its work name.")]
    public static partial void ReplacedRestoreFailed(ILogger logger, StorageErrorKind kind, Exception exception);

    [LoggerMessage(EventId = 12, Level = LogLevel.Warning, Message = "The account could not be read after the sign-in ({Kind}); the drive reads it at connect.")]
    public static partial void AccountAfterSignInFailed(ILogger logger, StorageErrorKind kind, Exception exception);

    [LoggerMessage(EventId = 13, Level = LogLevel.Debug, Message = "The root listing names no folder id; moves into the root learn it on demand.")]
    public static partial void RootIdUnknown(ILogger logger);

    [LoggerMessage(EventId = 14, Level = LogLevel.Debug, Message = "The upload into {Folder} arrived with {Length} of {Expected} bytes; it is removed.")]
    public static partial void UploadLengthMismatch(ILogger logger, string folder, long length, long expected);
}
