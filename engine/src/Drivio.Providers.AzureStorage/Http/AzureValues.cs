using System.Globalization;
using Drivio.Core.Storage;

namespace Drivio.Providers.AzureStorage.Http;

/// <summary>Conversions of the value formats the services use: entity tags, HTTP and ISO 8601 times, digests.</summary>
internal static class AzureValues
{
    /// <summary>An entity tag without its quotes; <c>null</c> for an empty one.</summary>
    public static string? NormalizeETag(string? etag) => string.IsNullOrWhiteSpace(etag) ? null : etag.Trim().Trim('"');

    /// <summary>An entity tag in the quoted form conditional headers need.</summary>
    public static string QuoteETag(string etag) => etag.StartsWith('"') ? etag : "\"" + etag + "\"";

    /// <summary>Parses an HTTP date (RFC 1123, <c>Sun, 06 Nov 1994 08:49:37 GMT</c>) or an ISO 8601 time.</summary>
    public static DateTimeOffset? ParseHttpDate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return DateTimeOffset.TryParseExact(text.Trim(), "r", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset value)
            || DateTimeOffset.TryParse(text.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value)
            ? value.ToUniversalTime()
            : null;
    }

    /// <summary>Parses an ISO 8601 time such as <c>2017-05-10T17:52:40.9705799Z</c>.</summary>
    public static DateTimeOffset? ParseIsoTime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return DateTimeOffset.TryParse(text.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset value)
            ? value.ToUniversalTime()
            : null;
    }

    /// <summary>Formats a time as the services expect it in SMB property headers and in the kept modification time: UTC, seven fractional digits.</summary>
    public static string FormatIsoTime(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    /// <summary>The MD5 digest of a Base64 <c>Content-MD5</c> value as a content hash; <c>null</c> when absent or malformed.</summary>
    public static ContentHash? Md5FromBase64(string? base64)
    {
        if (string.IsNullOrWhiteSpace(base64))
        {
            return null;
        }

        Span<byte> buffer = stackalloc byte[24];
        return Convert.TryFromBase64String(base64.Trim(), buffer, out int written) && written == 16
            ? new ContentHash(HashAlgorithms.Md5, Convert.ToHexStringLower(buffer[..16]))
            : null;
    }

    /// <summary>The Base64 form of an MD5 content hash (for <c>Content-MD5</c> headers); <c>null</c> for other algorithms.</summary>
    public static string? Md5ToBase64(ContentHash? hash)
    {
        if (hash is not { Algorithm: HashAlgorithms.Md5 } md5 || md5.Value.Length != 32)
        {
            return null;
        }

        try
        {
            return Convert.ToBase64String(Convert.FromHexString(md5.Value));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>A whole number in invariant notation, or <c>null</c>.</summary>
    public static long? ParseLong(string? text) =>
        long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long value) ? value : null;
}
