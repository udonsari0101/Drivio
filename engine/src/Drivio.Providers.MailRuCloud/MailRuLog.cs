using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;

namespace Drivio.Providers.MailRuCloud;

/// <summary>
/// The log messages of the Mail.ru Cloud provider. Nothing logged here carries a password, a code, a cookie, a
/// CSRF or access token, or the account's address; remote paths appear at Debug level only.
/// </summary>
internal static partial class MailRuLog
{
    /// <summary>The logger category of the provider; categories start with the family key.</summary>
    public const string Category = "mailru-cloud";

    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Mail.ru Cloud connected to {Host} with a {SessionKind} session.")]
    public static partial void Connected(ILogger logger, string host, string sessionKind);

    [LoggerMessage(EventId = 2, Level = LogLevel.Debug, Message = "{Method} {Operation} {Path} -> {Status} in {ElapsedMs} ms")]
    public static partial void Exchange(ILogger logger, string method, string operation, string path, int status, long elapsedMs);

    [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "Mail.ru {SessionKind} session signed in.")]
    public static partial void SignedIn(ILogger logger, string sessionKind);

    [LoggerMessage(EventId = 4, Level = LogLevel.Information, Message = "Mail.ru {SessionKind} session resumed from the stored session.")]
    public static partial void SessionResumed(ILogger logger, string sessionKind);

    [LoggerMessage(EventId = 5, Level = LogLevel.Information, Message = "The stored Mail.ru {SessionKind} session is no longer accepted; signing in again.")]
    public static partial void StoredSessionRefused(ILogger logger, string sessionKind);

    [LoggerMessage(EventId = 6, Level = LogLevel.Information, Message = "Mail.ru asks for the second-step code ({SessionKind} session, attempt {Attempt}).")]
    public static partial void SecondStepRequested(ILogger logger, string sessionKind, int attempt);

    [LoggerMessage(EventId = 7, Level = LogLevel.Information, Message = "Mail.ru refused a request of the {SessionKind} session ({Code}); renewing the session.")]
    public static partial void SessionRejected(ILogger logger, string sessionKind, string code);

    [LoggerMessage(EventId = 8, Level = LogLevel.Debug, Message = "The Mail.ru access token was refreshed.")]
    public static partial void TokenRefreshed(ILogger logger);

    [LoggerMessage(EventId = 9, Level = LogLevel.Information,
        Message = "A Mail.ru content server ignored a byte range; reads that do not start at the beginning transfer the bytes before them.")]
    public static partial void RangeIgnored(ILogger logger);

    [LoggerMessage(EventId = 10, Level = LogLevel.Information, Message = "The Mail.ru {Role} content server could not be reached ({Kind}); asking the dispatcher for another one.")]
    public static partial void ShardFailed(ILogger logger, string role, StorageErrorKind kind);

    [LoggerMessage(EventId = 11, Level = LogLevel.Debug, Message = "Mail.ru added {Path} by its digest; no content was sent.")]
    public static partial void AddedByHash(ILogger logger, string path);

    [LoggerMessage(EventId = 12, Level = LogLevel.Warning, Message = "Removing a leftover item on Mail.ru Cloud failed: {Kind}.")]
    public static partial void CleanupFailed(ILogger logger, StorageErrorKind kind, Exception exception);

    [LoggerMessage(EventId = 13, Level = LogLevel.Warning, Message = "Reading the Mail.ru account after the sign-in failed ({Kind}); the sign-in itself succeeded.")]
    public static partial void AccountAfterSignInFailed(ILogger logger, StorageErrorKind kind);
}
