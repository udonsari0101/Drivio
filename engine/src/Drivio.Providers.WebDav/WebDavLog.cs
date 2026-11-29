using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;

namespace Drivio.Providers.WebDav;

/// <summary>
/// The log messages of the WebDAV provider. Nothing logged here carries a secret; remote paths appear at
/// Debug level only.
/// </summary>
internal static partial class WebDavLog
{
    /// <summary>The logger category of the provider; categories start with the family key.</summary>
    public const string Category = "webdav";

    [LoggerMessage(EventId = 1, Level = LogLevel.Information,
        Message = "WebDAV connected to {Address} (address {AddressIndex}): server '{Server}', DAV classes '{Classes}', locks {Locks}, chunked upload {Chunked}, quota {Quota}.")]
    public static partial void Connected(ILogger logger, string address, int addressIndex, string server, string classes, bool locks, bool chunked, bool quota);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning,
        Message = "WebDAV address {AddressIndex} ({Address}) cannot be reached ({Kind}); trying the next address.")]
    public static partial void AddressUnreachable(ILogger logger, int addressIndex, string address, string kind);

    [LoggerMessage(EventId = 3, Level = LogLevel.Debug, Message = "{Method} {Path} -> {Status} in {ElapsedMs} ms")]
    public static partial void Exchange(ILogger logger, string method, string path, int status, long elapsedMs);

    [LoggerMessage(EventId = 4, Level = LogLevel.Information,
        Message = "The WebDAV server ignores byte ranges; reads that do not start at the beginning transfer the bytes before them.")]
    public static partial void RangeIgnored(ILogger logger);

    [LoggerMessage(EventId = 5, Level = LogLevel.Information,
        Message = "The WebDAV server requires a length for every upload; uploads of unknown length are spooled to a temporary file first.")]
    public static partial void LengthRequired(ILogger logger);

    [LoggerMessage(EventId = 6, Level = LogLevel.Information,
        Message = "The WebDAV server rejects 'Expect: 100-continue'; the header is no longer sent.")]
    public static partial void ExpectRejected(ILogger logger);

    [LoggerMessage(EventId = 7, Level = LogLevel.Warning,
        Message = "The certificate of {Host} failed validation ({Problems}).")]
    public static partial void CertificateRejected(ILogger logger, string host, string problems);

    [LoggerMessage(EventId = 8, Level = LogLevel.Information,
        Message = "The user decided about the certificate of {Host}: {Decision}.")]
    public static partial void CertificateDecision(ILogger logger, string host, string decision);

    [LoggerMessage(EventId = 9, Level = LogLevel.Warning,
        Message = "The WebDAV server accepted but did not apply a modification time; time stamps cannot be kept on this server.")]
    public static partial void TimesNotApplied(ILogger logger);

    [LoggerMessage(EventId = 10, Level = LogLevel.Debug,
        Message = "Chunked upload {UploadId} for {Path}: {PartSize} byte parts, {TotalLength} bytes in total.")]
    public static partial void ChunkedUploadStarted(ILogger logger, string uploadId, string path, long partSize, long? totalLength);

    [LoggerMessage(EventId = 11, Level = LogLevel.Information,
        Message = "The server rejected the lock tokens held for {Count} item(s); the request is repeated without them.")]
    public static partial void LockTokensRejected(ILogger logger, int count);

    [LoggerMessage(EventId = 12, Level = LogLevel.Information,
        Message = "The WebDAV server asks for Windows sign-in (NTLM or Negotiate); the platform authentication is used.")]
    public static partial void PlatformAuthentication(ILogger logger);

    [LoggerMessage(EventId = 13, Level = LogLevel.Debug, Message = "Connect step '{Step}' failed: {Message}")]
    public static partial void ConnectStepFailed(ILogger logger, string step, string message);

    [LoggerMessage(EventId = 14, Level = LogLevel.Information,
        Message = "The WebDAV server sent unencoded addresses in its listings; names are taken as sent.")]
    public static partial void UnencodedHrefs(ILogger logger);

    [LoggerMessage(EventId = 15, Level = LogLevel.Debug, Message = "Lock {Operation} on {Path}: {Outcome}")]
    public static partial void LockExchange(ILogger logger, string operation, string path, string outcome);

    [LoggerMessage(EventId = 16, Level = LogLevel.Warning, Message = "Releasing a retired WebDAV connection failed.")]
    public static partial void TransportDisposeFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 17, Level = LogLevel.Debug,
        Message = "The WebDAV upload committed, but its metadata could not be read ({Kind}).")]
    public static partial void CommittedUploadMetadataUnavailable(ILogger logger, StorageErrorKind kind);
}
