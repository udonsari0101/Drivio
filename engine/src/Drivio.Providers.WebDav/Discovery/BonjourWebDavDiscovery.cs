using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Drivio.Providers.WebDav.Discovery;

/// <summary>
/// Finds local WebDAV DNS-SD advertisements. These are address hints, not proof of a NAS manufacturer or
/// permission to connect. Only a private IPv4 address advertised by its own sender is returned.
/// </summary>
internal sealed class BonjourWebDavDiscovery
{
    private const int MaxPacketBytes = 8192;
    private const int MaxPackets = 64;
    private const int MaxRecordsPerSender = 128;
    private const string PlainService = "_webdav._tcp.local";
    private const string SecureService = "_webdavs._tcp.local";
    private static readonly IPEndPoint MulticastEndpoint = new(IPAddress.Parse("224.0.0.251"), 5353);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly byte[] Query = BuildQuery();

    private readonly IPEndPoint _endpoint;
    private readonly TimeSpan _responseWindow;
    private readonly bool _allowLoopback;

    public BonjourWebDavDiscovery()
        : this(MulticastEndpoint, TimeSpan.FromSeconds(2), allowLoopback: false)
    {
    }

    internal BonjourWebDavDiscovery(IPEndPoint endpoint, TimeSpan responseWindow, bool allowLoopback)
    {
        _endpoint = endpoint;
        _responseWindow = responseWindow;
        _allowLoopback = allowLoopback;
    }

    public async Task<IReadOnlyList<SynologyLanDevice>> DiscoverAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var bySender = new Dictionary<IPAddress, List<Record>>();
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
        udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 1);
        await udp.SendAsync(Query, _endpoint, cancellationToken).ConfigureAwait(false);

        using var window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        window.CancelAfter(_responseWindow);
        for (int packets = 0; packets < MaxPackets; packets++)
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

            IPAddress sender = response.RemoteEndPoint.Address;
            if (!IsPrivateAddress(sender, _allowLoopback) || response.Buffer.Length is 0 or > MaxPacketBytes
                || !TryParsePacket(response.Buffer, out List<Record>? records))
            {
                continue;
            }

            if (!bySender.TryGetValue(sender, out List<Record>? collected))
            {
                collected = [];
                bySender.Add(sender, collected);
            }

            if (collected.Count + records.Count > MaxRecordsPerSender)
            {
                bySender.Remove(sender);
                continue;
            }

            collected.AddRange(records);
        }

        var candidates = new List<SynologyLanDevice>();
        foreach ((IPAddress sender, List<Record> records) in bySender)
        {
            string[] names = [.. records
                .Where(record => record.Type == 12 && IsWebDavService(record.Owner))
                .Select(record => record.Target)
                .Where(target => target is not null)
                .Select(target => target!)
                .Where(instance => records.Any(record => record.Type == 33
                    && string.Equals(record.Owner, instance, StringComparison.OrdinalIgnoreCase)
                    && record.Port is > 0
                    && records.Any(address => address.Type == 1 && address.Address?.Equals(sender) == true
                        && string.Equals(address.Owner, record.Target, StringComparison.OrdinalIgnoreCase))))
                .Select(InstanceLabel)
                .Where(name => name is not null)
                .Select(name => name!)
                .Distinct(StringComparer.OrdinalIgnoreCase)];
            if (names.Length == 1)
            {
                candidates.Add(new SynologyLanDevice(sender, names[0], model: null, manufacturerVerified: false));
            }
        }

        return [.. candidates.OrderBy(device => device.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(device => device.Address.ToString(), StringComparer.Ordinal)];
    }

    private static bool TryParsePacket(ReadOnlySpan<byte> packet, out List<Record> records)
    {
        records = [];
        if (packet.Length < 12 || (packet[2] & 0x80) == 0 || (packet[2] & 0x78) != 0
            || (packet[3] & 0x0f) != 0)
        {
            return false;
        }

        int questions = BinaryPrimitives.ReadUInt16BigEndian(packet[4..]);
        int count = BinaryPrimitives.ReadUInt16BigEndian(packet[6..])
            + BinaryPrimitives.ReadUInt16BigEndian(packet[8..])
            + BinaryPrimitives.ReadUInt16BigEndian(packet[10..]);
        if (questions > 16 || count > MaxRecordsPerSender)
        {
            return false;
        }

        int offset = 12;
        for (int index = 0; index < questions; index++)
        {
            if (!TryReadName(packet, ref offset, out _) || offset + 4 > packet.Length)
            {
                return false;
            }

            offset += 4;
        }

        for (int index = 0; index < count; index++)
        {
            if (!TryReadName(packet, ref offset, out string? owner) || offset + 10 > packet.Length)
            {
                return false;
            }

            ushort type = BinaryPrimitives.ReadUInt16BigEndian(packet[offset..]);
            ushort recordClass = (ushort)(BinaryPrimitives.ReadUInt16BigEndian(packet[(offset + 2)..]) & 0x7fff);
            ushort length = BinaryPrimitives.ReadUInt16BigEndian(packet[(offset + 8)..]);
            offset += 10;
            if (offset + length > packet.Length)
            {
                return false;
            }

            int end = offset + length;
            if (recordClass == 1 && owner is not null)
            {
                if (type == 12)
                {
                    int targetOffset = offset;
                    if (TryReadName(packet, ref targetOffset, out string? target) && targetOffset == end)
                    {
                        records.Add(new Record(owner, type, target, 0, null));
                    }
                }
                else if (type == 33 && length >= 7)
                {
                    ushort port = BinaryPrimitives.ReadUInt16BigEndian(packet[(offset + 4)..]);
                    int targetOffset = offset + 6;
                    if (TryReadName(packet, ref targetOffset, out string? target) && targetOffset == end)
                    {
                        records.Add(new Record(owner, type, target, port, null));
                    }
                }
                else if (type == 1 && length == 4)
                {
                    records.Add(new Record(owner, type, null, 0, new IPAddress(packet.Slice(offset, 4))));
                }
            }

            offset = end;
        }

        return true;
    }

    private static bool TryReadName(ReadOnlySpan<byte> packet, ref int offset, out string? name)
    {
        name = null;
        int cursor = offset;
        int jumps = 0;
        int bytes = 0;
        bool jumped = false;
        var labels = new List<string>();
        while (cursor < packet.Length)
        {
            int length = packet[cursor++];
            if (length == 0)
            {
                if (!jumped)
                {
                    offset = cursor;
                }

                name = string.Join('.', labels);
                return name.Length is > 0 and <= 253;
            }

            if ((length & 0xc0) == 0xc0)
            {
                if (cursor >= packet.Length || ++jumps > 16)
                {
                    return false;
                }

                int pointer = ((length & 0x3f) << 8) | packet[cursor++];
                if (pointer >= packet.Length)
                {
                    return false;
                }

                if (!jumped)
                {
                    offset = cursor;
                    jumped = true;
                }

                cursor = pointer;
                continue;
            }

            if ((length & 0xc0) != 0 || cursor + length > packet.Length || (bytes += length + 1) > 253)
            {
                return false;
            }

            try
            {
                labels.Add(StrictUtf8.GetString(packet.Slice(cursor, length)));
            }
            catch (DecoderFallbackException)
            {
                return false;
            }

            cursor += length;
        }

        return false;
    }

    private static bool IsWebDavService(string name) =>
        string.Equals(name, PlainService, StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, SecureService, StringComparison.OrdinalIgnoreCase);

    private static string? InstanceLabel(string instance)
    {
        string? service = instance.EndsWith('.' + PlainService, StringComparison.OrdinalIgnoreCase) ? PlainService
            : instance.EndsWith('.' + SecureService, StringComparison.OrdinalIgnoreCase) ? SecureService : null;
        if (service is null)
        {
            return null;
        }

        string label = instance[..^(service.Length + 1)].Trim();
        return label.Length is > 0 and <= 80
            && !label.Any(character => char.IsControl(character)
                || char.GetUnicodeCategory(character) == UnicodeCategory.Format)
            ? label : null;
    }

    private static byte[] BuildQuery()
    {
        using var stream = new MemoryStream();
        stream.Write(new byte[] { 0, 0, 0, 0, 0, 2, 0, 0, 0, 0, 0, 0 });
        foreach (string service in new[] { PlainService, SecureService })
        {
            foreach (string label in service.Split('.'))
            {
                byte[] encoded = Encoding.ASCII.GetBytes(label);
                stream.WriteByte((byte)encoded.Length);
                stream.Write(encoded);
            }

            stream.Write(new byte[] { 0, 0, 12, 0x80, 1 });
        }

        return stream.ToArray();
    }

    private static bool IsPrivateAddress(IPAddress address, bool allowLoopback)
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

    private sealed record Record(string Owner, ushort Type, string? Target, ushort Port, IPAddress? Address);
}
