using System.Globalization;
using System.Text;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Renci.SshNet;

namespace Drivio.Providers.Sftp.Internal;

/// <summary>One address the drive can be reached at.</summary>
/// <param name="Index">0 for the primary address, n for the n-th alternate address.</param>
/// <param name="Host">Host name or address, IPv6 without brackets.</param>
/// <param name="Port">TCP port.</param>
internal sealed record SftpEndpoint(int Index, string Host, int Port)
{
    /// <summary><c>host:port</c>, IPv6 in brackets; the form reported in <see cref="ProviderInfo.Address"/>.</summary>
    public string Display => Host.Contains(':', StringComparison.Ordinal)
        ? string.Create(CultureInfo.InvariantCulture, $"[{Host}]:{Port}")
        : string.Create(CultureInfo.InvariantCulture, $"{Host}:{Port}");

    /// <summary>The key of the address in the stored host-key fingerprints.</summary>
    public string PinKey => HostKeyPins.AddressKey(Host, Port);
}

/// <summary>The proxy as the SSH client library takes it.</summary>
internal sealed record SftpProxy(ProxyTypes Type, string Host, int Port, string? UserName, string? Password);

/// <summary>
/// The connection settings of one SFTP drive, read once from the <see cref="ProviderContext"/>: every field
/// of the catalogue's SFTP form, the learned values, the secrets, the time limits and the proxy.
/// </summary>
internal sealed record SftpSettings
{
    /// <summary>Settings key reported for a proxy the protocol cannot use.</summary>
    public const string ProxySettingKey = "proxy";

    /// <summary>The addresses to try, primary first; <see cref="AddressOrder"/> says in which order.</summary>
    public required IReadOnlyList<SftpEndpoint> Endpoints { get; init; }

    /// <summary>Indexes into <see cref="Endpoints"/> in the order to try them.</summary>
    public required IReadOnlyList<int> AddressOrder { get; init; }

    public required string UserName { get; init; }

    /// <summary>Sign in as <c>anonymous</c> using an empty password, ignoring stored personal credentials.</summary>
    public bool Anonymous { get; init; }

    /// <summary>The password; also tried as key passphrase when none is stored. Confidential.</summary>
    public string? Password { get; init; }

    /// <summary>The private key in text form (OpenSSH, PEM, PKCS#8 or PuTTY). Confidential.</summary>
    public string? PrivateKey { get; init; }

    /// <summary>The path of the key file as chosen in the form, read when the content was not stored.</summary>
    public string? KeyFilePath { get; init; }

    /// <summary>The passphrase of the private key. Confidential.</summary>
    public string? KeyPassphrase { get; init; }

    /// <summary>The configured remote path; <c>null</c> for the account's home directory.</summary>
    public string? RootPath { get; init; }

    public required Encoding Encoding { get; init; }

    public required HostKeyPins HostKeys { get; init; }

    public required TimeSpan ConnectTimeout { get; init; }

    public required TimeSpan RequestTimeout { get; init; }

    public required TimeSpan KeepAlive { get; init; }

    /// <summary>How long a sign-in prompt may wait for the user (<see cref="ProviderTimeouts.Prompt"/>).</summary>
    public TimeSpan PromptTimeout { get; init; } = ProviderTimeouts.Default.Prompt;

    public SftpProxy? Proxy { get; init; }

    /// <summary>Whether any private-key material is configured.</summary>
    public bool HasKey => PrivateKey is not null || KeyFilePath is not null;

    /// <summary>Reads and checks the settings.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidConfiguration"/> naming the setting at fault.</exception>
    public static SftpSettings From(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        string host = NormalizeHost(context.GetRequired(FieldKeys.Host));
        int port = ReadPort(context);
        bool anonymous = context.GetBoolean(FieldKeys.Anonymous, false);
        string user = anonymous ? "anonymous" : context.GetRequired(FieldKeys.UserName);

        var endpoints = new List<SftpEndpoint> { new(0, host, port) };
        int index = 1;
        foreach (AddressEntry entry in context.GetAddresses(FieldKeys.AlternateAddress))
        {
            endpoints.Add(new SftpEndpoint(index++, NormalizeHost(entry.Host), entry.Port ?? port));
        }

        string? charset = context.GetString(FieldKeys.Charset);
        Encoding encoding = SftpEncodings.Resolve(charset, context.Descriptor)
            ?? throw StorageException.InvalidConfiguration(FieldKeys.Charset, "the file-name encoding is not available on this computer");

        string keySecret = context.Descriptor.GetField(FieldKeys.KeyFile)?.ContentSecretKey ?? ProviderSecretKeys.PrivateKey;
        string? privateKey = anonymous ? null : context.GetSecret(keySecret);
        string? keyFile = anonymous ? null : context.GetString(FieldKeys.KeyFile);

        TimeSpan request = context.Timeouts.Request;
        int formTimeout = context.GetInt32(FieldKeys.TimeoutSeconds, 0);
        if (formTimeout > 0)
        {
            request = TimeSpan.FromSeconds(formTimeout);
        }

        return new SftpSettings
        {
            Endpoints = endpoints,
            AddressOrder = context.GetAddressOrder(),
            UserName = user,
            Anonymous = anonymous,
            Password = anonymous ? string.Empty : context.GetSecret(FieldKeys.Password),
            PrivateKey = string.IsNullOrWhiteSpace(privateKey) ? null : privateKey,
            KeyFilePath = string.IsNullOrWhiteSpace(keyFile) ? null : keyFile,
            KeyPassphrase = anonymous ? null : context.GetSecret(FieldKeys.KeyPassphrase),
            RootPath = SftpMountPath.FromLoginFolder(context.EffectiveSettings) ?? context.GetString(FieldKeys.Path),
            Encoding = encoding,
            HostKeys = HostKeyPins.Parse(context.GetString(FieldKeys.HostKey)),
            ConnectTimeout = Positive(context.Timeouts.Connect, TimeSpan.FromSeconds(30)),
            RequestTimeout = Positive(request, TimeSpan.FromMilliseconds(EngineLimits.DefaultRemoteRequestTimeoutMilliseconds)),
            KeepAlive = context.Timeouts.KeepAlive > TimeSpan.Zero ? context.Timeouts.KeepAlive : TimeSpan.Zero,
            PromptTimeout = Positive(context.Timeouts.Prompt, ProviderTimeouts.Default.Prompt),
            Proxy = MapProxy(context.Proxy),
        };
    }

    /// <summary>
    /// Resolves the configured remote path against the account's home directory: empty means the home
    /// directory, <c>~</c> and <c>~/sub</c> are relative to it, anything else is absolute.
    /// </summary>
    public static string ResolveRoot(string? configured, string home)
    {
        string trimmed = configured?.Trim() ?? string.Empty;
        string combined = trimmed.Length == 0 || trimmed == "~"
            ? home
            : trimmed.StartsWith("~/", StringComparison.Ordinal)
                ? home.TrimEnd('/') + "/" + trimmed[2..]
                : trimmed.Replace('\\', '/');

        return RemotePath.Normalize(combined.StartsWith('/') ? combined : "/" + combined);
    }

    private static int ReadPort(ProviderContext context)
    {
        string? text = context.GetString(FieldKeys.Port);
        if (text is null)
        {
            return context.Preset.SecurePort ?? SftpDefaults.Port;
        }

        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535)
        {
            throw StorageException.InvalidConfiguration(FieldKeys.Port, "the port must be a number from 1 to 65535");
        }

        return port;
    }

    private static string NormalizeHost(string host)
    {
        string value = host.Trim();
        if (value.StartsWith('[') && value.EndsWith(']'))
        {
            value = value[1..^1];
        }

        if (value.Length == 0 || value.Any(static c => char.IsWhiteSpace(c) || c is '/' or '\\' or '@'))
        {
            throw StorageException.InvalidConfiguration(FieldKeys.Host, "the server address is not a host name or an IP address");
        }

        return value;
    }

    private static SftpProxy? MapProxy(ProviderProxy? proxy)
    {
        if (proxy is null)
        {
            return null;
        }

        ProxyTypes type = proxy.Kind switch
        {
            ProxyKind.Http => ProxyTypes.Http,
            ProxyKind.Socks4 => ProxyTypes.Socks4,
            ProxyKind.Socks5 => ProxyTypes.Socks5,
            _ => throw StorageException.InvalidConfiguration(ProxySettingKey, $"a proxy of kind {proxy.Kind} cannot carry SFTP connections"),
        };

        if (string.IsNullOrWhiteSpace(proxy.Host) || proxy.Port is < 1 or > 65535)
        {
            throw StorageException.InvalidConfiguration(ProxySettingKey, "the proxy needs a host and a port from 1 to 65535");
        }

        return new SftpProxy(type, proxy.Host.Trim(), proxy.Port, string.IsNullOrEmpty(proxy.UserName) ? null : proxy.UserName, proxy.Password);
    }

    private static TimeSpan Positive(TimeSpan value, TimeSpan fallback) => value > TimeSpan.Zero ? value : fallback;

    /// <summary>Hides every secret.</summary>
    public override string ToString() =>
        $"SftpSettings {{ Endpoints = {Endpoints.Count}, HasPassword = {Password is not null}, HasKey = {HasKey}, Encoding = {Encoding.WebName} }}";
}
