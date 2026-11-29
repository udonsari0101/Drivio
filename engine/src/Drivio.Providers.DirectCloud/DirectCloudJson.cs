using System.Globalization;
using System.Text.Json;

namespace Drivio.Providers.DirectCloud;

/// <summary>
/// Reads the service's JSON answers. The reference types several numbers as text while its examples give
/// numbers (<c>dir_seq</c>, <c>file_seq</c>, <c>size</c>), and gives times as <c>2021-07-21 09:54:18</c> or as
/// <c>2021-01-08T10:02:03.000Z</c>, so every reader accepts both forms.
/// </summary>
/// <remarks>
/// The overview of the reference describes a success envelope with a <c>data</c> member while the answer of
/// each call is documented with its members at the top level; <see cref="Find"/> looks at the top level first
/// and then inside <c>data</c> and <c>result</c>.
/// </remarks>
internal static class DirectCloudJson
{
    private static readonly string[] TimeFormats =
    [
        "yyyy-MM-dd HH:mm:ss",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK",
        "yyyy-MM-dd'T'HH:mm:ssK",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF",
        "yyyy-MM-dd'T'HH:mm:ss",
        "yyyy-MM-dd HH:mm:ss.FFFFFFF",
        "yyyy-MM-dd",
    ];

    /// <summary>The member, or <c>null</c> when it is absent or JSON null.</summary>
    public static JsonElement? Get(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) && value.ValueKind != JsonValueKind.Null
            ? value
            : null;

    /// <summary>A member at the top level of an answer, or inside its <c>data</c> or <c>result</c> object.</summary>
    public static JsonElement? Find(JsonElement root, string name)
    {
        if (Get(root, name) is { } direct)
        {
            return direct;
        }

        foreach (string wrapper in (ReadOnlySpan<string>)["data", "result"])
        {
            if (Get(root, wrapper) is { ValueKind: JsonValueKind.Object } inner && Get(inner, name) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    /// <summary>The object that describes the item of an answer: <c>result</c> or <c>data</c> when present, else the answer itself.</summary>
    public static JsonElement Body(JsonElement root)
    {
        foreach (string wrapper in (ReadOnlySpan<string>)["result", "data"])
        {
            if (Get(root, wrapper) is { ValueKind: JsonValueKind.Object } inner)
            {
                return inner;
            }
        }

        return root;
    }

    /// <summary>A text member; numbers are returned in their JSON spelling.</summary>
    public static string? GetString(JsonElement element, string name) => Get(element, name) is { } value ? AsString(value) : null;

    /// <summary>A JSON value as text when it is a string or a number.</summary>
    public static string? AsString(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetRawText(),
        _ => null,
    };

    /// <summary>A 64-bit number given as number or numeric text.</summary>
    public static long? GetInt64(JsonElement element, string name)
    {
        if (Get(element, name) is not { } value)
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number)
        {
            if (value.TryGetInt64(out long number))
            {
                return number;
            }

            return value.TryGetDouble(out double real) && real is >= long.MinValue and <= long.MaxValue && Math.Floor(real) == real ? (long)real : null;
        }

        return value.ValueKind == JsonValueKind.String
            && long.TryParse(value.GetString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed)
            ? parsed
            : null;
    }

    /// <summary>A boolean given as true/false, 0/1 or Y/N.</summary>
    public static bool? GetBoolean(JsonElement element, string name)
    {
        if (Get(element, name) is not { } value)
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => value.TryGetInt64(out long number) ? number != 0 : null,
            JsonValueKind.String => value.GetString()?.Trim() switch
            {
                "1" or "true" or "Y" or "y" => true,
                "0" or "false" or "N" or "n" => false,
                _ => null,
            },
            _ => null,
        };
    }

    /// <summary>A time member (see <see cref="ParseTime"/>).</summary>
    public static DateTimeOffset? GetTime(JsonElement element, string name) => ParseTime(GetString(element, name));

    /// <summary>
    /// Parses a time of the service: ISO 8601 with a zone, or <c>yyyy-MM-dd HH:mm:ss</c> without one, which is
    /// read as UTC. That the zone-less form is UTC is inferred from the reference's token example, whose
    /// <c>expire</c> text equals its <c>expire_timestamp</c> in UTC. Unix timestamps are accepted too.
    /// </summary>
    public static DateTimeOffset? ParseTime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        string trimmed = text.Trim();
        if (trimmed.StartsWith("0000-00-00", StringComparison.Ordinal))
        {
            return null;
        }

        if (long.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out long seconds) && trimmed.Length >= 9)
        {
            return seconds is > 0 and < 253402300800 ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;
        }

        return DateTimeOffset.TryParseExact(
            trimmed,
            TimeFormats,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out DateTimeOffset parsed)
            ? TruncateToSeconds(parsed)
            : null;
    }

    /// <summary>The time without its fraction of a second (the service keeps whole seconds).</summary>
    public static DateTimeOffset TruncateToSeconds(DateTimeOffset value) =>
        new(value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero);

    /// <summary>A service message cut to a reasonable length; <c>null</c> when empty.</summary>
    public static string? Trim(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        string value = message.Trim();
        return value.Length <= DirectCloudConstants.MaxMessageLength ? value : value[..DirectCloudConstants.MaxMessageLength];
    }
}
