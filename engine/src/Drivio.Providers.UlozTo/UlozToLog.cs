using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;

namespace Drivio.Providers.UlozTo;

/// <summary>
/// The log messages of the provider. Information-level messages name the API host only - never an account,
/// an item name, a token, an upload or download address; item handles appear at Debug level only.
/// </summary>
internal static partial class UlozToLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Connected to Uloz.to at {Host}.")]
    public static partial void Connected(ILogger logger, string host);

    [LoggerMessage(EventId = 2, Level = LogLevel.Debug, Message = "Signed in to Uloz.to; the session is valid for {Seconds} s.")]
    public static partial void SignedIn(ILogger logger, long seconds);

    [LoggerMessage(EventId = 3, Level = LogLevel.Debug, Message = "The Uloz.to session is renewed ({Reason}).")]
    public static partial void SessionRenewed(ILogger logger, string reason);

    [LoggerMessage(EventId = 4, Level = LogLevel.Information, Message = "Disconnected from Uloz.to at {Host}.")]
    public static partial void Disconnected(ILogger logger, string host);

    [LoggerMessage(EventId = 5, Level = LogLevel.Debug, Message = "Uloz.to {Operation} {Item}")]
    public static partial void Request(ILogger logger, string operation, string item);

    [LoggerMessage(EventId = 6, Level = LogLevel.Debug, Message = "Uloz.to {Operation} answered HTTP {Status} code {Code} ({Kind}).")]
    public static partial void RequestFailed(ILogger logger, string operation, int status, string? code, StorageErrorKind kind);

    [LoggerMessage(EventId = 7, Level = LogLevel.Debug, Message = "A download link of {Item} was no longer valid (HTTP {Status}); asking for a new one.")]
    public static partial void StaleLink(ILogger logger, string item, int status);

    [LoggerMessage(EventId = 8, Level = LogLevel.Debug, Message = "The content server ignored the range request of {Item}; skipping to the offset.")]
    public static partial void RangeIgnored(ILogger logger, string item);

    [LoggerMessage(EventId = 9, Level = LogLevel.Warning, Message = "The replaced file could not be moved to the trash after the upload ({Kind}); both files stay in the folder.")]
    public static partial void ReplaceCleanupFailed(ILogger logger, StorageErrorKind kind, Exception exception);

    [LoggerMessage(EventId = 10, Level = LogLevel.Warning, Message = "An upload session could not be discarded on the service ({Kind}); the service drops it when it expires.")]
    public static partial void AbortFailed(ILogger logger, StorageErrorKind kind, Exception exception);

    [LoggerMessage(EventId = 11, Level = LogLevel.Debug, Message = "Upload session: chunk {Chunk} ({Length} bytes) at {Offset}.")]
    public static partial void SessionChunk(ILogger logger, long chunk, long length, long offset);

    [LoggerMessage(EventId = 12, Level = LogLevel.Warning, Message = "The service's digest of an uploaded file does not match the content that was sent; the upload is discarded.")]
    public static partial void DigestMismatch(ILogger logger);

    [LoggerMessage(EventId = 13, Level = LogLevel.Debug, Message = "The service refused the stored credentials (attempt {Attempt}).")]
    public static partial void CredentialsRejected(ILogger logger, int attempt);

    [LoggerMessage(EventId = 14, Level = LogLevel.Warning, Message = "A file moved to the trash to make room for a move could not be restored after the move failed ({Kind}).")]
    public static partial void ReplaceRollbackFailed(ILogger logger, StorageErrorKind kind, Exception exception);

    [LoggerMessage(EventId = 15, Level = LogLevel.Debug, Message = "The digest of {Item} is not available ({Kind}).")]
    public static partial void DigestUnavailable(ILogger logger, string item, StorageErrorKind kind);

    [LoggerMessage(EventId = 16, Level = LogLevel.Debug, Message = "Upload session status: {Status}.")]
    public static partial void SessionStatus(ILogger logger, string status);

    [LoggerMessage(EventId = 17, Level = LogLevel.Debug, Message = "The upload link of a session was renewed.")]
    public static partial void UploadLinkRenewed(ILogger logger);

    [LoggerMessage(EventId = 18, Level = LogLevel.Debug, Message = "An upload session could not be resumed ({Reason}).")]
    public static partial void ResumeRefused(ILogger logger, string reason);

    [LoggerMessage(EventId = 19, Level = LogLevel.Debug, Message = "The service stored an uploaded file under another name; it is renamed to the requested one.")]
    public static partial void NameChangedByService(ILogger logger);
}
