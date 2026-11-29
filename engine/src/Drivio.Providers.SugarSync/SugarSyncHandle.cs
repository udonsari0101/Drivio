using Drivio.Core.Storage;

namespace Drivio.Providers.SugarSync;

/// <summary>Whose item a handle names: the account's own, or one reached through a folder another user shared.</summary>
internal enum ShareMode
{
    /// <summary>An item of the signed-in account.</summary>
    Own = 0,

    /// <summary>An item inside a received share that may only be read.</summary>
    ReadOnly = 1,

    /// <summary>An item inside a received share that may be changed.</summary>
    ReadWrite = 2,
}

/// <summary>
/// The handle of one item. The service addresses everything by resource addresses on its API host
/// (<c>https://api.sugarsync.com/file/:sc:566494:6552993_66025</c>); a handle keeps the path of that address,
/// which stays the same across renames and moves, and - for items reached through a received share - the
/// share's permission, so that what the account may do is known without asking the service again:
/// <c>/folder/:sc:566494:5</c> for an own item, <c>ro|/folder/...</c> and <c>rw|/folder/...</c> for items of
/// read-only and writable received shares. The top level of the drive, which has no resource, is
/// <see cref="SugarSyncConstants.RootHandle"/>.
/// </summary>
internal readonly record struct SugarSyncHandle(string Path, ShareMode Mode)
{
    private const string ReadOnlyPrefix = "ro|";
    private const string ReadWritePrefix = "rw|";

    /// <summary>The handle of the drive's top level.</summary>
    public static SugarSyncHandle Root { get; } = new(string.Empty, ShareMode.Own);

    /// <summary>The handle of the drive's top level as an item id.</summary>
    public static ItemId RootId { get; } = new(SugarSyncConstants.RootHandle);

    /// <summary>Whether this is the drive's top level.</summary>
    public bool IsRoot => Path.Length == 0;

    /// <summary>Whether the resource is a file (its address lies below <c>/file/</c>).</summary>
    public bool IsFile => Path.StartsWith("/file/", StringComparison.Ordinal);

    /// <summary>Whether the resource is a folder-like collection.</summary>
    public bool IsFolder => IsRoot || !IsFile;

    /// <summary>Whether the item lies in a folder another user shared with the account.</summary>
    public bool IsShared => Mode != ShareMode.Own;

    /// <summary>The item id of this handle.</summary>
    public ItemId ToItemId() => Mode switch
    {
        _ when IsRoot => RootId,
        ShareMode.ReadOnly => new ItemId(ReadOnlyPrefix + Path),
        ShareMode.ReadWrite => new ItemId(ReadWritePrefix + Path),
        _ => new ItemId(Path),
    };

    /// <summary>The handle of another resource in the same share context.</summary>
    public SugarSyncHandle WithPath(string path) => new(path, Mode);

    /// <summary>Reads an item id this provider issued.</summary>
    /// <exception cref="ArgumentException">The id is empty or was not issued by this provider.</exception>
    public static SugarSyncHandle Parse(ItemId id)
    {
        string value = id.Value;
        if (value.Length == 0)
        {
            throw new ArgumentException("The item handle is empty.", nameof(id));
        }

        if (string.Equals(value, SugarSyncConstants.RootHandle, StringComparison.Ordinal))
        {
            return Root;
        }

        ShareMode mode = ShareMode.Own;
        string path = value;
        if (value.StartsWith(ReadOnlyPrefix, StringComparison.Ordinal))
        {
            mode = ShareMode.ReadOnly;
            path = value[ReadOnlyPrefix.Length..];
        }
        else if (value.StartsWith(ReadWritePrefix, StringComparison.Ordinal))
        {
            mode = ShareMode.ReadWrite;
            path = value[ReadWritePrefix.Length..];
        }

        if (path.Length < 2 || path[0] != '/' || path.Contains('?') || path.Contains('#') || path.Contains("//", StringComparison.Ordinal))
        {
            throw new ArgumentException($"'{value}' is not a handle of the SugarSync provider.", nameof(id));
        }

        return new SugarSyncHandle(path, mode);
    }

    /// <inheritdoc />
    public override string ToString() => ToItemId().Value;
}
