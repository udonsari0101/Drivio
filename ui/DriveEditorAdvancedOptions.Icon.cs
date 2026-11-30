using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Drivio.Core.Drives;
using Drivio.Localization;

namespace Drivio.Desktop;

internal sealed partial class DriveEditorAdvancedOptions
{
    private DriveIconOptions _icon = new();

    private Control BuildIconPicker(DriveIconOptions icon)
    {
        _icon = icon;
        string title = _owner.T(DriveStringKeys.Options.Icon, _owner.U("Drive icon", "드라이브 아이콘"));
        string browse = _owner.T("ui.common.browse", _owner.U("Browse…", "찾아보기…"));
        string light = _owner.T("settings.appearance.theme.light", _owner.U("Light", "밝게"));
        string dark = _owner.T("settings.appearance.theme.dark", _owner.U("Dark", "어둡게"));
        string pickerTitle = _owner.T(UiStringKeys.DriveForm.IconDialogTitle, _owner.U("Choose an icon file", "아이콘 파일 선택"));
        string filter = _owner.T(UiStringKeys.DriveForm.IconFilter, _owner.U("Icon files", "아이콘 파일")) + " (.ico)";
        string invalid = _owner.U("Choose a valid .ico file on a local disk.", "로컬 디스크의 유효한 .ico 파일을 선택하십시오.");
        var lightName = Ui.Text(string.Empty, "secondary");
        var darkName = Ui.Text(string.Empty, "secondary");
        var error = Ui.Text(string.Empty, "caption");
        error.TextWrapping = TextWrapping.Wrap;
        Ui.SetTone(error, StatusTone.Danger);
        Button pickLight = Ui.Button("DriveForm_LightIconBrowse", browse);
        Button pickDark = Ui.Button("DriveForm_DarkIconBrowse", browse);
        AutomationProperties.SetName(pickLight, light + " · " + title);
        AutomationProperties.SetName(pickDark, dark + " · " + title);
        Button reset = Ui.Button("DriveForm_ResetIcon",
            _owner.T(DriveStringKeys.Choices.IconFollowApplication, _owner.U("As set in Settings", "설정에 따름")));
        reset.HorizontalAlignment = HorizontalAlignment.Left;
        bool selecting = false;

        void Update()
        {
            lightName.Text = _icon.Mode == DriveIconMode.Custom ? Path.GetFileName(_icon.IconPath) : null;
            darkName.Text = _icon.Mode == DriveIconMode.Custom ? Path.GetFileName(_icon.DarkIconPath) : null;
            ToolTip.SetTip(lightName, _icon.IconPath);
            ToolTip.SetTip(darkName, _icon.DarkIconPath);
            pickLight.IsEnabled = pickDark.IsEnabled = !selecting;
            reset.IsEnabled = !selecting && (_icon.Mode != DriveIconMode.FollowApplication || _icon.IconPath is not null || _icon.DarkIconPath is not null);
            error.IsVisible = !string.IsNullOrEmpty(error.Text);
        }

        async Task PickAsync(bool darkVariant)
        {
            if (selecting)
            {
                return;
            }
            selecting = true;
            Update();
            CancellationToken token = _owner.LockToken;
            try
            {
                IReadOnlyList<IStorageFile> files = await _owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = pickerTitle,
                    FileTypeFilter = [new FilePickerFileType(filter) { Patterns = ["*.ico"] }],
                });
                if (files.Count == 0 || token.IsCancellationRequested)
                {
                    return;
                }
                string? path = files[0].TryGetLocalPath();
                if (path is null || await DriveIconFile.ReadAsync(path, token) is null)
                {
                    error.Text = invalid;
                    return;
                }
                token.ThrowIfCancellationRequested();
                error.Text = null;
                _icon = darkVariant
                    ? _icon with { Mode = DriveIconMode.Custom, DarkIconPath = path }
                    : _icon with { Mode = DriveIconMode.Custom, IconPath = path, IconIndex = 0 };
                Edited();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                error.Text = invalid;
            }
            finally
            {
                selecting = false;
                Update();
            }
        }

        pickLight.Click += async (_, _) => await PickAsync(darkVariant: false);
        pickDark.Click += async (_, _) => await PickAsync(darkVariant: true);
        reset.Click += (_, _) =>
        {
            _icon = new DriveIconOptions();
            error.Text = null;
            Update();
            Edited();
        };
        Update();
        return Section(title, IconPickerRow(light, lightName, pickLight), IconPickerRow(dark, darkName, pickDark), reset, error);
    }

    private static Grid IconPickerRow(string label, TextBlock name, Button browse)
    {
        name.VerticalAlignment = VerticalAlignment.Center;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        Grid.SetColumn(name, 1);
        Grid.SetColumn(browse, 2);
        return new Grid
        {
            ColumnDefinitions = ColumnDefinitions.Parse("Auto,*,Auto"),
            ColumnSpacing = 8,
            Children = { new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center }, name, browse },
        };
    }
}
