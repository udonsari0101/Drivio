using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth.Loopback;

namespace Drivio.Providers.OAuth;

/// <summary>
/// Every log message of the package. No message carries a token, a code, a verifier, a state value, a client
/// secret, an authorisation address or a callback query: only service names, kinds, codes, ports and durations.
/// </summary>
internal static partial class Log
{
    [LoggerMessage(1, LogLevel.Warning, "{Request} at {Service} failed: {Kind} ({ProviderCode}).")]
    public static partial void TokenRequestFailed(ILogger logger, OAuthTokenRequestKind request, string service, StorageErrorKind kind, string? providerCode);

    [LoggerMessage(2, LogLevel.Information, "The access token of {Service} was refreshed; it is valid for {LifetimeSeconds} s (refresh token rotated: {Rotated}).")]
    public static partial void TokenRefreshed(ILogger logger, string service, long? lifetimeSeconds, bool rotated);

    [LoggerMessage(3, LogLevel.Debug, "Took over the access token of {Service} that another connection of the drive stored.")]
    public static partial void TokenAdopted(ILogger logger, string service);

    [LoggerMessage(4, LogLevel.Warning, "Refreshing the access token of {Service} failed with {Kind}; next attempt in {DelaySeconds} s.")]
    public static partial void RefreshRetry(ILogger logger, string service, StorageErrorKind kind, double delaySeconds);

    [LoggerMessage(5, LogLevel.Warning, "Refreshing the access token of {Service} failed: {Kind} ({ProviderCode}).")]
    public static partial void RefreshFailed(ILogger logger, string service, StorageErrorKind kind, string? providerCode);


    [LoggerMessage(7, LogLevel.Error, "The refreshed tokens of {Service} could not be stored; they stay in memory and storing is tried again.")]
    public static partial void TokenPersistFailed(ILogger logger, string service, Exception exception);

    [LoggerMessage(8, LogLevel.Debug, "Next refresh of the access token of {Service} in {DueSeconds} s.")]
    public static partial void RefreshScheduled(ILogger logger, string service, double dueSeconds);

    [LoggerMessage(9, LogLevel.Error, "A handler of the refresh-failure notification of {Service} failed.")]
    public static partial void RefreshFailedHandlerError(ILogger logger, string service, Exception exception);

    [LoggerMessage(10, LogLevel.Information, "{Operation} was rate-limited (HTTP {Status}); sending it again in {DelaySeconds} s.")]
    public static partial void RetryAfterWait(ILogger logger, string operation, int status, double delaySeconds);

    [LoggerMessage(11, LogLevel.Warning, "{Operation} was rate-limited (HTTP {Status}, {ProviderCode}); reported to the caller (retry after {RetryAfterSeconds} s).")]
    public static partial void Throttled(ILogger logger, string operation, int status, string? providerCode, double? retryAfterSeconds);

    [LoggerMessage(12, LogLevel.Debug, "{Operation} was refused with HTTP 401; refreshing the access token and sending it once more.")]
    public static partial void UnauthorizedRetry(ILogger logger, string operation);

    [LoggerMessage(13, LogLevel.Debug, "The loopback listener of a browser sign-in listens on port {Port}.")]
    public static partial void ListenerStarted(ILogger logger, int port);

    [LoggerMessage(14, LogLevel.Debug, "A connection to the sign-in listener ended early.")]
    public static partial void ListenerConnectionFailed(ILogger logger, Exception exception);

    [LoggerMessage(15, LogLevel.Debug, "A connection to the sign-in listener was refused: too many connections are open.")]
    public static partial void ListenerConnectionRejected(ILogger logger);

    [LoggerMessage(16, LogLevel.Debug, "The sign-in listener answered a request that is not the redirect with HTTP {Status}.")]
    public static partial void ListenerRequestIgnored(ILogger logger, int status);

    [LoggerMessage(17, LogLevel.Information, "Waiting up to {TimeoutSeconds} s for the browser sign-in of {Service} (loopback port {Port}).")]
    public static partial void WaitingForBrowser(ILogger logger, string service, double timeoutSeconds, int port);

    [LoggerMessage(18, LogLevel.Information, "The browser sign-in of {Service} ended: {Outcome}.")]
    public static partial void BrowserSignInEnded(ILogger logger, string service, BrowserSignInOutcome outcome);

    [LoggerMessage(19, LogLevel.Warning, "The sign-in page of {Service} could not be opened ({FailureKey}).")]
    public static partial void BrowserNotOpened(ILogger logger, string service, string? failureKey);

    [LoggerMessage(20, LogLevel.Warning, "The text of the sign-in landing page could not be looked up; the built-in text is used.")]
    public static partial void LandingTextFailed(ILogger logger, Exception exception);

    [LoggerMessage(21, LogLevel.Information, "Signed in to {Service}; the access token is valid for {LifetimeSeconds} s, refresh token issued: {HasRefreshToken}.")]
    public static partial void SignedIn(ILogger logger, string service, long? lifetimeSeconds, bool hasRefreshToken);

    [LoggerMessage(22, LogLevel.Warning, "{Service} issued no refresh token; the user has to sign in again when the access token expires.")]
    public static partial void NoRefreshToken(ILogger logger, string service);

    [LoggerMessage(23, LogLevel.Warning, "Revoking the tokens of {Service} failed: {Kind} ({ProviderCode}); the tokens were removed from this computer.")]
    public static partial void RevocationFailed(ILogger logger, string service, StorageErrorKind kind, string? providerCode);

    [LoggerMessage(24, LogLevel.Information, "Signed out of {Service}; revoked at the service: {Revoked}.")]
    public static partial void SignedOut(ILogger logger, string service, bool revoked);

    [LoggerMessage(25, LogLevel.Warning, "The browser for the sign-in could not be started.")]
    public static partial void BrowserStartFailed(ILogger logger, Exception exception);

    [LoggerMessage(26, LogLevel.Debug, "Requesting tokens from {Service}: {Request}.")]
    public static partial void TokenRequest(ILogger logger, string service, OAuthTokenRequestKind request);

    [LoggerMessage(27, LogLevel.Warning, "{Operation} timed out after {TimeoutSeconds} s without progress.")]
    public static partial void RequestTimedOut(ILogger logger, string operation, double timeoutSeconds);

    [LoggerMessage(28, LogLevel.Warning, "The stored tokens of {Service} could not be read; the tokens in memory are used.")]
    public static partial void TokenReadFailed(ILogger logger, string service, Exception exception);

    [LoggerMessage(29, LogLevel.Information, "{Operation} was refused with HTTP 401 and its body cannot be sent again; the access token is renewed and the request reported as retryable.")]
    public static partial void UnauthorizedNotResent(ILogger logger, string operation);

    [LoggerMessage(30, LogLevel.Debug, "The body of a rate-limit answer to {Operation} could not be read; the status alone is reported.")]
    public static partial void ThrottleBodyUnreadable(ILogger logger, string operation, Exception exception);
}
