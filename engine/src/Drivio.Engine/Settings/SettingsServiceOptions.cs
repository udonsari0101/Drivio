using Drivio.Core.Settings;
using Drivio.Core.Policy;
using Drivio.Engine.Platform;

namespace Drivio.Engine.Settings;

/// <summary>
/// The collaborators of <see cref="SettingsService"/>. Members left <see langword="null"/> select the
/// implementation of this build, named on each member.
/// </summary>
public sealed record SettingsServiceOptions
{
    /// <summary>The clock (automatic update checks). Default <see cref="TimeProvider.System"/>.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>
    /// The start-up entry; <see langword="null"/> for the platform default. On Windows a missing entry is written
    /// at start when <see cref="GeneralSettings.StartWithWindows"/> is enabled. Later preference changes also
    /// update the entry; Windows Startup apps disable state is respected.
    /// </summary>
    public IAutostartRegistration? Autostart { get; init; }

    /// <summary>
    /// The update check; <see langword="null"/> for <see cref="ReleaseFeedUpdateChecker"/>, which makes no
    /// network request unless the user configured a release feed.
    /// </summary>
    public IUpdateChecker? UpdateChecker { get; init; }

    /// <summary>The system proxy; <see langword="null"/> uses the current platform's proxy reader.</summary>
    public ISystemProxyReader? SystemProxy { get; init; }

    /// <summary>The registered browsers; <see langword="null"/> uses the current platform's browser source.</summary>
    public IInstalledBrowserSource? Browsers { get; init; }

    /// <summary>The proxy check; <see langword="null"/> for <see cref="Settings.ProxyProbe"/>.</summary>
    public IProxyProbe? ProxyProbe { get; init; }

    /// <summary>The reader of custom language files; <see langword="null"/> for <see cref="JsonLanguageFileLoader"/>.</summary>
    public ILanguageFileLoader? LanguageFiles { get; init; }

    /// <summary>The side effects owned by other parts of the engine (log level, cache values, reconnects); <see langword="null"/> for none.</summary>
    public ISettingsSideEffects? SideEffects { get; init; }

    /// <summary>Where notices go; <see langword="null"/> drops them.</summary>
    public IEngineNoticeSink? Notices { get; init; }

    /// <summary>The administrator policy source used to lock cache lifetimes; <see langword="null"/> means no policy.</summary>
    public IMachinePolicySource? MachinePolicySource { get; init; }

    /// <summary>
    /// The shortest wait before an automatic update check after start or after a change of the update
    /// settings, so that the check never competes with the start. Default one minute.
    /// </summary>
    public TimeSpan FirstAutomaticUpdateCheckDelay { get; init; } = TimeSpan.FromMinutes(1);
}
