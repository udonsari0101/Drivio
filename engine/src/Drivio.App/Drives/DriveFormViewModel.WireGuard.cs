using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Drivio.App.Shell.Dialogs;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Localization;

namespace Drivio.App.Drives;

internal sealed partial class DriveFormViewModel
{
    private string? _wireGuardProfile;

    /// <summary>Whether this drive uses its own WireGuard profile.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChooseProxy), nameof(CanUseVpnGateway), nameof(ShowTailscaleSuggestion))]
    public partial bool UseWireGuard { get; set; }

    /// <summary>Whether the ordinary proxy checkbox can be used for the current route.</summary>
    public bool CanChooseProxy => !UseWireGuard;

    /// <summary>Whether a previously stored or newly selected WireGuard profile is available.</summary>
    public bool HasWireGuardProfile => _wireGuardProfile is not null
        || _storedSecretKeys.Contains(DriveSecretKeys.WireGuardConfiguration);

    /// <summary>The status shown next to the profile picker.</summary>
    public string WireGuardProfileStatus => Localizer[SignInEachTime
        ? UiStringKeys.DriveForm.WireGuardRemember
        : HasWireGuardProfile ? UiStringKeys.DriveForm.WireGuardConfigured : UiStringKeys.DriveForm.WireGuardMissing];

    /// <summary>An import error without details from the confidential profile.</summary>
    [ObservableProperty]
    public partial string? WireGuardImportError { get; private set; }

    partial void OnUseWireGuardChanged(bool value)
    {
        if (value)
        {
            _synologySearch?.Cancel();
            UseVpnGateway = false;
            UseCloudflareAccess = false;
            UseTailscale = false;
        }
        DiscoverSynologyCommand.NotifyCanExecuteChanged();
        OpenAddressCommand.NotifyCanExecuteChanged();
        OnCommonEdited();
    }

    [RelayCommand]
    private async Task ImportWireGuardAsync()
    {
        if (!CanEditInputs || !UseWireGuard)
        {
            return;
        }

        string label = Localizer[UiStringKeys.DriveForm.WireGuardFile];
        string? path = _services.Dialogs.PickOpenFile(new FileDialogRequest
        {
            Title = label,
            Filters = [new FileFilter(label, ["*.conf"])],
        });
        if (path is null)
        {
            return;
        }

        try
        {
            string? profile = await WireGuardProfileFile.TryReadAsync(path, _lifetime.Token).ConfigureAwait(true);
            if (profile is null)
            {
                WireGuardImportError = Localizer[UiStringKeys.DriveForm.WireGuardInvalid];
                return;
            }

            _wireGuardProfile = profile;
            WireGuardImportError = null;
            OnPropertyChanged(nameof(HasWireGuardProfile));
            OnPropertyChanged(nameof(WireGuardProfileStatus));
            OnCommonEdited();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            WireGuardImportError = Localizer[UiStringKeys.DriveForm.WireGuardInvalid];
        }
    }

    private void AddWireGuardSecret(Dictionary<string, string?> secrets)
    {
        if (UseWireGuard && _wireGuardProfile is not null)
        {
            secrets[DriveSecretKeys.WireGuardConfiguration] = _wireGuardProfile;
        }
    }
}
