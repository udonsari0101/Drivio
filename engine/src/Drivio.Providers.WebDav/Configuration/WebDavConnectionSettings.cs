using System.Globalization;
using System.Net;
using System.Security.Authentication;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.WebDav.Configuration;

/// <summary>One address the provider may connect to: the primary address or an alternate one.</summary>
/// <param name="Index">0 for the primary address, n for the n-th alternate address.</param>
/// <param name="Secure">Whether https is used.</param>
/// <param name="Host">Host name, IPv4 address or IPv6 address without brackets.</param>
/// <param name="Port">TCP port.</param>
internal sealed record WebDavAddress(int Index, bool Secure, string Host, int Port)
{
    /// <summary>The host as it appears in a URL: IPv6 addresses in brackets.</summary>
    public string UriHost => Host.Contains(':', StringComparison.Ordinal) ? "[" + Host + "]" : Host;

    /// <summary>The URL scheme.</summary>
    public string Scheme => Secure ? "https" : "http";

    /// <summary><c>host:port</c>, as <see cref="ProviderInfo.Address"/> wants it.</summary>
    public string Display => string.Create(CultureInfo.InvariantCulture, $"{UriHost}:{Port}");

    /// <summary>The server's base address, <c>scheme://host:port/</c>.</summary>
    public Uri ServerUri => new(string.Create(CultureInfo.InvariantCulture, $"{Scheme}://{UriHost}:{Port}/"), UriKind.Absolute);
}

/// <summary>
/// Everything the provider needs from a <see cref="ProviderContext"/>, resolved and checked once: addresses in
/// the order to try, root path, account, TLS, time limits, chunked upload and the pinned certificate.
/// </summary>
internal sealed class WebDavConnectionSettings
{
    /// <summary>The descriptor's server brand (<c>nextcloud</c>, <c>synology</c>, ...), or <c>null</c> for generic WebDAV.</summary>
    public required string? Brand { get; init; }

    /// <summary>The addresses to try at connect, in order. Never empty.</summary>
    public required IReadOnlyList<WebDavAddress> Addresses { get; init; }

    /// <summary>The configured remote path, decoded, starting and ending with '/'.</summary>
    public required string RootPath { get; init; }

    /// <summary>Connect without an account.</summary>
    public required bool Anonymous { get; init; }

    /// <summary>The account name; <c>null</c> when anonymous or not set.</summary>
    public required string? UserName { get; init; }

    /// <summary>The TLS versions to allow; <see cref="SslProtocols.None"/> leaves the choice to the system.</summary>
    public required SslProtocols TlsProtocols { get; init; }

    /// <summary>Whether a minimum TLS version was chosen explicitly (not "auto").</summary>
    public required bool TlsMinimumExplicit { get; init; }

    /// <summary>Longest time one request may stay without progress.</summary>
    public required TimeSpan RequestTimeout { get; init; }

    /// <summary>Longest time to establish a connection.</summary>
    public required TimeSpan ConnectTimeout { get; init; }

    /// <summary>Whether the drive asks for chunked uploads (the "upload large files in chunks" switch).</summary>
    public required bool ChunkedUpload { get; init; }

    /// <summary>Chunk size in bytes, within the engine's bounds.</summary>
    public required long ChunkSizeBytes { get; init; }

    /// <summary>Chunks sent at the same time.</summary>
    public required int ChunkParallelism { get; init; }

    /// <summary>SHA-256 thumbprint (upper-case hex) of the certificate the user accepted for this drive; <c>null</c> for none.</summary>
    public required string? PinnedThumbprint { get; init; }

    /// <summary>The proxy for all traffic; <c>null</c> for a direct connection.</summary>
    public required IWebProxy? Proxy { get; init; }

    public Action<HttpRequestMessage>? AuthorizeHttpRequest { get; init; }

    /// <summary>The user-agent text.</summary>
    public required string UserAgent { get; init; }

    /// <summary>Reads and checks the settings of a drive.</summary>
    /// <param name="context">The drive's context.</param>
    /// <param name="rootPath">
    /// The decoded root path a composing provider names (<see cref="WebDavCompositionOptions.RootPath"/>);
    /// <c>null</c> to read the path field.
    /// </param>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidConfiguration"/> naming the setting at fault.</exception>
    public static WebDavConnectionSettings Resolve(ProviderContext context, string? rootPath = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ProviderPreset preset = context.Preset;

        bool secure = context.GetBoolean(FieldKeys.Secure, preset.Secure ?? true);
        string host = NormalizeHost(context.GetString(FieldKeys.Host));
        int defaultPort = preset.GetPort(secure) ?? (secure ? 443 : 80);
        int port = ParsePort(context.GetString(FieldKeys.Port), defaultPort);

        var addresses = new List<WebDavAddress>();
        IReadOnlyList<AddressEntry> alternates = context.GetAddresses(FieldKeys.AlternateAddress);
        foreach (int index in context.GetAddressOrder())
        {
            if (index == 0)
            {
                addresses.Add(new WebDavAddress(0, secure, host, port));
            }
            else if (index - 1 < alternates.Count)
            {
                AddressEntry entry = alternates[index - 1];
                string alternateHost = entry.Host.Trim().Trim('[', ']');
                if (alternateHost.Length == 0)
                {
                    continue;
                }

                addresses.Add(new WebDavAddress(index, entry.Secure ?? secure, alternateHost, entry.Port ?? port));
            }
        }

        if (addresses.Count == 0)
        {
            addresses.Add(new WebDavAddress(0, secure, host, port));
        }

        bool anonymous = context.GetBoolean(FieldKeys.Anonymous, false);
        string? userName = anonymous ? null : context.GetString(FieldKeys.UserName);

        string tls = context.GetString(FieldKeys.TlsVersion, ChoiceValues.TlsAuto);
        bool anySecure = addresses.Any(address => address.Secure);
        SslProtocols protocols = anySecure ? WebDavConventions.ToSslProtocols(tls) : SslProtocols.None;

        bool chunkField = context.Descriptor.GetField(FieldKeys.Chunked) is not null;
        bool chunked = chunkField && context.GetBoolean(FieldKeys.Chunked, false);
        long chunkMegabytes = context.GetInt64(FieldKeys.ChunkSizeMb, EngineLimits.DefaultChunkSizeBytes >> 20);
        long chunkBytes = Math.Clamp(
            chunkMegabytes > 0 && chunkMegabytes < (long.MaxValue >> 20) ? chunkMegabytes << 20 : EngineLimits.DefaultChunkSizeBytes,
            EngineLimits.MinChunkSizeBytes,
            EngineLimits.MaxChunkSizeBytes);
        int parallel = Math.Clamp(context.GetInt32(FieldKeys.ParallelTransfers, EngineLimits.DefaultChunkParallelism), 1, EngineLimits.MaxChunkParallelism);

        IWebProxy? proxy = null;
        if (context.Proxy is { } providerProxy)
        {
            proxy = providerProxy.ToWebProxy()
                ?? throw new StorageException(
                    StorageErrorKind.InvalidConfiguration,
                    $"The proxy kind {providerProxy.Kind} cannot carry WebDAV traffic; use an HTTP or SOCKS proxy.");
        }

        string? pinned = context.GetString(FieldKeys.CertificateThumbprint);
        return new WebDavConnectionSettings
        {
            Brand = preset.ServerBrand,
            AuthorizeHttpRequest = context.AuthorizeHttpRequest,
            Addresses = addresses.AsReadOnly(),
            RootPath = rootPath is null
                ? WebDavConventions.NormalizeRootPath(context.GetString(FieldKeys.Path))
                : WebDavConventions.NormalizeDecodedPath(rootPath),
            Anonymous = anonymous,
            UserName = userName,
            TlsProtocols = protocols,
            TlsMinimumExplicit = anySecure && protocols != SslProtocols.None,
            RequestTimeout = WebDavConventions.ResolveRequestTimeout(context),
            ConnectTimeout = context.Timeouts.Connect > TimeSpan.Zero ? context.Timeouts.Connect : ProviderTimeouts.Default.Connect,
            ChunkedUpload = chunked,
            ChunkSizeBytes = chunkBytes,
            ChunkParallelism = parallel,
            PinnedThumbprint = pinned is null ? null : WebDavConventions.NormalizeThumbprint(pinned),
            Proxy = proxy,
            UserAgent = string.IsNullOrWhiteSpace(context.UserAgent) ? "Drivio" : context.UserAgent,
        };
    }

    /// <summary>The path field as a decoded absolute path that starts and ends with '/' (<see cref="WebDavConventions.NormalizeRootPath"/>).</summary>
    internal static string NormalizeRootPath(string? path) => WebDavConventions.NormalizeRootPath(path);

    private static string NormalizeHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            throw StorageException.MissingSetting(FieldKeys.Host);
        }

        string value = host.Trim();
        if (value.StartsWith('[') && value.EndsWith(']'))
        {
            value = value[1..^1];
        }

        if (value.Length == 0
            || value.Contains("://", StringComparison.Ordinal)
            || value.Any(c => char.IsWhiteSpace(c) || c is '/' or '\\' or '@' or '?' or '#'))
        {
            throw StorageException.InvalidConfiguration(FieldKeys.Host, "it must be a host name or an address without scheme, port or path");
        }

        return value;
    }

    private static int ParsePort(string? text, int fallback)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return fallback;
        }

        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535)
        {
            throw StorageException.InvalidConfiguration(FieldKeys.Port, "it must be a number between 1 and 65535");
        }

        return port;
    }
}
