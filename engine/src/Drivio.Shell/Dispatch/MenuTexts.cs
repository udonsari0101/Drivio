using Drivio.Core.Engine;
using Drivio.Localization;

namespace Drivio.Shell.Dispatch;

/// <summary>
/// Writes the captions of menu entries in the caller's language, for the file-manager integration, which has
/// no resources of the product: an entry that carries only a string key gets its text.
/// </summary>
internal static class MenuTexts
{
    /// <summary>Fills <see cref="ItemMenuEntry.Title"/> of every entry (and sub-entry) that has a key but no text.</summary>
    /// <param name="entries">The entries.</param>
    /// <param name="language">The culture name of the language; <see langword="null"/> or unknown for the fallback language.</param>
    /// <returns>The entries with captions.</returns>
    public static IReadOnlyList<ItemMenuEntry> Localise(IReadOnlyList<ItemMenuEntry> entries, string? language)
    {
        LanguagePack pack = BuiltInLanguages.Find(language) ?? BuiltInLanguages.Fallback;
        LanguagePack fallback = BuiltInLanguages.Fallback;
        return Localise(entries, pack, fallback);
    }

    /// <summary>The text of a key in a language, with the fallback language behind it.</summary>
    /// <param name="key">The key.</param>
    /// <param name="language">The culture name; <see langword="null"/> for the fallback language.</param>
    /// <returns>The text, or <see langword="null"/> when neither language has the key.</returns>
    public static string? Lookup(string key, string? language)
    {
        LanguagePack pack = BuiltInLanguages.Find(language) ?? BuiltInLanguages.Fallback;
        if (pack.TryGetText(key, out string? text))
        {
            return text;
        }

        return BuiltInLanguages.Fallback.TryGetText(key, out string? fallbackText) ? fallbackText : null;
    }

    private static IReadOnlyList<ItemMenuEntry> Localise(IReadOnlyList<ItemMenuEntry> entries, LanguagePack pack, LanguagePack fallback)
    {
        if (entries.Count == 0)
        {
            return entries;
        }

        var result = new ItemMenuEntry[entries.Count];
        for (int index = 0; index < entries.Count; index++)
        {
            ItemMenuEntry entry = entries[index];
            string? title = entry.Title;
            if (title is null && entry.TitleKey is { } key)
            {
                title = pack.TryGetText(key, out string? text) ? text
                    : fallback.TryGetText(key, out string? fallbackText) ? fallbackText
                    : null;
            }

            result[index] = entry with
            {
                Title = title,
                Children = Localise(entry.Children, pack, fallback),
            };
        }

        return result;
    }
}
