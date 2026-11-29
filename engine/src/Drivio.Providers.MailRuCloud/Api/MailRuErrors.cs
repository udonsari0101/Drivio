using System.Globalization;
using System.Net;
using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.MailRuCloud.Api;

/// <summary>The error a failed API answer carried: the field it concerns and the service's error code.</summary>
/// <param name="Status">The HTTP status of the answer.</param>
/// <param name="Field">The request field the error is about (<c>home</c>, <c>hash</c>, <c>name</c>, ...); <c>null</c> when the answer names none.</param>
/// <param name="Code">The service's error code (<c>exists</c>, <c>not_exists</c>, <c>overquota</c>, a session word such as <c>user</c>, ...); <c>null</c> when the answer has none.</param>
internal readonly record struct MailRuError(int Status, string? Field, string? Code)
{
    /// <summary>
    /// Whether the answer says that the session itself is not accepted (as opposed to the request): a 401, or a
    /// 403 whose body is one of the session words the web API answers with - <c>user</c> (no signed-in user),
    /// <c>token</c> (the CSRF token is stale), <c>nosdc</c> (the cloud host's session cookie is missing).
    /// </summary>
    /// <remarks>Inferred from the web client's behaviour; there is no published list. Any other 403 is "access denied".</remarks>
    public bool IsSessionRejected =>
        Status == 401
        || (Status == 403 && Field is null && Code is "user" or "token" or "nosdc" or "auth" or "csrf");

    /// <summary>Whether the error is about an unknown content digest (an add by digest for content the service does not have).</summary>
    public bool IsUnknownHash => string.Equals(Field, "hash", StringComparison.Ordinal);

    /// <summary>The code for diagnostics: <c>status</c>, <c>status:code</c> or <c>status:field.code</c>.</summary>
    public string ProviderCode => Code is null
        ? Status.ToString(CultureInfo.InvariantCulture)
        : Field is null
            ? string.Create(CultureInfo.InvariantCulture, $"{Status}:{Code}")
            : string.Create(CultureInfo.InvariantCulture, $"{Status}:{Field}.{Code}");
}

/// <summary>
/// Turns failed answers of the Mail.ru Cloud API and content servers into <see cref="StorageException"/>s.
/// </summary>
/// <remarks>
/// <para>
/// A failed API answer carries the HTTP status and, in the envelope's <c>body</c>, either a word (<c>"user"</c>,
/// <c>"token"</c>, <c>"nosdc"</c>, ...) or an object naming the request field at fault with its error code, for
/// example <c>{"home":{"error":"exists","value":"/a"}}</c> (shape confirmed by the rclone client's
/// <c>FileErrorResponse</c>). The service publishes no list of error codes; the table below is inferred from the
/// codes its web client is seen to receive, and every code outside the table falls back to the shared HTTP
/// status table (<see cref="StorageErrorKindExtensions.FromHttpStatus"/>) with the code kept in
/// <see cref="StorageException.ProviderCode"/>, so an unknown answer is never silently treated as success.
/// </para>
/// <list type="table">
/// <item><term>exists</term><description><see cref="StorageErrorKind.AlreadyExists"/></description></item>
/// <item><term>not_exists</term><description><see cref="StorageErrorKind.NotFound"/></description></item>
/// <item><term>invalid, name_length_exceeded, name_too_long, invalid_name</term><description><see cref="StorageErrorKind.InvalidName"/> (for a name or path field)</description></item>
/// <item><term>readonly, read_only, not_allowed</term><description><see cref="StorageErrorKind.AccessDenied"/></description></item>
/// <item><term>overquota, quota_exceeded, and HTTP 507</term><description><see cref="StorageErrorKind.QuotaExceeded"/></description></item>
/// <item><term>trees_conflict, unprocessable_entry, copy_to_self, move_to_self</term><description><see cref="StorageErrorKind.Conflict"/></description></item>
/// <item><term>virus_scan_fail, virus, blocked</term><description><see cref="StorageErrorKind.ContentUnavailable"/></description></item>
/// <item><term>file_too_big, too_big, size_limit</term><description><see cref="StorageErrorKind.TooLarge"/></description></item>
/// <item><term>user, token, nosdc, auth, csrf (401 / 403)</term><description><see cref="StorageErrorKind.AuthenticationRequired"/> after the provider's one re-sign-in failed</description></item>
/// <item><term>HTTP 502</term><description><see cref="StorageErrorKind.Transient"/> (the shared table would say access denied)</description></item>
/// </list>
/// </remarks>
internal static class MailRuErrors
{
    /// <summary>Reads the error of a failed answer (the body is read; the response is not disposed).</summary>
    public static async Task<MailRuError> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        int status = (int)response.StatusCode;
        byte[] body;
        try
        {
            body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or StorageException && !cancellationToken.IsCancellationRequested)
        {
            // The status alone has to do.
            return new MailRuError(status, null, null);
        }

        return Parse(status, body);
    }

    /// <summary>Reads the error of a failed answer from its body.</summary>
    public static MailRuError Parse(int status, ReadOnlySpan<byte> body)
    {
        if (body.IsEmpty)
        {
            return new MailRuError(status, null, null);
        }

        try
        {
            var reader = new Utf8JsonReader(body);
            using JsonDocument document = JsonDocument.ParseValue(ref reader);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new MailRuError(status, null, null);
            }

            if (root.TryGetProperty("body", out JsonElement detail))
            {
                if (detail.ValueKind == JsonValueKind.String)
                {
                    return new MailRuError(status, null, Clip(detail.GetString()));
                }

                if (detail.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty property in detail.EnumerateObject())
                    {
                        if (property.Value.ValueKind == JsonValueKind.Object
                            && property.Value.TryGetProperty("error", out JsonElement code)
                            && code.ValueKind == JsonValueKind.String)
                        {
                            return new MailRuError(status, Clip(property.Name), Clip(code.GetString()));
                        }
                    }

                    if (detail.TryGetProperty("error", out JsonElement direct) && direct.ValueKind == JsonValueKind.String)
                    {
                        return new MailRuError(status, null, Clip(direct.GetString()));
                    }
                }
            }

            if (root.TryGetProperty("error", out JsonElement error) && error.ValueKind == JsonValueKind.String)
            {
                return new MailRuError(status, null, Clip(error.GetString()));
            }
        }
        catch (JsonException)
        {
            // Not a JSON answer (a gateway page): the status alone has to do.
        }

        return new MailRuError(status, null, null);
    }

    /// <summary>The failure an error stands for.</summary>
    /// <param name="error">The error.</param>
    /// <param name="operation">Short description of the request, without paths or secrets, for example "file/add".</param>
    /// <param name="item">The item concerned, when known.</param>
    /// <param name="retryAfter">The parsed <c>Retry-After</c>, when present.</param>
    public static StorageException ToException(MailRuError error, string operation, ItemId? item, TimeSpan? retryAfter = null)
    {
        StorageErrorKind kind = Classify(error, retryAfter is not null);
        string message = error.Code is null
            ? string.Create(CultureInfo.InvariantCulture, $"Mail.ru Cloud {operation} failed with HTTP {error.Status}.")
            : string.Create(CultureInfo.InvariantCulture, $"Mail.ru Cloud {operation} failed with HTTP {error.Status} ({error.Field ?? "request"}: {error.Code}).");
        return new StorageException(kind, message)
        {
            ProviderCode = error.ProviderCode,
            ProviderMessage = error.Code,
            ItemId = item,
            RetryAfter = retryAfter is { } delay && delay < TimeSpan.Zero ? TimeSpan.Zero : retryAfter,
        };
    }

    /// <summary>Reads a failed answer and returns the failure it stands for.</summary>
    public static async Task<StorageException> FromResponseAsync(HttpResponseMessage response, string operation, ItemId? item, TimeProvider clock, CancellationToken cancellationToken)
    {
        MailRuError error = await ReadAsync(response, cancellationToken).ConfigureAwait(false);
        return ToException(error, operation, item, RetryAfter(response, clock));
    }

    /// <summary>The kind an error maps to.</summary>
    public static StorageErrorKind Classify(MailRuError error, bool hasRetryAfter = false)
    {
        if (error.Status == 507)
        {
            return StorageErrorKind.QuotaExceeded;
        }

        if (error.IsSessionRejected)
        {
            return StorageErrorKind.AuthenticationRequired;
        }

        switch (error.Code)
        {
            case "exists":
                return StorageErrorKind.AlreadyExists;
            case "not_exists":
                return StorageErrorKind.NotFound;
            case "invalid" or "name_length_exceeded" or "name_too_long" or "invalid_name"
                when error.Field is null or "home" or "name" or "folder":
                return StorageErrorKind.InvalidName;
            case "readonly" or "read_only" or "not_allowed":
                return StorageErrorKind.AccessDenied;
            case "overquota" or "quota_exceeded":
                return StorageErrorKind.QuotaExceeded;
            case "trees_conflict" or "unprocessable_entry" or "copy_to_self" or "move_to_self":
                return StorageErrorKind.Conflict;
            case "virus_scan_fail" or "virus" or "blocked":
                return StorageErrorKind.ContentUnavailable;
            case "file_too_big" or "too_big" or "size_limit":
                return StorageErrorKind.TooLarge;
        }

        return error.Status switch
        {
            502 => StorageErrorKind.Transient,
            _ => StorageErrorKindExtensions.FromHttpStatus(error.Status, hasRetryAfter),
        };
    }

    /// <summary>The <c>Retry-After</c> of an answer as a delay; <c>null</c> without one.</summary>
    public static TimeSpan? RetryAfter(HttpResponseMessage response, TimeProvider clock)
    {
        if (response.Headers.RetryAfter is not { } header)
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

    /// <summary>Turns a transport failure into a storage failure (a pipeline failure is passed on unchanged).</summary>
    public static StorageException MapTransport(Exception exception, string operation)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is StorageException storage)
            {
                return storage;
            }
        }

        if (exception is HttpRequestException { StatusCode: HttpStatusCode.ProxyAuthenticationRequired })
        {
            return new StorageException(StorageErrorKind.ProxyAuthenticationRequired, $"{operation} failed: the proxy asks for credentials.", exception) { ProviderCode = "407" };
        }

        return exception is OperationCanceledException
            ? StorageException.Timeout(operation, exception)
            : StorageException.From(exception, operation);
    }

    private static string? Clip(string? text) => text is { Length: > 120 } ? text[..120] : text;
}
