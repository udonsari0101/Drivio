using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;

namespace Drivio.Providers.Box;

/// <summary>
/// The log messages of the Box provider. Nothing logged here carries a token, a signed address or a name of
/// the user's content; requests appear at Debug level with method, resource path (ids only) and status.
/// </summary>
internal static partial class BoxLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Information,
        Message = "Box connected: work account {Work}, upload limit {MaxUploadSize} bytes.")]
    public static partial void Connected(ILogger logger, bool work, long? maxUploadSize);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "Box connection closed.")]
    public static partial void Disconnected(ILogger logger);

    [LoggerMessage(EventId = 3, Level = LogLevel.Debug, Message = "{Method} {Resource} -> {Status} in {ElapsedMs} ms")]
    public static partial void Exchange(ILogger logger, string method, string resource, int status, long elapsedMs);

    [LoggerMessage(EventId = 4, Level = LogLevel.Information,
        Message = "The service did not apply a modification time to an existing file; times are now set by storing the content again as a new version.")]
    public static partial void SetTimesByUpload(ILogger logger);

    [LoggerMessage(EventId = 5, Level = LogLevel.Debug,
        Message = "Upload session {SessionId}: {TotalParts} parts of {PartSize} bytes for {TotalLength} bytes.")]
    public static partial void SessionStarted(ILogger logger, string sessionId, int totalParts, long partSize, long totalLength);

    [LoggerMessage(EventId = 6, Level = LogLevel.Debug,
        Message = "Upload session {SessionId}: the service is still assembling the parts; the commit is repeated in {DelaySeconds} s.")]
    public static partial void CommitPending(ILogger logger, string sessionId, double delaySeconds);

    [LoggerMessage(EventId = 7, Level = LogLevel.Debug,
        Message = "Upload session below the service's chunked minimum ({TotalLength} bytes); the parts are collected locally and sent in one upload.")]
    public static partial void BufferedSession(ILogger logger, long totalLength);

    [LoggerMessage(EventId = 8, Level = LogLevel.Warning,
        Message = "The service reports a digest for the uploaded content that differs from the content sent ({Operation}).")]
    public static partial void DigestMismatch(ILogger logger, string operation);

    [LoggerMessage(EventId = 9, Level = LogLevel.Debug, Message = "Long-poll server answered '{Message}'.")]
    public static partial void RealtimeMessage(ILogger logger, string message);

    [LoggerMessage(EventId = 10, Level = LogLevel.Information,
        Message = "The change cursor of the drive is no longer accepted ({Kind}); the feed restarts from the current position.")]
    public static partial void CursorReset(ILogger logger, StorageErrorKind kind);

    [LoggerMessage(EventId = 11, Level = LogLevel.Debug,
        Message = "The file is not ready for download yet; retrying in {DelaySeconds} s.")]
    public static partial void DownloadNotReady(ILogger logger, double delaySeconds);

    [LoggerMessage(EventId = 12, Level = LogLevel.Debug,
        Message = "Name lookup falls back to listing the folder ({Kind}).")]
    public static partial void LookupByListing(ILogger logger, StorageErrorKind kind);

    [LoggerMessage(EventId = 13, Level = LogLevel.Warning,
        Message = "Discarding a temporary upload file failed.")]
    public static partial void SpoolCleanupFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 14, Level = LogLevel.Warning,
        Message = "Reading the signed-in account after the sign-in failed ({Kind}); the drive shows no account name until it connects.")]
    public static partial void AccountAfterSignInFailed(ILogger logger, StorageErrorKind kind);

    [LoggerMessage(EventId = 15, Level = LogLevel.Debug,
        Message = "Emptying the trash: {Count} item(s) removed.")]
    public static partial void TrashEmptied(ILogger logger, int count);

    [LoggerMessage(EventId = 16, Level = LogLevel.Warning,
        Message = "The service handed out an address on a host that is not one of its own; the request is refused.")]
    public static partial void UntrustedServiceAddress(ILogger logger);
}
