using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;

namespace Drivio.Providers.Filen;

/// <summary>
/// The log messages of the Filen provider. Nothing logged here carries a password, a code, an API key, a key, a
/// file name or an account address; endpoint paths and host names appear at Debug level only, never a query.
/// </summary>
internal static partial class FilenLog
{
    /// <summary>The logger category of the provider; categories start with the family key.</summary>
    public const string Category = "filen";

    [LoggerMessage(EventId = 1, Level = LogLevel.Information,
        Message = "Filen connected (authentication version {AuthVersion}, {Origin}).")]
    public static partial void Connected(ILogger logger, int authVersion, string origin);

    [LoggerMessage(EventId = 2, Level = LogLevel.Debug, Message = "{Method} {Host}{Path} -> {Status} in {ElapsedMs} ms")]
    public static partial void Exchange(ILogger logger, string method, string host, string path, int status, long elapsedMs);

    [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "Filen asks for a two-factor code (attempt {Attempt}).")]
    public static partial void TwoFactorRequested(ILogger logger, int attempt);

    [LoggerMessage(EventId = 4, Level = LogLevel.Information, Message = "Filen signed in (authentication version {AuthVersion}); the session was stored.")]
    public static partial void SignedIn(ILogger logger, int authVersion);

    [LoggerMessage(EventId = 5, Level = LogLevel.Information, Message = "The stored Filen session was refused ({Kind}); signing in again.")]
    public static partial void SessionRefused(ILogger logger, StorageErrorKind kind);

    [LoggerMessage(EventId = 6, Level = LogLevel.Warning, Message = "The Filen {Role} host {Host} cannot be reached; trying the next one.")]
    public static partial void HostFailover(ILogger logger, string role, string host);

    [LoggerMessage(EventId = 7, Level = LogLevel.Warning,
        Message = "{Count} item(s) of a Filen listing could not be decrypted with the account's keys and are not shown.")]
    public static partial void UndecryptableItems(ILogger logger, int count);

    [LoggerMessage(EventId = 8, Level = LogLevel.Debug, Message = "The replaced Filen file was still listed after the upload; it was moved to the trash.")]
    public static partial void ReplacedFileTrashed(ILogger logger);

    [LoggerMessage(EventId = 9, Level = LogLevel.Information, Message = "The Filen account had no key pair; a new one was created and stored.")]
    public static partial void KeyPairCreated(ILogger logger);

    [LoggerMessage(EventId = 10, Level = LogLevel.Information, Message = "The Filen account had no data encryption key; a new one was created and stored.")]
    public static partial void DataKeyCreated(ILogger logger);

    [LoggerMessage(EventId = 11, Level = LogLevel.Warning, Message = "Undoing a partial Filen move failed ({Kind}); the item may carry a temporary name.")]
    public static partial void MoveRollbackFailed(ILogger logger, StorageErrorKind kind, Exception exception);

    [LoggerMessage(EventId = 12, Level = LogLevel.Warning, Message = "Removing the replaced Filen file failed ({Kind}); both files may be listed.")]
    public static partial void ReplaceCleanupFailed(ILogger logger, StorageErrorKind kind, Exception exception);

    [LoggerMessage(EventId = 13, Level = LogLevel.Warning, Message = "Reading the Filen account after the sign-in failed ({Kind}); the sign-in itself succeeded.")]
    public static partial void AccountAfterSignInFailed(ILogger logger, StorageErrorKind kind);
}
