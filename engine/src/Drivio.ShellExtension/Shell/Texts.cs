using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Drivio.ShellExtension.Interop;

namespace Drivio.ShellExtension.Shell;

/// <summary>
/// The texts the extension shows itself (its built-in entries, questions, progress and errors), looked up by
/// string key in the product's built-in language files, which are embedded in the extension. The language is
/// the Windows display language of the user - the language Explorer speaks - with English behind it.
/// </summary>
/// <remarks>Captions of entries the engine composes arrive as text in the same language: every request names it (<see cref="Language"/>).</remarks>
internal static class Texts
{
    private const string ResourcePrefix = "Drivio.ShellExtension.Texts.";
    private const string FallbackCulture = "en";
    private static readonly Lazy<Dictionary<string, string>> Primary = new(() => Load(PrimaryCulture), LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly Lazy<Dictionary<string, string>> Fallback = new(() => Load(FallbackCulture), LazyThreadSafetyMode.ExecutionAndPublication);
    private static string? _language;

    /// <summary>The culture name of the user's Windows display language, for example <c>ko-KR</c>.</summary>
    public static string Language => _language ??= ReadUiLanguage();

    private static string PrimaryCulture
    {
        get
        {
            string language = Language;
            int dash = language.IndexOf('-', StringComparison.Ordinal);
            return (dash > 0 ? language[..dash] : language).ToLowerInvariant();
        }
    }

    /// <summary>The text of a key, with its numbered placeholders filled; the English text when the language lacks it, <paramref name="fallback"/> when neither has it.</summary>
    /// <param name="key">The string key.</param>
    /// <param name="fallback">The English text to use when no language file has the key.</param>
    /// <param name="arguments">The values of the placeholders <c>{0}</c>, <c>{1}</c>, ...</param>
    /// <returns>The text.</returns>
    public static string Get(string key, string fallback, params object?[] arguments)
    {
        string template = Find(key) ?? fallback;
        return arguments.Length == 0 ? Unescape(template) : Format(template, arguments);
    }

    /// <summary>The text of a key without fallback.</summary>
    /// <param name="key">The key; <see langword="null"/> yields <see langword="null"/>.</param>
    /// <returns>The raw text (placeholders not filled), or <see langword="null"/> when no language file has it.</returns>
    public static string? Find(string? key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return null;
        }

        if (Primary.Value.TryGetValue(key, out string? text))
        {
            return text;
        }

        return Fallback.Value.TryGetValue(key, out string? fallbackText) ? fallbackText : null;
    }

    /// <summary>Fills numbered placeholders (<c>{0}</c>, <c>{1:N0}</c>); doubled braces stand for one brace; a placeholder without a value stays as it is.</summary>
    /// <param name="template">The text.</param>
    /// <param name="arguments">The values.</param>
    /// <returns>The text with the values.</returns>
    public static string Format(string template, IReadOnlyList<object?> arguments)
    {
        var builder = new StringBuilder(template.Length + 16);
        int position = 0;
        while (position < template.Length)
        {
            char c = template[position];
            if (c is '{' or '}' && position + 1 < template.Length && template[position + 1] == c)
            {
                builder.Append(c);
                position += 2;
                continue;
            }

            if (c == '{')
            {
                int end = template.IndexOf('}', position + 1);
                if (end > position + 1)
                {
                    ReadOnlySpan<char> inner = template.AsSpan(position + 1, end - position - 1);
                    int colon = inner.IndexOf(':');
                    ReadOnlySpan<char> number = colon >= 0 ? inner[..colon] : inner;
                    if (int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out int index) && index < arguments.Count)
                    {
                        object? value = arguments[index];
                        builder.Append(value is IFormattable formattable && colon >= 0
                            ? formattable.ToString(inner[(colon + 1)..].ToString(), CultureInfo.InvariantCulture)
                            : Convert.ToString(value, CultureInfo.InvariantCulture));
                        position = end + 1;
                        continue;
                    }
                }
            }

            builder.Append(c);
            position++;
        }

        return builder.ToString();
    }

    private static string Unescape(string template) =>
        template.Contains("{{", StringComparison.Ordinal) || template.Contains("}}", StringComparison.Ordinal) ? Format(template, []) : template;

    private static unsafe string ReadUiLanguage()
    {
        const int Size = 85;
        char* buffer = stackalloc char[Size];
        int length = Win32.LCIDToLocaleName(Win32.GetUserDefaultUILanguage(), buffer, Size, 0);
        return length > 1 ? new string(buffer, 0, length - 1) : FallbackCulture;
    }

    private static Dictionary<string, string> Load(string culture)
    {
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        using Stream? stream = typeof(Texts).Assembly.GetManifestResourceStream(ResourcePrefix + culture + ".json");
        if (stream is null)
        {
            return texts;
        }

        byte[] bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        try
        {
            ReadStrings(bytes, texts);
        }
        catch (JsonException)
        {
            // A damaged file gives no texts; the English fallbacks of the call sites are used.
            texts.Clear();
        }

        return texts;
    }

    private static void ReadStrings(ReadOnlySpan<byte> json, Dictionary<string, string> texts)
    {
        var reader = new Utf8JsonReader(json, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        int depth = 0;
        bool inStrings = false;
        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                case JsonTokenType.StartArray:
                    depth++;
                    break;
                case JsonTokenType.EndObject:
                case JsonTokenType.EndArray:
                    depth--;
                    if (inStrings && depth < 2)
                    {
                        return;
                    }

                    break;
                case JsonTokenType.PropertyName when depth == 1 && reader.ValueTextEquals("strings"u8):
                    inStrings = true;
                    break;
                case JsonTokenType.PropertyName when inStrings && depth == 2:
                    string key = reader.GetString()!;
                    if (reader.Read() && reader.TokenType == JsonTokenType.String)
                    {
                        texts[key] = reader.GetString()!;
                    }
                    else if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                    {
                        reader.Skip();
                    }

                    break;
            }
        }
    }

    /// <summary>Tells whether the extension carries texts for a language (for tests).</summary>
    internal static bool HasLanguage(string culture)
    {
        Assembly assembly = typeof(Texts).Assembly;
        return assembly.GetManifestResourceInfo(ResourcePrefix + culture + ".json") is not null;
    }
}
