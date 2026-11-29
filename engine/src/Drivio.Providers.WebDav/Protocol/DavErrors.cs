using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Drivio.Core.Storage;

namespace Drivio.Providers.WebDav.Protocol;

/// <summary>What a request was for; the same status means different things for different requests.</summary>
internal enum DavOperation
{
    Connect,
    Stat,
    List,
    Read,
    Upload,
    CreateFolder,
    Move,
    Copy,
    Delete,
    SetTimes,
    Space,
    Lock,
    RefreshLock,
    Unlock,
    UploadBegin,
    UploadPart,
    UploadQuery,
    UploadComplete,
    UploadAbort,
}

/// <summary>What an error body said: the server's exception class, message and DAV precondition.</summary>
internal readonly record struct DavErrorBody(string? Exception, string? Message, string? Condition)
{
    public static DavErrorBody None => default;
}

/// <summary>
/// Maps WebDAV failures to <see cref="StorageException"/>s: the shared HTTP table
/// (<see cref="StorageErrorKindExtensions.FromHttpStatus"/>) refined by what each status means for the
/// request at hand (RFC 4918) and by the error bodies of the common servers.
/// </summary>
internal static class DavErrors
{
    private const int MaxBodyBytes = 8 * 1024;
    private const int MaxMessageLength = 300;

    /// <summary>Reads the beginning of an error body and extracts what it says. Never throws for a malformed body.</summary>
    public static async Task<DavErrorBody> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content is null)
        {
            return DavErrorBody.None;
        }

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
            // The body is a courtesy; the status carries the meaning.
            return DavErrorBody.None;
        }

        if (total == 0)
        {
            return DavErrorBody.None;
        }

        string text = Encoding.UTF8.GetString(buffer, 0, total);
        return Parse(text);
    }

    /// <summary>Extracts exception, message and precondition from an error body (XML or plain text).</summary>
    public static DavErrorBody Parse(string text)
    {
        string trimmed = text.TrimStart();
        if (trimmed.StartsWith('<'))
        {
            try
            {
                XElement root = XElement.Parse(trimmed, LoadOptions.None);
                if (root.Name == DavNames.Error)
                {
                    string? exception = root.Element(DavNames.SabreException)?.Value.Trim();
                    string? message = root.Element(DavNames.SabreMessage)?.Value.Trim();
                    string? condition = root.Elements().FirstOrDefault(e => e.Name.Namespace == DavNames.Dav)?.Name.LocalName;
                    return new DavErrorBody(exception, Clip(message), condition);
                }

                // An HTML error page: its title is the most useful line.
                string? title = root.Descendants().FirstOrDefault(e => e.Name.LocalName.Equals("title", StringComparison.OrdinalIgnoreCase))?.Value;
                return new DavErrorBody(null, Clip(title), null);
            }
            catch (XmlException)
            {
                return new DavErrorBody(null, null, null);
            }
        }

        string firstLine = trimmed.Split('\n', 2)[0].Trim();
        return new DavErrorBody(null, Clip(firstLine), null);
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

    /// <summary>Builds the failure for an unsuccessful status.</summary>
    /// <param name="status">The HTTP status.</param>
    /// <param name="operation">What the request was for.</param>
    /// <param name="method">The method, for the diagnostic message (no path, no query).</param>
    /// <param name="body">What the error body said.</param>
    /// <param name="retryAfter">The parsed <c>Retry-After</c>.</param>
    /// <param name="item">The item concerned.</param>
    public static StorageException Create(int status, DavOperation operation, string method, DavErrorBody body, TimeSpan? retryAfter, ItemId? item)
    {
        StorageErrorKind kind = Classify(status, operation, body, retryAfter is not null);
        var exception = new StorageException(kind, string.Create(CultureInfo.InvariantCulture, $"{method} failed with HTTP {status}."))
        {
            ProviderCode = status.ToString(CultureInfo.InvariantCulture),
            ProviderMessage = body.Message,
            RetryAfter = retryAfter,
            ItemId = item,
            SettingKey = kind == StorageErrorKind.InvalidConfiguration ? Core.Providers.FieldKeys.Path : null,
        };
        return exception;
    }

    private static StorageErrorKind Classify(int status, DavOperation operation, DavErrorBody body, bool hasRetryAfter)
    {
        if (ClassifyByServerException(body) is { } byException)
        {
            return byException;
        }

        bool sessionStep = operation is DavOperation.UploadPart or DavOperation.UploadQuery or DavOperation.UploadComplete;
        switch (status)
        {
            case 400:
                return operation switch
                {
                    DavOperation.Connect => StorageErrorKind.InvalidConfiguration,
                    DavOperation.Upload or DavOperation.CreateFolder or DavOperation.Move or DavOperation.Copy when MentionsName(body) => StorageErrorKind.InvalidName,
                    DavOperation.Upload or DavOperation.UploadComplete when MentionsIntegrity(body) => StorageErrorKind.Integrity,
                    DavOperation.UploadComplete => StorageErrorKind.Integrity,
                    _ => StorageErrorKind.NotFound,
                };
            case 403 when MentionsName(body) && operation is DavOperation.Upload or DavOperation.CreateFolder or DavOperation.Move or DavOperation.Copy or DavOperation.UploadBegin or DavOperation.UploadComplete:
                return StorageErrorKind.InvalidName;
            case 404 or 410 when sessionStep:
                return StorageErrorKind.SessionExpired;
            case 405:
                return operation switch
                {
                    DavOperation.CreateFolder => StorageErrorKind.AlreadyExists,
                    DavOperation.Read => StorageErrorKind.WrongItemType,
                    DavOperation.Upload or DavOperation.Delete or DavOperation.Move or DavOperation.Copy => StorageErrorKind.AccessDenied,
                    _ => StorageErrorKind.NotSupported,
                };
            case 409:
                return operation switch
                {
                    DavOperation.Upload or DavOperation.CreateFolder or DavOperation.Move or DavOperation.Copy
                        or DavOperation.UploadBegin or DavOperation.UploadComplete or DavOperation.Lock => StorageErrorKind.NotFound,
                    _ => StorageErrorKind.Conflict,
                };
            case 411:
                return StorageErrorKind.NotSupported;
            case 412:
                return operation switch
                {
                    DavOperation.Move or DavOperation.Copy or DavOperation.UploadComplete => StorageErrorKind.AlreadyExists,
                    DavOperation.Lock => StorageErrorKind.NotFound,
                    _ => StorageErrorKind.Conflict,
                };
            case 414:
                return StorageErrorKind.InvalidName;
            case 415:
                return StorageErrorKind.NotSupported;
            case 423 or 424:
                return StorageErrorKind.Locked;
            case 502:
                return StorageErrorKind.Transient;
            default:
                return StorageErrorKindExtensions.FromHttpStatus(status, hasRetryAfter);
        }
    }

    private static StorageErrorKind? ClassifyByServerException(DavErrorBody body)
    {
        string? exception = body.Exception;
        if (string.IsNullOrEmpty(exception))
        {
            return body.Condition switch
            {
                "lock-token-submitted" or "no-conflicting-lock" => StorageErrorKind.Locked,
                _ => null,
            };
        }

        if (exception.EndsWith("\\Locked", StringComparison.Ordinal) || exception.EndsWith("FileLocked", StringComparison.Ordinal)
            || exception.EndsWith("ConflictingLock", StringComparison.Ordinal))
        {
            return StorageErrorKind.Locked;
        }

        if (exception.EndsWith("InsufficientStorage", StringComparison.Ordinal))
        {
            return StorageErrorKind.QuotaExceeded;
        }

        if (exception.EndsWith("EntityTooLarge", StringComparison.Ordinal))
        {
            return StorageErrorKind.TooLarge;
        }

        if (exception.EndsWith("InvalidPath", StringComparison.Ordinal))
        {
            return StorageErrorKind.InvalidName;
        }

        if (exception.EndsWith("BadRequest", StringComparison.Ordinal) && MentionsIntegrity(body))
        {
            return StorageErrorKind.Integrity;
        }

        return null;
    }

    private static bool MentionsName(DavErrorBody body) =>
        body.Message is { } message
        && (message.Contains("name", StringComparison.OrdinalIgnoreCase) || message.Contains("character", StringComparison.OrdinalIgnoreCase));

    private static bool MentionsIntegrity(DavErrorBody body) =>
        body.Message is { } message
        && (message.Contains("checksum", StringComparison.OrdinalIgnoreCase)
            || message.Contains("sum up", StringComparison.OrdinalIgnoreCase)
            || message.Contains("size", StringComparison.OrdinalIgnoreCase)
            || message.Contains("length", StringComparison.OrdinalIgnoreCase));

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
