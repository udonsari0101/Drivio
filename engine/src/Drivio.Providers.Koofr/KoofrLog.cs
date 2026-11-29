using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;

namespace Drivio.Providers.Koofr;

/// <summary>
/// The log messages of the Koofr provider. Nothing logged here carries a token, a link password or an account
/// address; remote paths and place names appear at Debug level only.
/// </summary>
internal static partial class KoofrLog
{
    /// <summary>The logger category of the provider; categories start with the family key.</summary>
    public const string Category = "koofr";

    [LoggerMessage(EventId = 1, Level = LogLevel.Information,
        Message = "Koofr connected to {Host}: {MountCount} place(s), drive rooted at {RootKind}.")]
    public static partial void Connected(ILogger logger, string host, int mountCount, string rootKind);

    [LoggerMessage(EventId = 2, Level = LogLevel.Debug, Message = "{Method} {Operation} {Path} -> {Status} in {ElapsedMs} ms")]
    public static partial void Exchange(ILogger logger, string method, string operation, string path, int status, long elapsedMs);

    [LoggerMessage(EventId = 3, Level = LogLevel.Information,
        Message = "The Koofr service ignored a byte range; reads that do not start at the beginning transfer the bytes before them.")]
    public static partial void RangeIgnored(ILogger logger);

    [LoggerMessage(EventId = 4, Level = LogLevel.Warning,
        Message = "The Koofr service stored an upload under another name although keeping both was not asked for; the copy is removed.")]
    public static partial void UnexpectedRename(ILogger logger);

    [LoggerMessage(EventId = 5, Level = LogLevel.Warning, Message = "Removing a leftover copy on Koofr failed: {Kind}.")]
    public static partial void CleanupFailed(ILogger logger, StorageErrorKind kind, Exception exception);

    [LoggerMessage(EventId = 6, Level = LogLevel.Information,
        Message = "The access token was refused during an upload that cannot be repeated by the pipeline; the token was refreshed and the upload is reported for repetition.")]
    public static partial void UploadTokenRefreshed(ILogger logger);

    [LoggerMessage(EventId = 7, Level = LogLevel.Warning,
        Message = "Reading the Koofr account after the sign-in failed ({Kind}); the sign-in itself succeeded.")]
    public static partial void AccountAfterSignInFailed(ILogger logger, StorageErrorKind kind);

    [LoggerMessage(EventId = 8, Level = LogLevel.Debug, Message = "Koofr version {Operation} of {Path}: {Outcome}")]
    public static partial void VersionExchange(ILogger logger, string operation, string path, string outcome);
}
