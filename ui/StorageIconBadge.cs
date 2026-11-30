using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Drivio.Core.Drives;
using Drivio.Core.Providers;

namespace Drivio.Desktop;

/// <summary>
/// A themed storage mark. Decoded built-in marks are shared across drive rows and tiles; at 32 device pixels or less
/// the mark's small drawing is shown, so rows and pickers keep a legible silhouette.
/// </summary>
internal sealed class StorageIconBadge : Grid
{
    private static readonly Dictionary<(string Key, bool Dark, bool Small), Bitmap> BuiltIn = [];
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly Glyph _glyph;
    private string? _storageKey;
    private DriveIconOptions? _options;
    private Bitmap? _custom;
    private CancellationTokenSource? _loading;
    private bool _attached;
    private IPlatformSettings? _platform;

    public StorageIconBadge(double size)
    {
        Width = Height = size;
        VerticalAlignment = VerticalAlignment.Center;
        IsHitTestVisible = false;
        _glyph = new Glyph("HelpCircleOutline", size) { Classes = { "secondary" } };
        Children.Add(_image);
        Children.Add(_glyph);
        ActualThemeVariantChanged += (_, _) => RefreshIcon();
        AttachedToVisualTree += (_, _) =>
        {
            _attached = true;
            _platform = Avalonia.Application.Current?.PlatformSettings;
            if (_platform is not null)
                _platform.ColorValuesChanged += OnColorValuesChanged;
            RefreshIcon();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _attached = false;
            if (_platform is not null)
                _platform.ColorValuesChanged -= OnColorValuesChanged;
            _platform = null;
            CancelLoad();
            SetSource(null);
        };
    }

    private void OnColorValuesChanged(object? sender, PlatformColorValues values) => RefreshIcon();

    public void Update(string storageKey, DriveIconOptions? options = null)
    {
        if (_storageKey != storageKey || _options != options)
        {
            _storageKey = storageKey;
            _options = options;
            _glyph.Icon = DriveFacts.StorageGlyph(storageKey);
            RefreshIcon();
        }
    }

    private void RefreshIcon()
    {
        CancelLoad();
        if (!_attached)
        {
            return;
        }

        bool highContrast = _platform?.GetColorValues().ContrastPreference == ColorContrastPreference.High;
        _glyph.Classes.Set("secondary", !highContrast);
        if (highContrast)
        {
            SetSource(null);
            return;
        }

        bool darkTheme = ActualThemeVariant == ThemeVariant.Dark;
        bool small = StorageIconCatalog.UsesSmallVariant(Width, TopLevel.GetTopLevel(this)?.RenderScaling ?? 1);
        (string key, bool dark) = StorageIconCatalog.ResolveSelection(StorageCatalog.Find(_storageKey), _options, darkTheme);
        SetSource(BuiltIn.TryGetValue((key, dark, small), out Bitmap? cached) ? cached : ReadBuiltIn(key, dark, small));
        if (_options is { } options && DriveIconFile.GetCustomPath(options, darkTheme) is { } path)
        {
            _loading = new CancellationTokenSource();
            _ = LoadCustomAsync(path, _loading.Token);
        }
    }

    private static Bitmap? ReadBuiltIn(string key, bool dark, bool small)
    {
        using Stream? stream = StorageIconCatalog.OpenPng(key, dark, small);
        if (stream is null)
        {
            return null;
        }
        var bitmap = new Bitmap(stream);
        BuiltIn[(key, dark, small)] = bitmap;
        return bitmap;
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
            SetSource(new Bitmap(stream), custom: true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or FormatException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            // Keep the built-in mark if the selected file cannot be decoded in this UI.
        }
    }

    private void SetSource(Bitmap? source, bool custom = false)
    {
        Bitmap? previous = _custom;
        _image.Source = source;
        _image.IsVisible = source is not null;
        _glyph.IsVisible = source is null;
        _custom = custom ? source : null;
        previous?.Dispose();
    }

    private void CancelLoad()
    {
        _loading?.Cancel();
        _loading?.Dispose();
        _loading = null;
    }
}
