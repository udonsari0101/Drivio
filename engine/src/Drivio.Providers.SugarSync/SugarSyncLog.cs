using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;

namespace Drivio.Providers.SugarSync;

/// <summary>
/// The log messages of the SugarSync provider. Nothing logged here carries a password, a key, a token, the
/// account name or a name of the user's content; requests appear at Debug level with method, resource path
/// (identifiers only) and status.
/// </summary>
internal static partial class SugarSyncLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Information,
        Message = "SugarSync connected: {SyncFolders} top-level folder(s), {Shares} received share(s).")]
    public static partial void Connected(ILogger logger, int syncFolders, int shares);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "SugarSync connection closed.")]
    public static partial void Disconnected(ILogger logger);

    [LoggerMessage(EventId = 3, Level = LogLevel.Debug, Message = "{Method} {Resource} -> {Status} in {ElapsedMs} ms")]
    public static partial void Exchange(ILogger logger, string method, string resource, int status, long elapsedMs);

    [LoggerMessage(EventId = 4, Level = LogLevel.Information, Message = "Signing in to SugarSync with the account's password.")]
    public static partial void SigningInWithPassword(ILogger logger);

    [LoggerMessage(EventId = 5, Level = LogLevel.Debug, Message = "Requesting a new SugarSync access token ({Reason}).")]
    public static partial void RenewingAccessToken(ILogger logger, string reason);

    [LoggerMessage(EventId = 6, Level = LogLevel.Information,
        Message = "The saved SugarSync sign-in is no longer accepted ({Status}); signing in again.")]
    public static partial void RefreshTokenRefused(ILogger logger, int status);

    [LoggerMessage(EventId = 7, Level = LogLevel.Warning,
        Message = "SugarSync refused the account's credentials (attempt {Attempt}).")]
    public static partial void CredentialsRefused(ILogger logger, int attempt);

    [LoggerMessage(EventId = 8, Level = LogLevel.Debug, Message = "The service rejected the access token; it is renewed and the request repeated.")]
    public static partial void AccessTokenRejected(ILogger logger);

    [LoggerMessage(EventId = 9, Level = LogLevel.Warning,
        Message = "The service handed out an address on a host that is not its API host; the request is refused.")]
    public static partial void UntrustedServiceAddress(ILogger logger);

    [LoggerMessage(EventId = 10, Level = LogLevel.Warning,
        Message = "Removing a file that an interrupted upload had created failed ({Kind}).")]
    public static partial void UploadCleanupFailed(ILogger logger, StorageErrorKind kind);

    [LoggerMessage(EventId = 11, Level = LogLevel.Warning,
        Message = "The service did not apply the requested modification time to a file; the time it reports is kept.")]
    public static partial void ModifiedTimeNotApplied(ILogger logger);

    [LoggerMessage(EventId = 12, Level = LogLevel.Debug, Message = "A received share is skipped: {Reason}.")]
    public static partial void ShareSkipped(ILogger logger, string reason);

    [LoggerMessage(EventId = 13, Level = LogLevel.Debug, Message = "Deleted {Count} item(s) below a folder before deleting the folder itself.")]
    public static partial void TreeDeleted(ILogger logger, int count);

    [LoggerMessage(EventId = 14, Level = LogLevel.Debug, Message = "Emptying the Deleted Files folder: {Count} item(s) removed.")]
    public static partial void TrashEmptied(ILogger logger, int count);

    [LoggerMessage(EventId = 15, Level = LogLevel.Warning,
        Message = "Reading the signed-in account after the sign-in failed ({Kind}); the drive shows no account name until it connects.")]
    public static partial void AccountAfterSignInFailed(ILogger logger, StorageErrorKind kind);

    [LoggerMessage(EventId = 16, Level = LogLevel.Debug, Message = "A top-level collection could not be read and is left out ({Kind}).")]
    public static partial void TopLevelSourceSkipped(ILogger logger, StorageErrorKind kind);
}
