using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Drivio.Core.Drives;
using Drivio.App.Shell;
using Drivio.Core.Providers;
using MahApps.Metro.IconPacks;

namespace Drivio.App.Drives;

/// <summary>
/// A themed storage mark with a glyph fallback for high-contrast Windows. At 32 device pixels or less it shows the
/// mark's small drawing, so list rows and pickers keep a legible silhouette.
/// </summary>
internal sealed class StorageIconBadge : Grid
{
    internal const string DarkResourceKey = "Drivio.StorageIcons.UseDark";

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Key, bool Dark, bool Small), ImageSource> BuiltIn = new();
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly Glyph _glyph = new();
    private bool _small;
    private CancellationTokenSource? _loading;

    public static readonly DependencyProperty StorageKeyProperty = DependencyProperty.Register(
        nameof(StorageKey), typeof(string), typeof(StorageIconBadge), new PropertyMetadata(null, OnInputChanged));

    public static readonly DependencyProperty IconOptionsProperty = DependencyProperty.Register(
        nameof(IconOptions), typeof(DriveIconOptions), typeof(StorageIconBadge), new PropertyMetadata(null, OnInputChanged));

    public static readonly DependencyProperty FallbackGlyphProperty = DependencyProperty.Register(
        nameof(FallbackGlyph), typeof(PackIconMaterialKind), typeof(StorageIconBadge),
        new PropertyMetadata(PackIconMaterialKind.HelpCircleOutline, OnInputChanged));

    public static readonly DependencyProperty UseDarkProperty = DependencyProperty.Register(
        nameof(UseDark), typeof(bool), typeof(StorageIconBadge), new PropertyMetadata(true, OnInputChanged));

    public StorageIconBadge()
    {
        IsHitTestVisible = false;
        _glyph.SetResourceReference(Glyph.ForegroundProperty, "Drivio.Brushes.TextSecondary");
        Children.Add(_image);
        Children.Add(_glyph);
        SetResourceReference(UseDarkProperty, DarkResourceKey);
        Loaded += (_, _) => RefreshIcon();
        SizeChanged += (_, _) => RefreshIfSizeClassChanged();
        Unloaded += (_, _) => CancelLoad();
    }

    public string? StorageKey
    {
        get => (string?)GetValue(StorageKeyProperty);
        set => SetValue(StorageKeyProperty, value);
    }

    public DriveIconOptions? IconOptions
    {
        get => (DriveIconOptions?)GetValue(IconOptionsProperty);
        set => SetValue(IconOptionsProperty, value);
    }

    public PackIconMaterialKind FallbackGlyph
    {
        get => (PackIconMaterialKind)GetValue(FallbackGlyphProperty);
        set => SetValue(FallbackGlyphProperty, value);
    }

    public bool UseDark
    {
        get => (bool)GetValue(UseDarkProperty);
        set => SetValue(UseDarkProperty, value);
    }

    private static void OnInputChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args) =>
        ((StorageIconBadge)sender).RefreshIcon();

    private void RefreshIcon()
    {
        CancelLoad();
        _glyph.Kind = FallbackGlyph;
        if (SystemParameters.HighContrast)
        {
            _glyph.SetResourceReference(Glyph.ForegroundProperty, SystemColors.WindowTextBrushKey);
            SetSource(null);
            return;
        }

        (string key, bool dark) = StorageIconCatalog.ResolveSelection(StorageCatalog.Find(StorageKey), IconOptions, UseDark);
        _small = IsSmall();
        SetSource(BuiltIn.TryGetValue((key, dark, _small), out ImageSource? cached)
            ? cached : ReadBuiltIn(key, dark, _small));
        if (IsLoaded && IconOptions is { } options && DriveIconFile.GetCustomPath(options, UseDark) is { } path)
        {
            _loading = new CancellationTokenSource();
            _ = LoadCustomAsync(path, _loading.Token);
        }
    }

    /// <summary>Whether the mark is drawn at 32 device pixels or less (its small drawing).</summary>
    internal bool IsSmall()
    {
        double size = !double.IsNaN(Width) ? Width : ActualWidth;
        return StorageIconCatalog.UsesSmallVariant(size, VisualTreeHelper.GetDpi(this).DpiScaleX);
    }

    /// <inheritdoc />
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        RefreshIfSizeClassChanged();
    }

    private void RefreshIfSizeClassChanged()
    {
        if (IsLoaded && IsSmall() != _small)
        {
            RefreshIcon();
        }
    }

    private static ImageSource? ReadBuiltIn(string key, bool dark, bool small)
    {
        using Stream? stream = StorageIconCatalog.OpenPng(key, dark, small);
        if (stream is null)
        {
            return null;
        }
        BitmapFrame frame = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        frame.Freeze();
        return BuiltIn.GetOrAdd((key, dark, small), frame);
    }

    private async Task LoadCustomAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            if (await DriveIconFile.ReadAsync(path, cancellationToken) is not { } bytes || cancellationToken.IsCancellationRequested)
            {
                return;
            }
            using var stream = new MemoryStream(bytes, writable: false);
            var decoder = new IconBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            BitmapFrame frame = decoder.Frames.FirstOrDefault(frame => frame.PixelWidth >= 64) ?? decoder.Frames[^1];
            frame.Freeze();
            SetSource(frame);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or FormatException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            // Keep the built-in mark if a user-selected file cannot be decoded.
        }
    }

    private void SetSource(ImageSource? source)
    {
        _image.Source = source;
        _glyph.Visibility = source is null ? Visibility.Visible : Visibility.Collapsed;
        _image.Visibility = source is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void CancelLoad()
    {
        _loading?.Cancel();
        _loading?.Dispose();
        _loading = null;
    }
}
