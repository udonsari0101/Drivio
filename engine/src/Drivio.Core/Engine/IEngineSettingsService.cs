using System.Text.Json.Serialization;
using Drivio.Core.Security;
using Drivio.Core.Settings;

namespace Drivio.Core.Engine;

/// <summary>What became of the user-supplied language file.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<LanguageFileState>))]
public enum LanguageFileState
{
    /// <summary>No language file is configured.</summary>
    None = 0,

    /// <summary>The file was read; its texts replace the built-in ones key by key.</summary>
    Loaded = 1,

    /// <summary>The configured file does not exist.</summary>
    NotFound = 2,

    /// <summary>The file exists but cannot be read (access rights, in use, too large).</summary>
    Unreadable = 3,

    /// <summary>The file was read but is not a language file (see <see cref="LanguageSettings.CustomLanguageFile"/> for the format, which the localisation package owns).</summary>
    InvalidFormat = 4,
}

/// <summary>One interface language that can be selected.</summary>
/// <param name="CultureName">The culture name stored in the settings (<c>en</c>, <c>ko</c>).</param>
/// <param name="NativeName">The language's name in that language. Not translated.</param>
/// <param name="EnglishName">The language's English name.</param>
/// <param name="IsRightToLeft">True when the language is written from right to left.</param>
public sealed record LanguageInfo(string CultureName, string NativeName, string EnglishName, bool IsRightToLeft);

/// <summary>
/// The language, font and colour scheme every surface of the product presents itself in, after the settings
/// were resolved: what "follow Windows" means here, whether the stored language exists, whether the language
/// file loaded. It is everything a client needs to draw itself - the lock screen included - without reading
/// the settings document.
/// </summary>
/// <remarks>
/// The engine publishes one value for all clients, so that the main window, the notification-area menu and
/// - later - the texts the engine itself hands to the file-manager integration change together. Contracts
/// carry string keys only; a client renders the texts of <see cref="Language"/> for those keys and overlays
/// the entries of the language file when <see cref="LanguageFile"/> is <see cref="LanguageFileState.Loaded"/>.
/// </remarks>
public sealed record PresentationSettings
{
    /// <summary>The presentation before any setting is known: the fallback language, the built-in font.</summary>
    public static PresentationSettings Default { get; } = new();

    /// <summary>The culture name of the language in force: one of the available languages. Default <see cref="LanguageSettings.FallbackLanguage"/>.</summary>
    public string Language { get; init; } = LanguageSettings.FallbackLanguage;

    /// <summary>True when the settings name no language and <see cref="Language"/> was derived from the Windows display language.</summary>
    public bool FollowsWindows { get; init; } = true;

    /// <summary>
    /// True when <see cref="Language"/> is written from right to left; clients mirror their layout. Derived from
    /// <see cref="Language"/> only: when a custom language file of another culture is in use, a client takes
    /// the direction from its localiser (<c>Drivio.Localization.ILocalizer.IsRightToLeft</c>), which knows
    /// the file's culture.
    /// </summary>
    public bool IsRightToLeft { get; init; }

    /// <summary>The family name of the interface font from the settings; <see langword="null"/> for the built-in font. A client falls back to the built-in font when the family is not installed.</summary>
    public string? FontFamily { get; init; }

    /// <summary>The colour scheme from the settings. Default <see cref="AppTheme.System"/>.</summary>
    public AppTheme Theme { get; init; } = AppTheme.System;

    /// <summary>The configured language file; <see langword="null"/> for none.</summary>
    public string? LanguageFilePath { get; init; }

    /// <summary>What became of the language file.</summary>
    public LanguageFileState LanguageFile { get; init; }

    /// <summary>Changes every time the content of the language file was read anew, so that clients reload it even when the path stayed the same.</summary>
    public long LanguageFileRevision { get; init; }

    /// <summary>The <see cref="AppSettings.Revision"/> this value was derived from.</summary>
    public long SettingsRevision { get; init; }
}

/// <summary>The answer to setting or reloading the language file.</summary>
public sealed record LanguageFileResult
{
    /// <summary>What became of the file.</summary>
    public required LanguageFileState State { get; init; }

    /// <summary>The number of texts the file supplies, for <see cref="LanguageFileState.Loaded"/>.</summary>
    public int EntryCount { get; init; }

    /// <summary>The number of entries whose key the product does not know (ignored), for <see cref="LanguageFileState.Loaded"/>.</summary>
    public int UnknownKeyCount { get; init; }

    /// <summary>The outcome of storing the path in the settings; <see langword="null"/> for a reload, which stores nothing.</summary>
    public SettingsUpdateResult? Update { get; init; }

    /// <summary>Diagnostic detail for logs; never user-facing text. <see langword="null"/> when there is none.</summary>
    public string? Detail { get; init; }

    /// <summary>True when the file is in use or none is configured.</summary>
    [JsonIgnore]
    public bool Succeeded => State is LanguageFileState.Loaded or LanguageFileState.None;

    /// <summary>The string key of the message for a state that is not a success (<see cref="EngineStringKeys.LanguageFile"/>); <see langword="null"/> for a success.</summary>
    [JsonIgnore]
    public string? MessageKey => EngineStringKeys.LanguageFile(State);
}

/// <summary>
/// The settings as the engine serves them to its clients: everything of <see cref="ISettingsService"/>, plus
/// what a client in another process needs on top - an authoritative read, changes of single sections, the
/// application of language and font to all clients, and the update check.
/// </summary>
/// <remarks>
/// <para><b>Inherited members.</b> <see cref="ISettingsService.Current"/> is a snapshot that a proxy keeps up
/// to date from the change events; <see cref="GetAsync"/> asks the engine. The contract of the inherited
/// members is unchanged, including the rule that application secrets travel to the engine only.</para>
/// <para><b>Language and font.</b> Language and font are ordinary settings
/// (<see cref="AppSettings.Language"/>, <see cref="AppSettings.Appearance"/>). Applying them has an effect
/// beyond storing: the engine resolves them into <see cref="Presentation"/> and announces the result to
/// every attached client with <see cref="PresentationChanged"/>, after <see cref="ISettingsService.Changed"/>.
/// The engine resolves "follow Windows" with the display language the user interface reported when it
/// attached (<see cref="EngineClientInfo.DisplayLanguage"/>).</para>
/// <para><b>Lock.</b> Reading the settings and every change is refused while the application is locked
/// (<see cref="GuardedOperation.ViewSettings"/>, <see cref="GuardedOperation.ChangeSettings"/>): changes
/// answer <see cref="SettingsUpdateOutcome.Locked"/>; <see cref="GetAsync"/> and
/// <see cref="ISettingsService.Current"/> yield the last document the client obtained while the application
/// was open to it, or <see cref="AppSettings.Default"/> when it never did; and no change event is delivered.
/// When the lock opens, every client is told the document in force with one
/// <see cref="ISettingsService.Changed"/> event. <see cref="Presentation"/>, <see cref="GetLanguagesAsync"/>
/// and <see cref="CheckForUpdateAsync"/> stay available.</para>
/// <para><b>Threading and errors.</b> As for <see cref="ISettingsService"/>: thread-safe, events on
/// arbitrary threads in the order of the changes, outcomes returned. See <see cref="IDrivioEngine"/> for
/// the exceptions common to all members.</para>
/// </remarks>
public interface IEngineSettingsService : ISettingsService
{
    /// <summary>The presentation in force. A snapshot; never <see langword="null"/>; never blocks.</summary>
    PresentationSettings Presentation { get; }

    /// <summary>
    /// Raised when <see cref="Presentation"/> changed: another language, font or colour scheme was applied,
    /// the Windows display language reported by the user interface changed, or the language file was loaded
    /// anew. Raised also while the application is locked.
    /// </summary>
    event EventHandler<EngineEventArgs<PresentationSettings>>? PresentationChanged;

    /// <summary>Reads the settings in force from the engine.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The settings document; while the application is locked, the substitute described for the interface.</returns>
    ValueTask<AppSettings> GetAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Replaces the named sections of the settings and leaves the others as they are in force - a change that
    /// cannot collide with a change another client made to a different section.
    /// </summary>
    /// <param name="settings">A document whose named sections hold the new values; must not be <see langword="null"/>. Its revision and its other sections are ignored.</param>
    /// <param name="sections">The sections to take from <paramref name="settings"/>.</param>
    /// <param name="cancellationToken">Cancels the call before the document is stored.</param>
    /// <returns>As for <see cref="ISettingsService.UpdateAsync"/>, without <see cref="SettingsUpdateOutcome.RevisionConflict"/>.</returns>
    ValueTask<SettingsUpdateResult> UpdateSectionsAsync(AppSettings settings, SettingsSections sections, CancellationToken cancellationToken);

    /// <summary>Sets the named sections back to their documented defaults - the "Default" buttons of the settings page.</summary>
    /// <param name="sections">The sections to reset. <see cref="SettingsSections.Lock"/> resets the lock options but never the PIN or <see cref="LockSettings.Enabled"/>.</param>
    /// <param name="cancellationToken">Cancels the call before the document is stored.</param>
    /// <returns>As for <see cref="UpdateSectionsAsync"/>.</returns>
    ValueTask<SettingsUpdateResult> ResetSectionsAsync(SettingsSections sections, CancellationToken cancellationToken);

    /// <summary>Lists the interface languages that can be selected: the built-in ones, in display order.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The languages. Never <see langword="null"/> or empty.</returns>
    ValueTask<IReadOnlyList<LanguageInfo>> GetLanguagesAsync(CancellationToken cancellationToken);

    /// <summary>Selects the interface language and applies it to every client.</summary>
    /// <param name="language">The culture name of an available language, or <see langword="null"/> to follow the Windows display language.</param>
    /// <param name="cancellationToken">Cancels the call before the setting is stored.</param>
    /// <returns>
    /// The outcome of the settings update. A culture that is not available is
    /// <see cref="SettingsUpdateOutcome.Invalid"/>. On success <see cref="PresentationChanged"/> has been
    /// raised before the call returns.
    /// </returns>
    ValueTask<SettingsUpdateResult> ApplyLanguageAsync(string? language, CancellationToken cancellationToken);

    /// <summary>Sets or clears the user-supplied language file, reads it, and applies it to every client.</summary>
    /// <param name="filePath">The absolute path of the file, or <see langword="null"/> to stop using one.</param>
    /// <param name="cancellationToken">Cancels the call before the setting is stored.</param>
    /// <returns>
    /// What became of the file and of the settings update. A file that cannot be used is not stored: the
    /// previous configuration stays in force.
    /// </returns>
    ValueTask<LanguageFileResult> ApplyLanguageFileAsync(string? filePath, CancellationToken cancellationToken);

    /// <summary>Reads the configured language file again (after the user edited it) and applies it to every client.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>What became of the file. When it can no longer be used the built-in texts are in force and the path stays configured.</returns>
    ValueTask<LanguageFileResult> ReloadLanguageFileAsync(CancellationToken cancellationToken);

    /// <summary>Selects the interface font and applies it to every client (window and notification-area menu).</summary>
    /// <param name="fontFamily">The family name, or <see langword="null"/> for the built-in font. Which families are installed is known to the user interface, which offers the list; the engine stores the name as given.</param>
    /// <param name="cancellationToken">Cancels the call before the setting is stored.</param>
    /// <returns>The outcome of the settings update. On success <see cref="PresentationChanged"/> has been raised before the call returns.</returns>
    ValueTask<SettingsUpdateResult> ApplyFontAsync(string? fontFamily, CancellationToken cancellationToken);

    /// <summary>
    /// Looks for a newer release of the product now. The only request the product makes that is not directed
    /// at a storage; it carries nothing about the user or the machine.
    /// </summary>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The result; failures are reported in <see cref="UpdateCheckResult.FailureKey"/>. Updates <see cref="UpdateSettings.LastCheckedUtc"/>. Allowed while locked.</returns>
    ValueTask<UpdateCheckResult> CheckForUpdateAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The application lock as the engine serves it to its clients: everything of <see cref="IAppLock"/> plus an
/// authoritative read.
/// </summary>
/// <remarks>
/// <para>The engine enforces the lock: every member of the engine surface names the
/// <see cref="GuardedOperation"/> it belongs to, and is refused while locked according to
/// <see cref="AppLockPolicy"/>, whichever client asks. The PIN travels to the engine only.</para>
/// <para><see cref="IAppLock.Status"/> is a snapshot that a proxy keeps up to date from
/// <see cref="IAppLock.Changed"/>; <see cref="GetStatusAsync"/> asks the engine. The contract of the
/// inherited members is unchanged. Events are raised on arbitrary threads. See <see cref="IDrivioEngine"/>
/// for the exceptions common to all members.</para>
/// </remarks>
public interface IAppLockService : IAppLock
{
    /// <summary>Reads the current lock status from the engine.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The status. Always allowed.</returns>
    ValueTask<AppLockStatus> GetStatusAsync(CancellationToken cancellationToken);
}
