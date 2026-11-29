using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.GoogleDrive;

/// <summary>
/// Maps the error answers of the Drive API (<c>{"error": {"code", "message", "errors": [{"domain", "reason",
/// "message", "location"}]}}</c>) onto the storage error taxonomy. The reason decides where the API gives one
/// (rate limits, quotas, disabled API, download restrictions); the HTTP status decides otherwise, with the shared
/// table of <see cref="StorageErrorKindExtensions.FromHttpStatus"/> refined for 400 and 502.
/// </summary>
internal static class DriveErrors
{
    /// <summary>The <see cref="StorageException.ProviderCode"/> of a page token (listing or change cursor) the API no longer accepts.</summary>
    public const string InvalidPageTokenCode = "invalidPageToken";

    private const int MaxMessageLength = 300;

    /// <summary>Whether the failure is throttling and should use the provider's bounded back-off.</summary>
    public static bool IsRateLimit(StorageException exception) =>
        exception.Kind == StorageErrorKind.Throttled;

    /// <summary>Whether a failure is a page token the API no longer accepts.</summary>
    public static bool IsInvalidPageToken(StorageException exception) =>
        string.Equals(exception.ProviderCode, InvalidPageTokenCode, StringComparison.Ordinal);

    /// <summary>Builds the failure of an error answer and disposes the answer.</summary>
    public static async Task<StorageException> FromResponseAsync(
        HttpResponseMessage response,
        string operation,
        ItemId? item,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        using (response)
        {
            int status = (int)response.StatusCode;
            TimeSpan? retryAfter = GetRetryAfter(response, clock);
            DriveErrorDetail? detail = null;
            string? message = null;
            try
            {
                byte[] body = await ReadLimitedAsync(response, cancellationToken).ConfigureAwait(false);
                (detail, message) = Parse(body);
            }
            catch (Exception exception) when (exception is IOException or HttpRequestException or StorageException)
            {
                // The status alone still classifies the failure; the body is only a detail.
            }

            return Create(status, detail?.Reason, message ?? detail?.Message, detail?.Location, retryAfter, operation, item);
        }
    }

    /// <summary>Builds the failure for a status and the reason the API gave.</summary>
    public static StorageException Create(int status, string? reason, string? message, string? location, TimeSpan? retryAfter, string operation, ItemId? item)
    {
        StorageErrorKind kind = Classify(status, reason, location, retryAfter is not null);
        string code = kind == StorageErrorKind.Conflict && IsPageTokenLocation(location)
            ? InvalidPageTokenCode
            : reason ?? status.ToString(CultureInfo.InvariantCulture);
        string text = string.Create(CultureInfo.InvariantCulture, $"{operation} failed with HTTP {status}") + (reason is null ? "." : $" ({reason}).");
        return new StorageException(kind, text)
        {
            ProviderCode = code,
            ProviderMessage = IsApiDisabled(status, reason) ? null : Trim(message),
            DetailKey = IsApiDisabled(status, reason) ? ProviderStringKeys.Notes.GoogleDriveApiDisabled : null,
            RetryAfter = retryAfter is { } delay && delay < TimeSpan.Zero ? TimeSpan.Zero : retryAfter,
            ItemId = item,
        };
    }

    /// <summary>The kind of an error answer.</summary>
    public static StorageErrorKind Classify(int status, string? reason, string? location, bool hasRetryAfter)
    {
        switch (reason)
        {
            case "accessNotConfigured" or "SERVICE_DISABLED" when status == 403:
                return StorageErrorKind.InvalidConfiguration;
            case "rateLimitExceeded" or "userRateLimitExceeded" or "sharingRateLimitExceeded" or "dailyLimitExceeded"
                or "UrlLeaseLimitExceeded" or "quotaExceeded" when status is 403 or 429:
                return StorageErrorKind.Throttled;
            case "storageQuotaExceeded" or "teamDriveFileLimitExceeded" or "activeItemCreationLimitExceeded"
                or "numChildrenInNonRootLimitExceeded":
                return StorageErrorKind.QuotaExceeded;
            case "downloadQuotaExceeded":
                return StorageErrorKind.TransferLimitExceeded;
            case "cannotDownloadAbusiveFile" or "cannotDownloadFile" or "download_restricted_for_revision" or "downloadRestrictedForRevision":
                return StorageErrorKind.ContentUnavailable;
            case "fileNotDownloadable" or "fileNotExportable" or "illegalKeepForeverModification":
                return StorageErrorKind.NotSupported;
            case "exportSizeLimitExceeded":
                return StorageErrorKind.TooLarge;
            case "notFound":
                return StorageErrorKind.NotFound;
        }

        if (status == 400)
        {
            return IsPageTokenLocation(location) ? StorageErrorKind.Conflict : StorageErrorKind.Unknown;
        }

        if (status == 502)
        {
            return StorageErrorKind.Transient;
        }

        return StorageErrorKindExtensions.FromHttpStatus(status, hasRetryAfter);
    }

    /// <summary>Reads the error body, at most <see cref="DriveLimits.MaxErrorBodyBytes"/> bytes.</summary>
    private static async Task<byte[]> ReadLimitedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            var buffer = new byte[DriveLimits.MaxErrorBodyBytes];
            int total = 0;
            int read;
            while (total < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += read;
            }

            return buffer.AsSpan(0, total).ToArray();
        }
    }

    internal static (DriveErrorDetail? Detail, string? Message) Parse(byte[] body)
    {
        if (body.Length == 0)
        {
            return (null, null);
        }

        try
        {
            DriveErrorEnvelope? envelope = JsonSerializer.Deserialize(body, DriveJsonContext.Default.DriveErrorEnvelope);
            DriveError? error = envelope?.Error;
            if (error is null)
            {
                return (null, null);
            }

            DriveErrorDetail? detail = error.Errors is { Count: > 0 } details ? details[0] : null;
            // Newer Google APIs may report service activation only in google.rpc.ErrorInfo.
            // Ignore other detail types and reasons so ordinary 403 permissions keep their classification.
            if (error.Details?.Any(info =>
                    string.Equals(info.Type, "type.googleapis.com/google.rpc.ErrorInfo", StringComparison.Ordinal) &&
                    string.Equals(info.Reason, "SERVICE_DISABLED", StringComparison.Ordinal)) == true)
            {
                detail = new DriveErrorDetail { Reason = "SERVICE_DISABLED" };
            }
            return (detail, error.Message);
        }
        catch (JsonException)
        {
            // Not the API's error shape (a proxy page, an HTML error): no detail.
            string text = Encoding.UTF8.GetString(body);
            return (null, text.TrimStart().StartsWith('<') ? null : text);
        }
    }

    private static bool IsPageTokenLocation(string? location) =>
        string.Equals(location, "pageToken", StringComparison.OrdinalIgnoreCase);

    private static bool IsApiDisabled(int status, string? reason) =>
        status == 403 && reason is ("accessNotConfigured" or "SERVICE_DISABLED");

    private static TimeSpan? GetRetryAfter(HttpResponseMessage response, TimeProvider clock)
    {
        RetryConditionHeaderValue? header = response.Headers.RetryAfter;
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
            TimeSpan wait = date - (response.Headers.Date ?? clock.GetUtcNow());
            return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }

        return null;
    }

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
