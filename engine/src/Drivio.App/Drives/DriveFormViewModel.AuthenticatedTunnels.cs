using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Drivio.Core.Drives;
using Drivio.Core.Providers;

namespace Drivio.App.Drives;

internal sealed partial class DriveFormViewModel
{
    /// <summary>Use Cloudflare Access for this drive's published endpoint.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUseCloudflareAccess), nameof(ShowTailscaleSuggestion))]
    public partial bool UseCloudflareAccess { get; set; }

    /// <summary>Use a Drivio-managed Tailscale session for this private drive.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUseTailscale), nameof(ShowTailscaleSuggestion))]
    public partial bool UseTailscale { get; set; }

    /// <summary>Cloudflare Access is supported for private SFTP and WebDAV drives.</summary>
    public bool CanUseCloudflareAccess => UseCloudflareAccess || !IsPublic && Descriptor is { } descriptor
        && DriveNetworkRoutes.SupportsAuthenticatedTunnel(DriveProxyMode.CloudflareAccess, descriptor);

    /// <summary>Tailscale is supported only for private drives whose transport honors its isolated route.</summary>
    public bool CanUseTailscale => UseTailscale || !IsPublic && Descriptor is { } descriptor
        && DriveNetworkRoutes.SupportsAuthenticatedTunnel(DriveProxyMode.Tailscale, descriptor);

    /// <summary>Suggest Tailscale for an unambiguous MagicDNS hostname without changing the chosen route.</summary>
    public bool ShowTailscaleSuggestion => CanUseTailscale && !UseTailscale && !UseCloudflareAccess
        && !UseWireGuard && !UseVpnGateway && !UseProxy
        && DriveNetworkRoutes.LooksLikeTailscaleHost(_fields.FirstOrDefault(candidate => candidate.Key == FieldKeys.Host)?.Value);

    /// <summary>The first validation issue for an authenticated route.</summary>
    [ObservableProperty]
    public partial string? AuthenticatedTunnelError { get; private set; }

    private void LoadAuthenticatedTunnel(DriveDefinition definition)
    {
        UseCloudflareAccess = definition.Network.ProxyMode == DriveProxyMode.CloudflareAccess;
        UseTailscale = definition.Network.ProxyMode == DriveProxyMode.Tailscale;
    }

    [RelayCommand(CanExecute = nameof(CanApplyTailscaleSuggestion))]
    private void ApplyTailscaleSuggestion() => UseTailscale = true;

    private bool CanApplyTailscaleSuggestion() => CanEditInputs && ShowTailscaleSuggestion;

    partial void OnUseCloudflareAccessChanged(bool value)
    {
        if (value)
        {
            UseTailscale = false;
            UseWireGuard = false;
            UseVpnGateway = false;
            UseProxy = false;
            if (!_loading && Descriptor is { Family: ProviderFamilies.WebDav } descriptor)
            {
                FormFieldViewModel? port = _fields.FirstOrDefault(field => field.Key == FieldKeys.Port);
                _fields.FirstOrDefault(field => field.Key == FieldKeys.Secure)?.Load("true", edited: true);
                if (port is not null && DriveNetworkRoutes.IsPresetWebDavPort(descriptor, port.Value))
                {
                    port.Load("443", edited: true);
                }
            }
        }
        OnCommonEdited();
    }

    partial void OnUseTailscaleChanged(bool value)
    {
        if (value)
        {
            UseCloudflareAccess = false;
            UseWireGuard = false;
            UseVpnGateway = false;
            UseProxy = false;
        }
        OnCommonEdited();
    }
}
