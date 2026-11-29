namespace Drivio.Core.Storage;

/// <summary>
/// The single failure taxonomy of the product. Every provider maps its native errors onto these kinds; the
/// file-system adapter turns a kind into a Windows status, the user interface into a drive state and a
/// message (see <see cref="StorageErrorKindExtensions.GetMessageKey"/>), and the retry policy into a
/// <see cref="StorageRetryHint"/>.
/// </summary>
/// <remarks>
/// The numeric values are stable: they are written to the upload journal and travel between processes.
/// New kinds are appended, existing values are never reused. The "file system" notes below name the
/// Windows status the adapter is expected to report; they are guidance for that adapter, not part of this type.
/// </remarks>
public enum StorageErrorKind
{
    /// <summary>Not classified. Not retried. File system: unexpected I/O error.</summary>
    Unknown = 0,

    /// <summary>The item, or one of its parent folders, does not exist (any more). File system: name or path not found.</summary>
    NotFound = 1,

    /// <summary>The target name is already taken and the operation was asked to fail on a collision. File system: name collision.</summary>
    AlreadyExists = 2,

    /// <summary>Signed in, but not allowed to do this (ACL, viewer role, read-only share). File system: access denied.</summary>
    AccessDenied = 3,

    /// <summary>
    /// Credentials are missing, wrong, expired beyond refresh or revoked: the user has to sign in again.
    /// Drive state "sign-in required". File system: access denied.
    /// </summary>
    AuthenticationRequired = 4,

    /// <summary>The user closed or cancelled an interactive sign-in or a sign-in prompt. Never retried automatically.</summary>
    AuthenticationCanceled = 5,

    /// <summary>The proxy asked for credentials or rejected the stored ones. The user has to correct the proxy settings.</summary>
    ProxyAuthenticationRequired = 6,

    /// <summary>
    /// The server could not be trusted: its TLS certificate failed validation and was not accepted by the user,
    /// or its SSH host key is unknown or differs from the stored fingerprint and was not accepted.
    /// </summary>
    UntrustedServer = 7,

    /// <summary>
    /// The operation needs an answer from the user (one-time code, passphrase, trust decision) but no prompt
    /// channel is available in this context, for example during an unattended reconnect.
    /// </summary>
    InteractionRequired = 8,

    /// <summary>
    /// The item changed underneath the caller: a version precondition failed, the size changed during a
    /// transfer, or a concurrent edit won. File system: sharing violation. An upload that hits this keeps both copies.
    /// </summary>
    Conflict = 9,

    /// <summary>The item is locked by another user or session (WebDAV lock, service-side file lock). File system: sharing violation.</summary>
    Locked = 10,

    /// <summary>
    /// A check-out rule stands in the way: the item is checked out by somebody else, must be checked out first,
    /// is already checked out, or a check-out / check-in / undo request was refused.
    /// </summary>
    CheckedOut = 11,

    /// <summary>The store is full or the account's storage quota is used up. File system: disk full.</summary>
    QuotaExceeded = 12,

    /// <summary>
    /// A transfer allowance of the service is used up (download or bandwidth quota of the account or of the
    /// file). Not retried by default; a provider that knows when the allowance returns sets
    /// <see cref="StorageException.RetryAfter"/> and <see cref="StorageException.IsTransient"/>.
    /// </summary>
    TransferLimitExceeded = 13,

    /// <summary>The service asked the client to slow down. Retried inside the provider-neutral layer, honouring <see cref="StorageException.RetryAfter"/>.</summary>
    Throttled = 14,

    /// <summary>The server cannot be reached: DNS, connect, TLS handshake, proxy or a dropped connection. Retried with back-off; drive state "reconnecting".</summary>
    Offline = 15,

    /// <summary>The server did not answer within the configured time. Retried.</summary>
    Timeout = 16,

    /// <summary>The server answered with a failure that carries no specific meaning and may pass (5xx and the like). Retried.</summary>
    Transient = 17,

    /// <summary>The name contains characters, a pattern or a length the store rejects. File system: invalid name.</summary>
    InvalidName = 18,

    /// <summary>The file or the request body is larger than the store accepts. File system: file too large.</summary>
    TooLarge = 19,

    /// <summary>A folder that still has children was asked to be deleted without recursion. File system: directory not empty.</summary>
    NotEmpty = 20,

    /// <summary>A folder was addressed as a file or the other way round.</summary>
    WrongItemType = 21,

    /// <summary>The provider, this server or this account does not offer the operation. File system: not supported.</summary>
    NotSupported = 22,

    /// <summary>
    /// The item exists but its content cannot be delivered: archived storage class that needs a restore,
    /// content blocked by the service (abuse, malware, legal or policy restriction), or a download that the
    /// owner disabled.
    /// </summary>
    ContentUnavailable = 23,

    /// <summary>A checksum or length did not match after a transfer. Retried once.</summary>
    Integrity = 24,

    /// <summary>The upload session no longer exists on the server; the upload has to restart from the first byte.</summary>
    SessionExpired = 25,

    /// <summary>The store, the share or the credentials are read-only and a change was attempted. File system: media write protected.</summary>
    ReadOnly = 26,

    /// <summary>The drive definition is incomplete or contradictory. Connect-time only; shown as a form error on <see cref="StorageException.SettingKey"/>.</summary>
    InvalidConfiguration = 27,
}

/// <summary>What the provider-neutral retry policy should do with a failure.</summary>
public enum StorageRetryHint
{
    /// <summary>Do not repeat the call; report the failure.</summary>
    Never = 0,

    /// <summary>Repeat the unchanged call with exponential back-off.</summary>
    Backoff = 1,

    /// <summary>Wait for <see cref="StorageException.RetryAfter"/> (or a default delay when it is absent), then repeat the unchanged call.</summary>
    AfterDelay = 2,

    /// <summary>Repeat the unchanged call exactly once, immediately.</summary>
    Once = 3,

    /// <summary>The upload session is gone: start a new session and send the content again from the first byte.</summary>
    RestartUpload = 4,
}

/// <summary>Pure classification helpers over <see cref="StorageErrorKind"/>.</summary>
public static class StorageErrorKindExtensions
{
    /// <summary>The retry behaviour a failure of this kind gets when the exception does not say otherwise.</summary>
    public static StorageRetryHint GetRetryHint(this StorageErrorKind kind) => kind switch
    {
        StorageErrorKind.Throttled => StorageRetryHint.AfterDelay,
        StorageErrorKind.Offline or StorageErrorKind.Timeout or StorageErrorKind.Transient => StorageRetryHint.Backoff,
        StorageErrorKind.Integrity => StorageRetryHint.Once,
        StorageErrorKind.SessionExpired => StorageRetryHint.RestartUpload,
        _ => StorageRetryHint.Never,
    };

    /// <summary>
    /// <c>true</c> when repeating the same operation later may succeed without any action by the user;
    /// equivalent to <c>GetRetryHint(kind) != Never</c>.
    /// </summary>
    public static bool IsTransient(this StorageErrorKind kind) => kind.GetRetryHint() != StorageRetryHint.Never;

    /// <summary>
    /// <c>true</c> when the failure will not go away until the user does something: signs in again, answers a
    /// prompt, fixes the proxy, accepts a certificate or host key, or corrects the drive's settings.
    /// </summary>
    public static bool RequiresUserAction(this StorageErrorKind kind) => kind is
        StorageErrorKind.AuthenticationRequired
        or StorageErrorKind.AuthenticationCanceled
        or StorageErrorKind.ProxyAuthenticationRequired
        or StorageErrorKind.UntrustedServer
        or StorageErrorKind.InteractionRequired
        or StorageErrorKind.InvalidConfiguration;

    /// <summary>
    /// <c>true</c> when the failure concerns the connection as a whole rather than one item, so the drive
    /// should leave the connected state (reconnecting, sign-in required or error).
    /// </summary>
    public static bool AffectsConnection(this StorageErrorKind kind) => kind is
        StorageErrorKind.Offline
        or StorageErrorKind.AuthenticationRequired
        or StorageErrorKind.AuthenticationCanceled
        or StorageErrorKind.ProxyAuthenticationRequired
        or StorageErrorKind.UntrustedServer
        or StorageErrorKind.InteractionRequired
        or StorageErrorKind.InvalidConfiguration;

    /// <summary>
    /// The string key of the user-facing message for this kind (dot-separated lower-case, prefix
    /// <c>error.storage.</c>). The text itself lives in the application's resources.
    /// </summary>
    public static string GetMessageKey(this StorageErrorKind kind) => kind switch
    {
        StorageErrorKind.NotFound => "error.storage.not.found",
        StorageErrorKind.AlreadyExists => "error.storage.already.exists",
        StorageErrorKind.AccessDenied => "error.storage.access.denied",
        StorageErrorKind.AuthenticationRequired => "error.storage.authentication.required",
        StorageErrorKind.AuthenticationCanceled => "error.storage.authentication.canceled",
        StorageErrorKind.ProxyAuthenticationRequired => "error.storage.proxy.authentication.required",
        StorageErrorKind.UntrustedServer => "error.storage.untrusted.server",
        StorageErrorKind.InteractionRequired => "error.storage.interaction.required",
        StorageErrorKind.Conflict => "error.storage.conflict",
        StorageErrorKind.Locked => "error.storage.locked",
        StorageErrorKind.CheckedOut => "error.storage.checked.out",
        StorageErrorKind.QuotaExceeded => "error.storage.quota.exceeded",
        StorageErrorKind.TransferLimitExceeded => "error.storage.transfer.limit.exceeded",
        StorageErrorKind.Throttled => "error.storage.throttled",
        StorageErrorKind.Offline => "error.storage.offline",
        StorageErrorKind.Timeout => "error.storage.timeout",
        StorageErrorKind.Transient => "error.storage.transient",
        StorageErrorKind.InvalidName => "error.storage.invalid.name",
        StorageErrorKind.TooLarge => "error.storage.too.large",
        StorageErrorKind.NotEmpty => "error.storage.not.empty",
        StorageErrorKind.WrongItemType => "error.storage.wrong.item.type",
        StorageErrorKind.NotSupported => "error.storage.not.supported",
        StorageErrorKind.ContentUnavailable => "error.storage.content.unavailable",
        StorageErrorKind.Integrity => "error.storage.integrity",
        StorageErrorKind.SessionExpired => "error.storage.session.expired",
        StorageErrorKind.ReadOnly => "error.storage.read.only",
        StorageErrorKind.InvalidConfiguration => "error.storage.invalid.configuration",
        _ => "error.storage.unknown",
    };

    /// <summary>
    /// Maps an HTTP status code to a kind, for all HTTP-based providers. Success and redirect codes
    /// (1xx-3xx) give <see cref="StorageErrorKind.Unknown"/>: callers only pass failures.
    /// </summary>
    /// <param name="statusCode">The numeric HTTP status.</param>
    /// <param name="hasRetryAfter">Whether the response carried a <c>Retry-After</c> header; turns 503 into <see cref="StorageErrorKind.Throttled"/>.</param>
    /// <remarks>
    /// <para>The table, shared by every HTTP-based provider:</para>
    /// <list type="bullet">
    /// <item><description>401 sign-in required; 407 proxy sign-in required; 403 access denied.</description></item>
    /// <item><description>404 and 410 not found; 405 and 501 not supported; 409 and 412 conflict; 413 too large; 423 locked; 451 content unavailable; 507 quota exceeded.</description></item>
    /// <item><description>Retried after a delay: 429 and 509 throttled, and 503 when the response names a retry time.</description></item>
    /// <item><description>Retried with back-off: 408, 504 and 598 time-out; 416, 449, 499, 500, 503 and 529 transient.</description></item>
    /// <item><description>400 is unknown and not retried: its meaning differs from service to service, and each
    /// provider maps it itself (an invalid setting, a missing item).</description></item>
    /// <item><description>Every other status from 400 to 599 is access denied and not retried.</description></item>
    /// <item><description>Anything outside 400 to 599 is unknown.</description></item>
    /// </list>
    /// <para>
    /// Providers refine the table where their service gives a status a narrower meaning - for example 400 as
    /// an invalid setting or a missing item, 403 as a rate limit, 502 as transient.
    /// </para>
    /// </remarks>
    public static StorageErrorKind FromHttpStatus(int statusCode, bool hasRetryAfter = false) => statusCode switch
    {
        401 => StorageErrorKind.AuthenticationRequired,
        403 => StorageErrorKind.AccessDenied,
        404 or 410 => StorageErrorKind.NotFound,
        405 or 501 => StorageErrorKind.NotSupported,
        407 => StorageErrorKind.ProxyAuthenticationRequired,
        408 or 504 or 598 => StorageErrorKind.Timeout,
        409 or 412 => StorageErrorKind.Conflict,
        413 => StorageErrorKind.TooLarge,
        423 => StorageErrorKind.Locked,
        429 or 509 => StorageErrorKind.Throttled,
        451 => StorageErrorKind.ContentUnavailable,
        503 when hasRetryAfter => StorageErrorKind.Throttled,
        507 => StorageErrorKind.QuotaExceeded,
        416 or 449 or 499 or 500 or 503 or 529 => StorageErrorKind.Transient,
        400 => StorageErrorKind.Unknown,
        >= 400 and <= 599 => StorageErrorKind.AccessDenied,
        _ => StorageErrorKind.Unknown,
    };
}
