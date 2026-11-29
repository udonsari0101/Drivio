using FluentFTP;
using Microsoft.Extensions.Logging;

namespace Drivio.Providers.Ftp;

/// <summary>
/// The log messages of the FTP provider. Information-level messages name the server address at most -
/// never a remote path, a user name or a secret; paths appear at Debug level only.
/// </summary>
internal static partial class FtpLog
{
    /// <summary>The logger category of the provider.</summary>
    public const string ProviderCategory = "ftp.provider";

    /// <summary>The logger category of the client library's protocol trace.</summary>
    public const string ClientCategory = "ftp.client";

    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Connected to {Address} (address {AddressIndex}, {Tls}): {Server}")]
    public static partial void Connected(ILogger logger, string address, int addressIndex, FtpTlsMode tls, string server);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "The FTP server at {Address} cannot be reached; trying the next address")]
    public static partial void AddressFailed(ILogger logger, string address, Exception exception);

    [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "Sign-in at {Address} was refused (attempt {Attempt})")]
    public static partial void SignInRefused(ILogger logger, string address, int attempt);

    [LoggerMessage(EventId = 4, Level = LogLevel.Information, Message = "The server does not offer compressed transfers; MODE Z is not used")]
    public static partial void ModeZUnavailable(ILogger logger);

    [LoggerMessage(EventId = 5, Level = LogLevel.Information, Message = "The certificate of {Server} was accepted by the user ({Decision})")]
    public static partial void CertificateAccepted(ILogger logger, string server, string decision);

    [LoggerMessage(EventId = 6, Level = LogLevel.Warning, Message = "The certificate of {Server} failed validation ({Problems}) and was not accepted")]
    public static partial void CertificateRejected(ILogger logger, string server, string problems);

    [LoggerMessage(EventId = 7, Level = LogLevel.Information, Message = "The server limits the number of connections; using at most {Limit}")]
    public static partial void ConnectionLimitLowered(ILogger logger, int limit);

    [LoggerMessage(EventId = 8, Level = LogLevel.Debug, Message = "A connection was closed instead of being reused ({Reason})")]
    public static partial void ConnectionDiscarded(ILogger logger, string reason);

    [LoggerMessage(EventId = 9, Level = LogLevel.Debug, Message = "Closing a connection failed")]
    public static partial void CloseFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 10, Level = LogLevel.Debug, Message = "Opening a spare connection failed")]
    public static partial void WarmUpFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 11, Level = LogLevel.Debug, Message = "Listing times of the server differ from UTC by {Offset}")]
    public static partial void ListTimeOffsetLearned(ILogger logger, TimeSpan offset);

    [LoggerMessage(EventId = 12, Level = LogLevel.Debug, Message = "The server does not accept 'LIST -a'; listing without it")]
    public static partial void ListAllFilesUnsupported(ILogger logger);

    [LoggerMessage(EventId = 13, Level = LogLevel.Debug, Message = "Removing the temporary upload {Path} failed")]
    public static partial void TemporaryCleanupFailed(ILogger logger, string path, Exception exception);

    [LoggerMessage(EventId = 14, Level = LogLevel.Debug, Message = "Uploading through a temporary name was refused in {Folder}; writing the target directly")]
    public static partial void DirectUploadFallback(ILogger logger, string folder);

    [LoggerMessage(EventId = 15, Level = LogLevel.Debug, Message = "Setting the times of {Path} failed")]
    public static partial void SetTimesFailed(ILogger logger, string path, Exception exception);

    [LoggerMessage(EventId = 16, Level = LogLevel.Debug, Message = "A pooled connection did not answer and is replaced")]
    public static partial void StaleConnection(ILogger logger, Exception? exception);

    [LoggerMessage(EventId = 17, Level = LogLevel.Information, Message = "Disconnected from {Address}")]
    public static partial void Disconnected(ILogger logger, string address);

    [LoggerMessage(EventId = 18, Level = LogLevel.Debug, Message = "The symbolic link {Path} could not be resolved")]
    public static partial void BrokenLink(ILogger logger, string path);

    [LoggerMessage(EventId = 19, Level = LogLevel.Information, Message = "The server at {Address} refused TLS 1.2; using TLS 1.3")]
    public static partial void TlsFallback(ILogger logger, string address);
}

/// <summary>
/// Routes the protocol trace of the client library into the provider's logging at Trace level. The library
/// is configured not to log user names, passwords or host names; its warnings and errors may name remote
/// paths, so they go to Debug, never higher.
/// </summary>
internal sealed class FtpClientLogger(ILogger logger, int connection) : IFtpLogger
{
    /// <inheritdoc />
    public void Log(FtpLogEntry entry)
    {
        LogLevel level = entry.Severity is FtpTraceLevel.Warn or FtpTraceLevel.Error ? LogLevel.Debug : LogLevel.Trace;
        if (!logger.IsEnabled(level))
        {
            return;
        }

#pragma warning disable CA1848, CA2254 // The library hands over finished text; a message template cannot be used.
        logger.Log(level, entry.Exception, "[{Connection}] {Message}", connection, entry.Message);
#pragma warning restore CA1848, CA2254
    }
}
