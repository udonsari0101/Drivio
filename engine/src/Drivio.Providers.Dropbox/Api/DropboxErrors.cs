using System.Globalization;
using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.Dropbox.Api;

/// <summary>
/// A failed answer of the API, as data: the HTTP status, the chain of union tags of the error document (for
/// example <c>path</c>, <c>conflict</c>, <c>file</c>), the error summary and the service's message.
/// </summary>
/// <param name="Status">The HTTP status.</param>
/// <param name="Route">The route that failed, for example <c>files/move_v2</c>.</param>
/// <param name="Tags">The tags from the outermost union inwards; empty for plain-text answers.</param>
/// <param name="Summary">The <c>error_summary</c> member, or <c>null</c>.</param>
/// <param name="UserMessage">The <c>user_message.text</c> member, or <c>null</c>.</param>
/// <param name="Detail">The <c>error</c> member, or <c>null</c>.</param>
/// <param name="Text">The body of a plain-text answer (HTTP 400 and server failures), trimmed; <c>null</c> for JSON answers.</param>
/// <param name="RetryAfter">The wait the service asked for (header or <c>retry_after</c> member).</param>
internal sealed record DropboxError(
    int Status,
    string Route,
    IReadOnlyList<string> Tags,
    string? Summary,
    string? UserMessage,
    JsonElement? Detail,
    string? Text,
    TimeSpan? RetryAfter)
{
    /// <summary>Whether the tag chain contains <paramref name="tag"/>.</summary>
    public bool Has(string tag)
    {
        foreach (string candidate in Tags)
        {
            if (string.Equals(candidate, tag, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The tags as one code, for example <c>path/conflict/file</c>; <c>http.NNN</c> for answers without tags.</summary>
    public string Code => Tags.Count > 0 ? string.Join('/', Tags) : "http." + Status.ToString(CultureInfo.InvariantCulture);

    /// <summary>Finds the payload of a tag in the error document, for example the <c>incorrect_offset</c> member.</summary>
    public JsonElement? FindPayload(string tag)
    {
        JsonElement? current = Detail;
        while (current is { ValueKind: JsonValueKind.Object } element)
        {
            string? currentTag = DropboxJson.Tag(element);
            if (currentTag is null)
            {
                return null;
            }

            if (string.Equals(currentTag, tag, StringComparison.Ordinal))
            {
                return element.TryGetProperty(tag, out JsonElement payload) ? payload : element;
            }

            current = element.TryGetProperty(currentTag, out JsonElement inner) && inner.ValueKind == JsonValueKind.Object ? inner : null;
        }

        return null;
    }
}

/// <summary>
/// A failure of the API: a <see cref="StorageException"/> of the kind <see cref="DropboxErrors"/> assigned,
/// with the service's error document attached so that a caller can refine the kind for its context.
/// </summary>
internal sealed class DropboxApiException : StorageException
{
    public DropboxApiException(StorageErrorKind kind, string message, DropboxError error, Exception? innerException = null)
        : base(kind, message, innerException)
    {
        Error = error;
    }

    /// <summary>The service's answer.</summary>
    public DropboxError Error { get; }

    /// <summary>The same failure with another kind (the caller knows the context better).</summary>
    public DropboxApiException WithKind(StorageErrorKind kind) => new(kind, Message, Error, this)
    {
        ItemId = ItemId,
        ProviderCode = ProviderCode,
        ProviderMessage = ProviderMessage,
        RetryAfter = RetryAfter,
    };
}

/// <summary>
/// Maps the errors of the HTTP API v2 onto the storage error kinds. The service answers 400 for a malformed
/// request (plain text), 401 for a token problem, 403 for a route the account may not use, 409 for an
/// endpoint-specific error (a union document with <c>error_summary</c>), 422 for a root namespace that is no
/// longer valid, 429 for rate limits, and 5xx for its own trouble.
/// </summary>
internal static class DropboxErrors
{
    /// <summary>Kinds by tag. The innermost tag that is known decides.</summary>
    private static readonly Dictionary<string, StorageErrorKind> KindsByTag = new(StringComparer.Ordinal)
    {
        // Lookup errors.
        ["not_found"] = StorageErrorKind.NotFound,
        ["not_file"] = StorageErrorKind.WrongItemType,
        ["not_folder"] = StorageErrorKind.WrongItemType,
        ["restricted_content"] = StorageErrorKind.ContentUnavailable,
        ["malformed_path"] = StorageErrorKind.InvalidName,
        ["unsupported_content_type"] = StorageErrorKind.NotSupported,
        ["locked"] = StorageErrorKind.Locked,

        // Write errors.
        ["conflict"] = StorageErrorKind.AlreadyExists,
        ["file_ancestor"] = StorageErrorKind.WrongItemType,
        ["no_write_permission"] = StorageErrorKind.AccessDenied,
        ["insufficient_space"] = StorageErrorKind.QuotaExceeded,
        ["disallowed_name"] = StorageErrorKind.InvalidName,
        ["team_folder"] = StorageErrorKind.AccessDenied,
        ["operation_suppressed"] = StorageErrorKind.AccessDenied,
        ["access_restricted"] = StorageErrorKind.AccessDenied,
        ["too_many_write_operations"] = StorageErrorKind.Throttled,

        // Relocation, delete and batch errors.
        ["cant_copy_shared_folder"] = StorageErrorKind.AccessDenied,
        ["cant_nest_shared_folder"] = StorageErrorKind.AccessDenied,
        ["cant_move_folder_into_itself"] = StorageErrorKind.Conflict,
        ["too_many_files"] = StorageErrorKind.TooLarge,
        ["duplicated_or_nested_paths"] = StorageErrorKind.Conflict,
        ["cant_transfer_ownership"] = StorageErrorKind.AccessDenied,
        ["insufficient_quota"] = StorageErrorKind.QuotaExceeded,
        ["internal_error"] = StorageErrorKind.Transient,
        ["cant_move_shared_folder"] = StorageErrorKind.AccessDenied,
        ["cant_move_into_vault"] = StorageErrorKind.AccessDenied,
        ["cant_move_into_family"] = StorageErrorKind.AccessDenied,

        // Upload errors.
        ["payload_too_large"] = StorageErrorKind.TooLarge,
        ["content_hash_mismatch"] = StorageErrorKind.Integrity,
        ["encryption_not_supported"] = StorageErrorKind.NotSupported,
        ["too_large"] = StorageErrorKind.TooLarge,
        ["incorrect_offset"] = StorageErrorKind.Conflict,
        ["closed"] = StorageErrorKind.Conflict,
        ["not_closed"] = StorageErrorKind.Conflict,

        // Listing, revisions, export, download.
        ["reset"] = StorageErrorKind.Conflict,
        ["invalid_revision"] = StorageErrorKind.NotFound,
        ["in_progress"] = StorageErrorKind.Transient,
        ["invalid_before_rev"] = StorageErrorKind.Conflict,
        ["unsupported_file"] = StorageErrorKind.NotSupported,
        ["non_exportable"] = StorageErrorKind.NotSupported,
        ["invalid_export_format"] = StorageErrorKind.NotSupported,
        ["retry_error"] = StorageErrorKind.Transient,

        // Thumbnails.
        ["unsupported_extension"] = StorageErrorKind.NotSupported,
        ["unsupported_image"] = StorageErrorKind.NotSupported,
        ["conversion_error"] = StorageErrorKind.Transient,

        // Shared links.
        ["shared_link_already_exists"] = StorageErrorKind.AlreadyExists,
        ["shared_link_not_found"] = StorageErrorKind.NotFound,
        ["shared_link_malformed"] = StorageErrorKind.NotFound,
        ["shared_link_access_denied"] = StorageErrorKind.AccessDenied,
        ["unsupported_link_type"] = StorageErrorKind.NotSupported,
        ["email_not_verified"] = StorageErrorKind.AccessDenied,
        ["not_authorized"] = StorageErrorKind.AccessDenied,
        ["invalid_settings"] = StorageErrorKind.NotSupported,
        ["access_denied"] = StorageErrorKind.AccessDenied,

        // Authentication (401) and access (403).
        ["expired_access_token"] = StorageErrorKind.AuthenticationRequired,
        ["invalid_access_token"] = StorageErrorKind.AuthenticationRequired,
        ["user_suspended"] = StorageErrorKind.AuthenticationRequired,
        ["invalid_select_user"] = StorageErrorKind.AuthenticationRequired,
        ["invalid_select_admin"] = StorageErrorKind.AuthenticationRequired,
        ["missing_scope"] = StorageErrorKind.AccessDenied,
        ["route_access_denied"] = StorageErrorKind.AccessDenied,
        ["invalid_account_type"] = StorageErrorKind.NotSupported,
        ["paper_access_denied"] = StorageErrorKind.AccessDenied,
        ["team_access_denied"] = StorageErrorKind.AccessDenied,
        ["no_permission"] = StorageErrorKind.AccessDenied,

        // Rate limits (429) and path roots (422).
        ["too_many_requests"] = StorageErrorKind.Throttled,
        ["invalid_root"] = StorageErrorKind.Transient,
    };

    /// <summary>Tags of the upload-session lookup errors, which mean something else in that context.</summary>
    private static readonly Dictionary<string, StorageErrorKind> SessionKinds = new(StringComparer.Ordinal)
    {
        ["not_found"] = StorageErrorKind.SessionExpired,
        ["incorrect_offset"] = StorageErrorKind.Conflict,
        ["closed"] = StorageErrorKind.Conflict,
        ["not_closed"] = StorageErrorKind.Conflict,
        ["too_large"] = StorageErrorKind.TooLarge,
        ["concurrent_session_invalid_offset"] = StorageErrorKind.Conflict,
        ["concurrent_session_invalid_data_size"] = StorageErrorKind.Conflict,
        ["payload_too_large"] = StorageErrorKind.TooLarge,
    };

    /// <summary>Reads a failed answer into a <see cref="DropboxError"/>.</summary>
    /// <param name="status">The HTTP status.</param>
    /// <param name="route">The route.</param>
    /// <param name="body">The body (may be empty).</param>
    /// <param name="isJson">Whether the answer declared a JSON body.</param>
    /// <param name="retryAfter">The <c>Retry-After</c> header, parsed.</param>
    public static DropboxError Read(int status, string route, ReadOnlySpan<byte> body, bool isJson, TimeSpan? retryAfter)
    {
        if (isJson || LooksLikeJson(body))
        {
            try
            {
                JsonElement root = DropboxJson.Parse(body);
                if (root.ValueKind == JsonValueKind.Object)
                {
                    JsonElement? detail = root.TryGetProperty("error", out JsonElement error) ? error : null;
                    var tags = new List<string>();
                    if (detail is { } errorValue)
                    {
                        CollectTags(errorValue, tags);
                    }

                    // The summary spells the whole chain; it wins when the document hides part of it.
                    string? summary = DropboxJson.String(root, "error_summary");
                    if (summary is not null)
                    {
                        List<string> fromSummary = [.. SummaryTags(summary)];
                        if (fromSummary.Count > tags.Count)
                        {
                            tags = fromSummary;
                        }
                    }

                    string? userMessage = DropboxJson.Child(root, "user_message") is { } message ? DropboxJson.String(message, "text") : null;
                    long? bodyRetry = detail is { ValueKind: JsonValueKind.Object } d ? DropboxJson.Int64(d, "retry_after") : null;
                    TimeSpan? wait = retryAfter ?? (bodyRetry is >= 0 ? TimeSpan.FromSeconds(bodyRetry.Value) : null);
                    return new DropboxError(status, route, tags, summary, Trim(userMessage), detail, null, wait);
                }
            }
            catch (JsonException)
            {
                // Not JSON after all: kept as text below.
            }
        }

        string text = System.Text.Encoding.UTF8.GetString(body);
        return new DropboxError(status, route, [], null, null, null, Trim(text), retryAfter);
    }

    /// <summary>
    /// An error union found inside a successful answer (a failed entry of a batch job, a failed job), read as
    /// if the route had answered HTTP 409 with it.
    /// </summary>
    /// <param name="error">The union value.</param>
    /// <param name="route">The route whose job reported it.</param>
    public static DropboxError FromUnion(JsonElement error, string route)
    {
        var tags = new List<string>();
        CollectTags(error, tags);
        return new DropboxError(409, route, tags, null, null, error, null, null);
    }

    /// <summary>Builds the storage failure of an error answer.</summary>
    /// <param name="error">The answer.</param>
    /// <param name="operation">Short description of the request, without paths.</param>
    /// <param name="item">The item concerned, when known.</param>
    public static DropboxApiException ToException(DropboxError error, string operation, ItemId? item = null)
    {
        StorageErrorKind kind = Classify(error);
        string message = string.Create(CultureInfo.InvariantCulture, $"{operation} failed with HTTP {error.Status} ({error.Code}).");
        return new DropboxApiException(kind, message, error)
        {
            ItemId = item,
            ProviderCode = error.Code,
            ProviderMessage = error.UserMessage ?? ProviderText(error),
            RetryAfter = error.RetryAfter is { } wait && wait < TimeSpan.Zero ? TimeSpan.Zero : error.RetryAfter,
        };
    }

    /// <summary>The kind of an error answer.</summary>
    public static StorageErrorKind Classify(DropboxError error)
    {
        if (error.Route.StartsWith("files/upload_session/", StringComparison.Ordinal))
        {
            for (int i = error.Tags.Count - 1; i >= 0; i--)
            {
                if (SessionKinds.TryGetValue(error.Tags[i], out StorageErrorKind sessionKind))
                {
                    return sessionKind;
                }

                if (error.Tags[i] is "path" or "content_hash_mismatch" or "too_many_write_operations")
                {
                    break;
                }
            }
        }

        for (int i = error.Tags.Count - 1; i >= 0; i--)
        {
            if (KindsByTag.TryGetValue(error.Tags[i], out StorageErrorKind kind))
            {
                return kind;
            }
        }

        return error.Status switch
        {
            400 when error.Text is { } text && (text.Contains("did not match pattern", StringComparison.OrdinalIgnoreCase)
                || text.Contains("invalid path", StringComparison.OrdinalIgnoreCase)) => StorageErrorKind.InvalidName,
            400 => StorageErrorKind.Unknown,
            401 => StorageErrorKind.AuthenticationRequired,
            403 => StorageErrorKind.AccessDenied,
            409 => StorageErrorKind.Unknown,
            422 => StorageErrorKind.Transient,
            429 => StorageErrorKind.Throttled,
            502 => StorageErrorKind.Transient,
            _ => StorageErrorKindExtensions.FromHttpStatus(error.Status, error.RetryAfter is not null),
        };
    }

    /// <summary>The union tags of an error document from the outside in: <c>{".tag": "path", "path": {".tag": "not_found"}}</c> gives path, not_found.</summary>
    private static void CollectTags(JsonElement element, List<string> tags)
    {
        JsonElement current = element;
        for (int depth = 0; depth < 8 && current.ValueKind == JsonValueKind.Object; depth++)
        {
            string? tag = DropboxJson.Tag(current);
            if (tag is null)
            {
                // A struct member that holds the union, as in the rate-limit answer {"reason": {".tag": ...}}.
                if (current.TryGetProperty("reason", out JsonElement reason) && reason.ValueKind == JsonValueKind.Object)
                {
                    current = reason;
                    continue;
                }

                return;
            }

            tags.Add(tag);
            if (current.TryGetProperty(tag, out JsonElement inner) && inner.ValueKind == JsonValueKind.Object)
            {
                current = inner;
            }
            else if (current.TryGetProperty("reason", out JsonElement reason) && reason.ValueKind == JsonValueKind.Object)
            {
                // A struct payload that carries the union of the cause, as UploadWriteFailed does.
                current = reason;
            }
            else
            {
                return;
            }
        }
    }

    /// <summary>The tags of an <c>error_summary</c> such as <c>path/not_found/...</c>.</summary>
    private static IEnumerable<string> SummaryTags(string summary)
    {
        foreach (string part in summary.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_') && !part.All(char.IsAsciiDigit))
            {
                yield return part;
            }
            else
            {
                yield break;
            }
        }
    }

    private static string? ProviderText(DropboxError error)
    {
        if (error.Summary is { } summary)
        {
            return Trim(summary);
        }

        return error.Text;
    }

    private static bool LooksLikeJson(ReadOnlySpan<byte> body)
    {
        foreach (byte b in body)
        {
            if (b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            {
                continue;
            }

            return b == (byte)'{';
        }

        return false;
    }

    private static string? Trim(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        string value = text.Trim();
        return value.Length <= DropboxConstants.MaxProviderTextLength ? value : value[..DropboxConstants.MaxProviderTextLength];
    }
}
