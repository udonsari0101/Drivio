using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Drivio.Core.Engine;

namespace Drivio.Localization;

/// <summary>
/// The texts of one language: a culture, the name to show for it, and a map from string key to text. A
/// built-in language and a custom language file are both a pack. Immutable and thread-safe.
/// </summary>
public sealed class LanguagePack
{
    private readonly IReadOnlyDictionary<string, string>? _strings;
    private readonly Lazy<IReadOnlyDictionary<string, string>>? _deferred;

    internal LanguagePack(CultureInfo culture, string displayName, Func<IReadOnlyDictionary<string, string>> load)
    {
        Culture = CultureInfo.ReadOnly(culture);
        DisplayName = displayName;
        _deferred = new(load);
    }

    /// <summary>Creates a pack.</summary>
    /// <param name="culture">The culture the texts are written in; not the invariant culture.</param>
    /// <param name="displayName">The name to show for the language, in that language; <see langword="null"/> or blank for the culture's own native name.</param>
    /// <param name="strings">The texts by key. Copied; keys are compared ordinally; a key given twice keeps its last text, as in a language file.</param>
    /// <exception cref="ArgumentException">The culture is the invariant culture, or a key or a text is <see langword="null"/>.</exception>
    public LanguagePack(CultureInfo culture, string? displayName, IEnumerable<KeyValuePair<string, string>> strings)
    {
        ArgumentNullException.ThrowIfNull(culture);
        ArgumentNullException.ThrowIfNull(strings);
        if (culture.Name.Length == 0)
        {
            throw new ArgumentException("A language pack needs a culture other than the invariant one.", nameof(culture));
        }

        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach ((string key, string text) in strings)
        {
            if (key is null || text is null)
            {
                throw new ArgumentException("A language pack cannot hold a null key or a null text.", nameof(strings));
            }

            texts[key] = text;
        }

        Culture = CultureInfo.ReadOnly(culture);
        DisplayName = string.IsNullOrWhiteSpace(displayName) ? culture.NativeName : displayName.Trim();
        _strings = texts.ToFrozenDictionary(StringComparer.Ordinal);
    }

    /// <summary>The culture the texts are written in; read-only.</summary>
    public CultureInfo Culture { get; }

    /// <summary>The name of <see cref="Culture"/>, for example <c>en</c> or <c>ko</c>.</summary>
    public string CultureName => Culture.Name;

    /// <summary>The name to show for the language, in that language (<c>English</c>, <c>한국어</c>).</summary>
    public string DisplayName { get; }

    /// <summary>True when the language is written from right to left.</summary>
    public bool IsRightToLeft => Culture.TextInfo.IsRightToLeft;

    /// <summary>The texts by key.</summary>
    public IReadOnlyDictionary<string, string> Strings => _strings ?? _deferred!.Value;

    /// <summary>The number of texts.</summary>
    public int Count => Strings.Count;

    /// <summary>Looks a text up.</summary>
    /// <param name="key">The string key; compared ordinally.</param>
    /// <param name="text">The text, when the pack has one for the key.</param>
    /// <returns><see langword="true"/> when the pack has a text for the key.</returns>
    public bool TryGetText(string key, [MaybeNullWhen(false)] out string text)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Strings.TryGetValue(key, out text);
    }

    /// <summary>Describes the language as the engine surface lists languages.</summary>
    /// <returns>Culture name, native name (<see cref="DisplayName"/>), English name and direction.</returns>
    public LanguageInfo ToLanguageInfo() => new(CultureName, DisplayName, Culture.EnglishName, IsRightToLeft);

    /// <inheritdoc/>
    public override string ToString() => $"{CultureName} ({DisplayName}, {Count} texts)";
}
