using System.Diagnostics;
using Avalonia;
using Drivio.Core.Settings;

namespace Drivio.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (!DesktopOptions.TryParse(args, out var options))
        {
            Console.Error.WriteLine("Usage: Drivio.Desktop [--demo [--smoke [--capture <absolute folder>]] [--theme light|dark] [--lang <culture>]] [--host <absolute path>] [--instance <name>] [--data-root <absolute path>]");
            return 2;
        }

        if (OperatingSystem.IsMacOS() && !options.Demo)
        {
            // Continue to the workspace when setup is deferred so profiles and diagnostics remain accessible.
            using var prerequisite = StartMacDriverSetup(interactive: false);
            prerequisite?.WaitForExit();
        }

        return AppBuilder.Configure(() => new App(options))
            .UsePlatformDetect()
            .StartWithClassicDesktopLifetime([]);
    }

    internal static Process? StartMacDriverSetup(bool interactive)
    {
        string setup = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../Resources/macos-driver.sh"));
        return File.Exists(setup) ? Process.Start(new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false,
            ArgumentList = { setup, interactive ? "setup" : "auto" },
        }) : null;
    }
}

/// <param name="Theme">Demo only: the theme to show instead of the system theme (the demo has no settings).</param>
/// <param name="Language">Demo only: the culture name of the language to show instead of the system language.</param>
/// <param name="Capture">Smoke run only: an absolute folder that receives a PNG of every screen the smoke run visits.</param>
internal sealed record DesktopOptions(bool Demo, string? HostPath, string? Instance, string? DataRoot, bool Smoke,
    AppTheme? Theme = null, string? Language = null, string? Capture = null)
{
    public static bool TryParse(string[] args, out DesktopOptions options)
    {
        options = new(false, null, null, null, false);
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--demo" when !options.Demo:
                    options = options with { Demo = true };
                    break;
                case "--smoke" when !options.Smoke:
                    options = options with { Smoke = true };
                    break;
                case "--theme" when options.Theme is null && TryReadValue(args, ref i, out string theme):
                    AppTheme? chosen = theme.ToLowerInvariant() switch
                    {
                        "light" => AppTheme.Light,
                        "dark" => AppTheme.Dark,
                        _ => null,
                    };
                    if (chosen is null) return false;
                    options = options with { Theme = chosen };
                    break;
                case "--lang" when options.Language is null && TryReadValue(args, ref i, out string language):
                    options = options with { Language = language };
                    break;
                case "--capture" when options.Capture is null && TryReadValue(args, ref i, out string capture):
                    if (!Path.IsPathFullyQualified(capture)) return false;
                    options = options with { Capture = capture };
                    break;
                case "--host" when options.HostPath is null && TryReadValue(args, ref i, out string host):
                    if (!Path.IsPathFullyQualified(host)) return false;
                    options = options with { HostPath = host };
                    break;
                case "--instance" when options.Instance is null && TryReadValue(args, ref i, out string instance):
                    options = options with { Instance = instance };
                    break;
                case "--data-root" when options.DataRoot is null && TryReadValue(args, ref i, out string dataRoot):
                    if (!Path.IsPathFullyQualified(dataRoot)) return false;
                    options = options with { DataRoot = dataRoot };
                    break;
                default:
                    return false;
            }
        }

        return (!options.Smoke || options.Demo)
            && (options.Capture is null || options.Smoke)
            && (options.Demo || (options.Theme is null && options.Language is null))
            && (!options.Demo || (options.HostPath is null && options.Instance is null && options.DataRoot is null));
    }

    private static bool TryReadValue(string[] args, ref int index, out string value)
    {
        value = string.Empty;
        if (index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1]) ||
            args[index + 1].StartsWith("--", StringComparison.Ordinal))
        {
            return false;
        }
        value = args[++index];
        return true;
    }
}
