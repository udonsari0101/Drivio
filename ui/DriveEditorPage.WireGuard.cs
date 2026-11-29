using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Drivio.Core.Drives;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Localization;

namespace Drivio.Desktop;

internal sealed partial class DriveEditorPage
{
    private readonly CheckBox _useWireGuard = new() { Content = "WireGuard VPN" };
    private readonly TextBlock _wireGuardStatus = Ui.Text(string.Empty, "caption");
    private string? _wireGuardProfile;
    private bool _importingWireGuard;

    private bool UsesWireGuard => _useWireGuard.IsChecked == true;
    private bool HasWireGuardProfile => _wireGuardProfile is not null
        || _existing?.Network.ProxyMode == DriveProxyMode.WireGuard;

    private Control BuildWireGuardControls()
    {
        _useWireGuard.IsChecked = _existing?.Network.ProxyMode == DriveProxyMode.WireGuard;
        _openAddress.IsEnabled = !UsesWireGuard;
        AutomationProperties.SetAutomationId(_useWireGuard, "DriveForm_WireGuard");
        string label = _owner.T(UiStringKeys.DriveForm.WireGuardFile, "Import WireGuard .conf");
        Button import = Ui.Button("DriveForm_WireGuardImport", label);
        AutomationProperties.SetAutomationId(_wireGuardStatus, "DriveForm_WireGuardStatus");
        var profile = new WrapPanel { Margin = new Thickness(0, 4, 0, 0), Children = { import, _wireGuardStatus } };
        _wireGuardStatus.VerticalAlignment = VerticalAlignment.Center;
        _wireGuardStatus.Margin = new Thickness(8, 0, 0, 0);
        profile.IsVisible = UsesWireGuard;
        UpdateWireGuardStatus();
        _useWireGuard.IsCheckedChanged += (_, _) =>
        {
            _changed = true;
            profile.IsVisible = UsesWireGuard;
            _openAddress.IsEnabled = !UsesWireGuard;
            UpdateWireGuardStatus();
        };
        import.Click += async (_, _) => await ImportWireGuardAsync(label);
        return new StackPanel
        {
            IsVisible = _initialFacts?.Policy?.ShowProxySettings != false,
            Children = { _useWireGuard, profile },
        };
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

    private DriveNetworkOptions WireGuardRoute(DriveNetworkOptions network, Dictionary<string, string?> secrets)
    {
        if (UsesWireGuard && _wireGuardProfile is not null)
        {
            secrets[DriveSecretKeys.WireGuardConfiguration] = _wireGuardProfile;
        }

        DriveProxyMode mode = UsesWireGuard ? DriveProxyMode.WireGuard
            : network.ProxyMode == DriveProxyMode.WireGuard ? DriveProxyMode.None : network.ProxyMode;
        return network with { ProxyMode = mode };
    }
}
