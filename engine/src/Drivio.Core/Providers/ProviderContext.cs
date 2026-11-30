using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Drivio.Core.Storage;

namespace Drivio.Core.Providers;

/// <summary>
/// Read/write access to the protected values of one drive: passwords, keys, tokens, saved sessions.
/// </summary>
/// <remarks>
/// Implementations are thread-safe. Values are opaque text; keys are compared ordinally. The store behind
/// the accessor may be memory-only (drives with "sign in on every connection"), in which case values vanish
/// when the drive disconnects - providers behave the same either way. Nothing read from or written to this
/// interface may be logged. Field values use the field's key; other well-known keys are in
/// <see cref="ProviderSecretKeys"/>.
/// </remarks>
public interface ISecretAccessor
{
    /// <summary>Returns the value stored under <paramref name="key"/>, or <c>null</c> when there is none. Never blocks on user interaction.</summary>
    string? Get(string key);

    /// <summary>
    /// Stores a value; <c>null</c> or an empty string removes the entry. Providers call this to persist a
    /// refreshed or rotated token; the call returns once the value is safe from a crash of the process.
    /// </summary>
    void Set(string key, string? value);

    /// <summary>Whether a non-empty value is stored under <paramref name="key"/>.</summary>
    bool Contains(string key) => !string.IsNullOrEmpty(Get(key));

    /// <summary>
    /// Stores several values as one change: after a crash either all of them or none of them are stored.
    /// A <c>null</c> or empty value removes its entry. Providers use it for values that belong together, such
    /// as a rotated access token with its refresh token and expiry, so that a crash never leaves a new token
    /// next to an old one.
    /// </summary>
    /// <remarks>
    /// The default implementation calls <see cref="Set"/> once per entry, which is not atomic; accessors
    /// backed by a store that can write several keys at once (the engine's, over
    /// <see cref="Drivio.Core.Security.ISecretStore.SetMany"/>) override it.
    /// </remarks>
    /// <param name="values">The entries; must not be <c>null</c>. Keys are compared ordinally.</param>
    /// <exception cref="ArgumentNullException"><paramref name="values"/> is <c>null</c>.</exception>
    void SetMany(IReadOnlyDictionary<string, string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        foreach (KeyValuePair<string, string?> pair in values)
        {
            Set(pair.Key, pair.Value);
        }
    }
}

/// <summary>
/// Receives non-secret facts a provider learned while connecting and that should be stored with the drive:
/// an accepted host-key fingerprint, a pinned certificate thumbprint, a detected regional API host, the
/// resolved home path, the detected server platform.
/// </summary>
/// <remarks>Thread-safe. The engine merges the values into the drive's settings; the provider's own <see cref="ProviderContext.Settings"/> snapshot does not change.</remarks>
public interface IProviderSettingsSink
{
    /// <summary>Stores <paramref name="value"/> under the settings key <paramref name="key"/>; <c>null</c> removes it. Must not be used for secrets.</summary>
    void Set(string key, string? value);
}

/// <summary>The kinds of proxy a connection can be routed through.</summary>
public enum ProxyKind
{
    /// <summary>Direct connection.</summary>
    None = 0,

    /// <summary>HTTP proxy (CONNECT for non-HTTP protocols).</summary>
    Http = 1,

    /// <summary>SOCKS version 4.</summary>
    Socks4 = 2,

    /// <summary>SOCKS version 4a (host names resolved by the proxy).</summary>
    Socks4A = 3,

    /// <summary>SOCKS version 5.</summary>
    Socks5 = 4,

    /// <summary>FTP proxy, "SITE host" flavour. FTP drives only.</summary>
    FtpSite = 5,

    /// <summary>FTP proxy, "USER user@host" flavour. FTP drives only.</summary>
    FtpUser = 6,

    /// <summary>FTP proxy, "OPEN host" flavour. FTP drives only.</summary>
    FtpOpen = 7,

    /// <summary>FTP proxy with two consecutive logins. FTP drives only.</summary>
    FtpDoubleLogin = 8,

    /// <summary>An SSH server used as a jump host (outgoing tunnel).</summary>
    SshTunnel = 9,
}

/// <summary>
/// The proxy a provider routes its connections through, already resolved from the application's proxy
/// settings and the drive's "use proxy" option. Applies to every protocol of the provider, not only HTTP.
/// </summary>
public sealed record ProviderProxy
{
    /// <summary>The kind of proxy; never <see cref="ProxyKind.None"/> (a direct connection is expressed by a <c>null</c> <see cref="ProviderContext.Proxy"/>).</summary>
    public required ProxyKind Kind { get; init; }

    /// <summary>Host name or address of the proxy.</summary>
    public required string Host { get; init; }

    /// <summary>TCP port of the proxy, 1-65535.</summary>
    public required int Port { get; init; }

    /// <summary>Account at the proxy; <c>null</c> for none.</summary>
    public string? UserName { get; init; }

    /// <summary>Password at the proxy; <c>null</c> for none. Confidential.</summary>
    public string? Password { get; init; }

    /// <summary>For <see cref="ProxyKind.SshTunnel"/>: the private key in text form; <c>null</c> for password sign-in. Confidential.</summary>
    public string? PrivateKey { get; init; }

    /// <summary>For <see cref="ProxyKind.SshTunnel"/>: passphrase of <see cref="PrivateKey"/>. Confidential.</summary>
    public string? PrivateKeyPassphrase { get; init; }

    /// <summary>
    /// The proxy as an address with scheme (<c>http</c>, <c>socks4</c>, <c>socks4a</c>, <c>socks5</c>) for
    /// HTTP stacks that take one, without credentials; <c>null</c> for the kinds an HTTP stack cannot use.
    /// </summary>
    public Uri? ToUri()
    {
        string? scheme = Kind switch
        {
            ProxyKind.Http => "http",
            ProxyKind.Socks4 => "socks4",
            ProxyKind.Socks4A => "socks4a",
            ProxyKind.Socks5 => "socks5",
            _ => null,
        };

        if (scheme is null)
        {
            return null;
        }

        string host = Host.Contains(':') && !Host.StartsWith('[') ? "[" + Host + "]" : Host;
        return new Uri(string.Create(CultureInfo.InvariantCulture, $"{scheme}://{host}:{Port}"));
    }

    /// <summary>
    /// The proxy as an <see cref="IWebProxy"/> with its credentials, for HTTP-based providers; <c>null</c> for
    /// the kinds an HTTP stack cannot use. Creates an object only; performs no I/O.
    /// </summary>
    public IWebProxy? ToWebProxy()
    {
        Uri? address = ToUri();
        if (address is null)
        {
            return null;
        }

        var proxy = new WebProxy(address);
        if (!string.IsNullOrEmpty(UserName))
        {
            proxy.Credentials = new NetworkCredential(UserName, Password);
        }

        return proxy;
    }

    /// <summary>Hides the password and the key.</summary>
    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"ProviderProxy {{ Kind = {Kind}, Host = {Host}, Port = {Port}, UserName = {UserName} }}");
}

/// <summary>The time limits a provider applies to its own network calls.</summary>
public sealed record ProviderTimeouts
{
    /// <summary>The defaults: 30 seconds to connect, 100 seconds per request, 30 seconds between keep-alives.</summary>
    public static ProviderTimeouts Default { get; } = new();

    /// <summary>
    /// The limits the engine uses for what the add / edit form asks before a drive exists - loading a
    /// remote list, browsing remote folders, resolving a pasted folder link: the defaults with the request
    /// limit shortened to <see cref="Drivio.Core.FileSystem.EngineLimits.FormRequestTimeoutMilliseconds"/>
    /// (30 seconds), because somebody is waiting in front of the form.
    /// </summary>
    public static ProviderTimeouts Interactive { get; } = new()
    {
        Request = TimeSpan.FromMilliseconds(Drivio.Core.FileSystem.EngineLimits.FormRequestTimeoutMilliseconds),
    };

    /// <summary>Longest time to establish a connection (DNS, TCP, TLS, protocol greeting).</summary>
    public TimeSpan Connect { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Longest time one request may stay without progress: until response headers arrive, and between two
    /// chunks of a body. Not a limit on the total duration of a transfer. Sending the request body counts as
    /// progress: every chunk of an upload body that is written restarts the limit, so a large upload over a
    /// slow link is never cut off while it moves. A drive's own time-out field, where the form has one, takes
    /// precedence over this value.
    /// </summary>
    public TimeSpan Request { get; init; } = TimeSpan.FromSeconds(100);

    /// <summary>Interval of keep-alive traffic on idle control connections; <see cref="TimeSpan.Zero"/> turns it off.</summary>
    public TimeSpan KeepAlive { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Longest time a provider waits for the answer to a question it asked the user through
    /// <see cref="IUserPrompt"/> (a code, a passphrase, a host key) before it gives up with
    /// <see cref="StorageErrorKind.InteractionRequired"/>. Default 5 minutes. The engine's broker may close
    /// the question earlier (withdrawn, cancelled); this is the provider's own upper bound.
    /// </summary>
    public TimeSpan Prompt { get; init; } = TimeSpan.FromMinutes(5);
}

/// <summary>
/// The user-supplied application registration of a service (see <see cref="ProviderApplicationDescriptor"/>):
/// OAuth client id and secret, or developer keys. Read from the settings and the secret store by the engine.
/// </summary>
public sealed record ProviderApplicationSettings
{
    /// <summary>Key of the registration this belongs to (<see cref="ProviderApplicationDescriptor.Key"/>).</summary>
    public required string Key { get; init; }

    /// <summary>The values of the registration form keyed by <see cref="ApplicationFieldKeys"/>, secrets included. Confidential.</summary>
    public required IReadOnlyDictionary<string, string> Values { get; init; }

    /// <summary>The OAuth client id; <c>null</c> when not set.</summary>
    public string? ClientId => Get(ApplicationFieldKeys.ClientId);

    /// <summary>The OAuth client secret; <c>null</c> for public clients.</summary>
    public string? ClientSecret => Get(ApplicationFieldKeys.ClientSecret);

    /// <summary>The directory (tenant) to sign in against, for services that have the notion; <c>null</c> for the service's multi-tenant default.</summary>
    public string? Tenant => Get(ApplicationFieldKeys.Tenant);

    /// <summary>The fixed loopback port registered with the service; <c>null</c> when any port may be used.</summary>
    public int? RedirectPort =>
        int.TryParse(Get(ApplicationFieldKeys.RedirectPort), NumberStyles.None, CultureInfo.InvariantCulture, out int port) && port is >= 1 and <= 65535
            ? port
            : null;

    /// <summary>The value under <paramref name="key"/>, trimmed, or <c>null</c> when missing or empty.</summary>
    public string? Get(string key) =>
        Values.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    /// <summary>Names the registration only; the values are confidential.</summary>
    public override string ToString() => $"ProviderApplicationSettings {{ Key = {Key} }}";
}

/// <summary>
/// Everything a provider factory needs to build, authorise, browse or test a provider for one drive.
/// Immutable; a new context is built for every connection attempt and for every form interaction.
/// </summary>
/// <remarks>
/// Bandwidth limits are deliberately not part of the context: throttling is applied by the provider-neutral
/// transfer layer around the streams a provider returns and consumes.
/// </remarks>
public sealed class ProviderContext
{
    private IReadOnlyDictionary<string, string>? _effectiveSettings;

    /// <summary>Identity of the drive. For a drive that is still being added this is the identity it will get; secrets are scoped to it.</summary>
    public required Guid DriveId { get; init; }

    /// <summary>The catalogue entry of the drive's storage kind: preset, fields and typical capabilities.</summary>
    public required ProviderDescriptor Descriptor { get; init; }

    /// <summary>
    /// The non-secret values of the connection form keyed by <see cref="ProviderField.Key"/>, plus values the
    /// provider stored earlier through <see cref="LearnedSettings"/>. A snapshot; missing keys mean "not set".
    /// </summary>
    public IReadOnlyDictionary<string, string> Settings { get; init; } = ReadOnlyDictionary<string, string>.Empty;

    /// <summary>The protected values of the drive.</summary>
    public required ISecretAccessor Secrets { get; init; }

    /// <summary>Factory for the provider's loggers. Providers log under categories that start with their family key.</summary>
    public ILoggerFactory LoggerFactory { get; init; } = NullLoggerFactory.Instance;

    /// <summary>The proxy to route all connections through; <c>null</c> for a direct connection.</summary>
    public ProviderProxy? Proxy { get; init; }

    /// <summary>Applies a drive's HTTP access gateway credential to eligible requests.</summary>
    public Action<System.Net.Http.HttpRequestMessage>? AuthorizeHttpRequest { get; init; }

    /// <summary>Time limits for the provider's own network calls.</summary>
    public ProviderTimeouts Timeouts { get; init; } = ProviderTimeouts.Default;

    /// <summary>The user-agent text for protocols that send one: product name and version, nothing that identifies the user or the machine.</summary>
    public string UserAgent { get; init; } = "Drivio";

    /// <summary>
    /// The user's application registration for the service named by <see cref="ProviderDescriptor.Application"/>;
    /// <c>null</c> when the kind needs none or the user has not entered one yet (the provider then fails with
    /// <see cref="StorageErrorKind.InvalidConfiguration"/>).
    /// </summary>
    public ProviderApplicationSettings? Application { get; init; }

    /// <summary>
    /// Prompt channel for connect-time questions (one-time code, passphrase, host key, certificate,
    /// credentials); <c>null</c> when the connection attempt is unattended. A provider that needs an answer
    /// and has no channel fails with <see cref="StorageErrorKind.InteractionRequired"/>.
    /// </summary>
    public IUserPrompt? Prompt { get; init; }

    /// <summary>Where the provider stores non-secret facts it learned; <c>null</c> when nothing can be stored (connection tests, form interactions).</summary>
    public IProviderSettingsSink? LearnedSettings { get; init; }

    /// <summary>
    /// The drive will be mounted read-only. Providers may use this to ask the service for narrower
    /// permissions; they do not have to enforce it (the file-system layer does).
    /// </summary>
    public bool ReadOnly { get; init; }

    /// <summary>The clock to use for token expiry and time-outs, so that tests can control time.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>
    /// The order in which the provider tries the drive's addresses, as indexes into the list "primary
    /// address, then the alternate addresses in stored order" (0 is the primary address, n the n-th entry
    /// of <see cref="FieldKeys.AlternateAddress"/>). <c>null</c> (the default) means the primary address
    /// first and then every alternate in stored order. The engine fills it from the drive's fail-over
    /// option and the address that worked last; an address whose index is not listed is not tried.
    /// Providers read it through <see cref="GetAddressOrder"/>.
    /// </summary>
    public IReadOnlyList<int>? AddressOrder { get; init; }

    /// <summary>Key of the drive's storage kind (<see cref="ProviderDescriptor.Key"/>).</summary>
    public string StorageKey => Descriptor.Key;

    /// <summary>Key of the provider family (<see cref="ProviderDescriptor.Family"/>).</summary>
    public string Family => Descriptor.Family;

    /// <summary>The fixed parameters of the storage kind (<see cref="ProviderDescriptor.Preset"/>).</summary>
    public ProviderPreset Preset => Descriptor.Preset;

    /// <summary>
    /// <see cref="Settings"/> completed with the default of every catalogue field that has no stored value
    /// (<see cref="ProviderForm.ApplyDefaults"/>). This is what the typed getters below read, so a provider
    /// never repeats a default that the catalogue already states. Computed once per context.
    /// </summary>
    public IReadOnlyDictionary<string, string> EffectiveSettings =>
        _effectiveSettings ??= ProviderForm.ApplyDefaults(Descriptor.Fields, Settings).AsReadOnly();

    /// <summary>
    /// The trimmed value of a setting from <see cref="EffectiveSettings"/>: the stored value, or the default
    /// of the catalogue field with that key when nothing is stored. <c>null</c> when there is neither.
    /// </summary>
    public string? GetString(string key) =>
        EffectiveSettings.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    /// <summary>The value of a setting, or <paramref name="fallback"/> when <see cref="GetString(string)"/> has none.</summary>
    public string GetString(string key, string fallback) => GetString(key) ?? fallback;

    /// <summary>The value of a setting that must be present.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidConfiguration"/> naming the key when there is no value.</exception>
    public string GetRequired(string key) => GetString(key) ?? throw StorageException.MissingSetting(key);

    /// <summary>A setting as a 32-bit integer in invariant notation; <paramref name="fallback"/> when missing or not a number.</summary>
    public int GetInt32(string key, int fallback) =>
        int.TryParse(GetString(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : fallback;

    /// <summary>A setting as a 64-bit integer in invariant notation; <paramref name="fallback"/> when missing or not a number.</summary>
    public long GetInt64(string key, long fallback) =>
        long.TryParse(GetString(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out long value) ? value : fallback;

    /// <summary>A setting as a boolean (<c>true</c> / <c>false</c>, any letter case); <paramref name="fallback"/> when missing or neither.</summary>
    public bool GetBoolean(string key, bool fallback) =>
        bool.TryParse(GetString(key), out bool value) ? value : fallback;

    /// <summary>The value of a secret, or <c>null</c> when none is stored. Not trimmed.</summary>
    public string? GetSecret(string key)
    {
        string? value = Secrets.Get(key);
        return string.IsNullOrEmpty(value) ? null : value;
    }

    /// <summary>The value of a secret that must be present.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.AuthenticationRequired"/> when nothing is stored: the user has to enter it or sign in.</exception>
    public string GetRequiredSecret(string key) =>
        GetSecret(key) ?? throw new StorageException(StorageErrorKind.AuthenticationRequired, $"The secret '{key}' is not stored.") { SettingKey = key };

    /// <summary>The alternate addresses of an address-list setting, in stored order; empty when none or malformed. Which of them are tried, and in which order, is told by <see cref="GetAddressOrder"/>.</summary>
    public IReadOnlyList<AddressEntry> GetAddresses(string key) =>
        AddressList.TryParse(GetString(key), out IReadOnlyList<AddressEntry>? entries) ? entries : [];

    /// <summary>
    /// The addresses to try at connect, in order, as indexes: 0 for the primary address, n for the n-th
    /// alternate address of <see cref="FieldKeys.AlternateAddress"/>. This is <see cref="AddressOrder"/>
    /// without indexes that do not exist and without repetitions; when <see cref="AddressOrder"/> is
    /// <c>null</c> it is the primary address followed by every alternate in stored order. Never empty: an
    /// order that names no existing address gives the primary address alone.
    /// </summary>
    /// <remarks>
    /// After a successful connect the provider reports the index it used in
    /// <see cref="ProviderInfo.AddressIndex"/> (with the address in <see cref="ProviderInfo.Address"/>) and
    /// stores it with <see cref="Remember"/> under <see cref="FieldKeys.LastAddressIndex"/>.
    /// </remarks>
    public IReadOnlyList<int> GetAddressOrder()
    {
        int count = GetAddresses(FieldKeys.AlternateAddress).Count + 1;
        var order = new List<int>(count);
        if (AddressOrder is null)
        {
            for (int index = 0; index < count; index++)
            {
                order.Add(index);
            }

            return order;
        }

        foreach (int index in AddressOrder)
        {
            if (index >= 0 && index < count && !order.Contains(index))
            {
                order.Add(index);
            }
        }

        if (order.Count == 0)
        {
            order.Add(0);
        }

        return order;
    }

    /// <summary>The folder stored in a remote-folder setting, or <c>null</c> when none or malformed.</summary>
    public RemoteFolderLink? GetFolder(string key) =>
        RemoteFolderLink.TryParse(GetString(key), out RemoteFolderLink? link) ? link : null;

    /// <summary>
    /// The key of the sub-kind (<see cref="ProviderSubKind.Key"/>) the drive mounts, or <c>null</c> for
    /// storage kinds without sub-kinds. Resolved in this order: the fixed sub-kind of a legacy entry
    /// (<see cref="PresetKeys.FixedSubKind"/>); the value of the <see cref="FieldKeys.Location"/> or
    /// <see cref="FieldKeys.Area"/> field; when that value is <see cref="ChoiceValues.LocationFolder"/>, the
    /// source recorded in the picked folder (<see cref="RemoteFolderLink.Source"/>); finally the descriptor's
    /// default sub-kind.
    /// </summary>
    public string? GetSubKind()
    {
        if (Preset.GetValue(PresetKeys.FixedSubKind) is { Length: > 0 } fixedSubKind)
        {
            return fixedSubKind;
        }

        string? location = GetString(FieldKeys.Location) ?? GetString(FieldKeys.Area);
        if (string.Equals(location, ChoiceValues.LocationFolder, StringComparison.Ordinal))
        {
            location = GetFolder(FieldKeys.Folder)?.Source;
        }

        return location ?? Descriptor.DefaultSubKind?.Key;
    }

    /// <summary>
    /// Stores a non-secret fact with the drive through <see cref="LearnedSettings"/>; does nothing when no
    /// sink is available. The value becomes visible in <see cref="Settings"/> of later contexts.
    /// </summary>
    public void Remember(string key, string? value) => LearnedSettings?.Set(key, value);

    /// <summary>Creates a logger for the given category through <see cref="LoggerFactory"/>.</summary>
    public ILogger CreateLogger(string categoryName) => LoggerFactory.CreateLogger(categoryName);
}

/// <summary>Well-known keys of the secret store that are not field keys.</summary>
public static class ProviderSecretKeys
{
    /// <summary>OAuth access token.</summary>
    public const string OAuthAccessToken = "oauth.accessToken";

    /// <summary>OAuth refresh token.</summary>
    public const string OAuthRefreshToken = "oauth.refreshToken";

    /// <summary>Expiry of the access token as a round-trip ("O") UTC date-time.</summary>
    public const string OAuthExpiresUtc = "oauth.expiresUtc";

    /// <summary>Token type, normally <c>Bearer</c>.</summary>
    public const string OAuthTokenType = "oauth.tokenType";

    /// <summary>The scopes that were granted, space-separated.</summary>
    public const string OAuthScope = "oauth.scope";

    /// <summary>The identity token, for services that issue one.</summary>
    public const string OAuthIdToken = "oauth.idToken";

    /// <summary>The service's identifier of the signed-in account.</summary>
    public const string OAuthSubject = "oauth.subject";

    /// <summary>A saved service session (session id, derived keys, sequence numbers) of providers with in-app sign-in, in the provider's own format.</summary>
    public const string Session = "session";

    /// <summary>Cookies captured by an embedded browser sign-in, in the provider's own format.</summary>
    public const string Cookies = "cookies";

    /// <summary>The content of the private-key file of a <see cref="ProviderFieldKind.KeyFile"/> field (see <see cref="ProviderField.ContentSecretKey"/>).</summary>
    public const string PrivateKey = "privateKey";
}

/// <summary>The tokens of a browser sign-in, as kept in the secret store. Confidential.</summary>
public sealed record OAuthToken
{
    /// <summary>The access token.</summary>
    public required string AccessToken { get; init; }

    /// <summary>The refresh token; <c>null</c> for services whose access tokens do not expire or that did not issue one.</summary>
    public string? RefreshToken { get; init; }

    /// <summary>When the access token expires (UTC); <c>null</c> when it does not expire or the service did not say.</summary>
    public DateTimeOffset? ExpiresUtc { get; init; }

    /// <summary>Token type as returned by the service, normally <c>Bearer</c>.</summary>
    public string TokenType { get; init; } = "Bearer";

    /// <summary>The granted scopes, space-separated; <c>null</c> when the service did not report them.</summary>
    public string? Scope { get; init; }

    /// <summary>The identity token, when the service issued one.</summary>
    public string? IdToken { get; init; }

    /// <summary>The service's identifier of the account, when known.</summary>
    public string? Subject { get; init; }

    /// <summary>
    /// Whether the access token is expired, or will be within <paramref name="margin"/>, at
    /// <paramref name="now"/>. A token without expiry never expires.
    /// </summary>
    public bool IsExpired(DateTimeOffset now, TimeSpan margin) => ExpiresUtc is { } expires && expires <= now + margin;

    /// <summary>
    /// Reads the tokens of a drive; <c>null</c> when neither an access token nor a refresh token is stored.
    /// When only a refresh token is stored the result has an empty <see cref="AccessToken"/> that counts as expired.
    /// </summary>
    public static OAuthToken? Load(ISecretAccessor secrets)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        string? access = secrets.Get(ProviderSecretKeys.OAuthAccessToken);
        string? refresh = secrets.Get(ProviderSecretKeys.OAuthRefreshToken);
        if (string.IsNullOrEmpty(access) && string.IsNullOrEmpty(refresh))
        {
            return null;
        }

        DateTimeOffset? expires = DateTimeOffset.TryParse(
            secrets.Get(ProviderSecretKeys.OAuthExpiresUtc),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out DateTimeOffset parsed)
            ? parsed
            : null;

        string? type = secrets.Get(ProviderSecretKeys.OAuthTokenType);
        return new OAuthToken
        {
            AccessToken = access ?? string.Empty,
            RefreshToken = string.IsNullOrEmpty(refresh) ? null : refresh,
            ExpiresUtc = string.IsNullOrEmpty(access) ? DateTimeOffset.MinValue : expires,
            TokenType = string.IsNullOrEmpty(type) ? "Bearer" : type,
            Scope = NullIfEmpty(secrets.Get(ProviderSecretKeys.OAuthScope)),
            IdToken = NullIfEmpty(secrets.Get(ProviderSecretKeys.OAuthIdToken)),
            Subject = NullIfEmpty(secrets.Get(ProviderSecretKeys.OAuthSubject)),
        };
    }

    /// <summary>
    /// Writes the tokens of a drive as one change (<see cref="ISecretAccessor.SetMany"/>), so that a crash never
    /// leaves a new access token next to an old refresh token. A <c>null</c> <see cref="RefreshToken"/> keeps
    /// the stored refresh token (services that do not rotate it omit it from refresh responses); every other
    /// member replaces what was stored.
    /// </summary>
    public void Save(ISecretAccessor secrets)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [ProviderSecretKeys.OAuthAccessToken] = AccessToken,
            [ProviderSecretKeys.OAuthExpiresUtc] = ExpiresUtc?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            [ProviderSecretKeys.OAuthTokenType] = TokenType,
            [ProviderSecretKeys.OAuthScope] = Scope,
            [ProviderSecretKeys.OAuthIdToken] = IdToken,
            [ProviderSecretKeys.OAuthSubject] = Subject,
        };
        if (RefreshToken is not null)
        {
            values[ProviderSecretKeys.OAuthRefreshToken] = RefreshToken;
        }

        secrets.SetMany(values);
    }

    /// <summary>Removes every token of a drive (sign-out, or before a fresh sign-in), as one change.</summary>
    public static void Clear(ISecretAccessor secrets)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        secrets.SetMany(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [ProviderSecretKeys.OAuthAccessToken] = null,
            [ProviderSecretKeys.OAuthRefreshToken] = null,
            [ProviderSecretKeys.OAuthExpiresUtc] = null,
            [ProviderSecretKeys.OAuthTokenType] = null,
            [ProviderSecretKeys.OAuthScope] = null,
            [ProviderSecretKeys.OAuthIdToken] = null,
            [ProviderSecretKeys.OAuthSubject] = null,
        });
    }

    /// <summary>Hides every token.</summary>
    public override string ToString() =>
        $"OAuthToken {{ ExpiresUtc = {ExpiresUtc:O}, HasRefreshToken = {RefreshToken is not null}, Scope = {Scope} }}";

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
