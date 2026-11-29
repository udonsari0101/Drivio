using System.Net;
using System.Net.Sockets;
using System.Text.Json.Serialization;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;

namespace Drivio.Core.Settings;

/// <summary>
/// One proxy server as it is persisted: kind, address and the non-secret part of the sign-in. Used for the
/// application's proxy (<see cref="ProxySettings.Server"/>) and for a drive's own proxy.
/// </summary>
/// <remarks>
/// <para>Immutable. Secrets are referenced, never contained: the password, and for
/// <see cref="ProxyKind.SshTunnel"/> the private key and its passphrase, live in the secret store under the
/// keys <see cref="PasswordSecretKey"/>, <see cref="PrivateKeySecretKey"/> and
/// <see cref="KeyPassphraseSecretKey"/> - in the application's scope for the application's proxy, in the
/// drive's own scope for a drive's proxy (<c>AppSecretKeys</c> and <c>DriveSecretKeys</c> in
/// <c>Drivio.Core.Security</c> name the same keys).</para>
/// <para>An endpoint of kind <see cref="ProxyKind.None"/> means "no proxy"; the other members are then
/// ignored but kept, so that switching the kind back restores what the user typed.</para>
/// </remarks>
public sealed record ProxyEndpoint
{
    /// <summary>Lowest valid TCP port.</summary>
    public const int MinPort = 1;

    /// <summary>Highest valid TCP port.</summary>
    public const int MaxPort = 65535;

    /// <summary>Longest accepted host text, in UTF-16 units (the limit of a DNS name).</summary>
    public const int MaxHostLength = 253;

    /// <summary>Longest accepted user name, in UTF-16 units. Own choice.</summary>
    public const int MaxUserNameLength = 256;

    /// <summary>The key under which the password of a proxy endpoint is kept in the secret scope of its owner (the application, or the drive).</summary>
    public const string PasswordSecretKey = "proxy.password";

    /// <summary>The key under which the private key (text) of an SSH tunnel endpoint is kept in the secret scope of its owner.</summary>
    public const string PrivateKeySecretKey = "proxy.privateKey";

    /// <summary>The key under which the passphrase of that private key is kept in the secret scope of its owner.</summary>
    public const string KeyPassphraseSecretKey = "proxy.keyPassphrase";

    /// <summary>The kind of proxy. Default <see cref="ProxyKind.None"/> (direct connection).</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<ProxyKind>))]
    public ProxyKind Kind { get; init; } = ProxyKind.None;

    /// <summary>
    /// Host name, IPv4 address or IPv6 address (with or without square brackets) of the proxy. Never
    /// <see langword="null"/>; empty when not set. Required when <see cref="Kind"/> is not
    /// <see cref="ProxyKind.None"/>.
    /// </summary>
    public string Host { get; init; } = string.Empty;

    /// <summary>
    /// TCP port of the proxy, <see cref="MinPort"/> to <see cref="MaxPort"/>; 0 (the default) means "not
    /// set". Required when <see cref="Kind"/> is not <see cref="ProxyKind.None"/>.
    /// </summary>
    public int Port { get; init; }

    /// <summary>Account at the proxy. Never <see langword="null"/>; empty (the default) for a proxy without sign-in.</summary>
    public string UserName { get; init; } = string.Empty;

    /// <summary>
    /// For <see cref="ProxyKind.SshTunnel"/> only: absolute path of the private-key file the user picked,
    /// kept for display. The key's content is copied into the secret store when the setting is saved;
    /// <see langword="null"/> (the default) for password sign-in and for every other kind.
    /// </summary>
    public string? KeyFilePath { get; init; }

    /// <summary>
    /// True when the endpoint names a usable proxy: a kind other than <see cref="ProxyKind.None"/>, a
    /// non-blank host and a port in range.
    /// </summary>
    [JsonIgnore]
    public bool IsConfigured =>
        Kind != ProxyKind.None && !string.IsNullOrWhiteSpace(Host) && Port is >= MinPort and <= MaxPort;

    /// <summary>
    /// Builds the runtime proxy handed to providers. Pure; performs no I/O.
    /// </summary>
    /// <param name="password">The password read from the secret store; <see langword="null"/> or empty for none.</param>
    /// <param name="privateKey">For <see cref="ProxyKind.SshTunnel"/>: the private key text from the secret store; otherwise <see langword="null"/>.</param>
    /// <param name="privateKeyPassphrase">For <see cref="ProxyKind.SshTunnel"/>: the passphrase of <paramref name="privateKey"/>; otherwise <see langword="null"/>.</param>
    /// <returns>
    /// The proxy, or <see langword="null"/> when <see cref="IsConfigured"/> is false (which callers treat as
    /// a direct connection). The host is trimmed and loses surrounding square brackets.
    /// </returns>
    public ProviderProxy? ToProviderProxy(string? password = null, string? privateKey = null, string? privateKeyPassphrase = null)
    {
        if (!IsConfigured)
        {
            return null;
        }

        string host = Host.Trim();
        if (host.Length > 2 && host[0] == '[' && host[^1] == ']')
        {
            host = host[1..^1];
        }

        bool tunnel = Kind == ProxyKind.SshTunnel;
        return new ProviderProxy
        {
            Kind = Kind,
            Host = host,
            Port = Port,
            UserName = string.IsNullOrEmpty(UserName) ? null : UserName,
            Password = string.IsNullOrEmpty(password) ? null : password,
            PrivateKey = tunnel && !string.IsNullOrEmpty(privateKey) ? privateKey : null,
            PrivateKeyPassphrase = tunnel && !string.IsNullOrEmpty(privateKeyPassphrase) ? privateKeyPassphrase : null,
        };
    }
}

/// <summary>
/// The application's proxy: the "Proxy" section of the settings page. A drive uses it when its own proxy
/// mode says so; drives that opt out connect directly.
/// </summary>
/// <remarks>
/// Immutable. The settings page offers <see cref="OfferedKinds"/>; the contract accepts every
/// <see cref="ProxyKind"/> so that the wider vocabulary of the engine can be used without a format change
/// (the FTP flavours only take effect on FTP drives). Changing the proxy takes effect at the next
/// connection of each drive; the settings page applies it with its own "Apply" button.
/// </remarks>
public sealed record ProxySettings
{
    /// <summary>Largest number of entries in <see cref="BypassRules"/>. Own choice.</summary>
    public const int MaxBypassRules = 64;

    /// <summary>Longest bypass rule, in UTF-16 units. Own choice.</summary>
    public const int MaxBypassRuleLength = 255;

    /// <summary>The proxy kinds the settings page lists, in display order: none, HTTP, SOCKS5. The list is immutable.</summary>
    public static IReadOnlyList<ProxyKind> OfferedKinds { get; } =
        Array.AsReadOnly([ProxyKind.None, ProxyKind.Http, ProxyKind.Socks5]);

    /// <summary>The proxy server. Default: none (kind <see cref="ProxyKind.None"/>, empty host, port 0).</summary>
    public ProxyEndpoint Server { get; init; } = new();

    /// <summary>
    /// Hosts that are reached directly although a proxy is configured, in the grammar of
    /// <see cref="ProxyBypass"/>. Never <see langword="null"/>; empty by default. Order is irrelevant. At
    /// most <see cref="MaxBypassRules"/> entries.
    /// </summary>
    public IReadOnlyList<string> BypassRules { get; init; } = [];

    /// <summary>
    /// When true (the default), loopback targets (<c>localhost</c>, <c>127.0.0.0/8</c>, <c>::1</c>) are
    /// always reached directly.
    /// </summary>
    public bool BypassLocalAddresses { get; init; } = true;

    /// <summary>True when <see cref="Server"/> names a usable proxy (<see cref="ProxyEndpoint.IsConfigured"/>).</summary>
    [JsonIgnore]
    public bool IsConfigured => Server.IsConfigured;

    /// <summary>Tells whether a target host is exempt from the proxy.</summary>
    /// <param name="host">Host name or address of the target, without port; IPv6 with or without brackets. <see langword="null"/> or blank is never exempt.</param>
    /// <returns><see langword="true"/> when the connection to <paramref name="host"/> must be made directly.</returns>
    public bool ShouldBypass(string? host) => ProxyBypass.Matches(BypassRules, BypassLocalAddresses, host);
}

/// <summary>
/// The grammar and the matcher of proxy bypass rules. Pure and thread-safe.
/// </summary>
/// <remarks>
/// A rule is one of:
/// <list type="bullet">
/// <item><description><c>&lt;local&gt;</c> - every host name without a dot (a single-label name of the local network).</description></item>
/// <item><description>An address range in CIDR notation, IPv4 or IPv6: <c>10.0.0.0/8</c>, <c>fd00::/8</c>. Matches only targets given as a literal address of the same family.</description></item>
/// <item><description>A host pattern, compared with the whole host ignoring case, in which <c>*</c> stands for any run of characters and <c>?</c> for one character: <c>nas.example.net</c>, <c>*.example.net</c>, <c>192.168.1.*</c>.</description></item>
/// </list>
/// Rules never contain white space, a scheme or a port.
/// </remarks>
public static class ProxyBypass
{
    /// <summary>The rule that stands for single-label host names.</summary>
    public const string LocalRule = "<local>";

    /// <summary>Tells whether a target host is exempt from the proxy.</summary>
    /// <param name="rules">The rules; <see langword="null"/> counts as empty. Invalid rules never match.</param>
    /// <param name="bypassLoopback">Whether loopback targets (<c>localhost</c>, <c>127.0.0.0/8</c>, <c>::1</c>) are exempt regardless of the rules.</param>
    /// <param name="host">The target host without port; IPv6 with or without brackets. <see langword="null"/> or blank gives <see langword="false"/>.</param>
    /// <returns><see langword="true"/> when at least one rule (or the loopback switch) covers the host.</returns>
    public static bool Matches(IReadOnlyList<string>? rules, bool bypassLoopback, string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        string target = StripBrackets(host.Trim());
        bool isAddress = IPAddress.TryParse(target, out IPAddress? address);

        if (bypassLoopback
            && (string.Equals(target, "localhost", StringComparison.OrdinalIgnoreCase)
                || (isAddress && IPAddress.IsLoopback(address!))))
        {
            return true;
        }

        if (rules is null)
        {
            return false;
        }

        foreach (string? rawRule in rules)
        {
            if (string.IsNullOrWhiteSpace(rawRule))
            {
                continue;
            }

            string rule = rawRule.Trim();
            if (string.Equals(rule, LocalRule, StringComparison.OrdinalIgnoreCase))
            {
                if (!isAddress && !target.Contains('.'))
                {
                    return true;
                }

                continue;
            }

            if (TryParseRange(rule, out IPAddress? network, out int prefixLength))
            {
                if (isAddress && IsInRange(address!, network, prefixLength))
                {
                    return true;
                }

                continue;
            }

            if (IsValidHostPattern(rule) && FilePolicyMatcher.MatchesWildcard(StripBrackets(rule), target))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Checks one rule against the grammar in the type remarks.</summary>
    /// <param name="rule">The rule as typed; surrounding white space is ignored.</param>
    /// <returns>
    /// <see langword="true"/> for <see cref="LocalRule"/>, a well-formed CIDR range, or a host pattern of at
    /// most <see cref="ProxySettings.MaxBypassRuleLength"/> units made of letters, digits and the characters
    /// <c>. - _ : * ? [ ]</c>.
    /// </returns>
    public static bool IsValidRule(string? rule)
    {
        if (string.IsNullOrWhiteSpace(rule))
        {
            return false;
        }

        string trimmed = rule.Trim();
        if (trimmed.Length > ProxySettings.MaxBypassRuleLength)
        {
            return false;
        }

        if (string.Equals(trimmed, LocalRule, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return trimmed.Contains('/') ? TryParseRange(trimmed, out _, out _) : IsValidHostPattern(trimmed);
    }

    private static bool IsValidHostPattern(string rule)
    {
        foreach (char c in rule)
        {
            bool allowed = char.IsLetterOrDigit(c) || c is '.' or '-' or '_' or ':' or '*' or '?' or '[' or ']';
            if (!allowed)
            {
                return false;
            }
        }

        return rule.Length > 0;
    }

    private static bool TryParseRange(string rule, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IPAddress? network, out int prefixLength)
    {
        network = null;
        prefixLength = 0;

        int slash = rule.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0 || slash == rule.Length - 1)
        {
            return false;
        }

        if (!IPAddress.TryParse(StripBrackets(rule[..slash]), out IPAddress? parsed)
            || !int.TryParse(rule.AsSpan(slash + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int length))
        {
            return false;
        }

        int bits = parsed.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        if (length > bits)
        {
            return false;
        }

        network = parsed;
        prefixLength = length;
        return true;
    }

    private static bool IsInRange(IPAddress address, IPAddress network, int prefixLength)
    {
        if (address.IsIPv4MappedToIPv6 && network.AddressFamily == AddressFamily.InterNetwork)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily != network.AddressFamily)
        {
            return false;
        }

        Span<byte> addressBytes = stackalloc byte[16];
        Span<byte> networkBytes = stackalloc byte[16];
        if (!address.TryWriteBytes(addressBytes, out int addressLength)
            || !network.TryWriteBytes(networkBytes, out int networkLength)
            || addressLength != networkLength)
        {
            return false;
        }

        int fullBytes = prefixLength / 8;
        for (int i = 0; i < fullBytes; i++)
        {
            if (addressBytes[i] != networkBytes[i])
            {
                return false;
            }
        }

        int remainingBits = prefixLength % 8;
        if (remainingBits == 0)
        {
            return true;
        }

        int mask = 0xFF << (8 - remainingBits) & 0xFF;
        return (addressBytes[fullBytes] & mask) == (networkBytes[fullBytes] & mask);
    }

    private static string StripBrackets(string host) =>
        host.Length > 2 && host[0] == '[' && host[^1] == ']' ? host[1..^1] : host;
}
