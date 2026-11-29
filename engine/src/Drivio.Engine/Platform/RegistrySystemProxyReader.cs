using System.Globalization;
using Microsoft.Win32;
using Drivio.Core.Providers;
using Drivio.Core.Settings;
using Drivio.Engine.Settings;

namespace Drivio.Engine.Platform;

/// <summary>
/// Reads the proxy of the current Windows user from the Internet settings of the user's registry
/// (<c>ProxyEnable</c>, <c>ProxyServer</c>, <c>AutoConfigURL</c>) - what the "Default" button of the proxy
/// section fills in. Reads only. Thread-safe.
/// </summary>
public sealed class RegistrySystemProxyReader : ISystemProxyReader
{
    private const string InternetSettingsKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";

    /// <summary>Default port of an HTTP proxy given without one.</summary>
    internal const int DefaultHttpPort = 80;

    /// <summary>Default port of a SOCKS proxy given without one.</summary>
    internal const int DefaultSocksPort = 1080;

    /// <inheritdoc />
    public ProxyEndpoint? ReadSystemProxy()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(InternetSettingsKeyPath, writable: false);
        if (key is null)
        {
            return null;
        }

        bool enabled = key.GetValue("ProxyEnable") is int flag && flag != 0;
        return Parse(enabled, key.GetValue("ProxyServer") as string);
    }

    /// <summary>
    /// Turns the stored Windows proxy configuration into an endpoint. Pure.
    /// </summary>
    /// <param name="enabled">The value of <c>ProxyEnable</c>.</param>
    /// <param name="proxyServer">
    /// The value of <c>ProxyServer</c>: one <c>host:port</c> for every protocol, or a list such as
    /// <c>http=host:port;https=host:port;socks=host:port</c>.
    /// </param>
    /// <returns>
    /// <see langword="null"/> when the proxy is switched off or the value is unusable; otherwise an HTTP proxy
    /// (the entry for <c>https</c>, else <c>http</c>, else the single entry) or, when only a <c>socks</c>
    /// entry exists, a SOCKS5 proxy - the nearest kind the proxy section offers.
    /// </returns>
    internal static ProxyEndpoint? Parse(bool enabled, string? proxyServer)
    {
        if (!enabled || string.IsNullOrWhiteSpace(proxyServer))
        {
            return null;
        }

        string? single = null;
        var byScheme = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string part in proxyServer.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int equals = part.IndexOf('=', StringComparison.Ordinal);
            if (equals < 0)
            {
                single ??= part;
            }
            else if (equals > 0 && equals < part.Length - 1)
            {
                byScheme.TryAdd(part[..equals].Trim(), part[(equals + 1)..].Trim());
            }
        }

        if (single is not null)
        {
            return ToEndpoint(ProxyKind.Http, single, DefaultHttpPort);
        }

        if (byScheme.TryGetValue("https", out string? https) && ToEndpoint(ProxyKind.Http, https, DefaultHttpPort) is { } secure)
        {
            return secure;
        }

        if (byScheme.TryGetValue("http", out string? http) && ToEndpoint(ProxyKind.Http, http, DefaultHttpPort) is { } plain)
        {
            return plain;
        }

        return byScheme.TryGetValue("socks", out string? socks) ? ToEndpoint(ProxyKind.Socks5, socks, DefaultSocksPort) : null;
    }

    private static ProxyEndpoint? ToEndpoint(ProxyKind kind, string address, int defaultPort)
    {
        string text = address.Trim();
        int scheme = text.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
        {
            text = text[(scheme + 3)..];
        }

        text = text.TrimEnd('/');
        string host;
        int port = defaultPort;
        if (text.StartsWith('['))
        {
            int close = text.IndexOf(']', StringComparison.Ordinal);
            if (close < 0)
            {
                return null;
            }

            host = text[1..close];
            string rest = text[(close + 1)..];
            if (rest.StartsWith(':') && !TryParsePort(rest[1..], out port))
            {
                return null;
            }
        }
        else
        {
            int colon = text.LastIndexOf(':');
            if (colon > 0 && text.IndexOf(':', StringComparison.Ordinal) == colon)
            {
                host = text[..colon];
                if (!TryParsePort(text[(colon + 1)..], out port))
                {
                    return null;
                }
            }
            else
            {
                host = text;
            }
        }

        host = host.Trim();
        if (host.Length == 0 || host.Length > ProxyEndpoint.MaxHostLength || host.Any(char.IsWhiteSpace))
        {
            return null;
        }

        return new ProxyEndpoint { Kind = kind, Host = host, Port = port };
    }

    private static bool TryParsePort(string text, out int port) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port)
        && port is >= ProxyEndpoint.MinPort and <= ProxyEndpoint.MaxPort;
}
