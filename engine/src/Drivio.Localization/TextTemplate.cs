using System.Globalization;
using System.Text;

namespace Drivio.Localization;

/// <summary>What a text contains besides plain characters.</summary>
/// <param name="Indexes">The numbers of the numbered placeholders the text uses, distinct, ascending.</param>
/// <param name="Names">The names of the named placeholders the text uses, distinct, in the order of first use.</param>
/// <param name="HasMalformedBrace">True when the text has a brace that neither belongs to a placeholder nor is doubled.</param>
internal sealed record TextTemplateInfo(IReadOnlyList<int> Indexes, IReadOnlyList<string> Names, bool HasMalformedBrace);

/// <summary>
/// The placeholder syntax of the texts, and the formatter for it. A text is plain characters with
/// placeholders in braces:
/// <list type="bullet">
/// <item><c>{0}</c>, <c>{1}</c>, ... - the value at that position;</item>
/// <item><c>{0:N0}</c> - the same with a .NET format string applied in the language's culture;</item>
/// <item><c>{path}</c>, <c>{size.bytes}</c> - a value by name (only texts filled from named values);</item>
/// <item><c>{{</c> and <c>}}</c> - a literal brace.</item>
/// </list>
/// </summary>
/// <remarks>
/// The formatter never throws for a text, whatever it contains: texts can come from a file a user wrote. A
/// placeholder without a value, and a brace that is no placeholder, are written out as they stand, so that
/// the mistake is visible on the screen instead of taking the screen down.
/// </remarks>
internal static class TextTemplate
{
    private const int MaxIndex = 99;

    /// <summary>Supplies the value of a placeholder.</summary>
    /// <param name="index">The number of a numbered placeholder; -1 for a named one.</param>
    /// <param name="name">The name of a named placeholder; <see langword="null"/> for a numbered one.</param>
    /// <param name="value">The value.</param>
    /// <returns>False when there is no such value; the placeholder is then written out as it stands.</returns>
    internal delegate bool ValueSource(int index, string? name, out object? value);

    /// <summary>Lists the placeholders of a text.</summary>
    internal static TextTemplateInfo Analyze(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var indexes = new SortedSet<int>();
        var names = new List<string>();
        bool malformed = false;

        int position = 0;
        while (position < text.Length)
        {
            char c = text[position];
            if (c == '{')
            {
                if (IsAt(text, position + 1, '{'))
                {
                    position += 2;
                }
                else if (TryReadPlaceholder(text, position, out Placeholder placeholder))
                {
                    if (placeholder.Name is null)
                    {
                        indexes.Add(placeholder.Index);
                    }
                    else if (!names.Contains(placeholder.Name, StringComparer.Ordinal))
                    {
                        names.Add(placeholder.Name);
                    }

                    position = placeholder.End;
                }
                else
                {
                    malformed = true;
                    position++;
                }
            }
            else if (c == '}')
            {
                if (IsAt(text, position + 1, '}'))
                {
                    position += 2;
                }
                else
                {
                    malformed = true;
                    position++;
                }
            }
            else
            {
                position++;
            }
        }

        return new TextTemplateInfo([.. indexes], names.AsReadOnly(), malformed);
    }

    /// <summary>Fills the numbered placeholders of a text from a list of values.</summary>
    internal static string Format(string text, CultureInfo culture, IReadOnlyList<object?> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        return Format(text, culture, (int index, string? _, out object? value) =>
        {
            if (index >= 0 && index < arguments.Count)
            {
                value = arguments[index];
                return true;
            }

            value = null;
            return false;
        });
    }

    /// <summary>Fills the placeholders of a text from a source of values.</summary>
    internal static string Format(string text, CultureInfo culture, ValueSource values)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(culture);
        ArgumentNullException.ThrowIfNull(values);

        if (text.AsSpan().IndexOfAny('{', '}') < 0)
        {
            return text;
        }

        var builder = new StringBuilder(text.Length + 32);
        int position = 0;
        while (position < text.Length)
        {
            char c = text[position];
            if (c == '{')
            {
                if (IsAt(text, position + 1, '{'))
                {
                    builder.Append('{');
                    position += 2;
                }
                else if (TryReadPlaceholder(text, position, out Placeholder placeholder)
                    && values(placeholder.Name is null ? placeholder.Index : -1, placeholder.Name, out object? value))
                {
                    AppendValue(builder, value, placeholder.Format, culture);
                    position = placeholder.End;
                }
                else
                {
                    builder.Append('{');
                    position++;
                }
            }
            else if (c == '}' && IsAt(text, position + 1, '}'))
            {
                builder.Append('}');
                position += 2;
            }
            else
            {
                builder.Append(c);
                position++;
            }
        }

        return builder.ToString();
    }

    private static bool IsAt(string text, int position, char c) => position < text.Length && text[position] == c;

    // Reads "{index}", "{index:format}", "{name}" or "{name:format}" that starts at the given brace.
    private static bool TryReadPlaceholder(string text, int start, out Placeholder placeholder)
    {
        placeholder = default;
        int close = text.IndexOf('}', start + 1);
        if (close < 0)
        {
            return false;
        }

        ReadOnlySpan<char> body = text.AsSpan(start + 1, close - start - 1);
        if (body.IsEmpty || body.Contains('{'))
        {
            return false;
        }

        string? format = null;
        int colon = body.IndexOf(':');
        if (colon >= 0)
        {
            format = body[(colon + 1)..].ToString();
            body = body[..colon];
            if (format.Length == 0)
            {
                return false;
            }
        }

        if (IsNumber(body))
        {
            if (body.Length > 2 || !int.TryParse(body, NumberStyles.None, CultureInfo.InvariantCulture, out int index) || index > MaxIndex)
            {
                return false;
            }

            placeholder = new Placeholder(index, null, format, close + 1);
            return true;
        }

        if (IsName(body))
        {
            placeholder = new Placeholder(-1, body.ToString(), format, close + 1);
            return true;
        }

        return false;
    }

    private static bool IsNumber(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
        {
            return false;
        }

        foreach (char c in text)
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    // A name: words of lower-case ASCII letters and digits separated by single full stops, starting with a letter.
    private static bool IsName(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty || !char.IsAsciiLetterLower(text[0]) || text[^1] == '.')
        {
            return false;
        }

        char previous = '\0';
        foreach (char c in text)
        {
            if (c == '.')
            {
                if (previous == '.')
                {
                    return false;
                }
            }
            else if (!char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c))
            {
                return false;
            }

            previous = c;
        }

        return true;
    }

    private static void AppendValue(StringBuilder builder, object? value, string? format, CultureInfo culture)
    {
        switch (value)
        {
            case null:
                break;
            case string text when format is not null
                && decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal number):
                // The contracts pass numbers as invariant text; a format string asks for them as numbers.
                AppendValue(builder, number, format, culture);
                break;
            case string text:
                builder.Append(text);
                break;
            case IFormattable formattable:
                try
                {
                    builder.Append(formattable.ToString(format, culture));
                }
                catch (FormatException)
                {
                    // A format string that does not fit the value: show the value rather than nothing.
                    builder.Append(formattable.ToString(null, culture));
                }

                break;
            default:
                builder.Append(value);
                break;
        }
    }

    private readonly record struct Placeholder(int Index, string? Name, string? Format, int End);
}
