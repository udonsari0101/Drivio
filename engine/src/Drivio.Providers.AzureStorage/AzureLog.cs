using Microsoft.Extensions.Logging;

namespace Drivio.Providers.AzureStorage;

/// <summary>
/// The log messages of the Azure Storage provider. Nothing logged here carries a secret; names of items
/// appear at Debug level only.
/// </summary>
internal static partial class AzureLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Information,
        Message = "Azure Storage connected to {Host} ({Service}, {Scope}); blob versions {Versioning}.")]
    public static partial void Connected(ILogger logger, string host, string service, string scope, string versioning);

    [LoggerMessage(EventId = 2, Level = LogLevel.Debug, Message = "{Request} -> {Status} in {ElapsedMs} ms")]
    public static partial void Exchange(ILogger logger, string request, int status, long elapsedMs);

    [LoggerMessage(EventId = 3, Level = LogLevel.Warning,
        Message = "The clock of this computer differs from the storage service's by {Skew}; requests are signed with the service's time.")]
    public static partial void ClockSkew(ILogger logger, TimeSpan skew);

    [LoggerMessage(EventId = 4, Level = LogLevel.Debug, Message = "{Operation} '{Name}'")]
    public static partial void Item(ILogger logger, string operation, string name);

    [LoggerMessage(EventId = 5, Level = LogLevel.Debug, Message = "Waiting for a server-side copy ({Status}, {Progress}).")]
    public static partial void CopyPending(ILogger logger, string status, string progress);

    [LoggerMessage(EventId = 6, Level = LogLevel.Warning, Message = "Cleaning up after a failed upload did not succeed; the service removes what is left.")]
    public static partial void CleanupFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7, Level = LogLevel.Debug, Message = "Finding out whether the account keeps blob versions failed.")]
    public static partial void VersioningUnknown(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 8, Level = LogLevel.Information, Message = "Azure Storage disconnected from {Host}.")]
    public static partial void Disconnected(ILogger logger, string host);

    [LoggerMessage(EventId = 9, Level = LogLevel.Debug, Message = "Keeping an emptied folder failed.")]
    public static partial void KeepFolderFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 10, Level = LogLevel.Debug, Message = "Block upload of {Parts} parts, {Bytes} bytes.")]
    public static partial void BlockUpload(ILogger logger, int parts, long bytes);
}
