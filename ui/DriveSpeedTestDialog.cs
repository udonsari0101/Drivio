using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Ui;

namespace Drivio.Desktop;

internal static class DriveSpeedTestDialog
{
    public static async Task ShowAsync(MainWindow owner, DriveSnapshot drive)
    {
        CancellationToken lockToken = owner.LockToken;
        if (lockToken.IsCancellationRequested || owner.Engine is not { } engine || !DriveSpeedTestRequest.CanRun(drive))
            return;

        var model = new DriveSpeedTestModel(drive, engine.Items, owner.Localizer);
        var folder = new TextBox { Text = model.MountRoot };
        var browse = Ui.Button("DriveSpeedTest_Browse", model.Browse, "dialog");
        browse.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom;
        var location = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        location.Children.Add(Field("Folder", model.FolderLabel, folder));
        Grid.SetColumn(browse, 1);
        location.Children.Add(browse);
        var count = new TextBox { Width = 90, MaxLength = 3 };
        var size = new TextBox { Width = 90, MaxLength = 9 };
        var unit = new ComboBox { Width = 90, ItemsSource = Enum.GetValues<SpeedTestFileUnit>() };
        var trashDisabled = new CheckBox
        {
            Content = Ui.Text(model.TrashConfirmation),
            IsVisible = model.RequiresTrashConfirmation,
        };
        AutomationProperties.SetName(trashDisabled, model.TrashConfirmation);
        AutomationProperties.SetAutomationId(trashDisabled, "DriveSpeedTest_TrashDisabled");

        var small = Ui.Button("DriveSpeedTest_SmallFiles", model.SmallFiles, "dialog");
        var large = Ui.Button("DriveSpeedTest_LargeFiles", model.LargeFiles, "dialog");
        var presets = new WrapPanel { ItemSpacing = 8, LineSpacing = 4, Children = { small, large } };
        var fields = new WrapPanel { ItemSpacing = 10, LineSpacing = 4 };
        fields.Children.Add(Field("FileCount", model.FileCount, count));
        fields.Children.Add(Field("FileSize", model.FileSize, size));
        fields.Children.Add(Field("SizeUnit", model.FileUnit, unit));

        var plan = Ui.Text(string.Empty, "secondary");
        var status = Ui.Text(string.Empty);
        var message = Ui.Text(string.Empty, "danger");
        var upload = Ui.Text(string.Empty);
        var download = Ui.Text(string.Empty);
        var uploadChart = new SpeedChart("Upload", "AccentBrush");
        var downloadChart = new SpeedChart("Download", "SuccessBrush");
        var space = Ui.Text(string.Empty, "secondary");
        var progress = new ProgressBar { Maximum = 1, Height = 6 };
        AutomationProperties.SetAutomationId(progress, "DriveSpeedTest_Progress");
        AutomationProperties.SetAutomationId(status, "DriveSpeedTest_Status");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var parameters = new StackPanel { Spacing = 8, Children = { location, presets, fields, plan } };
        var body = new StackPanel
        {
            Spacing = 10,
            Children = { Ui.Text(model.Introduction), parameters, trashDisabled, progress, status, message, upload, uploadChart, download, downloadChart, space },
        };

        var start = Ui.Button("DriveSpeedTest_Start", model.Start, "primary dialog");
        var cancel = Ui.Button("DriveSpeedTest_Cancel", model.Cancel, "dialog");
        var retry = Ui.Button("DriveSpeedTest_RetryCleanup", model.RetryCleanup, "dialog");
        var close = Ui.Button("DriveSpeedTest_Close", model.Close, "dialog");
        Window dialog = BasicDialog.Create(owner, $"{DriveSpeedTestModel.Title(owner.Localizer)} · {drive.Definition.Name}", null,
            body, start, cancel, retry, close);
        dialog.Width = 540;
        AutomationProperties.SetAutomationId(dialog, "DriveSpeedTest_Dialog");
        bool closingForLock = false;

        browse.Click += async (_, _) =>
        {
            try
            {
                using var root = await dialog.StorageProvider.TryGetFolderFromPathAsync(model.MountRoot);
                var selected = await dialog.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                {
                    Title = model.FolderLabel, SuggestedStartLocation = root,
                });
                using var picked = selected.FirstOrDefault();
                if (picked?.TryGetLocalPath() is { } path && !lockToken.IsCancellationRequested)
                    folder.Text = path;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                model.ReportPickerFailure();
            }
        };
        folder.TextChanged += (_, _) =>
        {
            if (model.NeedsCleanup) return;
            trashDisabled.IsChecked = false;
            model.SelectFolder(folder.Text ?? string.Empty);
        };

        void Refresh()
        {
            parameters.IsEnabled = !model.Busy && !model.NeedsCleanup;
            if (model.PendingFolder is { } original)
            {
                if (folder.Text != original) folder.Text = original;
                if (trashDisabled.IsChecked != model.TrashDisabled) trashDisabled.IsChecked = model.TrashDisabled;
            }
            trashDisabled.IsEnabled = !model.Busy;
            plan.Text = model.Plan;
            start.IsEnabled = model.CanStart;
            cancel.IsEnabled = model.CanCancel;
            cancel.IsVisible = model.Busy;
            retry.IsVisible = model.NeedsCleanup;
            retry.IsEnabled = model.CanRetryCleanup;
            close.IsEnabled = !model.Busy;
            progress.IsVisible = model.Busy;
            progress.IsIndeterminate = model.Indeterminate;
            progress.Value = model.Progress;
            UpdateText(status, model.Status);
            UpdateText(message, model.Message);
            UpdateText(upload, model.UploadResult);
            UpdateText(download, model.DownloadResult);
            uploadChart.ShowTrace(model.UploadTrace);
            downloadChart.ShowTrace(model.DownloadTrace);
            UpdateText(space, model.SpaceResult);
        }

        void ReadPlan()
        {
            _ = int.TryParse(count.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int files);
            _ = long.TryParse(size.Text, NumberStyles.None, CultureInfo.InvariantCulture, out long length);
            model.Configure(files, length, unit.SelectedItem is SpeedTestFileUnit selected ? selected : SpeedTestFileUnit.KiB,
                trashDisabled.IsChecked == true);
        }

        void SetPlan(int files, int length, SpeedTestFileUnit selected)
        {
            count.Text = files.ToString(CultureInfo.InvariantCulture);
            size.Text = length.ToString(CultureInfo.InvariantCulture);
            unit.SelectedItem = selected;
            ReadPlan();
        }

        EventHandler modelChanged = (_, _) => Refresh();
        model.Changed += modelChanged;
        count.TextChanged += (_, _) => ReadPlan();
        size.TextChanged += (_, _) => ReadPlan();
        unit.SelectionChanged += (_, _) => ReadPlan();
        trashDisabled.IsCheckedChanged += (_, _) => ReadPlan();
        small.Click += (_, _) => SetPlan(32, 64, SpeedTestFileUnit.KiB);
        large.Click += (_, _) => SetPlan(3, 256, SpeedTestFileUnit.MiB);
        start.Click += async (_, _) => await model.RunAsync();
        cancel.Click += async (_, _) => await model.CancelAsync();
        retry.Click += async (_, _) => await model.RetryCleanupAsync();
        close.Click += (_, _) => dialog.Close();
        dialog.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            if (model.Busy) _ = model.CancelAsync();
            else dialog.Close();
        };
        dialog.Closing += (_, e) =>
        {
            if (!model.Busy || closingForLock) return;
            e.Cancel = true;
            _ = model.CancelAsync();
        };
        SetPlan(32, 64, SpeedTestFileUnit.KiB);
        using CancellationTokenRegistration registration = lockToken.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (!dialog.IsVisible) return;
            closingForLock = true;
            _ = model.CancelAsync();
            dialog.Close();
        }));
        try
        {
            if (!lockToken.IsCancellationRequested)
                await dialog.ShowDialog<bool>(owner);
        }
        finally
        {
            model.Changed -= modelChanged;
        }
    }

    private static Control Field(string id, string label, Control input)
    {
        AutomationProperties.SetAutomationId(input, "DriveSpeedTest_" + id);
        return Ui.Labelled(label, input);
    }

    private static void UpdateText(TextBlock block, string value)
    {
        block.Text = value;
        block.IsVisible = value.Length != 0;
    }

    private sealed class SpeedChart : Border
    {
        private readonly Avalonia.Controls.Shapes.Polyline _line = new() { StrokeThickness = 2 };
        private IReadOnlyList<(double X, double Y)> _points = [];
        public SpeedChart(string direction, string color)
        {
            Height = 38;
            BorderThickness = new Thickness(0, 0, 0, 1);
            this.Bind(BorderBrushProperty, this.GetResourceObservable("LineBrush"));
            _line.Bind(Avalonia.Controls.Shapes.Shape.StrokeProperty, this.GetResourceObservable(color));
            Child = new Canvas { ClipToBounds = true, Children = { _line } };
            AutomationProperties.SetAutomationId(this, "DriveSpeedTest_" + direction + "Chart");
            IsVisible = false;
            SizeChanged += (_, _) => Draw();
        }
        public void ShowTrace(SpeedTestTrace trace)
        {
            if (ReferenceEquals(_points, trace.Points)) return;
            _points = trace.Points;
            IsVisible = _points.Count > 0;
            Draw();
        }
        private void Draw() => _line.Points = _points.Select(p =>
            new Point(1 + p.X * Math.Max(0, Bounds.Width - 2), 1 + p.Y * (Height - 4))).ToList();
    }
}
