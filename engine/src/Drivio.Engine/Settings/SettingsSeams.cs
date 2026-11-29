using Drivio.Core.Engine;
using Drivio.Core.Providers;
using Drivio.Core.Settings;

namespace Drivio.Engine.Settings;

/// <summary>
/// The start-up entry of the current Windows user: the value <c>AutostartContract.RunValueName</c> of the
/// per-user "run at sign-in" list. The settings service reconciles it at start and when the user changes
/// <see cref="GeneralSettings.StartWithWindows"/>; tests replace it.
/// </summary>
/// <remarks>Implementations are thread-safe and touch nothing but the product's own entry.</remarks>
public interface IAutostartRegistration
{
    /// <summary>Whether the current platform can change the system's sign-in registration.</summary>
    bool IsSupported => true;

    /// <summary>The installer's startup selection, or <see langword="null"/> when the installer does not own this executable.</summary>
    bool? InstalledDefault => null;

    /// <summary>Whether an enabled, product-owned start-up command points to an older executable and can be repaired without overriding Windows' disabled state.</summary>
    bool NeedsRepair => false;

    /// <summary>Whether removal of this registration may also remove its Windows start-up approval value.</summary>
    bool CanRemoveApproval => true;

    /// <summary>Reads the effective state: entry present, and not switched off in the Windows "Startup apps" list.</summary>
    /// <returns>The state.</returns>
    AutostartState GetState();

    /// <summary>Writes or removes the entry.</summary>
    /// <param name="enabled"><see langword="true"/> writes the entry (replacing an outdated command line); <see langword="false"/> removes it.</param>
    /// <exception cref="IOException">The entry could not be written.</exception>
    /// <exception cref="UnauthorizedAccessException">The user may not write the entry.</exception>
    void SetEnabled(bool enabled);
}

internal sealed class AutostartUnavailable : IAutostartRegistration
{
    public bool IsSupported => false;
    public AutostartState GetState() => AutostartState.NotRegistered;
    public void SetEnabled(bool enabled) => throw new PlatformNotSupportedException();
}

/// <summary>Reads the proxy Windows is configured with for the current user.</summary>
public interface ISystemProxyReader
{
    /// <summary>Reads the system proxy.</summary>
    /// <returns>The proxy as an endpoint without credentials, or <see langword="null"/> for a direct connection or an automatic configuration script only.</returns>
    ProxyEndpoint? ReadSystemProxy();
}

/// <summary>Finds the browsers registered with Windows.</summary>
public interface IInstalledBrowserSource
{
    /// <summary>Scans the registered browsers.</summary>
    /// <returns>The browsers in any order, the system default marked; empty when none was found. Never <see langword="null"/>.</returns>
    IReadOnlyList<InstalledBrowser> GetBrowsers();
}

/// <summary>Tries to reach a proxy, for the "Apply" button of the proxy section.</summary>
public interface IProxyProbe
{
    /// <summary>Connects to the proxy and checks that it speaks its protocol and accepts the credentials.</summary>
    /// <param name="proxy">The proxy with its credentials; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the attempt.</param>
    /// <returns>Whether the proxy answered, and why not. Network failures are results, not exceptions.</returns>
    ValueTask<ProxyCheckResult> ProbeAsync(ProviderProxy proxy, CancellationToken cancellationToken);
}

/// <summary>Reads a user-supplied language file (<see cref="LanguageSettings.CustomLanguageFile"/>).</summary>
public interface ILanguageFileLoader
{
    /// <summary>Reads and checks the file.</summary>
    /// <param name="filePath">The absolute path of the file; must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>What became of the file, with its counts; <see cref="LanguageFileResult.Update"/> is left unset. Problems are results, not exceptions.</returns>
    ValueTask<LanguageFileResult> LoadAsync(string filePath, CancellationToken cancellationToken);
}

/// <summary>
/// The side effects of a settings change that belong to other parts of the engine: the log level, the cache
/// values of connected drives, and the reconnect of the connected drives when
/// <see cref="AppSettings.RequiresDriveReconnect"/> says so. The settings service calls it after the new
/// document is stored and before <see cref="ISettingsService.Changed"/> is raised.
/// </summary>
public interface ISettingsSideEffects
{
    /// <summary>Applies a stored change.</summary>
    /// <param name="previous">The settings before the change.</param>
    /// <param name="current">The settings now in force.</param>
    /// <param name="changedSections">The sections that differ.</param>
    /// <param name="cancellationToken">Cancels waits; the change itself is stored and stays.</param>
    /// <returns>A task that completes when the side effects have been started or done. A failure is reported by an exception, which the settings service logs and turns into a notice; it does not undo the change.</returns>
    ValueTask ApplyAsync(AppSettings previous, AppSettings current, SettingsSections changedSections, CancellationToken cancellationToken);
}
