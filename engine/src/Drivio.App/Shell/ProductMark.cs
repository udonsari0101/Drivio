using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Drivio.App.Shell;

/// <summary>The shared app artwork used in the window and notification-area menu.</summary>
internal static class ProductMark
{
    private const string ResourceName = "Drivio.App.Assets.Drivio.png";
    private static readonly Lazy<BitmapFrame> Artwork = new(Load);

    public static BitmapSource Image => Artwork.Value;

    public static BitmapSource Render(int pixels)
    {
        var drawing = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(drawing, BitmapScalingMode.HighQuality);
        using (DrawingContext context = drawing.RenderOpen())
        {
            context.DrawImage(Image, new Rect(0, 0, pixels, pixels));
        }

        var bitmap = new RenderTargetBitmap(pixels, pixels, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(drawing);
        bitmap.Freeze();
        return bitmap;
    }

    private static BitmapFrame Load()
    {
        using Stream stream = typeof(ProductMark).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("The product artwork is missing.");
        BitmapFrame frame = BitmapFrame.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        frame.Freeze();
        return frame;
    }
}
