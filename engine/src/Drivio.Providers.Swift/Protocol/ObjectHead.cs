using System.Globalization;
using Drivio.Core.Storage;

namespace Drivio.Providers.Swift.Protocol;

/// <summary>The state of one object as a HEAD (or a GET) of it reports.</summary>
internal sealed record ObjectHead
{
    /// <summary>The object name.</summary>
    public required string Name { get; init; }

    /// <summary>The content length; for a large object the length of the assembled content.</summary>
    public long Length { get; init; }

    /// <summary>The entity tag without quotes.</summary>
    public string? ETag { get; init; }

    /// <summary>The store's own modification time, at whole seconds.</summary>
    public DateTimeOffset? LastModified { get; init; }

    /// <summary>The modification time a program gave the object (user metadata), at whole seconds.</summary>
    public DateTimeOffset? KeptModified { get; init; }

    public string? ContentType { get; init; }

    /// <summary>The object is the manifest of a static large object.</summary>
    public bool StaticLargeObject { get; init; }

    /// <summary>The segment prefix of a dynamic large object (<c>container/prefix</c>); <c>null</c> for others.</summary>
    public string? DynamicManifest { get; init; }

    /// <summary>The user metadata headers (<c>X-Object-Meta-*</c>) with their full names.</summary>
    public IReadOnlyDictionary<string, string> UserMetadata { get; init; } = new Dictionary<string, string>();

    /// <summary>The headers a metadata POST would drop unless they are sent again.</summary>
    public IReadOnlyDictionary<string, string> PostHeaders { get; init; } = new Dictionary<string, string>();

    /// <summary>Whether the object is the manifest of a large object of either kind; its entity tag is no MD5 of the content.</summary>
    public bool IsLargeObject => StaticLargeObject || DynamicManifest is not null;

    /// <summary>Whether the object is a folder marker in the older form (a name without '/' and the folder content type).</summary>
    public bool IsDirectoryMarker => SwiftMetadata.IsDirectoryType(ContentType) && Length == 0;

    /// <summary>Reads the headers of a successful HEAD or GET.</summary>
    public static ObjectHead From(HttpResponseMessage response, string name)
    {
        var user = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var post = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, IEnumerable<string>> header in response.Headers.Concat(response.Content.Headers))
        {
            if (header.Key.StartsWith(SwiftConstants.ObjectMetaPrefix, StringComparison.OrdinalIgnoreCase))
            {
                user[header.Key] = string.Join(",", header.Value);
            }
            else if (Array.Exists(SwiftMetadata.PostReplacedHeaders, candidate => string.Equals(candidate, header.Key, StringComparison.OrdinalIgnoreCase)))
            {
                post[header.Key] = string.Join(",", header.Value);
            }
        }

        string? manifest = Get(response, "X-Object-Manifest");
        string? length = Get(response, "Content-Length");
        return new ObjectHead
        {
            Name = name,
            Length = response.Content.Headers.ContentLength
                ?? (long.TryParse(length, NumberStyles.None, CultureInfo.InvariantCulture, out long parsed) ? parsed : 0),
            ETag = SwiftPaths.NormalizeETag(Get(response, "ETag")),
            LastModified = response.Content.Headers.LastModified is { } modified ? SwiftMetadata.TruncateToSeconds(modified.ToUniversalTime()) : null,
            KeptModified = user.TryGetValue(SwiftMetadata.ModifiedTimeHeader, out string? kept) ? SwiftMetadata.ParseModifiedTime(kept) : null,
            ContentType = response.Content.Headers.ContentType?.ToString() ?? Get(response, "Content-Type"),
            StaticLargeObject = string.Equals(Get(response, "X-Static-Large-Object"), "true", StringComparison.OrdinalIgnoreCase),
            DynamicManifest = string.IsNullOrWhiteSpace(manifest) ? null : manifest.Trim(),
            UserMetadata = user,
            PostHeaders = post,
        };
    }

    /// <summary>The value of a response or content header, or <c>null</c>.</summary>
    public static string? Get(HttpResponseMessage response, string name)
    {
        if (response.Headers.TryGetValues(name, out IEnumerable<string>? values)
            || response.Content.Headers.TryGetValues(name, out values))
        {
            return string.Join(",", values);
        }

        return null;
    }

    /// <summary>The item of a file with this state.</summary>
    public StorageItem ToItem(ItemId id) => new()
    {
        Id = id,
        ParentId = SwiftPaths.ParentOf(id),
        Name = SwiftPaths.NameOf(id),
        Kind = ItemKind.File,
        Size = Length,
        ModifiedUtc = KeptModified ?? LastModified,
        Version = ETag,
        ContentVersion = ETag,
        Hashes = !IsLargeObject && SwiftPaths.Md5FromETag(ETag) is { } md5 ? [md5] : [],
        MimeType = string.IsNullOrEmpty(ContentType) ? null : ContentType,
    };
}
