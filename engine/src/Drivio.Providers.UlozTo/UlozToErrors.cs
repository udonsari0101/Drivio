using System.Globalization;
using System.Text.Json;
using Drivio.Core.Security;
using Drivio.Core.Storage;

namespace Drivio.Providers.UlozTo;

/// <summary>What a request was doing, where the same service error means different things.</summary>
internal enum UlozToCall
{
    /// <summary>An ordinary call about an item.</summary>
    Item = 0,

    /// <summary>The sign-in.</summary>
    SignIn,

    /// <summary>A call of an upload batch or of the upload service.</summary>
    Upload,

    /// <summary>The creation of a download link or the download itself.</summary>
    Download,
}

/// <summary>
/// Maps the service's failures to <see cref="StorageException"/>s. Failures come as HTTP status plus the
/// documented error body <c>{"code": http, "error": unique-code, "message": text, "data": {...}, "context": {...}}</c>;
/// the unique codes the API description lists are mapped one by one, everything else through the shared
/// HTTP table.
/// </summary>
internal static class UlozToErrors
{
    /// <summary>Documented: wrong password or invalid user name.</summary>
    public const int WrongCredentials = 40004;

    /// <summary>Documented: the user token is missing or no longer valid.</summary>
    public const int UserUnauthorized = 40002;

    /// <summary>Documented: user not found.</summary>
    public const int UserNotFound = 40001;

    /// <summary>Documented: the batch has an invalid status (for example already committed).</summary>
    public const int BatchInvalidStatus = 120003;

    /// <summary>Documented: the batch does not exist.</summary>
    public const int BatchNotFound = 120001;

    /// <summary>Documented: the file is not in the trash.</summary>
    public const int FileNotInTrash = 20014;

    /// <summary>Documented: the folder is not in the trash.</summary>
    public const int FolderNotInTrash = 30018;

    /// <summary>Documented: captcha validation required.</summary>
    public const int CaptchaRequired = 120101;

    private const int MaxMessageLength = 300;

    /// <summary>The parsed error body of a failed answer.</summary>
    /// <param name="Code">The unique error code.</param>
    /// <param name="Message">The service's message.</param>
    /// <param name="Context">The validation details of a 422 answer.</param>
    internal sealed record ErrorBody(int? Code, string? Message, JsonElement? Context)
    {
        /// <summary>An empty body.</summary>
        public static ErrorBody None { get; } = new(null, null, null);

        /// <summary>Reads the documented error body; tolerant of anything else.</summary>
        public static ErrorBody Parse(ReadOnlySpan<byte> body)
        {
            if (body.IsEmpty)
            {
                return None;
            }

            try
            {
                using JsonDocument document = JsonDocument.Parse(body.ToArray());
                JsonElement root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return None;
                }

                long? code = UlozToJson.GetInt64(root, "error");
                return new ErrorBody(
                    code is >= int.MinValue and <= int.MaxValue ? (int)code : null,
                    UlozToJson.GetString(root, "message"),
                    UlozToJson.GetObject(root, "context")?.Clone());
            }
            catch (JsonException)
            {
                return None;
            }
        }

        /// <summary>Whether the validation details name the property <paramref name="property"/>.</summary>
        public bool Names(string property) =>
            Context is { ValueKind: JsonValueKind.Object } context && context.TryGetProperty(property, out _);
    }

    /// <summary>The failure of an answer with HTTP status <paramref name="status"/>.</summary>
    /// <param name="status">The HTTP status.</param>
    /// <param name="body">The parsed error body.</param>
    /// <param name="retryAfter">The <c>Retry-After</c> wait, when given.</param>
    /// <param name="operation">What was requested, without secrets ("GET file").</param>
    /// <param name="item">The item concerned.</param>
    /// <param name="call">What the call was doing.</param>
    public static StorageException FromResponse(int status, ErrorBody body, TimeSpan? retryAfter, string operation, ItemId? item, UlozToCall call)
    {
        string? message = Trim(body.Message);
        string code = body.Code is { } unique
            ? unique.ToString(CultureInfo.InvariantCulture)
            : status.ToString(CultureInfo.InvariantCulture);
        StorageErrorKind? kind = body.Code is { } known ? KindOf(known, status, call, body) : null;
        if (kind is null)
        {
            kind = status switch
            {
                402 => StorageErrorKind.QuotaExceeded,
                401 when call == UlozToCall.Upload => StorageErrorKind.SessionExpired,
                403 or 404 or 410 when call == UlozToCall.Upload => StorageErrorKind.SessionExpired,
                422 => body.Names("name") ? StorageErrorKind.InvalidName : StorageErrorKind.Unknown,
                _ => StorageErrorKindExtensions.FromHttpStatus(status, retryAfter is not null),
            };
        }

        string text = string.Create(CultureInfo.InvariantCulture, $"Uloz.to {operation} failed with HTTP {status} (code {code}).");
        if (kind == StorageErrorKind.InvalidConfiguration)
        {
            return new StorageException(StorageErrorKind.InvalidConfiguration, text + " The service refused the application's API key.")
            {
                SettingKey = AppSecretKeys.ForApplication(UlozToConstants.ApplicationKey, UlozToConstants.ApiKeyField),
                ProviderCode = code,
                ProviderMessage = message,
            };
        }

        return new StorageException(kind.Value, text)
        {
            ProviderCode = code,
            ProviderMessage = message,
            RetryAfter = retryAfter is { } wait && wait < TimeSpan.Zero ? TimeSpan.Zero : retryAfter,
            ItemId = item,
        };
    }

    /// <summary>The failure of a missing application registration (the API key).</summary>
    public static StorageException ApiKeyMissing() =>
        StorageException.RegistrationRequired(UlozToConstants.ApplicationKey, UlozToConstants.ApiKeyField);

    /// <summary>An answer that does not have the documented shape.</summary>
    public static StorageException InvalidResponse(string operation, string what) =>
        new(StorageErrorKind.Transient, $"Uloz.to {operation}: the answer {what}.") { ProviderCode = "invalid.response" };

    /// <summary>The kind of a documented unique error code; <c>null</c> for codes the API description does not list.</summary>
    private static StorageErrorKind? KindOf(int code, int status, UlozToCall call, ErrorBody body) => code switch
    {
        WrongCredentials or UserUnauthorized => StorageErrorKind.AuthenticationRequired,
        UserNotFound => call == UlozToCall.SignIn ? StorageErrorKind.AuthenticationRequired : StorageErrorKind.AccessDenied,
        40003 or 40007 => StorageErrorKind.AccessDenied,
        90001 or 90002 => StorageErrorKind.InvalidConfiguration,
        100001 => StorageErrorKind.AccessDenied,
        CaptchaRequired => StorageErrorKind.InteractionRequired,
        50003 => StorageErrorKind.QuotaExceeded,
        1001 => StorageErrorKind.AccessDenied,
        10001 or 10002 => StorageErrorKind.ContentUnavailable,
        20002 => StorageErrorKind.AccessDenied,
        20005 => call == UlozToCall.Download ? StorageErrorKind.ContentUnavailable : StorageErrorKind.AccessDenied,
        30005 or 30012 or 30013 => StorageErrorKind.AccessDenied,
        50001 or 50002 or 120002 => call == UlozToCall.Upload ? StorageErrorKind.SessionExpired : StorageErrorKind.AccessDenied,
        BatchNotFound => call == UlozToCall.Upload ? StorageErrorKind.SessionExpired : StorageErrorKind.NotFound,
        BatchInvalidStatus => StorageErrorKind.Conflict,
        150001 => StorageErrorKind.Transient,
        20001 or 30001 or 40008 or 140001 => StorageErrorKind.NotFound,
        FileNotInTrash or FolderNotInTrash => StorageErrorKind.Conflict,
        30015 => StorageErrorKind.QuotaExceeded,
        120004 or 120005 or 120006 => StorageErrorKind.Conflict,
        20003 or 20004 => StorageErrorKind.ContentUnavailable,
        60001 => body.Names("name") ? StorageErrorKind.InvalidName : StorageErrorKind.Unknown,
        130002 => StorageErrorKind.NotSupported,
        130003 or 500003 => StorageErrorKind.Throttled,
        20010 or 20011 => StorageErrorKind.Unknown,
        _ => status == 402 ? StorageErrorKind.QuotaExceeded : null,
    };

    private static string? Trim(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        text = text.Trim();
        return text.Length <= MaxMessageLength ? text : text[..MaxMessageLength];
    }
}
