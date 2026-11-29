using System.Globalization;
using System.Text.Json;

namespace Drivio.Providers.Mega.Api;

/// <summary>Tolerant readers over the service's JSON answers (numbers may arrive as text and the other way round).</summary>
internal static class MegaJson
{
    /// <summary>The member <paramref name="name"/> of an object, or <c>null</c>.</summary>
    public static JsonElement? Get(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) && value.ValueKind != JsonValueKind.Null
            ? value
            : null;

    /// <summary>A text member, or <c>null</c>.</summary>
    public static string? GetString(JsonElement element, string name) => Get(element, name) switch
    {
        { ValueKind: JsonValueKind.String } value => value.GetString(),
        { ValueKind: JsonValueKind.Number } value => value.GetRawText(),
        _ => null,
    };

    /// <summary>An integer member, or <c>null</c>.</summary>
    public static long? GetInt64(JsonElement element, string name) => Get(element, name) switch
    {
        { ValueKind: JsonValueKind.Number } value when value.TryGetInt64(out long number) => number,
        { ValueKind: JsonValueKind.Number } value when value.TryGetDouble(out double real) && !double.IsNaN(real) =>
            (long)Math.Clamp(real, long.MinValue, long.MaxValue),
        { ValueKind: JsonValueKind.String } value when long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed) => parsed,
        _ => null,
    };

    /// <summary>An integer member as <see cref="int"/>, or <c>null</c>.</summary>
    public static int? GetInt32(JsonElement element, string name) =>
        GetInt64(element, name) is { } value && value is >= int.MinValue and <= int.MaxValue ? (int)value : null;

    /// <summary>An array member, or an empty sequence.</summary>
    public static IEnumerable<JsonElement> GetArray(JsonElement element, string name) =>
        Get(element, name) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];

    /// <summary>Whether an answer is a bare error number (negative integer).</summary>
    public static bool IsError(JsonElement element, out int code)
    {
        code = 0;
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out int value) && value < 0)
        {
            code = value;
            return true;
        }

        return false;
    }
}
