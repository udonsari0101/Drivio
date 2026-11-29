using System.IO;
using System.Windows.Media.Imaging;

namespace Drivio.App.Shell;

/// <summary>
/// The application's icon file, <c>assets/icons/drivio.ico</c>, shared by Windows shell integrations.
/// The same file is the
/// executable's icon (<c>ApplicationIcon</c>, what File Explorer, the taskbar pins and the installer show), the
/// main window's icon and the notification-area icon, so that Windows picks the drawn frame that fits each place
/// and every place shows the same picture. It is built into the assembly as a resource.
/// </summary>
internal static class AppIcon
{
    /// <summary>The name of the icon resource in the assembly.</summary>
    public const string ResourceName = "Drivio.App.Assets.Drivio.ico";

    /// <summary>The pixel sizes of the frames of the icon file, ascending.</summary>
    public static IReadOnlyList<int> FrameSizes { get; } = [16, 20, 24, 32, 40, 48, 64, 128, 256];

    private static readonly Lazy<byte[]> Bytes = new(Load, LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly Lazy<BitmapFrame> Window = new(CreateWindowIcon, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>The icon of the main window: every frame of the file, so that Windows takes the small and the large one it needs. Frozen.</summary>
    public static BitmapFrame WindowIcon => Window.Value;

    /// <summary>The bytes of the icon file.</summary>
    /// <returns>A copy of the bytes.</returns>
    public static byte[] ReadBytes() => (byte[])Bytes.Value.Clone();

    /// <summary>The icon of the notification area, in the size the shell asks for.</summary>
    /// <param name="pixelSize">The small-icon size of the system (16 at 100 %); the frame closest to it is used.</param>
    /// <returns>The icon; the caller disposes it.</returns>
    public static System.Drawing.Icon CreateTrayIcon(int pixelSize)
    {
        using var stream = new MemoryStream(Bytes.Value, writable: false);
        int size = Math.Max(FrameSizes[0], pixelSize);
        return new System.Drawing.Icon(stream, size, size);
    }

    private static byte[] Load()
    {
        using Stream stream = typeof(AppIcon).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("The application icon is not built into the assembly: " + ResourceName + ".");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private static BitmapFrame CreateWindowIcon()
    {
        using var stream = new MemoryStream(Bytes.Value, writable: false);
        var decoder = new IconBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        BitmapFrame frame = decoder.Frames[0];
        frame.Freeze();
        return frame;
    }
}
