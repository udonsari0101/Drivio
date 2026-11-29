using System.Collections.Frozen;
using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Drivio.Core.Engine;
using Drivio.Core.Settings;

namespace Drivio.Providers.OAuth.Loopback;

/// <summary>
/// How a sign-in page is opened in a chosen browser, with or without a private window: the command-line
/// switch of each browser family the product knows, by executable name. Pure.
/// </summary>
public static class BrowserCommandLine
{
    /// <summary>The private-window switches by executable file name (compared without regard to case).</summary>
    private static readonly FrozenDictionary<string, string> PrivateSwitches = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["chrome.exe"] = "--incognito",
        ["chromium.exe"] = "--incognito",
        ["brave.exe"] = "--incognito",
        ["vivaldi.exe"] = "--incognito",
        ["whale.exe"] = "--incognito",
        ["msedge.exe"] = "--inprivate",
        ["opera.exe"] = "--private",
        ["firefox.exe"] = "-private-window",
        ["librewolf.exe"] = "-private-window",
        ["waterfox.exe"] = "-private-window",
        ["floorp.exe"] = "-private-window",
        ["iexplore.exe"] = "-private",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>The switch that opens a private window in the browser at <paramref name="executablePath"/>; <c>null</c> when it is not known.</summary>
    /// <param name="executablePath">The browser's executable.</param>
    public static string? GetPrivateWindowSwitch(string executablePath)
    {
        ArgumentNullException.ThrowIfNull(executablePath);
        string name = Path.GetFileName(executablePath.Trim().Trim('"'));
        return PrivateSwitches.TryGetValue(name, out string? value) ? value : null;
    }

    /// <summary>Whether a private window can be opened in the browser at <paramref name="executablePath"/> (<see cref="InstalledBrowser.SupportsPrivateWindow"/>).</summary>
    /// <param name="executablePath">The browser's executable.</param>
    public static bool SupportsPrivateWindow(string executablePath) => GetPrivateWindowSwitch(executablePath) is not null;

    /// <summary>
    /// The process to start for a sign-in page. Without a browser (the system default) the address is handed to
    /// the shell, which cannot open a private window; with one, its executable is started with the address as
    /// a single argument and, when asked and known, the private-window switch before it.
    /// </summary>
    /// <param name="browser">The chosen browser, or <c>null</c> for the system default.</param>
    /// <param name="usePrivateWindow">Open a private window when the browser has one.</param>
    /// <param name="address">The page; an absolute http or https address.</param>
    /// <exception cref="ArgumentException">The address is not an absolute http or https address.</exception>
    public static ProcessStartInfo Create(InstalledBrowser? browser, bool usePrivateWindow, Uri address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (!address.IsAbsoluteUri || (address.Scheme != Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttp))
        {
            throw new ArgumentException("Only http and https addresses are opened in a browser.", nameof(address));
        }

        if (browser is null || string.IsNullOrWhiteSpace(browser.ExecutablePath))
        {
            return new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true };
        }

        var start = new ProcessStartInfo(browser.ExecutablePath) { UseShellExecute = false };
        if (usePrivateWindow && GetPrivateWindowSwitch(browser.ExecutablePath) is { } privateSwitch)
        {
            start.ArgumentList.Add(privateSwitch);
        }

        start.ArgumentList.Add(address.AbsoluteUri);
        return start;
    }
}

/// <summary>
/// A launcher that starts the browser itself, for a process that has the user's desktop (the in-process
/// engine of a development build, tools). The installed engine uses the interaction layer instead, so that the
/// user interface opens the browser.
/// </summary>
public sealed class ShellSignInBrowserLauncher : ISignInBrowserLauncher
{
    private readonly Func<string, InstalledBrowser?>? _findBrowser;
    private readonly Func<ProcessStartInfo, bool> _start;
    private readonly ILogger _logger;

    /// <summary>Creates the launcher.</summary>
    /// <param name="findBrowser">
    /// Finds an installed browser by id (<see cref="BrowserSettings.BrowserId"/>; for
    /// <see cref="BrowserSettings.DefaultBrowserId"/> the system default may be returned, so that a private
    /// window can be opened in it); <c>null</c> or a <c>null</c> answer opens the system default through the shell.
    /// </param>
    /// <param name="start">Starts a process and says whether it started; <c>null</c> for <see cref="Process.Start(ProcessStartInfo)"/>.</param>
    /// <param name="logger">The logger; <c>null</c> for none.</param>
    public ShellSignInBrowserLauncher(Func<string, InstalledBrowser?>? findBrowser = null, Func<ProcessStartInfo, bool>? start = null, ILogger? logger = null)
    {
        _findBrowser = findBrowser;
        _start = start ?? StartProcess;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <inheritdoc />
    public ValueTask<BrowserSignInResult> OpenAsync(BrowserSignInRequest request, BrowserSignInWait wait, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(wait);
        cancellationToken.ThrowIfCancellationRequested();

        InstalledBrowser? browser = _findBrowser?.Invoke(request.BrowserId);
        ProcessStartInfo start = BrowserCommandLine.Create(browser, request.UsePrivateWindow, request.AuthorizationUri);
        try
        {
            bool started = _start(start);
            return ValueTask.FromResult(new BrowserSignInResult(started, started ? null : EngineStringKeys.Interactions.BrowserNotStarted));
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            Log.BrowserStartFailed(_logger, exception);
            return ValueTask.FromResult(new BrowserSignInResult(false, EngineStringKeys.Interactions.BrowserNotStarted));
        }
    }

    private static bool StartProcess(ProcessStartInfo start)
    {
        using Process? process = Process.Start(start);

        // The shell may hand the address to a browser that is already running and start no process of its own.
        return process is not null || start.UseShellExecute;
    }
}
