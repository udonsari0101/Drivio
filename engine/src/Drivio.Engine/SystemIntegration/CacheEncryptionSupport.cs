using System.Text;

namespace Drivio.Engine.Runtime;

/// <summary>Read-only detection of whether the cache volume and Windows edition can use EFS.</summary>
internal static class CacheEncryptionSupport
{
    private const uint FileSupportsEncryption = 0x00020000;
    private const uint FileReadOnlyVolume = 0x00080000;
    private const uint ProductCoreArm = 0x00000061;
    private const uint ProductCoreN = 0x00000062;
    private const uint ProductCoreCountrySpecific = 0x00000063;
    private const uint ProductCoreSingleLanguage = 0x00000064;
    private const uint ProductCore = 0x00000065;
    private const uint ProductCoreConnected = 0x0000006F;
    private const uint ProductCoreConnectedN = 0x00000071;
    private const uint ProductCoreConnectedSingleLanguage = 0x00000073;
    private const uint ProductCoreConnectedCountrySpecific = 0x00000074;

    /// <summary>Checks the volume that contains the configured cache directory without changing any file.</summary>
    public static bool IsAvailable(string cacheRoot)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(cacheRoot))
        {
            return false;
        }

        // The cache folder may not exist at the first machine-facts check. Probe its closest
        // existing parent so the capability is visible before the first mount creates it.
        string? existingDirectory;
        try
        {
            existingDirectory = Path.GetFullPath(cacheRoot);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
        while (existingDirectory is not null && !Directory.Exists(existingDirectory))
        {
            existingDirectory = Path.GetDirectoryName(existingDirectory);
        }

        if (existingDirectory is null)
        {
            return false;
        }

        var volumePath = new StringBuilder(512);
        if (!NativeMethods.GetVolumePathName(existingDirectory, volumePath, (uint)volumePath.Capacity)
            || !NativeMethods.GetProductInfo(10, 0, 0, 0, out uint productType)
            || !NativeMethods.GetVolumeInformation(
                volumePath.ToString(), IntPtr.Zero, 0, out _, out _, out uint fileSystemFlags, IntPtr.Zero, 0))
        {
            return false;
        }

        return SupportsEncryption(productType, fileSystemFlags);
    }

    /// <summary>Windows Home cannot use EFS even if a volume reports itself as encryptable.</summary>
    internal static bool SupportsEncryption(uint productType, uint fileSystemFlags) =>
        productType != 0
        && productType is not (ProductCoreArm or ProductCoreN or ProductCoreCountrySpecific or ProductCoreSingleLanguage
            or ProductCore or ProductCoreConnected or ProductCoreConnectedN or ProductCoreConnectedSingleLanguage
            or ProductCoreConnectedCountrySpecific)
        && (fileSystemFlags & FileSupportsEncryption) != 0
        && (fileSystemFlags & FileReadOnlyVolume) == 0;
}
