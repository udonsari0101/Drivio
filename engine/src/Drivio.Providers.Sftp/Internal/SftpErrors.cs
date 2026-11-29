using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Drivio.Core.Storage;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;
using Renci.SshNet.Sftp;

namespace Drivio.Providers.Sftp.Internal;

/// <summary>Maps failures of the SSH client library onto the provider-neutral error taxonomy.</summary>
internal static partial class SftpErrors
{
    /// <summary>Provider code of an SFTP status, for diagnostics.</summary>
    public static string StatusName(StatusCode status) => status switch
    {
        StatusCode.Ok => "SSH_FX_OK",
        StatusCode.Eof => "SSH_FX_EOF",
        StatusCode.NoSuchFile => "SSH_FX_NO_SUCH_FILE",
        StatusCode.PermissionDenied => "SSH_FX_PERMISSION_DENIED",
        StatusCode.Failure => "SSH_FX_FAILURE",
        StatusCode.BadMessage => "SSH_FX_BAD_MESSAGE",
        StatusCode.NoConnection => "SSH_FX_NO_CONNECTION",
        StatusCode.ConnectionLost => "SSH_FX_CONNECTION_LOST",
        StatusCode.OperationUnsupported => "SSH_FX_OP_UNSUPPORTED",
        _ => "SSH_FX_" + ((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    /// <summary>The SFTP status of a failure, when it is one.</summary>
    public static StatusCode? StatusOf(Exception exception) => exception switch
    {
        SftpPathNotFoundException => StatusCode.NoSuchFile,
        SftpPermissionDeniedException => StatusCode.PermissionDenied,
        SftpException sftp => sftp.StatusCode,
        _ => null,
    };

    /// <summary>Whether the failure says that the path does not exist.</summary>
    public static bool IsNotFound(Exception exception) => StatusOf(exception) == StatusCode.NoSuchFile;

    /// <summary>
    /// Whether the failure means the connection itself is gone (as opposed to a refused request), so that the
    /// connection must not be used again.
    /// </summary>
    public static bool IsConnectionLoss(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case SshConnectionException:
                case SocketException:
                case ObjectDisposedException:
                case IOException:
                    return true;
                case InvalidOperationException invalid when invalid.Message.Contains("not open", StringComparison.OrdinalIgnoreCase)
                    || invalid.Message.Contains("not connected", StringComparison.OrdinalIgnoreCase):
                    return true;
                case SftpException { StatusCode: StatusCode.NoConnection or StatusCode.ConnectionLost }:
                    return true;
                case StorageException storage:
                    return storage.Kind == StorageErrorKind.Offline;
            }
        }

        return false;
    }

    /// <summary>
    /// Maps any failure of the library to a <see cref="StorageException"/>. A <see cref="StorageException"/>
    /// is returned unchanged. Must not be called for a cancellation the caller requested.
    /// </summary>
    /// <param name="exception">The failure.</param>
    /// <param name="operation">Short description of what was being done, without paths.</param>
    /// <param name="item">The item concerned, when known.</param>
    public static StorageException Map(Exception exception, string operation, ItemId? item = null)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (exception is StorageException storage)
        {
            return storage;
        }

        if (exception is AggregateException { InnerExceptions.Count: 1 } aggregate)
        {
            return Map(aggregate.InnerExceptions[0], operation, item);
        }

        StorageException mapped = exception switch
        {
            SftpException sftp => FromStatus(sftp, operation),
            SshAuthenticationException => new StorageException(StorageErrorKind.AuthenticationRequired, $"{operation}: the server rejected the credentials.", exception)
            {
                ProviderMessage = Trim(exception.Message),
            },
            SshPassPhraseNullOrEmptyException => new StorageException(StorageErrorKind.AuthenticationRequired, $"{operation}: the private key needs a passphrase.", exception),
            ProxyException => IsProxyAuthentication(exception.Message)
                ? new StorageException(StorageErrorKind.ProxyAuthenticationRequired, $"{operation}: the proxy refused the credentials.", exception)
                : new StorageException(StorageErrorKind.Offline, $"{operation}: the proxy could not connect to the server.", exception),
            SshOperationTimeoutException => new StorageException(StorageErrorKind.Timeout, $"{operation} timed out.", exception),
            SshConnectionException connection => FromDisconnect(connection, operation),
            EncoderFallbackException => new StorageException(StorageErrorKind.InvalidName, $"{operation}: a name cannot be written in the drive's file-name encoding.", exception),
            SocketException socket => socket.SocketErrorCode == SocketError.TimedOut
                ? new StorageException(StorageErrorKind.Timeout, $"{operation}: the server did not answer in time.", exception)
                : new StorageException(StorageErrorKind.Offline, $"{operation}: the server cannot be reached ({socket.SocketErrorCode}).", exception),
            TimeoutException => new StorageException(StorageErrorKind.Timeout, $"{operation} timed out.", exception),
            OperationCanceledException => new StorageException(StorageErrorKind.Timeout, $"{operation} timed out.", exception),
            NotSupportedException => new StorageException(StorageErrorKind.NotSupported, $"{operation} is not supported by this server.", exception),
            _ when IsConnectionLoss(exception) => new StorageException(StorageErrorKind.Offline, $"{operation}: the connection to the server was lost.", exception),
            SshException { Message: "Subsystem 'sftp' could not be executed." } =>
                new StorageException(StorageErrorKind.NotSupported, "The SSH server refused to start the SFTP subsystem.", exception)
                {
                    DetailKey = StorageStringKeys.SftpSubsystemUnavailable,
                },
            SshException => new StorageException(StorageErrorKind.Unknown, $"{operation} failed: {Trim(exception.Message)}", exception),
            _ => StorageException.From(exception, operation),
        };

        if (item is { } id && mapped.ItemId is null)
        {
            return Copy(mapped, id);
        }

        return mapped;
    }

    private static StorageException FromStatus(SftpException exception, string operation)
    {
        StatusCode status = StatusOf(exception) ?? StatusCode.Failure;
        string? message = Trim(exception.Message);
        StorageErrorKind kind = status switch
        {
            StatusCode.NoSuchFile => StorageErrorKind.NotFound,
            StatusCode.PermissionDenied => ClassifyText(message) is StorageErrorKind.ReadOnly ? StorageErrorKind.ReadOnly : StorageErrorKind.AccessDenied,
            StatusCode.NoConnection or StatusCode.ConnectionLost => StorageErrorKind.Offline,
            StatusCode.OperationUnsupported => StorageErrorKind.NotSupported,
            StatusCode.Failure => ClassifyText(message) ?? StorageErrorKind.Unknown,
            _ => StorageErrorKind.Unknown,
        };

        return new StorageException(kind, $"{operation} failed with {StatusName(status)}.", exception)
        {
            ProviderCode = StatusName(status),
            ProviderMessage = message,
        };
    }

    /// <summary>
    /// Servers answer most refusals with the generic SSH_FX_FAILURE and say what happened only in the
    /// status text (the text of the operating system's error, in English on common servers).
    /// </summary>
    internal static StorageErrorKind? ClassifyText(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        if (QuotaText().IsMatch(message))
        {
            return StorageErrorKind.QuotaExceeded;
        }

        if (ReadOnlyText().IsMatch(message))
        {
            return StorageErrorKind.ReadOnly;
        }

        if (ExistsText().IsMatch(message))
        {
            return StorageErrorKind.AlreadyExists;
        }

        if (NotEmptyText().IsMatch(message))
        {
            return StorageErrorKind.NotEmpty;
        }

        if (WrongTypeText().IsMatch(message))
        {
            return StorageErrorKind.WrongItemType;
        }

        if (NameText().IsMatch(message))
        {
            return StorageErrorKind.InvalidName;
        }

        if (TooLargeText().IsMatch(message))
        {
            return StorageErrorKind.TooLarge;
        }

        if (BusyText().IsMatch(message))
        {
            return StorageErrorKind.Locked;
        }

        return null;
    }

    private static StorageException FromDisconnect(SshConnectionException exception, string operation) => exception.DisconnectReason switch
    {
        DisconnectReason.HostKeyNotVerifiable => new StorageException(StorageErrorKind.UntrustedServer, $"{operation}: the server's host key was not accepted.", exception),
        DisconnectReason.NoMoreAuthenticationMethodsAvailable => new StorageException(StorageErrorKind.AuthenticationRequired, $"{operation}: the server accepted none of the sign-in methods.", exception)
        {
            ProviderMessage = Trim(exception.Message),
        },
        DisconnectReason.AuthenticationCanceledByUser => new StorageException(StorageErrorKind.AuthenticationCanceled, $"{operation}: the sign-in was cancelled.", exception),
        DisconnectReason.ProtocolVersionNotSupported => new StorageException(StorageErrorKind.NotSupported, $"{operation}: the server does not speak a supported version of SSH.", exception),
        DisconnectReason.TooManyConnections => new StorageException(StorageErrorKind.Throttled, $"{operation}: the server refuses further connections.", exception),
        DisconnectReason.KeyExchangeFailed => new StorageException(StorageErrorKind.NotSupported, $"{operation}: no common key-exchange or cipher algorithm with the server.", exception),
        _ when NotSshText().IsMatch(exception.Message) => new StorageException(StorageErrorKind.NotSupported, $"{operation}: the endpoint does not speak SSH.", exception),
        _ => new StorageException(StorageErrorKind.Offline, $"{operation}: the connection to the server was lost.", exception)
        {
            ProviderMessage = Trim(exception.Message),
        },
    };

    private static bool IsProxyAuthentication(string message) =>
        message.Contains("407", StringComparison.Ordinal)
        || message.Contains("authentication", StringComparison.OrdinalIgnoreCase)
        || message.Contains("credentials", StringComparison.OrdinalIgnoreCase);

    private static StorageException Copy(StorageException source, ItemId item) => new(source.Kind, source.Message, source.InnerException)
    {
        ItemId = item,
        Path = source.Path,
        ProviderCode = source.ProviderCode,
        ProviderMessage = source.ProviderMessage,
        RetryAfter = source.RetryAfter,
        SettingKey = source.SettingKey,
    };

    private static string? Trim(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        string trimmed = message.Trim();
        return trimmed.Length <= 300 ? trimmed : trimmed[..300];
    }

    [GeneratedRegex(@"no space|disk full|quota|space left|insufficient (disk )?space", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QuotaText();

    [GeneratedRegex(@"read-only|read only file ?system|write[- ]protect", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReadOnlyText();

    [GeneratedRegex(@"(file|already) exists|exists already", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExistsText();

    [GeneratedRegex(@"not empty", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NotEmptyText();

    [GeneratedRegex(@"is a directory|not a directory|not a regular file", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WrongTypeText();

    [GeneratedRegex(@"name too long|invalid (file ?)?name|illegal (byte|character)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NameText();

    [GeneratedRegex(@"file too large|too big", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TooLargeText();

    [GeneratedRegex(@"text file busy|resource busy|being used by another process|sharing violation|locked", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BusyText();

    [GeneratedRegex(@"identification string|protocol version|banner", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NotSshText();
}
