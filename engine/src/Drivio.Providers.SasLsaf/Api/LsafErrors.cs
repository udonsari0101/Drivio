using System.Globalization;
using Drivio.Core.Storage;

namespace Drivio.Providers.SasLsaf.Api;

/// <summary>What a REST request was for; decides how its failures are classified.</summary>
internal enum LsafOperation
{
    LogOn,
    LogOff,
    Properties,
    Children,
    Versions,
    Content,
    CheckOut,
    CheckIn,
    UndoCheckOut,
}

/// <summary>
/// Maps failures of the REST interface to <see cref="StorageException"/>s: the shared HTTP table refined by
/// the service's error code and by what the request was for.
/// </summary>
/// <remarks>
/// Check-out, check-in and undo report every refusal of the service as <see cref="StorageErrorKind.CheckedOut"/>
/// (the contract of <see cref="ICheckOutOperations"/>), except a missing item, a lost sign-in, a proxy demand,
/// throttling and server failures. Elsewhere an error code that names a check-out problem gives
/// <see cref="StorageErrorKind.CheckedOut"/>, one that names a lock gives <see cref="StorageErrorKind.Locked"/>.
/// </remarks>
internal static class LsafErrors
{
    private const int MaxMessageLength = 300;

    /// <summary>Builds the failure for an unsuccessful status.</summary>
    /// <param name="status">The HTTP status of the response.</param>
    /// <param name="envelope">The error envelope of the body.</param>
    /// <param name="operation">What the request was for.</param>
    /// <param name="retryAfter">The parsed <c>Retry-After</c>.</param>
    /// <param name="item">The item concerned, when known.</param>
    public static StorageException Create(int status, LsafErrorEnvelope envelope, LsafOperation operation, TimeSpan? retryAfter, ItemId? item)
    {
        StorageErrorKind kind = Classify(status, envelope, operation, retryAfter is not null);
        string code = envelope.ErrorCode ?? status.ToString(CultureInfo.InvariantCulture);
        return new StorageException(
            kind,
            string.Create(CultureInfo.InvariantCulture, $"The repository interface refused {Describe(operation)} with HTTP {status} ({code})."))
        {
            ProviderCode = code,
            ProviderMessage = Message(envelope),
            RetryAfter = retryAfter is { } wait && wait < TimeSpan.Zero ? TimeSpan.Zero : retryAfter,
            ItemId = item,
        };
    }

    /// <summary>The request in words, for diagnostic messages (no path, no query).</summary>
    public static string Describe(LsafOperation operation) => operation switch
    {
        LsafOperation.LogOn => "the sign-in",
        LsafOperation.LogOff => "the sign-out",
        LsafOperation.Properties => "reading an item's properties",
        LsafOperation.Children => "listing a folder's properties",
        LsafOperation.Versions => "listing the versions of a file",
        LsafOperation.Content => "reading a version",
        LsafOperation.CheckOut => "the check-out",
        LsafOperation.CheckIn => "the check-in",
        LsafOperation.UndoCheckOut => "undoing the check-out",
        _ => "the request",
    };

    private static StorageErrorKind Classify(int status, LsafErrorEnvelope envelope, LsafOperation operation, bool hasRetryAfter)
    {
        StorageErrorKind byStatus = StorageErrorKindExtensions.FromHttpStatus(status, hasRetryAfter);
        bool connectionLevel = byStatus is StorageErrorKind.AuthenticationRequired or StorageErrorKind.ProxyAuthenticationRequired
            or StorageErrorKind.Throttled or StorageErrorKind.Timeout or StorageErrorKind.Transient;
        if (connectionLevel || status >= 500)
        {
            return status >= 500 && byStatus is StorageErrorKind.AccessDenied or StorageErrorKind.Unknown ? StorageErrorKind.Transient : byStatus;
        }

        string code = envelope.ErrorCode?.ToUpperInvariant() ?? string.Empty;
        if (status is 404 or 410 || code.Contains("NOT_FOUND", StringComparison.Ordinal) || code.Contains("NOTFOUND", StringComparison.Ordinal))
        {
            return StorageErrorKind.NotFound;
        }

        if (operation is LsafOperation.CheckOut or LsafOperation.CheckIn or LsafOperation.UndoCheckOut)
        {
            return StorageErrorKind.CheckedOut;
        }

        if (MentionsCheckOut(code))
        {
            return StorageErrorKind.CheckedOut;
        }

        if (code.Contains("LOCK", StringComparison.Ordinal))
        {
            return StorageErrorKind.Locked;
        }

        // 400 for an addressed item means the service could not find it (the shared table's rule for HTTP
        // providers); at sign-in it means the address does not speak this interface.
        return status switch
        {
            400 => operation switch
            {
                LsafOperation.LogOn => StorageErrorKind.NotSupported,
                LsafOperation.LogOff => StorageErrorKind.Unknown,
                _ => StorageErrorKind.NotFound,
            },
            406 or 415 => StorageErrorKind.NotSupported,
            _ => byStatus,
        };
    }

    /// <summary>Whether a code or message talks about check-out or check-in.</summary>
    public static bool MentionsCheckOut(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        string upper = text.ToUpperInvariant();
        return upper.Contains("CHECKED_OUT", StringComparison.Ordinal)
            || upper.Contains("CHECKOUT", StringComparison.Ordinal)
            || upper.Contains("CHECK_OUT", StringComparison.Ordinal)
            || upper.Contains("CHECKED OUT", StringComparison.Ordinal)
            || upper.Contains("CHECK OUT", StringComparison.Ordinal)
            || upper.Contains("CHECKIN", StringComparison.Ordinal)
            || upper.Contains("CHECK_IN", StringComparison.Ordinal)
            || upper.Contains("CHECK IN", StringComparison.Ordinal);
    }

    private static string? Message(LsafErrorEnvelope envelope)
    {
        string? text = envelope.Message;
        if (!string.IsNullOrWhiteSpace(envelope.Remediation))
        {
            text = string.IsNullOrWhiteSpace(text) ? envelope.Remediation : text.TrimEnd() + " " + envelope.Remediation;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        text = text.Trim();
        return text.Length <= MaxMessageLength ? text : text[..MaxMessageLength];
    }
}
