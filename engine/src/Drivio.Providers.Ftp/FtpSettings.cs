using System.Globalization;
using System.Security.Authentication;
using System.Text;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.Ftp;

/// <summary>How the control and data connections of one address are protected.</summary>
internal enum FtpTlsMode
{
    /// <summary>Plain FTP.</summary>
    None = 0,

    /// <summary>Explicit FTP over TLS: the connection starts in plain text and is upgraded with <c>AUTH TLS</c>.</summary>
    Explicit = 1,

    /// <summary>Implicit FTP over TLS: the connection is encrypted from the first byte.</summary>
    Implicit = 2,
}

/// <summary>One address of a drive, as tried at connect.</summary>
/// <param name="Index">0 for the primary address, n for the n-th alternate address.</param>
/// <param name="Host">Host name or address, without brackets.</param>
/// <param name="Port">TCP port.</param>
/// <param name="Tls">The protection of this address.</param>
internal sealed record FtpEndpoint(int Index, string Host, int Port, FtpTlsMode Tls)
{
    /// <summary>The address as <c>host:port</c>, IPv6 addresses in brackets; no scheme, path or credentials.</summary>
    public string Address =>
        string.Create(CultureInfo.InvariantCulture, $"{(Host.Contains(':', StringComparison.Ordinal) ? "[" + Host + "]" : Host)}:{Port}");
}

/// <summary>
/// The connection settings of one FTP drive, read once from the <see cref="ProviderContext"/>: addresses in
/// the order they are tried, account, TLS choices, transfer options, file-name encoding and time limits.
/// Immutable.
/// </summary>
internal sealed class FtpSettings
{
    /// <summary>The password sent for anonymous sign-in: an address of a reserved example domain, never personal data.</summary>
    public const string AnonymousPassword = "anonymous@example.com";

    /// <summary>The user name of anonymous sign-in.</summary>
    public const string AnonymousUser = "anonymous";

    /// <summary>The default control port of plain and explicit FTP.</summary>
    public const int PlainPort = 21;

    /// <summary>The default control port of implicit FTP over TLS.</summary>
    public const int ImplicitPort = 990;

    static FtpSettings()
    {
        // The legacy code pages of the file-name encoding list are not part of .NET without this provider.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private FtpSettings()
    {
    }

    /// <summary>The addresses to try, in order; never empty.</summary>
    public required IReadOnlyList<FtpEndpoint> Endpoints { get; init; }

    /// <summary>The server folder that becomes the root of the drive: starts with '/', no trailing '/'.</summary>
    public required StoragePath RootPath { get; init; }

    /// <summary>Whether the drive signs in anonymously.</summary>
    public required bool Anonymous { get; init; }

    /// <summary>The account name; <c>null</c> for anonymous drives and when none is configured.</summary>
    public string? UserName { get; init; }

    /// <summary>Passive mode (the client opens the data connections) as opposed to active mode.</summary>
    public required bool Passive { get; init; }

    /// <summary>Whether compressed transfers (<c>MODE Z</c>) are wanted when the server offers them.</summary>
    public required bool ModeZ { get; init; }

    /// <summary>
    /// The TLS versions offered first. TLS 1.2 unless the drive demands TLS 1.3: the client library cannot
    /// close a TLS 1.3 data connection cleanly (the server's session tickets are left unread, the socket is
    /// reset, and the server's reply to an upload never arrives), so TLS 1.3 is only used when the server or
    /// the drive's setting leaves no choice.
    /// </summary>
    public required SslProtocols SslProtocols { get; init; }

    /// <summary>The TLS versions offered when the server refuses <see cref="SslProtocols"/>; <c>null</c> for none.</summary>
    public SslProtocols? SslFallback { get; init; }

    /// <summary>The configured lowest TLS version as stored, or <see cref="ChoiceValues.TlsAuto"/>.</summary>
    public required string TlsMinimum { get; init; }

    /// <summary>The encoding of file names and commands; refuses to encode characters it cannot represent.</summary>
    public required Encoding Encoding { get; init; }

    /// <summary>The configured encoding name, as stored.</summary>
    public required string CharsetName { get; init; }

    /// <summary>Whether <see cref="Encoding"/> is UTF-8.</summary>
    public bool IsUtf8 => Encoding.CodePage == 65001;

    /// <summary>Longest time to establish a connection.</summary>
    public required TimeSpan ConnectTimeout { get; init; }

    /// <summary>Longest time one request or transfer may stay without progress.</summary>
    public required TimeSpan RequestTimeout { get; init; }

    /// <summary>Idle time after which a pooled connection is checked before it is used again.</summary>
    public required TimeSpan KeepAlive { get; init; }

    /// <summary>The SHA-256 thumbprint of a certificate the user accepted and remembered, normalised; <c>null</c> for none.</summary>
    public string? PinnedThumbprint { get; init; }

    /// <summary>The proxy to route connections through; <c>null</c> for direct connections.</summary>
    public ProviderProxy? Proxy { get; init; }

    /// <summary>The address of the drive as the user typed it, for prompts; never a secret.</summary>
    public required string DisplayHost { get; init; }

    /// <summary>
    /// Reads the settings of a drive.
    /// </summary>
    /// <param name="context">The provider context.</param>
    /// <returns>The settings.</returns>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidConfiguration"/> naming the field at fault.</exception>
    public static FtpSettings FromContext(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        string host = NormalizeHost(context.GetRequired(FieldKeys.Host), FieldKeys.Host);
        bool secure = context.GetBoolean(FieldKeys.Secure, context.Preset.Secure ?? false);
        bool isExplicit = context.GetBoolean(FieldKeys.FtpExplicit, true);
        int defaultPort = secure && !isExplicit ? ImplicitPort : PlainPort;
        string? portText = context.GetString(FieldKeys.Port);
        int port = defaultPort;
        if (portText is not null)
        {
            if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535)
            {
                throw StorageException.InvalidConfiguration(FieldKeys.Port, "the port must be a number from 1 to 65535");
            }
        }

        string? rawAlternates = context.GetString(FieldKeys.AlternateAddress);
        if (!AddressList.TryParse(rawAlternates, out IReadOnlyList<AddressEntry>? alternates))
        {
            throw StorageException.InvalidConfiguration(FieldKeys.AlternateAddress, "the alternate address is not a valid host and port");
        }

        var candidates = new List<FtpEndpoint> { new(0, host, port, Mode(secure, isExplicit)) };
        for (int i = 0; i < alternates.Count; i++)
        {
            AddressEntry entry = alternates[i];
            bool alternateSecure = entry.Secure ?? secure;
            candidates.Add(new FtpEndpoint(
                i + 1,
                NormalizeHost(entry.Host, FieldKeys.AlternateAddress),
                entry.Port ?? port,
                Mode(alternateSecure, isExplicit)));
        }

        var ordered = new List<FtpEndpoint>(candidates.Count);
        foreach (int index in context.GetAddressOrder())
        {
            if (index >= 0 && index < candidates.Count)
            {
                ordered.Add(candidates[index]);
            }
        }

        if (ordered.Count == 0)
        {
            ordered.Add(candidates[0]);
        }

        bool anonymous = context.GetBoolean(FieldKeys.Anonymous, false);
        string? userName = anonymous ? null : context.GetString(FieldKeys.UserName);
        if (!anonymous && userName is null)
        {
            throw StorageException.MissingSetting(FieldKeys.UserName);
        }

        string tlsMinimum = context.GetString(FieldKeys.TlsVersion, ChoiceValues.TlsAuto);
        // FTP data channels in the client library work reliably with TLS 1.2. Offer it first,
        // then try TLS 1.3 if a server only accepts the newer protocol. A legacy minimum is
        // confined to this drive; Schannel still refuses any version disabled by Windows.
#pragma warning disable SYSLIB0039, CS0618 // Explicit user-selected legacy protocols; Schannel remains authoritative.
        (SslProtocols protocols, SslProtocols? fallback) = tlsMinimum switch
        {
            ChoiceValues.TlsAuto or ChoiceValues.Tls12 => (SslProtocols.Tls12, (SslProtocols?)SslProtocols.Tls13),
            ChoiceValues.Tls13 => (SslProtocols.Tls13, null),
            ChoiceValues.Tls11 => (SslProtocols.Tls11 | SslProtocols.Tls12, (SslProtocols?)SslProtocols.Tls13),
            ChoiceValues.Tls10 => (SslProtocols.Tls | SslProtocols.Tls11 | SslProtocols.Tls12, (SslProtocols?)SslProtocols.Tls13),
            ChoiceValues.Ssl30 => (SslProtocols.Ssl3 | SslProtocols.Tls | SslProtocols.Tls11 | SslProtocols.Tls12, (SslProtocols?)SslProtocols.Tls13),
            _ => throw StorageException.InvalidConfiguration(FieldKeys.TlsVersion, "the lowest TLS version is not a supported choice"),
        };
#pragma warning restore SYSLIB0039, CS0618

        string charset = context.GetString(FieldKeys.Charset, "utf-8");
        Encoding encoding = ResolveEncoding(context.Descriptor, charset);

        TimeSpan request = context.Timeouts.Request;
        int timeoutSeconds = context.GetInt32(FieldKeys.TimeoutSeconds, 0);
        if (timeoutSeconds > 0)
        {
            request = TimeSpan.FromSeconds(timeoutSeconds);
        }

        bool passive = context.GetBoolean(FieldKeys.FtpPassive, true);
        if (context.Proxy is { } proxy)
        {
            if (proxy.Kind is not (ProxyKind.Http or ProxyKind.Socks4 or ProxyKind.Socks4A or ProxyKind.Socks5 or ProxyKind.FtpUser))
            {
                throw new StorageException(
                    StorageErrorKind.InvalidConfiguration,
                    $"The proxy kind {proxy.Kind} cannot carry FTP connections; use an HTTP, SOCKS or USER@host proxy.");
            }

            if (!passive)
            {
                throw StorageException.InvalidConfiguration(FieldKeys.FtpPassive, "active mode cannot be used through a proxy; switch the drive to passive mode");
            }
        }

        string? pinned = context.GetString(FieldKeys.CertificateThumbprint);
        return new FtpSettings
        {
            Endpoints = ordered,
            RootPath = ParseRootPath(context.GetString(FieldKeys.Path) ?? context.Preset.Path),
            Anonymous = anonymous,
            UserName = userName,
            Passive = passive,
            ModeZ = context.GetBoolean(FieldKeys.FtpModeZ, false),
            SslProtocols = protocols,
            SslFallback = fallback,
            TlsMinimum = tlsMinimum,
            Encoding = encoding,
            CharsetName = charset,
            ConnectTimeout = Positive(context.Timeouts.Connect, TimeSpan.FromSeconds(30)),
            RequestTimeout = Positive(request, TimeSpan.FromSeconds(100)),
            KeepAlive = context.Timeouts.KeepAlive,
            PinnedThumbprint = pinned is null ? null : NormalizeThumbprint(pinned),
            Proxy = context.Proxy,
            DisplayHost = host,
        };
    }

    /// <summary>
    /// The configured remote path as the root of the drive: empty means the server root; a missing leading
    /// '/' is added; back-slashes typed out of Windows habit separate folders like '/'.
    /// </summary>
    public static StoragePath ParseRootPath(string? path) =>
        string.IsNullOrWhiteSpace(path) ? StoragePath.Root : StoragePath.Parse(path.Trim().Replace('\\', '/'));

    /// <summary>
    /// The encoding for a stored encoding name: the code page the catalogue lists next to the name, else the
    /// name itself. The encoder refuses characters the code page cannot represent instead of replacing them.
    /// </summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidConfiguration"/> for an unknown name.</exception>
    public static Encoding ResolveEncoding(ProviderDescriptor descriptor, string charset)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        int? codePage = null;
        if (descriptor.GetField(FieldKeys.Charset) is { } field)
        {
            foreach (ProviderFieldChoice choice in field.Choices)
            {
                if (string.Equals(choice.Value, charset, StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(choice.Detail, NumberStyles.None, CultureInfo.InvariantCulture, out int listed))
                {
                    codePage = listed;
                    break;
                }
            }
        }

        try
        {
            if (codePage == 65001 || string.Equals(charset, "utf-8", StringComparison.OrdinalIgnoreCase) || string.Equals(charset, "utf8", StringComparison.OrdinalIgnoreCase))
            {
                return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
            }

            return codePage is { } page
                ? Encoding.GetEncoding(page, EncoderFallback.ExceptionFallback, DecoderFallback.ReplacementFallback)
                : Encoding.GetEncoding(charset, EncoderFallback.ExceptionFallback, DecoderFallback.ReplacementFallback);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            throw StorageException.InvalidConfiguration(FieldKeys.Charset, "the file-name encoding is not known on this computer");
        }
    }

    /// <summary>A certificate thumbprint as upper-case hexadecimal without separators.</summary>
    public static string NormalizeThumbprint(string thumbprint)
    {
        ArgumentNullException.ThrowIfNull(thumbprint);
        var builder = new StringBuilder(thumbprint.Length);
        foreach (char c in thumbprint)
        {
            if (char.IsAsciiHexDigit(c))
            {
                builder.Append(char.ToUpperInvariant(c));
            }
        }

        return builder.ToString();
    }

    /// <summary>The TLS mode of an address from the secure switch and the explicit switch.</summary>
    public static FtpTlsMode Mode(bool secure, bool isExplicit) =>
        !secure ? FtpTlsMode.None : isExplicit ? FtpTlsMode.Explicit : FtpTlsMode.Implicit;

    private static string NormalizeHost(string host, string settingKey)
    {
        string value = host.Trim();
        if (value.StartsWith('[') && value.EndsWith(']'))
        {
            value = value[1..^1];
        }

        if (value.Length == 0 || value.Any(c => char.IsWhiteSpace(c) || c is '/' or '\\' or '@' or '?' or '#'))
        {
            throw StorageException.InvalidConfiguration(settingKey, "the server address must be a host name or an IP address without scheme, path or account");
        }

        return value;
    }

    private static TimeSpan Positive(TimeSpan value, TimeSpan fallback) => value > TimeSpan.Zero ? value : fallback;
}
