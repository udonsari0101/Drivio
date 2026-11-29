using Drivio.Core.Storage;

namespace Drivio.Providers.GoogleDrive;

/// <summary>What an item handle of this provider stands for.</summary>
internal enum DriveHandleKind
{
    /// <summary>A file, folder or native document, by its Drive file id.</summary>
    File = 0,

    /// <summary>A shortcut: the shortcut's own id for rename, move and delete, the target's id for everything else.</summary>
    Shortcut = 1,

    /// <summary>The synthetic folder that holds the items shared with the account.</summary>
    SharedWithMeRoot = 2,

    /// <summary>The synthetic folder that holds one folder per shared drive.</summary>
    SharedDrivesRoot = 3,
}

/// <summary>
/// The provider's spelling of an <see cref="ItemId"/>. Plain handles are Drive file ids (shared drives are
/// addressed by their drive id, which is also the id of their root folder); a shortcut is
/// <c>shortcutId&gt;targetId</c>, so that reading and listing follow the target while rename, move and delete
/// act on the shortcut; the two synthetic roots start with '@', which no Drive id contains.
/// </summary>
internal readonly record struct DriveHandle(DriveHandleKind Kind, string FileId, string? TargetId)
{
    public const string SharedWithMeRootValue = "@shared-with-me";
    public const string SharedDrivesRootValue = "@shared-drives";
    public const char ShortcutSeparator = '>';

    public static ItemId SharedWithMeRoot { get; } = new(SharedWithMeRootValue);

    public static ItemId SharedDrivesRoot { get; } = new(SharedDrivesRootValue);

    /// <summary>The id whose content and children the handle shows: the target of a shortcut, the file itself otherwise.</summary>
    public string ContentId => TargetId ?? FileId;

    /// <summary>One of the synthetic roots.</summary>
    public bool IsVirtual => Kind is DriveHandleKind.SharedWithMeRoot or DriveHandleKind.SharedDrivesRoot;

    public static ItemId ForFile(string fileId) => new(fileId);

    public static ItemId ForShortcut(string shortcutId, string targetId) => new(shortcutId + ShortcutSeparator + targetId);

    /// <summary>Decodes a handle; <c>false</c> for text this provider never issues.</summary>
    public static bool TryParse(ItemId id, out DriveHandle handle)
    {
        string value = id.Value;
        switch (value)
        {
            case SharedWithMeRootValue:
                handle = new DriveHandle(DriveHandleKind.SharedWithMeRoot, string.Empty, null);
                return true;
            case SharedDrivesRootValue:
                handle = new DriveHandle(DriveHandleKind.SharedDrivesRoot, string.Empty, null);
                return true;
        }

        int separator = value.IndexOf(ShortcutSeparator, StringComparison.Ordinal);
        if (separator > 0)
        {
            string own = value[..separator];
            string target = value[(separator + 1)..];
            if (IsValidFileId(own) && IsValidFileId(target))
            {
                handle = new DriveHandle(DriveHandleKind.Shortcut, own, target);
                return true;
            }
        }
        else if (IsValidFileId(value))
        {
            handle = new DriveHandle(DriveHandleKind.File, value, null);
            return true;
        }

        handle = default;
        return false;
    }

    /// <summary>Decodes a handle or fails as "not found" (a handle of another provider names nothing here).</summary>
    public static DriveHandle Parse(ItemId id) =>
        TryParse(id, out DriveHandle handle) ? handle : throw StorageException.NotFound(id);

    /// <summary>Drive ids consist of letters, digits, '-' and '_'; nothing else may reach a query or a path.</summary>
    public static bool IsValidFileId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 256)
        {
            return false;
        }

        foreach (char c in id)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_')
            {
                return false;
            }
        }

        return true;
    }
}
