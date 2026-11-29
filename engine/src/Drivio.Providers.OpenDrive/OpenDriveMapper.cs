using System.Globalization;
using Drivio.Core.Storage;
using Drivio.Providers.OpenDrive.Api;

namespace Drivio.Providers.OpenDrive;

/// <summary>Turns the service's descriptions of files and folders into <see cref="StorageItem"/>s.</summary>
/// <remarks>
/// <para>
/// A file's <see cref="StorageItem.Version"/> combines the service's version number with the size and the
/// modification time: the version number alone does not change when the account keeps no versions, and the
/// listing carries no content digest. A folder's version is its directory update time, which the service
/// changes whenever a direct child is added, removed or changed (<see cref="ProviderCapabilities.FolderVersion"/>).
/// </para>
/// <para>
/// The MD5 digest (<c>FileHash</c>) is reported by the file calls and the upload, not by the listing.
/// </para>
/// </remarks>
internal static class OpenDriveMapper
{
    /// <summary>The root folder of the account.</summary>
    public static StorageItem Root(long? dirUpdateTime = null) => new()
    {
        Id = OpenDriveIds.Root,
        Name = string.Empty,
        Kind = ItemKind.Folder,
        Version = dirUpdateTime is { } time ? time.ToString(CultureInfo.InvariantCulture) : null,
    };

    public static StorageItem Folder(OdFolder folder, ItemId? parent) => new()
    {
        Id = OpenDriveIds.Folder(folder.Id),
        ParentId = parent ?? (folder.ParentId is { } parentId ? OpenDriveIds.Folder(parentId) : null),
        Name = folder.Name,
        Kind = ItemKind.Folder,
        ModifiedUtc = JsonFields.UnixTime(folder.Modified) ?? JsonFields.UnixTime(folder.Created),
        CreatedUtc = JsonFields.UnixTime(folder.Created),
        Version = folder.DirUpdateTime is { } time ? time.ToString(CultureInfo.InvariantCulture) : null,
        Flags = folder.Access is 1 or 2 ? ItemFlags.Shared : ItemFlags.None,
    };

    public static StorageItem File(OdFile file, ItemId? parent) => new()
    {
        Id = OpenDriveIds.File(file.Id),
        ParentId = parent ?? (file.FolderId is { } folderId ? OpenDriveIds.Folder(folderId) : null),
        Name = file.Name,
        Kind = ItemKind.File,
        Size = file.Size is >= 0 ? file.Size : null,
        ModifiedUtc = JsonFields.UnixTime(file.Modified),
        Version = FileVersion(file),
        Hashes = Md5(file.Hash) is { } md5 ? [new ContentHash(HashAlgorithms.Md5, md5)] : [],
        Flags = (file.Access is 1 or 2 ? ItemFlags.Shared : ItemFlags.None)
            | (file.GroupId != 0 ? ItemFlags.Versioned : ItemFlags.None)
            | (file.ThumbLink is not null ? ItemFlags.HasThumbnail : ItemFlags.None),
        Owner = file.Owner,
    };

    /// <summary>The trash's view of a folder.</summary>
    public static StorageItem TrashedFolder(OdFolder folder) => Folder(folder, null) with
    {
        Id = OpenDriveIds.TrashedFolder(folder.Id),
        ParentId = null,
        Flags = ItemFlags.Trashed,
    };

    /// <summary>The trash's view of a file.</summary>
    public static StorageItem TrashedFile(OdFile file) => File(file, null) with
    {
        Id = OpenDriveIds.TrashedFile(file.Id),
        ParentId = null,
        Flags = ItemFlags.Trashed,
    };

    public static string FileVersion(OdFile file) =>
        string.Create(CultureInfo.InvariantCulture, $"{file.Version ?? "0"}.{file.Size ?? -1}.{file.Modified ?? 0}");

    /// <summary>A digest as lower-case hex, when it looks like an MD5 digest.</summary>
    public static string? Md5(string? hash)
    {
        if (hash is not { Length: 32 } || !hash.All(char.IsAsciiHexDigit))
        {
            return null;
        }

        return hash.ToLowerInvariant();
    }
}
