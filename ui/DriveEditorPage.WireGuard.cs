using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Drivio.Core.Drives;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Localization;
using ProviderKeys = Drivio.Core.Providers.FieldKeys;

namespace Drivio.Desktop;

internal sealed partial class DriveEditorPage
{
    private readonly ComboBox _driveTunnel = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock _tunnelHint = Ui.Text(string.Empty, "caption");
    private Button _suggestTailscale = null!;
    private string? _tunnelStorageKey;
    private bool _updatingTunnelChoices;
    private readonly TextBlock _wireGuardStatus = Ui.Text(string.Empty, "caption");
    private string? _wireGuardProfile;
    private bool _importingWireGuard;

    private DriveProxyMode TunnelMode => (_driveTunnel.SelectedItem as Choice<DriveProxyMode>)?.Value ?? DriveProxyMode.None;
    private bool UsesWireGuard => TunnelMode == DriveProxyMode.WireGuard;
    private bool UsesIsolatedTunnel => UsesWireGuard || DriveNetworkRoutes.IsAuthenticatedTunnel(TunnelMode);
    private bool HasWireGuardProfile => _wireGuardProfile is not null
        || _existing?.Network.ProxyMode == DriveProxyMode.WireGuard;

    private Control BuildTunnelControls()
    {
        string tunnelLabel = _owner.U("Drive tunnel", "드라이브 터널");
        AutomationProperties.SetAutomationId(_driveTunnel, "DriveForm_Tunnel");
        AutomationProperties.SetName(_driveTunnel, tunnelLabel);
        _suggestTailscale = Ui.Button("DriveForm_SuggestTailscale",
            _owner.T(UiStringKeys.DriveForm.TailscaleSuggestion,
                _owner.U("Use Tailscale for this address", "이 주소에 Tailscale 사용")), "link");
        _suggestTailscale.IsVisible = false;
        _suggestTailscale.HorizontalAlignment = HorizontalAlignment.Left;
        _suggestTailscale.Click += (_, _) =>
        {
            if (_driveTunnel.ItemsSource is IEnumerable<Choice<DriveProxyMode>> choices)
                _driveTunnel.SelectedItem = choices.FirstOrDefault(choice => choice.Value == DriveProxyMode.Tailscale);
        };
        string label = _owner.T(UiStringKeys.DriveForm.WireGuardFile, "Import WireGuard .conf");
        Button import = Ui.Button("DriveForm_WireGuardImport", label);
        AutomationProperties.SetAutomationId(_wireGuardStatus, "DriveForm_WireGuardStatus");
        var profile = new WrapPanel { Margin = new Thickness(0, 4, 0, 0), Children = { import, _wireGuardStatus } };
        _wireGuardStatus.VerticalAlignment = VerticalAlignment.Center;
        _wireGuardStatus.Margin = new Thickness(8, 0, 0, 0);
        profile.IsVisible = false;
        _tunnelHint.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        _tunnelHint.IsVisible = false;
        _driveTunnel.SelectionChanged += (_, _) =>
        {
            if (!_updatingTunnelChoices)
            {
                _changed = true;
                if (TunnelMode == DriveProxyMode.CloudflareAccess)
                    SelectCloudflareWebDefaults();
            }
            profile.IsVisible = UsesWireGuard;
            _openAddress.IsEnabled = !UsesIsolatedTunnel;
            _tunnelHint.Text = TunnelMode switch
            {
                DriveProxyMode.CloudflareAccess => _owner.T(UiStringKeys.DriveForm.CloudflareAccessHint, _owner.U(
                    "Enter the published hostname. For WebDAV or NAS, use HTTPS and the public port, usually 443.",
                    "게시한 호스트를 입력하십시오. WebDAV나 NAS에는 HTTPS와 공개 포트를 사용하십시오. 기본 포트는 443입니다.")),
                DriveProxyMode.Tailscale => _owner.T(UiStringKeys.DriveForm.TailscaleHint, _owner.U(
                    "Enter the tailnet device name or IP address. Join the tailnet in your browser on first connection.",
                    "Tailscale 장치 이름이나 IP 주소를 입력하세요. 첫 연결에서 브라우저로 tailnet에 로그인합니다.")),
                _ => string.Empty,
            };
            _tunnelHint.IsVisible = _tunnelHint.Text.Length > 0;
            UpdateWireGuardStatus();
            UpdateTunnelSuggestion();
        };
        import.Click += async (_, _) => await ImportWireGuardAsync(label);
        return new StackPanel
        {
            Spacing = 4,
            IsVisible = _initialFacts?.Policy?.ShowProxySettings != false,
            Children = { Ui.Text(tunnelLabel, "caption"), _driveTunnel, _suggestTailscale, _tunnelHint, profile },
        };
    }

    private void SelectCloudflareWebDefaults()
    {
        if (_descriptor is not { Family: Drivio.Core.Providers.ProviderFamilies.WebDav } descriptor)
            return;

        _updating = true;
        try
        {
            if (_fields.TryGetValue(ProviderKeys.Secure, out FieldInput? secure))
            {
                secure.Write("true");
                secure.Edited = true;
            }
            if (_fields.TryGetValue(ProviderKeys.Port, out FieldInput? port)
                && DriveNetworkRoutes.IsPresetWebDavPort(descriptor, port.Read()))
            {
                port.Write("443");
                port.Edited = true;
            }
        }
        finally
        {
            _updating = false;
        }
        RefreshFieldStates();
    }

    private void UpdateTunnelChoices()
    {
        if (_descriptor is not { } descriptor || descriptor.Key == _tunnelStorageKey) return;
        DriveProxyMode selected = _tunnelStorageKey is null ? _existing?.Network.ProxyMode ?? DriveProxyMode.None : TunnelMode;
        _tunnelStorageKey = descriptor.Key;
        var choices = new List<Choice<DriveProxyMode>>
        {
            new(DriveProxyMode.None, _owner.U("No drive tunnel", "드라이브 터널 사용 안 함")),
        };
        if (selected == DriveProxyMode.WireGuard || DriveNetworkRoutes.SupportsIsolatedSocks(descriptor.Family))
            choices.Add(new(DriveProxyMode.WireGuard, "WireGuard VPN"));
        if ((selected == DriveProxyMode.CloudflareAccess && _existing is not null)
            || DriveNetworkRoutes.SupportsAuthenticatedTunnel(DriveProxyMode.CloudflareAccess, descriptor))
            choices.Add(new(DriveProxyMode.CloudflareAccess, _owner.T(UiStringKeys.DriveForm.CloudflareAccess, "Cloudflare Access")));
        if ((selected == DriveProxyMode.Tailscale && _existing is not null)
            || DriveNetworkRoutes.SupportsAuthenticatedTunnel(DriveProxyMode.Tailscale, descriptor))
            choices.Add(new(DriveProxyMode.Tailscale, _owner.T(UiStringKeys.DriveForm.Tailscale, "Tailscale")));
        _updatingTunnelChoices = true;
        _driveTunnel.ItemsSource = choices;
        _driveTunnel.SelectedItem = choices.Find(choice => choice.Value == selected) ?? choices[0];
        _updatingTunnelChoices = false;
        _driveTunnel.IsEnabled = choices.Count > 1;
    }

    private void UpdateTunnelSuggestion()
    {
        string? host = _fields.TryGetValue(ProviderKeys.Host, out FieldInput? input) && input.RuleVisible ? input.Read() : null;
        _suggestTailscale.IsVisible = TunnelMode == DriveProxyMode.None && _public.IsChecked != true
            && (_existing?.Network.ProxyMode is null or DriveProxyMode.None)
            && _descriptor is { } descriptor && DriveNetworkRoutes.SupportsAuthenticatedTunnel(DriveProxyMode.Tailscale, descriptor)
            && DriveNetworkRoutes.LooksLikeTailscaleHost(host);
    }

    private async Task ImportWireGuardAsync(string title)
    {
        if (_closed || ViewOnly || _importingWireGuard || _operation is not null || !UsesWireGuard)
        {
            return;
        }

        _importingWireGuard = true;
        try
        {
            IReadOnlyList<IStorageFile> files = await _owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = title,
                FileTypeFilter = [new FilePickerFileType(title) { Patterns = ["*.conf"] }],
            });
            if (files.Count == 0)
            {
                return;
            }

            string? path = files[0].TryGetLocalPath();
            string? profile = path is not null ? await WireGuardProfileFile.TryReadAsync(path, _owner.LockToken) : null;
            if (_closed)
            {
                return;
            }

            if (profile is null)
            {
                ShowWireGuardReadError();
                return;
            }

            _wireGuardProfile = profile;
            _changed = true;
            UpdateWireGuardStatus();
        }
        catch (OperationCanceledException) when (_owner.LockToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            if (!_closed) ShowWireGuardReadError();
        }
        finally
        {
            _importingWireGuard = false;
        }
    }

    private void UpdateWireGuardStatus() => _wireGuardStatus.Text = HasWireGuardProfile
        ? _owner.T(UiStringKeys.DriveForm.WireGuardConfigured, "Profile ready")
        : _owner.T(UiStringKeys.DriveForm.WireGuardMissing, "Select a WireGuard .conf file.");

    private void ShowWireGuardReadError() => ShowStatus(
        _owner.T(UiStringKeys.DriveForm.WireGuardInvalid, "Could not read a WireGuard .conf file."), StatusTone.Danger);

    private DriveNetworkOptions ApplyTunnelRoute(DriveNetworkOptions network, Dictionary<string, string?> secrets)
    {
        if (UsesWireGuard && _wireGuardProfile is not null)
        {
            secrets[DriveSecretKeys.WireGuardConfiguration] = _wireGuardProfile;
        }

        DriveProxyMode mode = TunnelMode != DriveProxyMode.None ? TunnelMode : network.ProxyMode;
        if (TunnelMode == DriveProxyMode.None && (mode == DriveProxyMode.WireGuard || DriveNetworkRoutes.IsAuthenticatedTunnel(mode)))
            mode = DriveProxyMode.None;
        return network with { ProxyMode = mode };
    }
}
