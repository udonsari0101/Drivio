using Microsoft.Extensions.Logging;

namespace Drivio.Providers.S3;

/// <summary>
/// The log messages of the provider. Information-level messages name the endpoint host and the bucket but
/// never an object key, a secret or a signed address; keys appear at Debug level only.
/// </summary>
internal static partial class S3Log
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Information,
        Message = "Connected to {StorageKey} at {EndpointHost} (region {Region}, {Addressing} addressing, versioning {Versioning}, server {Server}).")]
    public static partial void Connected(ILogger logger, string storageKey, string endpointHost, string region, string addressing, string versioning, string server);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "The bucket answers in region {Region}, not in {PreviousRegion}; switching.")]
    public static partial void RegionCorrected(ILogger logger, string previousRegion, string region);

    [LoggerMessage(EventId = 3, Level = LogLevel.Warning, Message = "The server rejected a request because of the clock difference; repeating it with the corrected clock.")]
    public static partial void ClockSkewRetry(ILogger logger);

    [LoggerMessage(EventId = 4, Level = LogLevel.Warning, Message = "The certificate of {Host} ({Thumbprint}) was accepted by the user (remembered: {Remembered}).")]
    public static partial void CertificateAccepted(ILogger logger, string host, string thumbprint, bool remembered);

    [LoggerMessage(EventId = 5, Level = LogLevel.Warning, Message = "The server does not accept multi-object deletes ({Code}); deleting objects one by one from now on.")]
    public static partial void BatchDeleteUnsupported(ILogger logger, string code);

    [LoggerMessage(EventId = 6, Level = LogLevel.Warning, Message = "A folder that became empty could not be kept with a marker object.")]
    public static partial void KeepFolderFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7, Level = LogLevel.Debug, Message = "The versioning state of the bucket could not be read; versions are not offered.")]
    public static partial void VersioningUnknown(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 8, Level = LogLevel.Warning, Message = "An abandoned multipart upload could not be aborted; the service's lifecycle rules will remove it.")]
    public static partial void AbortFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 10, Level = LogLevel.Debug, Message = "The used space of the bucket could not be read.")]
    public static partial void SpaceUnavailable(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 11, Level = LogLevel.Debug, Message = "{Operation} {Key}")]
    public static partial void Request(ILogger logger, string operation, string key);

    [LoggerMessage(EventId = 12, Level = LogLevel.Debug, Message = "Upload of {Key}: {Length} bytes in {Parts} parts.")]
    public static partial void MultipartUpload(ILogger logger, string key, long length, int parts);

    [LoggerMessage(EventId = 13, Level = LogLevel.Information, Message = "The region of the bucket was found: {Region}.")]
    public static partial void RegionDiscovered(ILogger logger, string region);

    [LoggerMessage(EventId = 14, Level = LogLevel.Debug, Message = "Region {Region} did not answer for the bucket.")]
    public static partial void RegionProbeFailed(ILogger logger, string region, Exception exception);

    [LoggerMessage(EventId = 15, Level = LogLevel.Information, Message = "Disconnected from {EndpointHost}.")]
    public static partial void Disconnected(ILogger logger, string endpointHost);

    [LoggerMessage(EventId = 16, Level = LogLevel.Warning,
        Message = "The local S3 multipart upload journal could not be updated or read; automatic cleanup is deferred.")]
    public static partial void MultipartJournalFailed(ILogger logger, Exception exception);
}
