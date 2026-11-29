using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Drivio.Providers.Dropbox.Api;

/// <summary>JSON helpers for the argument and result documents of the API.</summary>
internal static class DropboxJson
{
    private static readonly JsonWriterOptions WriterOptions = new() { Indented = false };

    /// <summary>Writes an argument document. The default encoder escapes every character outside printable ASCII.</summary>
    public static byte[] Write(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            write(writer);
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>An object with a single string member, such as <c>{"path": "..."}</c>.</summary>
    public static byte[] Object(string name, string value) => Write(writer =>
    {
        writer.WriteStartObject();
        writer.WriteString(name, value);
        writer.WriteEndObject();
    });

    /// <summary>
    /// The text of an argument document for the <c>Dropbox-API-Arg</c> header, which carries ASCII only: every
    /// character from U+007F upwards is written as a <c>\uXXXX</c> escape.
    /// </summary>
    public static string ToHeader(byte[] json)
    {
        string text = Encoding.UTF8.GetString(json);
        bool plain = true;
        foreach (char c in text)
        {
            if (c >= '\u007f')
            {
                plain = false;
                break;
            }
        }

        if (plain)
        {
            return text;
        }

        var builder = new StringBuilder(text.Length + 16);
        foreach (char c in text)
        {
            if (c >= '\u007f')
            {
                builder.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}");
            }
            else
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    /// <summary>The <c>.tag</c> of a union value, or <c>null</c>.</summary>
    public static string? Tag(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(".tag", out JsonElement tag) && tag.ValueKind == JsonValueKind.String
            ? tag.GetString()
            : null;

    /// <summary>A string member, or <c>null</c> when absent or not a string.</summary>
    public static string? String(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>A Boolean member, or <paramref name="fallback"/>.</summary>
    public static bool Boolean(JsonElement element, string name, bool fallback = false) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value)
            ? value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => fallback,
            }
            : fallback;

    /// <summary>An integer member, or <c>null</c>.</summary>
    public static long? Int64(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value)
        && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number)
            ? number
            : null;

    /// <summary>An object member, or <c>null</c>.</summary>
    public static JsonElement? Child(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Object
            ? value
            : null;

    /// <summary>An array member, or an empty sequence.</summary>
    public static IEnumerable<JsonElement> Array(JsonElement element, string name)
    {
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in value.EnumerateArray())
            {
                yield return item;
            }
        }
    }

    /// <summary>A time stamp member (<c>2015-05-12T15:50:38Z</c>) as UTC, or <c>null</c>.</summary>
    public static DateTimeOffset? Time(JsonElement element, string name) =>
        String(element, name) is { } text
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset value)
            ? value
            : null;

    /// <summary>Writes a time stamp in the format of the service: whole seconds, UTC, with a trailing <c>Z</c>.</summary>
    public static void WriteTime(Utf8JsonWriter writer, string name, DateTimeOffset value) =>
        writer.WriteString(name, value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));

    /// <summary>Writes a union value without payload: <c>{".tag": "..."}</c>.</summary>
    public static void WriteTag(Utf8JsonWriter writer, string name, string tag)
    {
        writer.WriteStartObject(name);
        writer.WriteString(".tag", tag);
        writer.WriteEndObject();
    }

    /// <summary>Parses a document and returns a detached copy of its root.</summary>
    public static JsonElement Parse(ReadOnlySpan<byte> utf8)
    {
        var reader = new Utf8JsonReader(utf8);
        return JsonElement.ParseValue(ref reader);
    }

    /// <summary>Parses the text of a <c>Dropbox-API-Result</c> header.</summary>
    public static JsonElement ParseHeader(string text) => Parse(Encoding.UTF8.GetBytes(text));
}
