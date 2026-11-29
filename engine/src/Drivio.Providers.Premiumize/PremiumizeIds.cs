using Drivio.Core.Storage;

namespace Drivio.Providers.Premiumize;

/// <summary>
/// The handles of this provider: <c>d:&lt;id&gt;</c> for a folder, <c>f:&lt;id&gt;</c> for a file, with the
/// service's own identifier. The service needs to know which of the two an id is (folders and files have
/// methods of their own), so the kind is part of the handle. The root folder is <c>d:</c>: the service
/// addresses it by leaving the id out.
/// </summary>
internal static class PremiumizeIds
{
    private const string FolderPrefix = "d:";
    private const string FilePrefix = "f:";

    /// <summary>The handle of the account's root folder.</summary>
    public static ItemId Root { get; } = new(FolderPrefix);

    /// <summary>The handle of a folder; the root when <paramref name="id"/> is empty.</summary>
    public static ItemId Folder(string id) => new(FolderPrefix + id);

    /// <summary>The handle of a file.</summary>
    public static ItemId File(string id)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        return new ItemId(FilePrefix + id);
    }

    /// <summary>The handle of an item of either kind.</summary>
    public static ItemId For(bool isFolder, string id) => isFolder ? Folder(id) : File(id);

    /// <summary>
    /// Splits a handle. <paramref name="id"/> is empty for the root. <c>false</c> for anything this provider did
    /// not hand out (including a file handle without an id).
    /// </summary>
    public static bool TryParse(ItemId item, out bool isFolder, out string id)
    {
        string value = item.Value;
        if (value.StartsWith(FolderPrefix, StringComparison.Ordinal))
        {
            isFolder = true;
            id = value[FolderPrefix.Length..];
            return IsValidId(id, allowEmpty: true);
        }

        if (value.StartsWith(FilePrefix, StringComparison.Ordinal))
        {
            isFolder = false;
            id = value[FilePrefix.Length..];
            return IsValidId(id, allowEmpty: false);
        }

        isFolder = false;
        id = string.Empty;
        return false;
    }

    /// <summary>
    /// Whether text can be an id of the service: not empty (except the root), no control characters and no
    /// white space, so that it cannot change the shape of a request it is put into.
    /// </summary>
    public static bool IsValidId(string? id, bool allowEmpty = false)
    {
        if (string.IsNullOrEmpty(id))
        {
            return allowEmpty && id is not null;
        }

        if (id.Length > 256)
        {
            return false;
        }

        foreach (char c in id)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c))
            {
                return false;
            }
        }

        return true;
    }
}
