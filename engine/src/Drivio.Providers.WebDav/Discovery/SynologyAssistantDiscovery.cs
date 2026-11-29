using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Drivio.Providers.WebDav.Discovery;

/// <summary>Reads address hints from the local UDP discover operation.</summary>
internal sealed class SynologyAssistantDiscovery
{
    private const int DiscoveryPort = 9999;
    private const int MaxPacketBytes = 2048;
    private const int MaxPackets = 64;
    private static ReadOnlySpan<byte> Header => [0x12, 0x34, 0x56, 0x78, (byte)'S', (byte)'Y', (byte)'N', (byte)'O'];
    private static readonly byte[] Query = [.. Header, 0x01, 0x04, 0x01, 0x00, 0x00, 0x00];
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly IPEndPoint _local;
    private readonly IPEndPoint _broadcast;
    private readonly TimeSpan _responseWindow;
    private readonly bool _allowLoopback;

    internal SynologyAssistantDiscovery()
        : this(new IPEndPoint(IPAddress.Any, DiscoveryPort), new IPEndPoint(IPAddress.Broadcast, DiscoveryPort),
            TimeSpan.FromSeconds(2), allowLoopback: false)
    {
    }

    internal SynologyAssistantDiscovery(IPEndPoint local, IPEndPoint broadcast, TimeSpan responseWindow, bool allowLoopback)
    {
        _local = local;
        _broadcast = broadcast;
        _responseWindow = responseWindow;
        _allowLoopback = allowLoopback;
    }

    internal async Task<IReadOnlyList<SynologyLanDevice>> DiscoverAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var udp = new UdpClient(AddressFamily.InterNetwork) { ExclusiveAddressUse = true, EnableBroadcast = true };
        udp.Client.Bind(_local);
        await udp.SendAsync(Query, _broadcast, cancellationToken).ConfigureAwait(false);
        using var window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        window.CancelAfter(_responseWindow);
        var byAddress = new Dictionary<IPAddress, SynologyLanDevice>();
        var conflicting = new HashSet<IPAddress>();
        for (int count = 0; count < MaxPackets; count++)
        {
            UdpReceiveResult received;
            try
            {
                received = await udp.ReceiveAsync(window.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                break;
            }

            IPAddress sender = received.RemoteEndPoint.Address;
            if (ParseReply(received.Buffer, sender, _allowLoopback) is not { } device)
            {
                continue;
            }

            if (byAddress.TryGetValue(sender, out SynologyLanDevice? existing)
                && (!string.Equals(existing.Name, device.Name, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(existing.Model, device.Model, StringComparison.OrdinalIgnoreCase)))
            {
                conflicting.Add(sender);
            }
            else
            {
                byAddress.TryAdd(sender, device);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return [.. byAddress.Where(pair => !conflicting.Contains(pair.Key)).Select(pair => pair.Value)];
    }

    internal static SynologyLanDevice? ParseReply(ReadOnlySpan<byte> packet, IPAddress sender, bool allowLoopback)
    {
        if (packet.Length > MaxPacketBytes || !packet.StartsWith(Header)
            || !SynologyLanDiscovery.IsPrivateAddress(sender, allowLoopback))
        {
            return null;
        }

        bool isReply = false;
        bool hasAddress = false;
        string? name = null;
        string? model = null;
        packet = packet[Header.Length..];
        while (!packet.IsEmpty)
        {
            if (packet.Length < 2 || packet.Length < 2 + packet[1])
            {
                return null;
            }

            byte tag = packet[0];
            ReadOnlySpan<byte> value = packet.Slice(2, packet[1]);
            packet = packet[(2 + value.Length)..];
            switch (tag)
            {
                case 0x01:
                    if (isReply || value.Length != 4 || BinaryPrimitives.ReadUInt32LittleEndian(value) != 2)
                        return null;
                    isReply = true;
                    break;
                case 0x11:
                    if (name is not null || (name = ReadLabel(value)) is null)
                        return null;
                    break;
                case 0x12:
                    if (hasAddress || value.Length != 4 || !new IPAddress(value).Equals(sender))
                        return null;
                    hasAddress = true;
                    break;
                case 0x78:
                    if (model is not null || (model = ReadLabel(value)) is null)
                        return null;
                    break;
            }
        }

        return isReply && hasAddress && name is not null && model is not null
            ? new SynologyLanDevice(sender, name, model, manufacturerVerified: false, "Synology Assistant")
            : null;
    }

    private static string? ReadLabel(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return SynologyLanDiscovery.SafeLabel(StrictUtf8.GetString(bytes.TrimEnd((byte)0)));
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }
}
