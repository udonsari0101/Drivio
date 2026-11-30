using System.Windows;
using System.Windows.Controls;
using Drivio.Core.Drives;
using Drivio.Core.Providers;

namespace Drivio.App.Drives;

internal sealed partial class DriveIconPickerDialog : Window
{
    private string _selectedKey;
    private DriveIconOptions? _selection;

    private DriveIconPickerDialog(ProviderDescriptor? descriptor, DriveIconOptions current)
    {
        bool darkTheme = Application.Current.TryFindResource(StorageIconBadge.DarkResourceKey) is not false;
        (string key, bool dark) = StorageIconCatalog.ResolveSelection(descriptor, current, darkTheme);
        _selectedKey = key;
        InitializeComponent();
        DrivioDefaultMark.IconOptions = new DriveIconOptions { Mode = DriveIconMode.DrivioDefault };
        int themeIndex = dark ? 0 : 1;
        if (Themes.SelectedIndex == themeIndex)
        {
            LoadMarks();
        }
        else
        {
            Themes.SelectedIndex = themeIndex;
        }
        Loaded += (_, _) =>
        {
            if (current.Mode == DriveIconMode.DrivioDefault)
            {
                DrivioDefaultButton.Focus();
            }
            else
            {
                Marks.Focus();
            }
        };
    }

    public static DriveIconOptions? Pick(Window? owner, ProviderDescriptor? descriptor, DriveIconOptions current)
    {
        var picker = new DriveIconPickerDialog(descriptor, current);
        if (owner is not null)
        {
            picker.Owner = owner;
            picker.Icon = owner.Icon;
            picker.FlowDirection = owner.FlowDirection;
        }

        return picker.ShowDialog() == true ? picker._selection : null;
    }

    private void ChooseDrivioDefault(object sender, RoutedEventArgs e)
    {
        _selection = DrivioDefaultMark.IconOptions;
        DialogResult = true;
    }

    private void OnThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.Source, Themes) && Marks is not null && ApplyButton is not null)
        {
            LoadMarks();
        }
    }

    private void LoadMarks()
    {
        bool dark = Themes.SelectedIndex == 0;
        IconItem[] items = [.. StorageIconCatalog.Choices.Select(choice => new IconItem(choice.Name, choice.Select(dark)))];
        Marks.ItemsSource = items;
        Marks.SelectedItem = items.FirstOrDefault(item => item.Icon.StorageIconKey == _selectedKey) ?? items.FirstOrDefault();
        if (Marks.SelectedItem is { } selected)
        {
            Marks.ScrollIntoView(selected);
        }
    }

    private void OnMarkChanged(object sender, SelectionChangedEventArgs e)
    {
        bool selected = Marks.SelectedItem is IconItem;
        if (Marks.SelectedItem is IconItem { Icon.StorageIconKey: { } key })
        {
            _selectedKey = key;
        }
        if (ApplyButton is not null)
        {
            ApplyButton.IsEnabled = selected;
        }
    }

    private void Apply(object sender, RoutedEventArgs e)
    {
        if (Marks.SelectedItem is IconItem item)
        {
            _selection = item.Icon;
            DialogResult = true;
        }
    }

    private sealed record IconItem(string Name, DriveIconOptions Icon);
}
