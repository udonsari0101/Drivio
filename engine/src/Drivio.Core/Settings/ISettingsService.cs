using System.Text.Json.Serialization;

namespace Drivio.Core.Settings;

/// <summary>Whether the application actually starts with Windows for the current user.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AutostartState>))]
public enum AutostartState
{
    /// <summary>No start-up entry exists.</summary>
    NotRegistered = 0,

    /// <summary>The start-up entry exists and Windows runs it at sign-in.</summary>
    Enabled = 1,

    /// <summary>The start-up entry exists but the user switched it off in the Windows "Startup apps" list; the settings page shows the box unticked.</summary>
    DisabledInWindows = 2,
}

/// <summary>Fixed addresses of Windows pages the settings refer to.</summary>
public static class WindowsSettingsPages
{
    /// <summary>The Windows "Startup apps" page, where the user switches start-up entries on and off (<see cref="AutostartState.DisabledInWindows"/>). Opened with the shell, not a browser.</summary>
    public const string StartupApps = "ms-settings:startupapps";
}

/// <summary>What an update request did.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SettingsUpdateOutcome>))]
public enum SettingsUpdateOutcome
{
    /// <summary>The document was stored and is in force.</summary>
    Applied = 0,

    /// <summary>The document equals the stored one by content; nothing was written and no event was raised.</summary>
    Unchanged = 1,

    /// <summary>The document violates a rule of <see cref="AppSettingsValidator"/>; see <see cref="SettingsUpdateResult.Validation"/>.</summary>
    Invalid = 2,

    /// <summary>The document's <see cref="AppSettings.Revision"/> is not the stored one: it was based on outdated settings.</summary>
    RevisionConflict = 3,

    /// <summary>The application is locked; settings cannot be changed until it is unlocked.</summary>
    Locked = 4,

    /// <summary>The document tried to change something that only another contract may change (<see cref="LockSettings.Enabled"/>).</summary>
    NotAllowed = 5,

    /// <summary>The document could not be written to the settings store; the previous settings stay in force.</summary>
    StoreFailed = 6,
}

/// <summary>The answer of <see cref="ISettingsService.UpdateAsync"/>.</summary>
public sealed record SettingsUpdateResult
{
    /// <summary>What happened.</summary>
    public required SettingsUpdateOutcome Outcome { get; init; }

    /// <summary>The settings in force after the call (the new document when applied, with its new revision; otherwise the unchanged current one).</summary>
    public required AppSettings Settings { get; init; }

    /// <summary>The validation result; <see cref="SettingsValidationResult.Valid"/> unless <see cref="Outcome"/> is <see cref="SettingsUpdateOutcome.Invalid"/>.</summary>
    public SettingsValidationResult Validation { get; init; } = SettingsValidationResult.Valid;

    /// <summary>The sections that changed; <see cref="SettingsSections.None"/> unless the update was applied.</summary>
    public SettingsSections ChangedSections { get; init; }

    /// <summary>True for <see cref="SettingsUpdateOutcome.Applied"/> and <see cref="SettingsUpdateOutcome.Unchanged"/>.</summary>
    [JsonIgnore]
    public bool Succeeded => Outcome is SettingsUpdateOutcome.Applied or SettingsUpdateOutcome.Unchanged;
}

/// <summary>Data of <see cref="ISettingsService.Changed"/>.</summary>
public sealed class AppSettingsChangedEventArgs : EventArgs
{
    /// <summary>Creates the event data.</summary>
    /// <param name="previous">The settings before the change; must not be <see langword="null"/>.</param>
    /// <param name="current">The settings now in force; must not be <see langword="null"/>.</param>
    /// <param name="changedSections">The sections that differ.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public AppSettingsChangedEventArgs(AppSettings previous, AppSettings current, SettingsSections changedSections)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(current);
        Previous = previous;
        Current = current;
        ChangedSections = changedSections;
    }

    /// <summary>The settings before the change.</summary>
    public AppSettings Previous { get; }

    /// <summary>The settings now in force.</summary>
    public AppSettings Current { get; }

    /// <summary>The sections that differ between <see cref="Previous"/> and <see cref="Current"/>.</summary>
    public SettingsSections ChangedSections { get; }
}

/// <summary>The answer of <see cref="ISettingsService.CheckProxyAsync"/>.</summary>
public sealed record ProxyCheckResult
{
    /// <summary>True when the proxy accepted a connection (and the credentials, when it asks for them).</summary>
    public required bool Reachable { get; init; }

    /// <summary>
    /// String key of the reason when not reachable (<see cref="SettingsStringKeys.Proxy"/>);
    /// <see langword="null"/> when reachable.
    /// </summary>
    public string? FailureKey { get; init; }

    /// <summary>Diagnostic detail for logs; never user-facing text and never a secret. <see langword="null"/> when there is none.</summary>
    public string? Detail { get; init; }

    /// <summary>
    /// False when the proxy was reached but its credentials could not be verified by the check (an SSH
    /// tunnel: the check reads the server's greeting and does not sign in). Default true. The user interface
    /// then shows <see cref="NoteKey"/> next to the success.
    /// </summary>
    public bool CredentialsVerified { get; init; } = true;

    /// <summary>String key of a remark on a successful check (<see cref="SettingsStringKeys.Proxy.CredentialsNotChecked"/>); <see langword="null"/> for none.</summary>
    public string? NoteKey { get; init; }
}

/// <summary>
/// Holds the application settings: reads, validates, stores and announces them. Implemented by the engine;
/// the user interface reaches it in-process or through the control channel and never touches the settings
/// store itself.
/// </summary>
/// <remarks>
/// <para><b>Threading.</b> All members are thread-safe. <see cref="Changed"/> is raised on an arbitrary
/// thread, after the new document is stored and in force, in the order the updates were applied; handlers
/// must not block for long and must not throw.</para>
/// <para><b>Errors.</b> Outcomes are returned, not thrown. Members throw only
/// <see cref="ArgumentNullException"/> for <see langword="null"/> arguments and
/// <see cref="OperationCanceledException"/> when the token is cancelled before anything was changed.</para>
/// <para><b>Storage.</b> The document is written atomically (temporary file, then rename) and the last good
/// copy is kept; a document that cannot be read at start is replaced by the last good copy or, failing
/// that, by <see cref="AppSettings.Default"/>.</para>
/// </remarks>
public interface ISettingsService
{
    /// <summary>The settings in force. A snapshot; never <see langword="null"/>; never blocks.</summary>
    AppSettings Current { get; }

    /// <summary>Raised after every applied update, also for updates made by another client or by an import.</summary>
    event EventHandler<AppSettingsChangedEventArgs>? Changed;

    /// <summary>Replaces the settings document.</summary>
    /// <remarks>
    /// Steps: refuse while the application is locked; refuse a stale <see cref="AppSettings.Revision"/>;
    /// validate; refuse a change of <see cref="LockSettings.Enabled"/>; compare by content; store with
    /// <see cref="AppSettings.Revision"/> + 1 and <see cref="AppSettings.SchemaVersion"/> set to the current
    /// version; apply side effects (start-up entry, log level, lock timers, the cache values of connected
    /// drives, and - only when <see cref="AppSettings.RequiresDriveReconnect"/> says so, that is for a new
    /// cache folder or a changed cache encryption - a disconnect and reconnect of the connected drives);
    /// raise <see cref="Changed"/>. Side effects that fail are logged and reported as notifications; they
    /// do not undo the update.
    /// </remarks>
    /// <param name="settings">The complete new document, based on <see cref="Current"/> (same revision); must not be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the call before the document is stored.</param>
    /// <returns>The outcome and the settings in force afterwards.</returns>
    ValueTask<SettingsUpdateResult> UpdateAsync(AppSettings settings, CancellationToken cancellationToken);

    /// <summary>
    /// Stores or removes one application-level secret: the proxy password, the proxy tunnel key, or a secret
    /// field of an application registration. Secrets travel from the user interface to the engine only; no
    /// member of this interface returns one.
    /// </summary>
    /// <param name="secretKey">A key of <c>AppSecretKeys</c> (<c>Drivio.Core.Security</c>) other than the lock's own entries; must not be <see langword="null"/>.</param>
    /// <param name="value">The secret; <see langword="null"/> or empty removes the stored one.</param>
    /// <param name="cancellationToken">Cancels the call before anything is stored.</param>
    /// <returns>
    /// <see cref="SettingsUpdateOutcome.Applied"/>; <see cref="SettingsUpdateOutcome.Locked"/> while the
    /// application is locked; <see cref="SettingsUpdateOutcome.NotAllowed"/> for a key this member does not
    /// manage; <see cref="SettingsUpdateOutcome.StoreFailed"/> when the secret store failed.
    /// </returns>
    ValueTask<SettingsUpdateOutcome> SetSecretAsync(string secretKey, string? value, CancellationToken cancellationToken);

    /// <summary>Tells which application-level secrets are stored, by key. Values are never returned.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The keys that have a non-empty stored value; the lock's own entries are left out.</returns>
    ValueTask<IReadOnlySet<string>> GetStoredSecretKeysAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Reads the proxy Windows is configured with for the current user, for the "Default" button of the
    /// proxy section. Changes nothing.
    /// </summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The system proxy as an endpoint without credentials, or <see langword="null"/> when Windows uses a direct connection or only an automatic configuration script.</returns>
    ValueTask<ProxyEndpoint?> ReadSystemProxyAsync(CancellationToken cancellationToken);

    /// <summary>Tries to reach a proxy, for the "Apply" button of the proxy section. Changes nothing.</summary>
    /// <param name="endpoint">The proxy to try; must not be <see langword="null"/>.</param>
    /// <param name="password">The password to try with; <see langword="null"/> uses the stored one.</param>
    /// <param name="cancellationToken">Cancels the attempt.</param>
    /// <returns>Whether the proxy answered, and why not.</returns>
    ValueTask<ProxyCheckResult> CheckProxyAsync(ProxyEndpoint endpoint, string? password, CancellationToken cancellationToken);

    /// <summary>Lists the browsers registered with Windows, the system default first, then by name.</summary>
    /// <param name="cancellationToken">Cancels the scan.</param>
    /// <returns>The browsers; empty when none could be found. Never <see langword="null"/>.</returns>
    ValueTask<IReadOnlyList<InstalledBrowser>> GetInstalledBrowsersAsync(CancellationToken cancellationToken);

    /// <summary>Reports the effective start-up state, which the user can also change outside the application.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The state of the start-up entry of the current Windows user.</returns>
    ValueTask<AutostartState> GetAutostartStateAsync(CancellationToken cancellationToken);
}
