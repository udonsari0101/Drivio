using Drivio.Core.Engine;
using Drivio.Core.Storage;
using Drivio.Ipc.Messages;

namespace Drivio.ShellExtension.Shell;

/// <summary>Where a menu was asked for.</summary>
internal enum SelectionMode
{
    /// <summary>The context menu of selected items.</summary>
    Items = 0,

    /// <summary>The context menu of a folder's background.</summary>
    Background = 1,

    /// <summary>The menu (or the default action) of a drag-and-drop.</summary>
    DragDrop = 2,
}

/// <summary>Which way a drag-and-drop goes.</summary>
internal enum DropKind
{
    /// <summary>Not a drag-and-drop, or one the product does not handle.</summary>
    None = 0,

    /// <summary>Both ends on the same drive: copy or move inside the storage.</summary>
    Internal = 1,

    /// <summary>Local items onto a drive.</summary>
    Upload = 2,

    /// <summary>Items of a drive onto a local folder.</summary>
    Download = 3,
}

/// <summary>
/// A selection Explorer handed over, classified (EXP-002): the file and folder counts, the drive of the
/// product it belongs to, and - for a drag-and-drop - which way it goes. Mixed or unrelated selections have no
/// classification; the extension then adds nothing.
/// </summary>
internal sealed record Selection
{
    /// <summary>Where the menu was asked for.</summary>
    public required SelectionMode Mode { get; init; }

    /// <summary>The selected (or dragged) items, normalised. Empty for a background menu.</summary>
    public required IReadOnlyList<string> Items { get; init; }

    /// <summary>The folder of a background menu, or the drop target; otherwise <see langword="null"/>.</summary>
    public string? Folder { get; init; }

    /// <summary>The marker of the drive the request goes to (for an upload the target's, for a download the source's).</summary>
    public required ShellMarker Marker { get; init; }

    /// <summary>The number of selected files.</summary>
    public int FileCount { get; init; }

    /// <summary>The number of selected folders.</summary>
    public int FolderCount { get; init; }

    /// <summary>True when the one selected folder, or the background's folder, is the drive's root.</summary>
    public bool IsRoot { get; init; }

    /// <summary>True when the selection is exactly one internet shortcut (a <c>.url</c> file).</summary>
    public bool IsUrlFile { get; init; }

    /// <summary>Which way a drag-and-drop goes; <see cref="DropKind.None"/> for menus.</summary>
    public DropKind Drop { get; init; }

    /// <summary>The effects the drag source allows; <see cref="ItemDropEffects.None"/> for menus.</summary>
    public ItemDropEffects AllowedEffects { get; init; }

    /// <summary>The kinds of selection the entries must apply to (<see cref="ItemMenuEntry.Targets"/>).</summary>
    public CommandTargets Targets
    {
        get
        {
            if (Mode == SelectionMode.Background || Items.Count == 0)
            {
                return IsRoot ? CommandTargets.RootFolder : CommandTargets.SingleFolder;
            }

            if (Items.Count == 1)
            {
                if (FolderCount == 1)
                {
                    return IsRoot ? CommandTargets.RootFolder : CommandTargets.SingleFolder;
                }

                CommandTargets single = CommandTargets.SingleFile | CommandTargets.NativeDocument;
                return IsUrlFile ? single | CommandTargets.UrlFile : single;
            }

            return FolderCount == 0 ? CommandTargets.MultipleFiles
                : FileCount == 0 ? CommandTargets.MultipleFolders
                : CommandTargets.Mixed;
        }
    }

    /// <summary>The pipe of the drive the request goes to.</summary>
    public string PipeName => Marker.PipeName;

    /// <summary>The largest number of items whose kind (file or folder) is looked up; beyond it items count as files.</summary>
    internal const int MaxKindLookups = 2000;

    /// <summary>Classifies what Explorer handed over.</summary>
    /// <param name="mode">Where the menu was asked for.</param>
    /// <param name="folder">The background folder or the drop target; <see langword="null"/> for a menu on items.</param>
    /// <param name="items">The selected or dragged items as Explorer gave them.</param>
    /// <param name="allowedEffects">The effects the drag source allows (drag-and-drop only).</param>
    /// <param name="readMarker">Reads the marker of a folder.</param>
    /// <param name="isFolder">Tells whether an item is a folder.</param>
    /// <returns>The classification, or <see langword="null"/> when the product has nothing to offer for it.</returns>
    public static Selection? Classify(
        SelectionMode mode,
        string? folder,
        IReadOnlyList<string> items,
        ItemDropEffects allowedEffects,
        Func<string, ShellMarker?> readMarker,
        Func<string, bool> isFolder)
    {
        string? target = ShellPath.Normalise(folder);
        var paths = new List<string>(items.Count);
        foreach (string item in items)
        {
            string? normalised = ShellPath.Normalise(item);
            if (normalised is null)
            {
                return null;
            }

            paths.Add(normalised);
        }

        switch (mode)
        {
            case SelectionMode.Background:
            {
                if (target is null || readMarker(target) is not { } marker)
                {
                    return null;
                }

                return new Selection
                {
                    Mode = mode,
                    Items = [],
                    Folder = target,
                    Marker = marker,
                    FolderCount = 1,
                    IsRoot = ShellPath.IsRoot(target, marker.Capabilities.Roots),
                };
            }

            case SelectionMode.Items:
            {
                if (paths.Count == 0 || MarkerOfItems(paths, readMarker) is not { } marker)
                {
                    return null;
                }

                (int files, int folders) = Count(paths, isFolder);
                return new Selection
                {
                    Mode = mode,
                    Items = paths,
                    Marker = marker,
                    FileCount = files,
                    FolderCount = folders,
                    IsRoot = paths.Count == 1 && ShellPath.IsRoot(paths[0], marker.Capabilities.Roots),
                    IsUrlFile = paths.Count == 1 && !isFolder(paths[0])
                        && paths[0].EndsWith(".url", StringComparison.OrdinalIgnoreCase),
                };
            }

            case SelectionMode.DragDrop:
            {
                if (paths.Count == 0 || target is null)
                {
                    return null;
                }

                ShellMarker? targetMarker = readMarker(target);
                ShellMarker? sourceMarker = MarkerOfItems(paths, readMarker);
                DropKind drop;
                ShellMarker marker;
                if (targetMarker is not null && sourceMarker is not null)
                {
                    if (targetMarker.DriveId != sourceMarker.DriveId)
                    {
                        return null; // Between two drives: Explorer's own copy.
                    }

                    drop = DropKind.Internal;
                    marker = targetMarker;
                }
                else if (targetMarker is not null)
                {
                    if (paths.Exists(path => ShellPath.IsOnDrive(path, targetMarker.Capabilities.Roots)) || paths.Exists(path => readMarker(ParentOrSelf(path)) is not null))
                    {
                        return null; // Some sources are on a drive of the product after all: mixed.
                    }

                    drop = DropKind.Upload;
                    marker = targetMarker;
                }
                else if (sourceMarker is not null)
                {
                    drop = DropKind.Download;
                    marker = sourceMarker;
                }
                else
                {
                    return null;
                }

                (int files, int folders) = Count(paths, isFolder);
                return new Selection
                {
                    Mode = mode,
                    Items = paths,
                    Folder = target,
                    Marker = marker,
                    FileCount = files,
                    FolderCount = folders,
                    Drop = drop,
                    AllowedEffects = allowedEffects == ItemDropEffects.None ? ItemDropEffects.Copy | ItemDropEffects.Move : allowedEffects,
                    IsRoot = ShellPath.IsRoot(target, marker.Capabilities.Roots),
                };
            }

            default:
                return null;
        }
    }

    /// <summary>The marker of the drive all items lie on, or <see langword="null"/> when they are not all on one drive of the product.</summary>
    private static ShellMarker? MarkerOfItems(List<string> paths, Func<string, ShellMarker?> readMarker)
    {
        ShellMarker? marker = readMarker(ParentOrSelf(paths[0]));
        if (marker is null)
        {
            return null;
        }

        foreach (string path in paths)
        {
            if (!ShellPath.IsOnDrive(path, marker.Capabilities.Roots))
            {
                return null;
            }
        }

        return marker;
    }

    private static string ParentOrSelf(string path) => ShellPath.Parent(path) ?? path;

    private static (int Files, int Folders) Count(List<string> paths, Func<string, bool> isFolder)
    {
        int folders = 0;
        int looked = Math.Min(paths.Count, MaxKindLookups);
        for (int index = 0; index < looked; index++)
        {
            if (isFolder(paths[index]))
            {
                folders++;
            }
        }

        return (paths.Count - folders, folders);
    }

    /// <summary>Tells whether an item is a folder, from the file system; an item that cannot be looked at counts as a file.</summary>
    /// <param name="path">The item.</param>
    /// <returns>True for a folder (or a drive root).</returns>
    public static bool IsFolderOnDisk(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.Directory) != 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }
}
