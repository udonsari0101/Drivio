using System.Collections.ObjectModel;
using System.Net.Sockets;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Localization;
using Drivio.Providers.WebDav.Discovery;

namespace Drivio.App.Drives;

/// <summary>Optional LAN address lookup for the NAS preset; it never connects or changes a port automatically.</summary>
internal sealed partial class DriveFormViewModel
{
    private CancellationTokenSource? _synologySearch;

    /// <summary>True only for the NAS preset whose LAN addresses can be searched.</summary>
    public bool IsSynologyPreset => Descriptor?.Key == StorageKeys.SynologyWebDav;

    /// <summary>Manufacturer-checked SSDP results and unverified local address hints.</summary>
    public ObservableCollection<SynologyLanDevice> SynologyDevices { get; } = [];

    /// <summary>The device the user explicitly chose; discovery itself never selects one.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UseSynologyDeviceCommand))]
    public partial SynologyLanDevice? SelectedSynologyDevice { get; set; }

    partial void OnSelectedSynologyDeviceChanged(SynologyLanDevice? value)
    {
        if (value is not null)
        {
            SynologyDiscoveryMessage = Localizer[value.ManufacturerVerified
                ? UiStringKeys.DriveForm.SynologyHint
                : UiStringKeys.DriveForm.SynologyUnverified];
        }
    }

    /// <summary>Whether a one-shot discovery is in progress.</summary>
    [ObservableProperty]
    public partial bool IsDiscoveringSynology { get; private set; }

    /// <summary>Discovery status or a short explanation of the result.</summary>
    [ObservableProperty]
    public partial string? SynologyDiscoveryMessage { get; private set; }

    partial void OnDescriptorChanged(ProviderDescriptor? value)
    {
        _synologySearch?.Cancel();
        SynologyDevices.Clear();
        SelectedSynologyDevice = null;
        SynologyDiscoveryMessage = null;
        OnPropertyChanged(nameof(IsSynologyPreset));
        DiscoverSynologyCommand.NotifyCanExecuteChanged();
    }

    private bool CanDiscoverSynology() => IsSynologyPreset && CanEditInputs && !IsDiscoveringSynology && !UseWireGuard;

    /// <summary>Starts a one-shot local device search when the user requests it.</summary>
    [RelayCommand(CanExecute = nameof(CanDiscoverSynology))]
    private async Task DiscoverSynologyAsync()
    {
        if (!CanDiscoverSynology())
        {
            return;
        }

        using var search = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _synologySearch = search;
        IsDiscoveringSynology = true;
        DiscoverSynologyCommand.NotifyCanExecuteChanged();
        SynologyDiscoveryMessage = Localizer[UiStringKeys.DriveForm.SynologySearching];
        SynologyDevices.Clear();
        SelectedSynologyDevice = null;
        try
        {
            IReadOnlyList<SynologyLanDevice> devices = await _services.SynologyDiscovery.DiscoverAsync(search.Token).ConfigureAwait(true);
            if (search.IsCancellationRequested || !IsSynologyPreset)
            {
                return;
            }

            foreach (SynologyLanDevice device in devices)
            {
                SynologyDevices.Add(device);
            }

            SynologyDiscoveryMessage = devices.Count == 0
                ? Localizer[UiStringKeys.DriveForm.SynologyNone]
                : Localizer[UiStringKeys.DriveForm.SynologyHint];
        }
        catch (OperationCanceledException) when (search.IsCancellationRequested)
        {
            // The form closed or the storage tile changed.
        }
        catch (SocketException exception)
        {
            _logger.LogInformation(exception, "Local NAS discovery could not start.");
            SynologyDiscoveryMessage = Localizer[UiStringKeys.DriveForm.SynologyFailed];
        }
        finally
        {
            if (ReferenceEquals(_synologySearch, search))
            {
                _synologySearch = null;
            }

            IsDiscoveringSynology = false;
            DiscoverSynologyCommand.NotifyCanExecuteChanged();
        }
    }

    private bool CanUseSynologyDevice() => IsSynologyPreset && CanEditInputs && SelectedSynologyDevice is not null;

    /// <summary>Copies only the chosen device's LAN IP into the editable host field.</summary>
    [RelayCommand(CanExecute = nameof(CanUseSynologyDevice))]
    private void UseSynologyDevice()
    {
        if (!CanUseSynologyDevice())
        {
            return;
        }

        TextFieldViewModel? host = _fields.OfType<TextFieldViewModel>().FirstOrDefault(field => field.Key == FieldKeys.Host);
        if (host is not null && host.IsEnabled)
        {
            host.Text = SelectedSynologyDevice!.Address.ToString();
            SynologyDiscoveryMessage = Localizer[SelectedSynologyDevice!.ManufacturerVerified
                ? UiStringKeys.DriveForm.SynologyHint
                : UiStringKeys.DriveForm.SynologyUnverified];
        }
    }
}
