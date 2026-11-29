using System.Diagnostics;
using Drivio.Core.Engine;
using Drivio.Core.Settings;

namespace Drivio.Engine.Platform;

/// <summary>Resolves a registered browser and builds a sign-in launch without weakening a private-window request.</summary>
public static class BrowserSignInLaunch
{
    /// <summary>Whether a registered browser has a known, explicit private-window switch.</summary>
    /// <param name="browser">The registered browser, or <see langword="null"/> when it could not be identified.</param>
    /// <returns>True only when a private window can be requested explicitly.</returns>
    public static bool CanOpenPrivateWindow(InstalledBrowser? browser) =>
        browser is { SupportsPrivateWindow: true } && BrowserPrivateSwitches.Get(browser.ExecutablePath) is not null;

    /// <summary>Finds the browser selected in settings, preserving the system shell for an ordinary default launch.</summary>
    /// <param name="browserId">The stored browser id.</param>
    /// <param name="privateWindow">Whether a private window is required.</param>
    /// <param name="installed">The browsers registered on this machine.</param>
    /// <returns>The selected browser, or <see langword="null"/> when the shell is used or no suitable browser was found.</returns>
    public static InstalledBrowser? Select(string browserId, bool privateWindow, IReadOnlyList<InstalledBrowser> installed)
    {
        ArgumentNullException.ThrowIfNull(installed);
        if (string.Equals(browserId, BrowserSettings.DefaultBrowserId, StringComparison.OrdinalIgnoreCase))
        {
            return privateWindow ? installed.FirstOrDefault(browser => browser.IsSystemDefault && CanOpenPrivateWindow(browser)) : null;
        }

        return installed.FirstOrDefault(browser => string.Equals(browser.Id, browserId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Creates launch information; refuses a private request when the selected browser cannot satisfy it.</summary>
    /// <param name="request">The sign-in request, including the selected browser.</param>
    /// <param name="browser">The selected browser, or <see langword="null"/> for the system handler.</param>
    /// <returns>The launch information, or <see langword="null"/> when the request cannot be honoured.</returns>
    public static ProcessStartInfo? Create(BrowserSignInRequest request, InstalledBrowser? browser)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.AuthorizationUri.IsAbsoluteUri
            || request.AuthorizationUri.Scheme is not ("http" or "https")
            || (request.UsePrivateWindow && !CanOpenPrivateWindow(browser))
            || (browser is null && !string.Equals(request.BrowserId, BrowserSettings.DefaultBrowserId, StringComparison.OrdinalIgnoreCase))
            || (browser is not null && string.IsNullOrWhiteSpace(browser.ExecutablePath))
            || (browser is not null
                && !string.Equals(request.BrowserId, BrowserSettings.DefaultBrowserId, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(browser.Id, request.BrowserId, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        if (browser is null)
        {
            return new ProcessStartInfo(request.AuthorizationUri.AbsoluteUri) { UseShellExecute = true };
        }

        var start = new ProcessStartInfo(browser.ExecutablePath) { UseShellExecute = false };
        if (request.UsePrivateWindow)
        {
            start.ArgumentList.Add(BrowserPrivateSwitches.Get(browser.ExecutablePath)!);
        }

        start.ArgumentList.Add(request.AuthorizationUri.AbsoluteUri);
        return start;
    }
}
