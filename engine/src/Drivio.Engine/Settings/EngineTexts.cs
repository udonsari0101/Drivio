using Drivio.Core.Engine;
using Drivio.Localization;

namespace Drivio.Engine.Settings;

/// <summary>
/// The few texts the engine shows itself, outside every client: the page the browser shows after a sign-in
/// and the reason Windows shows while the engine holds the end of the session. Looked up in the built-in
/// language of the presentation in force (<see cref="PresentationSettings.Language"/>), then in English.
/// </summary>
/// <remarks>Thread-safe; the language is read at every look-up, so that a language change applies at once.</remarks>
internal sealed class EngineTexts
{
    private readonly Func<string?> _language;

    /// <summary>Creates the look-up.</summary>
    /// <param name="language">Supplies the culture name of the language in force; <see langword="null"/> from it means English.</param>
    public EngineTexts(Func<string?> language)
    {
        ArgumentNullException.ThrowIfNull(language);
        _language = language;
    }

    /// <summary>A look-up that always answers in English (tests, a composition without settings).</summary>
    public static EngineTexts English { get; } = new(static () => null);

    /// <summary>Looks a string key up.</summary>
    /// <param name="key">The key.</param>
    /// <returns>The text; <see langword="null"/> when no built-in language has it.</returns>
    public string? Find(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        string? language = null;
        try
        {
            language = _language();
        }
        catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException)
        {
            // The settings are being released (shutdown); English serves.
        }

        if (BuiltInLanguages.Find(language) is { } pack && pack.TryGetText(key, out string? text))
        {
            return text;
        }

        return BuiltInLanguages.Fallback.TryGetText(key, out string? english) ? english : null;
    }

    /// <summary>Looks a string key up, with a text for the case that no language has it.</summary>
    /// <param name="key">The key.</param>
    /// <param name="fallback">The text when the key is missing.</param>
    /// <returns>The text.</returns>
    public string Get(string key, string fallback) => Find(key) ?? fallback;
}
