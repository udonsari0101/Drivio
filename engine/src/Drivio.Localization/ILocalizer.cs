using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Drivio.Core.Engine;
using Drivio.Core.Settings;

namespace Drivio.Localization;

/// <summary>
/// The texts of the product in the language in force: look-up by string key, formatting of texts with
/// values, the selected language and its switch at run time, and the user-supplied language file.
/// </summary>
/// <remarks>
/// <para><b>Look-up.</b> A text is looked up, in this order, in the custom language file when one is in use,
/// in the built-in language the texts are based on (see <see cref="BaseLanguage"/>), and in English
/// (<see cref="LanguageSettings.FallbackLanguage"/>). A key that none of them has renders visibly as
/// <c>!key!</c>, never as an empty text.</para>
/// <para><b>Values.</b> Texts have numbered placeholders (<c>{0}</c>, <c>{1}</c>, optionally with a .NET
/// format string, <c>{0:N0}</c>); <c>{{</c> and <c>}}</c> are literal braces. A text filled from named
/// values (the arguments of notifications and notices) can also refer to a value by its name
/// (<c>{path}</c>). A placeholder without a value, and a malformed brace, are written out as they stand. No
/// text, whatever a language file contains, makes formatting throw.</para>
/// <para><b>Changes.</b> Selecting another language, and loading, reloading or dropping the language file,
/// raise <see cref="Changed"/> and <see cref="INotifyPropertyChanged.PropertyChanged"/> for the indexer
/// (<c>Item[]</c>), <see cref="Culture"/>, <see cref="IsRightToLeft"/>, <see cref="LanguageName"/>,
/// <see cref="BaseLanguage"/> and <see cref="CustomLanguage"/>, so that a binding to the indexer renders
/// the new texts without a restart. Events are raised on the thread that made the change, after the change is
/// visible to every reader; a user interface marshals them to its own thread.</para>
/// <para><b>No user-interface dependency.</b> The localiser knows no window, no thread affinity and no
/// framework. Setting the culture of the user-interface threads is the job of the user interface.</para>
/// <para>Implementations are thread-safe.</para>
/// </remarks>
public interface ILocalizer : INotifyPropertyChanged
{
    /// <summary>The built-in languages that can be selected, in display order, each with its own name for itself. Never empty.</summary>
    IReadOnlyList<LanguageInfo> AvailableLanguages { get; }

    /// <summary>The culture name of the selected built-in language (<c>en</c>, <c>ko</c>): one of <see cref="AvailableLanguages"/>.</summary>
    string LanguageName { get; }

    /// <summary>True when the selected language was derived from the Windows display language because no language was named.</summary>
    bool FollowsWindows { get; }

    /// <summary>
    /// The built-in language under the texts in force: the built-in language of the custom language file's
    /// culture (or of its parent culture) when a file is in use and its language is built in, otherwise the
    /// selected language (<see cref="LanguageName"/>).
    /// </summary>
    LanguagePack BaseLanguage { get; }

    /// <summary>The texts of the custom language file in use; <see langword="null"/> when none is in use.</summary>
    LanguagePack? CustomLanguage { get; }

    /// <summary>
    /// The culture the texts are written in and values are formatted for: the culture of the custom language
    /// file while one is in use, otherwise the culture of the selected language. Read-only.
    /// </summary>
    CultureInfo Culture { get; }

    /// <summary>True when <see cref="Culture"/> is written from right to left; a user interface mirrors its layout.</summary>
    bool IsRightToLeft { get; }

    /// <summary>The path of the custom language file last loaded or tried; <see langword="null"/> when no file is configured here.</summary>
    string? CustomLanguageFilePath { get; }

    /// <summary>
    /// The outcome of the last read of the custom language file, with its problems; <see langword="null"/>
    /// when no file was read since the last <see cref="ClearCustomLanguage"/>.
    /// </summary>
    LanguageFileReadResult? CustomLanguageFileResult { get; }

    /// <summary>The text of a key in the language in force.</summary>
    /// <param name="key">A string key of the contracts (<see cref="Drivio.Core.Localization.StringKeyCatalog"/>) or of the user interface (<see cref="UiStringKeys"/>); compared ordinally.</param>
    /// <returns>The text with its placeholders as written; <c>!key!</c> when no language has a text for the key.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    string this[string key] { get; }

    /// <summary>Looks up the text of a key in the language in force, with the same fallback as the indexer.</summary>
    /// <param name="key">The string key; compared ordinally.</param>
    /// <param name="text">The text, when some language has one for the key.</param>
    /// <returns><see langword="false"/> when no language has a text for the key.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    bool TryGetText(string key, [MaybeNullWhen(false)] out string text);

    /// <summary>The text of a key with its numbered placeholders filled from values, by position.</summary>
    /// <param name="key">The string key.</param>
    /// <param name="arguments">The values: <c>{0}</c> is the first. A value that is <see cref="IFormattable"/> is formatted for <see cref="Culture"/>; a string is inserted as it is, or read as an invariant number when its placeholder has a format string; <see langword="null"/> inserts nothing.</param>
    /// <returns>The filled text; <c>!key!</c> for a key no language has.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> or <paramref name="arguments"/> is <see langword="null"/>.</exception>
    string Format(string key, params object?[] arguments);

    /// <summary>The text of a key with its numbered placeholders filled from a list of values, by position (as contracts pass them, for example <c>EngineError.Arguments</c>).</summary>
    /// <param name="key">The string key.</param>
    /// <param name="arguments">The values, as for <see cref="Format(string, object[])"/>.</param>
    /// <returns>The filled text; <c>!key!</c> for a key no language has.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> or <paramref name="arguments"/> is <see langword="null"/>.</exception>
    string Format(string key, IReadOnlyList<object?> arguments);

    /// <summary>
    /// The text of a key with its placeholders filled from named values, as notifications and notices pass
    /// them. A numbered placeholder <c>{n}</c> takes the value whose name is the n-th argument name of the
    /// key (<see cref="TextKeys.GetArguments"/>), or else the value named by the number itself
    /// (<c>"0"</c>, <c>"1"</c>, as <c>EngineNotice.FromError</c> passes them); a named placeholder
    /// <c>{name}</c> takes the value of that name.
    /// </summary>
    /// <param name="key">The string key.</param>
    /// <param name="arguments">The values by name; invariant text. A value whose name is <c>bytes</c> or ends in <c>.bytes</c> and that is a whole number is shown as a size in <see cref="UiStringKeys.Unit"/> units.</param>
    /// <returns>The filled text; <c>!key!</c> for a key no language has.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> or <paramref name="arguments"/> is <see langword="null"/>.</exception>
    string Format(string key, IReadOnlyDictionary<string, string> arguments);

    /// <summary>Selects the built-in language the texts are shown in, at once.</summary>
    /// <param name="cultureName">
    /// The culture name of a language, or <see langword="null"/> (or blank) to follow the Windows display
    /// language. Resolved as <see cref="LanguageSettings.Resolve"/> does: the name, its parent culture, the
    /// Windows language, its parent, otherwise English.
    /// </param>
    /// <returns>The culture name of the language now selected.</returns>
    string SelectLanguage(string? cultureName);

    /// <summary>
    /// Reads a custom language file and, when it can be used, shows its texts on top of the built-in ones.
    /// A file that cannot be used leaves no custom language in force; the path is remembered for
    /// <see cref="ReloadCustomLanguageFileAsync"/> either way.
    /// </summary>
    /// <param name="path">The path of the file.</param>
    /// <param name="cancellationToken">Cancels the read; nothing changes when it is cancelled.</param>
    /// <returns>The outcome with every problem found (see <see cref="LanguageFileReader"/>). Problems never throw.</returns>
    /// <exception cref="ArgumentException"><paramref name="path"/> is <see langword="null"/> or empty.</exception>
    /// <exception cref="OperationCanceledException">The read was cancelled.</exception>
    ValueTask<LanguageFileReadResult> LoadCustomLanguageFileAsync(string path, CancellationToken cancellationToken);

    /// <summary>Reads the custom language file of <see cref="CustomLanguageFilePath"/> again, after it was edited, as <see cref="LoadCustomLanguageFileAsync"/> does.</summary>
    /// <param name="cancellationToken">Cancels the read; nothing changes when it is cancelled.</param>
    /// <returns>The outcome; <see langword="null"/> when no file is configured.</returns>
    /// <exception cref="OperationCanceledException">The read was cancelled.</exception>
    ValueTask<LanguageFileReadResult?> ReloadCustomLanguageFileAsync(CancellationToken cancellationToken);

    /// <summary>Uses texts that were read elsewhere (for example by the engine) as the custom language, or stops using one.</summary>
    /// <param name="pack">The texts; <see langword="null"/> to stop using a custom language.</param>
    void UseCustomLanguage(LanguagePack? pack);

    /// <summary>Stops using the custom language file and forgets its path and outcome. A read still running is dropped when it ends.</summary>
    void ClearCustomLanguage();

    /// <summary>
    /// Applies what the engine announced for every client: selects <see cref="PresentationSettings.Language"/>,
    /// and loads the language file when <see cref="PresentationSettings.LanguageFile"/> is
    /// <see cref="LanguageFileState.Loaded"/> and its path or <see cref="PresentationSettings.LanguageFileRevision"/>
    /// differs from what was applied last; drops the custom language otherwise.
    /// </summary>
    /// <param name="presentation">The presentation in force.</param>
    /// <param name="cancellationToken">Cancels a read of the language file.</param>
    /// <returns>The outcome of reading the language file when one was read; otherwise <see langword="null"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="presentation"/> is <see langword="null"/>.</exception>
    /// <exception cref="OperationCanceledException">The read was cancelled.</exception>
    ValueTask<LanguageFileReadResult?> ApplyAsync(PresentationSettings presentation, CancellationToken cancellationToken);

    /// <summary>Raised after the texts in force changed: another language, a custom language loaded, reloaded or dropped.</summary>
    event EventHandler<LocalizerChangedEventArgs>? Changed;
}

/// <summary>What changed in the texts of an <see cref="ILocalizer"/>.</summary>
public sealed class LocalizerChangedEventArgs : EventArgs
{
    /// <summary>Creates the event data.</summary>
    /// <param name="previousCulture">The culture before the change.</param>
    /// <param name="culture">The culture after the change.</param>
    /// <param name="languageChanged">True when another built-in language was selected.</param>
    /// <param name="customLanguageChanged">True when the custom language was loaded, reloaded, replaced or dropped.</param>
    public LocalizerChangedEventArgs(CultureInfo previousCulture, CultureInfo culture, bool languageChanged, bool customLanguageChanged)
    {
        ArgumentNullException.ThrowIfNull(previousCulture);
        ArgumentNullException.ThrowIfNull(culture);
        PreviousCulture = previousCulture;
        Culture = culture;
        LanguageChanged = languageChanged;
        CustomLanguageChanged = customLanguageChanged;
    }

    /// <summary>The culture before the change (<see cref="ILocalizer.Culture"/>).</summary>
    public CultureInfo PreviousCulture { get; }

    /// <summary>The culture after the change.</summary>
    public CultureInfo Culture { get; }

    /// <summary>True when another built-in language was selected.</summary>
    public bool LanguageChanged { get; }

    /// <summary>True when the custom language was loaded, reloaded, replaced or dropped.</summary>
    public bool CustomLanguageChanged { get; }

    /// <summary>True when the reading direction changed with the culture.</summary>
    public bool DirectionChanged => PreviousCulture.TextInfo.IsRightToLeft != Culture.TextInfo.IsRightToLeft;
}
