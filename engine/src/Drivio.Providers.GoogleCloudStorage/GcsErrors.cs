using System.Globalization;
using Drivio.Core.Storage;

namespace Drivio.Providers.GoogleCloudStorage;

/// <summary>What a failed request was about; refines the meaning of some status codes.</summary>
internal enum GcsErrorContext
{
    /// <summary>A request about an object or folder.</summary>
    Item = 0,

    /// <summary>A request about the bucket itself (connect, bucket list).</summary>
    Bucket,

    /// <summary>A request to the address of a resumable upload session: 404 and 410 mean the session is gone.</summary>
    UploadSession,

    /// <summary>An upload that carried a checksum: a 400 about the checksum is an integrity failure.</summary>
    UploadWithChecksum,

    /// <summary>The final request of a resumable upload with a checksum: both refinements above apply.</summary>
    UploadSessionFinal,

    /// <summary>A listing that continued from a page token: a 400 means the token is no longer usable.</summary>
    ContinuedListing,

    /// <summary>A request to another Google service (projects, monitoring, user info).</summary>
    Service,
}

/// <summary>The parsed error answer of a Google API.</summary>
/// <param name="Status">The HTTP status.</param>
/// <param name="Reason">The <c>errors[0].reason</c> member (for example <c>notFound</c>, <c>conditionNotMet</c>), or the gRPC-style <c>status</c>.</param>
/// <param name="Message">The service's message, trimmed.</param>
/// <param name="RetryAfter">The parsed <c>Retry-After</c> header.</param>
internal sealed record GcsFailure(int Status, string? Reason, string? Message, TimeSpan? RetryAfter);

/// <summary>Maps the failures of the Cloud Storage JSON API (and the other Google services the provider calls) onto the storage error taxonomy.</summary>
/// <remarks>
/// The shared HTTP table (<see cref="StorageErrorKindExtensions.FromHttpStatus"/>) is the base. Refinements:
/// 403 with a rate-limit reason is throttling; 404 and 410 of an upload session mean the session is gone; 410
/// elsewhere is a rewrite token or object that no longer exists; 412 is a failed precondition (a conflict); 400
/// about a checksum is an integrity failure, 400 about a page token a listing that must start again, and every
/// other 400 is reported as unknown with the service's reason.
/// </remarks>
internal static class GcsErrors
{
    private const int MaxMessageLength = 300;

    /// <summary>The error reasons the service uses for request-rate limits.</summary>
    private static readonly HashSet<string> RateLimitReasons = new(StringComparer.Ordinal)
    {
        "rateLimitExceeded", "userRateLimitExceeded", "RESOURCE_EXHAUSTED", "quotaExceeded",
    };

    /// <summary>Builds the failure of an answer with an error status.</summary>
    /// <param name="failure">The parsed answer.</param>
    /// <param name="operation">What was being done, without names or tokens.</param>
    /// <param name="context">What the request was about.</param>
    /// <param name="item">The item concerned, when known.</param>
    public static StorageException Map(GcsFailure failure, string operation, GcsErrorContext context, ItemId? item = null)
    {
        ArgumentNullException.ThrowIfNull(failure);
        int status = failure.Status;
        string? reason = failure.Reason;
        StorageErrorKind kind = StorageErrorKindExtensions.FromHttpStatus(status, failure.RetryAfter is not null);

        switch (status)
        {
            case 400 when context is GcsErrorContext.UploadWithChecksum or GcsErrorContext.UploadSessionFinal && MentionsChecksum(failure.Message):
                kind = StorageErrorKind.Integrity;
                break;
            case 400 when context == GcsErrorContext.ContinuedListing:
                kind = StorageErrorKind.Conflict;
                break;
            case 400 when context == GcsErrorContext.Bucket && reason is "invalid" or "invalidParameter" or "invalidArgument":
                kind = StorageErrorKind.InvalidConfiguration;
                break;
            case 403 when reason is not null && RateLimitReasons.Contains(reason):
                kind = StorageErrorKind.Throttled;
                break;
            case 403 when reason is "userProjectMissing" or "userProjectAccountProblem" or "accountDisabled" or "billingNotEnabled":
                kind = StorageErrorKind.AccessDenied;
                break;
            case 404 or 410 when context is GcsErrorContext.UploadSession or GcsErrorContext.UploadSessionFinal:
                kind = StorageErrorKind.SessionExpired;
                break;
            case 412:
                kind = StorageErrorKind.Conflict;
                break;
            case 502:
                kind = StorageErrorKind.Transient;
                break;
            case 429:
                kind = StorageErrorKind.Throttled;
                break;
        }

        string code = reason is { Length: > 0 }
            ? status.ToString(CultureInfo.InvariantCulture) + "/" + reason
            : status.ToString(CultureInfo.InvariantCulture);

        return new StorageException(kind, string.Create(CultureInfo.InvariantCulture, $"{operation} failed with HTTP {status} ({reason ?? "no reason"})."))
        {
            ProviderCode = code,
            ProviderMessage = Trim(failure.Message),
            RetryAfter = failure.RetryAfter is { } delay && delay < TimeSpan.Zero ? TimeSpan.Zero : failure.RetryAfter,
            ItemId = item,
        };
    }

    /// <summary>The HTTP status of a failure this class built, or 0.</summary>
    public static int GetStatus(StorageException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        string? code = exception.ProviderCode;
        if (code is null)
        {
            return 0;
        }

        int slash = code.IndexOf('/', StringComparison.Ordinal);
        string number = slash < 0 ? code : code[..slash];
        return int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out int status) ? status : 0;
    }

    /// <summary>The service's reason of a failure this class built, or <c>null</c>.</summary>
    public static string? GetReason(StorageException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        string? code = exception.ProviderCode;
        int slash = code?.IndexOf('/', StringComparison.Ordinal) ?? -1;
        return slash < 0 ? null : code![(slash + 1)..];
    }

    /// <summary>Whether a status is one the service's retry guidance asks to repeat with back-off: 408, 429 and 5xx.</summary>
    public static bool IsRetryableStatus(int status) => status is 408 or 429 or 500 or 502 or 503 or 504;

    /// <summary>Whether a failure of the pipeline (thrown before an answer was handed back) may be repeated with back-off.</summary>
    public static bool IsRetryableFailure(StorageException exception) =>
        exception.Kind is StorageErrorKind.Throttled || (exception.Kind is StorageErrorKind.Transient && GetStatus(exception) is 0 or 500 or 502 or 503 or 504);

    private static bool MentionsChecksum(string? message) =>
        message is not null
        && (message.Contains("hash", StringComparison.OrdinalIgnoreCase)
            || message.Contains("checksum", StringComparison.OrdinalIgnoreCase)
            || message.Contains("crc32c", StringComparison.OrdinalIgnoreCase)
            || message.Contains("md5", StringComparison.OrdinalIgnoreCase));

    private static string? Trim(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        string value = text.Trim();
        return value.Length <= MaxMessageLength ? value : value[..MaxMessageLength];
    }
}
