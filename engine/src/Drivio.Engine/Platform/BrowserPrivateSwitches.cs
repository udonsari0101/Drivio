namespace Drivio.Engine.Platform;

/// <summary>The private-window switch for explicit, recognized browser executables.</summary>
public static class BrowserPrivateSwitches
{
    private static readonly Dictionary<string, string> Switches = new(StringComparer.OrdinalIgnoreCase)
    {
        ["chrome"] = "--incognito",
        ["google-chrome"] = "--incognito",
        ["google chrome"] = "--incognito",
        ["microsoft-edge"] = "--inprivate",
        ["microsoft edge"] = "--inprivate",
        ["msedge"] = "--inprivate",
        ["firefox"] = "-private-window",
        ["brave"] = "--incognito",
        ["brave-browser"] = "--incognito",
        ["vivaldi"] = "--incognito",
        ["opera"] = "--private",
        ["chromium"] = "--incognito",
        ["iexplore"] = "-private",
        ["waterfox"] = "-private-window",
        ["librewolf"] = "-private-window",
        ["whale"] = "--incognito",
    };

    /// <summary>Returns the switch or null when the browser cannot be identified.</summary>
    public static string? Get(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return null;
        }

        string name = Path.GetFileName(executablePath.Trim());
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }

        return Switches.GetValueOrDefault(name);
    }
}
