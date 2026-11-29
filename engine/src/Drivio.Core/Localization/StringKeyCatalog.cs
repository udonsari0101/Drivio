using System.Collections.Frozen;
using Drivio.Core.Capabilities;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Hosting;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Core.Storage;
using Drivio.Core.Transfer;

namespace Drivio.Core.Localization;

/// <summary>What a translator needs to know about one string key.</summary>
public sealed record StringKeyInfo
{
    /// <summary>The key: dot-separated lower-case words of letters and digits.</summary>
    public required string Key { get; init; }

    /// <summary>The name of the contract area whose key list declares the key (the first one, when several lists contain it); one of <see cref="StringKeyCatalog.Areas"/>.</summary>
    public required string Area { get; init; }

    /// <summary>
    /// Where the text is shown: a short English sentence shared by the keys of one group (a dialog, a
    /// section of a page, a kind of message). Empty when the catalogue has no description row for the key
    /// (see <see cref="StringKeyCatalog.Verify"/>). Not user-interface text.
    /// </summary>
    public string Context { get; init; } = string.Empty;

    /// <summary>What the text is or says, in neutral English. Empty when the catalogue has no description row for the key. Not user-interface text.</summary>
    public string Description { get; init; } = string.Empty;

    /// <summary>
    /// The names of the values the text can insert; empty for a text without placeholders. Never
    /// <see langword="null"/>. For the texts of notifications and notices the names are the keys under
    /// which the contract passes the values (a text refers to a value by that name). For every other text
    /// the contract passes the values by position, in this order, and the names only describe them.
    /// </summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];
}

/// <summary>The keys one contract area declares.</summary>
/// <param name="Name">The area's name: lower case, the name of the contract folder.</param>
/// <param name="Keys">Every key of the area's own list, in that list's order. A key that an earlier area also declares is repeated here.</param>
public sealed record StringKeyArea(string Name, IReadOnlyList<string> Keys);

/// <summary>
/// The catalogue of every string key any contract of the product can produce: the union of the key lists
/// of all contract areas, with a description of each key for translators. It is the one list a resource
/// file is written from and checked against.
/// </summary>
/// <remarks>
/// <para><b>Keys, not text.</b> Contracts never carry user-interface text. They carry keys, and the user
/// interface owns the texts of every language. This class holds no text of any language either: its
/// descriptions are notes for the people who write those texts.</para>
/// <para><b>Sources.</b> The areas, in the order they are merged: storage (failures of a storage),
/// providers (the catalogue's forms, prompts and commands), file system (notifications, their actions,
/// mount failures, statuses, behaviour rules), drives (the drive form, row and states, engine failures),
/// settings, capabilities, security (lock and secret store), transfer (export and import), engine (engine
/// states, saving, interactions, notices, item menus, channel failures) and hosting (command line, second
/// launch). Each area keeps its own complete list (<c>...StringKeys.All</c>); this class only merges them.</para>
/// <para><b>Keeping it complete.</b> A key that a contract can produce and that is missing here would be a
/// text that is never translated. Whoever adds a key adds it to its area's list and adds its row to the
/// description table; <see cref="Verify"/> names every key without a row, every row without a key, and
/// every malformed key. A contract test asserts that it returns nothing.</para>
/// <para><b>Custom language files</b> use exactly these keys (see <c>LanguageSettings.CustomLanguageFile</c>).</para>
/// <para>Pure, immutable, thread-safe; built on first use.</para>
/// </remarks>
public static partial class StringKeyCatalog
{
    private static readonly Lazy<CatalogData> Data = new(Build);

    /// <summary>The contract areas with their keys, in merge order.</summary>
    public static IReadOnlyList<StringKeyArea> Areas => Data.Value.Areas;

    /// <summary>Every string key any contract can produce: distinct, in ordinal order.</summary>
    public static IReadOnlyList<string> All => Data.Value.Keys;

    /// <summary>One entry per key of <see cref="All"/>, in the same order, with its area, context, description and argument names.</summary>
    public static IReadOnlyList<StringKeyInfo> Entries => Data.Value.Entries;

    /// <summary>Tells whether a key is part of the catalogue.</summary>
    /// <param name="key">The key; compared ordinally. <see langword="null"/> gives <see langword="false"/>.</param>
    /// <returns><see langword="true"/> when <see cref="All"/> contains the key.</returns>
    public static bool Contains(string? key) => key is not null && Data.Value.ByKey.ContainsKey(key);

    /// <summary>Finds the entry of a key.</summary>
    /// <param name="key">The key; compared ordinally.</param>
    /// <returns>The entry, or <see langword="null"/> when the catalogue has no such key.</returns>
    public static StringKeyInfo? Find(string? key) =>
        key is not null && Data.Value.ByKey.TryGetValue(key, out StringKeyInfo? info) ? info : null;

    /// <summary>Tells whether a text has the form of a string key: at least two words of lower-case ASCII letters and digits, separated by single full stops.</summary>
    /// <param name="key">The text to test.</param>
    /// <returns><see langword="true"/> for a well-formed key.</returns>
    public static bool IsWellFormed(string? key)
    {
        if (string.IsNullOrEmpty(key) || key[0] == '.' || key[^1] == '.')
        {
            return false;
        }

        bool hasSeparator = false;
        char previous = '\0';
        foreach (char c in key)
        {
            if (c == '.')
            {
                if (previous == '.')
                {
                    return false;
                }

                hasSeparator = true;
            }
            else if (!char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c))
            {
                return false;
            }

            previous = c;
        }

        return hasSeparator;
    }

    /// <summary>Checks the catalogue against its own rules. Pure; intended for a contract test and for the tool that writes resource files.</summary>
    /// <returns>
    /// One English line per problem; empty when the catalogue is consistent: every key is well-formed
    /// (<see cref="IsWellFormed"/>), every key has a description row with a context and a description, and
    /// every description row belongs to a key. Never <see langword="null"/>.
    /// </returns>
    public static IReadOnlyList<string> Verify()
    {
        CatalogData data = Data.Value;
        var problems = new List<string>();

        foreach (StringKeyInfo entry in data.Entries)
        {
            if (!IsWellFormed(entry.Key))
            {
                problems.Add($"The key '{entry.Key}' ({entry.Area}) is not dot-separated lower-case words.");
            }

            if (entry.Description.Length == 0 || entry.Context.Length == 0)
            {
                problems.Add($"The key '{entry.Key}' ({entry.Area}) has no description row.");
            }
        }

        foreach (string key in data.OrphanRows)
        {
            problems.Add($"The description row '{key}' belongs to no key.");
        }

        foreach (string key in data.DuplicateRows)
        {
            problems.Add($"The key '{key}' has more than one description row.");
        }

        return problems.AsReadOnly();
    }

    private static CatalogData Build()
    {
        StringKeyArea[] areas =
        [
            new("storage", StorageStringKeys.All),
            new("providers", ProviderStringKeys.All),
            new("filesystem", FileSystemStringKeys.All),
            new("drives", DriveStringKeys.All),
            new("settings", SettingsStringKeys.All),
            new("capabilities", CapabilityStringKeys.All),
            new("security", SecurityStringKeys.All),
            new("transfer", TransferStringKeys.All),
            new("engine", EngineStringKeys.All),
            new("hosting", HostingStringKeys.All),
        ];

        var rows = new Dictionary<string, (string Context, string Description, string[] Arguments)>(StringComparer.Ordinal);
        var duplicateRows = new List<string>();
        foreach ((string key, string context, string description, string[] arguments) in DescriptionTable())
        {
            if (!rows.TryAdd(key, (context, description, arguments)))
            {
                duplicateRows.Add(key);
            }
        }

        // The placeholders of notification texts are declared with the notification kinds, not in the table.
        var notificationArguments = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (EngineNotificationKind kind in Enum.GetValues<EngineNotificationKind>())
        {
            notificationArguments[EngineNotification.GetMessageKey(kind)] = FileSystemStringKeys.GetNotificationArguments(kind);
        }

        var areaOfKey = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (StringKeyArea area in areas)
        {
            foreach (string key in area.Keys)
            {
                areaOfKey.TryAdd(key, area.Name);
            }
        }

        string[] keys = [.. areaOfKey.Keys.Order(StringComparer.Ordinal)];
        var entries = new StringKeyInfo[keys.Length];
        for (int index = 0; index < keys.Length; index++)
        {
            string key = keys[index];
            rows.TryGetValue(key, out (string Context, string Description, string[] Arguments) row);
            entries[index] = new StringKeyInfo
            {
                Key = key,
                Area = areaOfKey[key],
                Context = row.Context ?? string.Empty,
                Description = row.Description ?? string.Empty,
                Arguments = notificationArguments.TryGetValue(key, out IReadOnlyList<string>? named)
                    ? named
                    : Array.AsReadOnly(row.Arguments ?? []),
            };
        }

        return new CatalogData(
            Array.AsReadOnly(areas),
            Array.AsReadOnly(keys),
            Array.AsReadOnly(entries),
            entries.ToFrozenDictionary(entry => entry.Key, StringComparer.Ordinal),
            [.. rows.Keys.Where(key => !areaOfKey.ContainsKey(key)).Order(StringComparer.Ordinal)],
            duplicateRows);
    }

    private sealed record CatalogData(
        IReadOnlyList<StringKeyArea> Areas,
        IReadOnlyList<string> Keys,
        IReadOnlyList<StringKeyInfo> Entries,
        FrozenDictionary<string, StringKeyInfo> ByKey,
        IReadOnlyList<string> OrphanRows,
        IReadOnlyList<string> DuplicateRows);
}
