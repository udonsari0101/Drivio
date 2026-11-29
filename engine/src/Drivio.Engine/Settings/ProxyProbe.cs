using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Drivio.Core.Providers;
using Drivio.Core.Settings;

namespace Drivio.Engine.Settings;

/// <summary>
/// Tries a proxy without reaching anything behind it: connects to the proxy and speaks the first step of its
/// protocol. HTTP proxies are asked to open a tunnel to the loopback discard port, which every proxy answers
/// with a status line (407 means the credentials were refused); SOCKS5 proxies negotiate the sign-in method
/// and check the credentials; SOCKS4 proxies answer a connect request with a status; SSH and FTP proxies must
/// greet with their banner. No request ever leaves the proxy towards the internet. Thread-safe.
/// </summary>
public sealed class ProxyProbe : IProxyProbe
{
    /// <summary>The time limit of one probe: 10 seconds.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    private const int MaxReplyBytes = 8 * 1024;
    private const string TunnelTarget = "127.0.0.1:9";

    private readonly TimeSpan _timeout;
    private readonly ILogger _logger;

    /// <summary>Creates the probe.</summary>
    /// <param name="timeout">The time limit of one probe; <see langword="null"/> for <see cref="DefaultTimeout"/>.</param>
    /// <param name="logger">Receives diagnostic detail; never the credentials. <see langword="null"/> for none.</param>
    public ProxyProbe(TimeSpan? timeout = null, ILogger<ProxyProbe>? logger = null)
    {
        _timeout = timeout is { } value && value > TimeSpan.Zero ? value : DefaultTimeout;
        _logger = logger ?? NullLogger<ProxyProbe>.Instance;
    }

    /// <inheritdoc />
    public async ValueTask<ProxyCheckResult> ProbeAsync(ProviderProxy proxy, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(proxy);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(proxy.Host, proxy.Port, timeout.Token).ConfigureAwait(false);
            NetworkStream stream = client.GetStream();
            ProxyCheckResult result = proxy.Kind switch
            {
                ProxyKind.Http => await ProbeHttpAsync(stream, proxy, timeout.Token).ConfigureAwait(false),
                ProxyKind.Socks5 => await ProbeSocks5Async(stream, proxy, timeout.Token).ConfigureAwait(false),
                ProxyKind.Socks4 or ProxyKind.Socks4A => await ProbeSocks4Async(stream, proxy, timeout.Token).ConfigureAwait(false),
                ProxyKind.SshTunnel => await ProbeBannerAsync(stream, "SSH-", timeout.Token).ConfigureAwait(false),
                _ => await ProbeBannerAsync(stream, "220", timeout.Token).ConfigureAwait(false),
            };
            _logger.LogDebug("Proxy probe of kind {Kind}: reachable {Reachable}.", proxy.Kind, result.Reachable);
            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failure(SettingsStringKeys.Proxy.ErrorTimeout, "The proxy did not answer in time.");
        }
        catch (SocketException exception)
        {
            return Failure(SettingsStringKeys.Proxy.ErrorUnreachable, "The proxy could not be reached: " + exception.SocketErrorCode);
        }
        catch (IOException exception)
        {
            return Failure(SettingsStringKeys.Proxy.ErrorProtocol, "The proxy closed the connection: " + exception.Message);
        }
    }

    private static async Task<ProxyCheckResult> ProbeHttpAsync(NetworkStream stream, ProviderProxy proxy, CancellationToken cancellationToken)
    {
        var request = new StringBuilder();
        request.Append("CONNECT ").Append(TunnelTarget).Append(" HTTP/1.1\r\n");
        request.Append("Host: ").Append(TunnelTarget).Append("\r\n");
        if (!string.IsNullOrEmpty(proxy.UserName))
        {
            string credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes(proxy.UserName + ":" + (proxy.Password ?? string.Empty)));
            request.Append("Proxy-Authorization: Basic ").Append(credentials).Append("\r\n");
        }

        request.Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request.ToString()), cancellationToken).ConfigureAwait(false);

        string? statusLine = await ReadLineAsync(stream, cancellationToken).ConfigureAwait(false);
        if (statusLine is null || !statusLine.StartsWith("HTTP/", StringComparison.Ordinal))
        {
            return Failure(SettingsStringKeys.Proxy.ErrorProtocol, "The server did not answer as an HTTP proxy.");
        }

        string[] parts = statusLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !int.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int status))
        {
            return Failure(SettingsStringKeys.Proxy.ErrorProtocol, "The proxy's status line cannot be read.");
        }

        return status == (int)HttpStatusCode.ProxyAuthenticationRequired
            ? Failure(SettingsStringKeys.Proxy.ErrorAuthentication, "The proxy refused the credentials (407).")
            : new ProxyCheckResult { Reachable = true };
    }

    private static async Task<ProxyCheckResult> ProbeSocks5Async(NetworkStream stream, ProviderProxy proxy, CancellationToken cancellationToken)
    {
        bool hasCredentials = !string.IsNullOrEmpty(proxy.UserName);
        byte[] greeting = hasCredentials ? [0x05, 0x02, 0x00, 0x02] : [0x05, 0x01, 0x00];
        await stream.WriteAsync(greeting, cancellationToken).ConfigureAwait(false);

        byte[] reply = new byte[2];
        await stream.ReadExactlyAsync(reply, cancellationToken).ConfigureAwait(false);
        if (reply[0] != 0x05)
        {
            return Failure(SettingsStringKeys.Proxy.ErrorProtocol, "The server did not answer as a SOCKS5 proxy.");
        }

        switch (reply[1])
        {
            case 0x00:
                return new ProxyCheckResult { Reachable = true };
            case 0x02 when hasCredentials:
                byte[] user = Encoding.UTF8.GetBytes(proxy.UserName!);
                byte[] password = Encoding.UTF8.GetBytes(proxy.Password ?? string.Empty);
                if (user.Length > 255 || password.Length > 255)
                {
                    return Failure(SettingsStringKeys.Proxy.ErrorAuthentication, "The credentials are too long for SOCKS5.");
                }

                byte[] request = new byte[3 + user.Length + password.Length];
                request[0] = 0x01;
                request[1] = (byte)user.Length;
                user.CopyTo(request, 2);
                request[2 + user.Length] = (byte)password.Length;
                password.CopyTo(request, 3 + user.Length);
                await stream.WriteAsync(request, cancellationToken).ConfigureAwait(false);

                byte[] status = new byte[2];
                await stream.ReadExactlyAsync(status, cancellationToken).ConfigureAwait(false);
                return status[1] == 0x00
                    ? new ProxyCheckResult { Reachable = true }
                    : Failure(SettingsStringKeys.Proxy.ErrorAuthentication, "The proxy refused the credentials.");
            default:
                return Failure(SettingsStringKeys.Proxy.ErrorAuthentication, "The proxy accepts none of the offered sign-in methods.");
        }
    }

    private static async Task<ProxyCheckResult> ProbeSocks4Async(NetworkStream stream, ProviderProxy proxy, CancellationToken cancellationToken)
    {
        byte[] user = Encoding.ASCII.GetBytes(proxy.UserName ?? string.Empty);
        byte[] request = new byte[9 + user.Length];
        request[0] = 0x04;
        request[1] = 0x01;
        request[2] = 0x00;
        request[3] = 0x09; // port 9
        request[4] = 127;
        request[7] = 1; // 127.0.0.1
        user.CopyTo(request, 8);
        await stream.WriteAsync(request, cancellationToken).ConfigureAwait(false);

        byte[] reply = new byte[8];
        await stream.ReadExactlyAsync(reply, cancellationToken).ConfigureAwait(false);
        return reply[0] == 0x00 && reply[1] is >= 0x5A and <= 0x5D
            ? new ProxyCheckResult { Reachable = true }
            : Failure(SettingsStringKeys.Proxy.ErrorProtocol, "The server did not answer as a SOCKS4 proxy.");
    }

    private static async Task<ProxyCheckResult> ProbeBannerAsync(NetworkStream stream, string expectedPrefix, CancellationToken cancellationToken)
    {
        string? banner = await ReadLineAsync(stream, cancellationToken).ConfigureAwait(false);
        return banner is not null && banner.StartsWith(expectedPrefix, StringComparison.Ordinal)
            ? new ProxyCheckResult { Reachable = true }
            : Failure(SettingsStringKeys.Proxy.ErrorProtocol, "The server's greeting is not the one of the proxy kind.");
    }

    private static async Task<string?> ReadLineAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[MaxReplyBytes];
        int length = 0;
        while (length < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(length, 1), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            length++;
            if (buffer[length - 1] == (byte)'\n')
            {
                break;
            }
        }

        return length == 0 ? null : Encoding.ASCII.GetString(buffer, 0, length).TrimEnd('\r', '\n');
    }

    private static ProxyCheckResult Failure(string key, string detail) => new() { Reachable = false, FailureKey = key, Detail = detail };
}
