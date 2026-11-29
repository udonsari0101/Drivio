using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.OpenDrive.Api;

/// <summary>The error document of a failed call: <c>{"error":{"code":..,"message":".."}}</c> (API guide, "Common errors").</summary>
/// <param name="Status">The HTTP status.</param>
/// <param name="Message">The service's error text; <c>null</c> when the body was not the service's document.</param>
internal sealed record OdError(int Status, string? Message)
{
    /// <summary>For "Incorrect chunk offset: uploaded=N, chunk_offset=M": the N the service has.</summary>
    public long? UploadedOffset =>
        Message is not null && OpenDriveErrors.UploadedPattern().Match(Message) is { Success: true } match
        && long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long uploaded)
            ? uploaded
            : null;

    /// <summary>Whether the message contains the given text, without regard to case.</summary>
    public bool Says(string text) => Message is not null && Message.Contains(text, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Which call failed, where the status alone does not tell what a failure means.</summary>
internal enum OpenDriveErrorContext
{
    /// <summary>A call with a session.</summary>
    General = 0,

    /// <summary><c>session/login.json</c>: a 401 means the password (or user name) is wrong.</summary>
    SignIn,

    /// <summary>The second step of a sign-in: a 401 means the code is wrong.</summary>
    SecondFactor,

    /// <summary>A download: 416 means the range starts at or after the end.</summary>
    Download,
}

/// <summary>
/// Maps failed answers of the service onto the storage error taxonomy.
/// </summary>
/// <remarks>
/// <para>
/// The status decides the kind; the message refines it where the API guide gives a status several meanings:
/// </para>
/// <list type="bullet">
/// <item><description>400 is the status of a missing parameter and of a malformed value, but also of an id
/// that names nothing ("Invalid File ID", "Invalid Folder ID": not found), of an upload location the service
/// forgot ("Invalid temp location value. Please restart the upload.": session expired), of a chunk sent at the
/// wrong offset (conflict), of a stored file whose checksum does not match ("File is corrupted": integrity) and
/// of a name the service refuses (invalid name). Every other 400 is unknown and not retried.</description></item>
/// <item><description>401 is a session that expired or does not exist (the pipeline signs in again once), a
/// wrong password at sign-in, or a wrong verification code.</description></item>
/// <item><description>402 and the 403s about a suspended or blocked account are access denied; 403 "is already
/// deleted" / "is trashed" / "parent folder ... is in Trash" is not found; 403 "cannot be moved to itself" and
/// "is a subfolder of the source folder" are conflicts; 403 about downloads that the owner restricted or a file
/// password is content unavailable; 403 "Can't delete original file" is not supported.</description></item>
/// <item><description>404 is not found; 409 is a taken name; 410 "incomplete on storage" is content unavailable;
/// 413 is too large; 423 (another chunk of the file is being uploaded) and 503 are transient; 429 is throttled;
/// 507 (not in the guide) is a full account; 509 is the account's bandwidth allowance.</description></item>
/// </list>
/// </remarks>
internal static partial class OpenDriveErrors
{
    private const int MaxMessageLength = 300;

    [GeneratedRegex(@"uploaded\s*=\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    internal static partial Regex UploadedPattern();

    /// <summary>Reads the error document of a failed response; its content is consumed.</summary>
    public static async Task<OdError> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        int status = (int)response.StatusCode;
        try
        {
            Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                byte[] buffer = new byte[OpenDriveConstants.MaxErrorBodyBytes];
                int total = 0;
                int read;
                while (total < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false)) > 0)
                {
                    total += read;
                }

                return Parse(status, buffer.AsSpan(0, total));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException or OperationCanceledException)
        {
            // The body could not be read; the status still tells what happened.
            return new OdError(status, null);
        }
    }

    /// <summary>Reads an error document from bytes.</summary>
    public static OdError Parse(int status, ReadOnlySpan<byte> body)
    {
        if (body.IsEmpty)
        {
            return new OdError(status, null);
        }

        try
        {
            var reader = new Utf8JsonReader(body);
            using JsonDocument document = JsonDocument.ParseValue(ref reader);
            if (document.RootElement.Get("error") is { ValueKind: JsonValueKind.Object } error)
            {
                return new OdError(status, Trim(error.Text("message")));
            }
        }
        catch (JsonException)
        {
            // Not the service's document (a proxy page, plain text).
        }

        string text = Encoding.UTF8.GetString(body).Trim();
        return new OdError(status, text.StartsWith('<') || text.Length == 0 ? null : Trim(text));
    }

    /// <summary>The failure for a failed response.</summary>
    /// <param name="error">The status and the service's message.</param>
    /// <param name="retryAfter">The parsed <c>Retry-After</c>, when present.</param>
    /// <param name="operation">What was being done, without secrets.</param>
    /// <param name="item">The item concerned, when known.</param>
    /// <param name="context">Which call failed.</param>
    public static StorageException ToException(OdError error, TimeSpan? retryAfter, string operation, ItemId? item, OpenDriveErrorContext context = OpenDriveErrorContext.General)
    {
        ArgumentNullException.ThrowIfNull(error);
        (StorageErrorKind kind, bool? transient) = Classify(error, retryAfter, context);
        return new StorageException(kind, string.Create(CultureInfo.InvariantCulture, $"{operation} failed with HTTP {error.Status}."))
        {
            ProviderCode = error.Status.ToString(CultureInfo.InvariantCulture),
            ProviderMessage = error.Message,
            RetryAfter = retryAfter is { } delay && delay < TimeSpan.Zero ? TimeSpan.Zero : retryAfter,
            ItemId = item,
            SettingKey = kind == StorageErrorKind.AuthenticationRequired && context == OpenDriveErrorContext.SignIn ? FieldKeys.Password : null,

            // An override where the kind's default transience is wrong; otherwise the kind's own (the same value).
            IsTransient = transient ?? kind.IsTransient(),
        };
    }

    /// <summary>Reads a failed response and returns its failure. The response is consumed but not disposed.</summary>
    public static async Task<StorageException> FromResponseAsync(
        HttpResponseMessage response,
        string operation,
        ItemId? item,
        OpenDriveErrorContext context,
        CancellationToken cancellationToken)
    {
        OdError error = await ReadAsync(response, cancellationToken).ConfigureAwait(false);
        return ToException(error, RetryAfter(response.Headers.RetryAfter, DateTimeOffset.UtcNow), operation, item, context);
    }

    /// <summary>The kind of a failure, and an override of its transience where the kind's default is wrong.</summary>
    public static (StorageErrorKind Kind, bool? Transient) Classify(OdError error, TimeSpan? retryAfter, OpenDriveErrorContext context)
    {
        ArgumentNullException.ThrowIfNull(error);
        switch (error.Status)
        {
            case 400:
                if (error.Says("Invalid File ID") || error.Says("Invalid Folder ID") || error.Says("Invalid folder.") || error.Says("Invalid argument File Group ID"))
                {
                    return (StorageErrorKind.NotFound, null);
                }

                if (error.Says("temp location"))
                {
                    return (StorageErrorKind.SessionExpired, null);
                }

                if (error.Says("Incorrect chunk offset") || error.Says("Invalid chunk offset"))
                {
                    return (StorageErrorKind.Conflict, null);
                }

                if (error.Says("corrupted") || error.Says("checksum"))
                {
                    return (StorageErrorKind.Integrity, null);
                }

                if (error.Says("name is invalid") || error.Says("Invalid folder name") || error.Says("cannot contain") || error.Says("Maximum 255"))
                {
                    return (StorageErrorKind.InvalidName, null);
                }

                if (error.Says("no other versions") || error.Says("already the current one"))
                {
                    return (StorageErrorKind.NotSupported, null);
                }

                return (StorageErrorKind.Unknown, null);

            case 401:
                if (error.Says("suspended"))
                {
                    return (StorageErrorKind.AccessDenied, null);
                }

                return (StorageErrorKind.AuthenticationRequired, null);

            case 402:
                return (StorageErrorKind.AccessDenied, null);

            case 403:
                if (error.Says("already deleted") || error.Says("is trashed") || error.Says("in Trash"))
                {
                    return (StorageErrorKind.NotFound, null);
                }

                if (error.Says("to itself") || error.Says("subfolder of the source"))
                {
                    return (StorageErrorKind.Conflict, null);
                }

                if (error.Says("allow downloads") || error.Says("Download permissions") || error.Says("requires password"))
                {
                    return (StorageErrorKind.ContentUnavailable, null);
                }

                if (error.Says("delete original file"))
                {
                    return (StorageErrorKind.NotSupported, null);
                }

                return (StorageErrorKind.AccessDenied, null);

            case 404:
                return (StorageErrorKind.NotFound, null);

            case 409:
                return (StorageErrorKind.AlreadyExists, null);

            case 410:
                return error.Says("incomplete") ? (StorageErrorKind.ContentUnavailable, null) : (StorageErrorKind.NotFound, null);

            case 413:
                return (StorageErrorKind.TooLarge, null);

            case 416:
                return context == OpenDriveErrorContext.Download ? (StorageErrorKind.Unknown, false) : (StorageErrorKind.Transient, null);

            case 423:
                return (StorageErrorKind.Transient, null);

            case 429:
                return (StorageErrorKind.Throttled, null);

            case 503:
                return retryAfter is null ? (StorageErrorKind.Transient, null) : (StorageErrorKind.Throttled, null);

            case 507:
                return (StorageErrorKind.QuotaExceeded, null);

            case 509:
                // The daily download allowance of the account; it returns when the service resets it.
                return (StorageErrorKind.TransferLimitExceeded, retryAfter is null ? null : true);

            case 502:
                return (StorageErrorKind.Transient, null);

            default:
                return (StorageErrorKindExtensions.FromHttpStatus(error.Status, retryAfter is not null), null);
        }
    }

    /// <summary>Wraps a transport failure.</summary>
    public static StorageException FromTransport(Exception exception, string operation, ItemId? item)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (exception is StorageException storage)
        {
            return storage;
        }

        if (exception is HttpRequestException { StatusCode: { } status } && (int)status == 407)
        {
            return new StorageException(StorageErrorKind.ProxyAuthenticationRequired, $"{operation} failed: the proxy asked for credentials.", exception) { ItemId = item };
        }

        if (exception is HttpRequestException { HttpRequestError: HttpRequestError.ProxyTunnelError } && exception.Message.Contains("407", StringComparison.Ordinal))
        {
            return new StorageException(StorageErrorKind.ProxyAuthenticationRequired, $"{operation} failed: the proxy asked for credentials.", exception) { ItemId = item };
        }

        StorageException mapped = exception switch
        {
            AuthenticationException or HttpRequestException { InnerException: AuthenticationException } =>
                StorageException.UntrustedServer($"{operation}: the server's certificate was not accepted", exception),
            HttpRequestException or IOException or SocketException =>
                StorageException.Offline($"{operation}: {exception.Message}", exception),
            _ => StorageException.From(exception, operation),
        };

        return mapped.ItemId is null && item is not null
            ? new StorageException(mapped.Kind, mapped.Message, exception) { ItemId = item, IsTransient = mapped.IsTransient }
            : mapped;
    }

    /// <summary>A <c>Retry-After</c> header as a delay; <c>null</c> when absent.</summary>
    public static TimeSpan? RetryAfter(RetryConditionHeaderValue? header, DateTimeOffset now)
    {
        if (header is null)
        {
            return null;
        }

        if (header.Delta is { } delta)
        {
            return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        }

        if (header.Date is { } date)
        {
            TimeSpan wait = date - now;
            return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }

        return null;
    }

    private static string? Trim(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        message = message.Trim();
        return message.Length <= MaxMessageLength ? message : message[..MaxMessageLength];
    }
}
