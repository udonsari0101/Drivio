using Drivio.Core.Storage;

namespace Drivio.Providers.OpenDrive;

/// <summary>What a handle of this provider names.</summary>
internal enum OpenDriveItemType
{
    /// <summary>Not a handle of this provider.</summary>
    Invalid = 0,

    /// <summary>A live folder (<c>d:</c>).</summary>
    Folder,

    /// <summary>A live file (<c>f:</c>).</summary>
    File,

    /// <summary>A folder in the trash (<c>td:</c>).</summary>
    TrashedFolder,

    /// <summary>A file in the trash (<c>tf:</c>).</summary>
    TrashedFile,
}

/// <summary>
/// The handles of the provider. Files and folders are separate kinds of object in the service, with ids of
/// their own and endpoints of their own, so a handle carries the kind: <c>d:&lt;FolderID&gt;</c> for a
/// folder, <c>f:&lt;FileId&gt;</c> for a file, and <c>td:</c> / <c>tf:</c> for the entries of the trash. The
/// account's root folder is <c>d:0</c>. Ids are kept exactly as the service writes them.
/// </summary>
internal static class OpenDriveIds
{
    private const string FolderPrefix = "d:";
    private const string FilePrefix = "f:";
    private const string TrashedFolderPrefix = "td:";
    private const string TrashedFilePrefix = "tf:";

    /// <summary>The handle of the account's root folder.</summary>
    public static ItemId Root { get; } = new(FolderPrefix + OpenDriveConstants.RootFolderId);

    public static ItemId Folder(string id) => new(FolderPrefix + Check(id));

    public static ItemId File(string id) => new(FilePrefix + Check(id));

    public static ItemId TrashedFolder(string id) => new(TrashedFolderPrefix + Check(id));

    public static ItemId TrashedFile(string id) => new(TrashedFilePrefix + Check(id));

    /// <summary>Whether the handle is the root folder.</summary>
    public static bool IsRoot(ItemId id) => id == Root;

    /// <summary>Splits a handle into its kind and the service's id.</summary>
    public static (OpenDriveItemType Type, string Id) Parse(ItemId handle)
    {
        string text = handle.Value;
        if (Take(text, TrashedFolderPrefix) is { } trashedFolder)
        {
            return (OpenDriveItemType.TrashedFolder, trashedFolder);
        }

        if (Take(text, TrashedFilePrefix) is { } trashedFile)
        {
            return (OpenDriveItemType.TrashedFile, trashedFile);
        }

        if (Take(text, FolderPrefix) is { } folder)
        {
            return (OpenDriveItemType.Folder, folder);
        }

        if (Take(text, FilePrefix) is { } file)
        {
            return (OpenDriveItemType.File, file);
        }

        return (OpenDriveItemType.Invalid, string.Empty);
    }

    /// <summary>The service's id of a live folder handle; <c>null</c> for anything else.</summary>
    public static string? FolderId(ItemId handle) =>
        Parse(handle) is (OpenDriveItemType.Folder, string id) ? id : null;

    /// <summary>The service's id of a live file handle; <c>null</c> for anything else.</summary>
    public static string? FileId(ItemId handle) =>
        Parse(handle) is (OpenDriveItemType.File, string id) ? id : null;

    private static string? Take(string text, string prefix) =>
        text.Length > prefix.Length && text.StartsWith(prefix, StringComparison.Ordinal) ? text[prefix.Length..] : null;

    private static string Check(string id)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        return id;
    }
}
