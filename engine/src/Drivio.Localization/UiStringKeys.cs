using System.Collections.Frozen;
using System.Reflection;
using Drivio.Core.Localization;

namespace Drivio.Localization;

/// <summary>The keys of one surface of the user interface.</summary>
/// <param name="Name">The surface's name as it appears in its keys (<c>ui.&lt;name&gt;.</c>): lower-case letters and digits.</param>
/// <param name="Context">What the surface is: one English sentence for translators. Not user-interface text.</param>
/// <param name="Keys">The keys of the surface, in the order of their declaration.</param>
public sealed record UiStringSurface(string Name, string Context, IReadOnlyList<string> Keys);

/// <summary>
/// The string keys of the texts that only the user interface knows: everything a screen shows that no
/// contract produces - window chrome, buttons, column headings, confirmations, tool-tips, the patterns for
/// sizes and times. Together with <see cref="StringKeyCatalog"/> (the keys of the contracts) this is the
/// complete list of texts of the product; <see cref="TextKeys"/> merges the two.
/// </summary>
/// <remarks>
/// <para><b>Naming.</b> <c>ui.&lt;surface&gt;.&lt;element&gt;[.&lt;part&gt;]</c>, dot-separated lower-case
/// words of letters and digits, as for the contract keys (<see cref="StringKeyCatalog.IsWellFormed"/>).
/// The surface is a screen or a group (<c>titlebar</c>, <c>drives</c>, <c>driveform</c>, <c>tray</c>,
/// <c>common</c>, ...); the element is the control or the message; the last word says which of the
/// element's texts it is when there are several: <c>.tooltip</c>, <c>.title</c>, <c>.text</c>,
/// <c>.placeholder</c>, <c>.description</c>, <c>.confirm</c>.</para>
/// <para><b>No duplicates of contract keys.</b> A text that a contract already names (the caption of a
/// drive command, a settings label, a notification) is not repeated here; the screens use the contract's
/// key.</para>
/// <para><b>Placeholders</b> are numbered (<c>{0}</c>, <c>{1}</c>); a key's description row names the value
/// of each number, in order.</para>
/// <para>Pure, immutable, thread-safe; built on first use.</para>
/// </remarks>
public static partial class UiStringKeys
{
    /// <summary>The prefix of every key of this class.</summary>
    public const string Prefix = "ui.";

    /// <summary>The area name the entries of this class carry in <see cref="StringKeyInfo.Area"/>.</summary>
    public const string Area = "ui";

    private static readonly Lazy<KeyData> Data = new(Build);

    /// <summary>The surfaces with their keys, in the order of the nested classes.</summary>
    public static IReadOnlyList<UiStringSurface> Surfaces => Data.Value.Surfaces;

    /// <summary>Every key of the user interface's own texts: distinct, in ordinal order.</summary>
    public static IReadOnlyList<string> All => Data.Value.Keys;

    /// <summary>One entry per key of <see cref="All"/>, in the same order: area <see cref="Area"/>, the surface's context, the description and the argument names.</summary>
    public static IReadOnlyList<StringKeyInfo> Entries => Data.Value.Entries;

    /// <summary>Tells whether a key is one of this class.</summary>
    /// <param name="key">The key; compared ordinally. <see langword="null"/> gives <see langword="false"/>.</param>
    /// <returns><see langword="true"/> when <see cref="All"/> contains the key.</returns>
    public static bool Contains(string? key) => key is not null && Data.Value.ByKey.ContainsKey(key);

    /// <summary>Finds the entry of a key.</summary>
    /// <param name="key">The key; compared ordinally.</param>
    /// <returns>The entry, or <see langword="null"/> when this class has no such key.</returns>
    public static StringKeyInfo? Find(string? key) =>
        key is not null && Data.Value.ByKey.TryGetValue(key, out StringKeyInfo? info) ? info : null;

    /// <summary>Checks the key classes against their own rules. Pure; intended for a test.</summary>
    /// <returns>
    /// One English line per problem; empty when everything is consistent: every key is well-formed and
    /// starts with <c>ui.</c> and the name of its surface, no key is declared twice, every constant of a
    /// nested class is in that class's list, every key has a description row and every row belongs to a
    /// key. Never <see langword="null"/>.
    /// </returns>
    public static IReadOnlyList<string> Verify()
    {
        KeyData data = Data.Value;
        var problems = new List<string>(data.BuildProblems);

        foreach (UiStringSurface surface in data.Surfaces)
        {
            string prefix = Prefix + surface.Name + ".";
            foreach (string key in surface.Keys)
            {
                if (!StringKeyCatalog.IsWellFormed(key))
                {
                    problems.Add($"The key '{key}' is not dot-separated lower-case words.");
                }

                if (!key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    problems.Add($"The key '{key}' does not start with '{prefix}'.");
                }

                if (StringKeyCatalog.Contains(key))
                {
                    problems.Add($"The key '{key}' is also a key of the contracts.");
                }
            }
        }

        foreach (StringKeyInfo entry in data.Entries)
        {
            if (entry.Description.Length == 0)
            {
                problems.Add($"The key '{entry.Key}' has no description row.");
            }
        }

        foreach ((string surface, string className, _, IReadOnlyList<string> keys) in SurfaceTable())
        {
            Type? type = typeof(UiStringKeys).GetNestedType(className, BindingFlags.Public);
            if (type is null)
            {
                problems.Add($"The surface '{surface}' names the class '{className}', which does not exist.");
                continue;
            }

            foreach (FieldInfo field in type.GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                if (field is { IsLiteral: true } && field.GetRawConstantValue() is string value && !keys.Contains(value))
                {
                    problems.Add($"The constant {className}.{field.Name} ('{value}') is missing from {className}.All.");
                }
            }
        }

        foreach (Type type in typeof(UiStringKeys).GetNestedTypes(BindingFlags.Public))
        {
            if (!SurfaceTable().Any(row => row.ClassName == type.Name))
            {
                problems.Add($"The class '{type.Name}' is not listed in the surface table.");
            }
        }

        return problems.AsReadOnly();
    }

    private static KeyData Build()
    {
        var problems = new List<string>();

        var rows = new Dictionary<string, (string Description, string[] Arguments)>(StringComparer.Ordinal);
        foreach ((string key, string description, string[] arguments) in DescriptionTable())
        {
            if (!rows.TryAdd(key, (description, arguments)))
            {
                problems.Add($"The key '{key}' has more than one description row.");
            }
        }

        var surfaces = new List<UiStringSurface>();
        var contextOfKey = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach ((string name, _, string context, IReadOnlyList<string> keys) in SurfaceTable())
        {
            surfaces.Add(new UiStringSurface(name, context, keys));
            foreach (string key in keys)
            {
                if (!contextOfKey.TryAdd(key, context))
                {
                    problems.Add($"The key '{key}' is declared more than once.");
                }
            }
        }

        foreach (string key in rows.Keys.Where(key => !contextOfKey.ContainsKey(key)).Order(StringComparer.Ordinal))
        {
            problems.Add($"The description row '{key}' belongs to no key.");
        }

        string[] all = [.. contextOfKey.Keys.Order(StringComparer.Ordinal)];
        var entries = new StringKeyInfo[all.Length];
        for (int index = 0; index < all.Length; index++)
        {
            string key = all[index];
            rows.TryGetValue(key, out (string Description, string[] Arguments) row);
            entries[index] = new StringKeyInfo
            {
                Key = key,
                Area = Area,
                Context = contextOfKey[key],
                Description = row.Description ?? string.Empty,
                Arguments = Array.AsReadOnly(row.Arguments ?? []),
            };
        }

        return new KeyData(
            surfaces.AsReadOnly(),
            Array.AsReadOnly(all),
            Array.AsReadOnly(entries),
            entries.ToFrozenDictionary(entry => entry.Key, StringComparer.Ordinal),
            problems.AsReadOnly());
    }

    private sealed record KeyData(
        IReadOnlyList<UiStringSurface> Surfaces,
        IReadOnlyList<string> Keys,
        IReadOnlyList<StringKeyInfo> Entries,
        FrozenDictionary<string, StringKeyInfo> ByKey,
        IReadOnlyList<string> BuildProblems);
}
