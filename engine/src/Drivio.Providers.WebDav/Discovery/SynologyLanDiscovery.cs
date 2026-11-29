using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Drivio.Providers.WebDav.Discovery;

/// <summary>A locally advertised NAS address. Discovery does not establish that its WebDAV server is enabled.</summary>
public sealed class SynologyLanDevice
{
    private readonly string _unverifiedSource;

    /// <summary>Creates a device found on the local network.</summary>
    public SynologyLanDevice(IPAddress address, string name, string? model, bool manufacturerVerified = true)
        : this(address, name, model, manufacturerVerified, "Bonjour")
    {
    }

    internal SynologyLanDevice(IPAddress address, string name, string? model, bool manufacturerVerified, string unverifiedSource)
    {
        Address = address;
        Name = name;
        Model = model;
        ManufacturerVerified = manufacturerVerified;
        _unverifiedSource = unverifiedSource;
    }

    /// <summary>The IPv4 address that sent the discovery response and hosted the device description.</summary>
    public IPAddress Address { get; }

    /// <summary>The device's advertised display name, or its address when no safe name was given.</summary>
    public string Name { get; }

    /// <summary>The optional model name from the device description.</summary>
    public string? Model { get; }

    /// <summary>True only when an SSDP device description identified the manufacturer.</summary>
    public bool ManufacturerVerified { get; }

    /// <summary>The address and advertised name for a chooser; never a connection instruction.</summary>
    public string DisplayText => ManufacturerVerified
        ? string.Equals(Name, Address.ToString(), StringComparison.Ordinal) ? Name : $"{Name} ({Address})"
        : $"{Name} ({Address}, {_unverifiedSource})";
}

/// <summary>Finds NAS devices on the local network without contacting an account or management server.</summary>
public interface ISynologyLanDiscovery
{
    /// <summary>Returns manufacturer-checked SSDP devices and unverified LAN address hints for explicit user selection.</summary>
    Task<IReadOnlyList<SynologyLanDevice>> DiscoverAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Uses bounded SSDP, Bonjour DNS-SD and Synology Assistant discovery. SSDP descriptions identify the manufacturer;
/// the other replies are address hints. Discovery sends no credentials and does not probe WebDAV ports.
/// </summary>
public sealed class SynologyLanDiscovery : ISynologyLanDiscovery
{
    private const int MaxResponses = 32;
    private const int MaxPacketBytes = 8192;
    private const int MaxDescriptionBytes = 65536;
    private static readonly IPEndPoint MulticastEndpoint = new(IPAddress.Parse("239.255.255.250"), 1900);
    private static readonly byte[] SearchRequest = Encoding.ASCII.GetBytes(
        "M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 1\r\nST: ssdp:all\r\nUSER-AGENT: Windows/10.0 UPnP/1.1 Drivio/0.1\r\n\r\n");
    private static readonly HttpClient SharedClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        AutomaticDecompression = DecompressionMethods.None,
    }) { Timeout = TimeSpan.FromSeconds(3) };

    private readonly HttpClient _client;
    private readonly IPEndPoint _searchEndpoint;
    private readonly TimeSpan _responseWindow;
    private readonly bool _allowLoopback;
    private readonly BonjourWebDavDiscovery? _bonjour;
    private readonly SynologyAssistantDiscovery? _assistant;

    /// <summary>Creates a discovery client that sends one local SSDP search when called.</summary>
    public SynologyLanDiscovery()
        : this(SharedClient, MulticastEndpoint, TimeSpan.FromSeconds(2), allowLoopback: false,
            new BonjourWebDavDiscovery(), new SynologyAssistantDiscovery())
    {
    }

    internal SynologyLanDiscovery(HttpClient client, IPEndPoint searchEndpoint, TimeSpan responseWindow, bool allowLoopback)
        : this(client, searchEndpoint, responseWindow, allowLoopback, bonjour: null)
    {
    }

    internal SynologyLanDiscovery(HttpClient client, IPEndPoint searchEndpoint, TimeSpan responseWindow,
        bool allowLoopback, BonjourWebDavDiscovery? bonjour, SynologyAssistantDiscovery? assistant = null)
    {
        _client = client;
        _searchEndpoint = searchEndpoint;
        _responseWindow = responseWindow;
        _allowLoopback = allowLoopback;
        _bonjour = bonjour;
        _assistant = assistant;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SynologyLanDevice>> DiscoverAsync(CancellationToken cancellationToken = default)
    {
        var searches = new List<Task<DiscoveryResult>> { TryDiscoveryAsync(DiscoverSsdpAsync, cancellationToken) };
        if (_assistant is not null)
            searches.Add(TryDiscoveryAsync(_assistant.DiscoverAsync, cancellationToken));
        if (_bonjour is not null)
            searches.Add(TryDiscoveryAsync(_bonjour.DiscoverAsync, cancellationToken));

        DiscoveryResult[] results = await Task.WhenAll(searches).ConfigureAwait(false);
        if (results.All(result => result.Error is not null))
            throw results[0].Error!;

        // Prefer the manufacturer-checked result and keep independent protocols usable when a port is unavailable.
        return [.. results.SelectMany(result => result.Devices).DistinctBy(device => device.Address)
            .OrderBy(device => device.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(device => device.Address.ToString(), StringComparer.Ordinal)];
    }

    private static async Task<DiscoveryResult> TryDiscoveryAsync(
        Func<CancellationToken, Task<IReadOnlyList<SynologyLanDevice>>> search, CancellationToken cancellationToken)
    {
        try
        {
            return new(await search(cancellationToken).ConfigureAwait(false), null);
        }
        catch (SocketException exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new([], exception);
        }
    }

    private sealed record DiscoveryResult(IReadOnlyList<SynologyLanDevice> Devices, SocketException? Error);

    private async Task<IReadOnlyList<SynologyLanDevice>> DiscoverSsdpAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var locations = new Dictionary<string, (Uri Location, IPAddress Address)>(StringComparer.Ordinal);
        using (var udp = new UdpClient(AddressFamily.InterNetwork))
        {
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
            udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 1);
            await udp.SendAsync(SearchRequest, _searchEndpoint, cancellationToken).ConfigureAwait(false);

            using var window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            window.CancelAfter(_responseWindow);
            while (locations.Count < MaxResponses)
            {
                UdpReceiveResult response;
                try
                {
                    response = await udp.ReceiveAsync(window.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                if (!IsPrivateAddress(response.RemoteEndPoint.Address, _allowLoopback)
                    || response.Buffer.Length > MaxPacketBytes
                    || !TryReadLocation(response.Buffer, response.RemoteEndPoint.Address, out Uri? location))
                {
                    continue;
                }

                if (location is not null)
                {
                    locations.TryAdd(location.AbsoluteUri, (location, response.RemoteEndPoint.Address));
                }
            }
        }

        // A LAN sender controls the description URL. Read only a bounded XML document at that sender's own IP.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        var devices = new List<SynologyLanDevice>();
        var rejectedAddresses = new HashSet<IPAddress>();
        (Uri Location, IPAddress Address)[] descriptions = [.. locations.Values];
        for (int index = 0; index < descriptions.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (Uri location, IPAddress address) = descriptions[index];
            SynologyLanDevice? device;
            try
            {
                device = await ReadDescriptionAsync(location, address, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // A later description for a previously accepted IP might disagree. Do not offer an IP
                // whose complete set of advertised descriptions could not be checked before the deadline.
                foreach (var remaining in descriptions[index..])
                    rejectedAddresses.Add(remaining.Address);
                break;
            }

            if (device is null)
                rejectedAddresses.Add(address);
            else
                devices.Add(device);
        }

        // Multiple UPnP services on one NAS normally answer separately. A conflicting name for one IP is
        // ambiguous, so do not show that IP as a trustworthy choice.
        return [.. devices.GroupBy(device => device.Address)
            .Where(group => !rejectedAddresses.Contains(group.Key))
            .Where(group => group.Select(device => device.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
            .Select(group => group.First())
            .OrderBy(device => device.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(device => device.Address.ToString(), StringComparer.Ordinal)];
    }

    internal static bool TryReadLocation(ReadOnlySpan<byte> packet, IPAddress sender, out Uri? location)
    {
        location = null;
        if (packet.Length is 0 or > MaxPacketBytes)
        {
            return false;
        }

        string text = Encoding.ASCII.GetString(packet);
        string[] lines = text.Split("\r\n", StringSplitOptions.None);
        if (lines.Length < 4 || !text.Contains("\r\n\r\n", StringComparison.Ordinal)
            || !string.Equals(lines[0], "HTTP/1.1 200 OK", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string? value = null;
        string? searchTarget = null;
        string? uniqueName = null;
        foreach (string line in lines.Skip(1))
        {
            if (line.Length == 0)
            {
                break;
            }

            int colon = line.IndexOf(':');
            if (colon < 1)
            {
                return false;
            }

            if (line[..colon].Equals("LOCATION", StringComparison.OrdinalIgnoreCase))
            {
                if (value is not null)
                {
                    return false;
                }

                value = line[(colon + 1)..].Trim();
            }
            else if (line[..colon].Equals("ST", StringComparison.OrdinalIgnoreCase))
            {
                searchTarget = line[(colon + 1)..].Trim();
            }
            else if (line[..colon].Equals("USN", StringComparison.OrdinalIgnoreCase))
            {
                uniqueName = line[(colon + 1)..].Trim();
            }
        }

        if (value is null || value.Length > 2048 || string.IsNullOrWhiteSpace(searchTarget)
            || string.IsNullOrWhiteSpace(uniqueName) || uniqueName.Length > 512
            || !Uri.TryCreate(value, UriKind.Absolute, out Uri? parsed)
            || parsed.Scheme != Uri.UriSchemeHttp || parsed.HostNameType != UriHostNameType.IPv4
            || parsed.UserInfo.Length > 0 || parsed.Fragment.Length > 0
            || !IPAddress.TryParse(parsed.Host, out IPAddress? host) || !host.Equals(sender))
        {
            return false;
        }

        location = parsed;
        return true;
    }

    private async Task<SynologyLanDevice?> ReadDescriptionAsync(Uri location, IPAddress address, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, location);
            using HttpResponseMessage response = await _client.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength is > MaxDescriptionBytes)
            {
                return null;
            }

            await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            byte[] bytes = new byte[MaxDescriptionBytes + 1];
            int length = 0;
            while (length < bytes.Length)
            {
                int count = await stream.ReadAsync(bytes.AsMemory(length), cancellationToken).ConfigureAwait(false);
                if (count == 0)
                {
                    break;
                }

                length += count;
            }

            if (length == bytes.Length)
            {
                return null;
            }

            return ParseDescription(bytes.AsSpan(0, length), address);
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (XmlException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    internal static SynologyLanDevice? ParseDescription(ReadOnlySpan<byte> xml, IPAddress address)
    {
        using var input = new MemoryStream(xml.ToArray(), writable: false);
        using var reader = XmlReader.Create(input, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxDescriptionBytes,
        });
        XDocument document = XDocument.Load(reader);
        if (document.Root?.Name.LocalName != "root")
        {
            return null;
        }

        XElement? device = document.Root.Elements().FirstOrDefault(element => element.Name.LocalName == "device");
        string? manufacturer = device?.Elements().FirstOrDefault(element => element.Name.LocalName == "manufacturer")?.Value.Trim();
        if (!string.Equals(manufacturer, "Synology", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string? name = SafeLabel(device?.Elements().FirstOrDefault(element => element.Name.LocalName == "friendlyName")?.Value);
        string? model = SafeLabel(device?.Elements().FirstOrDefault(element => element.Name.LocalName == "modelName")?.Value);
        return new SynologyLanDevice(address, name ?? address.ToString(), model);
    }

    internal static string? SafeLabel(string? value)
    {
        string? trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) || trimmed.Length > 80
            || trimmed.Any(character => char.IsControl(character)
                || char.GetUnicodeCategory(character) == UnicodeCategory.Format)
            ? null : trimmed;
    }

    internal static bool IsPrivateAddress(IPAddress address, bool allowLoopback)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        byte[] octets = address.GetAddressBytes();
        return octets[0] == 10
            || octets[0] == 172 && octets[1] is >= 16 and <= 31
            || octets[0] == 192 && octets[1] == 168
            || octets[0] == 169 && octets[1] == 254
            || allowLoopback && octets[0] == 127;
    }
}
