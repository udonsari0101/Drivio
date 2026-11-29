using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.Koofr.Api;

/// <summary>
/// Maps failed answers of the Koofr API onto the storage error taxonomy.
/// </summary>
/// <remarks>
/// <para>
/// The API answers a failure with an HTTP status and the document
/// <c>{"error":{"code":"...","message":"...","extra":{...}},"requestId":"..."}</c>. The status decides the
/// kind; an error code the service names refines it where the code has an unambiguous meaning (a quota that is
/// used up, a name the store refuses). The vocabulary of codes is not published: only codes whose meaning
/// follows from their name are interpreted, everything else falls back to the status.
/// </para>
/// <para>
/// Status table: 401 sign-in required (after the pipeline's one refresh), 403 access denied, 404 and 410 not
/// found, 405 and 501 not supported, 407 proxy sign-in, 408 and 504 time-out, 409 and 412 conflict, 413 too
/// large, 423 locked, 429 and 509 throttled, 451 content unavailable, 503 throttled with <c>Retry-After</c> and
/// transient without, 507 quota exceeded, every other 5xx transient; 400 is not retried and means an invalid
/// name when the service says so, an unknown failure otherwise. Operation-specific meanings (409 of a
/// conditional upload or delete, 400 of a folder that already exists) are decided by the caller.
/// </para>
/// </remarks>
internal static class KoofrErrors
{
    /// <summary>The longest error body that is read.</summary>
    public const int MaxErrorBodyBytes = 16 * 1024;

    private const int MaxMessageLength = 300;

    /// <summary>Reads the error document of a failed response.</summary>
    /// <param name="response">The failed response; its content is consumed.</param>
    /// <param name="cancellationToken">Cancels reading.</param>
    public static async Task<KoofrErrorDetail?> ReadErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        try
        {
            Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                byte[] buffer = new byte[MaxErrorBodyBytes];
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

                try
                {
                    KoofrErrorBody? body = JsonSerializer.Deserialize(buffer.AsSpan(0, total), KoofrJson.Default.KoofrErrorBody);
                    if (body?.Error is { } error)
                    {
                        return error;
                    }
                }
                catch (JsonException)
                {
                    // Not the API's error document (a proxy page, plain text): the text is the message.
                }

                string text = Encoding.UTF8.GetString(buffer, 0, total).Trim();
                return text.StartsWith('<') ? null : new KoofrErrorDetail { Message = text };
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException or StorageException or OperationCanceledException)
        {
            // The body is only a detail; the status alone still classifies the failure.
            return null;
        }
    }

    /// <summary>Reads a failed response and builds the failure.</summary>
    /// <param name="response">The failed response.</param>
    /// <param name="operation">What was requested, for example "files/list"; no path, no query.</param>
    /// <param name="item">The item the request was about, when known.</param>
    /// <param name="clock">The clock to measure a dated <c>Retry-After</c> against.</param>
    /// <param name="cancellationToken">Cancels reading the body.</param>
    public static async Task<StorageException> FromResponseAsync(
        HttpResponseMessage response,
        string operation,
        ItemId? item,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        KoofrErrorDetail? detail = await ReadErrorAsync(response, cancellationToken).ConfigureAwait(false);
        return Create((int)response.StatusCode, detail, operation, GetRetryAfter(response, clock), item);
    }

    /// <summary>Builds the failure of a status and an error document.</summary>
    /// <param name="status">The HTTP status.</param>
    /// <param name="detail">The error document, when there was one.</param>
    /// <param name="operation">What was requested.</param>
    /// <param name="retryAfter">The parsed <c>Retry-After</c>.</param>
    /// <param name="item">The item concerned.</param>
    public static StorageException Create(int status, KoofrErrorDetail? detail, string operation, TimeSpan? retryAfter, ItemId? item)
    {
        string? code = Clean(detail?.Code, 64);
        StorageErrorKind kind = Classify(status, code, retryAfter is not null);
        string statusText = status.ToString(CultureInfo.InvariantCulture);
        return new StorageException(kind, $"Koofr {operation} failed with HTTP {statusText}{(code is null ? string.Empty : " (" + code + ")")}.")
        {
            ProviderCode = code ?? statusText,
            ProviderMessage = Clean(detail?.Message, MaxMessageLength),
            RetryAfter = retryAfter is { } delay && delay < TimeSpan.Zero ? TimeSpan.Zero : retryAfter,
            ItemId = item,
        };
    }

    /// <summary>The kind of a failed answer.</summary>
    /// <param name="status">The HTTP status.</param>
    /// <param name="code">The service's error code, when it named one.</param>
    /// <param name="hasRetryAfter">Whether the answer carried <c>Retry-After</c>.</param>
    public static StorageErrorKind Classify(int status, string? code, bool hasRetryAfter)
    {
        if (code is not null && ByCode(code) is { } byCode)
        {
            return byCode;
        }

        return status switch
        {
            400 => StorageErrorKind.Unknown,
            502 or 505 or 506 or 508 or 510 or 511 or (>= 520 and <= 599 and not 598) => StorageErrorKind.Transient,
            _ => StorageErrorKindExtensions.FromHttpStatus(status, hasRetryAfter),
        };
    }

    /// <summary>The kind an error code stands for, or <c>null</c> when the code alone does not tell.</summary>
    /// <param name="code">The code.</param>
    internal static StorageErrorKind? ByCode(string code)
    {
        string normalized = code.Replace("_", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
        return normalized switch
        {
            "NOTFOUND" or "FILENOTFOUND" or "MOUNTNOTFOUND" or "PATHNOTFOUND" => StorageErrorKind.NotFound,
            "ALREADYEXISTS" or "FILEEXISTS" or "FOLDEREXISTS" => StorageErrorKind.AlreadyExists,
            "QUOTAEXCEEDED" or "OVERQUOTA" or "INSUFFICIENTSPACE" or "NOTENOUGHSPACE" => StorageErrorKind.QuotaExceeded,
            "INVALIDNAME" or "INVALIDFILENAME" or "INVALIDPATH" or "NAMETOOLONG" => StorageErrorKind.InvalidName,
            "FORBIDDEN" or "PERMISSIONDENIED" or "ACCESSDENIED" => StorageErrorKind.AccessDenied,
            "READONLY" => StorageErrorKind.ReadOnly,
            "LOCKED" => StorageErrorKind.Locked,
            "TOOLARGE" or "FILETOOLARGE" => StorageErrorKind.TooLarge,
            "RATELIMITED" or "RATELIMIT" or "TOOMANYREQUESTS" => StorageErrorKind.Throttled,
            "UNAUTHORIZED" or "INVALIDTOKEN" or "TOKENEXPIRED" => StorageErrorKind.AuthenticationRequired,
            _ => null,
        };
    }

    /// <summary>The <c>Retry-After</c> of a response: seconds, or a date measured against the response's own <c>Date</c>.</summary>
    /// <param name="response">The response.</param>
    /// <param name="clock">The clock to use when the response has no date.</param>
    public static TimeSpan? GetRetryAfter(HttpResponseMessage response, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(response);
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

    private static string? Clean(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        string value = text.Trim();
        return value.Length <= maxLength ? value : value[..maxLength];
    }
}
