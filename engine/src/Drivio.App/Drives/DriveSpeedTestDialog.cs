using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Drivio.App.Engine;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Security;
using Drivio.Localization;
using Drivio.Ui;

namespace Drivio.App.Drives;

internal sealed class DriveSpeedTestDialog : Window
{
    private readonly IEngineSession _session;
    private readonly DriveSpeedTestModel _model;
    private readonly TextBox _count = new() { Width = 86, MaxLength = 3 };
    private readonly TextBox _size = new() { Width = 86, MaxLength = 9 };
    private readonly ComboBox _unit = new() { Width = 86 };
    private readonly CheckBox _trashDisabled = new() { Margin = new Thickness(0, 8, 0, 8) };
    private readonly StackPanel _parameters = new();
    private readonly TextBox _folder = new();
    private readonly TextBlock _plan = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _upload = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _download = new() { TextWrapping = TextWrapping.Wrap };
    private readonly SpeedChart _uploadChart = new("Upload", "Accent");
    private readonly SpeedChart _downloadChart = new("Download", "Success");
    private readonly TextBlock _space = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ProgressBar _progress = new() { Maximum = 1, Height = 6, Margin = new Thickness(0, 8, 0, 8) };
    private readonly Button _start;
    private readonly Button _cancel;
    private readonly Button _retry;
    private readonly Button _close;
    private bool _closingForLock;

    public DriveSpeedTestDialog(DriveSnapshot drive, IDriveItemService items, IEngineSession session, ILocalizer text)
    {
        _session = session;
        _model = new DriveSpeedTestModel(drive, items, text, session.ReportUnreachable);

        Window? owner = Application.Current?.MainWindow;
        Owner = owner;
        Title = $"{DriveSpeedTestModel.Title(text)} · {drive.Definition.Name}";
        Width = 540;
        SizeToContent = SizeToContent.Height;
        MaxHeight = Math.Clamp(SystemParameters.WorkArea.Height - 24, 250, 720);
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontSize = 13;
        UseLayoutRounding = true;
        SetResourceReference(BackgroundProperty, "Drivio.Brushes.Canvas");
        SetResourceReference(ForegroundProperty, "Drivio.Brushes.Text");
        SetResourceReference(FontFamilyProperty, "Drivio.Fonts.Family");
        if (owner is not null)
        {
            FlowDirection = owner.FlowDirection;
            Language = owner.Language;
        }
        AutomationProperties.SetAutomationId(this, "DriveSpeedTest_Dialog");

        var intro = new TextBlock { Text = _model.Introduction, TextWrapping = TextWrapping.Wrap };
        var presets = new WrapPanel { Margin = new Thickness(0, 12, 0, 8) };
        var small = ButtonFor("SmallFiles", _model.SmallFiles);
        var large = ButtonFor("LargeFiles", _model.LargeFiles);
        small.Click += (_, _) => SetPlan(32, 64, SpeedTestFileUnit.KiB);
        large.Click += (_, _) => SetPlan(3, 256, SpeedTestFileUnit.MiB);
        presets.Children.Add(small);
        presets.Children.Add(large);

        _unit.ItemsSource = Enum.GetValues<SpeedTestFileUnit>();
        NumericInput.SetMode(_count, "Integer");
        NumericInput.SetMode(_size, "Integer");
        var fields = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        fields.Children.Add(Field("FileCount", _model.FileCount, _count));
        fields.Children.Add(Field("FileSize", _model.FileSize, _size));
        fields.Children.Add(Field("SizeUnit", _model.FileUnit, _unit));
        _folder.Text = _model.MountRoot;
        _folder.TextChanged += (_, _) =>
        {
            if (_model.NeedsCleanup) return;
            _trashDisabled.IsChecked = false;
            _model.SelectFolder(_folder.Text);
        };
        var browse = ButtonFor("Browse", _model.Browse);
        browse.VerticalAlignment = VerticalAlignment.Bottom;
        browse.Click += (_, _) =>
        {
            try
            {
                var picker = new Microsoft.Win32.OpenFolderDialog { Title = _model.FolderLabel, InitialDirectory = _model.MountRoot };
                if (picker.ShowDialog(this) == true) _folder.Text = picker.FolderName;
            }
            catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
            {
                _model.ReportPickerFailure();
            }
        };
        var location = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        DockPanel.SetDock(browse, Dock.Right);
        location.Children.Add(browse);
        location.Children.Add(Field("Folder", _model.FolderLabel, _folder));
        _parameters.Children.Add(location);
        _parameters.Children.Add(presets);
        _parameters.Children.Add(fields);
        _parameters.Children.Add(_plan);

        _trashDisabled.Content = new TextBlock { Text = _model.TrashConfirmation, TextWrapping = TextWrapping.Wrap };
        _trashDisabled.Visibility = _model.RequiresTrashConfirmation ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(_trashDisabled, _model.TrashConfirmation);
        AutomationProperties.SetAutomationId(_trashDisabled, "DriveSpeedTest_TrashDisabled");

        _start = ButtonFor("Start", _model.Start, primary: true);
        _cancel = ButtonFor("Cancel", _model.Cancel);
        _retry = ButtonFor("RetryCleanup", _model.RetryCleanup);
        _close = ButtonFor("Close", _model.Close);
        _start.Click += async (_, _) => await _model.RunAsync();
        _cancel.Click += async (_, _) => await _model.CancelAsync();
        _retry.Click += async (_, _) => await _model.RetryCleanupAsync();
        _close.Click += (_, _) => Close();

        var body = new StackPanel { Margin = new Thickness(20, 16, 20, 12) };
        foreach (FrameworkElement child in new FrameworkElement[] { intro, _parameters, _trashDisabled, _progress, _status, _message, _upload, _uploadChart, _download, _downloadChart, _space })
            body.Children.Add(child);
        var footer = new WrapPanel { Margin = new Thickness(20, 8, 20, 16), HorizontalAlignment = HorizontalAlignment.Right };
        foreach (Button button in new[] { _start, _cancel, _retry, _close })
            footer.Children.Add(button);
        var layout = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);
        layout.Children.Add(new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = body,
        });
        Content = layout;

        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        AutomationProperties.SetAutomationId(_status, "DriveSpeedTest_Status");
        AutomationProperties.SetAutomationId(_progress, "DriveSpeedTest_Progress");
        _count.TextChanged += (_, _) => ReadPlan();
        _size.TextChanged += (_, _) => ReadPlan();
        _unit.SelectionChanged += (_, _) => ReadPlan();
        _trashDisabled.Checked += (_, _) => ReadPlan();
        _trashDisabled.Unchecked += (_, _) => ReadPlan();
        _model.Changed += OnModelChanged;
        _session.LockChanged += OnLockChanged;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            if (_model.Busy) _ = _model.CancelAsync();
            else Close();
        };
        Closing += (_, e) =>
        {
            if (!_model.Busy || _closingForLock) return;
            e.Cancel = true;
            _ = _model.CancelAsync();
        };
        Closed += (_, _) =>
        {
            _session.LockChanged -= OnLockChanged;
            _model.Changed -= OnModelChanged;
        };
        SetPlan(32, 64, SpeedTestFileUnit.KiB);
    }

    private static StackPanel Field(string id, string label, Control input)
    {
        AutomationProperties.SetAutomationId(input, "DriveSpeedTest_" + id);
        AutomationProperties.SetName(input, label);
        return new StackPanel
        {
            Margin = new Thickness(0, 0, 12, 0),
            Children = { new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 4) }, input },
        };
    }

    private static Button ButtonFor(string id, string label, bool primary = false)
    {
        var button = new Button { Content = label, Margin = new Thickness(0, 0, 8, 4), MinWidth = 72 };
        button.SetResourceReference(StyleProperty, primary ? "Drivio.PrimaryButton" : "Drivio.Button");
        AutomationProperties.SetAutomationId(button, "DriveSpeedTest_" + id);
        return button;
    }

    private void SetPlan(int count, int size, SpeedTestFileUnit unit)
    {
        _count.Text = count.ToString(CultureInfo.InvariantCulture);
        _size.Text = size.ToString(CultureInfo.InvariantCulture);
        _unit.SelectedItem = unit;
    }

    private void ReadPlan()
    {
        _ = int.TryParse(_count.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int count);
        _ = long.TryParse(_size.Text, NumberStyles.None, CultureInfo.InvariantCulture, out long size);
        _model.Configure(count, size, _unit.SelectedItem is SpeedTestFileUnit unit ? unit : SpeedTestFileUnit.KiB,
            _trashDisabled.IsChecked == true);
    }

    private void OnModelChanged(object? sender, EventArgs e)
    {
        _parameters.IsEnabled = !_model.Busy && !_model.NeedsCleanup;
        if (_model.PendingFolder is { } folder)
        {
            if (_folder.Text != folder) _folder.Text = folder;
            if (_trashDisabled.IsChecked != _model.TrashDisabled) _trashDisabled.IsChecked = _model.TrashDisabled;
        }
        _trashDisabled.IsEnabled = !_model.Busy;
        _plan.Text = _model.Plan;
        _start.IsEnabled = _model.CanStart;
        _cancel.IsEnabled = _model.CanCancel;
        _cancel.Visibility = _model.Busy ? Visibility.Visible : Visibility.Collapsed;
        _retry.IsEnabled = _model.CanRetryCleanup;
        _retry.Visibility = _model.NeedsCleanup ? Visibility.Visible : Visibility.Collapsed;
        _close.IsEnabled = !_model.Busy;
        _progress.Visibility = _model.Busy ? Visibility.Visible : Visibility.Collapsed;
        _progress.IsIndeterminate = _model.Indeterminate;
        _progress.Value = _model.Progress;
        UpdateText(_status, _model.Status);
        UpdateText(_message, _model.Message);
        UpdateText(_upload, _model.UploadResult);
        UpdateText(_download, _model.DownloadResult);
        _uploadChart.ShowTrace(_model.UploadTrace);
        _downloadChart.ShowTrace(_model.DownloadTrace);
        UpdateText(_space, _model.SpaceResult);
    }

    private static void UpdateText(TextBlock block, string value)
    {
        block.Text = value;
        block.Visibility = value.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private sealed class SpeedChart : Border
    {
        private readonly System.Windows.Shapes.Polyline _line = new() { StrokeThickness = 2 };
        private IReadOnlyList<(double X, double Y)> _points = [];
        public SpeedChart(string direction, string color)
        {
            Height = 38;
            BorderThickness = new Thickness(0, 0, 0, 1);
            SetResourceReference(BorderBrushProperty, "Drivio.Brushes.Border");
            _line.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "Drivio.Brushes." + color);
            Child = new Canvas { ClipToBounds = true, Children = { _line } };
            AutomationProperties.SetAutomationId(this, "DriveSpeedTest_" + direction + "Chart");
            Visibility = Visibility.Collapsed;
            SizeChanged += (_, _) => Draw();
        }
        public void ShowTrace(SpeedTestTrace trace)
        {
            if (ReferenceEquals(_points, trace.Points)) return;
            _points = trace.Points;
            Visibility = _points.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            Draw();
        }
        private void Draw() => _line.Points = new System.Windows.Media.PointCollection(
            _points.Select(p => new Point(1 + p.X * Math.Max(0, ActualWidth - 2), 1 + p.Y * (Height - 4))));
    }

    private void OnLockChanged(object? sender, AppLockChangedEventArgs e)
    {
        if (!_session.LockStatus.IsLocked) return;
        _closingForLock = true;
        _ = _model.CancelAsync();
        Close();
    }
}
