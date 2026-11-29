using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;

namespace Drivio.Providers.Dropbox;

/// <summary>
/// The log messages of the provider. Information-level messages never name a path, a file name, an account
/// name or address, a token or a session; paths appear at Debug level only.
/// </summary>
internal static partial class DropboxLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Information,
        Message = "Connected to Dropbox ({Space}, account type {AccountType}, team account {IsTeam}, writable {Writable}).")]
    public static partial void Connected(ILogger logger, string space, string accountType, bool isTeam, bool writable);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "The root namespace of the account changed; the drive follows the new root.")]
    public static partial void RootChanged(ILogger logger);

    [LoggerMessage(EventId = 3, Level = LogLevel.Debug, Message = "{Route} {Path}")]
    public static partial void Request(ILogger logger, string route, string path);

    [LoggerMessage(EventId = 4, Level = LogLevel.Debug, Message = "{Route} involves too many items for one request; the batch route is used.")]
    public static partial void BatchFallback(ILogger logger, string route);

    [LoggerMessage(EventId = 5, Level = LogLevel.Debug, Message = "Waiting for the asynchronous job of {Route} (poll {Poll}).")]
    public static partial void JobPolling(ILogger logger, string route, int poll);

    [LoggerMessage(EventId = 6, Level = LogLevel.Debug, Message = "Upload session for {Path}: {Length} bytes expected.")]
    public static partial void SessionStarted(ILogger logger, string path, long? length);

    [LoggerMessage(EventId = 7, Level = LogLevel.Warning, Message = "The content hash the service reports does not match the bytes that were sent ({Operation}).")]
    public static partial void HashMismatch(ILogger logger, string operation);

    [LoggerMessage(EventId = 8, Level = LogLevel.Information, Message = "Disconnected from Dropbox.")]
    public static partial void Disconnected(ILogger logger);

    [LoggerMessage(EventId = 9, Level = LogLevel.Debug, Message = "The change notification service asked to wait {Seconds} s before the next long poll.")]
    public static partial void LongpollBackoff(ILogger logger, long seconds);

    [LoggerMessage(EventId = 10, Level = LogLevel.Warning, Message = "The sign-in succeeded, but the account could not be read ({Kind}).")]
    public static partial void AccountAfterSignInFailed(ILogger logger, StorageErrorKind kind, Exception exception);

    [LoggerMessage(EventId = 11, Level = LogLevel.Debug, Message = "A case-only rename of {Path} goes through a temporary name.")]
    public static partial void CaseRename(ILogger logger, string path);

    [LoggerMessage(EventId = 12, Level = LogLevel.Debug, Message = "The parent folder {Path} does not exist.")]
    public static partial void ParentMissing(ILogger logger, string path);

    [LoggerMessage(EventId = 13, Level = LogLevel.Warning, Message = "A temporary item of an interrupted operation could not be removed ({Kind}).")]
    public static partial void CleanupFailed(ILogger logger, StorageErrorKind kind, Exception exception);

    [LoggerMessage(EventId = 14, Level = LogLevel.Debug, Message = "The read of {Path} answered without the requested range; the range is cut out locally.")]
    public static partial void RangeIgnored(ILogger logger, string path);
}
