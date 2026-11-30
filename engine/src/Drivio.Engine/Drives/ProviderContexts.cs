using System.Collections.Concurrent;
using System.Text;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Core.Storage;

namespace Drivio.Engine.Runtime;

/// <summary>
/// The secrets a form step works with: the values typed into the form first, then what is stored for the
/// drive. Writes (tokens of a sign-in, a rotated token during a test) go to an overlay that is committed to
/// the store only when the step succeeded and asks for it.
/// </summary>
internal sealed class DraftSecretAccessor : ISecretAccessor
{
    private readonly ConcurrentDictionary<string, string?> _overlay = new(StringComparer.Ordinal);
    private readonly ISecretAccessor? _stored;

    /// <param name="typed">The secrets typed into the form; a key with an empty value means "removed".</param>
    /// <param name="stored">The stored secrets of the drive or draft; <see langword="null"/> for none.</param>
    public DraftSecretAccessor(DriveSecrets typed, ISecretAccessor? stored)
    {
        ArgumentNullException.ThrowIfNull(typed);
        _stored = stored;
        foreach (KeyValuePair<string, string?> pair in typed.Values)
        {
            _overlay[pair.Key] = string.IsNullOrEmpty(pair.Value) ? null : pair.Value;
        }

        Typed = typed;
    }

    /// <summary>The typed values this accessor started with.</summary>
    public DriveSecrets Typed { get; }

    public string? Get(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_overlay)
        {
            if (_overlay.TryGetValue(key, out string? value))
            {
                return value;
            }
        }

        return _stored?.Get(key);
    }

    public void Set(string key, string? value)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_overlay)
        {
            _overlay[key] = string.IsNullOrEmpty(value) ? null : value;
        }
    }

    /// <summary>
    /// Writes several keys at once (a token rotation): they land in the overlay together, so that a reader sees
    /// either none or all of them, and are committed with the step's other changes.
    /// </summary>
    public void SetMany(IReadOnlyDictionary<string, string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        lock (_overlay)
        {
            foreach (KeyValuePair<string, string?> pair in values)
            {
                ArgumentNullException.ThrowIfNull(pair.Key);
            }

            foreach (KeyValuePair<string, string?> pair in values)
            {
                _overlay[pair.Key] = string.IsNullOrEmpty(pair.Value) ? null : pair.Value;
            }
        }
    }

    /// <summary>Everything typed or written, keyed for <see cref="ISecretStore.SetMany"/> (a <see langword="null"/> value removes).</summary>
    public IReadOnlyDictionary<string, string?> GetChanges()
    {
        lock (_overlay)
        {
            return new Dictionary<string, string?>(_overlay, StringComparer.Ordinal);
        }
    }
}

/// <summary>Builds provider contexts from drive definitions, the settings and the secret store.</summary>
internal static class ProviderContexts
{
    /// <summary>Creates a provider context for one drive.</summary>
    public static ProviderContext Create(
        EngineContext engine,
        DriveDefinition definition,
        ProviderDescriptor descriptor,
        ISecretAccessor secrets,
        EffectiveDriveOptions? effective,
        IUserPrompt? prompt,
        IProviderSettingsSink? learned,
        ProviderTimeouts? timeouts = null,
        IDriveTunnelLease? tunnel = null,
        bool metadataOnly = false)
    {
        AppSettings settings = engine.CurrentSettings;
        bool gateway = definition.Network.ProxyMode == DriveProxyMode.VpnGateway
            || effective?.ProxyMode == DriveProxyMode.VpnGateway;
        ProviderProxy? proxy;
        if (WireGuardRoutes.Required(definition, effective) || DriveNetworkRoutes.IsAuthenticatedTunnel(definition.Network.ProxyMode)
            || effective is { } options && DriveNetworkRoutes.IsAuthenticatedTunnel(options.ProxyMode))
        {
            proxy = tunnel?.Proxy;
            if (proxy is null && tunnel?.AuthorizeHttpRequest is null && !metadataOnly)
            {
                throw StorageException.Offline("The drive's tunnel is unavailable.");
            }
        }
        else if (gateway && metadataOnly)
        {
            proxy = null;
        }
        else
        {
            proxy = DriveRuntimeMapper.ResolveProxy(
                definition, settings, engine.ApplicationSecrets, secrets, effective, GetTargetHost(definition));
            if (gateway)
            {
                ValidateGateway(descriptor, effective, proxy);
            }
        }
        ProviderApplicationSettings? application = DriveRuntimeMapper.ResolveApplication(descriptor, settings, engine.Secrets);

        IReadOnlyDictionary<string, string> connectionSettings = definition.Settings;
        if (tunnel?.AuthorizeHttpRequest is not null)
        {
            var scoped = new Dictionary<string, string>(connectionSettings, StringComparer.Ordinal)
            {
                [FieldKeys.Secure] = bool.TrueString,
                [FieldKeys.Port] = definition.GetSetting(FieldKeys.Port) is { Length: > 0 } port ? port : "443",
            };
            connectionSettings = scoped;
        }

        return new ProviderContext
        {
            DriveId = definition.Id,
            Descriptor = descriptor,
            Settings = connectionSettings,
            Secrets = secrets,
            LoggerFactory = engine.LoggerFactory,
            Proxy = proxy,
            AuthorizeHttpRequest = tunnel?.AuthorizeHttpRequest,
            Timeouts = timeouts ?? DriveRuntimeMapper.ToProviderTimeouts(definition, descriptor),
            UserAgent = "Drivio/" + engine.ProductVersion,
            Application = application,
            Prompt = prompt,
            LearnedSettings = learned,
            ReadOnly = effective?.IsReadOnly ?? definition.Behavior.ReadOnly,
            Clock = engine.Time,
            AddressOrder = DriveRuntimeMapper.GetAddressOrder(definition),
        };
    }

    private static void ValidateGateway(ProviderDescriptor descriptor, EffectiveDriveOptions? effective, ProviderProxy? proxy)
    {
        if (!DriveNetworkRoutes.SupportsIsolatedSocks(descriptor.Family))
        {
            throw StorageException.NotSupported("An isolated VPN gateway for this storage kind");
        }

        if ((effective is not null && effective.ProxyMode != DriveProxyMode.VpnGateway)
            || proxy is not { Kind: ProxyKind.Socks5 }
            || Uri.CheckHostName(proxy.Host) == UriHostNameType.Unknown
            || proxy.Port is < ProxyEndpoint.MinPort or > ProxyEndpoint.MaxPort
            || string.IsNullOrWhiteSpace(proxy.UserName) || string.IsNullOrEmpty(proxy.Password)
            || Encoding.UTF8.GetByteCount(proxy.UserName) > byte.MaxValue
            || Encoding.UTF8.GetByteCount(proxy.Password) > byte.MaxValue)
        {
            throw StorageException.InvalidConfiguration(DriveOptionKeys.UseProxy, "a VPN gateway requires a valid SOCKS5 address, user name and password");
        }
    }

    /// <summary>The host a drive connects to, for the bypass rules of the application's proxy.</summary>
    public static string? GetTargetHost(DriveDefinition definition)
    {
        if (definition.GetSetting(FieldKeys.Host) is { } host)
        {
            return host;
        }

        return definition.GetSetting(FieldKeys.Endpoint) is { } endpoint && Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri)
            ? uri.Host
            : null;
    }
}
