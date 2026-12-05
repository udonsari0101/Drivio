using System.Collections.Frozen;
using System.Globalization;
using System.IO.Compression;
using System.Collections.Concurrent;
using Drivio.Core.Engine;
using Drivio.Core.Settings;

namespace Drivio.Localization;

/// <summary>
/// The languages built into the product: one embedded language file per culture under <c>Resources</c>
/// in the format of a custom language file
/// (<see cref="LanguageFileReader"/>, <c>docs/custom-language-files.md</c>).
/// </summary>
/// <remarks>The archive index supplies language names and display order without loading their texts.
/// Each pack is decompressed once, on first use. Custom-file placeholder validation inspects all packs on demand.</remarks>
public static class BuiltInLanguages
{
    /// <summary>The historical manifest-resource prefix used before languages were archived.</summary>
    public const string ResourcePrefix = "Drivio.Localization.Resources.";

    /// <summary>The extension of the embedded language files.</summary>
    public const string ResourceExtension = ".json";

    private static readonly Lazy<FrozenDictionary<string, int>> PlaceholderCounts = new(BuildPlaceholderCounts);
    private static readonly ConcurrentQueue<string> Problems = new();
    private static readonly Lazy<Data> Loaded = new(Load, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>The built-in languages in display order. Never empty.</summary>
    public static IReadOnlyList<LanguagePack> All => Loaded.Value.Packs;

    /// <summary>The culture names of <see cref="All"/>, in the same order.</summary>
    public static IReadOnlyList<string> CultureNames => Loaded.Value.CultureNames;

    /// <summary>The built-in languages as the engine surface lists them, in display order.</summary>
    public static IReadOnlyList<LanguageInfo> Languages => Loaded.Value.Languages;

    /// <summary>The language of last resort: <see cref="LanguageSettings.FallbackLanguage"/>.</summary>
    public static LanguagePack Fallback => Loaded.Value.Fallback;

    /// <summary>One English line per embedded file that could not be used. Empty for a sound build.</summary>
    public static IReadOnlyList<string> LoadProblems
    {
        get
        {
            foreach (LanguagePack pack in All) _ = pack.Count;
            return Problems.ToArray();
        }
    }

    /// <summary>Finds the built-in language of a culture.</summary>
    /// <param name="cultureName">A culture name (<c>ko</c>, <c>ko-KR</c>); compared ignoring case. A name that is not built in is looked up by its parent cultures (<c>ko</c> for <c>ko-KR</c>).</param>
    /// <returns>The language, or <see langword="null"/> when neither the culture nor a parent is built in.</returns>
    public static LanguagePack? Find(string? cultureName)
    {
        Data data = Loaded.Value;
        return LanguageSettings.FindAvailableLanguage(cultureName, data.CultureNames) is { } name
            ? data.ByName[name] : null;
    }

    /// <summary>
    /// The number of values the built-in text of a key takes: one more than the highest numbered placeholder
    /// any built-in language uses for the key. Used to check the placeholders of a custom language file.
    /// </summary>
    /// <param name="key">The string key.</param>
    /// <returns>The count; 0 for a text without numbered placeholders and for an unknown key.</returns>
    internal static int GetPlaceholderCount(string key) =>
        PlaceholderCounts.Value.TryGetValue(key, out int count) ? count : 0;

    private static Data Load()
    {
        var packs = new Dictionary<string, LanguagePack>(StringComparer.OrdinalIgnoreCase);
        using (var archive = OpenArchive())
        using (var index = new StreamReader(archive.GetEntry("index.tsv")!.Open()))
        {
            while (index.ReadLine() is { } line)
            {
                var fields = line.Split('\t');
                string culture = fields[0];
                packs.Add(culture, new LanguagePack(CultureInfo.GetCultureInfo(culture), fields[1], () => ReadStrings(culture)));
            }
        }

        if (!packs.ContainsKey(LanguageSettings.FallbackLanguage))
        {
            Problems.Enqueue($"The built-in language '{LanguageSettings.FallbackLanguage}' is missing; every text renders as its key.");
            packs[LanguageSettings.FallbackLanguage] = new LanguagePack(
                CultureInfo.GetCultureInfo(LanguageSettings.FallbackLanguage), null, []);
        }

        // Display order: the contract's list first, in its order, then any further language by culture name.
        var ordered = new List<LanguagePack>(packs.Count);
        foreach (string name in LanguageSettings.BuiltInLanguages)
        {
            if (packs.TryGetValue(name, out LanguagePack? pack))
            {
                ordered.Add(pack);
            }
        }

        ordered.AddRange(packs.Values
            .Where(pack => !ordered.Contains(pack))
            .OrderBy(pack => pack.CultureName, StringComparer.Ordinal));

        return new Data(
            ordered.AsReadOnly(),
            ordered.Select(pack => pack.CultureName).ToArray().AsReadOnly(),
            ordered.Select(pack => pack.ToLanguageInfo()).ToArray().AsReadOnly(),
            packs[LanguageSettings.FallbackLanguage],
            ordered.ToFrozenDictionary(pack => pack.CultureName, StringComparer.OrdinalIgnoreCase));
    }

    private static FrozenDictionary<string, int> BuildPlaceholderCounts()
    {
        var placeholderCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (LanguagePack pack in All)
        {
            foreach ((string key, string text) in pack.Strings)
            {
                IReadOnlyList<int> indexes = TextTemplate.Analyze(text).Indexes;
                int count = indexes.Count == 0 ? 0 : indexes[^1] + 1;
                if (count > 0 && (!placeholderCounts.TryGetValue(key, out int known) || count > known))
                {
                    placeholderCounts[key] = count;
                }
            }
        }

        return placeholderCounts.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static ZipArchive OpenArchive() => new(typeof(BuiltInLanguages).Assembly
        .GetManifestResourceStream("Drivio.Localization.Languages.zip")!, ZipArchiveMode.Read);

    private static IReadOnlyDictionary<string, string> ReadStrings(string fileCulture)
    {
        string resource = fileCulture + ResourceExtension;
        using var archive = OpenArchive();
        using var stream = archive.GetEntry(resource)!.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        byte[] content = buffer.ToArray();

        LanguageFileReadResult result = LanguageFileReader.Parse(content, builtIn: true);
        if (result.Pack is null)
        {
            Problems.Enqueue($"The language resource '{resource}' cannot be used: {result.Detail}");
            return FrozenDictionary<string, string>.Empty;
        }

        if (!string.Equals(result.Pack.CultureName, fileCulture, StringComparison.OrdinalIgnoreCase))
        {
            Problems.Enqueue(
                $"The language resource '{resource}' declares the culture '{result.Pack.CultureName}', which differs from its file name; it is ignored.");
            return FrozenDictionary<string, string>.Empty;
        }

        foreach (LanguageFileProblem problem in result.Problems)
        {
            Problems.Enqueue($"The language resource '{resource}': {problem.Detail}");
        }

        return result.Pack.Strings;
    }

    private sealed record Data(
        IReadOnlyList<LanguagePack> Packs,
        IReadOnlyList<string> CultureNames,
        IReadOnlyList<LanguageInfo> Languages,
        LanguagePack Fallback,
        FrozenDictionary<string, LanguagePack> ByName);
}
