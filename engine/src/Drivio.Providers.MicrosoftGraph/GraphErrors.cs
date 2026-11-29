using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.MicrosoftGraph;

/// <summary>Where a failed request was made; some answers mean different things in different places.</summary>
internal enum GraphErrorContext
{
    /// <summary>An ordinary request about an item.</summary>
    Item = 0,

    /// <summary>A request to the address of an upload session: "not found" means the session is gone.</summary>
    UploadSession = 1,

    /// <summary>A request to a pre-authenticated download address: "not found" or "forbidden" can mean the address expired.</summary>
    Download = 2,

    /// <summary>A request about the drive, the site or the account at connect time.</summary>
    Connect = 3,
}

/// <summary>The error a Graph answer carries: <c>{"error": {"code", "message", "innerError": {"code"}}}</c>.</summary>
/// <param name="Status">The HTTP status.</param>
/// <param name="Code">The top-level error code, for example <c>itemNotFound</c>.</param>
/// <param name="InnerCode">The most specific inner error code, when the answer nests one.</param>
/// <param name="Message">The service's message, trimmed.</param>
internal sealed record GraphError(int Status, string? Code, string? InnerCode, string? Message)
{
    /// <summary>Whether the top-level or the inner code equals <paramref name="code"/> (without regard to case).</summary>
    public bool Is(string code) =>
        string.Equals(Code, code, StringComparison.OrdinalIgnoreCase) || string.Equals(InnerCode, code, StringComparison.OrdinalIgnoreCase);

    /// <summary>The code for diagnostics: inner code when present, else the top-level code, else the status.</summary>
    public string DiagnosticCode => InnerCode ?? Code ?? Status.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// Maps the failures of Microsoft Graph onto <see cref="StorageErrorKind"/>: the service's error code decides
/// first (the documented codes of the drive API), the status falls back to the shared HTTP table.
/// </summary>
internal static class GraphErrors
{
    private static readonly Dictionary<string, StorageErrorKind> ByCode = new(StringComparer.OrdinalIgnoreCase)
    {
        ["itemNotFound"] = StorageErrorKind.NotFound,
        ["nameAlreadyExists"] = StorageErrorKind.AlreadyExists,
        ["accessDenied"] = StorageErrorKind.AccessDenied,
        ["notAllowed"] = StorageErrorKind.AccessDenied,
        ["unauthenticated"] = StorageErrorKind.AuthenticationRequired,
        ["InvalidAuthenticationToken"] = StorageErrorKind.AuthenticationRequired,
        ["activityLimitReached"] = StorageErrorKind.Throttled,
        ["TooManyRequests"] = StorageErrorKind.Throttled,
        ["quotaLimitReached"] = StorageErrorKind.QuotaExceeded,
        ["insufficientStorage"] = StorageErrorKind.QuotaExceeded,
        ["resourceModified"] = StorageErrorKind.Conflict,
        ["lockMismatch"] = StorageErrorKind.Locked,
        ["resourceLocked"] = StorageErrorKind.Locked,
        ["notSupported"] = StorageErrorKind.NotSupported,
        ["generalException"] = StorageErrorKind.Transient,
        ["serviceNotAvailable"] = StorageErrorKind.Transient,
        ["maxFileSizeExceeded"] = StorageErrorKind.TooLarge,
        ["malwareDetected"] = StorageErrorKind.ContentUnavailable,
        ["virusDetected"] = StorageErrorKind.ContentUnavailable,
        ["invalidName"] = StorageErrorKind.InvalidName,
    };

    /// <summary>Reads the error of a failed answer and maps it. Disposes nothing; the caller disposes the response.</summary>
    /// <param name="response">The failed answer.</param>
    /// <param name="operation">Short description of the request (no path, no query).</param>
    /// <param name="item">The item concerned, when known.</param>
    /// <param name="context">Where the request was made.</param>
    /// <param name="clock">The clock for a <c>Retry-After</c> given as a date.</param>
    /// <param name="cancellationToken">Cancels reading the body.</param>
    public static async Task<(StorageException Exception, GraphError Error)> FromResponseAsync(
        HttpResponseMessage response,
        string operation,
        ItemId? item,
        GraphErrorContext context,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        GraphError error = await ReadAsync(response, cancellationToken).ConfigureAwait(false);
        TimeSpan? retryAfter = GetRetryAfter(response.Headers.RetryAfter, response.Headers.Date, clock);
        return (Map(error, operation, retryAfter, item, context), error);
    }

    /// <summary>Reads the error body of an answer (at most <see cref="GraphConstants.MaxErrorBodyBytes"/>).</summary>
    public static async Task<GraphError> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        int status = (int)response.StatusCode;
        byte[] body;
        try
        {
            body = await ReadLimitedAsync(response.Content, GraphConstants.MaxErrorBodyBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException or StorageException && !cancellationToken.IsCancellationRequested)
        {
            // The status alone still classifies the failure; the body was only for the details.
            return new GraphError(status, null, null, null);
        }

        return Parse(status, body);
    }

    /// <summary>Parses an error body; tolerates bodies that are not JSON.</summary>
    public static GraphError Parse(int status, ReadOnlySpan<byte> body)
    {
        if (body.IsEmpty)
        {
            return new GraphError(status, null, null, null);
        }

        try
        {
            var reader = new Utf8JsonReader(body);
            using JsonDocument document = JsonDocument.ParseValue(ref reader);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !TryGetProperty(document.RootElement, "error", out JsonElement error)
                || error.ValueKind != JsonValueKind.Object)
            {
                return new GraphError(status, null, null, null);
            }

            string? code = GetString(error, "code");
            string? message = Trim(GetString(error, "message"));
            string? inner = null;
            JsonElement current = error;
            for (int depth = 0; depth < 8 && (TryGetProperty(current, "innerError", out JsonElement next) || TryGetProperty(current, "innererror", out next)); depth++)
            {
                if (next.ValueKind != JsonValueKind.Object)
                {
                    break;
                }

                inner = GetString(next, "code") ?? inner;
                current = next;
            }

            return new GraphError(status, code, inner, message);
        }
        catch (JsonException)
        {
            return new GraphError(status, null, null, Trim(Encoding.UTF8.GetString(body)));
        }
    }

    /// <summary>Maps an error onto a storage failure.</summary>
    public static StorageException Map(GraphError error, string operation, TimeSpan? retryAfter, ItemId? item, GraphErrorContext context)
    {
        ArgumentNullException.ThrowIfNull(error);
        StorageErrorKind kind = Classify(error, retryAfter, context);
        string providerCode = error.DiagnosticCode;
        string message = string.Create(
            CultureInfo.InvariantCulture,
            $"{operation} failed with HTTP {error.Status}{(error.Code is null ? string.Empty : " (" + error.Code + ")")}.");
        var exception = new StorageException(kind, message)
        {
            ProviderCode = providerCode,
            ProviderMessage = error.Message,
            RetryAfter = retryAfter is { } wait && wait < TimeSpan.Zero ? TimeSpan.Zero : retryAfter,
            ItemId = item,
        };

        return exception;
    }

    /// <summary>The kind of a failure.</summary>
    public static StorageErrorKind Classify(GraphError error, TimeSpan? retryAfter, GraphErrorContext context)
    {
        int status = error.Status;
        if (context == GraphErrorContext.UploadSession && status is 404 or 410)
        {
            return StorageErrorKind.SessionExpired;
        }

        if (status == 423 || error.Is("resourceLocked") || error.Is("lockMismatch"))
        {
            return MentionsCheckOut(error) ? StorageErrorKind.CheckedOut : StorageErrorKind.Locked;
        }

        if (status == 412)
        {
            return StorageErrorKind.Conflict;
        }

        if (MentionsCheckOut(error) && status is 400 or 403 or 409)
        {
            return StorageErrorKind.CheckedOut;
        }

        if (error.InnerCode is { } innerCode && ByCode.TryGetValue(innerCode, out StorageErrorKind byInner) && byInner != StorageErrorKind.AccessDenied)
        {
            return byInner;
        }

        if (error.Code is { } code && ByCode.TryGetValue(code, out StorageErrorKind byCode))
        {
            if (byCode == StorageErrorKind.Transient && retryAfter is not null)
            {
                return StorageErrorKind.Throttled;
            }

            return byCode;
        }

        if (status == 400 && error.Message is { } text && text.Contains("name", StringComparison.OrdinalIgnoreCase)
            && (text.Contains("invalid", StringComparison.OrdinalIgnoreCase) || text.Contains("character", StringComparison.OrdinalIgnoreCase)))
        {
            return StorageErrorKind.InvalidName;
        }

        if (status == 409)
        {
            return StorageErrorKind.Conflict;
        }

        if (status == 502)
        {
            return StorageErrorKind.Transient;
        }

        return StorageErrorKindExtensions.FromHttpStatus(status, retryAfter is not null);
    }

    /// <summary>Parses <c>Retry-After</c>: seconds, or a date measured against the answer's own <c>Date</c>.</summary>
    public static TimeSpan? GetRetryAfter(RetryConditionHeaderValue? header, DateTimeOffset? responseDate, TimeProvider clock)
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
            TimeSpan wait = date - (responseDate ?? clock.GetUtcNow());
            return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }

        return null;
    }

    private static bool MentionsCheckOut(GraphError error) =>
        (error.Message is { } message && (message.Contains("checked out", StringComparison.OrdinalIgnoreCase)
            || message.Contains("check out", StringComparison.OrdinalIgnoreCase)
            || message.Contains("checkout", StringComparison.OrdinalIgnoreCase)))
        || (error.Code?.Contains("checkout", StringComparison.OrdinalIgnoreCase) ?? false)
        || (error.InnerCode?.Contains("checkout", StringComparison.OrdinalIgnoreCase) ?? false)
        || (error.InnerCode?.Contains("checkedout", StringComparison.OrdinalIgnoreCase) ?? false);

    private static async Task<byte[]> ReadLimitedAsync(HttpContent content, int limit, CancellationToken cancellationToken)
    {
        Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            using var buffer = new MemoryStream();
            byte[] chunk = new byte[8192];
            while (buffer.Length < limit)
            {
                int read = await stream.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, limit - buffer.Length)), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                buffer.Write(chunk, 0, read);
            }

            return buffer.ToArray();
        }
    }

    private static string? Trim(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        text = text.Trim();
        return text.Length <= GraphConstants.MaxProviderMessageLength ? text : text[..GraphConstants.MaxProviderMessageLength];
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static string? GetString(JsonElement element, string name) =>
        TryGetProperty(element, name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
