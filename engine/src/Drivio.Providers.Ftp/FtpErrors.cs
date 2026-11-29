using System.Globalization;
using System.Net.Sockets;
using System.Security.Authentication;
using FluentFTP;
using FluentFTP.Exceptions;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.Ftp;

/// <summary>
/// Maps FTP replies and the exceptions of the client library onto <see cref="StorageErrorKind"/>. Pure.
/// </summary>
/// <remarks>
/// Reply codes follow RFC 959 and RFC 3659. A 550 reply means "not found" and "not allowed" alike; callers that
/// can tell the two apart by looking at the item first do so, the table only decides when they cannot.
/// </remarks>
internal static class FtpErrors
{
    private const int MaxProviderMessageLength = 300;

    /// <summary>Whether a reply text says that the object does not exist.</summary>
    public static bool SaysNotFound(string? message) =>
        Contains(message, "no such file")
        || Contains(message, "not found")
        || Contains(message, "does not exist")
        || Contains(message, "doesn't exist")
        || Contains(message, "cannot find")
        || Contains(message, "can't find")
        || Contains(message, "no such directory")
        || Contains(message, "not a valid directory");

    /// <summary>Whether a reply text says that the account may not do this.</summary>
    public static bool SaysDenied(string? message) =>
        Contains(message, "denied")
        || Contains(message, "permission")
        || Contains(message, "not allowed")
        || Contains(message, "forbidden")
        || Contains(message, "prohibited")
        || Contains(message, "read-only")
        || Contains(message, "read only");

    /// <summary>Whether a reply text says that the target already exists.</summary>
    public static bool SaysExists(string? message) =>
        Contains(message, "exists") || Contains(message, "already");

    /// <summary>The kind of a failure reply when nothing else is known about the situation.</summary>
    /// <param name="code">The three-digit reply code.</param>
    /// <param name="message">The reply text.</param>
    public static StorageErrorKind KindOf(int code, string? message) => code switch
    {
        421 => StorageErrorKind.Transient,
        425 => StorageErrorKind.Offline,
        426 => StorageErrorKind.Transient,
        430 or 530 => StorageErrorKind.AuthenticationRequired,
        434 => StorageErrorKind.Offline,
        450 => StorageErrorKind.Transient,
        451 => StorageErrorKind.Transient,
        452 or 552 => StorageErrorKind.QuotaExceeded,
        500 or 502 or 504 => StorageErrorKind.NotSupported,
        503 => StorageErrorKind.Transient,
        501 => StorageErrorKind.InvalidName,
        532 => StorageErrorKind.AccessDenied,
        550 when SaysNotFound(message) => StorageErrorKind.NotFound,
        550 => StorageErrorKind.AccessDenied,
        551 => StorageErrorKind.Unknown,
        553 when Contains(message, "denied") || Contains(message, "permission") || Contains(message, "could not create") || Contains(message, "read-only") || Contains(message, "read only") => StorageErrorKind.AccessDenied,
        553 when SaysExists(message) => StorageErrorKind.AlreadyExists,
        553 => StorageErrorKind.InvalidName,
        >= 400 and < 500 => StorageErrorKind.Transient,
        >= 500 and < 600 => StorageErrorKind.AccessDenied,
        _ => StorageErrorKind.Unknown,
    };

    /// <summary>Builds a failure from a reply code and text.</summary>
    /// <param name="code">The reply code as the server sent it.</param>
    /// <param name="message">The reply text.</param>
    /// <param name="operation">Short description of the request without secrets or full paths.</param>
    /// <param name="kind">The kind to use instead of <see cref="KindOf"/>; <c>null</c> to use the table.</param>
    /// <param name="inner">The library exception, when there is one.</param>
    public static StorageException FromReply(string? code, string? message, string operation, StorageErrorKind? kind = null, Exception? inner = null)
    {
        int numeric = ParseCode(code);
        StorageErrorKind resolved = kind ?? KindOf(numeric, message);
        string text = string.Create(CultureInfo.InvariantCulture, $"{operation} failed: the server answered {code ?? "?"}.");
        var exception = new StorageException(resolved, text, inner)
        {
            ProviderCode = code,
            ProviderMessage = Trim(message),
            RetryAfter = numeric == 421 ? TimeSpan.FromSeconds(5) : null,
        };
        return exception;
    }

    /// <summary>The numeric value of a reply code; 0 when it is not a number.</summary>
    public static int ParseCode(string? code) =>
        int.TryParse(code, NumberStyles.None, CultureInfo.InvariantCulture, out int value) ? value : 0;

    /// <summary>The reply code of a library exception, when it carries one.</summary>
    public static int CodeOf(Exception exception) =>
        exception is FtpCommandException command ? ParseCode(command.CompletionCode) : 0;

    /// <summary>
    /// Whether the exception leaves the control connection in step with the server: a negative reply to a
    /// command. Everything else - time-outs, broken sockets, cancellation, parse errors - may leave a reply
    /// in flight, and the connection is not used again.
    /// </summary>
    public static bool KeepsConnectionUsable(Exception exception) => exception is FtpCommandException and not FtpAuthenticationException;

    /// <summary>
    /// Maps any exception of the client library or the transport. A <see cref="StorageException"/> is returned
    /// unchanged; cancellation must be handled by the caller before.
    /// </summary>
    /// <param name="exception">The exception.</param>
    /// <param name="operation">Short description of the request without secrets or full paths.</param>
    public static StorageException Map(Exception exception, string operation)
    {
        ArgumentNullException.ThrowIfNull(exception);
        switch (exception)
        {
            case StorageException storage:
                return storage;
            case FtpAuthenticationException authentication:
                return FromReply(authentication.CompletionCode, authentication.Message, operation, StorageErrorKind.AuthenticationRequired, authentication);
            case FtpCommandException command:
                return FromReply(command.CompletionCode, command.Message, operation, inner: command);
            case FtpInvalidCertificateException certificate:
                return StorageException.UntrustedServer("the server certificate was not accepted", certificate);
            case FtpSecurityNotAvailableException security:
                return new StorageException(
                    StorageErrorKind.InvalidConfiguration,
                    $"{operation} failed: the server does not offer FTP over TLS.",
                    security)
                {
                    SettingKey = FieldKeys.Secure,
                    ProviderMessage = Trim(security.Message),
                };
            case FtpProxyException proxy when Contains(proxy.Message, "407") || Contains(proxy.Message, "authentication"):
                return new StorageException(StorageErrorKind.ProxyAuthenticationRequired, $"{operation} failed: the proxy refused the credentials.", proxy);
            case FtpProxyException proxy:
                return StorageException.Offline("the proxy could not reach the server", proxy);
            case FtpMissingSocketException socket:
                return StorageException.Offline("the connection to the server was lost", socket);
            case TimeoutException timeout:
                return StorageException.Timeout(operation, timeout);
            case AuthenticationException tls:
                return new StorageException(StorageErrorKind.UntrustedServer, $"{operation} failed: the secure channel could not be established.", tls);
            case SocketException or IOException:
                return StorageException.Offline(operation + " failed", exception);
            case ObjectDisposedException:
                return StorageException.Offline("the connection to the server was closed", exception);
            case FtpException ftp when ftp.InnerException is { } inner && inner is not FtpException:
                return Map(inner, operation);
            case FtpException ftp when ftp.InnerException is FtpException nested:
                return Map(nested, operation);
            case FtpException proxied when proxied.Message.Contains("via proxy", StringComparison.OrdinalIgnoreCase):
                return StorageException.Offline("the proxy could not open a connection to the server", proxied);
            case FtpException closed when closed.Message.Contains(nameof(FtpConfig.SelfConnectMode), StringComparison.Ordinal):
                // The library found the connection closed and is not allowed to reconnect on its own.
                return StorageException.Offline("the server closed the connection", closed);
            case FtpException ftp:
                return new StorageException(StorageErrorKind.Unknown, $"{operation} failed: {ftp.Message}", ftp);
            case OperationCanceledException canceled:
                // A cancellation nobody asked for: an internal time limit.
                return StorageException.Timeout(operation, canceled);
            default:
                return StorageException.From(exception, operation);
        }
    }

    /// <summary>Builds a failure for a negative reply that a call returned instead of throwing.</summary>
    public static StorageException FromReply(FtpReply reply, string operation, StorageErrorKind? kind = null) =>
        FromReply(reply.Code, reply.ErrorMessage is { Length: > 0 } error ? error : reply.Message, operation, kind);

    /// <summary>
    /// The server's own text of a reply, cut to a reasonable length, without line breaks and without the
    /// "Code: nnn Message:" frame the client library puts around it.
    /// </summary>
    public static string? Trim(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        string flat = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        const string Frame = "Message:";
        if (flat.StartsWith("Code:", StringComparison.Ordinal) && flat.IndexOf(Frame, StringComparison.Ordinal) is int at and > 0)
        {
            flat = flat[(at + Frame.Length)..].Trim();
        }

        return flat.Length <= MaxProviderMessageLength ? flat : flat[..MaxProviderMessageLength];
    }

    private static bool Contains(string? text, string fragment) =>
        text is not null && text.Contains(fragment, StringComparison.OrdinalIgnoreCase);
}
