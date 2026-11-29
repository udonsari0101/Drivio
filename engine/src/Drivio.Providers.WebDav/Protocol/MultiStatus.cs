using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace Drivio.Providers.WebDav.Protocol;

/// <summary>One <c>response</c> element of a multistatus body.</summary>
internal sealed class DavResponse
{
    /// <summary>The href as sent.</summary>
    public required string Href { get; init; }

    /// <summary>The decoded absolute path without trailing slash ("/" for the server root).</summary>
    public required string Path { get; init; }

    /// <summary>The status of the response as a whole (used by DELETE, MOVE and COPY multistatus); <c>null</c> when the response carries propstats.</summary>
    public int? Status { get; init; }

    /// <summary>The properties reported inside a 2xx propstat, by name.</summary>
    public required IReadOnlyDictionary<XName, XElement> Properties { get; init; }

    /// <summary>The status of every property mentioned in any propstat.</summary>
    public required IReadOnlyDictionary<XName, int> PropertyStatus { get; init; }

    /// <summary>The response description, when the server sent one.</summary>
    public string? Description { get; init; }

    /// <summary>Whether <c>resourcetype</c> contains <c>collection</c>.</summary>
    public bool IsCollection =>
        Properties.TryGetValue(DavNames.ResourceType, out XElement? type) && type.Element(DavNames.Collection) is not null;

    /// <summary>The text of a property, or <c>null</c> when absent or empty.</summary>
    public string? GetText(XName name)
    {
        if (!Properties.TryGetValue(name, out XElement? element))
        {
            return null;
        }

        string value = element.Value.Trim();
        return value.Length == 0 ? null : value;
    }

    /// <summary>A property element, or <c>null</c>.</summary>
    public XElement? Get(XName name) => Properties.TryGetValue(name, out XElement? element) ? element : null;

    /// <summary>Builds the record from one <c>response</c> element.</summary>
    public static DavResponse Parse(XElement response, HrefDecoder decoder, string requestPath, out bool learnedUnencoded)
    {
        string href = response.Element(DavNames.Href)?.Value ?? string.Empty;
        string path = HrefDecoder.TrimTrailingSlash(decoder.Decode(href, requestPath, out learnedUnencoded));
        var properties = new Dictionary<XName, XElement>();
        var statuses = new Dictionary<XName, int>();
        foreach (XElement propStat in response.Elements(DavNames.PropStat))
        {
            int status = ParseStatusLine(propStat.Element(DavNames.Status)?.Value) ?? 200;
            foreach (XElement property in propStat.Elements(DavNames.Prop).Elements())
            {
                statuses[property.Name] = status;
                if (status is >= 200 and < 300)
                {
                    properties.TryAdd(property.Name, property);
                }
            }
        }

        return new DavResponse
        {
            Href = href,
            Path = path,
            Status = ParseStatusLine(response.Element(DavNames.Status)?.Value),
            Properties = properties,
            PropertyStatus = statuses,
            Description = response.Element(DavNames.ResponseDescription)?.Value.Trim(),
        };
    }

    /// <summary>Reads the code of an HTTP status line such as "HTTP/1.1 404 Not Found".</summary>
    public static int? ParseStatusLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        string[] parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (string part in parts)
        {
            if (part.Length == 3 && int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out int code))
            {
                return code;
            }
        }

        return null;
    }
}

/// <summary>
/// Reads the <c>response</c> elements of a multistatus body one by one, so that a listing of thousands of
/// entries is never held as one document.
/// </summary>
internal sealed class MultiStatusReader : IDisposable
{
    private static readonly XmlReaderSettings Settings = new()
    {
        Async = true,
        DtdProcessing = DtdProcessing.Ignore,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        IgnoreWhitespace = true,
        CheckCharacters = false,
        CloseInput = false,
    };

    private readonly XmlReader _reader;
    private bool _started;

    public MultiStatusReader(Stream stream)
    {
        _reader = XmlReader.Create(stream, Settings);
    }

    /// <summary>Returns the next <c>response</c> element, or <c>null</c> after the last one.</summary>
    /// <exception cref="XmlException">The body is not well-formed.</exception>
    public async Task<XElement?> ReadNextAsync()
    {
        if (!_started)
        {
            _started = true;
            await _reader.MoveToContentAsync().ConfigureAwait(false);
            if (_reader.NodeType == XmlNodeType.Element
                && _reader.LocalName == "multistatus"
                && _reader.NamespaceURI == DavNames.Dav.NamespaceName)
            {
                await _reader.ReadAsync().ConfigureAwait(false);
            }
        }

        while (!_reader.EOF)
        {
            if (_reader.NodeType == XmlNodeType.Element
                && _reader.LocalName == "response"
                && _reader.NamespaceURI == DavNames.Dav.NamespaceName)
            {
                return (XElement)await XNode.ReadFromAsync(_reader, CancellationToken.None).ConfigureAwait(false);
            }

            if (!await _reader.ReadAsync().ConfigureAwait(false))
            {
                break;
            }
        }

        return null;
    }

    public void Dispose() => _reader.Dispose();
}
