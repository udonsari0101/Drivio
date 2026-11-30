namespace Drivio.Core.Providers;

/// <summary>Resolves the application's flat storage marks for both light and dark presentation.</summary>
public static class StorageIconCatalog
{
    /// <summary>The generic mark for unidentified storage.</summary>
    public const string DefaultKey = StorageKeys.LocalFolder;

    /// <summary>Resolves the storage mark, including catalogue identities shared across regional or legacy entries.</summary>
    public static string GetKey(ProviderDescriptor? descriptor)
    {
        string? key = descriptor?.Key == StorageKeys.BackblazeB2Native
            ? StorageKeys.BackblazeB2
            : descriptor?.IconKey ?? descriptor?.Key;
        return key is { Length: > 0 } && key.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-')
            ? key
            : DefaultKey;
    }

    /// <summary>The largest on-screen size, in device pixels, drawn from the small variant of a mark.</summary>
    public const double SmallPixels = 32;

    /// <summary>Opens a built-in PNG at the requested contrast, falling back to the generic mark.</summary>
    public static Stream? OpenPng(string key, bool dark) => OpenPng(key, dark, small: false);

    /// <summary>
    /// Opens a built-in PNG at the requested contrast. The small variant (32 px) is drawn for 16-32 px with heavier
    /// strokes and a one-letter monogram; a mark without one falls back to its detailed PNG, and an unknown mark to
    /// the generic one.
    /// </summary>
    public static Stream? OpenPng(string key, bool dark, bool small)
    {
        string prefix = dark ? "Drivio.Core.StorageIcons.Dark." : "Drivio.Core.StorageIcons.Light.";
        var assembly = typeof(StorageIconCatalog).Assembly;
        return (small ? assembly.GetManifestResourceStream(prefix + key + ".small.png") : null)
            ?? assembly.GetManifestResourceStream(prefix + key + ".png")
            ?? (small ? assembly.GetManifestResourceStream(prefix + DefaultKey + ".small.png") : null)
            ?? assembly.GetManifestResourceStream(prefix + DefaultKey + ".png");
    }

    /// <summary>Whether a mark shown at a size should use its small variant.</summary>
    /// <param name="size">The size in device-independent units.</param>
    /// <param name="scale">The display scale (1 at 96 DPI).</param>
    public static bool UsesSmallVariant(double size, double scale) =>
        size > 0 && size * (scale > 0 ? scale : 1) <= SmallPixels;
}
