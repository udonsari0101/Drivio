using System.Globalization;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json.Serialization;
using Drivio.Core.Providers;

namespace Drivio.Core.Storage;

/// <summary>
/// The only exception type a storage provider, a provider factory or an optional storage feature reports
/// failures with. Cancellation is the exception to the rule: it surfaces as <see cref="OperationCanceledException"/>.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Exception.Message"/> is an English diagnostic sentence for logs; it is never shown to the user
/// as is. The user interface derives its text from <see cref="Kind"/> through
/// <see cref="StorageErrorKindExtensions.GetMessageKey"/> and may show <see cref="ProviderMessage"/> as detail.
/// </para>
/// <para>
/// Messages, <see cref="ProviderMessage"/> and <see cref="ProviderCode"/> must not contain secrets
/// (passwords, tokens, keys, signed URLs). Instances are immutable after construction.
/// </para>
/// </remarks>
public class StorageException : Exception
{
    private readonly bool? _transient;

    /// <summary>Creates a failure of the given kind.</summary>
    /// <param name="kind">The provider-neutral category.</param>
    /// <param name="message">English diagnostic text without secrets.</param>
    /// <param name="innerException">The native exception, when there is one.</param>
    public StorageException(StorageErrorKind kind, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
    }

    /// <summary>The provider-neutral category of the failure.</summary>
    public StorageErrorKind Kind { get; }

    /// <summary>
    /// <c>true</c> when repeating the same call later may succeed without user action. Defaults to
    /// <see cref="StorageErrorKindExtensions.IsTransient"/> of <see cref="Kind"/>; a provider overrides it for
    /// the cases it knows better (for example a 403 that the service documents as a rate limit).
    /// </summary>
    public bool IsTransient
    {
        get => _transient ?? Kind.IsTransient();
        init => _transient = value;
    }

    /// <summary>
    /// How long the service asked the client to wait before the next attempt; <c>null</c> when it did not say.
    /// Never negative. Meaningful for <see cref="StorageErrorKind.Throttled"/>,
    /// <see cref="StorageErrorKind.TransferLimitExceeded"/> and <see cref="StorageErrorKind.Transient"/>.
    /// </summary>
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>The item the failure refers to, when the provider knows it.</summary>
    public ItemId? ItemId { get; init; }

    /// <summary>The remote path the failure refers to, for path-addressed providers or when a display path is known.</summary>
    public StoragePath? Path { get; init; }

    /// <summary>
    /// Native code for diagnostics only: HTTP status, FTP reply code, SFTP status name, or the service's
    /// error identifier. Never interpreted outside the provider.
    /// </summary>
    public string? ProviderCode { get; init; }

    /// <summary>The message the service itself returned, trimmed to a reasonable length, without secrets. May be in any language.</summary>
    public string? ProviderMessage { get; init; }

    /// <summary>
    /// For <see cref="StorageErrorKind.InvalidConfiguration"/>: the key of the connection field or setting at
    /// fault, so the form can mark it. <c>null</c> when no single setting is to blame.
    /// </summary>
    public string? SettingKey { get; init; }

    /// <summary>
    /// A user-facing message key more specific than the one of <see cref="Kind"/>, from the contract
    /// catalogue (<c>Drivio.Core.Localization.StringKeyCatalog</c>) and without arguments - for example
    /// <see cref="ProviderStringKeys.Notes.ApplicationRequired"/> for a missing application registration
    /// (<see cref="RegistrationRequired"/>). <c>null</c> to use the key of <see cref="Kind"/>. The kind stays
    /// the classification every policy works with; this key only chooses the text.
    /// </summary>
    public string? DetailKey { get; init; }

    /// <summary>
    /// What the retry policy should do. Follows <see cref="Kind"/> unless <see cref="IsTransient"/> was
    /// overridden: forced transient gives <see cref="StorageRetryHint.AfterDelay"/> when
    /// <see cref="RetryAfter"/> is set and <see cref="StorageRetryHint.Backoff"/> otherwise; forced
    /// non-transient gives <see cref="StorageRetryHint.Never"/>.
    /// </summary>
    public StorageRetryHint RetryHint
    {
        get
        {
            StorageRetryHint byKind = Kind.GetRetryHint();
            if (_transient is null)
            {
                return byKind;
            }

            if (!_transient.Value)
            {
                return StorageRetryHint.Never;
            }

            if (byKind != StorageRetryHint.Never)
            {
                return byKind;
            }

            return RetryAfter is null ? StorageRetryHint.Backoff : StorageRetryHint.AfterDelay;
        }
    }

    /// <summary>A serialisable snapshot of this failure without the stack and inner exception.</summary>
    public StorageError ToError() => new()
    {
        Kind = Kind,
        Message = Message,
        IsTransient = IsTransient,
        RetryAfter = RetryAfter,
        ItemId = ItemId,
        Path = Path?.Value,
        ProviderCode = ProviderCode,
        ProviderMessage = ProviderMessage,
        SettingKey = SettingKey,
        DetailKey = DetailKey,
    };

    /// <summary>The <see cref="ProviderCode"/> of <see cref="RegistrationRequired"/>.</summary>
    public const string RegistrationRequiredCode = "registration.required";

    /// <summary>
    /// A sign-in, refresh or connection that cannot run because the user has not entered the application
    /// registration of the storage kind (<see cref="ProviderDescriptor.Application"/>), or one of its required
    /// values. Kind <see cref="StorageErrorKind.InvalidConfiguration"/>; <see cref="SettingKey"/> is
    /// <c>application.&lt;registration&gt;.&lt;field&gt;</c> (<see cref="Drivio.Core.Security.AppSecretKeys.ForApplication"/>,
    /// split again by <see cref="Drivio.Core.Security.AppSecretKeys.TryParseApplication"/>);
    /// <see cref="ProviderCode"/> is <see cref="RegistrationRequiredCode"/>; <see cref="DetailKey"/> is
    /// <see cref="ProviderStringKeys.Notes.ApplicationRequired"/>. Recognised with
    /// <see cref="StorageError.IsRegistrationRequired"/>.
    /// </summary>
    /// <param name="applicationKey">The registration (<see cref="ApplicationKeys"/>); not empty.</param>
    /// <param name="fieldKey">The missing field (<see cref="ApplicationFieldKeys"/>); not empty.</param>
    /// <returns>The exception, not thrown.</returns>
    /// <exception cref="ArgumentException">An argument is <c>null</c> or empty.</exception>
    public static StorageException RegistrationRequired(string applicationKey, string fieldKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(applicationKey);
        ArgumentException.ThrowIfNullOrEmpty(fieldKey);
        return new StorageException(
            StorageErrorKind.InvalidConfiguration,
            $"The application registration '{applicationKey}' has no value for '{fieldKey}'; it has to be entered in the settings first.")
        {
            SettingKey = Drivio.Core.Security.AppSecretKeys.ForApplication(applicationKey, fieldKey),
            ProviderCode = RegistrationRequiredCode,
            DetailKey = ProviderStringKeys.Notes.ApplicationRequired,
        };
    }

    /// <summary>The item with this handle does not exist.</summary>
    public static StorageException NotFound(ItemId item, Exception? inner = null) =>
        new(StorageErrorKind.NotFound, $"Item '{item}' was not found.", inner) { ItemId = item };

    /// <summary>Nothing exists at this remote path.</summary>
    public static StorageException NotFound(StoragePath path, Exception? inner = null) =>
        new(StorageErrorKind.NotFound, $"'{path}' was not found.", inner) { Path = path };

    /// <summary>A child named <paramref name="name"/> already exists in <paramref name="parent"/>.</summary>
    public static StorageException AlreadyExists(ItemId parent, string name, Exception? inner = null) =>
        new(StorageErrorKind.AlreadyExists, $"'{name}' already exists in '{parent}'.", inner) { ItemId = parent };

    /// <summary>Something already exists at this remote path.</summary>
    public static StorageException AlreadyExists(StoragePath path, Exception? inner = null) =>
        new(StorageErrorKind.AlreadyExists, $"'{path}' already exists.", inner) { Path = path };

    /// <summary>The signed-in account may not perform <paramref name="operation"/>.</summary>
    public static StorageException AccessDenied(string operation, ItemId? item = null, Exception? inner = null) =>
        new(StorageErrorKind.AccessDenied, $"Access denied: {operation}.", inner) { ItemId = item };

    /// <summary>The stored credentials or tokens are no longer accepted; the user has to sign in again.</summary>
    public static StorageException AuthenticationRequired(string? providerMessage = null, Exception? inner = null) =>
        new(StorageErrorKind.AuthenticationRequired, "Sign-in is required.", inner) { ProviderMessage = providerMessage };

    /// <summary>The user cancelled an interactive sign-in or a prompt.</summary>
    public static StorageException AuthenticationCanceled() =>
        new(StorageErrorKind.AuthenticationCanceled, "The sign-in was cancelled.");

    /// <summary>A prompt would be needed (<paramref name="what"/> names it) but none is available in this context.</summary>
    public static StorageException InteractionRequired(string what) =>
        new(StorageErrorKind.InteractionRequired, $"User interaction is required: {what}.");

    /// <summary>The server's certificate or host key was not accepted.</summary>
    public static StorageException UntrustedServer(string detail, Exception? inner = null) =>
        new(StorageErrorKind.UntrustedServer, $"The server is not trusted: {detail}.", inner);

    /// <summary>The provider or the connected server does not offer <paramref name="operation"/>.</summary>
    public static StorageException NotSupported(string operation) =>
        new(StorageErrorKind.NotSupported, $"'{operation}' is not supported by this storage.");

    /// <summary>The setting <paramref name="settingKey"/> has an unusable value; <paramref name="reason"/> says why.</summary>
    public static StorageException InvalidConfiguration(string settingKey, string reason) =>
        new(StorageErrorKind.InvalidConfiguration, $"The setting '{settingKey}' is invalid: {reason}.") { SettingKey = settingKey };

    /// <summary>The required setting <paramref name="settingKey"/> has no value.</summary>
    public static StorageException MissingSetting(string settingKey) =>
        new(StorageErrorKind.InvalidConfiguration, $"The setting '{settingKey}' is required.") { SettingKey = settingKey };

    /// <summary>The store rejects <paramref name="name"/> as an item name.</summary>
    public static StorageException InvalidName(string name, string? reason = null) =>
        new(StorageErrorKind.InvalidName, reason is null ? $"'{name}' is not a valid name here." : $"'{name}' is not a valid name here: {reason}.");

    /// <summary>The service asked the client to slow down.</summary>
    public static StorageException Throttled(TimeSpan? retryAfter = null, string? providerMessage = null, Exception? inner = null) =>
        new(StorageErrorKind.Throttled, "The service is limiting the request rate.", inner)
        {
            RetryAfter = Clamp(retryAfter),
            ProviderMessage = providerMessage,
        };

    /// <summary>The server cannot be reached.</summary>
    public static StorageException Offline(string detail, Exception? inner = null) =>
        new(StorageErrorKind.Offline, $"The server cannot be reached: {detail}.", inner);

    /// <summary><paramref name="operation"/> did not complete within the configured time.</summary>
    public static StorageException Timeout(string operation, Exception? inner = null) =>
        new(StorageErrorKind.Timeout, $"'{operation}' timed out.", inner);

    /// <summary>A failure that may pass; retried with back-off.</summary>
    public static StorageException Transient(string detail, Exception? inner = null) =>
        new(StorageErrorKind.Transient, detail, inner);

    /// <summary>The item changed underneath the caller.</summary>
    public static StorageException Conflict(ItemId item, string detail, Exception? inner = null) =>
        new(StorageErrorKind.Conflict, $"Item '{item}' changed: {detail}.", inner) { ItemId = item };

    /// <summary>The item is locked; <paramref name="owner"/> names the holder when the service tells.</summary>
    public static StorageException Locked(ItemId item, string? owner = null, Exception? inner = null) =>
        new(StorageErrorKind.Locked, owner is null ? $"Item '{item}' is locked." : $"Item '{item}' is locked by {owner}.", inner) { ItemId = item };

    /// <summary>A check-out rule prevents the operation.</summary>
    public static StorageException CheckedOut(ItemId item, string detail, Exception? inner = null) =>
        new(StorageErrorKind.CheckedOut, $"Item '{item}': {detail}.", inner) { ItemId = item };

    /// <summary>The store or the account quota is full.</summary>
    public static StorageException QuotaExceeded(string? providerMessage = null, Exception? inner = null) =>
        new(StorageErrorKind.QuotaExceeded, "The storage quota is used up.", inner) { ProviderMessage = providerMessage };

    /// <summary>The content is larger than the store accepts. Sizes are bytes; <c>null</c> when unknown.</summary>
    public static StorageException TooLarge(long? size = null, long? limit = null) =>
        new(StorageErrorKind.TooLarge, (size, limit) switch
        {
            (not null, not null) => string.Create(CultureInfo.InvariantCulture, $"{size} bytes exceed the limit of {limit} bytes."),
            (_, not null) => string.Create(CultureInfo.InvariantCulture, $"The content exceeds the limit of {limit} bytes."),
            _ => "The content is too large for this storage.",
        });

    /// <summary>The folder still has children and recursion was not requested.</summary>
    public static StorageException NotEmpty(ItemId folder) =>
        new(StorageErrorKind.NotEmpty, $"Folder '{folder}' is not empty.") { ItemId = folder };

    /// <summary>A folder was addressed as a file or the other way round.</summary>
    public static StorageException WrongItemType(ItemId item, ItemKind expected) =>
        new(StorageErrorKind.WrongItemType, $"Item '{item}' is not a {expected}.") { ItemId = item };

    /// <summary>The item's content cannot be delivered.</summary>
    public static StorageException ContentUnavailable(ItemId item, string detail, Exception? inner = null) =>
        new(StorageErrorKind.ContentUnavailable, $"The content of '{item}' is unavailable: {detail}.", inner) { ItemId = item };

    /// <summary>A checksum or length mismatch after a transfer.</summary>
    public static StorageException Integrity(string detail, ItemId? item = null) =>
        new(StorageErrorKind.Integrity, $"Integrity check failed: {detail}.") { ItemId = item };

    /// <summary>The upload session is gone on the server.</summary>
    public static StorageException SessionExpired(Exception? inner = null) =>
        new(StorageErrorKind.SessionExpired, "The upload session no longer exists.", inner);

    /// <summary>A change was attempted on a store, share or with credentials that only allow reading.</summary>
    public static StorageException ReadOnly(string? detail = null) =>
        new(StorageErrorKind.ReadOnly, detail is null ? "The storage is read-only." : $"The storage is read-only: {detail}.");

    /// <summary>
    /// Builds a failure from an HTTP response using <see cref="StorageErrorKindExtensions.FromHttpStatus"/>.
    /// </summary>
    /// <param name="statusCode">The HTTP status; stored as <see cref="ProviderCode"/>.</param>
    /// <param name="operation">Short description of the request, for example "PROPFIND /folder". Must not contain secrets or signed query strings.</param>
    /// <param name="retryAfter">The parsed <c>Retry-After</c> value, when present.</param>
    /// <param name="item">The item the request was about, when known.</param>
    /// <param name="providerMessage">Error text from the response body, already trimmed.</param>
    public static StorageException FromHttpStatus(
        int statusCode,
        string operation,
        TimeSpan? retryAfter = null,
        ItemId? item = null,
        string? providerMessage = null)
    {
        StorageErrorKind kind = StorageErrorKindExtensions.FromHttpStatus(statusCode, retryAfter is not null);
        return new StorageException(kind, string.Create(CultureInfo.InvariantCulture, $"{operation} failed with HTTP {statusCode}."))
        {
            ProviderCode = statusCode.ToString(CultureInfo.InvariantCulture),
            RetryAfter = Clamp(retryAfter),
            ItemId = item,
            ProviderMessage = providerMessage,
        };
    }

    /// <summary>
    /// Wraps an arbitrary exception from a transport or library into a <see cref="StorageException"/>.
    /// </summary>
    /// <remarks>
    /// A <see cref="StorageException"/> is returned unchanged. <see cref="OperationCanceledException"/> must not
    /// be passed in when the caller's token was cancelled (cancellation is not a storage failure); a cancellation
    /// that was not requested by the caller is treated as a time-out. Mapping: time-out exceptions give
    /// <see cref="StorageErrorKind.Timeout"/>; TLS authentication failures give
    /// <see cref="StorageErrorKind.UntrustedServer"/>; HTTP request, socket and I/O failures give
    /// <see cref="StorageErrorKind.Offline"/>; <see cref="UnauthorizedAccessException"/> gives
    /// <see cref="StorageErrorKind.AccessDenied"/>; <see cref="NotSupportedException"/> and
    /// <see cref="NotImplementedException"/> give <see cref="StorageErrorKind.NotSupported"/>; everything else
    /// gives <see cref="StorageErrorKind.Unknown"/>.
    /// </remarks>
    /// <param name="exception">The exception to wrap.</param>
    /// <param name="operation">Short description of what was being done, for the message.</param>
    public static StorageException From(Exception exception, string? operation = null)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (exception is StorageException storage)
        {
            return storage;
        }

        string what = operation ?? "The operation";
        return exception switch
        {
            TimeoutException or OperationCanceledException =>
                new StorageException(StorageErrorKind.Timeout, $"{what} timed out.", exception),
            AuthenticationException =>
                new StorageException(StorageErrorKind.UntrustedServer, $"{what} failed: the secure channel could not be established ({exception.Message}).", exception),
            HttpRequestException { InnerException: AuthenticationException } =>
                new StorageException(StorageErrorKind.UntrustedServer, $"{what} failed: the secure channel could not be established ({exception.Message}).", exception),
            HttpRequestException or SocketException or IOException =>
                new StorageException(StorageErrorKind.Offline, $"{what} failed: {exception.Message}", exception),
            UnauthorizedAccessException =>
                new StorageException(StorageErrorKind.AccessDenied, $"{what} failed: {exception.Message}", exception),
            NotSupportedException or NotImplementedException =>
                new StorageException(StorageErrorKind.NotSupported, $"{what} is not supported: {exception.Message}", exception),
            _ => new StorageException(StorageErrorKind.Unknown, $"{what} failed: {exception.Message}", exception),
        };
    }

    private static TimeSpan? Clamp(TimeSpan? value) =>
        value is { } delay && delay < TimeSpan.Zero ? TimeSpan.Zero : value;
}

/// <summary>
/// A failure as plain data: what <see cref="StorageException"/> carries, without stack or inner exception.
/// Used wherever a failure is stored or sent to another process (drive status, test results, bulk results,
/// upload journal).
/// </summary>
public sealed record StorageError
{
    /// <summary>The provider-neutral category.</summary>
    public required StorageErrorKind Kind { get; init; }

    /// <summary>English diagnostic text without secrets; not meant for display.</summary>
    public required string Message { get; init; }

    /// <summary>Whether repeating the operation later may succeed without user action.</summary>
    public bool IsTransient { get; init; }

    /// <summary>The wait the service asked for; <c>null</c> when none was given.</summary>
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>The item concerned, when known.</summary>
    public ItemId? ItemId { get; init; }

    /// <summary>The remote path concerned, as text, when known.</summary>
    public string? Path { get; init; }

    /// <summary>Native diagnostic code (HTTP status, protocol reply code, service error identifier).</summary>
    public string? ProviderCode { get; init; }

    /// <summary>The service's own error text, without secrets.</summary>
    public string? ProviderMessage { get; init; }

    /// <summary>For <see cref="StorageErrorKind.InvalidConfiguration"/>: the setting at fault.</summary>
    public string? SettingKey { get; init; }

    /// <summary>A more specific user-facing message key than the one of <see cref="Kind"/>; see <see cref="StorageException.DetailKey"/>.</summary>
    public string? DetailKey { get; init; }

    /// <summary>The string key of the user-facing message: <see cref="DetailKey"/> when set, otherwise the key of <see cref="Kind"/>.</summary>
    [JsonIgnore]
    public string MessageKey => DetailKey ?? Kind.GetMessageKey();

    /// <summary>Whether this is the "registration required" failure of <see cref="StorageException.RegistrationRequired"/>.</summary>
    [JsonIgnore]
    public bool IsRegistrationRequired =>
        Kind == StorageErrorKind.InvalidConfiguration
        && string.Equals(ProviderCode, StorageException.RegistrationRequiredCode, StringComparison.Ordinal);

    /// <summary>Recreates an exception carrying the same data.</summary>
    public StorageException ToException() => new(Kind, Message)
    {
        IsTransient = IsTransient,
        RetryAfter = RetryAfter,
        ItemId = ItemId,
        Path = Path is null ? null : StoragePath.Parse(Path),
        ProviderCode = ProviderCode,
        ProviderMessage = ProviderMessage,
        SettingKey = SettingKey,
        DetailKey = DetailKey,
    };

    /// <summary>
    /// Snapshot of any exception: a <see cref="StorageException"/> is copied, anything else is first
    /// classified with <see cref="StorageException.From"/>.
    /// </summary>
    public static StorageError FromException(Exception exception) => StorageException.From(exception).ToError();
}
