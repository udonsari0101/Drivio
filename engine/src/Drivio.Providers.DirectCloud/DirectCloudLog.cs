using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;

namespace Drivio.Providers.DirectCloud;

/// <summary>
/// The log messages of the provider. Information-level messages name the API host and the company code but
/// never an item name, a node, a token, a key, a password or a download address; handles and call paths
/// appear at Debug level only.
/// </summary>
internal static partial class DirectCloudLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Connected to DirectCloud at {Host} (company {Company}, {BoxCount} top-level folders).")]
    public static partial void Connected(ILogger logger, string host, string company, int boxCount);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "Signed in to DirectCloud at {Host}; the access token is valid until {Expires:u}.")]
    public static partial void SignedIn(ILogger logger, string host, DateTimeOffset expires);

    [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "The service no longer accepts the access token ({Code}); signing in again.")]
    public static partial void TokenRejected(ILogger logger, string? code);

    [LoggerMessage(EventId = 4, Level = LogLevel.Information, Message = "Disconnected from DirectCloud at {Host}.")]
    public static partial void Disconnected(ILogger logger, string host);

    [LoggerMessage(EventId = 5, Level = LogLevel.Debug, Message = "DirectCloud {Operation} {Item}")]
    public static partial void Request(ILogger logger, string operation, string item);

    [LoggerMessage(EventId = 6, Level = LogLevel.Debug, Message = "DirectCloud {Operation} answered with result code {Code} ({Kind}).")]
    public static partial void RequestFailed(ILogger logger, string operation, string? code, StorageErrorKind kind);

    [LoggerMessage(EventId = 7, Level = LogLevel.Warning, Message = "The access token could not be discarded at sign-out ({Kind}); it expires on its own.")]
    public static partial void SignOutFailed(ILogger logger, StorageErrorKind kind, Exception exception);

    [LoggerMessage(EventId = 8, Level = LogLevel.Debug, Message = "A download address of {Item} was no longer valid (HTTP {Status}); asking for a new one.")]
    public static partial void StaleLink(ILogger logger, string item, int status);

    [LoggerMessage(EventId = 9, Level = LogLevel.Debug, Message = "The content server ignored the range request of {Item}; skipping to the offset.")]
    public static partial void RangeIgnored(ILogger logger, string item);

    [LoggerMessage(EventId = 10, Level = LogLevel.Information, Message = "The access token is close to its end of validity; signing in again.")]
    public static partial void TokenRenewal(ILogger logger);

    [LoggerMessage(EventId = 11, Level = LogLevel.Warning, Message = "A move was done in two steps and the second step failed ({Kind}); the item keeps an intermediate name or place.")]
    public static partial void TwoStepMoveFailed(ILogger logger, StorageErrorKind kind, Exception exception);

    [LoggerMessage(EventId = 12, Level = LogLevel.Debug, Message = "The account has no personal box; space cannot be reported.")]
    public static partial void NoPersonalBox(ILogger logger);
}
