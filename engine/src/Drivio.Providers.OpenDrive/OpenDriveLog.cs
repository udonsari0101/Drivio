using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;

namespace Drivio.Providers.OpenDrive;

/// <summary>
/// The log messages of the provider. Information-level messages never name an item, a path, the user, the
/// session id or a link; item handles appear at Debug level only.
/// </summary>
internal static partial class OpenDriveLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Connected to OpenDrive (two-step verification: {TwoFactor}, versions kept: {Versions}).")]
    public static partial void Connected(ILogger logger, bool twoFactor, int versions);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "Disconnected from OpenDrive.")]
    public static partial void Disconnected(ILogger logger);

    [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "The OpenDrive session ended on the service; signing in again.")]
    public static partial void SessionRenewing(ILogger logger);

    [LoggerMessage(EventId = 4, Level = LogLevel.Debug, Message = "A saved OpenDrive session was reused.")]
    public static partial void SavedSessionReused(ILogger logger);

    [LoggerMessage(EventId = 5, Level = LogLevel.Debug, Message = "The saved OpenDrive session is no longer valid ({Reason}).")]
    public static partial void SavedSessionDropped(ILogger logger, string reason);

    [LoggerMessage(EventId = 6, Level = LogLevel.Information, Message = "The account asks for a two-step verification code (attempt {Attempt}).")]
    public static partial void SecondFactorRequested(ILogger logger, int attempt);

    [LoggerMessage(EventId = 7, Level = LogLevel.Warning, Message = "The two-step verification code was not accepted (attempt {Attempt}).")]
    public static partial void SecondFactorRejected(ILogger logger, int attempt);

    [LoggerMessage(EventId = 8, Level = LogLevel.Warning, Message = "Signing out of OpenDrive failed ({Kind}); the session ends on the service by itself.")]
    public static partial void SignOutFailed(ILogger logger, StorageErrorKind kind, Exception exception);

    [LoggerMessage(EventId = 9, Level = LogLevel.Debug, Message = "OpenDrive {Operation} {Item}")]
    public static partial void Request(ILogger logger, string operation, string item);

    [LoggerMessage(EventId = 10, Level = LogLevel.Debug, Message = "The service limits chunks to {Size} bytes; the rest of the upload is sent in smaller chunks.")]
    public static partial void ChunkLimitLearned(ILogger logger, long size);

    [LoggerMessage(EventId = 11, Level = LogLevel.Debug, Message = "The service already has {Uploaded} bytes of {Item}; the upload continues from there.")]
    public static partial void UploadResynchronised(ILogger logger, string item, long uploaded);

    [LoggerMessage(EventId = 12, Level = LogLevel.Warning, Message = "An unfinished upload could not be removed ({Kind}); an empty file may remain.")]
    public static partial void UploadCleanupFailed(ILogger logger, StorageErrorKind kind, Exception exception);

    [LoggerMessage(EventId = 13, Level = LogLevel.Debug, Message = "A folder listing changed while it was read; the rest is taken from a full listing.")]
    public static partial void ListingChanged(ILogger logger);

    [LoggerMessage(EventId = 14, Level = LogLevel.Debug, Message = "The server ignored the range request of {Item}; skipping to the offset.")]
    public static partial void RangeIgnored(ILogger logger, string item);

    [LoggerMessage(EventId = 15, Level = LogLevel.Warning, Message = "The temporary folder of a copy could not be removed ({Kind}).")]
    public static partial void CopyStagingCleanupFailed(ILogger logger, StorageErrorKind kind, Exception exception);

    [LoggerMessage(EventId = 16, Level = LogLevel.Debug, Message = "A file with the same content exists on the service; the upload of {Item} was completed without sending data.")]
    public static partial void UploadDeduplicated(ILogger logger, string item);

    [LoggerMessage(EventId = 17, Level = LogLevel.Warning, Message = "An item restored under another name could not be put back into the trash ({Kind}).")]
    public static partial void RestoreRollbackFailed(ILogger logger, StorageErrorKind kind, Exception exception);

    [LoggerMessage(EventId = 18, Level = LogLevel.Warning, Message = "The account details could not be read after the sign-in ({Kind}); the drive learns them at connect.")]
    public static partial void AccountAfterSignInFailed(ILogger logger, StorageErrorKind kind, Exception exception);

    [LoggerMessage(EventId = 19, Level = LogLevel.Debug, Message = "The OpenDrive session is alive.")]
    public static partial void SessionAlive(ILogger logger);
}
