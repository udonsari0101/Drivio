using System.Globalization;
using System.Xml.Linq;
using Drivio.Core.Storage;

namespace Drivio.Providers.WebDav.Protocol;

/// <summary>An active lock as reported by <c>lockdiscovery</c> or by a LOCK response.</summary>
internal sealed record DavActiveLock(
    string Token,
    LockScope Scope,
    bool Deep,
    string? Owner,
    TimeSpan? Timeout,
    string? LockRootPath);

/// <summary>Parsers for property values.</summary>
internal static class DavProperties
{
    private static readonly string[] HttpDateFormats =
    [
        "r",
        "ddd, d MMM yyyy HH:mm:ss 'GMT'",
        "dddd, dd-MMM-yy HH:mm:ss 'GMT'",
        "ddd MMM d HH:mm:ss yyyy",
    ];

    public static long? ParseLong(string? text) =>
        text is not null && long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long value) ? value : null;

    /// <summary>Parses an HTTP date (RFC 1123 and the two obsolete forms) as UTC.</summary>
    public static DateTimeOffset? ParseHttpDate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        string value = text.Trim();
        if (DateTimeOffset.TryParseExact(value, HttpDateFormats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces, out DateTimeOffset exact))
        {
            return exact.ToUniversalTime();
        }

        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset parsed)
            ? parsed.ToUniversalTime()
            : null;
    }

    /// <summary>Parses an ISO 8601 date such as <c>creationdate</c> as UTC.</summary>
    public static DateTimeOffset? ParseIsoDate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return DateTimeOffset.TryParse(text.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset parsed)
            ? parsed.ToUniversalTime()
            : ParseHttpDate(text);
    }

    /// <summary>Formats a time as an HTTP date (RFC 1123), whole seconds.</summary>
    public static string FormatHttpDate(DateTimeOffset value) =>
        TruncateToSeconds(value).ToString("r", CultureInfo.InvariantCulture);

    public static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        DateTimeOffset utc = value.ToUniversalTime();
        return new DateTimeOffset(utc.Ticks - (utc.Ticks % TimeSpan.TicksPerSecond), TimeSpan.Zero);
    }

    /// <summary>The Windows file attributes of <c>Win32FileAttributes</c> (hexadecimal text).</summary>
    public static int? ParseWin32Attributes(string? text) =>
        text is not null && int.TryParse(text.Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int value) ? value : null;

    /// <summary>The flags an item gets from its Windows attributes.</summary>
    public static ItemFlags FlagsFromWin32Attributes(int attributes)
    {
        ItemFlags flags = ItemFlags.None;
        if ((attributes & 0x1) != 0)
        {
            flags |= ItemFlags.ReadOnly;
        }

        if ((attributes & 0x2) != 0)
        {
            flags |= ItemFlags.Hidden;
        }

        if ((attributes & 0x4) != 0)
        {
            flags |= ItemFlags.System;
        }

        if ((attributes & 0x20) != 0)
        {
            flags |= ItemFlags.ArchiveAttribute;
        }

        return flags;
    }

    /// <summary>
    /// Reads the ownCloud / Nextcloud permission letters: G readable, D deletable, N renameable, V moveable,
    /// W writable (files), C and K create (folders), R re-shareable, S shared.
    /// </summary>
    public static ItemPermissions? ParseOcPermissions(string? text, bool isFolder, out bool shared)
    {
        shared = false;
        if (text is null)
        {
            return null;
        }

        // Every item a listing shows can be read; older servers do not send the G letter at all.
        ItemPermissions permissions = ItemPermissions.Copy | ItemPermissions.Read;
        if (isFolder)
        {
            permissions |= ItemPermissions.ListChildren;
        }

        foreach (char c in text)
        {
            switch (c)
            {
                case 'D':
                    permissions |= ItemPermissions.Delete;
                    break;
                case 'N':
                    permissions |= ItemPermissions.Rename;
                    break;
                case 'V':
                    permissions |= ItemPermissions.Move;
                    break;
                case 'W':
                    permissions |= ItemPermissions.Write;
                    break;
                case 'C':
                case 'K':
                    permissions |= ItemPermissions.AddChildren;
                    break;
                case 'R':
                    permissions |= ItemPermissions.Share;
                    break;
                case 'S':
                    shared = true;
                    break;
            }
        }

        return permissions;
    }

    /// <summary>Reads <c>oc:checksums</c>: "SHA1:hex MD5:hex ADLER32:hex".</summary>
    public static IReadOnlyList<ContentHash> ParseOcChecksums(XElement? checksums)
    {
        if (checksums is null)
        {
            return [];
        }

        var result = new List<ContentHash>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string token in checksums.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = token.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0 || colon == token.Length - 1)
            {
                continue;
            }

            string? algorithm = token[..colon].ToUpperInvariant() switch
            {
                "SHA1" => HashAlgorithms.Sha1,
                "MD5" => HashAlgorithms.Md5,
                "SHA256" => HashAlgorithms.Sha256,
                _ => null,
            };
            string value = token[(colon + 1)..].ToLowerInvariant();
            if (algorithm is not null && value.All(Uri.IsHexDigit) && seen.Add(algorithm))
            {
                result.Add(new ContentHash(algorithm, value));
            }
        }

        return result;
    }

    /// <summary>Reads the active locks of a <c>lockdiscovery</c> element (or of a LOCK response's <c>prop</c>).</summary>
    public static IReadOnlyList<DavActiveLock> ParseActiveLocks(XElement? container, HrefDecoder decoder, string requestPath)
    {
        if (container is null)
        {
            return [];
        }

        var locks = new List<DavActiveLock>();
        foreach (XElement active in container.Descendants(DavNames.ActiveLock))
        {
            string? token = active.Element(DavNames.LockToken)?.Element(DavNames.Href)?.Value.Trim()
                ?? active.Element(DavNames.LockToken)?.Value.Trim();
            LockScope scope = active.Element(DavNames.LockScope)?.Element(DavNames.Shared) is not null ? LockScope.Shared : LockScope.Exclusive;
            bool deep = string.Equals(active.Element(DavNames.Depth)?.Value.Trim(), "infinity", StringComparison.OrdinalIgnoreCase);
            string? owner = ParseOwner(active.Element(DavNames.Owner));
            TimeSpan? timeout = ParseTimeout(active.Element(DavNames.Timeout)?.Value);
            string? rootHref = active.Element(DavNames.LockRoot)?.Element(DavNames.Href)?.Value;
            string? root = string.IsNullOrWhiteSpace(rootHref)
                ? null
                : HrefDecoder.TrimTrailingSlash(decoder.Decode(rootHref, requestPath, out _));
            locks.Add(new DavActiveLock(token ?? string.Empty, scope, deep, owner, timeout, root));
        }

        return locks;
    }

    /// <summary>Reads <c>supportedlock</c>: which scopes of write locks the server offers.</summary>
    public static (bool Exclusive, bool Shared) ParseSupportedLock(XElement? supported)
    {
        if (supported is null)
        {
            return (true, true);
        }

        bool exclusive = false;
        bool shared = false;
        foreach (XElement entry in supported.Elements(DavNames.LockEntry))
        {
            XElement? scope = entry.Element(DavNames.LockScope);
            exclusive |= scope?.Element(DavNames.Exclusive) is not null;
            shared |= scope?.Element(DavNames.Shared) is not null;
        }

        return exclusive || shared ? (exclusive, shared) : (true, true);
    }

    /// <summary>Reads a lock timeout: "Second-3600", "Infinite", or a list of both.</summary>
    public static TimeSpan? ParseTimeout(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        foreach (string part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.StartsWith("Second-", StringComparison.OrdinalIgnoreCase)
                && long.TryParse(part.AsSpan(7), NumberStyles.None, CultureInfo.InvariantCulture, out long seconds))
            {
                return TimeSpan.FromSeconds(Math.Min(seconds, (long)TimeSpan.MaxValue.TotalSeconds - 1));
            }
        }

        return null;
    }

    private static string? ParseOwner(XElement? owner)
    {
        if (owner is null)
        {
            return null;
        }

        string text = (owner.Element(DavNames.Href)?.Value ?? owner.Value).Trim();
        return text.Length == 0 ? null : text;
    }
}
