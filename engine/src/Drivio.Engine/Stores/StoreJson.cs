using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Drivio.Engine.Stores;

/// <summary>The JSON conventions of the configuration documents: C# member names, enumerations as names, indented, tolerant when read.</summary>
internal static class StoreJson
{
    /// <summary>The name of the schema-version member of every document and every drive entry.</summary>
    public const string SchemaVersionProperty = "SchemaVersion";

    /// <summary>Options for reading and writing the documents.</summary>
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    /// <summary>Options for parsing a document into nodes.</summary>
    public static JsonDocumentOptions DocumentOptions { get; } = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
        MaxDepth = 64,
    };

    /// <summary>Options for nodes: member names compared ignoring case, as for deserialisation.</summary>
    public static JsonNodeOptions NodeOptions { get; } = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Parses the bytes of a document into its root object.</summary>
    /// <exception cref="JsonException">The bytes are not JSON or the root is not an object.</exception>
    public static JsonObject ParseObject(ReadOnlySpan<byte> utf8)
    {
        if (utf8.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            utf8 = utf8[3..];
        }

        JsonNode? node = JsonNode.Parse(utf8, NodeOptions, DocumentOptions);
        return node as JsonObject ?? throw new JsonException("The document is not a JSON object.");
    }

    /// <summary>Reads the schema version of a document or entry; a missing member counts as version 1, the first.</summary>
    /// <returns>The version, or <see langword="null"/> when the member is present but not an integer.</returns>
    public static int? GetSchemaVersion(JsonObject node)
    {
        if (!node.TryGetPropertyValue(SchemaVersionProperty, out JsonNode? value) || value is null)
        {
            return 1;
        }

        return value is JsonValue scalar && scalar.TryGetValue(out int version) ? version : null;
    }

    /// <summary>Sets the schema version of a document or entry, replacing a member of any spelling.</summary>
    public static void SetSchemaVersion(JsonObject node, int version)
    {
        string? existing = node.Select(pair => pair.Key).FirstOrDefault(key => string.Equals(key, SchemaVersionProperty, StringComparison.OrdinalIgnoreCase));
        if (existing is not null && !string.Equals(existing, SchemaVersionProperty, StringComparison.Ordinal))
        {
            node.Remove(existing);
        }

        node[SchemaVersionProperty] = version;
    }

    /// <summary>Serialises a node into the bytes of a document (UTF-8 without byte-order mark).</summary>
    public static byte[] ToBytes(JsonNode node) => JsonSerializer.SerializeToUtf8Bytes(node, Options);

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.General)
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        options.Converters.Add(new JsonStringEnumConverter());
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}
