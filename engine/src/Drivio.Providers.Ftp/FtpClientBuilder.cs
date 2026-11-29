using System.Net;
using FluentFTP;
using FluentFTP.Proxy.AsyncProxy;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.Ftp;

/// <summary>The account a connection signs in with. Confidential: never logged.</summary>
/// <param name="UserName">The user name sent with <c>USER</c>.</param>
/// <param name="Password">The password sent with <c>PASS</c>.</param>
internal sealed record FtpCredentials(string UserName, string Password)
{
    /// <summary>Hides the password.</summary>
    public override string ToString() => "FtpCredentials { UserName = *** }";
}

/// <summary>
/// Creates and opens the client-library connections of one drive: configuration from the drive's settings
/// (TLS mode and versions, passive or active data connections, time limits, file-name encoding), the
/// certificate check, the proxy, and the protocol trace. Thread-safe; one per provider.
/// </summary>
internal sealed class FtpClientBuilder(FtpSettings settings, ILogger clientLogger)
{
    private volatile bool _fallback;
    private int _connections;

    /// <summary>The settings the connections are built from.</summary>
    public FtpSettings Settings { get; } = settings;

    /// <summary>The TLS versions offered on new connections.</summary>
    public System.Security.Authentication.SslProtocols Protocols =>
        _fallback && Settings.SslFallback is { } fallback ? fallback : Settings.SslProtocols;

    /// <summary>
    /// Switches new connections to the fallback TLS versions after the server refused the preferred ones.
    /// </summary>
    /// <returns><c>true</c> when there was a fallback that was not in use yet.</returns>
    public bool TryFallBack()
    {
        if (_fallback || Settings.SslFallback is null)
        {
            return false;
        }

        _fallback = true;
        return true;
    }

    /// <summary>
    /// Opens and signs in one control connection. The returned client is connected and authenticated.
    /// </summary>
    /// <param name="endpoint">The address to connect to.</param>
    /// <param name="credentials">The account.</param>
    /// <param name="features">The features detected earlier, to configure the session; <c>null</c> on the first connection.</param>
    /// <param name="check">Receives the certificate decision of this connection.</param>
    /// <param name="cancellationToken">Cancels connecting.</param>
    /// <exception cref="Exception">Library and transport exceptions, unmapped; the caller maps them.</exception>
    public async Task<AsyncFtpClient> OpenAsync(
        FtpEndpoint endpoint,
        FtpCredentials credentials,
        FtpServerFeatures? features,
        FtpCertificateCheck check,
        CancellationToken cancellationToken)
    {
        AsyncFtpClient client = Create(endpoint, credentials, check);
        try
        {
            await client.Connect(cancellationToken).ConfigureAwait(false);
            await ConfigureSessionAsync(client, features, cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch
        {
            await CloseQuietlyAsync(client).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Closes a client without waiting for the server: no <c>QUIT</c>, the sockets are just closed.</summary>
    public async Task CloseQuietlyAsync(AsyncFtpClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (client.IsDisposed)
        {
            return;
        }

        try
        {
            client.Config.DisconnectWithQuit = false;
            await client.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            FtpLog.CloseFailed(clientLogger, exception);
        }
    }

    private AsyncFtpClient Create(FtpEndpoint endpoint, FtpCredentials credentials, FtpCertificateCheck check)
    {
        int connectMilliseconds = Milliseconds(Settings.ConnectTimeout);
        int requestMilliseconds = Milliseconds(Settings.RequestTimeout);
        var config = new FtpConfig
        {
            EncryptionMode = endpoint.Tls switch
            {
                FtpTlsMode.Explicit => FtpEncryptionMode.Explicit,
                FtpTlsMode.Implicit => FtpEncryptionMode.Implicit,
                _ => FtpEncryptionMode.None,
            },
            DataConnectionEncryption = true,
            SslProtocols = Protocols,
            ValidateAnyCertificate = false,
            ValidateCertificateRevocation = false,
            DataConnectionType = Settings.Passive ? FtpDataConnectionType.AutoPassive : FtpDataConnectionType.AutoActive,
            ConnectTimeout = connectMilliseconds,
            DataConnectionConnectTimeout = connectMilliseconds,
            ReadTimeout = requestMilliseconds,
            WriteTimeout = requestMilliseconds,
            DataConnectionReadTimeout = requestMilliseconds,
            DataConnectionWriteTimeout = requestMilliseconds,
            SocketKeepAlive = true,

            // The library would reconnect a TLS control connection on its own after a number of commands;
            // the pool retires such connections itself (FtpConnectionPool), so the library never has to.
            SslSessionLength = 0,
            Noop = false,
            SelfConnectMode = FtpSelfConnectMode.Never,
            Navigate = FtpNavigate.Manual,
            StaleDataCheck = true,
            CheckCapabilities = true,
            DisconnectWithQuit = true,
            TimeConversion = FtpDate.ServerTime,
            ListingParser = FtpParser.Auto,

            // The session stays in binary mode: listings parse the same, and SIZE is refused in ASCII mode
            // by a number of servers.
            ListingDataType = FtpDataType.Binary,
            DownloadDataType = FtpDataType.Binary,
            UploadDataType = FtpDataType.Binary,

            // Names are passed exactly as the store has them; the provider itself refuses what FTP cannot carry
            // (line breaks, NUL). The library's sanitiser would rewrite legitimate names (percent signs, some
            // Unicode characters) and is therefore off.
            SanitizeMode = FtpSanitize.Disabled,
            LogHost = false,
            LogUserName = false,
            LogPassword = false,
            LogToConsole = false,
        };

        var networkCredentials = new NetworkCredential(credentials.UserName, credentials.Password);
        AsyncFtpClient client = CreateClient(endpoint, networkCredentials);
        client.Config = config;
        client.Encoding = Settings.Encoding;
        client.Logger = new FtpClientLogger(clientLogger, Interlocked.Increment(ref _connections));
        client.ValidateCertificate += (_, e) => e.Accept = check.Decide(e.Certificate, e.Chain, e.PolicyErrors);
        return client;
    }

    private AsyncFtpClient CreateClient(FtpEndpoint endpoint, NetworkCredential credentials)
    {
        ProviderProxy? proxy = Settings.Proxy;
        if (proxy is null)
        {
            return new AsyncFtpClient(endpoint.Host, credentials, endpoint.Port);
        }

        var profile = new FtpProxyProfile
        {
            ProxyHost = proxy.Host,
            ProxyPort = proxy.Port,
            ProxyCredentials = string.IsNullOrEmpty(proxy.UserName) ? null : new NetworkCredential(proxy.UserName, proxy.Password),
            FtpHost = endpoint.Host,
            FtpPort = endpoint.Port,
            FtpCredentials = credentials,
        };

        return proxy.Kind switch
        {
            ProxyKind.Http => new AsyncFtpClientHttp11Proxy(profile),
            ProxyKind.Socks4 => new AsyncFtpClientSocks4Proxy(profile),
            ProxyKind.Socks4A => new AsyncFtpClientSocks4aProxy(profile),
            ProxyKind.Socks5 => new AsyncFtpClientSocks5Proxy(profile),
            ProxyKind.FtpUser => new AsyncFtpClientUserAtHostProxy(profile),
            _ => throw new InvalidOperationException($"The proxy kind {proxy.Kind} was not refused by the settings."),
        };
    }

    /// <summary>
    /// Brings a fresh session into the state the provider expects: the file-name encoding agreed with the
    /// server (<c>OPTS UTF8 ON</c> for UTF-8 drives, <c>OPTS UTF8 OFF</c> for legacy code pages on servers that
    /// default to UTF-8) and binary transfers.
    /// </summary>
    private async Task ConfigureSessionAsync(AsyncFtpClient client, FtpServerFeatures? features, CancellationToken cancellationToken)
    {
        bool serverUtf8 = features?.Utf8 ?? client.HasFeature(FtpCapability.UTF8);
        if (serverUtf8)
        {
            // Failures are fine: many servers are in UTF-8 mode permanently and answer 5xx to both forms.
            await client.Execute(Settings.IsUtf8 ? "OPTS UTF8 ON" : "OPTS UTF8 OFF", cancellationToken).ConfigureAwait(false);
        }

        client.Encoding = Settings.Encoding;
        FtpReply type = await client.Execute("TYPE I", cancellationToken).ConfigureAwait(false);
        if (!type.Success)
        {
            throw FtpErrors.FromReply(type, "Switching to binary transfers", StorageErrorKind.NotSupported);
        }
    }

    private static int Milliseconds(TimeSpan value) =>
        value >= TimeSpan.FromMilliseconds(int.MaxValue) ? int.MaxValue : Math.Max(1, (int)value.TotalMilliseconds);
}
