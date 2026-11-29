using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace Drivio.Engine.Runtime;

/// <summary>
/// The network monitor of Windows: availability from the machine's own interfaces (an operational interface
/// other than loopback and tunnels that has a gateway or a routable unicast address) and change events from
/// <see cref="NetworkChange"/>.
/// </summary>
internal sealed class NetworkMonitor : INetworkMonitor
{
    private readonly ILogger _logger;
    private int _disposed;

    public NetworkMonitor(ILogger<NetworkMonitor> logger)
    {
        _logger = logger;
        NetworkChange.NetworkAvailabilityChanged += OnAvailabilityChanged;
        NetworkChange.NetworkAddressChanged += OnAddressChanged;
    }

    public event EventHandler? NetworkChanged;

    public bool IsNetworkAvailable()
    {
        try
        {
            if (!NetworkInterface.GetIsNetworkAvailable())
            {
                return false;
            }

            foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up
                    || adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                IPInterfaceProperties properties = adapter.GetIPProperties();
                if (properties.GatewayAddresses.Count > 0)
                {
                    return true;
                }

                foreach (UnicastIPAddressInformation address in properties.UnicastAddresses)
                {
                    if (address.Address.AddressFamily == AddressFamily.InterNetwork
                        && !System.Net.IPAddress.IsLoopback(address.Address)
                        && !address.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }

            return false;
        }
        catch (NetworkInformationException exception)
        {
            _logger.LogWarning(exception, "The network interfaces could not be read; the network is assumed to be available.");
            return true;
        }
    }

    public bool? IsInternetAvailable()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            return null;
        }

        try
        {
            if (NativeMethods.GetNetworkConnectivityHint(out NetworkConnectivityHint hint) != 0)
            {
                return null;
            }

            return hint.Level switch
            {
                1 or 2 or 4 => false, // no access, local only, or a captive portal
                3 => true,
                _ => null,
            };
        }
        catch (Exception exception) when (exception is EntryPointNotFoundException or DllNotFoundException)
        {
            _logger.LogDebug(exception, "The Windows internet-access hint is unavailable.");
            return null;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            NetworkChange.NetworkAvailabilityChanged -= OnAvailabilityChanged;
            NetworkChange.NetworkAddressChanged -= OnAddressChanged;
        }
    }

    private void OnAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e) => Raise();

    private void OnAddressChanged(object? sender, EventArgs e) => Raise();

    private void Raise()
    {
        try
        {
            NetworkChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "A network change handler failed.");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NetworkConnectivityHint
    {
        public int Level;
        public int Cost;
        public byte ApproachingDataLimit;
        public byte OverDataLimit;
        public byte Roaming;
    }

    private static class NativeMethods
    {
        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        public static extern uint GetNetworkConnectivityHint(out NetworkConnectivityHint hint);
    }
}
