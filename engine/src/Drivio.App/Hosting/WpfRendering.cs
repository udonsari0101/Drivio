using System.IO;
using System.Windows.Input;

namespace Drivio.App.Hosting;

/// <summary>Resolves the WPF rendering preference without changing the engine settings or Windows.</summary>
internal static class WpfRendering
{
    public const string EnvironmentVariable = "DRIVIO_SOFTWARE_RENDERING";
    public const string ProfileMarker = "wpf-software-rendering";

    public static bool UseSoftwareAtStartup(string dataRoot, string? environmentOverride, bool windowsRemote)
    {
        if (windowsRemote)
        {
            return true;
        }

        return environmentOverride?.Trim() switch
        {
            "1" => true,
            "0" => false,
            _ => File.Exists(Path.Combine(dataRoot, ProfileMarker)),
        };
    }

    public static bool IsRecoveryShortcut(Key key, ModifierKeys modifiers) =>
        key == Key.R && modifiers == (ModifierKeys.Control | ModifierKeys.Shift);

    public static void SaveSoftwarePreference(string dataRoot)
    {
        Directory.CreateDirectory(dataRoot);
        string markerPath = Path.Combine(dataRoot, ProfileMarker);
        if (!File.Exists(markerPath))
        {
            using FileStream marker = File.Open(markerPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        }
    }
}
