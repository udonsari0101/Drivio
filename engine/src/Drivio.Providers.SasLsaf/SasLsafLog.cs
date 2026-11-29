using Microsoft.Extensions.Logging;

namespace Drivio.Providers.SasLsaf;

/// <summary>
/// The log messages of the provider. Nothing logged here carries a secret or a token; repository paths appear
/// at Debug level only. The composed WebDAV side logs under <c>sas-lsaf.webdav</c>.
/// </summary>
internal static partial class SasLsafLog
{
    /// <summary>The logger category of the provider; categories start with the family key.</summary>
    public const string Category = "sas-lsaf";

    [LoggerMessage(EventId = 1, Level = LogLevel.Information,
        Message = "SAS LSAF connected to {Address} (address {AddressIndex}), area {Area}; repository interface {Interface}.")]
    public static partial void Connected(ILogger logger, string address, int addressIndex, string area, string @interface);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning,
        Message = "The repository interface of {Address} is not available to this drive ({Kind}, {Code}); versions and check-out are not offered.")]
    public static partial void InterfaceUnavailable(ILogger logger, string address, string kind, string code);

    [LoggerMessage(EventId = 3, Level = LogLevel.Debug, Message = "{Method} {Path} -> {Status} in {ElapsedMs} ms")]
    public static partial void Exchange(ILogger logger, string method, string path, int status, long elapsedMs);

    [LoggerMessage(EventId = 4, Level = LogLevel.Debug, Message = "The repository session was refused ({Status}); signing in again.")]
    public static partial void SessionRenewing(ILogger logger, int status);

    [LoggerMessage(EventId = 5, Level = LogLevel.Information, Message = "Signed in to the repository interface of {Address}.")]
    public static partial void SignedIn(ILogger logger, string address);

    [LoggerMessage(EventId = 6, Level = LogLevel.Warning,
        Message = "Repository details (versioning, check-out) could not be read ({Kind}); items are shown without them.")]
    public static partial void DetailsUnavailable(ILogger logger, string kind);

    [LoggerMessage(EventId = 7, Level = LogLevel.Debug, Message = "Repository details of {Path} could not be read: {Kind}.")]
    public static partial void DetailsMissing(ILogger logger, string path, string kind);

    [LoggerMessage(EventId = 8, Level = LogLevel.Debug, Message = "Signing out of the repository interface failed ({Kind}).")]
    public static partial void SignOutFailed(ILogger logger, string kind);

    [LoggerMessage(EventId = 9, Level = LogLevel.Debug, Message = "A change of {Path} was refused ({Kind}); the item is checked out by {Holder}.")]
    public static partial void RefusedByCheckOut(ILogger logger, string path, string kind, string holder);

    [LoggerMessage(EventId = 10, Level = LogLevel.Debug, Message = "{Action} of {Path}: {Status}.")]
    public static partial void ActionDone(ILogger logger, string action, string path, string status);

    [LoggerMessage(EventId = 11, Level = LogLevel.Information, Message = "Signed out of the repository interface of {Address}.")]
    public static partial void SignedOut(ILogger logger, string address);
}
