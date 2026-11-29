using System.Globalization;
using System.Net.Sockets;
using System.Text;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.Ftp;

/// <summary>
/// Finds out why a connection through an HTTP proxy failed. The client library reports every refusal of the
/// proxy alike; this repeats the tunnel request once, after the failure, and reads the proxy's status, so
/// that refused proxy credentials can be told from a proxy that cannot reach the server.
/// </summary>
internal static class FtpProxyDiagnosis
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Whether a failure was raised by the client library's proxy support.</summary>
    public static bool IsProxyFailure(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is FluentFTP.Exceptions.FtpProxyException
                || (current is FluentFTP.Exceptions.FtpException && current.Message.Contains("via proxy", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The failure to report for a proxy refusal: proxy sign-in required when an HTTP proxy answers the
    /// tunnel request with 407, otherwise "offline" (the proxy, or the server behind it, cannot be reached).
    /// </summary>
    public static async Task<StorageException> DiagnoseAsync(ProviderProxy proxy, FtpEndpoint endpoint, Exception failure, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(proxy);
        ArgumentNullException.ThrowIfNull(endpoint);
        if (proxy.Kind == ProxyKind.Http)
        {
            int? status = await ProbeHttpAsync(proxy, endpoint, cancellationToken).ConfigureAwait(false);
            if (status == 407)
            {
                return new StorageException(StorageErrorKind.ProxyAuthenticationRequired, "The proxy refused the stored credentials.", failure) { ProviderCode = "407" };
            }

            if (status is { } code)
            {
                return new StorageException(StorageErrorKind.Offline, string.Create(CultureInfo.InvariantCulture, $"The proxy could not open a tunnel to the server (HTTP {code})."), failure)
                {
                    ProviderCode = code.ToString(CultureInfo.InvariantCulture),
                };
            }
        }

        return StorageException.Offline("the proxy could not open a connection to the server", failure);
    }

    /// <summary>Sends one CONNECT request and returns the proxy's status code; <c>null</c> when there was none.</summary>
    private static async Task<int?> ProbeHttpAsync(ProviderProxy proxy, FtpEndpoint endpoint, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProbeTimeout);
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(proxy.Host, proxy.Port, timeout.Token).ConfigureAwait(false);
            NetworkStream stream = client.GetStream();
            string target = endpoint.Address;
            var request = new StringBuilder();
            request.Append("CONNECT ").Append(target).Append(" HTTP/1.1\r\nHost: ").Append(target).Append("\r\n");
            if (!string.IsNullOrEmpty(proxy.UserName))
            {
                string token = Convert.ToBase64String(Encoding.UTF8.GetBytes(proxy.UserName + ":" + proxy.Password));
                request.Append("Proxy-Authorization: Basic ").Append(token).Append("\r\n");
            }

            request.Append("\r\n");
            await stream.WriteAsync(Encoding.ASCII.GetBytes(request.ToString()), timeout.Token).ConfigureAwait(false);
            byte[] buffer = new byte[256];
            int read = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
            string status = Encoding.ASCII.GetString(buffer, 0, read);
            string[] parts = status.Split(' ', 3);
            return parts.Length >= 2 && parts[0].StartsWith("HTTP/", StringComparison.Ordinal)
                && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int code)
                ? code
                : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is SocketException or IOException or OperationCanceledException)
        {
            return null;
        }
    }
}
