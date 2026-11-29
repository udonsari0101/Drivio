using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;

namespace Drivio.Providers.YandexDisk;

/// <summary>
/// The log messages of the Yandex Disk provider. Nothing logged here carries a token, an upload or download
/// address or an account name; remote paths appear at Debug level only.
/// </summary>
internal static partial class YandexDiskLog
{
    /// <summary>The logger category of the provider; categories start with the family key.</summary>
    public const string Category = "yandex-disk";

    [LoggerMessage(EventId = 1, Level = LogLevel.Information,
        Message = "Yandex Disk connected: capacity known {HasCapacity}, file size limit {MaxFileSize} bytes.")]
    public static partial void Connected(ILogger logger, bool hasCapacity, long? maxFileSize);

    [LoggerMessage(EventId = 2, Level = LogLevel.Debug, Message = "{Method} {Endpoint} -> {Status} in {ElapsedMs} ms")]
    public static partial void Exchange(ILogger logger, string method, string endpoint, int status, long elapsedMs);

    [LoggerMessage(EventId = 3, Level = LogLevel.Debug, Message = "{Operation} of {Path} runs asynchronously on the server; waiting for it.")]
    public static partial void OperationStarted(ILogger logger, string operation, string path);

    [LoggerMessage(EventId = 4, Level = LogLevel.Debug, Message = "Asynchronous {Operation} finished with '{Status}' after {Polls} status request(s).")]
    public static partial void OperationFinished(ILogger logger, string operation, string status, int polls);

    [LoggerMessage(EventId = 5, Level = LogLevel.Information,
        Message = "Reading the state of an asynchronous {Operation} failed ({Kind}); asking again in {DelaySeconds} s.")]
    public static partial void OperationPollRetry(ILogger logger, string operation, StorageErrorKind kind, double delaySeconds);

    [LoggerMessage(EventId = 6, Level = LogLevel.Warning,
        Message = "The service reported an unknown state '{Status}' for an asynchronous {Operation}; it is treated as still running.")]
    public static partial void OperationUnknownStatus(ILogger logger, string operation, string status);

    [LoggerMessage(EventId = 7, Level = LogLevel.Information,
        Message = "The server ignored the byte range of a download; the bytes before the offset are skipped while reading.")]
    public static partial void RangeIgnored(ILogger logger);

    [LoggerMessage(EventId = 8, Level = LogLevel.Debug, Message = "The download address of {Path} expired ({Status}); asking for a new one.")]
    public static partial void DownloadLinkExpired(ILogger logger, string path, int status);

    [LoggerMessage(EventId = 9, Level = LogLevel.Warning,
        Message = "A download address points to a host that is not one of the service's download servers; it is fetched without the access token.")]
    public static partial void ForeignDownloadHost(ILogger logger);

    [LoggerMessage(EventId = 10, Level = LogLevel.Debug, Message = "Upload of {Path}: {Length} bytes, overwrite {Overwrite}.")]
    public static partial void UploadStarted(ILogger logger, string path, long length, bool overwrite);

    [LoggerMessage(EventId = 11, Level = LogLevel.Debug, Message = "The upload of {Path} was accepted and is being moved into the disk; waiting for it.")]
    public static partial void UploadAccepted(ILogger logger, string path);

    [LoggerMessage(EventId = 12, Level = LogLevel.Warning,
        Message = "The account could not be read after the sign-in ({Kind}); the drive shows no account name until it connects.")]
    public static partial void AccountAfterSignInFailed(ILogger logger, StorageErrorKind kind);

    [LoggerMessage(EventId = 13, Level = LogLevel.Information, Message = "Signed in to Yandex Disk.")]
    public static partial void SignedIn(ILogger logger);
}
