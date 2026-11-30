using System.Globalization;
using Drivio.Core.Drives;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Engine.Runtime;

internal sealed class AuthenticatedDriveRoutes
{
    private readonly CloudflaredExecutable _cloudflared = new();
    private readonly SemaphoreSlim _tailscaleGate = new(1, 1);
    private Tailnet? _tailnet;

    public async Task<IDriveTunnelLease> AcquireAsync(EngineContext engine, DriveProxyMode mode, DriveDefinition definition,
        ProviderDescriptor descriptor, ISecretAccessor secrets, EffectiveDriveOptions? effective, InteractionSubject subject,
        bool interactive, CancellationToken cancellationToken)
    {
        if (engine.ServiceWorkspace || definition.Mount.Scope == MountScope.Public || effective?.Mount.Scope == MountScope.Public)
        {
            throw StorageException.NotSupported("An authenticated tunnel on a shared drive");
        }
        if (!DriveNetworkRoutes.SupportsAuthenticatedTunnel(mode, descriptor))
        {
            throw StorageException.NotSupported("The selected tunnel for this storage kind");
        }

        if (mode == DriveProxyMode.Tailscale)
        {
            return await AcquireTailscaleAsync(engine, subject, interactive, cancellationToken).ConfigureAwait(false);
        }

        bool web = descriptor.Family == ProviderFamilies.WebDav;
        string? host = definition.GetSetting(FieldKeys.Host);
        string? portText = definition.GetSetting(FieldKeys.Port);
        int port = string.IsNullOrEmpty(portText) ? (web ? 443 : 22)
            : int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) ? parsed : 0;
        if (!DriveNetworkRoutes.IsCloudflareHost(host) || definition.GetAlternateAddresses().Count != 0)
        {
            throw StorageException.InvalidConfiguration(FieldKeys.Host, "Cloudflare Access requires one published hostname");
        }
        if (port is < 1 or > 65535)
        {
            throw StorageException.InvalidConfiguration(FieldKeys.Port, "Enter the published port for Cloudflare Access");
        }

        if (web)
        {
            if (bool.TryParse(definition.GetSetting(FieldKeys.Secure), out bool secure) && !secure)
            {
                throw StorageException.InvalidConfiguration(FieldKeys.Secure, "Cloudflare Access requires HTTPS for WebDAV");
            }
            var application = new UriBuilder("https", host!, port, definition.GetSetting(FieldKeys.Path) ?? "/").Uri;
            if (!interactive)
            {
                return CloudflareWebAccessSession.FromCache(application, secrets, engine.Time)
                    ?? throw StorageException.InteractionRequired("Cloudflare Access sign-in for the published WebDAV application");
            }
            string executable = await _cloudflared.GetAsync(Path.Combine(engine.Paths.DataRoot, "tunnels"), cancellationToken).ConfigureAwait(false);
            string token = await CloudflareAccessTunnel.GetWebTokenAsync(executable, application, cancellationToken).ConfigureAwait(false);
            return CloudflareWebAccessSession.FromSignIn(application, token, secrets, engine.Time);
        }

        string helper = await _cloudflared.GetAsync(Path.Combine(engine.Paths.DataRoot, "tunnels"), cancellationToken).ConfigureAwait(false);
        if (interactive)
        {
            await CloudflareAccessTunnel.SignInAsync(helper, host!, cancellationToken).ConfigureAwait(false);
        }
        return new CloudflareAccessTunnel(helper, host!, port);
    }

    private async Task<IDriveTunnelLease> AcquireTailscaleAsync(EngineContext engine, InteractionSubject subject,
        bool interactive, CancellationToken cancellationToken)
    {
        await _tailscaleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_tailnet is null || !_tailnet.Session.IsRunning)
            {
                _tailnet = new Tailnet(await TailscaleSession.StartAsync(engine, subject, interactive, cancellationToken).ConfigureAwait(false));
            }
            _tailnet.Leases++;
            return new TailscaleLease(this, _tailnet);
        }
        finally
        {
            _tailscaleGate.Release();
        }
    }

    private async ValueTask ReleaseTailscaleAsync(Tailnet tailnet)
    {
        await _tailscaleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (--tailnet.Leases == 0)
            {
                if (ReferenceEquals(tailnet, _tailnet))
                {
                    _tailnet = null;
                }
                await tailnet.Session.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _tailscaleGate.Release();
        }
    }

    private sealed class Tailnet(TailscaleSession session)
    {
        public TailscaleSession Session { get; } = session;
        public int Leases { get; set; }
    }

    private sealed class TailscaleLease(AuthenticatedDriveRoutes owner, Tailnet tailnet) : IDriveTunnelLease
    {
        private Tailnet? _owned = tailnet;
        public ProviderProxy Proxy { get; } = tailnet.Session.Proxy;
        public bool IsRunning => _owned?.Session.IsRunning == true;
        public ValueTask DisposeAsync() => Interlocked.Exchange(ref _owned, null) is { } owned
            ? owner.ReleaseTailscaleAsync(owned) : ValueTask.CompletedTask;
    }
}
