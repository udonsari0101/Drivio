using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;

namespace Drivio.Providers.Sftp.Internal;

/// <summary>
/// The provider's log events. Nothing secret is ever logged; remote paths appear at Debug level only,
/// addresses (host and port) and fingerprints may appear at Information level.
/// </summary>
internal static partial class SftpLog
{
    /// <summary>Logger category of the provider.</summary>
    public const string Category = "sftp";

    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "SFTP connection established to {Address} (address {AddressIndex}, server '{Server}', SFTP version {Version})")]
    public static partial void Connected(ILogger logger, string address, int addressIndex, string? server, int version);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "SFTP address {Address} (address {AddressIndex}) could not be reached ({Kind}); trying the next address")]
    public static partial void AddressUnreachable(ILogger logger, string address, int addressIndex, StorageErrorKind kind);

    [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "SSH host key of {Address} accepted by the user ({KeyType} SHA256:{Fingerprint}, remembered: {Remembered})")]
    public static partial void HostKeyAccepted(ILogger logger, string address, string keyType, string fingerprint, bool remembered);

    [LoggerMessage(EventId = 4, Level = LogLevel.Warning, Message = "The SSH host key of {Address} differs from the fingerprint stored with the drive; the connection was stopped before signing in")]
    public static partial void HostKeyChanged(ILogger logger, string address);

    [LoggerMessage(EventId = 5, Level = LogLevel.Warning, Message = "The SSH host key of {Address} was not accepted ({Problem})")]
    public static partial void HostKeyRejected(ILogger logger, string address, string problem);

    [LoggerMessage(EventId = 6, Level = LogLevel.Information, Message = "SFTP connection to {Address} was lost; it is replaced on the next request")]
    public static partial void ConnectionLost(ILogger logger, string address);

    [LoggerMessage(EventId = 7, Level = LogLevel.Debug, Message = "SFTP connection pool grew to {Count} connections")]
    public static partial void PoolGrew(ILogger logger, int count);

    [LoggerMessage(EventId = 8, Level = LogLevel.Debug, Message = "An additional SFTP connection could not be opened ({Kind}); the pool stays at {Count}")]
    public static partial void PoolGrowthFailed(ILogger logger, StorageErrorKind kind, int count);

    [LoggerMessage(EventId = 9, Level = LogLevel.Debug, Message = "Closed an idle SFTP connection; {Count} remain")]
    public static partial void IdleConnectionClosed(ILogger logger, int count);

    [LoggerMessage(EventId = 10, Level = LogLevel.Debug, Message = "Repeating '{Operation}' on a new connection after the connection was lost")]
    public static partial void RetryingAfterConnectionLoss(ILogger logger, string operation);

    [LoggerMessage(EventId = 11, Level = LogLevel.Warning, Message = "A temporary file of the SFTP provider could not be removed ({Kind})")]
    public static partial void CleanupFailed(ILogger logger, StorageErrorKind kind);

    [LoggerMessage(EventId = 12, Level = LogLevel.Debug, Message = "Temporary SFTP file '{Path}' could not be removed")]
    public static partial void CleanupFailedPath(ILogger logger, string path, Exception exception);

    [LoggerMessage(EventId = 13, Level = LogLevel.Information, Message = "The SFTP server does not run commands for this drive ({Reason}); copies go through this computer")]
    public static partial void CommandsUnavailable(ILogger logger, string reason);

    [LoggerMessage(EventId = 14, Level = LogLevel.Debug, Message = "Server-side command for '{Operation}' failed with exit status {Status}; falling back to a copy through this computer")]
    public static partial void CommandFailed(ILogger logger, string operation, int? status);

    [LoggerMessage(EventId = 15, Level = LogLevel.Debug, Message = "Symbolic link '{Path}' could not be resolved")]
    public static partial void LinkUnresolved(ILogger logger, string path, Exception? exception);

    [LoggerMessage(EventId = 16, Level = LogLevel.Error, Message = "The SSH client library does not match the SFTP provider")]
    public static partial void LibraryMismatch(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 17, Level = LogLevel.Debug, Message = "SFTP request '{Operation}' failed for '{Path}'")]
    public static partial void RequestFailed(ILogger logger, string operation, string path, Exception exception);

    [LoggerMessage(EventId = 18, Level = LogLevel.Information, Message = "SFTP server at {Address} asked sign-in questions; additional connections are not opened without the user")]
    public static partial void InteractiveSignIn(ILogger logger, string address);

    [LoggerMessage(EventId = 19, Level = LogLevel.Debug, Message = "SFTP connection closing failed")]
    public static partial void CloseFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 20, Level = LogLevel.Information, Message = "SFTP root resolved to the account's home directory")]
    public static partial void RootIsHome(ILogger logger);

    [LoggerMessage(EventId = 21, Level = LogLevel.Debug, Message = "SFTP root is '{Root}' (home '{Home}')")]
    public static partial void RootResolved(ILogger logger, string root, string home);

    [LoggerMessage(EventId = 22, Level = LogLevel.Debug, Message = "SFTP connection dropped while signing in; trying once more")]
    public static partial void RetryingSignIn(ILogger logger);

    [LoggerMessage(EventId = 23, Level = LogLevel.Debug, Message = "The SSH connection for server-side commands could not be opened ({Kind})")]
    public static partial void CommandConnectionFailed(ILogger logger, StorageErrorKind kind, Exception exception);

    [LoggerMessage(EventId = 24, Level = LogLevel.Debug, Message = "The server refused to run a command")]
    public static partial void CommandRefused(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 25, Level = LogLevel.Debug, Message = "SFTP extension '{Extension}' is not available on this server")]
    public static partial void ExtensionUnavailable(ILogger logger, string extension, Exception? exception);
}
