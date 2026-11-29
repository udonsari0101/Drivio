using System.Security;
using System.Text;
using System.Xml.Linq;

namespace Drivio.Providers.AzureStorage.Http;

/// <summary>A container of the Blob service or a share of the File service, as listed.</summary>
internal sealed record ContainerEntry(string Name, DateTimeOffset? LastModified, string? ETag, long? QuotaGiB);

/// <summary>A blob as listed (one version of it when versions are listed).</summary>
internal sealed record BlobEntry
{
    public required string Name { get; init; }

    public string? VersionId { get; init; }

    public bool IsCurrentVersion { get; init; }

    public bool Deleted { get; init; }

    public long? Size { get; init; }

    public DateTimeOffset? LastModified { get; init; }

    public DateTimeOffset? CreationTime { get; init; }

    public string? ETag { get; init; }

    public string? ContentType { get; init; }

    public string? ContentMd5 { get; init; }

    public string? AccessTier { get; init; }

    public string? ArchiveStatus { get; init; }

    public string? BlobType { get; init; }

    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
}

/// <summary>One entry of a blob listing: a blob or a prefix ("folder").</summary>
internal readonly record struct BlobListEntry(BlobEntry? Blob, string? Prefix);

/// <summary>A file or directory of a share, as listed.</summary>
internal sealed record FileEntry
{
    public required string Name { get; init; }

    public required bool IsDirectory { get; init; }

    public long? Size { get; init; }

    public DateTimeOffset? CreationTime { get; init; }

    public DateTimeOffset? LastWriteTime { get; init; }

    public DateTimeOffset? LastAccessTime { get; init; }

    public DateTimeOffset? LastModified { get; init; }

    public string? ETag { get; init; }

    public string? Attributes { get; init; }
}

/// <summary>A block of a block list.</summary>
internal readonly record struct BlockEntry(string Name, long Size);

/// <summary>Parsers and builders of the XML documents of the Blob and File services.</summary>
internal static class AzureXml
{
    /// <summary>The entries and the continuation marker of a container or share listing.</summary>
    public static (List<ContainerEntry> Entries, string? NextMarker) ParseContainers(XDocument document, bool shares)
    {
        XElement root = document.Root ?? throw Malformed();
        var entries = new List<ContainerEntry>();
        XElement? list = root.Element(shares ? "Shares" : "Containers");
        foreach (XElement entry in list?.Elements(shares ? "Share" : "Container") ?? [])
        {
            string? name = entry.Element("Name")?.Value;
            if (string.IsNullOrEmpty(name) || entry.Element("Snapshot") is not null || IsTrue(entry.Element("Deleted")))
            {
                continue;
            }

            XElement? properties = entry.Element("Properties");
            entries.Add(new ContainerEntry(
                name,
                AzureValues.ParseHttpDate(properties?.Element("Last-Modified")?.Value),
                AzureValues.NormalizeETag(properties?.Element("Etag")?.Value),
                AzureValues.ParseLong(properties?.Element("Quota")?.Value)));
        }

        return (entries, NextMarker(root));
    }

    /// <summary>The entries (blobs and prefixes, in document order) and the continuation marker of a blob listing.</summary>
    public static (List<BlobListEntry> Entries, string? NextMarker) ParseBlobs(XDocument document)
    {
        XElement root = document.Root ?? throw Malformed();
        var entries = new List<BlobListEntry>();
        foreach (XElement element in root.Element("Blobs")?.Elements() ?? [])
        {
            if (element.Name.LocalName == "BlobPrefix")
            {
                string? prefix = element.Element("Name")?.Value;
                if (!string.IsNullOrEmpty(prefix))
                {
                    entries.Add(new BlobListEntry(null, prefix));
                }
            }
            else if (element.Name.LocalName == "Blob")
            {
                BlobEntry? blob = ParseBlob(element);
                if (blob is not null)
                {
                    entries.Add(new BlobListEntry(blob, null));
                }
            }
        }

        return (entries, NextMarker(root));
    }

    /// <summary>The entries and the continuation marker of a directory listing.</summary>
    public static (List<FileEntry> Entries, string? NextMarker) ParseFiles(XDocument document)
    {
        XElement root = document.Root ?? throw Malformed();
        var entries = new List<FileEntry>();
        foreach (XElement element in root.Element("Entries")?.Elements() ?? [])
        {
            bool directory = element.Name.LocalName == "Directory";
            if (!directory && element.Name.LocalName != "File")
            {
                continue;
            }

            string? name = element.Element("Name")?.Value;
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            XElement? properties = element.Element("Properties");
            entries.Add(new FileEntry
            {
                Name = name,
                IsDirectory = directory,
                Size = directory ? null : AzureValues.ParseLong(properties?.Element("Content-Length")?.Value),
                CreationTime = AzureValues.ParseIsoTime(properties?.Element("CreationTime")?.Value),
                LastWriteTime = AzureValues.ParseIsoTime(properties?.Element("LastWriteTime")?.Value),
                LastAccessTime = AzureValues.ParseIsoTime(properties?.Element("LastAccessTime")?.Value),
                LastModified = AzureValues.ParseHttpDate(properties?.Element("Last-Modified")?.Value),
                ETag = AzureValues.NormalizeETag(properties?.Element("Etag")?.Value),
                Attributes = element.Element("Attributes")?.Value,
            });
        }

        return (entries, NextMarker(root));
    }

    /// <summary>The committed and uncommitted blocks of a block list.</summary>
    public static (List<BlockEntry> Committed, List<BlockEntry> Uncommitted) ParseBlockList(XDocument document)
    {
        XElement root = document.Root ?? throw Malformed();
        return (Blocks(root.Element("CommittedBlocks")), Blocks(root.Element("UncommittedBlocks")));

        static List<BlockEntry> Blocks(XElement? list)
        {
            var blocks = new List<BlockEntry>();
            foreach (XElement block in list?.Elements("Block") ?? [])
            {
                string? name = block.Element("Name")?.Value;
                long? size = AzureValues.ParseLong(block.Element("Size")?.Value);
                if (name is not null && size is { } length)
                {
                    blocks.Add(new BlockEntry(name, length));
                }
            }

            return blocks;
        }
    }

    /// <summary>The <c>ShareUsageBytes</c> of a share statistics document.</summary>
    public static long? ParseShareUsage(XDocument document) =>
        AzureValues.ParseLong(document.Root?.Element("ShareUsageBytes")?.Value);

    /// <summary>The ranges of a range list, as inclusive <c>(start, end)</c> pairs.</summary>
    public static List<(long Start, long End)> ParseRanges(XDocument document)
    {
        var ranges = new List<(long, long)>();
        foreach (XElement range in document.Root?.Elements("Range") ?? [])
        {
            if (AzureValues.ParseLong(range.Element("Start")?.Value) is { } start && AzureValues.ParseLong(range.Element("End")?.Value) is { } end && end >= start)
            {
                ranges.Add((start, end));
            }
        }

        return ranges;
    }

    /// <summary>The body of Put Block List naming the latest uploaded block for each id, in order.</summary>
    public static string BuildBlockList(IEnumerable<string> blockIds)
    {
        var text = new StringBuilder("<?xml version=\"1.0\" encoding=\"utf-8\"?><BlockList>");
        foreach (string id in blockIds)
        {
            text.Append("<Latest>").Append(SecurityElement.Escape(id)).Append("</Latest>");
        }

        return text.Append("</BlockList>").ToString();
    }

    private static BlobEntry? ParseBlob(XElement element)
    {
        string? name = element.Element("Name")?.Value;
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        XElement? properties = element.Element("Properties");
        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (XElement entry in element.Element("Metadata")?.Elements() ?? [])
        {
            metadata[entry.Name.LocalName] = entry.Value;
        }

        return new BlobEntry
        {
            Name = name,
            VersionId = element.Element("VersionId")?.Value,
            IsCurrentVersion = IsTrue(element.Element("IsCurrentVersion")),
            Deleted = IsTrue(element.Element("Deleted")),
            Size = AzureValues.ParseLong(properties?.Element("Content-Length")?.Value),
            LastModified = AzureValues.ParseHttpDate(properties?.Element("Last-Modified")?.Value),
            CreationTime = AzureValues.ParseHttpDate(properties?.Element("Creation-Time")?.Value),
            ETag = AzureValues.NormalizeETag(properties?.Element("Etag")?.Value),
            ContentType = NullIfEmpty(properties?.Element("Content-Type")?.Value),
            ContentMd5 = NullIfEmpty(properties?.Element("Content-MD5")?.Value),
            AccessTier = NullIfEmpty(properties?.Element("AccessTier")?.Value),
            ArchiveStatus = NullIfEmpty(properties?.Element("ArchiveStatus")?.Value),
            BlobType = NullIfEmpty(properties?.Element("BlobType")?.Value),
            Metadata = metadata,
        };
    }

    private static string? NextMarker(XElement root)
    {
        string? marker = root.Element("NextMarker")?.Value;
        return string.IsNullOrEmpty(marker) ? null : marker;
    }

    private static bool IsTrue(XElement? element) =>
        element is not null && string.Equals(element.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase);

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static Drivio.Core.Storage.StorageException Malformed() =>
        new(Drivio.Core.Storage.StorageErrorKind.Transient, "The service answered with an empty document.");
}
