using System.Globalization;
using Drivio.Core.Storage;

namespace Drivio.Providers.Mega.Api;

/// <summary>What a request was doing, where one error number means different things.</summary>
internal enum MegaErrorContext
{
    /// <summary>An ordinary command about an item or the account.</summary>
    Item = 0,

    /// <summary>The sign-in commands (pre-login, login, user details at sign-in).</summary>
    SignIn,

    /// <summary>Asking for a download address, or reading content from a storage server.</summary>
    Download,

    /// <summary>Asking for an upload address, sending content, or creating the uploaded node.</summary>
    Upload,

    /// <summary>The action-packet stream.</summary>
    Changes,
}

/// <summary>
/// The service's error numbers (negative integers in place of a result) and their mapping onto the storage
/// error kinds. The numbers and their meaning are those of the service's public client code.
/// </summary>
internal static class MegaErrors
{
    public const int Internal = -1;
    public const int Arguments = -2;
    public const int Again = -3;
    public const int RateLimit = -4;
    public const int Failed = -5;
    public const int TooMany = -6;
    public const int Range = -7;
    public const int Expired = -8;
    public const int NotFound = -9;
    public const int Circular = -10;
    public const int Access = -11;
    public const int Exists = -12;
    public const int Incomplete = -13;
    public const int Key = -14;
    public const int Session = -15;
    public const int Blocked = -16;
    public const int OverQuota = -17;
    public const int TemporarilyUnavailable = -18;
    public const int TooManyConnections = -19;
    public const int Write = -20;
    public const int Read = -21;
    public const int AppKey = -22;
    public const int Ssl = -23;
    public const int GoingOverQuota = -24;
    public const int RolledBack = -25;
    public const int MultiFactorRequired = -26;
    public const int MasterOnly = -27;
    public const int BusinessPastDue = -28;
    public const int Paywall = -29;

    /// <summary>The symbolic name of an error number, for diagnostics.</summary>
    public static string Name(int code) => code switch
    {
        Internal => "EINTERNAL",
        Arguments => "EARGS",
        Again => "EAGAIN",
        RateLimit => "ERATELIMIT",
        Failed => "EFAILED",
        TooMany => "ETOOMANY",
        Range => "ERANGE",
        Expired => "EEXPIRED",
        NotFound => "ENOENT",
        Circular => "ECIRCULAR",
        Access => "EACCESS",
        Exists => "EEXIST",
        Incomplete => "EINCOMPLETE",
        Key => "EKEY",
        Session => "ESID",
        Blocked => "EBLOCKED",
        OverQuota => "EOVERQUOTA",
        TemporarilyUnavailable => "ETEMPUNAVAIL",
        TooManyConnections => "ETOOMANYCONNECTIONS",
        Write => "EWRITE",
        Read => "EREAD",
        AppKey => "EAPPKEY",
        Ssl => "ESSL",
        GoingOverQuota => "EGOINGOVERQUOTA",
        RolledBack => "EROLLEDBACK",
        MultiFactorRequired => "EMFAREQUIRED",
        MasterOnly => "EMASTERONLY",
        BusinessPastDue => "EBUSINESSPASTDUE",
        Paywall => "EPAYWALL",
        _ => "E" + code.ToString(CultureInfo.InvariantCulture),
    };

    /// <summary>The storage error kind of an error number in a context.</summary>
    public static StorageErrorKind Kind(int code, MegaErrorContext context) => code switch
    {
        Internal or Failed or Again or TemporarilyUnavailable or Write or Read or RolledBack or Incomplete => StorageErrorKind.Transient,
        RateLimit or TooManyConnections => StorageErrorKind.Throttled,
        TooMany => context == MegaErrorContext.Changes ? StorageErrorKind.Conflict : StorageErrorKind.Throttled,
        Expired => context == MegaErrorContext.Upload ? StorageErrorKind.SessionExpired : StorageErrorKind.Transient,
        NotFound => context == MegaErrorContext.SignIn ? StorageErrorKind.AuthenticationRequired : StorageErrorKind.NotFound,
        Circular => StorageErrorKind.Conflict,
        Access or MasterOnly or BusinessPastDue => StorageErrorKind.AccessDenied,
        Exists => StorageErrorKind.AlreadyExists,
        Key => StorageErrorKind.Integrity,
        Session => StorageErrorKind.AuthenticationRequired,
        Blocked => context switch
        {
            MegaErrorContext.Download => StorageErrorKind.ContentUnavailable,
            MegaErrorContext.SignIn => StorageErrorKind.AuthenticationRequired,
            _ => StorageErrorKind.AccessDenied,
        },
        OverQuota => context == MegaErrorContext.Download ? StorageErrorKind.TransferLimitExceeded : StorageErrorKind.QuotaExceeded,
        GoingOverQuota => StorageErrorKind.QuotaExceeded,
        Ssl => StorageErrorKind.UntrustedServer,
        MultiFactorRequired => StorageErrorKind.InteractionRequired,
        Paywall => StorageErrorKind.ReadOnly,
        Range => context == MegaErrorContext.Upload ? StorageErrorKind.Conflict : StorageErrorKind.Unknown,
        Arguments => context == MegaErrorContext.Changes ? StorageErrorKind.Conflict : StorageErrorKind.Unknown,
        _ => StorageErrorKind.Unknown,
    };

    /// <summary>Builds the failure of an error number.</summary>
    /// <param name="code">The error number.</param>
    /// <param name="operation">The command or request, for the message; never a name, a key or a session.</param>
    /// <param name="context">What the request was doing.</param>
    /// <param name="item">The item concerned, when known.</param>
    /// <param name="retryAfter">A wait the service named (transfer quota).</param>
    public static StorageException Create(int code, string operation, MegaErrorContext context, string? item = null, TimeSpan? retryAfter = null)
    {
        StorageErrorKind kind = Kind(code, context);
        string name = Name(code);
        string message = kind switch
        {
            StorageErrorKind.TransferLimitExceeded => $"MEGA {operation}: the transfer quota of the account is used up ({name}).",
            StorageErrorKind.QuotaExceeded => $"MEGA {operation}: the storage quota of the account is used up ({name}).",
            StorageErrorKind.AuthenticationRequired when code == Session => $"MEGA {operation}: the session is no longer valid ({name}).",
            StorageErrorKind.AuthenticationRequired => $"MEGA {operation}: the e-mail address or the password was not accepted ({name}).",
            _ => $"MEGA {operation} failed with {name}.",
        };

        var exception = new StorageException(kind, message)
        {
            ProviderCode = name,
            ItemId = item is null ? null : new ItemId(item),
            RetryAfter = retryAfter is { } delay && delay >= TimeSpan.Zero ? delay : null,
            IsTransient = kind == StorageErrorKind.TransferLimitExceeded ? retryAfter is not null : kind.IsTransient(),
        };
        return exception;
    }
}
