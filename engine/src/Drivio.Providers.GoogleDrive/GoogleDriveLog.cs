using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;

namespace Drivio.Providers.GoogleDrive;

/// <summary>
/// The log messages of the provider. Information-level messages name the storage kind, the mounted part of the
/// account and counts; item names, ids, account addresses, tokens and upload addresses never appear above
/// Debug level, and tokens and upload addresses never at all.
/// </summary>
internal static partial class GoogleDriveLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Connected to {StorageKey}: {Root} (account type {AccountType}, read-only scope {ReadOnlyScope}).")]
    public static partial void Connected(ILogger logger, string storageKey, string root, string accountType, bool readOnlyScope);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "Disconnected from {StorageKey}.")]
    public static partial void Disconnected(ILogger logger, string storageKey);

    [LoggerMessage(EventId = 3, Level = LogLevel.Warning, Message = "{Operation} was refused with {Code}; trying again in {DelaySeconds:0.###} s (attempt {Attempt} of {MaxAttempts}).")]
    public static partial void BackingOff(ILogger logger, string operation, string code, double delaySeconds, int attempt, int maxAttempts);

    [LoggerMessage(EventId = 4, Level = LogLevel.Debug, Message = "{Method} {Operation} {Item}")]
    public static partial void Request(ILogger logger, string method, string operation, string item);

    [LoggerMessage(EventId = 5, Level = LogLevel.Warning, Message = "Drive reported an incomplete search while listing; some entries may be missing from this page.")]
    public static partial void IncompleteSearch(ILogger logger);

    [LoggerMessage(EventId = 6, Level = LogLevel.Debug, Message = "Upload session started for {Length} bytes.")]
    public static partial void SessionStarted(ILogger logger, long length);

    [LoggerMessage(EventId = 7, Level = LogLevel.Debug, Message = "The upload session could not be cancelled on the service ({Kind}); it expires by itself.")]
    public static partial void AbortFailed(ILogger logger, StorageErrorKind kind, Exception exception);

    [LoggerMessage(EventId = 8, Level = LogLevel.Warning, Message = "The change cursor is no longer accepted; the drive's cached metadata is reset.")]
    public static partial void ChangeCursorReset(ILogger logger);

    [LoggerMessage(EventId = 9, Level = LogLevel.Warning, Message = "The uploaded content does not match the expected {Algorithm} digest.")]
    public static partial void DigestMismatch(ILogger logger, string algorithm);

    [LoggerMessage(EventId = 10, Level = LogLevel.Warning, Message = "The file created by an upload with a mismatching digest could not be removed again.")]
    public static partial void DigestCleanupFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 11, Level = LogLevel.Information, Message = "Signed in to {StorageKey}.")]
    public static partial void SignedIn(ILogger logger, string storageKey);

    [LoggerMessage(EventId = 12, Level = LogLevel.Warning, Message = "The account of the new sign-in could not be read ({Kind}).")]
    public static partial void AccountAfterSignInFailed(ILogger logger, StorageErrorKind kind, Exception exception);

    [LoggerMessage(EventId = 13, Level = LogLevel.Debug, Message = "Export of a native document was too large for the export call; using its export link.")]
    public static partial void ExportLinkFallback(ILogger logger);
}
