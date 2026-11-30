using System.Collections.Frozen;
using Drivio.Core.Drives;

namespace Drivio.Core.Providers;

/// <summary>Resolves the application's flat storage marks for both light and dark presentation.</summary>
public static class StorageIconCatalog
{
    private const string LightPrefix = "Drivio.Core.StorageIcons.Light.";
    private const string DarkPrefix = "Drivio.Core.StorageIcons.Dark.";

    /// <summary>The packaged Drivio drive artwork, outside the provider catalogue.</summary>
    public const string DrivioDriveKey = "drivio-drive";

    private static readonly FrozenSet<string> Keys = typeof(StorageIconCatalog).Assembly.GetManifestResourceNames()
        .Where(name => name.StartsWith(LightPrefix, StringComparison.Ordinal) && name.EndsWith(".png", StringComparison.Ordinal)
            && !name.EndsWith(".small.png", StringComparison.Ordinal))
        .Select(name => name[LightPrefix.Length..^4]).ToFrozenSet(StringComparer.Ordinal);

    /// <summary>All distinct marks in the application and the name of the associated storage.</summary>
    public static IReadOnlyList<StorageIconChoice> Choices { get; } = Array.AsReadOnly(Keys.Select(key =>
    {
        ProviderDescriptor? descriptor = StorageCatalog.Find(key) ?? StorageCatalog.All.FirstOrDefault(entry => GetKey(entry) == key);
        return new StorageIconChoice(key, descriptor?.DisplayName ?? key);
    }).OrderBy(choice => choice.Name, StringComparer.OrdinalIgnoreCase).ThenBy(choice => choice.Key, StringComparer.Ordinal).ToArray());

    /// <summary>Checks that a stored key names a packaged icon and cannot refer to a file path.</summary>
    public static bool IsBuiltInKey(string? key) => key is not null && Keys.Contains(key);

    /// <summary>Resolves the same selected mark and variant for the app and the mounted drive.</summary>
    public static (string Key, bool Dark) ResolveSelection(ProviderDescriptor? descriptor, DriveIconOptions? icon, bool dark)
    {
        if (icon?.Mode == DriveIconMode.DrivioDefault)
        {
            return (DrivioDriveKey, false);
        }

        return icon is { Mode: DriveIconMode.StorageIcon, StorageIconKey: { } key } && IsBuiltInKey(key)
            ? (key, icon.StorageIconDark ?? dark)
            : (GetKey(descriptor), dark);
    }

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
        var assembly = typeof(StorageIconCatalog).Assembly;
        if (key == DrivioDriveKey)
        {
            return assembly.GetManifestResourceStream("Drivio.Core.StorageIcons.DrivioDefault.png");
        }

        string prefix = dark ? DarkPrefix : LightPrefix;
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

/// <summary>A built-in icon the user can select for any drive.</summary>
public sealed record StorageIconChoice(string Key, string Name)
{
    /// <summary>Creates a fixed selection for the chosen variant.</summary>
    public DriveIconOptions Select(bool dark) => new()
    {
        Mode = DriveIconMode.StorageIcon,
        StorageIconKey = Key,
        StorageIconDark = dark,
    };
}
