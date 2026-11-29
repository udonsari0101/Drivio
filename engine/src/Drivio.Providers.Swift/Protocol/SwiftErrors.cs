using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.Swift.Protocol;

/// <summary>What a request was about, which narrows the meaning of some statuses.</summary>
internal enum SwiftErrorContext
{
    /// <summary>An existing object or folder.</summary>
    Item,

    /// <summary>A request that creates a name (upload, copy target, folder marker): a 400 means the name is refused.</summary>
    NewName,

    /// <summary>The container itself: a 404 means the drive's container is gone.</summary>
    Container,

    /// <summary>The account (container list, bulk delete).</summary>
    Account,

    /// <summary>The manifest of a static large object: a 400 means a segment is missing or does not match.</summary>
    Manifest,

    /// <summary>The identity service.</summary>
    Identity,
}

/// <summary>
/// The error mapping of the provider: HTTP statuses of the object store and of the identity service onto
/// <see cref="StorageErrorKind"/>, on top of the shared table of <see cref="StorageErrorKindExtensions.FromHttpStatus"/>.
/// </summary>
/// <remarks>
/// Refinements: 498 (the rate limiter of Swift) and 429 are throttling, 503 is throttling when the answer names
/// a retry time and transient otherwise, 502 is transient, 413 is a quota when the body says so (the quota
/// middleware answers 413) and "too large" otherwise, 422 is an integrity failure (the entity tag sent with an
/// upload did not match), and 400 depends on the request: a refused name, a broken manifest, or a refused
/// sign-in request.
/// </remarks>
internal static partial class SwiftErrors
{
    private const int MaxBodyBytes = 4096;
    private const int MaxMessageLength = 300;

    /// <summary>Builds the failure of a response with an error status; reads a short part of the body for the message.</summary>
    public static async Task<StorageException> FromResponseAsync(
        HttpResponseMessage response,
        string operation,
        ItemId? item,
        SwiftErrorContext context,
        CancellationToken cancellationToken)
    {
        string? body = await ReadBodyAsync(response, cancellationToken).ConfigureAwait(false);
        return Map((int)response.StatusCode, operation, RetryAfter(response), item, body, context);
    }

    /// <summary>Maps a status, its retry time and its body text.</summary>
    public static StorageException Map(int status, string operation, TimeSpan? retryAfter, ItemId? item, string? body, SwiftErrorContext context)
    {
        string code = status.ToString(CultureInfo.InvariantCulture);
        string message = string.Create(CultureInfo.InvariantCulture, $"{operation} failed with HTTP {status}.");
        StorageErrorKind kind = status switch
        {
            498 or 429 => StorageErrorKind.Throttled,
            503 => retryAfter is null ? StorageErrorKind.Transient : StorageErrorKind.Throttled,
            502 => StorageErrorKind.Transient,
            413 when body?.Contains("quota", StringComparison.OrdinalIgnoreCase) == true => StorageErrorKind.QuotaExceeded,
            413 => StorageErrorKind.TooLarge,
            422 => StorageErrorKind.Integrity,
            401 => StorageErrorKind.AuthenticationRequired,
            400 => context switch
            {
                SwiftErrorContext.NewName => StorageErrorKind.InvalidName,
                SwiftErrorContext.Manifest when body is not null && (body.Contains("404", StringComparison.Ordinal) || body.Contains("Not Found", StringComparison.OrdinalIgnoreCase))
                    => StorageErrorKind.SessionExpired,
                SwiftErrorContext.Manifest => StorageErrorKind.Integrity,
                SwiftErrorContext.Identity => StorageErrorKind.InvalidConfiguration,
                _ => StorageErrorKind.Unknown,
            },
            403 when context == SwiftErrorContext.Identity => StorageErrorKind.AuthenticationRequired,
            404 when context == SwiftErrorContext.Identity => StorageErrorKind.InvalidConfiguration,
            _ => StorageErrorKindExtensions.FromHttpStatus(status, retryAfter is not null),
        };

        if (kind == StorageErrorKind.NotFound && context == SwiftErrorContext.Container)
        {
            message = string.Create(CultureInfo.InvariantCulture, $"{operation} failed with HTTP {status}: the container does not exist.");
        }

        return new StorageException(kind, message)
        {
            ProviderCode = code,
            ProviderMessage = body,
            RetryAfter = retryAfter is { } delay && delay < TimeSpan.Zero ? TimeSpan.Zero : retryAfter,
            ItemId = item,
            SettingKey = kind == StorageErrorKind.InvalidConfiguration ? FieldKeys.TenantId : null,
        };
    }

    /// <summary>
    /// Wraps a transport failure. A <see cref="StorageException"/> anywhere in the chain (raised by the
    /// upload body) wins; everything else follows <see cref="StorageException.From"/>.
    /// </summary>
    public static StorageException FromTransport(Exception exception, string operation, ItemId? item)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is StorageException storage)
            {
                return storage;
            }
        }

        StorageException mapped = StorageException.From(exception, operation);
        return item is null || mapped.ItemId is not null
            ? mapped
            : new StorageException(mapped.Kind, mapped.Message, exception) { ItemId = item };
    }

    /// <summary>The wait a response asks for: <c>Retry-After</c> as seconds or as a date; <c>null</c> when absent.</summary>
    public static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        RetryConditionHeaderValue? header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta)
        {
            return delta;
        }

        if (header?.Date is { } date)
        {
            TimeSpan wait = date - DateTimeOffset.UtcNow;
            return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }

        return null;
    }

    /// <summary>The status line text of a bulk-delete error entry ("403 Forbidden") as a status code; 0 when unreadable.</summary>
    public static int ParseStatusLine(string? statusLine)
    {
        if (string.IsNullOrWhiteSpace(statusLine))
        {
            return 0;
        }

        string text = statusLine.Trim();
        int space = text.IndexOf(' ', StringComparison.Ordinal);
        string number = space < 0 ? text : text[..space];
        return int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out int status) ? status : 0;
    }

    private static async Task<string?> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            Stream stream = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                byte[] buffer = new byte[MaxBodyBytes];
                int total = 0;
                while (total < buffer.Length)
                {
                    int read = await stream.ReadAsync(buffer.AsMemory(total), limit.Token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    total += read;
                }

                return Clean(Encoding.UTF8.GetString(buffer, 0, total));
            }
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException or OperationCanceledException or ObjectDisposedException)
        {
            // The status alone tells enough; the body is detail.
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            return null;
        }
    }

    /// <summary>The service's error text without markup, trimmed to a reasonable length.</summary>
    internal static string? Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        string plain = WhiteSpace().Replace(Markup().Replace(text, " "), " ").Trim();
        plain = WebUtility.HtmlDecode(plain);
        if (plain.Length == 0)
        {
            return null;
        }

        return plain.Length <= MaxMessageLength ? plain : plain[..MaxMessageLength];
    }

    [GeneratedRegex("<[^>]*>", RegexOptions.CultureInvariant)]
    private static partial Regex Markup();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhiteSpace();
}
