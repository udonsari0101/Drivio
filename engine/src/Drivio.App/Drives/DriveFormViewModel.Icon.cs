using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Drivio.App.Shell.Dialogs;
using Drivio.Core.Drives;
using Drivio.Localization;

namespace Drivio.App.Drives;

internal sealed partial class DriveFormViewModel
{
    private int _iconSelection;

    /// <summary>An icon picker error. The previously selected icon remains set.</summary>
    [ObservableProperty]
    public partial string? IconImportError { get; private set; }

    [RelayCommand]
    private void ChooseDriveIcon()
    {
        if (CanEditInputs && _services.Dialogs.PickStorageIcon(Descriptor, Advanced.Icon) is { } icon
            && CanEditInputs && !_lifetime.IsCancellationRequested)
        {
            _iconSelection++;
            IconImportError = null;
            Advanced.SetIcon(icon);
        }
    }

    [RelayCommand]
    private async Task PickDriveIconAsync()
    {
        if (!CanEditInputs)
        {
            return;
        }

        bool isKorean = Localizer.Culture.TwoLetterISOLanguageName == "ko";
        string filter = Localizer[UiStringKeys.DriveForm.IconFilter] + " (.ico)";
        string? path = _services.Dialogs.PickOpenFile(new FileDialogRequest
        {
            Title = Localizer[UiStringKeys.DriveForm.IconDialogTitle],
            Filters = [new FileFilter(filter, ["*.ico"])],
        });
        if (path is null)
        {
            return;
        }

        int selection = ++_iconSelection;
        CancellationToken cancellationToken = _lifetime.Token;
        try
        {
            bool valid = await DriveIconFile.ReadAsync(path, cancellationToken).ConfigureAwait(true) is not null;
            if (selection != _iconSelection || cancellationToken.IsCancellationRequested || !CanEditInputs)
            {
                return;
            }

            IconImportError = valid ? null : isKorean
                ? "로컬 디스크의 유효한 .ico 파일을 선택하십시오."
                : "Choose a valid .ico file on a local disk.";
            if (valid)
            {
                Advanced.SetIcon(new DriveIconOptions { Mode = DriveIconMode.Custom, IconPath = path });
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    [RelayCommand]
    private void ResetDriveIcon()
    {
        if (!CanEditInputs)
        {
            return;
        }

        _iconSelection++;
        IconImportError = null;
        Advanced.ResetIcon();
    }
}
