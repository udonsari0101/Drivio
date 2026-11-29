using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Drivio.Providers.UlozTo;

/// <summary>Tolerant readers of the service's JSON answers and the writer of request bodies.</summary>
internal static class UlozToJson
{
    /// <summary>The member <paramref name="name"/> of an object, or <c>null</c>.</summary>
    public static JsonElement? Get(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) && value.ValueKind != JsonValueKind.Null
            ? value
            : null;

    /// <summary>A text member; numbers are returned in invariant notation.</summary>
    public static string? GetString(JsonElement element, string name) => Get(element, name) switch
    {
        { ValueKind: JsonValueKind.String } value => value.GetString(),
        { ValueKind: JsonValueKind.Number } value => value.GetRawText(),
        _ => null,
    };

    /// <summary>A whole-number member; numeric text is accepted too (the API's examples quote numbers).</summary>
    public static long? GetInt64(JsonElement element, string name) => Get(element, name) switch
    {
        { ValueKind: JsonValueKind.Number } value when value.TryGetInt64(out long number) => number,
        { ValueKind: JsonValueKind.String } value when long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed) => parsed,
        _ => null,
    };

    /// <summary>A boolean member; the texts "true" and "false" are accepted too.</summary>
    public static bool? GetBoolean(JsonElement element, string name) => Get(element, name) switch
    {
        { ValueKind: JsonValueKind.True } => true,
        { ValueKind: JsonValueKind.False } => false,
        { ValueKind: JsonValueKind.String } value when bool.TryParse(value.GetString(), out bool parsed) => parsed,
        _ => null,
    };

    /// <summary>An ISO-8601 time member as UTC; text without an offset is read as UTC.</summary>
    public static DateTimeOffset? GetTime(JsonElement element, string name) =>
        GetString(element, name) is { Length: > 0 } text
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset value)
            ? value.ToUniversalTime()
            : null;

    /// <summary>An object member, or <c>null</c>.</summary>
    public static JsonElement? GetObject(JsonElement element, string name) =>
        Get(element, name) is { ValueKind: JsonValueKind.Object } value ? value : null;

    /// <summary>The elements of an array member; empty when it is missing.</summary>
    public static IEnumerable<JsonElement> GetArray(JsonElement element, string name) =>
        Get(element, name) is { ValueKind: JsonValueKind.Array } value ? value.EnumerateArray() : [];

    /// <summary>Writes a JSON object with the given writer callback into UTF-8 bytes.</summary>
    public static byte[] Write(Action<Utf8JsonWriter> body)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            body(writer);
            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    /// <summary>Writes a string array member.</summary>
    public static void WriteStrings(Utf8JsonWriter writer, string name, IEnumerable<string> values)
    {
        writer.WriteStartArray(name);
        foreach (string value in values)
        {
            writer.WriteStringValue(value);
        }

        writer.WriteEndArray();
    }

    /// <summary>A short excerpt of a body for diagnostics (never logged above Debug).</summary>
    public static string Excerpt(byte[] body, int max = 200)
    {
        string text = Encoding.UTF8.GetString(body, 0, Math.Min(body.Length, max * 4));
        return text.Length <= max ? text : text[..max];
    }
}
