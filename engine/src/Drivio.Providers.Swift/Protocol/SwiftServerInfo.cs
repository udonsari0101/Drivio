using System.Text.Json;

namespace Drivio.Providers.Swift.Protocol;

/// <summary>
/// What the cluster publishes about itself in its discovery document (<c>GET /info</c>): object and listing
/// limits, whether static large objects and bulk deletes are offered, and their limits. When the document is
/// not published, the documented defaults apply and the two optional middlewares are assumed (static large
/// objects) or probed on first use (bulk delete).
/// </summary>
internal sealed record SwiftServerInfo
{
    /// <summary>The values used when the cluster publishes nothing.</summary>
    public static SwiftServerInfo Unknown { get; } = new()
    {
        Published = false,
        StaticLargeObjects = true,
        MinSegmentSize = SwiftConstants.ConservativeMinSegmentSize,
        BulkDelete = null,
    };

    /// <summary>Whether the values come from the cluster's own document.</summary>
    public bool Published { get; init; }

    /// <summary>Largest object one PUT stores.</summary>
    public long MaxFileSize { get; init; } = SwiftConstants.DefaultMaxFileSize;

    /// <summary>Largest page of a listing.</summary>
    public int ListingLimit { get; init; } = SwiftConstants.DefaultListingLimit;

    /// <summary>Longest object name in UTF-8 bytes.</summary>
    public int MaxObjectNameBytes { get; init; } = SwiftConstants.DefaultMaxObjectNameBytes;

    /// <summary>Whether static large objects (manifest of segments) can be created.</summary>
    public bool StaticLargeObjects { get; init; }

    /// <summary>Most segments of one manifest.</summary>
    public int MaxManifestSegments { get; init; } = SwiftConstants.DefaultMaxManifestSegments;

    /// <summary>Smallest segment except the last.</summary>
    public long MinSegmentSize { get; init; } = 1;

    /// <summary>Whether bulk deletes are offered; <c>null</c> when not known yet.</summary>
    public bool? BulkDelete { get; init; }

    /// <summary>Most objects one bulk delete names.</summary>
    public int MaxDeletesPerRequest { get; init; } = SwiftConstants.DefaultMaxDeletesPerRequest;

    /// <summary>
    /// Reads the discovery document. Unknown members are ignored; members of the wrong type keep their defaults.
    /// </summary>
    /// <exception cref="JsonException">The text is not a JSON object.</exception>
    public static SwiftServerInfo Parse(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("The discovery document is not a JSON object.");
        }

        var info = new SwiftServerInfo { Published = true };
        if (root.TryGetProperty("swift", out JsonElement swift) && swift.ValueKind == JsonValueKind.Object)
        {
            info = info with
            {
                MaxFileSize = Positive(swift, "max_file_size", info.MaxFileSize),
                ListingLimit = (int)Math.Min(int.MaxValue, Positive(swift, "container_listing_limit", info.ListingLimit)),
                MaxObjectNameBytes = (int)Math.Min(int.MaxValue, Positive(swift, "max_object_name_length", info.MaxObjectNameBytes)),
            };
        }

        if (root.TryGetProperty("slo", out JsonElement slo) && slo.ValueKind == JsonValueKind.Object)
        {
            info = info with
            {
                StaticLargeObjects = true,
                MaxManifestSegments = (int)Math.Min(int.MaxValue, Positive(slo, "max_manifest_segments", info.MaxManifestSegments)),
                MinSegmentSize = Positive(slo, "min_segment_size", 1),
            };
        }

        if (root.TryGetProperty("bulk_delete", out JsonElement bulk) && bulk.ValueKind == JsonValueKind.Object)
        {
            info = info with
            {
                BulkDelete = true,
                MaxDeletesPerRequest = (int)Math.Min(int.MaxValue, Positive(bulk, "max_deletes_per_request", info.MaxDeletesPerRequest)),
            };
        }
        else
        {
            info = info with { BulkDelete = false };
        }

        return info;
    }

    private static long Positive(JsonElement parent, string name, long fallback) =>
        parent.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number) && number > 0
            ? number
            : fallback;
}
