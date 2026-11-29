using System.Globalization;

namespace Drivio.Providers.Swift.Protocol;

/// <summary>Times and metadata values as Swift writes them.</summary>
internal static class SwiftMetadata
{
    /// <summary>The full header name of the kept modification time.</summary>
    public const string ModifiedTimeHeader = SwiftConstants.ObjectMetaPrefix + SwiftConstants.ModifiedTimeMetadata;

    /// <summary>The headers that an object POST replaces and that must be sent again to keep them.</summary>
    public static readonly string[] PostReplacedHeaders = ["Content-Disposition", "Content-Encoding", "X-Delete-At", "X-Object-Manifest"];

    /// <summary>Reads a kept modification time: seconds since 1970-01-01 UTC with an optional fraction.</summary>
    public static DateTimeOffset? ParseModifiedTime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (decimal.TryParse(text.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal seconds)
            && seconds >= 0 && seconds < 253_402_300_800m)
        {
            return TruncateToSeconds(DateTimeOffset.UnixEpoch.AddTicks((long)(seconds * TimeSpan.TicksPerSecond)));
        }

        return null;
    }

    /// <summary>The text written to the modification-time metadata entry.</summary>
    public static string FormatModifiedTime(DateTimeOffset value)
    {
        long ticks = value.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks;
        decimal seconds = (decimal)ticks / TimeSpan.TicksPerSecond;
        return seconds.ToString("0.#########", CultureInfo.InvariantCulture);
    }

    /// <summary>Reads the <c>last_modified</c> of a listing entry (<c>2016-03-18T09:49:17.123456</c>, UTC without zone).</summary>
    public static DateTimeOffset? ParseListingTime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return DateTimeOffset.TryParse(text.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset parsed)
            ? TruncateToSeconds(parsed)
            : null;
    }

    /// <summary>Reads a Keystone time (<c>2018-01-15T08:05:05Z</c>, optionally with a fraction or an offset).</summary>
    public static DateTimeOffset? ParseIdentityTime(string? text) => text is null
        ? null
        : DateTimeOffset.TryParse(text.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset parsed)
            ? parsed
            : null;

    /// <summary>A time cut to whole seconds, the resolution the provider reports.</summary>
    public static DateTimeOffset TruncateToSeconds(DateTimeOffset value) =>
        new(value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero);

    /// <summary>
    /// Splits a listed content type from the parameter older releases append to manifests
    /// (<c>;swift_bytes=N</c>): returns the clean type and the size the parameter names.
    /// </summary>
    public static (string? ContentType, long? SwiftBytes) SplitContentType(string? contentType)
    {
        if (string.IsNullOrEmpty(contentType))
        {
            return (null, null);
        }

        int index = contentType.IndexOf(";swift_bytes=", StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return (contentType, null);
        }

        string rest = contentType[(index + ";swift_bytes=".Length)..];
        int end = rest.IndexOf(';', StringComparison.Ordinal);
        string number = end < 0 ? rest : rest[..end];
        long? bytes = long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out long value) ? value : null;
        string clean = contentType[..index] + (end < 0 ? string.Empty : rest[end..]);
        return (clean.Length == 0 ? null : clean, bytes);
    }

    /// <summary>Whether a content type is the folder-marker type (parameters ignored).</summary>
    public static bool IsDirectoryType(string? contentType)
    {
        if (contentType is null)
        {
            return false;
        }

        int semicolon = contentType.IndexOf(';', StringComparison.Ordinal);
        string bare = (semicolon < 0 ? contentType : contentType[..semicolon]).Trim();
        return string.Equals(bare, SwiftConstants.DirectoryContentType, StringComparison.OrdinalIgnoreCase);
    }
}
