using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;

namespace Drivio.Providers.MicrosoftGraph;

/// <summary>
/// The log messages of the provider. Information-level messages name the storage kind, the cloud and the kind
/// of drive but never an item name, an id, a token or a pre-authenticated address; ids appear at Debug level only.
/// </summary>
internal static partial class GraphLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Connected to {StorageKey} in {Cloud} ({Root}, drive type {DriveType}).")]
    public static partial void Connected(ILogger logger, string storageKey, string cloud, string root, string driveType);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "Disconnected from {StorageKey}.")]
    public static partial void Disconnected(ILogger logger, string storageKey);

    [LoggerMessage(EventId = 3, Level = LogLevel.Debug, Message = "{Method} {Operation} answered {Status} ({Code}).")]
    public static partial void RequestFailed(ILogger logger, string method, string operation, int status, string code);

    [LoggerMessage(EventId = 4, Level = LogLevel.Debug, Message = "Upload session for {Target}: {Length} bytes.")]
    public static partial void SessionStarted(ILogger logger, string target, long length);

    [LoggerMessage(EventId = 5, Level = LogLevel.Debug, Message = "Upload session: the service holds {Committed} of {Length} bytes.")]
    public static partial void SessionCommitted(ILogger logger, long committed, long length);

    [LoggerMessage(EventId = 6, Level = LogLevel.Warning, Message = "An abandoned upload session could not be cancelled ({Kind}); the service discards it when it expires.")]
    public static partial void SessionAbortFailed(ILogger logger, StorageErrorKind kind);

    [LoggerMessage(EventId = 7, Level = LogLevel.Debug, Message = "Copy {Source}: {Status}, {Percent} % done.")]
    public static partial void CopyProgress(ILogger logger, string source, string status, double percent);

    [LoggerMessage(EventId = 8, Level = LogLevel.Information, Message = "The change cursor of the drive is no longer accepted ({Code}); the cached tree is rebuilt.")]
    public static partial void ChangeFeedReset(ILogger logger, string code);

    [LoggerMessage(EventId = 9, Level = LogLevel.Debug, Message = "The pre-authenticated download address of {Item} expired; asking for a new one.")]
    public static partial void DownloadAddressExpired(ILogger logger, string item);

    [LoggerMessage(EventId = 10, Level = LogLevel.Debug, Message = "The download server ignored the requested range; skipping {Offset} bytes locally.")]
    public static partial void RangeIgnored(ILogger logger, long offset);

    [LoggerMessage(EventId = 11, Level = LogLevel.Warning, Message = "The account of the new sign-in could not be read ({Kind}); the drive shows no account name until it connects.")]
    public static partial void AccountUnavailable(ILogger logger, StorageErrorKind kind);

    [LoggerMessage(EventId = 12, Level = LogLevel.Debug, Message = "Replacing {Target}: removing the item that holds the name first.")]
    public static partial void ReplacingTarget(ILogger logger, string target);

    [LoggerMessage(EventId = 13, Level = LogLevel.Information, Message = "Shared items are listed through an interface the service has deprecated; it may return nothing.")]
    public static partial void SharedWithMeDeprecated(ILogger logger);

    [LoggerMessage(EventId = 14, Level = LogLevel.Debug, Message = "The root of a document library could not be read ({Kind}); it is left out of the site's root.")]
    public static partial void LibraryUnavailable(ILogger logger, StorageErrorKind kind);
}
