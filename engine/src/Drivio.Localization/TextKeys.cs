using System.Collections.Frozen;
using Drivio.Core.Localization;

namespace Drivio.Localization;

/// <summary>
/// Every string key the product has a text for: the keys of the contracts (<see cref="StringKeyCatalog"/>)
/// and the keys of the user interface (<see cref="UiStringKeys"/>). It is the list a resource file of a
/// language is written from and checked against, and the list of keys a custom language file may use.
/// </summary>
/// <remarks>Pure, immutable, thread-safe; built on first use.</remarks>
public static class TextKeys
{
    private static readonly Lazy<KeyData> Data = new(Build);

    /// <summary>Every key, distinct, in ordinal order: the contract keys and the <c>ui.</c> keys.</summary>
    public static IReadOnlyList<string> All => Data.Value.Keys;

    /// <summary>One entry per key of <see cref="All"/>, in the same order, with area, context, description and argument names.</summary>
    public static IReadOnlyList<StringKeyInfo> Entries => Data.Value.Entries;

    /// <summary>Tells whether the product has a text with this key.</summary>
    /// <param name="key">The key; compared ordinally. <see langword="null"/> gives <see langword="false"/>.</param>
    /// <returns><see langword="true"/> for a key of <see cref="All"/>.</returns>
    public static bool Contains(string? key) => key is not null && Data.Value.ByKey.ContainsKey(key);

    /// <summary>Finds what is known about a key.</summary>
    /// <param name="key">The key; compared ordinally.</param>
    /// <returns>The entry, or <see langword="null"/> for a key the product does not know.</returns>
    public static StringKeyInfo? Find(string? key) =>
        key is not null && Data.Value.ByKey.TryGetValue(key, out StringKeyInfo? info) ? info : null;

    /// <summary>
    /// The names of the values the text of a key can insert, in the order of the numbered placeholders:
    /// <c>{0}</c> stands for the first name. For the texts of notifications and notices the names are the
    /// keys under which the contracts pass the values, so that a text can be filled from such a dictionary
    /// (<see cref="ILocalizer.Format(string, IReadOnlyDictionary{string, string})"/>).
    /// </summary>
    /// <param name="key">The key; compared ordinally.</param>
    /// <returns>The names; empty for a text without placeholders and for an unknown key. Never <see langword="null"/>.</returns>
    public static IReadOnlyList<string> GetArguments(string? key) => Find(key)?.Arguments ?? [];

    private static KeyData Build()
    {
        var entries = new List<StringKeyInfo>(StringKeyCatalog.Entries.Count + UiStringKeys.Entries.Count);
        entries.AddRange(StringKeyCatalog.Entries);

        // A key of both lists would be a defect that UiStringKeys.Verify reports; the contract's entry wins.
        var known = new HashSet<string>(StringKeyCatalog.All, StringComparer.Ordinal);
        entries.AddRange(UiStringKeys.Entries.Where(entry => known.Add(entry.Key)));
        entries.Sort((left, right) => string.CompareOrdinal(left.Key, right.Key));

        return new KeyData(
            Array.AsReadOnly(entries.Select(entry => entry.Key).ToArray()),
            entries.AsReadOnly(),
            entries.ToFrozenDictionary(entry => entry.Key, StringComparer.Ordinal));
    }

    private sealed record KeyData(
        IReadOnlyList<string> Keys,
        IReadOnlyList<StringKeyInfo> Entries,
        FrozenDictionary<string, StringKeyInfo> ByKey);
}
