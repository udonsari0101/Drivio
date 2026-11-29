using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.DirectCloud;

/// <summary>A folder as the service describes it (<c>dir_seq</c>, <c>node</c>, <c>parent_node</c>, <c>name</c>, <c>type</c>, <c>datetime</c>, <c>url</c>).</summary>
internal sealed record DirectCloudFolder(long DirSeq, string Node, string ParentNode, string Name, string? Type, DateTimeOffset? Modified, Uri? WebUrl)
{
    /// <summary>The handle of the folder.</summary>
    public ItemId Id => DirectCloudIds.Folder(DirSeq, Node, ParentNode, Name);

    /// <summary>Whether the folder belongs to the Shared Box (<c>type: shared</c>).</summary>
    public bool IsShared => string.Equals(Type, "shared", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the folder belongs to the personal My Box (<c>type: my</c>).</summary>
    public bool IsPersonal => string.Equals(Type, "my", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reads a folder of a listing or of a details answer; <c>null</c> when a member the handle needs is
    /// missing or unusable. <paramref name="parentNode"/> is used when the entry does not name its parent.
    /// </summary>
    public static DirectCloudFolder? Read(JsonElement entry, string parentNode)
    {
        long? dirSeq = DirectCloudJson.GetInt64(entry, "dir_seq");
        string? node = DirectCloudJson.GetString(entry, "node");
        string? name = DirectCloudJson.GetString(entry, "name");
        string parent = DirectCloudJson.GetString(entry, "parent_node") ?? parentNode;
        if (dirSeq is not { } seq || seq < 0 || string.IsNullOrEmpty(node) || !DirectCloudIds.IsUsablePart(node)
            || string.IsNullOrEmpty(name) || !DirectCloudIds.IsUsablePart(parent))
        {
            return null;
        }

        Uri? web = DirectCloudJson.GetString(entry, "url") is { Length: > 0 } url
            && Uri.TryCreate(url, UriKind.Absolute, out Uri? address)
            && (address.Scheme == Uri.UriSchemeHttps || address.Scheme == Uri.UriSchemeHttp)
            ? address
            : null;
        return new DirectCloudFolder(seq, node, parent, name, DirectCloudJson.GetString(entry, "type"), DirectCloudJson.GetTime(entry, "datetime"), web);
    }

    /// <summary>The folder as a storage item.</summary>
    public StorageItem ToItem(ItemId? parentId) => new()
    {
        Id = Id,
        ParentId = parentId,
        Name = Name,
        Kind = ItemKind.Folder,
        ModifiedUtc = Modified,
        WebUrl = WebUrl,
        Flags = IsShared ? ItemFlags.Shared : ItemFlags.None,
    };
}

/// <summary>A file as the service describes it (<c>file_seq</c>, <c>name</c>, <c>size</c>, <c>datetime</c>, <c>creator</c>), with the node of its folder.</summary>
internal sealed record DirectCloudFile(long FileSeq, string Node, string Name, long? Size, DateTimeOffset? Modified, string? Creator)
{
    /// <summary>The handle of the file.</summary>
    public ItemId Id => DirectCloudIds.File(FileSeq, Node, Name);

    /// <summary>Reads a file of a listing, a details answer or an upload answer; <c>null</c> when <c>file_seq</c> or <c>name</c> is missing.</summary>
    public static DirectCloudFile? Read(JsonElement entry, string node)
    {
        long? fileSeq = DirectCloudJson.GetInt64(entry, "file_seq");
        string? name = DirectCloudJson.GetString(entry, "name");
        if (fileSeq is not { } seq || seq < 0 || string.IsNullOrEmpty(name))
        {
            return null;
        }

        long? size = DirectCloudJson.GetInt64(entry, "size");
        return new DirectCloudFile(seq, node, name, size is >= 0 ? size : null, DirectCloudJson.GetTime(entry, "datetime"), DirectCloudJson.GetString(entry, "creator"));
    }

    /// <summary>The file as a storage item.</summary>
    public StorageItem ToItem(ItemId? parentId) => new()
    {
        Id = Id,
        ParentId = parentId,
        Name = Name,
        Kind = ItemKind.File,
        Size = Size,
        ModifiedUtc = Modified,
        Owner = Creator,
    };
}

/// <summary>A child found by name: a folder or a file.</summary>
internal sealed record DirectCloudChild(DirectCloudFolder? Folder, DirectCloudFile? File)
{
    /// <summary>Whether the child is a folder.</summary>
    public bool IsFolder => Folder is not null;

    /// <summary>The child's name.</summary>
    public string Name => Folder?.Name ?? File!.Name;
}
