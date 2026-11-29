using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.YandexDisk.Api;

/// <summary>What a request was for; decides how a status that means different things per request is read.</summary>
internal enum YandexOperationKind
{
    Disk,
    Stat,
    List,
    CreateFolder,
    UploadLink,
    Upload,
    DownloadLink,
    Download,
    Copy,
    Move,
    Delete,
    Publish,
    Unpublish,
    OperationStatus,
    TrashList,
    TrashRestore,
    TrashDelete,
}

/// <summary>
/// Maps failed answers of the REST API onto <see cref="StorageErrorKind"/>: by the error identifier of the
/// body where the service names one, then by status and by what the request was for.
/// </summary>
/// <remarks>
/// <para>The documented statuses and their meaning here:</para>
/// <list type="bullet">
/// <item><description>401 sign-in required (the pipeline already refreshed the token once).</description></item>
/// <item><description>403 when creating a folder or asking for an upload address: the files take more space than the quota allows; elsewhere access denied.</description></item>
/// <item><description>404 not found; 409 "path does not exist" (a missing parent) not found, otherwise already exists for requests that create a name and a conflict elsewhere.</description></item>
/// <item><description>413 too large; 507 quota exceeded; 423 with the upload-traffic identifier transfer limit exceeded, otherwise locked (maintenance or a running operation, so it may pass).</description></item>
/// <item><description>429 throttled; 503 transient (throttled with <c>Retry-After</c>); 500 and 502 transient; 504 time-out.</description></item>
/// <item><description>400 "field validation" for requests that carry a new name is an invalid name; any other 400 is not classified.</description></item>
/// </list>
/// <para>Messages name the request and the status only: never a path, an address or a token.</para>
/// </remarks>
internal static class YandexErrors
{
    /// <summary>The identifier of a missing parent folder.</summary>
    public const string PathDoesNotExist = "DiskPathDoesntExistsError";

    /// <summary>The identifier of a taken name.</summary>
    public const string ResourceAlreadyExists = "DiskResourceAlreadyExistsError";

    /// <summary>The identifier of a folder that already exists.</summary>
    public const string PathPointsToExistentDirectory = "DiskPathPointsToExistentDirectoryError";

    /// <summary>The identifier of a missing item.</summary>
    public const string NotFound = "DiskNotFoundError";

    /// <summary>The identifier of an invalid parameter.</summary>
    public const string FieldValidation = "FieldValidationError";

    /// <summary>The identifier of the monthly upload allowance being used up.</summary>
    public const string UploadTrafficLimitExceeded = "UPLOAD_TRAFFIC_LIMIT_EXCEEDED";

    /// <summary>The identifier of a file above the size limit of the account.</summary>
    public const string UploadFileSizeLimitExceeded = "UPLOAD_FILE_SIZE_LIMIT_EXCEEDED";

    private const int MaxMessageLength = 300;
    private const int MaxBodyBytes = 64 * 1024;

    /// <summary>Reads the error body of a failed response (at most 64 KiB); never throws for a malformed body.</summary>
    public static async Task<YandexError?> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                byte[] buffer = new byte[MaxBodyBytes];
                int total = 0;
                int read;
                while (total < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false)) > 0)
                {
                    total += read;
                }

                if (total == 0)
                {
                    return null;
                }

                return JsonSerializer.Deserialize(buffer.AsSpan(0, total), YandexJsonContext.Default.YandexError);
            }
        }
        catch (JsonException)
        {
            // Not the service's JSON (a proxy's or load balancer's page): the status decides.
            return null;
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException or StorageException && !cancellationToken.IsCancellationRequested)
        {
            // The body is only detail; the status already tells what happened.
            return null;
        }
    }

    /// <summary>The wait the service asked for: <c>Retry-After</c> in seconds or as a date (measured against the response's own <c>Date</c>).</summary>
    public static TimeSpan? GetRetryAfter(HttpResponseMessage response, DateTimeOffset now)
    {
        RetryConditionHeaderValue? header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta)
        {
            return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        }

        if (header?.Date is { } date)
        {
            TimeSpan wait = date - (response.Headers.Date ?? now);
            return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }

        return null;
    }

    /// <summary>Reads the body of a failed response and builds the failure.</summary>
    public static async Task<StorageException> FromResponseAsync(
        HttpResponseMessage response,
        YandexOperationKind operation,
        ItemId? item,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        YandexError? body = await ReadBodyAsync(response, cancellationToken).ConfigureAwait(false);
        return Create((int)response.StatusCode, operation, body, GetRetryAfter(response, now), item);
    }

    /// <summary>The failure for a status, an error body and the request it answered.</summary>
    public static StorageException Create(int status, YandexOperationKind operation, YandexError? body, TimeSpan? retryAfter, ItemId? item)
    {
        string? code = string.IsNullOrWhiteSpace(body?.Error) ? null : body.Error.Trim();
        string? providerMessage = Trim(body?.Description) ?? Trim(body?.Message);
        bool createsName = operation is YandexOperationKind.CreateFolder or YandexOperationKind.UploadLink
            or YandexOperationKind.Copy or YandexOperationKind.Move or YandexOperationKind.TrashRestore;

        StorageErrorKind kind = status switch
        {
            400 when createsName && string.Equals(code, FieldValidation, StringComparison.Ordinal) => StorageErrorKind.InvalidName,
            400 => StorageErrorKind.Unknown,
            401 => StorageErrorKind.AuthenticationRequired,
            403 when operation is YandexOperationKind.CreateFolder or YandexOperationKind.UploadLink => StorageErrorKind.QuotaExceeded,
            403 => StorageErrorKind.AccessDenied,

            // An upload address that is no longer known expired (it lives 30 minutes): a new upload gets a new one.
            404 or 410 when operation == YandexOperationKind.Upload => StorageErrorKind.Transient,
            404 or 410 => StorageErrorKind.NotFound,
            409 when string.Equals(code, PathDoesNotExist, StringComparison.Ordinal) => StorageErrorKind.NotFound,
            409 when string.Equals(code, ResourceAlreadyExists, StringComparison.Ordinal)
                || string.Equals(code, PathPointsToExistentDirectory, StringComparison.Ordinal)
                || createsName => StorageErrorKind.AlreadyExists,
            409 => StorageErrorKind.Conflict,
            412 when operation == YandexOperationKind.Upload => StorageErrorKind.Transient,
            413 => StorageErrorKind.TooLarge,
            423 when code is not null && code.Contains("TRAFFIC", StringComparison.OrdinalIgnoreCase) => StorageErrorKind.TransferLimitExceeded,
            423 => StorageErrorKind.Locked,
            429 => StorageErrorKind.Throttled,
            500 or 502 => StorageErrorKind.Transient,
            503 => retryAfter is null ? StorageErrorKind.Transient : StorageErrorKind.Throttled,
            504 => StorageErrorKind.Timeout,
            507 => StorageErrorKind.QuotaExceeded,
            _ => StorageErrorKindExtensions.FromHttpStatus(status, retryAfter is not null),
        };

        string label = Describe(operation);
        string message = code is null
            ? string.Create(CultureInfo.InvariantCulture, $"{label} failed with HTTP {status}.")
            : string.Create(CultureInfo.InvariantCulture, $"{label} failed with HTTP {status} ({code}).");
        return new StorageException(kind, message)
        {
            ProviderCode = code ?? status.ToString(CultureInfo.InvariantCulture),
            ProviderMessage = providerMessage,
            RetryAfter = retryAfter is { } delay && delay < TimeSpan.Zero ? TimeSpan.Zero : retryAfter,
            ItemId = item,

            // A lock here is maintenance ("only viewing and downloading") or another operation on the item: both end by themselves.
            IsTransient = kind == StorageErrorKind.Locked || kind.IsTransient(),
        };
    }

    /// <summary>A short English name of a request for messages.</summary>
    public static string Describe(YandexOperationKind operation) => operation switch
    {
        YandexOperationKind.Disk => "Reading the disk information",
        YandexOperationKind.Stat => "Reading an item",
        YandexOperationKind.List => "Listing a folder",
        YandexOperationKind.CreateFolder => "Creating a folder",
        YandexOperationKind.UploadLink => "Asking for an upload address",
        YandexOperationKind.Upload => "Uploading a file",
        YandexOperationKind.DownloadLink => "Asking for a download address",
        YandexOperationKind.Download => "Downloading a file",
        YandexOperationKind.Copy => "Copying an item",
        YandexOperationKind.Move => "Moving an item",
        YandexOperationKind.Delete => "Deleting an item",
        YandexOperationKind.Publish => "Publishing an item",
        YandexOperationKind.Unpublish => "Unpublishing an item",
        YandexOperationKind.OperationStatus => "Reading the state of an operation",
        YandexOperationKind.TrashList => "Listing the trash",
        YandexOperationKind.TrashRestore => "Restoring from the trash",
        YandexOperationKind.TrashDelete => "Deleting from the trash",
        _ => "A request",
    };

    /// <summary>The answer was not the JSON the documentation describes.</summary>
    public static StorageException Malformed(YandexOperationKind operation, Exception? inner = null) =>
        new(StorageErrorKind.Transient, $"{Describe(operation)} got an answer that is not what the service documents.", inner)
        {
            ProviderCode = "response.malformed",
        };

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
