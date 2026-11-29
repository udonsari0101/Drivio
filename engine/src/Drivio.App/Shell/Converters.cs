using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Drivio.App.Shell;

/// <summary>Visible when the bound content state equals the parameter (the state's name).</summary>
internal sealed class StateVisibilityConverter : IValueConverter
{
    /// <summary>The shared instance.</summary>
    public static StateVisibilityConverter Instance { get; } = new();

    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is ShellContentState state && parameter is string name && string.Equals(state.ToString(), name, StringComparison.Ordinal)
            ? Visibility.Visible
            : Visibility.Collapsed;

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>True when the bound value is not <see langword="null"/>.</summary>
internal sealed class NotNullConverter : IValueConverter
{
    /// <summary>The shared instance.</summary>
    public static NotNullConverter Instance { get; } = new();

    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not null;

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>
/// True when the bound value's name equals the parameter (an enum member's name): the rail marks the current
/// destination with <c>{Binding CurrentDestination, Converter=..., ConverterParameter=Drives}</c>.
/// </summary>
internal sealed class NameEqualsConverter : IValueConverter
{
    /// <summary>The shared instance.</summary>
    public static NameEqualsConverter Instance { get; } = new();

    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is not null && parameter is string name && string.Equals(value.ToString(), name, StringComparison.Ordinal);

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Visible when the bound value is a text that is not empty; collapsed for an empty text and for <see langword="null"/>.</summary>
internal sealed class NonEmptyVisibilityConverter : IValueConverter
{
    /// <summary>The shared instance.</summary>
    public static NonEmptyVisibilityConverter Instance { get; } = new();

    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string { Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>
/// Keeps Korean words whole when a text wraps (CSS <c>word-break: keep-all</c>): WPF breaks Hangul between any two
/// syllables, so "권한이 없습니다." could end a line with "없습" and start the next with "니다.". The converter puts a
/// word joiner (U+2060, no width, no break) between two Hangul characters that follow each other, so a line breaks
/// only at the spaces between words; a word longer than the line still breaks (TextWrapping.Wrap). Text without
/// Hangul is returned unchanged.
/// </summary>
internal sealed class KeepWordsConverter : IValueConverter
{
    /// <summary>The word joiner.</summary>
    internal const char WordJoiner = '⁠';

    /// <summary>The shared instance.</summary>
    public static KeepWordsConverter Instance { get; } = new();

    /// <summary>Joins the Hangul syllables of each word of a text.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The text with a word joiner between two Hangul characters; the same instance when it has none.</returns>
    public static string? Join(string? text)
    {
        if (string.IsNullOrEmpty(text) || !text.Any(IsHangul))
        {
            return text;
        }

        var joined = new System.Text.StringBuilder(text.Length * 2);
        for (int index = 0; index < text.Length; index++)
        {
            joined.Append(text[index]);
            if (index + 1 < text.Length && Joins(text[index], text[index + 1]))
            {
                joined.Append(WordJoiner);
            }
        }

        return joined.ToString();
    }

    /// <summary>True when no line may break between the two characters: they belong to one word with Hangul in it.</summary>
    private static bool Joins(char before, char after) =>
        (IsHangul(before) && IsJoinable(after))
        || (IsHangul(after) && (char.IsLetterOrDigit(before) || before is '(' or '[' or '"' or '\''));

    /// <inheritdoc />
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string text ? Join(text) : value;

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;

    /// <summary>A Hangul syllable or jamo.</summary>
    private static bool IsHangul(char value) =>
        value is >= '가' and <= '힣' or >= 'ᄀ' and <= 'ᇿ' or >= '㄰' and <= '㆏';

    /// <summary>What may not start a line after a Hangul character of the same word: Hangul, a digit, a letter, closing punctuation.</summary>
    private static bool IsJoinable(char value) =>
        IsHangul(value) || char.IsLetterOrDigit(value) || value is '.' or ',' or '!' or '?' or ')' or ']' or '"' or '\'' or ':' or ';';
}

/// <summary>
/// Visible when the bound value's name equals the parameter or one of its alternatives separated by <c>|</c>
/// (an enum member's name, for example <c>Ascending</c> or <c>Information|Question</c>); collapsed otherwise and for
/// <see langword="null"/>.
/// </summary>
internal sealed class NameVisibilityConverter : IValueConverter
{
    /// <summary>The shared instance.</summary>
    public static NameVisibilityConverter Instance { get; } = new();

    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value?.ToString() is { } name && parameter is string names
            && names.Split('|').Contains(name, StringComparer.Ordinal)
            ? Visibility.Visible
            : Visibility.Collapsed;

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}
