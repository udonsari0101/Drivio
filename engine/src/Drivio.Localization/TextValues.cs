using System.Globalization;

namespace Drivio.Localization;

/// <summary>
/// Turns sizes, speeds, percentages and lengths of time into text with the patterns of
/// <see cref="UiStringKeys.Unit"/> and <see cref="UiStringKeys.Time"/>. Pure; the caller supplies the
/// texts of the language in force and its culture.
/// </summary>
internal static class TextValues
{
    private const double Kibi = 1024d;

    private static readonly string[] SizeUnits =
    [
        UiStringKeys.Unit.Kilobytes,
        UiStringKeys.Unit.Megabytes,
        UiStringKeys.Unit.Gigabytes,
        UiStringKeys.Unit.Terabytes,
        UiStringKeys.Unit.Petabytes,
    ];

    /// <summary>
    /// A size: whole bytes below 1 KB, otherwise the largest binary unit (1 KB = 1,024 bytes) that keeps
    /// the number at 1 or more, with three significant digits (<c>1.23 MB</c>, <c>12.3 MB</c>,
    /// <c>123 MB</c>). Digits are cut, not rounded, so that a size never reads as the next unit.
    /// </summary>
    internal static string FormatSize(Func<string, string> text, CultureInfo culture, long bytes)
    {
        if (bytes < 0)
        {
            // long.MinValue has no positive counterpart; one byte less does not show.
            return culture.NumberFormat.NegativeSign + FormatSize(text, culture, bytes == long.MinValue ? long.MaxValue : -bytes);
        }

        if (bytes < 1024)
        {
            return Fill(text(UiStringKeys.Unit.Bytes), culture, bytes.ToString("N0", culture));
        }

        double value = bytes / Kibi;
        int unit = 0;
        while (value >= Kibi && unit < SizeUnits.Length - 1)
        {
            value /= Kibi;
            unit++;
        }

        // The small addend keeps a binary fraction such as 0.29 * 100 = 28.999... from losing a digit.
        string number = value switch
        {
            < 10 => (Math.Floor((value * 100) + 1e-7) / 100).ToString("0.##", culture),
            < 100 => (Math.Floor((value * 10) + 1e-7) / 10).ToString("0.#", culture),
            _ => Math.Floor(value + 1e-7).ToString("N0", culture),
        };

        return Fill(text(SizeUnits[unit]), culture, number);
    }

    /// <summary>A speed: a size per second.</summary>
    internal static string FormatSpeed(Func<string, string> text, CultureInfo culture, long bytesPerSecond) =>
        Fill(text(UiStringKeys.Unit.PerSecond), culture, FormatSize(text, culture, bytesPerSecond));

    /// <summary>A percentage, in whole per cent, cut towards zero (99.9 % used reads as 99 %, never as 100 %).</summary>
    internal static string FormatPercent(Func<string, string> text, CultureInfo culture, double percent)
    {
        double whole = double.IsFinite(percent) ? Math.Truncate(percent) : 0d;
        return Fill(text(UiStringKeys.Unit.Percent), culture, whole.ToString("0", culture));
    }

    /// <summary>
    /// A length of time in whole seconds, in at most two units: below a second "a moment"; seconds below a
    /// minute; minutes and seconds below an hour; hours and minutes below a day; days and hours above. A zero
    /// second unit is left out. Negative lengths read as zero.
    /// </summary>
    internal static string FormatDuration(Func<string, string> text, CultureInfo culture, TimeSpan duration)
    {
        long seconds = duration <= TimeSpan.Zero ? 0 : (long)Math.Floor(duration.TotalSeconds);
        if (seconds < 1)
        {
            return text(UiStringKeys.Time.Now);
        }

        if (seconds < 60)
        {
            return Fill(text(UiStringKeys.Time.Seconds), culture, seconds);
        }

        long minutes = seconds / 60;
        if (minutes < 60)
        {
            long rest = seconds % 60;
            return rest == 0
                ? Fill(text(UiStringKeys.Time.Minutes), culture, minutes)
                : Fill(text(UiStringKeys.Time.MinutesSeconds), culture, minutes, rest);
        }

        long hours = minutes / 60;
        if (hours < 24)
        {
            long rest = minutes % 60;
            return rest == 0
                ? Fill(text(UiStringKeys.Time.Hours), culture, hours)
                : Fill(text(UiStringKeys.Time.HoursMinutes), culture, hours, rest);
        }

        long days = hours / 24;
        long restHours = hours % 24;
        return restHours == 0
            ? Fill(text(UiStringKeys.Time.Days), culture, days)
            : Fill(text(UiStringKeys.Time.DaysHours), culture, days, restHours);
    }

    private static string Fill(string pattern, CultureInfo culture, params object?[] values) =>
        TextTemplate.Format(pattern, culture, values);
}
