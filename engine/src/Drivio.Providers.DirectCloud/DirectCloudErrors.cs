using System.Globalization;
using System.Text.Json;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.DirectCloud;

/// <summary>What a call does, so that a failure gets the meaning it has for that call.</summary>
internal enum DirectCloudCallKind
{
    /// <summary>Reads details or a listing: an invalid input names something that does not exist.</summary>
    Lookup = 0,

    /// <summary>Gives an item a name (create, rename, upload): an invalid input is an unusable name.</summary>
    Name = 1,

    /// <summary>Changes an item without naming it (delete, move, download address, link).</summary>
    Change = 2,

    /// <summary>The token request: failures are about the drive's sign-in settings.</summary>
    SignIn = 3,
}

/// <summary>
/// Maps the service's failure answers onto the storage error taxonomy. The service answers HTTP 200 with
/// <c>success: false</c>, an English text in <c>all</c> (the provider asks for English with <c>lang=eng</c>)
/// and a <c>result_code</c> - <c>00</c> for system errors, <c>01</c> for authentication errors, and for some
/// calls <c>4001</c> (no authority), <c>4002</c> (size or count limit) and <c>4009</c> (name taken). The
/// token request answers <c>{"success": false, "result": ..., "message": "No Account."}</c> instead.
/// </summary>
/// <remarks>
/// Every text of the reference's error examples has an entry. Not documented, and therefore recognised by
/// wording only: the failures of a full quota ("capacity", "quota", "storage space"), of the contract's
/// monthly request limit ("too many requests", "request limit"), and of the contract's largest upload.
/// </remarks>
internal static class DirectCloudErrors
{
    /// <summary>Whether an answer is a success.</summary>
    public static bool IsSuccess(JsonElement root) => DirectCloudJson.GetBoolean(root, "success") == true;

    /// <summary>The service's message of a failure answer: <c>all</c>, or <c>message</c> (text or object), or a text <c>result</c>.</summary>
    public static string? MessageOf(JsonElement root)
    {
        if (DirectCloudJson.GetString(root, "all") is { Length: > 0 } all)
        {
            return all;
        }

        if (DirectCloudJson.Get(root, "message") is { } message)
        {
            if (message.ValueKind == JsonValueKind.String && message.GetString() is { Length: > 0 } text)
            {
                return text;
            }

            if (message.ValueKind == JsonValueKind.Object && DirectCloudJson.GetString(message, "message") is { Length: > 0 } nested)
            {
                return nested;
            }
        }

        return DirectCloudJson.Get(root, "result") is { ValueKind: JsonValueKind.String } result && result.GetString() is { Length: > 0 } resultText
            ? resultText
            : null;
    }

    /// <summary>The code of a failure answer: <c>result_code</c>, else <c>code</c>.</summary>
    public static string? CodeOf(JsonElement root) =>
        DirectCloudJson.GetString(root, "result_code") ?? DirectCloudJson.GetString(root, "code");

    /// <summary>
    /// Whether a failure says that the access token is no longer accepted (expired, revoked by a sign-in
    /// elsewhere, or unknown): result code <c>01</c> or one of the documented session texts.
    /// </summary>
    public static bool IsSessionFailure(string? message, string? code)
    {
        if (string.Equals(code, "01", StringComparison.Ordinal))
        {
            return true;
        }

        string text = Normalize(message);
        return text.Contains("session is timeout", StringComparison.Ordinal)
            || text.Contains("please login again", StringComparison.Ordinal)
            || text.Contains("logged out due to another login", StringComparison.Ordinal)
            || text is "no account" or "invalid login information";
    }

    /// <summary>The kind of a failure, and for sign-in settings the field to blame.</summary>
    public static StorageErrorKind Classify(string? message, string? code, DirectCloudCallKind call, out string? settingKey)
    {
        settingKey = null;
        string text = Normalize(message);

        if (call == DirectCloudCallKind.SignIn)
        {
            if (text is "no account" or "invalid login information" || IsSessionFailure(message, code))
            {
                return StorageErrorKind.AuthenticationRequired;
            }

            if (text.Contains("do not have permission", StringComparison.Ordinal) || text.Contains("no authority", StringComparison.Ordinal))
            {
                // The service and service key pair does not allow issuing tokens: a form error on the key.
                settingKey = FieldKeys.DirectCloudServiceKey;
                return StorageErrorKind.InvalidConfiguration;
            }

            if (text.Contains("input value is invalid", StringComparison.Ordinal) || text.Contains("may only contain", StringComparison.Ordinal))
            {
                settingKey = FieldKeys.DirectCloudCompany;
                return StorageErrorKind.InvalidConfiguration;
            }
        }
        else if (IsSessionFailure(message, code))
        {
            return StorageErrorKind.AuthenticationRequired;
        }

        switch (code)
        {
            case "4001":
                return StorageErrorKind.AccessDenied;
            case "4002":
                return StorageErrorKind.TooLarge;
            case "4009":
                return StorageErrorKind.AlreadyExists;
        }

        if (text.Contains("doesn't exist", StringComparison.Ordinal)
            || text.Contains("does not exist", StringComparison.Ordinal)
            || text.Contains("not found", StringComparison.Ordinal)
            || text.Contains("shared box is disable", StringComparison.Ordinal))
        {
            return StorageErrorKind.NotFound;
        }

        if (text.Contains("already exist", StringComparison.Ordinal) || text.Contains("as the same folder name", StringComparison.Ordinal))
        {
            return StorageErrorKind.AlreadyExists;
        }

        if (text.Contains("locked", StringComparison.Ordinal))
        {
            return StorageErrorKind.Locked;
        }

        if (text.Contains("smaller than 190 characters", StringComparison.Ordinal) || text.Contains("invalid character", StringComparison.Ordinal))
        {
            return StorageErrorKind.InvalidName;
        }

        if (text.Contains("maximum download capacity", StringComparison.Ordinal)
            || text.Contains("maximum number of downloadable", StringComparison.Ordinal)
            || text.Contains("maximum upload size", StringComparison.Ordinal)
            || text.Contains("file size exceeds", StringComparison.Ordinal))
        {
            return StorageErrorKind.TooLarge;
        }

        if (text.Contains("capacity", StringComparison.Ordinal)
            || text.Contains("quota", StringComparison.Ordinal)
            || text.Contains("storage space", StringComparison.Ordinal))
        {
            return StorageErrorKind.QuotaExceeded;
        }

        if (text.Contains("too many requests", StringComparison.Ordinal) || text.Contains("request limit", StringComparison.Ordinal))
        {
            return StorageErrorKind.Throttled;
        }

        if (text.Contains("do not have permission", StringComparison.Ordinal) || text.Contains("no authority", StringComparison.Ordinal))
        {
            return StorageErrorKind.AccessDenied;
        }

        if (text.Contains("does not support preview", StringComparison.Ordinal))
        {
            return StorageErrorKind.NotSupported;
        }

        if (text.Contains("unknown error occurred", StringComparison.Ordinal) || text.Contains("try again later", StringComparison.Ordinal))
        {
            return StorageErrorKind.Transient;
        }

        if (text.Contains("input value is invalid", StringComparison.Ordinal) || text.Contains("parameter empty", StringComparison.Ordinal))
        {
            return call switch
            {
                DirectCloudCallKind.Name => StorageErrorKind.InvalidName,
                _ => StorageErrorKind.NotFound,
            };
        }

        return StorageErrorKind.Unknown;
    }

    /// <summary>Builds the failure of an answer with <c>success: false</c>.</summary>
    /// <param name="root">The answer.</param>
    /// <param name="operation">What was being done, for the diagnostic message.</param>
    /// <param name="call">What kind of call it was.</param>
    /// <param name="item">The item concerned, when known.</param>
    public static StorageException FromAnswer(JsonElement root, string operation, DirectCloudCallKind call, ItemId? item)
    {
        string? message = DirectCloudJson.Trim(MessageOf(root));
        string? code = CodeOf(root);
        StorageErrorKind kind = Classify(message, code, call, out string? settingKey);
        string text = string.Create(
            CultureInfo.InvariantCulture,
            $"DirectCloud {operation} failed{(code is null ? string.Empty : " with result code " + code)}{(message is null ? string.Empty : ": " + message)}.");
        return new StorageException(kind, text)
        {
            ProviderCode = code,
            ProviderMessage = message,
            ItemId = item,
            SettingKey = settingKey,
        };
    }

    /// <summary>Lower-case text without surrounding space and a final full stop, with typographic apostrophes made plain.</summary>
    private static string Normalize(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return string.Empty;
        }

        string text = message.Trim().Replace('’', '\'').ToLowerInvariant();
        return text.TrimEnd('.', ' ');
    }
}
