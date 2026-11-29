using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Drivio.Core.Drives;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Settings;

namespace Drivio.App.Drives;

internal sealed partial class DriveFormViewModel
{
    private bool _clearVpnGatewayPassword;

    /// <summary>Route this drive through a SOCKS5 endpoint supplied by an external VPN application.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUseVpnGateway), nameof(ShowTailscaleSuggestion))]
    public partial bool UseVpnGateway { get; set; }

    /// <summary>Only audited SOCKS-aware provider transports may offer the isolated gateway.</summary>
    public bool CanUseVpnGateway => !UseWireGuard && (UseVpnGateway
        || Descriptor is { } descriptor && DriveNetworkRoutes.SupportsIsolatedSocks(descriptor.Family));

    /// <summary>The gateway address, without a scheme.</summary>
    [ObservableProperty]
    public partial string VpnGatewayHost { get; set; } = string.Empty;

    /// <summary>The gateway port as entered by the user.</summary>
    [ObservableProperty]
    public partial string VpnGatewayPort { get; set; } = string.Empty;

    /// <summary>The optional SOCKS5 user name.</summary>
    [ObservableProperty]
    public partial string VpnGatewayUserName { get; set; } = string.Empty;

    /// <summary>A newly entered SOCKS5 password; never added to the drive definition.</summary>
    [ObservableProperty]
    public partial string VpnGatewayPassword { get; set; } = string.Empty;

    /// <summary>Whether this drive already has a separately stored SOCKS5 password.</summary>
    [ObservableProperty]
    public partial bool HasVpnGatewayPassword { get; private set; }

    /// <summary>The first validation error for the active gateway endpoint.</summary>
    [ObservableProperty]
    public partial string? VpnGatewayError { get; private set; }

    private void LoadVpnGateway(DriveDefinition definition)
    {
        UseVpnGateway = definition.Network.ProxyMode == DriveProxyMode.VpnGateway;
        ProxyEndpoint endpoint = definition.Network.CustomProxy;
        VpnGatewayHost = endpoint.Host;
        VpnGatewayPort = endpoint.Port == 0 ? string.Empty : endpoint.Port.ToString(CultureInfo.InvariantCulture);
        VpnGatewayUserName = endpoint.UserName;
        VpnGatewayPassword = string.Empty;
        _clearVpnGatewayPassword = false;
        HasVpnGatewayPassword = _storedSecretKeys.Contains(DriveSecretKeys.ProxyPassword);
    }

    private ProxyEndpoint BuildVpnGateway(ProxyEndpoint previous)
    {
        if (!UseVpnGateway)
            return previous;

        int.TryParse(VpnGatewayPort, NumberStyles.None, CultureInfo.InvariantCulture, out int port);
        return previous with
        {
            Kind = ProxyKind.Socks5,
            Host = VpnGatewayHost.Trim(),
            Port = port,
            UserName = VpnGatewayUserName.Trim(),
            KeyFilePath = null,
        };
    }

    private void AddVpnGatewaySecret(Dictionary<string, string?> secrets)
    {
        if (_clearVpnGatewayPassword)
            secrets[DriveSecretKeys.ProxyPassword] = null;
        else if (UseVpnGateway && VpnGatewayPassword.Length > 0)
            secrets[DriveSecretKeys.ProxyPassword] = VpnGatewayPassword;
    }

    private void RebaseVpnGatewaySecret()
    {
        if (_clearVpnGatewayPassword)
        {
            _storedSecretKeys.Remove(DriveSecretKeys.ProxyPassword);
            HasVpnGatewayPassword = false;
        }
        else if (UseVpnGateway && VpnGatewayPassword.Length > 0)
        {
            _storedSecretKeys.Add(DriveSecretKeys.ProxyPassword);
            HasVpnGatewayPassword = true;
        }

        _clearVpnGatewayPassword = false;
        VpnGatewayPassword = string.Empty;
    }

    /// <summary>Forget the password on the next save while retaining the endpoint.</summary>
    [RelayCommand]
    private void ClearVpnGatewayPassword()
    {
        if (!CanEditInputs)
            return;

        VpnGatewayPassword = string.Empty;
        _clearVpnGatewayPassword = true;
        HasVpnGatewayPassword = false;
        OnCommonEdited();
    }

    partial void OnUseVpnGatewayChanged(bool value)
    {
        if (value)
        {
            UseProxy = false;
            UseWireGuard = false;
            UseCloudflareAccess = false;
            UseTailscale = false;
        }

        OnCommonEdited();
    }

    partial void OnVpnGatewayHostChanged(string value) => OnCommonEdited();

    partial void OnVpnGatewayPortChanged(string value) => OnCommonEdited();

    partial void OnVpnGatewayUserNameChanged(string value) => OnCommonEdited();

    partial void OnVpnGatewayPasswordChanged(string value)
    {
        if (value.Length > 0)
            _clearVpnGatewayPassword = false;
        OnCommonEdited();
    }
}
