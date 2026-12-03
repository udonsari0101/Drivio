using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Storage;

namespace Drivio.ShellExtension.Shell;

/// <summary>One entry the extension draws: a command, a sub-menu or a separator.</summary>
internal sealed class MenuItem
{
    /// <summary>The caption.</summary>
    public string Title { get; init; } = string.Empty;

    /// <summary>What the entry does.</summary>
    public ItemMenuVerb Verb { get; init; }

    /// <summary>The engine's entry behind it; <see langword="null"/> for a built-in entry.</summary>
    public ItemMenuEntry? Entry { get; init; }

    /// <summary>For a built-in entry of a drag-and-drop: the operation it runs.</summary>
    public ItemOperationKind? Operation { get; init; }

    /// <summary>True for a separator line.</summary>
    public bool IsSeparator { get; init; }

    /// <summary>True for the entry a plain drop runs.</summary>
    public bool IsDefault { get; set; }

    /// <summary>The entries of a sub-menu; empty for a command.</summary>
    public List<MenuItem> Children { get; init; } = [];

    /// <summary>True for a sub-menu.</summary>
    public bool IsGroup => Children.Count > 0;

    /// <inheritdoc />
    public override string ToString() => IsSeparator ? "-" : IsGroup ? $"{Title} >" : Title;
}

/// <summary>
/// Composes what the extension draws for a selection (EXP-005, EXP-006): the built-in quick operations from
/// the marker's flags - no round trip - and the entries the engine composed, filtered by the kind of the
/// selection. The extension never decides on its own which storage offers what.
/// </summary>
internal static class MenuModel
{
    /// <summary>The caption of the extension's sub-menu: the product name.</summary>
    public const string GroupTitle = "Drivio";

    private const ItemMenuVerb NoVerb = ItemMenuVerb.None;

    /// <summary>The built-in entries of a drag-and-drop (EXP-006, report section 4.3).</summary>
    /// <param name="selection">A drag-and-drop selection.</param>
    /// <returns>Quick copy (inside the drive or upload), quick copy to this computer (download), quick move; possibly none.</returns>
    public static List<MenuItem> DropEntries(Selection selection)
    {
        DriveItemCapabilities capabilities = selection.Marker.Capabilities;
        bool copy = (selection.AllowedEffects & ItemDropEffects.Copy) != 0;
        bool move = (selection.AllowedEffects & ItemDropEffects.Move) != 0;
        var entries = new List<MenuItem>();
        switch (selection.Drop)
        {
            case DropKind.Internal:
                if (copy && capabilities.CanCopyInternal && !capabilities.IsReadOnly)
                {
                    entries.Add(Builtin(ItemMenuVerb.QuickCopy, ItemOperationKind.Copy));
                }

                if (move && capabilities.CanMove && !capabilities.IsReadOnly)
                {
                    entries.Add(Builtin(ItemMenuVerb.QuickMove, ItemOperationKind.Move));
                }

                break;
            case DropKind.Upload:
                if (copy && capabilities.CanCopyUpload && !capabilities.IsReadOnly)
                {
                    entries.Add(Builtin(ItemMenuVerb.QuickCopy, ItemOperationKind.Upload));
                }

                break;
            case DropKind.Download:
                if (copy && capabilities.CanDownload)
                {
                    entries.Add(Builtin(ItemMenuVerb.QuickDownload, ItemOperationKind.Download));
                }

                break;
        }

        return entries;
    }

    /// <summary>
    /// The entry a plain (left-button) drop runs, given the keys held: Ctrl asks for a copy, Shift for a move;
    /// without keys a drop inside the drive moves (Explorer's rule for one volume) and any other drop copies.
    /// </summary>
    /// <param name="entries">The built-in entries of the drop.</param>
    /// <param name="selection">The drop.</param>
    /// <param name="control">True while Ctrl is held.</param>
    /// <param name="shift">True while Shift is held.</param>
    /// <returns>The entry, or <see langword="null"/> when none matches the effect.</returns>
    public static MenuItem? DefaultDropEntry(List<MenuItem> entries, Selection selection, bool control, bool shift)
    {
        if (control && shift)
            return null; // Explorer creates a shortcut.

        ItemOperationKind wanted = selection.Drop switch
        {
            DropKind.Internal => control ? ItemOperationKind.Copy : shift ? ItemOperationKind.Move
                : (selection.AllowedEffects & ItemDropEffects.Move) != 0 ? ItemOperationKind.Move : ItemOperationKind.Copy,
            DropKind.Upload => ItemOperationKind.Upload,
            _ => ItemOperationKind.Download,
        };

        if (selection.Drop == DropKind.Upload && shift && !control)
        {
            return null; // A move from a local folder is not a quick operation; Explorer keeps it.
        }

        return entries.Find(entry => entry.Operation == wanted);
    }

    /// <summary>Engines without a safe server-first handoff leave the whole interactive transfer to Windows.</summary>
    public static bool UsesExplorerTransfer(Selection selection, ItemOperationKind? kind) =>
        kind is ItemOperationKind.Copy or ItemOperationKind.Move
        && selection.Marker.Capabilities.ConflictPolicy == QuickOperationConflictPolicy.Ask
        && !selection.Marker.Capabilities.CanDeferExplorerConflicts;

    /// <summary>The menu of selected items or of a folder's background: the engine's entries for the selection, then quick delete.</summary>
    /// <param name="selection">The selection.</param>
    /// <param name="engineEntries">The entries the engine composed; empty when it was not asked or did not answer.</param>
    /// <returns>The entries to draw inside the extension's sub-menu; possibly none.</returns>
    public static List<MenuItem> ContextEntries(Selection selection, IReadOnlyList<ItemMenuEntry> engineEntries)
    {
        CommandTargets targets = selection.Targets;
        List<MenuItem> entries = Convert(engineEntries, targets);
        DriveItemCapabilities capabilities = selection.Marker.Capabilities;
        if (selection.Mode == SelectionMode.Items && selection.Items.Count > 0 && capabilities.CanDelete && !capabilities.IsReadOnly && !selection.IsRoot)
        {
            if (entries.Count > 0)
            {
                entries.Add(new MenuItem { IsSeparator = true });
            }

            entries.Add(Builtin(ItemMenuVerb.QuickDelete, ItemOperationKind.Delete));
        }

        return Tidy(entries);
    }

    /// <summary>Tells whether an entry applies to a selection of the given kind.</summary>
    /// <param name="entryTargets">The entry's targets.</param>
    /// <param name="selectionTargets">The kind of the selection.</param>
    /// <returns>True when they share a flag.</returns>
    public static bool Applies(CommandTargets entryTargets, CommandTargets selectionTargets) => (entryTargets & selectionTargets) != 0;

    /// <summary>The caption of a built-in verb in the user's language.</summary>
    /// <param name="verb">The verb.</param>
    /// <returns>The caption.</returns>
    public static string BuiltinTitle(ItemMenuVerb verb) => verb switch
    {
        ItemMenuVerb.QuickCopy => Texts.Get(EngineStringKeys.Items.QuickCopy, "Quick copy"),
        ItemMenuVerb.QuickMove => Texts.Get(EngineStringKeys.Items.QuickMove, "Quick move"),
        ItemMenuVerb.QuickDelete => Texts.Get(EngineStringKeys.Items.QuickDelete, "Quick delete"),
        ItemMenuVerb.QuickDownload => Texts.Get(EngineStringKeys.Items.QuickDownload, "Quick copy to this computer"),
        _ => verb.ToString(),
    };

    private static MenuItem Builtin(ItemMenuVerb verb, ItemOperationKind operation) =>
        new() { Title = BuiltinTitle(verb), Verb = verb, Operation = operation };

    private static List<MenuItem> Convert(IReadOnlyList<ItemMenuEntry> source, CommandTargets targets)
    {
        var result = new List<MenuItem>();
        foreach (ItemMenuEntry entry in source)
        {
            switch (entry.Kind)
            {
                case ItemMenuEntryKind.Separator:
                    result.Add(new MenuItem { IsSeparator = true, Verb = NoVerb });
                    break;
                case ItemMenuEntryKind.Group:
                    List<MenuItem> children = Tidy(Convert(entry.Children, targets));
                    if (children.Exists(child => !child.IsSeparator))
                    {
                        result.Add(new MenuItem { Title = TitleOf(entry), Entry = entry, Children = children });
                    }

                    break;
                default:
                    // The quick operations of the marker are drawn by the extension itself.
                    if (entry.Verb is ItemMenuVerb.QuickCopy or ItemMenuVerb.QuickMove or ItemMenuVerb.QuickDelete or ItemMenuVerb.None)
                    {
                        break;
                    }

                    if (Applies(entry.Targets, targets))
                    {
                        result.Add(new MenuItem { Title = TitleOf(entry), Verb = entry.Verb, Entry = entry, IsDefault = false });
                    }

                    break;
            }
        }

        return result;
    }

    private static string TitleOf(ItemMenuEntry entry) =>
        entry.Title ?? Texts.Find(entry.TitleKey) ?? (entry.Verb is ItemMenuVerb.QuickDownload ? BuiltinTitle(entry.Verb) : entry.TitleKey ?? entry.Verb.ToString());

    /// <summary>Removes separators at the start and the end and doubled ones.</summary>
    private static List<MenuItem> Tidy(List<MenuItem> entries)
    {
        var result = new List<MenuItem>(entries.Count);
        foreach (MenuItem entry in entries)
        {
            if (entry.IsSeparator && (result.Count == 0 || result[^1].IsSeparator))
            {
                continue;
            }

            result.Add(entry);
        }

        while (result.Count > 0 && result[^1].IsSeparator)
        {
            result.RemoveAt(result.Count - 1);
        }

        return result;
    }

    /// <summary>The number of command ids a list of entries needs (separators and groups need none).</summary>
    /// <param name="entries">The entries.</param>
    /// <returns>The count.</returns>
    public static int CommandCount(IEnumerable<MenuItem> entries)
    {
        int count = 0;
        foreach (MenuItem entry in entries)
        {
            count += entry.IsGroup ? CommandCount(entry.Children) : entry.IsSeparator ? 0 : 1;
        }

        return count;
    }

    /// <summary>The length rule of EXP-006, checked before anything is sent: the paths of one request may have at most <see cref="IDriveItemService.MaxPathListLength"/> characters in total ("too many items").</summary>
    /// <param name="paths">The paths of a request.</param>
    /// <returns>True when the paths fit one request.</returns>
    public static bool FitsOneRequest(IReadOnlyList<string> paths)
    {
        long total = 0;
        foreach (string path in paths)
        {
            total += path.Length;
        }

        return total <= IDriveItemService.MaxPathListLength;
    }
}
