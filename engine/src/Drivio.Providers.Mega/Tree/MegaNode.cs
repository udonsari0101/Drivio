using System.Text.Json.Nodes;

namespace Drivio.Providers.Mega.Tree;

/// <summary>
/// One node of the account as the provider keeps it: the service's fields with the key and the
/// attributes decrypted. Immutable; a change replaces the node in the tree. The attribute object is never
/// changed after construction (callers clone it before editing).
/// </summary>
internal sealed record MegaNode
{
    /// <summary>The node handle (eight characters).</summary>
    public required string Handle { get; init; }

    /// <summary>The parent handle; <c>null</c> for the account's roots and for the tops of incoming shares whose parent is not visible.</summary>
    public string? Parent { get; init; }

    /// <summary>The node type (<see cref="MegaNodeType"/>).</summary>
    public required int Type { get; init; }

    /// <summary>The user handle of the owner.</summary>
    public string? Owner { get; init; }

    /// <summary>The size of a file in bytes.</summary>
    public long Size { get; init; }

    /// <summary>When the node was created on the service (Unix seconds).</summary>
    public long Timestamp { get; init; }

    /// <summary>The decrypted node key: 32 bytes for files, 16 for folders; <c>null</c> for the roots and for nodes whose key is unknown.</summary>
    public byte[]? Key { get; init; }

    /// <summary>The decrypted name; <c>null</c> for the roots and for nodes that could not be decrypted.</summary>
    public string? Name { get; init; }

    /// <summary>The decrypted attribute object (<c>n</c>, <c>c</c>, <c>rr</c> and whatever other clients keep); read-only by convention.</summary>
    public JsonObject? Attributes { get; init; }

    /// <summary>The modification time from the fingerprint (Unix seconds), when the file has one.</summary>
    public long? ModifiedUnix { get; init; }

    /// <summary>The fingerprint attribute (<c>c</c>), when the file has one.</summary>
    public string? Fingerprint { get; init; }

    /// <summary>The handle of the folder a node in the rubbish bin was deleted from (<c>rr</c>), when recorded.</summary>
    public string? RestoreParent { get; init; }

    /// <summary>The encrypted attributes as the service has them.</summary>
    public string EncryptedAttributes { get; init; } = string.Empty;

    /// <summary>The key field as the service has it (<c>owner:key/share:key</c>).</summary>
    public string EncryptedKey { get; init; } = string.Empty;

    /// <summary>For the top of an incoming share: the user who shared it.</summary>
    public string? ShareUser { get; init; }

    /// <summary>For the top of an incoming share: the access level (0 read-only, 1 read and write, 2 full).</summary>
    public int? ShareAccess { get; init; }

    /// <summary>Whether the node is the top of an outgoing share of the account.</summary>
    public bool IsOutShare { get; init; }

    /// <summary>The public handle of the node's public link, when it has one.</summary>
    public string? PublicHandle { get; init; }

    /// <summary>A file.</summary>
    public bool IsFile => Type == MegaNodeType.File;

    /// <summary>A folder or one of the account's roots.</summary>
    public bool IsContainer => Type != MegaNodeType.File;

    /// <summary>One of the account's roots (cloud drive, inbox, rubbish bin).</summary>
    public bool IsAccountRoot => Type is MegaNodeType.Root or MegaNodeType.Inbox or MegaNodeType.Rubbish;

    /// <summary>Whether the node can be shown: roots always, other nodes when key and name are known.</summary>
    public bool IsUsable => IsAccountRoot || (Key is not null && Name is not null);

    /// <summary>The modification time to report: the fingerprint's, else the creation on the service.</summary>
    public long EffectiveModifiedUnix => ModifiedUnix ?? Timestamp;

    /// <summary>Hides the key.</summary>
    public override string ToString() => $"MegaNode {{ Handle = {Handle}, Type = {Type} }}";
}
