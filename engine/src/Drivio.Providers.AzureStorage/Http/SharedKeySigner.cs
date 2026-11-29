using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Drivio.Providers.AzureStorage.Http;

/// <summary>
/// The standard HTTP headers that take part in a Shared Key signature, each as the exact text sent (or
/// <c>null</c> when the header is absent).
/// </summary>
internal sealed record SignedStandardHeaders
{
    /// <summary>An instance without any standard header.</summary>
    public static SignedStandardHeaders None { get; } = new();

    public string? ContentEncoding { get; init; }

    public string? ContentLanguage { get; init; }

    /// <summary>The body length; zero and <c>null</c> both sign as an empty line (service version 2015-02-21 and later).</summary>
    public long? ContentLength { get; init; }

    public string? ContentMd5 { get; init; }

    public string? ContentType { get; init; }

    /// <summary>The <c>Date</c> header; empty when <c>x-ms-date</c> is used, as here.</summary>
    public string? Date { get; init; }

    public string? IfModifiedSince { get; init; }

    public string? IfMatch { get; init; }

    public string? IfNoneMatch { get; init; }

    public string? IfUnmodifiedSince { get; init; }

    /// <summary>The <c>Range</c> header; empty when <c>x-ms-range</c> is used, as here.</summary>
    public string? Range { get; init; }
}

/// <summary>
/// Shared Key authorization of the Blob, Queue and File services (version 2009-09-19 and later): the string to
/// sign built from the verb, the standard headers, the canonicalized <c>x-ms-</c> headers and the
/// canonicalized resource, signed with HMAC-SHA256 under the decoded account key.
/// </summary>
/// <remarks>Pure; every member is thread-safe. Built from the public "Authorize with Shared Key" documentation.</remarks>
internal static class SharedKeySigner
{
    /// <summary>The scheme of the <c>Authorization</c> header.</summary>
    public const string Scheme = "SharedKey";

    /// <summary>
    /// Builds the string to sign:
    /// <c>VERB \n Content-Encoding \n Content-Language \n Content-Length \n Content-MD5 \n Content-Type \n Date \n
    /// If-Modified-Since \n If-Match \n If-None-Match \n If-Unmodified-Since \n Range \n CanonicalizedHeaders CanonicalizedResource</c>.
    /// </summary>
    /// <param name="verb">The HTTP method, upper-case.</param>
    /// <param name="standard">The standard headers as sent.</param>
    /// <param name="headers">Every request header; those starting with <c>x-ms-</c> are canonicalized, the rest ignored.</param>
    /// <param name="account">The account name.</param>
    /// <param name="encodedPath">The request path exactly as encoded in the request line, starting with '/'.</param>
    /// <param name="query">The query parameters with their decoded names and values.</param>
    public static string BuildStringToSign(
        string verb,
        SignedStandardHeaders standard,
        IEnumerable<KeyValuePair<string, string>> headers,
        string account,
        string encodedPath,
        IEnumerable<KeyValuePair<string, string>> query)
    {
        ArgumentNullException.ThrowIfNull(verb);
        ArgumentNullException.ThrowIfNull(standard);
        var text = new StringBuilder(256);
        text.Append(verb.ToUpperInvariant()).Append('\n')
            .Append(standard.ContentEncoding).Append('\n')
            .Append(standard.ContentLanguage).Append('\n')
            .Append(standard.ContentLength is > 0 ? standard.ContentLength.Value.ToString(CultureInfo.InvariantCulture) : string.Empty).Append('\n')
            .Append(standard.ContentMd5).Append('\n')
            .Append(standard.ContentType).Append('\n')
            .Append(standard.Date).Append('\n')
            .Append(standard.IfModifiedSince).Append('\n')
            .Append(standard.IfMatch).Append('\n')
            .Append(standard.IfNoneMatch).Append('\n')
            .Append(standard.IfUnmodifiedSince).Append('\n')
            .Append(standard.Range).Append('\n');
        text.Append(CanonicalizeHeaders(headers));
        text.Append(CanonicalizeResource(account, encodedPath, query));
        return text.ToString();
    }

    /// <summary>
    /// The canonicalized headers: every <c>x-ms-</c> header with its name in lower case, sorted by name, its
    /// value trimmed and every run of linear white space replaced by one space, as <c>name:value\n</c>.
    /// Several values of one header are joined with commas.
    /// </summary>
    public static string CanonicalizeHeaders(IEnumerable<KeyValuePair<string, string>> headers)
    {
        ArgumentNullException.ThrowIfNull(headers);
        var selected = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        foreach ((string name, string value) in headers)
        {
            string lower = name.Trim().ToLowerInvariant();
            if (!lower.StartsWith("x-ms-", StringComparison.Ordinal))
            {
                continue;
            }

            if (!selected.TryGetValue(lower, out List<string>? values))
            {
                values = [];
                selected[lower] = values;
            }

            values.Add(CollapseWhiteSpace(value));
        }

        var text = new StringBuilder();
        foreach ((string name, List<string> values) in selected)
        {
            text.Append(name).Append(':').Append(string.Join(',', values)).Append('\n');
        }

        return text.ToString();
    }

    /// <summary>
    /// The canonicalized resource: <c>/account</c> followed by the encoded path (a lone '/' when the path is
    /// empty), then for every query parameter, sorted by its lower-case name, <c>\nname:value</c> with the
    /// decoded value; several values of one parameter are sorted and joined with commas.
    /// </summary>
    public static string CanonicalizeResource(string account, string encodedPath, IEnumerable<KeyValuePair<string, string>> query)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(query);
        var text = new StringBuilder(64);
        text.Append('/').Append(account);
        text.Append(string.IsNullOrEmpty(encodedPath) ? "/" : encodedPath);

        var parameters = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        foreach ((string name, string value) in query)
        {
            string lower = name.ToLowerInvariant();
            if (!parameters.TryGetValue(lower, out List<string>? values))
            {
                values = [];
                parameters[lower] = values;
            }

            values.Add(value);
        }

        foreach ((string name, List<string> values) in parameters)
        {
            values.Sort(StringComparer.Ordinal);
            text.Append('\n').Append(name).Append(':').Append(string.Join(',', values));
        }

        return text.ToString();
    }

    /// <summary>The Base64 HMAC-SHA256 of the UTF-8 string to sign under the account key.</summary>
    public static string Sign(ReadOnlySpan<byte> key, string stringToSign)
    {
        ArgumentNullException.ThrowIfNull(stringToSign);
        byte[] data = Encoding.UTF8.GetBytes(stringToSign);
        Span<byte> mac = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(key, data, mac);
        return Convert.ToBase64String(mac);
    }

    /// <summary>The value of the <c>Authorization</c> header: <c>SharedKey account:signature</c>.</summary>
    public static string AuthorizationValue(string account, ReadOnlySpan<byte> key, string stringToSign) =>
        Scheme + " " + account + ":" + Sign(key, stringToSign);

    private static string CollapseWhiteSpace(string value)
    {
        string trimmed = value.Trim();
        if (trimmed.IndexOfAny([' ', '\t', '\r', '\n']) < 0)
        {
            return trimmed;
        }

        var text = new StringBuilder(trimmed.Length);
        bool space = false;
        foreach (char c in trimmed)
        {
            if (c is ' ' or '\t' or '\r' or '\n')
            {
                if (!space)
                {
                    text.Append(' ');
                    space = true;
                }
            }
            else
            {
                text.Append(c);
                space = false;
            }
        }

        return text.ToString();
    }
}
