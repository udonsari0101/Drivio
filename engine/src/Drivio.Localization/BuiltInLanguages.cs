using System.Collections.Frozen;
using System.Globalization;
using System.Reflection;
using Drivio.Core.Engine;
using Drivio.Core.Settings;

namespace Drivio.Localization;

/// <summary>
/// The languages built into the product: one embedded language file per culture under <c>Resources</c>
/// in the format of a custom language file
/// (<see cref="LanguageFileReader"/>, <c>docs/custom-language-files.md</c>).
/// </summary>
/// <remarks>
/// <para><b>Adding a language</b> is one new file, <c>Resources/&lt;culture&gt;.json</c>: the project embeds
/// every file of the folder and this class finds it by its resource name. The display name comes from the
/// file. The languages of <see cref="LanguageSettings.BuiltInLanguages"/> come first, in that order; further
/// files follow in ordinal order of their culture names. (The contract list is what the engine accepts as a
/// selection; a test keeps the two in step.)</para>
/// <para><b>Robustness.</b> A resource that cannot be read is left out and named in <see cref="LoadProblems"/>;
/// the product still starts. When even English is missing, an empty English pack stands in, so that every
/// text renders as <c>!key!</c> instead of failing.</para>
/// <para>Loaded on first use; immutable and thread-safe.</para>
/// </remarks>
public static class BuiltInLanguages
{
    /// <summary>The prefix of the resource names of the embedded language files; the culture name and <c>.json</c> follow.</summary>
    public const string ResourcePrefix = "Drivio.Localization.Resources.";

    /// <summary>The extension of the embedded language files.</summary>
    public const string ResourceExtension = ".json";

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
    public static IReadOnlyList<string> LoadProblems => Loaded.Value.Problems;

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
        Loaded.Value.PlaceholderCounts.TryGetValue(key, out int count) ? count : 0;

    private static Data Load()
    {
        Assembly assembly = typeof(BuiltInLanguages).Assembly;
        var problems = new List<string>();
        var packs = new Dictionary<string, LanguagePack>(StringComparer.OrdinalIgnoreCase);

        foreach (string resource in assembly.GetManifestResourceNames().Order(StringComparer.Ordinal))
        {
            if (!resource.StartsWith(ResourcePrefix, StringComparison.Ordinal)
                || !resource.EndsWith(ResourceExtension, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string fileCulture = resource[ResourcePrefix.Length..^ResourceExtension.Length];
            LanguagePack? pack = ReadResource(assembly, resource, fileCulture, problems);
            if (pack is not null && !packs.TryAdd(pack.CultureName, pack))
            {
                problems.Add($"The language resource '{resource}' repeats the culture '{pack.CultureName}'; it is ignored.");
            }
        }

        if (!packs.ContainsKey(LanguageSettings.FallbackLanguage))
        {
            problems.Add($"The built-in language '{LanguageSettings.FallbackLanguage}' is missing; every text renders as its key.");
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

        var placeholderCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (LanguagePack pack in ordered)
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

        return new Data(
            ordered.AsReadOnly(),
            ordered.Select(pack => pack.CultureName).ToArray().AsReadOnly(),
            ordered.Select(pack => pack.ToLanguageInfo()).ToArray().AsReadOnly(),
            packs[LanguageSettings.FallbackLanguage],
            ordered.ToFrozenDictionary(pack => pack.CultureName, StringComparer.OrdinalIgnoreCase),
            placeholderCounts.ToFrozenDictionary(StringComparer.Ordinal),
            problems.AsReadOnly());
    }

    private static LanguagePack? ReadResource(Assembly assembly, string resource, string fileCulture, List<string> problems)
    {
        using Stream? stream = assembly.GetManifestResourceStream(resource);
        if (stream is null)
        {
            problems.Add($"The language resource '{resource}' cannot be opened.");
            return null;
        }

        byte[] content;
        using (var buffer = new MemoryStream())
        {
            stream.CopyTo(buffer);
            content = buffer.ToArray();
        }

        LanguageFileReadResult result = LanguageFileReader.Parse(content, builtIn: true);
        if (result.Pack is null)
        {
            problems.Add($"The language resource '{resource}' cannot be used: {result.Detail}");
            return null;
        }

        if (!string.Equals(result.Pack.CultureName, fileCulture, StringComparison.OrdinalIgnoreCase))
        {
            problems.Add(
                $"The language resource '{resource}' declares the culture '{result.Pack.CultureName}', which differs from its file name; it is ignored.");
            return null;
        }

        foreach (LanguageFileProblem problem in result.Problems)
        {
            problems.Add($"The language resource '{resource}': {problem.Detail}");
        }

        return result.Pack;
    }

    private sealed record Data(
        IReadOnlyList<LanguagePack> Packs,
        IReadOnlyList<string> CultureNames,
        IReadOnlyList<LanguageInfo> Languages,
        LanguagePack Fallback,
        FrozenDictionary<string, LanguagePack> ByName,
        FrozenDictionary<string, int> PlaceholderCounts,
        IReadOnlyList<string> Problems);
}
