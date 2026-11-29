using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Drivio.Core.Providers;

/// <summary>One alternate server address of an <see cref="ProviderFieldKind.AddressList"/> field.</summary>
/// <param name="Host">Host name, IPv4 address or IPv6 address (without brackets). Not empty.</param>
/// <param name="Port">TCP port 1-65535, or <c>null</c> to use the port of the primary address.</param>
/// <param name="Secure">Whether this address uses the secure scheme, or <c>null</c> to follow the primary address.</param>
/// <remarks>An alternate address shares the path, the credentials and every other setting of the primary address.</remarks>
public sealed record AddressEntry(string Host, int? Port = null, bool? Secure = null);

/// <summary>
/// The text encoding of an <see cref="ProviderFieldKind.AddressList"/> value. Pure.
/// </summary>
/// <remarks>
/// One entry per line (line feed). An entry is <c>[secure://|plain://]host[:port]</c>; an IPv6 address is
/// written in square brackets. Empty lines are ignored. Example: <c>secure://nas.example.net:5006</c>.
/// </remarks>
public static class AddressList
{
    private const string SecurePrefix = "secure://";
    private const string PlainPrefix = "plain://";

    /// <summary>Encodes entries into the value text; an empty sequence gives an empty string.</summary>
    /// <exception cref="ArgumentException">An entry has an empty host or a port outside 1-65535.</exception>
    public static string Format(IEnumerable<AddressEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var builder = new StringBuilder();
        foreach (AddressEntry entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Host) || entry.Port is < 1 or > 65535)
            {
                throw new ArgumentException("An address needs a host and a port between 1 and 65535.", nameof(entries));
            }

            if (builder.Length > 0)
            {
                builder.Append('\n');
            }

            if (entry.Secure is { } secure)
            {
                builder.Append(secure ? SecurePrefix : PlainPrefix);
            }

            string host = entry.Host.Trim();
            builder.Append(host.Contains(':') ? "[" + host + "]" : host);
            if (entry.Port is { } port)
            {
                builder.Append(':').Append(port.ToString(CultureInfo.InvariantCulture));
            }
        }

        return builder.ToString();
    }

    /// <summary>Decodes a value text. <c>null</c> or empty gives an empty list.</summary>
    /// <exception cref="FormatException">A line is not a valid entry.</exception>
    public static IReadOnlyList<AddressEntry> Parse(string? value)
    {
        if (!TryParse(value, out IReadOnlyList<AddressEntry>? entries))
        {
            throw new FormatException("The value is not a valid address list.");
        }

        return entries;
    }

    /// <summary>Decodes a value text without throwing. <c>null</c> or empty succeeds with an empty list.</summary>
    public static bool TryParse(string? value, [NotNullWhen(true)] out IReadOnlyList<AddressEntry>? entries)
    {
        var result = new List<AddressEntry>();
        entries = result;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        foreach (string rawLine in value.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (!TryParseEntry(line, out AddressEntry? entry))
            {
                entries = null;
                return false;
            }

            result.Add(entry);
        }

        return true;
    }

    private static bool TryParseEntry(string line, [NotNullWhen(true)] out AddressEntry? entry)
    {
        entry = null;
        bool? secure = null;
        if (line.StartsWith(SecurePrefix, StringComparison.OrdinalIgnoreCase))
        {
            secure = true;
            line = line[SecurePrefix.Length..];
        }
        else if (line.StartsWith(PlainPrefix, StringComparison.OrdinalIgnoreCase))
        {
            secure = false;
            line = line[PlainPrefix.Length..];
        }

        string host;
        string? portText = null;
        if (line.StartsWith('['))
        {
            int close = line.IndexOf(']', StringComparison.Ordinal);
            if (close < 2)
            {
                return false;
            }

            host = line[1..close];
            string rest = line[(close + 1)..];
            if (rest.Length > 0)
            {
                if (rest[0] != ':')
                {
                    return false;
                }

                portText = rest[1..];
            }
        }
        else
        {
            int colon = line.LastIndexOf(':');
            if (colon >= 0)
            {
                if (line.IndexOf(':', StringComparison.Ordinal) != colon)
                {
                    return false;
                }

                host = line[..colon];
                portText = line[(colon + 1)..];
            }
            else
            {
                host = line;
            }
        }

        if (host.Length == 0 || host.Any(c => char.IsWhiteSpace(c) || c is '/' or '\\' or '@' or '?' or '#'))
        {
            return false;
        }

        int? port = null;
        if (portText is not null)
        {
            if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) || parsed is < 1 or > 65535)
            {
                return false;
            }

            port = parsed;
        }

        entry = new AddressEntry(host, port, secure);
        return true;
    }
}

/// <summary>
/// A folder of a remote store chosen in the folder browser or resolved from a pasted link: the value of a
/// <see cref="ProviderFieldKind.RemoteFolder"/> field.
/// </summary>
public sealed record RemoteFolderLink
{
    /// <summary>The provider's identifier of the folder. Opaque to everything but the provider family that produced it.</summary>
    public required string Id { get; init; }

    /// <summary>The folder's name, for display in the form and as a default drive name.</summary>
    public required string Name { get; init; }

    /// <summary>The <see cref="RemoteFolderSource.Key"/> of the browser tab the folder was found under (a sub-kind key such as <c>shared-drives</c>); <c>null</c> when unknown.</summary>
    public string? Source { get; init; }

    /// <summary>Identifier of the container the folder lives in when the account spans several (shared drive, remote drive of a shared item); <c>null</c> for the account's own space.</summary>
    public string? ContainerId { get; init; }

    /// <summary>Address of the folder in the service's web interface, when known.</summary>
    public string? WebUrl { get; init; }

    /// <summary>
    /// Encodes the link as the text stored for the field: a compact JSON object with the members
    /// <c>id</c>, <c>name</c>, <c>source</c>, <c>container</c> and <c>url</c> (absent members omitted).
    /// </summary>
    public string ToSettingValue()
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("id", Id);
            writer.WriteString("name", Name);
            if (Source is not null)
            {
                writer.WriteString("source", Source);
            }

            if (ContainerId is not null)
            {
                writer.WriteString("container", ContainerId);
            }

            if (WebUrl is not null)
            {
                writer.WriteString("url", WebUrl);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length));
    }

    /// <summary>Decodes a stored value. Returns <c>false</c> for <c>null</c>, empty or malformed text and for a link without an id.</summary>
    public static bool TryParse(string? value, [NotNullWhen(true)] out RemoteFolderLink? link)
    {
        link = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(value);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            string? id = GetString(root, "id");
            if (string.IsNullOrEmpty(id))
            {
                return false;
            }

            link = new RemoteFolderLink
            {
                Id = id,
                Name = GetString(root, "name") ?? string.Empty,
                Source = GetString(root, "source"),
                ContainerId = GetString(root, "container"),
                WebUrl = GetString(root, "url"),
            };
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
}
