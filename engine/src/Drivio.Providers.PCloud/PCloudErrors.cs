using System.Globalization;
using Drivio.Core.Storage;

namespace Drivio.Providers.PCloud;

/// <summary>What a request was about, so that a result code gets the meaning it has for that request.</summary>
internal enum PCloudErrorContext
{
    /// <summary>An ordinary request about an item.</summary>
    Item = 0,

    /// <summary>A request on the hidden file of an upload session: a missing file means the session is gone.</summary>
    Session = 1,

    /// <summary>A write that replaces an existing file: a name taken by a folder means a wrong item type.</summary>
    Replace = 2,
}

/// <summary>
/// Maps the service's result codes onto the storage error taxonomy. The service answers HTTP 200 with a
/// <c>result</c> member that is 0 on success; the documentation groups the codes by their first digit and
/// lists the codes of each method. Every documented code a method of this provider can return has an entry
/// of its own; the groups give the fall-back for codes the documentation does not list.
/// </summary>
internal static class PCloudErrors
{
    /// <summary>The longest service message kept in a failure.</summary>
    private const int MaxMessageLength = 300;

    /// <summary>The kind of a result code in an ordinary context.</summary>
    /// <param name="code">The <c>result</c> member.</param>
    public static StorageErrorKind KindOf(int code) => code switch
    {
        // "Log in required.", "Log in failed.", and the rejected access token.
        1000 or 2000 or 2094 => StorageErrorKind.AuthenticationRequired,

        // "Invalid or closed file descriptor": the connection that held it is gone; the operation can be repeated.
        1007 => StorageErrorKind.Transient,

        // "Invalid 'folderid' provided." / "Invalid 'fileid' provided." (the trash methods).
        1017 or 1018 => StorageErrorKind.NotFound,

        // "Invalid file/folder name."
        2001 => StorageErrorKind.InvalidName,

        // "A component of parent directory does not exist.", "Directory does not exist.", "File not found.",
        // "Invalid path.", "Invalid or already deleted link.", "Target folder does not exist".
        2002 or 2005 or 2009 or 2010 or 2027 or 2208 => StorageErrorKind.NotFound,

        // "File or folder alredy exists."
        2004 => StorageErrorKind.AlreadyExists,

        // "Folder is not empty."
        2006 => StorageErrorKind.NotEmpty,

        // "User is over quota."
        2008 => StorageErrorKind.QuotaExceeded,

        // "Connection broken."
        2041 => StorageErrorKind.Transient,

        // "Cannot move a folder to a subfolder of itself.", "Can not copy folder into itself.", "... to subfolder of itself".
        2043 or 2206 or 2207 => StorageErrorKind.Conflict,

        // Access denied, cannot delete / rename the root, e-mail verification required, root cannot be shared,
        // shared folder into shared folder, only own items can be shared, active shares, encrypted folder.
        2003 or 2007 or 2014 or 2015 or 2023 or 2026 or 2028 or 2042 or 2119 => StorageErrorKind.AccessDenied,

        // 19xx: a synchronisation issue; safe to repeat later.
        >= 1900 and <= 1999 => StorageErrorKind.Transient,

        // 1xxx: the request was malformed - a defect of this client, not something a retry fixes.
        >= 1000 and <= 1899 => StorageErrorKind.Unknown,

        // 2xxx: an invalid operation or bad data; refused.
        >= 2000 and <= 2999 => StorageErrorKind.AccessDenied,

        // 3xxx: rare failures where retrying does not help.
        >= 3000 and <= 3999 => StorageErrorKind.Unknown,

        // 4xxx: the server refuses for now (too many requests or log-in attempts); retry later.
        >= 4000 and <= 4999 => StorageErrorKind.Throttled,

        // 5xxx: the server cannot answer right now (internal error, no server available); retry later.
        >= 5000 and <= 5999 => StorageErrorKind.Transient,

        // 7xxx: conditions neither the application nor the user caused (blocked or deleted links and content).
        >= 7000 and <= 7999 => StorageErrorKind.ContentUnavailable,
        _ => StorageErrorKind.Unknown,
    };

    /// <summary>The kind of a result code in the given context.</summary>
    public static StorageErrorKind KindOf(int code, PCloudErrorContext context)
    {
        StorageErrorKind kind = KindOf(code);
        return (context, kind) switch
        {
            (PCloudErrorContext.Session, StorageErrorKind.NotFound) => StorageErrorKind.SessionExpired,
            (PCloudErrorContext.Replace, StorageErrorKind.AlreadyExists) => StorageErrorKind.WrongItemType,
            _ => kind,
        };
    }

    /// <summary>Whether a <c>result</c> value means success. 6xxx codes are documented as "not errors" (nothing to do).</summary>
    public static bool IsSuccess(int code) => code == 0 || code is >= 6000 and <= 6999;

    /// <summary>Builds the failure of a result code.</summary>
    /// <param name="code">The <c>result</c> member.</param>
    /// <param name="message">The <c>error</c> member of the answer, when there is one.</param>
    /// <param name="method">The API method, for the diagnostic message.</param>
    /// <param name="context">What the request was about.</param>
    /// <param name="item">The item concerned, when known.</param>
    public static StorageException FromResult(int code, string? message, string method, PCloudErrorContext context, ItemId? item)
    {
        StorageErrorKind kind = KindOf(code, context);
        string text = Trim(message);
        string codeText = code.ToString(CultureInfo.InvariantCulture);
        var exception = new StorageException(
            kind,
            string.Create(CultureInfo.InvariantCulture, $"pCloud {method} failed with result {code}{(text.Length > 0 ? ": " + text : string.Empty)}."))
        {
            ProviderCode = codeText,
            ProviderMessage = text.Length > 0 ? text : null,
            ItemId = item,
        };

        return exception;
    }

    private static string Trim(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return string.Empty;
        }

        string value = message.Trim();
        return value.Length <= MaxMessageLength ? value : value[..MaxMessageLength];
    }
}
