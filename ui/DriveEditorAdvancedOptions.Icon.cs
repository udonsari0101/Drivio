using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Drivio.Core.Drives;
using Drivio.Core.Providers;
using Drivio.Localization;

namespace Drivio.Desktop;

internal sealed partial class DriveEditorAdvancedOptions
{
    private DriveIconOptions _icon = new();

    private Control BuildIconPicker(DriveIconOptions icon)
    {
        _icon = icon;
        string title = _owner.T(DriveStringKeys.Options.Icon, _owner.U("Drive icon", "드라이브 아이콘"));
        string drivioDefault = _owner.T(UiStringKeys.DriveForm.IconDrivioDefault, "Drivio default icon");
        var name = Ui.Text(string.Empty, "secondary", wrap: false);
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        var error = Ui.Text(string.Empty, "caption");
        error.TextWrapping = TextWrapping.Wrap;
        Ui.SetTone(error, StatusTone.Danger);
        Button choose = Ui.Button("DriveForm_ChooseIcon", _owner.T(UiStringKeys.DriveForm.IconChoose, "Choose icon…"));
        Button browse = Ui.Button("DriveForm_IconBrowse", _owner.T("ui.common.browse", "Browse…"));
        Button reset = Ui.Button("DriveForm_ResetIcon", _owner.T(DriveStringKeys.Choices.IconFollowApplication, "As set in Settings"));
        var buttons = new WrapPanel { Children = { choose, browse, reset } };
        foreach (Control button in buttons.Children)
        {
            button.Margin = new Thickness(0, 0, 6, 4);
        }

        void Update()
        {
            name.Text = _icon.Mode switch
            {
                DriveIconMode.Custom => Path.GetFileName(_icon.IconPath ?? _icon.DarkIconPath),
                DriveIconMode.DrivioDefault => drivioDefault,
                DriveIconMode.StorageIcon => StorageIconCatalog.Choices.FirstOrDefault(choice => choice.Key == _icon.StorageIconKey)?.Name,
                _ => null,
            };
            name.IsVisible = !string.IsNullOrEmpty(name.Text);
            error.IsVisible = !string.IsNullOrEmpty(error.Text);
            reset.IsEnabled = _icon != new DriveIconOptions();
        }

        void SelectIcon(DriveIconOptions selection)
        {
            _icon = selection;
            error.Text = null;
            Update();
            Edited();
        }

        choose.Click += async (_, _) =>
        {
            CancellationToken token = _owner.LockToken;
            var tabs = new TabControl();
            Button cancel = Ui.Button("DriveIconPicker_Cancel", _owner.T("ui.common.cancel", "Cancel"), "dialog");
            cancel.IsCancel = true;
            var defaultIcon = new DriveIconOptions { Mode = DriveIconMode.DrivioDefault };
            var mark = new StorageIconBadge(24);
            mark.Update(StorageIconCatalog.DrivioDriveKey, defaultIcon);
            Button useDefault = Ui.Button("DriveIconPicker_DrivioDefault", drivioDefault);
            useDefault.HorizontalAlignment = HorizontalAlignment.Left;
            useDefault.Content = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 8,
                Children = { mark, Ui.Text(drivioDefault) },
            };
            var choices = new StackPanel { Spacing = 10, Children = { useDefault, tabs } };
            Window dialog = BasicDialog.Create(_owner, title, null, choices, cancel);
            dialog.Width = 570;
            cancel.Click += (_, _) => dialog.Close();
            useDefault.Click += (_, _) => dialog.Close(defaultIcon);
            tabs.Items.Add(BuildIconTab(dialog, dark: true));
            tabs.Items.Add(BuildIconTab(dialog, dark: false));
            bool dark = _icon.StorageIconDark ?? (_owner.ActualThemeVariant == ThemeVariant.Dark);
            tabs.SelectedIndex = dark ? 0 : 1;
            using var registration = token.Register(() => Dispatcher.UIThread.Post(() =>
            {
                if (dialog.IsVisible) dialog.Close();
            }));
            if (!token.IsCancellationRequested && await dialog.ShowDialog<DriveIconOptions?>(_owner) is { } selection
                && !token.IsCancellationRequested)
            {
                SelectIcon(selection);
            }
        };

        browse.Click += async (_, _) =>
        {
            CancellationToken token = _owner.LockToken;
            string invalid = _owner.U("Choose a valid .ico file on a local disk.", "로컬 디스크의 유효한 .ico 파일을 선택하십시오.");
            choose.IsEnabled = browse.IsEnabled = reset.IsEnabled = false;
            try
            {
                IReadOnlyList<IStorageFile> files = await _owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = _owner.T(UiStringKeys.DriveForm.IconDialogTitle, "Choose an icon file"),
                    FileTypeFilter = [new FilePickerFileType(_owner.T(UiStringKeys.DriveForm.IconFilter, "Icon files") + " (.ico)") { Patterns = ["*.ico"] }],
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
                SelectIcon(new DriveIconOptions { Mode = DriveIconMode.Custom, IconPath = path });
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
                choose.IsEnabled = browse.IsEnabled = true;
                Update();
            }
        };

        reset.Click += (_, _) => SelectIcon(new DriveIconOptions());
        Update();
        return Section(title, buttons, name, error);
    }

    private TabItem BuildIconTab(Window dialog, bool dark)
    {
        var marks = new WrapPanel();
        foreach (StorageIconChoice choice in StorageIconCatalog.Choices)
        {
            DriveIconOptions icon = choice.Select(dark);
            var mark = new StorageIconBadge(32);
            mark.Update(choice.Key, icon);
            var label = Ui.Text(choice.Name, null, wrap: false);
            label.TextAlignment = TextAlignment.Center;
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            Button button = Ui.Button($"DriveIconPicker_{choice.Key}", string.Empty);
            button.Width = 105;
            button.Margin = new Thickness(2);
            button.Content = new StackPanel { Spacing = 4, Children = { mark, label } };
            button.Click += (_, _) => dialog.Close(icon);
            AutomationProperties.SetName(button, choice.Name);
            ToolTip.SetTip(button, choice.Name);
            marks.Children.Add(button);
        }

        return new TabItem
        {
            Header = dark ? _owner.T(UiStringKeys.DriveForm.IconDark, "Dark mode") : _owner.T(UiStringKeys.DriveForm.IconLight, "Light mode"),
            Content = new ScrollViewer
            {
                MaxHeight = 310,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = marks,
            },
        };
    }
}
