using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.ComponentModel;
using System.Windows.Input;
using System.Windows.Interop;
using Drivio.Windows;
using MahApps.Metro.Controls;
using Drivio.App.Shell.Dialogs;
using Drivio.Core.Drives;

namespace Drivio.App.Drives;

internal interface IItemBrowserLauncher
{
    Task OpenAsync(DriveSnapshot drive);
}

internal sealed class ItemBrowserLauncher(DriveScreenServices services) : IItemBrowserLauncher
{
    public Task OpenAsync(DriveSnapshot drive)
    {
        var dialog = new ItemBrowserDialog { Owner = Application.Current?.MainWindow };
        IDialogService dialogs = services.Dialogs is MetroDialogService metro ? metro.ForWindow(dialog) : services.Dialogs;
        var model = new ItemBrowserViewModel(drive, services.Session, new MountedItemBrowserFileSource(),
            dialogs, services.Shell, services.Localizer, new ItemShareLinkInteraction(dialog, services.Localizer),
            (kind, sources, destination) => ExplorerFileOperation.Transfer(new WindowInteropHelper(dialog).Handle, kind, sources, destination));
        dialog.SetModel(model);
        dialog.ContentRendered += LoadFirstFolder;
        dialog.ShowDialog();
        return Task.CompletedTask;

        void LoadFirstFolder(object? sender, EventArgs args)
        {
            dialog.ContentRendered -= LoadFirstFolder;
            model.ReloadCommand.Execute(null);
        }
    }
}

/// <summary>Modal browser for one mounted drive's item actions.</summary>
public partial class ItemBrowserDialog : MetroWindow
{
    internal ItemBrowserDialog() => InitializeComponent();

    internal void SetModel(ItemBrowserViewModel model)
    {
        DataContext = model;
        UpdateColumns();
        model.PropertyChanged += OnModelChanged;
        Closed += (_, _) => model.PropertyChanged -= OnModelChanged;
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ItemBrowserViewModel.Columns))
            UpdateColumns();
    }

    private void UpdateColumns()
    {
        if (DataContext is not ItemBrowserViewModel model)
            return;

        var view = new GridView();
        foreach (ItemBrowserColumn column in model.Columns)
        {
            view.Columns.Add(new GridViewColumn { Header = column.Title, DisplayMemberBinding = new Binding(column.Member), Width = column.Width });
        }

        EntryList.View = view;
    }

    private void OnEntryDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is ItemBrowserViewModel model)
            model.OpenSelectedCommand.Execute(null);
    }

    private void OnEntrySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ListView list && DataContext is ItemBrowserViewModel model)
            model.SetSelectedEntries([.. list.SelectedItems.OfType<ItemBrowserEntry>()]);
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (DataContext is ItemBrowserViewModel model)
        {
            model.ReloadCommand.Cancel();
            model.CancelActionCommand.Execute(null);
        }
    }
}
