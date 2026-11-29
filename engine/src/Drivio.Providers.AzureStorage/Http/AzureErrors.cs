using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.AzureStorage.Http;

/// <summary>What a request was for; the same answer means different things for different requests.</summary>
internal enum AzureOperation
{
    Connect,
    ListContainers,
    Stat,
    List,
    Read,
    Upload,
    CreateFolder,
    Move,
    Copy,
    Delete,
    SetTimes,
    SetLength,
    WriteRange,
    Space,
    UploadPart,
    UploadQuery,
    UploadComplete,
    UploadAbort,
    Revision,
}

/// <summary>What an error answer said: the service's error code and message, and for sign-in failures the detail.</summary>
internal readonly record struct AzureErrorBody(string? Code, string? Message, string? AuthenticationDetail, string? HeaderName)
{
    public static AzureErrorBody None => default;
}

/// <summary>A failure the service answered with: the storage failure plus the HTTP status and the service's error code.</summary>
internal sealed class AzureRequestException : StorageException
{
    public AzureRequestException(StorageErrorKind kind, string message, int status, string? errorCode, Exception? inner = null)
        : base(kind, message, inner)
    {
        Status = status;
        ErrorCode = errorCode;
    }

    /// <summary>The HTTP status of the answer.</summary>
    public int Status { get; }

    /// <summary>The error code of the service (<c>x-ms-error-code</c>), for example <c>BlobNotFound</c>; <c>null</c> when it sent none.</summary>
    public string? ErrorCode { get; }

    /// <summary>Whether a conditional header of the request was not met (412 without a lease or other cause).</summary>
    public bool IsConditionFailure => Status == 412 && ErrorCode is null or "ConditionNotMet" or "TargetConditionNotMet";
}

/// <summary>
/// Maps failures of the Blob and File services to <see cref="StorageException"/>s: the service's error code
/// first (the documented common, Blob and File error codes), then the shared HTTP table
/// (<see cref="StorageErrorKindExtensions.FromHttpStatus"/>) refined by what the status means for the request.
/// </summary>
internal static class AzureErrors
{
    private const int MaxBodyBytes = 16 * 1024;
    private const int MaxMessageLength = 300;

    /// <summary>Reads the beginning of an error body and extracts what it says. Never throws for a malformed body.</summary>
    public static async Task<AzureErrorBody> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        string? headerCode = response.Headers.TryGetValues("x-ms-error-code", out IEnumerable<string>? codes) ? codes.FirstOrDefault() : null;
        byte[] buffer = new byte[MaxBodyBytes];
        int total = 0;
        try
        {
            Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                while (total < buffer.Length)
                {
                    int read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    total += read;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException or ObjectDisposedException)
        {
            // The body is a courtesy; status and header carry the meaning.
            return new AzureErrorBody(headerCode, null, null, null);
        }

        AzureErrorBody body = total == 0 ? AzureErrorBody.None : Parse(Encoding.UTF8.GetString(buffer, 0, total));
        return body with { Code = headerCode ?? body.Code };
    }

    /// <summary>Extracts code, message, sign-in detail and header name from an <c>Error</c> document.</summary>
    public static AzureErrorBody Parse(string text)
    {
        string trimmed = text.TrimStart('﻿', ' ', '\r', '\n', '\t');
        if (!trimmed.StartsWith('<'))
        {
            return new AzureErrorBody(null, Clip(trimmed.Split('\n', 2)[0]), null, null);
        }

        try
        {
            XElement root = XElement.Parse(trimmed, LoadOptions.None);
            return new AzureErrorBody(
                root.Element("Code")?.Value.Trim(),
                Clip(root.Element("Message")?.Value),
                Clip(root.Element("AuthenticationErrorDetail")?.Value),
                root.Element("HeaderName")?.Value.Trim() ?? root.Element("QueryParameterName")?.Value.Trim());
        }
        catch (XmlException)
        {
            return AzureErrorBody.None;
        }
    }

    /// <summary>The wait a <c>Retry-After</c> header asks for; <c>null</c> without one.</summary>
    public static TimeSpan? GetRetryAfter(HttpResponseMessage response, DateTimeOffset now)
    {
        if (response.Headers.RetryAfter is not { } retry)
        {
            return null;
        }

        if (retry.Delta is { } delta)
        {
            return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        }

        if (retry.Date is { } date)
        {
            TimeSpan wait = date - now;
            return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }

        return null;
    }

    /// <summary>Builds the failure for an unsuccessful answer.</summary>
    public static AzureRequestException Create(int status, AzureOperation operation, string request, AzureErrorBody body, TimeSpan? retryAfter, ItemId? item)
    {
        StorageErrorKind kind = Classify(status, operation, body, retryAfter is not null);
        string code = body.Code ?? status.ToString(CultureInfo.InvariantCulture);
        string message = string.Create(CultureInfo.InvariantCulture, $"{request} failed with HTTP {status} ({code}).");
        return new AzureRequestException(kind, message, status, body.Code)
        {
            ProviderCode = code,
            ProviderMessage = body.Message,
            RetryAfter = retryAfter,
            ItemId = item,
            SettingKey = kind switch
            {
                StorageErrorKind.InvalidConfiguration => FieldKeys.AzureContainer,
                StorageErrorKind.AuthenticationRequired => FieldKeys.AzureKey,
                _ => null,
            },
        };
    }

    /// <summary>The kind of a failure with the given status and error code for the given request.</summary>
    public static StorageErrorKind Classify(int status, AzureOperation operation, AzureErrorBody body, bool hasRetryAfter)
    {
        bool sessionStep = operation is AzureOperation.UploadPart or AzureOperation.UploadQuery or AzureOperation.UploadComplete;
        switch (body.Code)
        {
            case "AuthenticationFailed" or "InvalidAuthenticationInfo" or "NoAuthenticationInformation":
                return StorageErrorKind.AuthenticationRequired;
            case "AuthorizationFailure" or "AuthorizationPermissionMismatch" or "AuthorizationResourceTypeMismatch"
                or "AuthorizationServiceMismatch" or "AuthorizationProtocolMismatch" or "AuthorizationSourceIPMismatch"
                or "InsufficientAccountPermissions" or "AccountIsDisabled" or "KeyBasedAuthenticationNotPermitted"
                or "ReadOnlyAttribute" or "ShareDisabled" or "ContainerDisabled":
                return StorageErrorKind.AccessDenied;
            case "BlobNotFound" when sessionStep:
                return StorageErrorKind.SessionExpired;
            case "ResourceNotFound" or "ParentNotFound" when sessionStep:
                return StorageErrorKind.SessionExpired;
            case "ContainerNotFound" or "ShareNotFound" or "BlobNotFound" or "ResourceNotFound" or "ParentNotFound"
                or "ShareSnapshotNotFound" or "CannotVerifyCopySource":
                return StorageErrorKind.NotFound;
            case "ContainerAlreadyExists" or "ShareAlreadyExists" or "BlobAlreadyExists" or "ResourceAlreadyExists":
                return StorageErrorKind.AlreadyExists;
            case "ContainerBeingDeleted" or "ShareBeingDeleted":
                return StorageErrorKind.Transient;
            case "OperationTimedOut":
                return StorageErrorKind.Timeout;
            case "ServerBusy":
                return StorageErrorKind.Throttled;
            case "InternalError":
                return StorageErrorKind.Transient;
            case "ConditionNotMet" or "TargetConditionNotMet" or "SourceConditionNotMet" or "DeletePending"
                or "PendingCopyOperation" or "SnapshotsPresent" or "ShareHasSnapshots" or "CopyIdMismatch":
                return StorageErrorKind.Conflict;
            case "LeaseIdMissing" or "LeaseAlreadyPresent" or "LeaseIdMismatchWithBlobOperation" or "LeaseIdMismatchWithContainerOperation"
                or "LeaseIsBreakingAndCannotBeChanged" or "LeaseNotPresentWithBlobOperation" or "LeaseNotPresentWithContainerOperation"
                or "LeaseIdMismatchWithLeaseOperation" or "SharingViolation" or "FileLockConflict" or "CannotDeleteFileOrDirectory"
                or "ClientCacheFlushDelay":
                return StorageErrorKind.Locked;
            case "DirectoryNotEmpty":
                return StorageErrorKind.NotEmpty;
            case "ResourceTypeMismatch":
                return operation == AzureOperation.CreateFolder ? StorageErrorKind.AlreadyExists : StorageErrorKind.WrongItemType;
            case "InvalidResourceName" or "InvalidFileOrDirectoryPathName" or "InvalidUri" when operation is AzureOperation.Upload or AzureOperation.CreateFolder
                or AzureOperation.Move or AzureOperation.Copy or AzureOperation.UploadComplete or AzureOperation.UploadPart:
                return StorageErrorKind.InvalidName;
            case "InvalidResourceName" or "InvalidFileOrDirectoryPathName":
                return StorageErrorKind.InvalidName;
            case "OutOfRangeInput" when operation is AzureOperation.Upload or AzureOperation.CreateFolder or AzureOperation.Move or AzureOperation.Copy:
                return StorageErrorKind.InvalidName;
            case "Md5Mismatch" or "InvalidMd5" or "Crc64Mismatch" or "ContentLengthMismatch":
                return StorageErrorKind.Integrity;
            case "InvalidBlockList" or "InvalidBlockId" when sessionStep:
                return StorageErrorKind.SessionExpired;
            case "BlockCountExceedsLimit" or "BlockListTooLong" or "RequestBodyTooLarge" or "MaxBlobSizeConditionNotMet":
                return StorageErrorKind.TooLarge;
            case "ShareSizeLimitReached" or "AccountLimitsExceeded" or "InsufficientStorage":
                return StorageErrorKind.QuotaExceeded;
            case "BlobArchived" or "BlobBeingRehydrated" or "BlobAccessTierNotSupportedForAccountType":
                return StorageErrorKind.ContentUnavailable;
            case "InvalidHeaderValue" or "UnsupportedHeader" when string.Equals(body.HeaderName, "x-ms-version", StringComparison.OrdinalIgnoreCase):
                return StorageErrorKind.NotSupported;
            case "FeatureVersionMismatch" or "UnsupportedRestVersion" or "FeatureNotSupportedOnHnsAccount":
                return StorageErrorKind.NotSupported;
            case "InvalidRange" when operation == AzureOperation.WriteRange:
                return StorageErrorKind.Conflict;
            case "InvalidQueryParameterValue" or "OutOfRangeQueryParameterValue" when operation == AzureOperation.List:
                return StorageErrorKind.Conflict;
        }

        return status switch
        {
            400 when operation == AzureOperation.Connect => StorageErrorKind.InvalidConfiguration,
            400 when operation == AzureOperation.UploadComplete => StorageErrorKind.Integrity,
            404 when sessionStep => StorageErrorKind.SessionExpired,
            409 when operation == AzureOperation.CreateFolder => StorageErrorKind.AlreadyExists,
            412 when operation is AzureOperation.Upload or AzureOperation.UploadComplete or AzureOperation.Copy => StorageErrorKind.Conflict,
            416 => StorageErrorKind.Conflict,
            500 => StorageErrorKind.Transient,
            502 => StorageErrorKind.Transient,
            503 => StorageErrorKind.Throttled,
            _ => StorageErrorKindExtensions.FromHttpStatus(status, hasRetryAfter),
        };
    }

    /// <summary>
    /// Classifies an exception of the transport (no answer at all): time-outs of the provider's own limit,
    /// TLS failures, proxy refusals, broken connections.
    /// </summary>
    public static StorageException FromTransport(Exception exception, string request, bool watchdogExpired)
    {
        if (exception is StorageException storage)
        {
            return storage;
        }

        if (watchdogExpired && exception is OperationCanceledException)
        {
            return StorageException.Timeout(request, exception);
        }

        bool tls = exception is AuthenticationException
            || exception.InnerException is AuthenticationException
            || exception is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError };
        if (tls)
        {
            return StorageException.UntrustedServer("the secure connection to the storage service could not be established", exception);
        }

        if (exception is HttpRequestException http)
        {
            if (http.HttpRequestError == HttpRequestError.ProxyTunnelError)
            {
                return http.StatusCode == HttpStatusCode.ProxyAuthenticationRequired
                    ? new StorageException(StorageErrorKind.ProxyAuthenticationRequired, "The proxy refused the credentials.", exception) { ProviderCode = "407" }
                    : StorageException.Offline("the proxy could not open a tunnel", exception);
            }

            if (http.HttpRequestError == HttpRequestError.InvalidResponse)
            {
                return StorageException.Transient($"{request} got an invalid response.", exception);
            }

            return StorageException.Offline($"{request} could not be sent ({http.HttpRequestError})", exception);
        }

        if (exception is IOException or SocketException)
        {
            return StorageException.Offline($"{request} broke off", exception);
        }

        return StorageException.From(exception, request);
    }

    private static string? Clip(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        string single = text.ReplaceLineEndings(" ").Trim();
        return single.Length <= MaxMessageLength ? single : single[..MaxMessageLength];
    }
}
