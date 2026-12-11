using System.Text.Json;
using Drivio.Core.FileSystem;
using Drivio.Core.Storage;
using Drivio.Vfs.Common;

namespace Drivio.Vfs.Metadata;

/// <summary>A complete, crash-safe checkpoint of stable remote metadata and its change-feed position.</summary>
internal sealed record MetadataSnapshot
{
    public const int CurrentFormat = 1;

    public int Format { get; init; } = CurrentFormat;

    public required string DefinitionFingerprint { get; init; }

    public required ItemId RootId { get; init; }

    public string? ChangeCursor { get; init; }

    public required DateTimeOffset SavedUtc { get; init; }

    public required IReadOnlyList<MetadataNodeSnapshot> Nodes { get; init; }
}

/// <summary>A node in a flat checkpoint; parents precede children and indices are unique.</summary>
internal sealed record MetadataNodeSnapshot
{
    public required long Index { get; init; }

    public required long ParentIndex { get; init; }

    public required bool IsDirectory { get; init; }

    public required NodeKind Kind { get; init; }

    public required string Name { get; init; }

    public required string RemoteName { get; init; }

    public required StorageItem Remote { get; init; }

    public NodeAttributes Attributes { get; init; }

    public long Size { get; init; }

    public int? PosixMode { get; init; }

    public DateTimeOffset CreationTime { get; init; }

    public DateTimeOffset LastAccessTime { get; init; }

    public DateTimeOffset LastWriteTime { get; init; }

    public DateTimeOffset ChangeTime { get; init; }

    public NodeFlags Flags { get; init; }

    public bool Listed { get; init; }

    public DateTimeOffset ListedAt { get; init; }

    public TimeSpan ListingLifetime { get; init; }

    public bool ListingStale { get; init; }
}

/// <summary>Reads and atomically replaces one checkpoint in a drive's index area.</summary>
internal static class MetadataSnapshotStore
{
    internal const string FileName = CacheLayout.MetadataSnapshotFileName;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 128 };

    public static MetadataSnapshot? Load(string indexDirectory, string? fingerprint, ItemId rootId)
    {
        if (string.IsNullOrWhiteSpace(fingerprint))
        {
            return null;
        }

        string path = Path.Combine(indexDirectory, FileName);
        foreach (string leftover in Directory.EnumerateFiles(indexDirectory, FileName + ".*.tmp"))
        {
            AtomicFile.TryDelete(leftover);
        }

        MetadataSnapshot? snapshot = AtomicFile.ReadJson<MetadataSnapshot>(path, Json);
        if (snapshot is not null
            && snapshot.Format == MetadataSnapshot.CurrentFormat
            && snapshot.DefinitionFingerprint == fingerprint
            && snapshot.RootId == rootId
            && snapshot.Nodes is { Count: > 0 })
        {
            return snapshot;
        }

        if (File.Exists(path))
        {
            AtomicFile.TryDelete(path);
        }

        return null;
    }

    public static void Save(string indexDirectory, MetadataSnapshot snapshot) =>
        AtomicFile.WriteJson(Path.Combine(indexDirectory, FileName), snapshot, Json);

    public static void Drop(string indexDirectory) =>
        AtomicFile.TryDelete(Path.Combine(indexDirectory, FileName));
}
