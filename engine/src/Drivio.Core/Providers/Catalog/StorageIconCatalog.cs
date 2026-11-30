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

    /// <summary>Opens a built-in PNG at the requested contrast, falling back to the generic mark.</summary>
    public static Stream? OpenPng(string key, bool dark)
    {
        string prefix = dark ? "Drivio.Core.StorageIcons.Dark." : "Drivio.Core.StorageIcons.Light.";
        var assembly = typeof(StorageIconCatalog).Assembly;
        return assembly.GetManifestResourceStream(prefix + key + ".png")
            ?? assembly.GetManifestResourceStream(prefix + DefaultKey + ".png");
    }
}
