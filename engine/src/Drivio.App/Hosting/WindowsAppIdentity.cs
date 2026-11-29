using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace Drivio.App.Hosting;

/// <summary>Associates the unpackaged desktop process with the installer's Drivio shortcut.</summary>
internal static class WindowsAppIdentity
{
    internal const string UnpackagedAppUserModelId = "Drivio.Desktop";
    private const int ErrorInsufficientBuffer = 122;
    private const int AppModelErrorNoPackage = 15700;

    internal static void Initialize(ILogger logger)
    {
        uint length = 0;
        int packageStatus = GetCurrentPackageFullName(ref length, IntPtr.Zero);
        if (packageStatus == ErrorInsufficientBuffer)
        {
            // The signed sparse package supplies its own manifest identity and icon.
            return;
        }

        if (packageStatus != AppModelErrorNoPackage)
        {
            logger.LogWarning("Windows package identity could not be determined (error {Error}).", packageStatus);
            return;
        }

        int result = SetCurrentProcessExplicitAppUserModelID(UnpackagedAppUserModelId);
        if (result < 0)
            logger.LogWarning("Windows could not assign the Drivio application identity (HRESULT {HResult:X8}).", result);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(ref uint packageFullNameLength, IntPtr packageFullName);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);
}
