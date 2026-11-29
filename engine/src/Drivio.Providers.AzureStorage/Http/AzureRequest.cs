using System.Globalization;
using System.Text;

namespace Drivio.Providers.AzureStorage.Http;

/// <summary>
/// One REST request before it is signed: method, resource, query parameters, headers and body. The same
/// values are used to build the HTTP message and the string to sign, so that both always agree.
/// </summary>
internal sealed class AzureRequest
{
    private readonly List<KeyValuePair<string, string>> _query = [];
    private readonly List<KeyValuePair<string, string>> _headers = [];

    /// <param name="method">The HTTP method.</param>
    /// <param name="container">The container or share; <c>null</c> for a request on the account itself.</param>
    /// <param name="path">The path inside the container, not encoded, without a leading '/'; empty for the container itself.</param>
    public AzureRequest(HttpMethod method, string? container, string path = "")
    {
        Method = method;
        Container = container;
        Path = path;
    }

    public HttpMethod Method { get; }

    public string? Container { get; }

    public string Path { get; }

    public IReadOnlyList<KeyValuePair<string, string>> Query => _query;

    /// <summary>Every <c>x-ms-</c> header, names in lower case.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Headers => _headers;

    public string? IfMatch { get; set; }

    public string? IfNoneMatch { get; set; }

    /// <summary>The <c>Content-Type</c> of the body; <c>null</c> sends none.</summary>
    public string? ContentType { get; set; }

    /// <summary>The <c>Content-MD5</c> of the body (Base64); <c>null</c> sends none.</summary>
    public string? ContentMd5 { get; set; }

    /// <summary>A small body that can be sent again (XML); <c>null</c> when there is none or <see cref="Stream"/> is used.</summary>
    public byte[]? Body { get; set; }

    /// <summary>A body read from a stream; sent once.</summary>
    public UploadBody? Stream { get; set; }

    /// <summary>Whether the request can be repeated unchanged (no body, or a body held in memory).</summary>
    public bool IsRepeatable => Stream is null;

    /// <summary>The number of bytes of the body.</summary>
    public long ContentLength => Body?.LongLength ?? Stream?.Length ?? 0;

    /// <summary>Adds a query parameter (decoded name and value).</summary>
    public AzureRequest WithQuery(string name, string? value)
    {
        if (value is not null)
        {
            _query.Add(new KeyValuePair<string, string>(name, value));
        }

        return this;
    }

    /// <summary>Adds an <c>x-ms-</c> header; <c>null</c> values are left out.</summary>
    public AzureRequest WithHeader(string name, string? value)
    {
        if (value is not null)
        {
            _headers.Add(new KeyValuePair<string, string>(name.ToLowerInvariant(), value));
        }

        return this;
    }

    /// <summary>Adds the <c>x-ms-meta-</c> headers of user metadata.</summary>
    public AzureRequest WithMetadata(IEnumerable<KeyValuePair<string, string>>? metadata)
    {
        if (metadata is not null)
        {
            foreach ((string name, string value) in metadata)
            {
                WithHeader("x-ms-meta-" + name, value);
            }
        }

        return this;
    }

    /// <summary>Adds an <c>x-ms-range</c> header for <c>[offset, offset + length)</c>, open-ended without a length.</summary>
    public AzureRequest WithRange(long offset, long? length) =>
        WithHeader("x-ms-range", length is { } count
            ? string.Create(CultureInfo.InvariantCulture, $"bytes={offset}-{offset + count - 1}")
            : string.Create(CultureInfo.InvariantCulture, $"bytes={offset}-"));

    /// <summary>Sets a UTF-8 XML body.</summary>
    public AzureRequest WithXml(string xml)
    {
        Body = Encoding.UTF8.GetBytes(xml);
        ContentType = "application/xml; charset=utf-8";
        return this;
    }

    /// <summary>The value of a header added with <see cref="WithHeader"/>, or <c>null</c>.</summary>
    public string? GetHeader(string name)
    {
        foreach ((string key, string value) in _headers)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }
        }

        return null;
    }

    /// <summary>The method and the kind of resource, for diagnostics; never the path or the query values.</summary>
    public string Describe()
    {
        string? restype = null;
        string? comp = null;
        foreach ((string name, string value) in _query)
        {
            if (name == "restype")
            {
                restype = value;
            }
            else if (name == "comp")
            {
                comp = value;
            }
        }

        string target = Container is null ? "account" : Path.Length == 0 ? "container" : "item";
        return Method.Method + " " + target + (restype is null ? string.Empty : " restype=" + restype) + (comp is null ? string.Empty : " comp=" + comp);
    }
}
