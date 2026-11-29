using System.Globalization;
using System.Text.Json;

namespace Drivio.Providers.OpenDrive.Api;

/// <summary>
/// Tolerant readers of the service's JSON. The API guide types the same field as text in one call and as a
/// number in another (<c>Size</c>, <c>GroupID</c>, <c>DateModified</c>, <c>Access</c>), flags appear as
/// <c>0</c>/<c>1</c>, <c>"0"</c>/<c>"1"</c> or <c>true</c>/<c>false</c>, and a list with no entries is
/// sometimes <c>[]</c> where an object is expected. Every reader accepts all of these spellings; a value of
/// another shape reads as missing.
/// </summary>
internal static class JsonFields
{
    /// <summary>The property, or <c>null</c> when it is missing, <c>null</c>, or the element is no object.</summary>
    public static JsonElement? Get(this JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out JsonElement value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        return value;
    }

    /// <summary>A text value; numbers and booleans are returned in their JSON spelling.</summary>
    public static string? Text(this JsonElement element, string name) => element.Get(name) is { } value ? AsText(value) : null;

    /// <summary>A text value that is not empty; <c>null</c> otherwise.</summary>
    public static string? NonEmpty(this JsonElement element, string name) =>
        element.Text(name) is { Length: > 0 } text ? text : null;

    /// <summary>An integer, written as a number or as decimal text.</summary>
    public static long? Int64(this JsonElement element, string name) => element.Get(name) is { } value ? AsInt64(value) : null;

    /// <summary>A flag: <c>true</c>, <c>1</c>, <c>"1"</c> or <c>"true"</c>.</summary>
    public static bool Flag(this JsonElement element, string name) => element.Get(name) is { } value && AsFlag(value);

    /// <summary>The entries of an array; empty when the property is missing or no array.</summary>
    public static IEnumerable<JsonElement> Items(this JsonElement element, string name) =>
        element.Get(name) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];

    public static string? AsText(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => null,
    };

    public static long? AsInt64(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Number:
                if (value.TryGetInt64(out long whole))
                {
                    return whole;
                }

                return value.TryGetDouble(out double real) && !double.IsNaN(real) ? (long)Math.Truncate(real) : null;
            case JsonValueKind.String:
                string text = value.GetString() ?? string.Empty;
                if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
                {
                    return parsed;
                }

                return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double approximate) && !double.IsNaN(approximate)
                    ? (long)Math.Truncate(approximate)
                    : null;
            case JsonValueKind.True:
                return 1;
            case JsonValueKind.False:
                return 0;
            default:
                return null;
        }
    }

    public static bool AsFlag(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.Number => value.TryGetInt64(out long number) && number != 0,
        JsonValueKind.String => value.GetString() is { } text
            && (text == "1" || string.Equals(text, "true", StringComparison.OrdinalIgnoreCase)),
        _ => false,
    };

    /// <summary>A Unix time in seconds as UTC; <c>null</c> for missing or non-positive values.</summary>
    public static DateTimeOffset? UnixTime(long? seconds) =>
        seconds is > 0 and < 253_402_300_800 ? DateTimeOffset.FromUnixTimeSeconds(seconds.Value) : null;
}
