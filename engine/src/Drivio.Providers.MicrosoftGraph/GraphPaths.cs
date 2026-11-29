using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.MicrosoftGraph;

/// <summary>Building API paths and opaque tokens.</summary>
internal static class GraphPaths
{
    /// <summary>
    /// Escapes one path segment (an id or a name) the way the service's documentation asks for path-based
    /// addressing: every UTF-8 byte except the unreserved characters and <c>!'()*</c> is percent-encoded.
    /// </summary>
    public static string Segment(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var builder = new StringBuilder(text.Length + 8);
        Span<byte> bytes = stackalloc byte[4];
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (rune.IsAscii && IsLiteral((char)rune.Value))
            {
                builder.Append((char)rune.Value);
                continue;
            }

            int count = rune.EncodeToUtf8(bytes);
            for (int i = 0; i < count; i++)
            {
                builder.Append('%').Append(((int)bytes[i]).ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        return builder.ToString();
    }

    /// <summary>The path of a child by name, relative to its parent: <c>drives/{d}/items/{parent}:/{name}:</c>.</summary>
    public static string ChildPath(GraphRef parent, string name) => parent.Path + ":/" + Segment(name) + ":";

    /// <summary>The <c>@microsoft.graph.conflictBehavior</c> value of a conflict policy.</summary>
    public static string ConflictBehavior(ConflictPolicy policy) => policy switch
    {
        ConflictPolicy.Replace => "replace",
        ConflictPolicy.Rename => "rename",
        _ => "fail",
    };

    /// <summary>A time as the service expects it in <c>fileSystemInfo</c>: UTC with whole seconds.</summary>
    public static string Time(DateTimeOffset time)
    {
        DateTime utc = time.UtcDateTime;
        utc = new DateTime(utc.Ticks - (utc.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc);
        return utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Packs a continuation of a listing: the folder it belongs to and the service's next-page link.</summary>
    public static string PackToken(ItemId folder, Uri nextLink)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("f", folder.Value);
            writer.WriteString("u", nextLink.AbsoluteUri);
            writer.WriteEndObject();
        }

        return Base64Url.EncodeToString(buffer.ToArray());
    }

    /// <summary>Unpacks a continuation token; <c>null</c> when it is malformed or belongs to another folder.</summary>
    public static Uri? UnpackToken(string token, ItemId folder)
    {
        try
        {
            byte[] bytes = Base64Url.DecodeFromChars(token);
            using JsonDocument document = JsonDocument.Parse(bytes);
            if (document.RootElement.GetString("f") is not { } owner || !string.Equals(owner, folder.Value, StringComparison.Ordinal))
            {
                return null;
            }

            return GraphJson.TryUri(document.RootElement.GetString("u"));
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            return null;
        }
    }

    private static bool IsLiteral(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~' or '!' or '\'' or '(' or ')' or '*';
}
