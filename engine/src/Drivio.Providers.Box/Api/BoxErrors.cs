using System.Globalization;
using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.Box.Api;

/// <summary>One item named in the <c>context_info.conflicts</c> of a name conflict.</summary>
/// <param name="Type">The item's type.</param>
/// <param name="Id">The service's id.</param>
/// <param name="Name">The item's name, when given.</param>
/// <param name="Etag">The item's entity tag, when given.</param>
internal sealed record BoxConflict(BoxItemType Type, string Id, string? Name, string? Etag)
{
    /// <summary>The item's handle.</summary>
    public ItemId ItemId => BoxIds.ToItemId(Type, Id);
}

/// <summary>A failed answer of the service: its status, error code and text, and the wait it asked for.</summary>
internal sealed record BoxError
{
    /// <summary>The HTTP status.</summary>
    public required int Status { get; init; }

    /// <summary>The service's error code (<c>item_name_in_use</c>, <c>access_denied_item_locked</c>, ...); <c>null</c> when the body had none.</summary>
    public string? Code { get; init; }

    /// <summary>The service's message, trimmed; <c>null</c> when none.</summary>
    public string? Message { get; init; }

    /// <summary>The service's request id, for support; not interpreted.</summary>
    public string? RequestId { get; init; }

    /// <summary>The <c>Retry-After</c> wait, when the answer named one.</summary>
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>The items a name conflict names; empty for other failures.</summary>
    public IReadOnlyList<BoxConflict> Conflicts { get; init; } = [];

    /// <summary>Whether the code is one of <paramref name="codes"/>.</summary>
    public bool Is(params string[] codes)
    {
        foreach (string code in codes)
        {
            if (string.Equals(Code, code, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether this is a name conflict.</summary>
    public bool IsNameConflict => Status == 409 && (Code is null || Is(BoxErrorCodes.ItemNameInUse, BoxErrorCodes.Conflict));
}

/// <summary>The error codes of the Content API the provider tells apart.</summary>
internal static class BoxErrorCodes
{
    public const string BadDigest = "bad_digest";
    public const string BadRequest = "bad_request";
    public const string CyclicalFolderStructure = "cyclical_folder_structure";
    public const string FolderNotEmpty = "folder_not_empty";
    public const string InvalidUploadSessionId = "invalid_upload_session_id";
    public const string ItemNameInvalid = "item_name_invalid";
    public const string ItemNameTooLong = "item_name_too_long";
    public const string FileSizeTooSmall = "file_size_too_small";
    public const string RequestedPageOutOfRange = "requested_page_out_of_range";
    public const string RequestedPreviewUnavailable = "requested_preview_unavailable";
    public const string PasswordResetRequired = "password_reset_required";
    public const string TermsOfServiceRequired = "terms_of_service_required";
    public const string Unauthorized = "unauthorized";
    public const string InvalidToken = "invalid_token";
    public const string AccessDeniedInsufficientPermissions = "access_denied_insufficient_permissions";
    public const string AccessDeniedItemLocked = "access_denied_item_locked";
    public const string FileSizeLimitExceeded = "file_size_limit_exceeded";
    public const string ForbiddenByPolicy = "forbidden_by_policy";
    public const string StorageLimitExceeded = "storage_limit_exceeded";
    public const string UserEmailConfirmationRequired = "user_email_confirmation_required";
    public const string InsufficientScope = "insufficient_scope";
    public const string NotFound = "not_found";
    public const string NotTrashed = "not_trashed";
    public const string PreviewCannotBeGenerated = "preview_cannot_be_generated";
    public const string Trashed = "trashed";
    public const string Conflict = "conflict";
    public const string ItemNameInUse = "item_name_in_use";
    public const string NameTemporarilyReserved = "name_temporarily_reserved";
    public const string OperationBlockedTemporary = "operation_blocked_temporary";
    public const string SessionExpired = "session_expired";
    public const string UploadFailed = "upload_failed";
    public const string PreconditionFailed = "precondition_failed";
    public const string SyncStatePreconditionFailed = "sync_state_precondition_failed";
    public const string RateLimitExceeded = "rate_limit_exceeded";
}

/// <summary>Maps failed answers of the Content API onto the storage error taxonomy.</summary>
/// <remarks>
/// The table follows the service's published list of status and error codes. Codes that tell more than the
/// status (a lock, a full account, a name conflict, a folder that is not empty) decide first; everything
/// else follows the shared HTTP table of <see cref="StorageErrorKindExtensions.FromHttpStatus"/>, with a 400
/// without a known code reported as <see cref="StorageErrorKind.Unknown"/>. Call sites that give a code a
/// narrower meaning (a 404 during a delete, a range beyond the end) look at the <see cref="BoxError"/> before
/// mapping.
/// </remarks>
internal static class BoxErrors
{
    /// <summary>The storage error kind of a failed answer.</summary>
    public static StorageErrorKind KindOf(BoxError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        switch (error.Code)
        {
            case BoxErrorCodes.BadDigest:
                return StorageErrorKind.Integrity;
            case BoxErrorCodes.ItemNameInvalid or BoxErrorCodes.ItemNameTooLong:
                return StorageErrorKind.InvalidName;
            case BoxErrorCodes.FolderNotEmpty:
                return StorageErrorKind.NotEmpty;
            case BoxErrorCodes.CyclicalFolderStructure:
                return StorageErrorKind.Conflict;
            case BoxErrorCodes.InvalidUploadSessionId or BoxErrorCodes.SessionExpired or BoxErrorCodes.UploadFailed:
                return StorageErrorKind.SessionExpired;
            case BoxErrorCodes.Unauthorized or BoxErrorCodes.InvalidToken:
            case BoxErrorCodes.PasswordResetRequired or BoxErrorCodes.TermsOfServiceRequired or BoxErrorCodes.UserEmailConfirmationRequired:
                return StorageErrorKind.AuthenticationRequired;
            case BoxErrorCodes.AccessDeniedItemLocked:
                return StorageErrorKind.Locked;
            case BoxErrorCodes.FileSizeLimitExceeded:
                return StorageErrorKind.TooLarge;
            case BoxErrorCodes.StorageLimitExceeded:
                return StorageErrorKind.QuotaExceeded;
            case BoxErrorCodes.AccessDeniedInsufficientPermissions or BoxErrorCodes.ForbiddenByPolicy or BoxErrorCodes.InsufficientScope:
                return StorageErrorKind.AccessDenied;
            case BoxErrorCodes.NotFound or BoxErrorCodes.Trashed or BoxErrorCodes.NotTrashed:
                return StorageErrorKind.NotFound;
            case BoxErrorCodes.ItemNameInUse:
                return StorageErrorKind.AlreadyExists;
            case BoxErrorCodes.Conflict when error.Status == 409:
                return StorageErrorKind.AlreadyExists;
            case BoxErrorCodes.NameTemporarilyReserved or BoxErrorCodes.OperationBlockedTemporary:
                return StorageErrorKind.Transient;
            case BoxErrorCodes.PreconditionFailed or BoxErrorCodes.SyncStatePreconditionFailed:
                return StorageErrorKind.Conflict;
            case BoxErrorCodes.RateLimitExceeded:
                return StorageErrorKind.Throttled;
        }

        return error.Status switch
        {
            409 => StorageErrorKind.AlreadyExists,
            410 => StorageErrorKind.NotFound,
            411 => StorageErrorKind.Unknown,
            502 => StorageErrorKind.Transient,
            _ => StorageErrorKindExtensions.FromHttpStatus(error.Status, error.RetryAfter is not null),
        };
    }

    /// <summary>The exception for a failed answer.</summary>
    /// <param name="error">The failure.</param>
    /// <param name="operation">What was being done, for the message; no path, no query.</param>
    /// <param name="item">The item concerned, when known.</param>
    /// <param name="kind">A kind the call site decided on instead of the table.</param>
    public static StorageException ToException(BoxError error, string operation, ItemId? item = null, StorageErrorKind? kind = null)
    {
        ArgumentNullException.ThrowIfNull(error);
        StorageErrorKind resolved = kind ?? KindOf(error);
        string code = error.Code ?? error.Status.ToString(CultureInfo.InvariantCulture);
        string message = string.Create(
            CultureInfo.InvariantCulture,
            $"{operation} failed with HTTP {error.Status} ({code}).");
        return new StorageException(resolved, message)
        {
            ProviderCode = code,
            ProviderMessage = error.Message,
            RetryAfter = error.RetryAfter is { } wait && wait < TimeSpan.Zero ? TimeSpan.Zero : error.RetryAfter,
            ItemId = item,
        };
    }

    /// <summary>Reads the error body of a failed answer. Never throws for a malformed body.</summary>
    /// <param name="response">The failed answer; its content is read.</param>
    /// <param name="clock">The clock for a <c>Retry-After</c> date.</param>
    /// <param name="cancellationToken">Cancels reading.</param>
    public static async Task<BoxError> ReadAsync(HttpResponseMessage response, TimeProvider clock, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        int status = (int)response.StatusCode;
        TimeSpan? retryAfter = RetryAfterOf(response, clock);
        BoxErrorBody? body = null;
        try
        {
            byte[] bytes = await ReadLimitedAsync(response.Content, BoxConstants.MaxErrorBodyBytes, cancellationToken).ConfigureAwait(false);
            if (bytes.Length > 0)
            {
                body = JsonSerializer.Deserialize(bytes, BoxJsonContext.Default.BoxErrorBody);
            }
        }
        catch (JsonException)
        {
            // Not the service's error document (a proxy page, an empty answer): the status decides alone.
        }
        catch (IOException)
        {
            // The body broke off; the status decides alone.
        }
        catch (StorageException exception) when (exception.Kind is StorageErrorKind.Timeout or StorageErrorKind.Offline)
        {
            // The body could not be read in time; the status decides alone.
        }

        return new BoxError
        {
            Status = status,
            Code = string.IsNullOrWhiteSpace(body?.Code) ? null : body.Code.Trim(),
            Message = Trim(body?.Message),
            RequestId = body?.RequestId,
            RetryAfter = retryAfter,
            Conflicts = body is null ? [] : ParseConflicts(body.ContextInfo),
        };
    }

    /// <summary>The <c>Retry-After</c> wait of an answer, in seconds or as a date; <c>null</c> without one.</summary>
    public static TimeSpan? RetryAfterOf(HttpResponseMessage response, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(response);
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

    /// <summary>
    /// Reads the items of <c>context_info.conflicts</c>. The documentation shows an array; some answers carry
    /// a single object. Entries that are not files, folders or web links are skipped.
    /// </summary>
    internal static IReadOnlyList<BoxConflict> ParseConflicts(JsonElement contextInfo)
    {
        if (contextInfo.ValueKind != JsonValueKind.Object || !contextInfo.TryGetProperty("conflicts", out JsonElement conflicts))
        {
            return [];
        }

        var result = new List<BoxConflict>();
        if (conflicts.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement entry in conflicts.EnumerateArray())
            {
                AddConflict(entry, result);
            }
        }
        else
        {
            AddConflict(conflicts, result);
        }

        return result;
    }

    private static void AddConflict(JsonElement entry, List<BoxConflict> result)
    {
        if (entry.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        string? type = GetString(entry, "type");
        string? id = GetString(entry, "id");
        if (BoxIds.ParseType(type) is { } parsed && !string.IsNullOrEmpty(id))
        {
            result.Add(new BoxConflict(parsed, id, GetString(entry, "name"), GetString(entry, "etag")));
        }
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                _ => null,
            }
            : null;

    private static string? Trim(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        string trimmed = message.Trim();
        return trimmed.Length <= BoxConstants.MaxProviderMessageLength ? trimmed : trimmed[..BoxConstants.MaxProviderMessageLength];
    }

    private static async Task<byte[]> ReadLimitedAsync(HttpContent content, int limit, CancellationToken cancellationToken)
    {
        Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            using var buffer = new MemoryStream();
            byte[] chunk = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
            {
                int take = Math.Min(read, limit - (int)buffer.Length);
                buffer.Write(chunk, 0, take);
                if (buffer.Length >= limit)
                {
                    break;
                }
            }

            return buffer.ToArray();
        }
    }
}
