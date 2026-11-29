using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.S3;

/// <summary>Where a failed request was made; some error codes mean different things in different places.</summary>
internal enum S3ErrorContext
{
    /// <summary>An ordinary item operation.</summary>
    Item = 0,

    /// <summary>A request of a multipart upload session: a missing upload means the session expired.</summary>
    UploadSession = 1,

    /// <summary>A request about the bucket itself (connect, bucket list): a missing bucket is a setting error.</summary>
    Bucket = 2,
}

/// <summary>
/// Maps the failures of the S3 client library onto <see cref="StorageErrorKind"/>.
/// </summary>
/// <remarks>
/// The service's error code decides first, because S3 reuses HTTP statuses for unrelated failures (403 for a
/// wrong key and for a missing permission, 400 for a malformed header and for an expired listing token).
/// Codes the table does not know fall back to the shared HTTP table of
/// <see cref="StorageErrorKindExtensions.FromHttpStatus"/>.
/// </remarks>
internal static class S3Errors
{
    private const int MaxProviderMessageLength = 300;

    /// <summary>Error codes that mean the request went to the wrong region.</summary>
    private static readonly HashSet<string> RegionCodes = new(StringComparer.Ordinal)
    {
        "AuthorizationHeaderMalformed", "PermanentRedirect", "TemporaryRedirect", "IllegalLocationConstraintException",
        "AuthorizationQueryParametersError",
    };

    /// <summary>Error codes of a client clock that is too far from the server's.</summary>
    private static readonly HashSet<string> ClockSkewCodes = new(StringComparer.Ordinal)
    {
        "RequestTimeTooSkewed", "RequestExpired", "RequestInTheFuture", "InvalidSignatureException",
    };

    private static readonly Dictionary<string, StorageErrorKind> ByCode = new(StringComparer.Ordinal)
    {
        ["NoSuchKey"] = StorageErrorKind.NotFound,
        ["NoSuchVersion"] = StorageErrorKind.NotFound,
        ["NotFound"] = StorageErrorKind.NotFound,
        ["NoSuchBucket"] = StorageErrorKind.NotFound,

        ["AccessDenied"] = StorageErrorKind.AccessDenied,
        ["AllAccessDisabled"] = StorageErrorKind.AccessDenied,
        ["AccountProblem"] = StorageErrorKind.AccessDenied,
        ["InvalidPayer"] = StorageErrorKind.AccessDenied,
        ["ObjectLocked"] = StorageErrorKind.AccessDenied,

        ["InvalidAccessKeyId"] = StorageErrorKind.AuthenticationRequired,
        ["SignatureDoesNotMatch"] = StorageErrorKind.AuthenticationRequired,
        ["InvalidToken"] = StorageErrorKind.AuthenticationRequired,
        ["ExpiredToken"] = StorageErrorKind.AuthenticationRequired,
        ["TokenRefreshRequired"] = StorageErrorKind.AuthenticationRequired,
        ["InvalidSecurity"] = StorageErrorKind.AuthenticationRequired,
        ["MissingSecurityHeader"] = StorageErrorKind.AuthenticationRequired,
        ["NotSignedUp"] = StorageErrorKind.AuthenticationRequired,
        ["InvalidClientTokenId"] = StorageErrorKind.AuthenticationRequired,
        ["UnauthorizedAccess"] = StorageErrorKind.AuthenticationRequired,

        ["SlowDown"] = StorageErrorKind.Throttled,
        ["Throttling"] = StorageErrorKind.Throttled,
        ["ThrottlingException"] = StorageErrorKind.Throttled,
        ["TooManyRequests"] = StorageErrorKind.Throttled,
        ["TooManyRequestsException"] = StorageErrorKind.Throttled,
        ["RequestLimitExceeded"] = StorageErrorKind.Throttled,
        ["XMinioServerNotInitialized"] = StorageErrorKind.Throttled,

        ["InternalError"] = StorageErrorKind.Transient,
        ["InternalServerError"] = StorageErrorKind.Transient,
        ["ServiceUnavailable"] = StorageErrorKind.Transient,
        ["OperationAborted"] = StorageErrorKind.Transient,
        ["RequestTimeTooSkewed"] = StorageErrorKind.Transient,
        ["RequestExpired"] = StorageErrorKind.Transient,
        ["RequestInTheFuture"] = StorageErrorKind.Transient,

        ["RequestTimeout"] = StorageErrorKind.Timeout,
        ["IncompleteBody"] = StorageErrorKind.Transient,

        ["PreconditionFailed"] = StorageErrorKind.Conflict,
        ["ConditionalRequestConflict"] = StorageErrorKind.Conflict,

        ["BucketNotEmpty"] = StorageErrorKind.NotEmpty,

        ["EntityTooLarge"] = StorageErrorKind.TooLarge,
        ["MaxMessageLengthExceeded"] = StorageErrorKind.TooLarge,
        ["MaxPostPreDataLengthExceededError"] = StorageErrorKind.TooLarge,

        ["KeyTooLongError"] = StorageErrorKind.InvalidName,
        ["InvalidObjectName"] = StorageErrorKind.InvalidName,
        ["XMinioInvalidObjectName"] = StorageErrorKind.InvalidName,

        ["InvalidObjectState"] = StorageErrorKind.ContentUnavailable,

        ["BadDigest"] = StorageErrorKind.Integrity,
        ["InvalidDigest"] = StorageErrorKind.Integrity,
        ["XAmzContentSHA256Mismatch"] = StorageErrorKind.Integrity,
        ["InvalidPart"] = StorageErrorKind.Integrity,
        ["InvalidPartOrder"] = StorageErrorKind.Integrity,

        ["QuotaExceeded"] = StorageErrorKind.QuotaExceeded,
        ["StorageQuotaExceeded"] = StorageErrorKind.QuotaExceeded,
        ["InsufficientStorage"] = StorageErrorKind.QuotaExceeded,
        ["XMinioAdminBucketQuotaExceeded"] = StorageErrorKind.QuotaExceeded,
        ["XMinioStorageFull"] = StorageErrorKind.QuotaExceeded,

        ["NotImplemented"] = StorageErrorKind.NotSupported,
        ["XNotImplemented"] = StorageErrorKind.NotSupported,
        ["MethodNotAllowed"] = StorageErrorKind.NotSupported,
        ["UnsupportedOperation"] = StorageErrorKind.NotSupported,
    };

    /// <summary>The service's error code of a failure, when it came from the service.</summary>
    public static string? GetErrorCode(Exception exception) =>
        Find<AmazonServiceException>(exception) is { } service && !string.IsNullOrEmpty(service.ErrorCode) ? service.ErrorCode : null;

    /// <summary>The HTTP status of a failure that came from the service; 0 when there was no response.</summary>
    public static int GetStatus(Exception exception) =>
        Find<AmazonServiceException>(exception) is { } service ? (int)service.StatusCode : 0;

    /// <summary>Maps one key's error in a successful multi-object delete response.</summary>
    public static StorageException MapDeleteError(DeleteError error, ItemId item)
    {
        StorageErrorKind kind = error.Code is { } code && ByCode.TryGetValue(code, out StorageErrorKind mapped)
            ? mapped : StorageErrorKind.Unknown;
        return new StorageException(kind, "Deleting an object failed.")
        {
            ItemId = item,
            ProviderCode = error.Code,
            ProviderMessage = Trim(error.Message),
        };
    }

    /// <summary>Whether the failure is "the object does not exist" (HEAD answers 404 without a code).</summary>
    public static bool IsNotFound(Exception exception)
    {
        string? code = GetErrorCode(exception);
        if (code is "NoSuchKey" or "NotFound" or "NoSuchVersion")
        {
            return true;
        }

        return code is null && GetStatus(exception) == 404;
    }

    /// <summary>Whether the failure says the bucket does not exist.</summary>
    public static bool IsNoSuchBucket(Exception exception) => GetErrorCode(exception) == "NoSuchBucket";

    /// <summary>Whether the failure is a clock-skew rejection that one repeat (with the corrected clock) may cure.</summary>
    public static bool IsClockSkew(Exception exception) =>
        GetErrorCode(exception) is { } code && ClockSkewCodes.Contains(code)
        && (code != "InvalidSignatureException" || (Find<AmazonServiceException>(exception)?.Message?.Contains("Signature expired", StringComparison.OrdinalIgnoreCase) ?? false));

    /// <summary>
    /// Whether the failure says that the request went to the wrong region, and which region the service
    /// named (from the <c>x-amz-bucket-region</c> header, the error text or the error document), when it did.
    /// </summary>
    /// <param name="exception">The failure.</param>
    /// <param name="headerRegion">The value of the response's <c>x-amz-bucket-region</c> header, when there was one.</param>
    /// <param name="region">The region the service named.</param>
    public static bool IsWrongRegion(Exception exception, string? headerRegion, out string? region)
    {
        region = null;
        AmazonServiceException? service = Find<AmazonServiceException>(exception);
        if (service is null)
        {
            return false;
        }

        string? code = string.IsNullOrEmpty(service.ErrorCode) ? null : service.ErrorCode;
        bool redirectStatus = (int)service.StatusCode is 301 or 307;
        if (!(code is not null && RegionCodes.Contains(code)) && !redirectStatus)
        {
            return false;
        }

        region = !string.IsNullOrWhiteSpace(headerRegion)
            ? headerRegion.Trim()
            : ExtractExpectedRegion(service.Message) ?? ExtractRegionElement(service is AmazonS3Exception withBody ? withBody.ResponseBody : null);

        // An AuthorizationHeaderMalformed that names no region is a broken header, not a region problem.
        return region is not null || redirectStatus || code is "PermanentRedirect" or "TemporaryRedirect";
    }

    /// <summary>
    /// Maps any failure of an S3 request. Must not be called for a cancellation the caller asked for.
    /// </summary>
    /// <param name="exception">The failure.</param>
    /// <param name="operation">Short description of the request, without keys or secrets.</param>
    /// <param name="item">The item concerned, when there is one.</param>
    /// <param name="context">Where the request was made.</param>
    /// <param name="bucket">The bucket, for messages of bucket-level failures.</param>
    public static StorageException Map(
        Exception exception,
        string operation,
        ItemId? item = null,
        S3ErrorContext context = S3ErrorContext.Item,
        string? bucket = null)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (exception is StorageException storage)
        {
            return storage;
        }

        if (Find<AmazonServiceException>(exception) is { } service && (service.StatusCode != 0 || !string.IsNullOrEmpty(service.ErrorCode)))
        {
            return MapService(service, operation, item, context, bucket);
        }

        return MapTransport(exception, operation);
    }

    private static StorageException MapService(
        AmazonServiceException service,
        string operation,
        ItemId? item,
        S3ErrorContext context,
        string? bucket)
    {
        int status = (int)service.StatusCode;
        string? code = string.IsNullOrEmpty(service.ErrorCode) ? null : service.ErrorCode;
        string providerCode = code ?? status.ToString(CultureInfo.InvariantCulture);
        string? providerMessage = Trim(service.Message);
        string message = string.Create(CultureInfo.InvariantCulture, $"{operation} failed with HTTP {status} {code}.").Replace(" .", ".", StringComparison.Ordinal);

        if (code == "NoSuchUpload")
        {
            StorageErrorKind kind = context == S3ErrorContext.UploadSession ? StorageErrorKind.SessionExpired : StorageErrorKind.NotFound;
            return new StorageException(kind, message, service) { ItemId = item, ProviderCode = providerCode, ProviderMessage = providerMessage };
        }

        if (code == "NoSuchBucket" && context == S3ErrorContext.Bucket)
        {
            return new StorageException(StorageErrorKind.NotFound, $"The bucket '{bucket}' does not exist.", service)
            {
                ProviderCode = providerCode,
                ProviderMessage = providerMessage,
                SettingKey = FieldKeys.Bucket,
            };
        }

        if (code == "InvalidBucketName")
        {
            return new StorageException(StorageErrorKind.InvalidConfiguration, "The bucket name is not valid for this storage.", service)
            {
                ProviderCode = providerCode,
                ProviderMessage = providerMessage,
                SettingKey = FieldKeys.Bucket,
            };
        }

        if (code is not null && RegionCodes.Contains(code))
        {
            return new StorageException(StorageErrorKind.InvalidConfiguration, "The bucket does not answer in the configured region.", service)
            {
                ProviderCode = providerCode,
                ProviderMessage = providerMessage,
                SettingKey = FieldKeys.Region,
            };
        }

        if (code is "RequestTimeTooSkewed" or "RequestExpired" or "RequestInTheFuture")
        {
            return new StorageException(StorageErrorKind.Transient, "The server rejected the request because the clock of this computer differs too much from its own.", service)
            {
                ItemId = item,
                ProviderCode = providerCode,
                ProviderMessage = providerMessage,
            };
        }

        StorageErrorKind mapped;
        if (code is not null && ByCode.TryGetValue(code, out StorageErrorKind byCode))
        {
            mapped = byCode;
        }
        else if (status == 503)
        {
            // S3 answers 503 when it wants the client to slow down, with or without the SlowDown code.
            mapped = StorageErrorKind.Throttled;
        }
        else if (status == 502)
        {
            // A gateway or load balancer in front of the store lost its backend: that passes.
            mapped = StorageErrorKind.Transient;
        }
        else if (status == 400)
        {
            // 400 carries no meaning of its own (invalid argument, malformed request): not retried.
            mapped = StorageErrorKind.Unknown;
        }
        else
        {
            mapped = StorageErrorKindExtensions.FromHttpStatus(status);
        }

        return new StorageException(mapped, message, service)
        {
            ItemId = item,
            ProviderCode = providerCode,
            ProviderMessage = providerMessage,
        };
    }

    private static StorageException MapTransport(Exception exception, string operation)
    {
        if (Find<AuthenticationException>(exception) is { } tls)
        {
            return StorageException.UntrustedServer($"the TLS connection for {operation} could not be established", tls);
        }

        if (Find<HttpRequestException>(exception) is { } http)
        {
            if (http.StatusCode == HttpStatusCode.ProxyAuthenticationRequired)
            {
                return new StorageException(StorageErrorKind.ProxyAuthenticationRequired, $"{operation}: the proxy asked for credentials or rejected them.", http)
                {
                    ProviderCode = "407",
                };
            }

            return StorageException.Offline(operation + ": " + http.Message, http);
        }

        if (Find<SocketException>(exception) is { } socket)
        {
            return StorageException.Offline(operation + ": " + socket.Message, socket);
        }

        if (Find<TimeoutException>(exception) is { } timeout)
        {
            return StorageException.Timeout(operation, timeout);
        }

        if (Find<IOException>(exception) is { } io)
        {
            return StorageException.Offline(operation + ": " + io.Message, io);
        }

        if (Find<AmazonClientException>(exception) is { } client && client.InnerException is null)
        {
            return new StorageException(StorageErrorKind.Unknown, $"{operation} failed: {client.Message}", client);
        }

        return StorageException.From(exception, operation);
    }

    /// <summary>The first exception of type <typeparamref name="T"/> in the chain of inner exceptions.</summary>
    public static T? Find<T>(Exception? exception)
        where T : Exception
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is T match)
            {
                return match;
            }

            if (current is AggregateException aggregate && aggregate.InnerExceptions.Count == 1)
            {
                if (Find<T>(aggregate.InnerExceptions[0]) is { } inner)
                {
                    return inner;
                }
            }
        }

        return null;
    }

    private static string? Trim(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        text = text.Trim();
        return text.Length <= MaxProviderMessageLength ? text : text[..MaxProviderMessageLength];
    }

    /// <summary>Reads "expecting 'eu-west-1'" from the text of an AuthorizationHeaderMalformed error.</summary>
    internal static string? ExtractExpectedRegion(string? message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return null;
        }

        const string Marker = "expecting '";
        int start = message.IndexOf(Marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            return null;
        }

        start += Marker.Length;
        int end = message.IndexOf('\'', start);
        return end > start ? message[start..end] : null;
    }

    private static string? ExtractRegionElement(string? body)
    {
        if (string.IsNullOrEmpty(body))
        {
            return null;
        }

        int start = body.IndexOf("<Region>", StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }

        start += "<Region>".Length;
        int end = body.IndexOf("</Region>", start, StringComparison.Ordinal);
        return end > start ? body[start..end].Trim() : null;
    }
}
