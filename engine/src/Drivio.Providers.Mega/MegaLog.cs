using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;

namespace Drivio.Providers.Mega;

/// <summary>
/// The log messages of the provider. Information-level messages name the API host and counts, never an
/// e-mail address, a name, a path, a key, a session or an address with a token; node handles appear at
/// Debug level only.
/// </summary>
internal static partial class MegaLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Connected to MEGA at {Host}: {Nodes} nodes, session {How}.")]
    public static partial void Connected(ILogger logger, string host, int nodes, string how);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "Disconnected from MEGA at {Host}.")]
    public static partial void Disconnected(ILogger logger, string host);

    [LoggerMessage(EventId = 3, Level = LogLevel.Debug, Message = "MEGA command {Command} {Item}")]
    public static partial void Command(ILogger logger, string command, string item);

    [LoggerMessage(EventId = 4, Level = LogLevel.Debug, Message = "MEGA command {Command} answered {Error}.")]
    public static partial void CommandFailed(ILogger logger, string command, string error);

    [LoggerMessage(EventId = 5, Level = LogLevel.Debug, Message = "MEGA {Command} asked to try again (attempt {Attempt}); waiting {Milliseconds} ms.")]
    public static partial void Again(ILogger logger, string command, int attempt, double milliseconds);

    [LoggerMessage(EventId = 6, Level = LogLevel.Debug, Message = "MEGA {Operation} failed with HTTP {Status}.")]
    public static partial void HttpFailed(ILogger logger, string operation, int status);

    [LoggerMessage(EventId = 7, Level = LogLevel.Warning, Message = "The transfer quota of the MEGA account is used up; it returns in {Seconds} s (-1: unknown).")]
    public static partial void TransferQuota(ILogger logger, double seconds);

    [LoggerMessage(EventId = 8, Level = LogLevel.Debug, Message = "The download address of {Item} is no longer valid (HTTP {Status}); asking for a new one.")]
    public static partial void StaleDownloadAddress(ILogger logger, string item, int status);

    [LoggerMessage(EventId = 9, Level = LogLevel.Information, Message = "The stored MEGA session was not accepted ({Reason}); signing in with the password.")]
    public static partial void SessionRejected(ILogger logger, string reason);

    [LoggerMessage(EventId = 10, Level = LogLevel.Information, Message = "Signed in to MEGA (account version {Version}, two-factor {TwoFactor}); the session is stored.")]
    public static partial void SignedIn(ILogger logger, int version, bool twoFactor);

    [LoggerMessage(EventId = 11, Level = LogLevel.Information, Message = "The MEGA account asks for a two-factor code (attempt {Attempt}).")]
    public static partial void TwoFactorRequired(ILogger logger, int attempt);

    [LoggerMessage(EventId = 12, Level = LogLevel.Warning, Message = "A key of node {Item} could not be used ({Reason}); the node is left out.")]
    public static partial void UndecryptableNode(ILogger logger, string item, string reason);

    [LoggerMessage(EventId = 13, Level = LogLevel.Warning, Message = "A share key failed its authentication check and was ignored (node {Item}).")]
    public static partial void ShareKeyRejected(ILogger logger, string item);

    [LoggerMessage(EventId = 14, Level = LogLevel.Information, Message = "The MEGA change stream asked for a full reload; the local tree was fetched again ({Nodes} nodes).")]
    public static partial void TreeReloaded(ILogger logger, int nodes);

    [LoggerMessage(EventId = 15, Level = LogLevel.Debug, Message = "Applied {Packets} action packets; the tree is at the new position.")]
    public static partial void PacketsApplied(ILogger logger, int packets);

    [LoggerMessage(EventId = 16, Level = LogLevel.Warning, Message = "The content of {Item} failed the MAC check; the download is reported as corrupt.")]
    public static partial void MacMismatch(ILogger logger, string item);

    [LoggerMessage(EventId = 17, Level = LogLevel.Debug, Message = "Upload of {Item}: piece at {Offset} of {Length} bytes.")]
    public static partial void UploadPiece(ILogger logger, string item, long offset, long length);

    [LoggerMessage(EventId = 18, Level = LogLevel.Warning, Message = "A step of a MEGA operation could not be undone after a later step failed ({Kind}).")]
    public static partial void RollbackFailed(ILogger logger, StorageErrorKind kind, Exception exception);

    [LoggerMessage(EventId = 19, Level = LogLevel.Debug, Message = "The MEGA session was ended on the server.")]
    public static partial void LoggedOut(ILogger logger);

    [LoggerMessage(EventId = 20, Level = LogLevel.Debug, Message = "Ending the MEGA session on the server failed ({Kind}); it expires on its own.")]
    public static partial void LogoutFailed(ILogger logger, StorageErrorKind kind, Exception exception);

    [LoggerMessage(EventId = 21, Level = LogLevel.Warning, Message = "The account details could not be read after the sign-in ({Kind}); the drive learns them at connect.")]
    public static partial void AccountAfterSignInFailed(ILogger logger, StorageErrorKind kind, Exception exception);

    [LoggerMessage(EventId = 22, Level = LogLevel.Debug, Message = "Share keys of {Count} new nodes were sent for the outgoing share {Share}.")]
    public static partial void ShareKeysSent(ILogger logger, int count, string share);

    [LoggerMessage(EventId = 23, Level = LogLevel.Information, Message = "The MEGA credentials were entered in a prompt; remembered: {Remembered}.")]
    public static partial void CredentialsPrompted(ILogger logger, bool remembered);
}
