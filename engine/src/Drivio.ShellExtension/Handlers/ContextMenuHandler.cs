using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Ipc;
using Drivio.Ipc.Messages;
using Drivio.ShellExtension.Interop;
using Drivio.ShellExtension.Shell;
using Drivio.ShellExtension.Ui;

namespace Drivio.ShellExtension.Handlers;

/// <summary>
/// The classic context-menu and drag-and-drop handler (EXP-001 .. EXP-009): registered for files, folders,
/// folder backgrounds, drives and internet shortcuts, and as drag-and-drop handler for folders and drives.
/// It adds nothing unless the selection lies on a drive of the product (its marker) whose pipe answers.
/// </summary>
/// <remarks>
/// <para><b>Menus.</b> On selected items and folder backgrounds it draws one sub-menu with the entries the
/// engine composed for the selection, filtered by the kind of the selection, and quick delete. On a
/// right-button drag it draws the quick operations of the drop at the top level. On a plain drop
/// (<c>CMF_DEFAULTONLY</c>) it follows the user's setting (EXP-007): "storage" makes the quick operation the
/// default, "Windows" leaves the drop to Explorer, "ask" asks.</para>
/// <para><b>Explorer's thread.</b> Building a menu costs at most the marker probe and one one-shot request with
/// short time limits; everything the user chooses runs on a thread of its own, unless the caller asked for
/// no user interface (<c>CMIC_MASK_FLAG_NO_UI</c>), in which case it runs at once, silently.</para>
/// </remarks>
[GeneratedComClass]
internal sealed partial class ContextMenuHandler : IShellExtInit, IContextMenu3, IObjectWithSite
{
    private readonly List<MenuItem> _commands = [];
    private string? _folder;
    private List<string> _items = [];
    private ItemDropEffects _effects;
    private Selection? _selection;
    private nint _site;

    /// <summary>The user interface used for invocations with user interface (tests replace it).</summary>
    internal static IShellUi Ui { get; set; } = Win32ShellUi.Instance;

    /// <summary>Replaces the key state of a plain drop (tests); <see langword="null"/> reads the keyboard.</summary>
    internal static Func<(bool Control, bool Shift)>? KeyStateOverride { get; set; }

    /// <summary>The commands drawn by the last <see cref="QueryContextMenu"/>, by command offset (tests and diagnostics).</summary>
    internal IReadOnlyList<MenuItem> Commands => _commands;

    /// <summary>The classified selection of the last <see cref="QueryContextMenu"/>.</summary>
    internal Selection? Selection => _selection;

    /// <inheritdoc />
    public int Initialize(nint folderIdList, nint dataObject, nint progIdKey)
    {
        try
        {
            _folder = Win32.PathOfIdList(folderIdList);
            _items = dataObject != 0 ? DataObjects.ReadPaths(dataObject) : [];
            _effects = dataObject != 0 ? DataObjects.ReadPreferredEffects(dataObject) : ItemDropEffects.None;
            _selection = null;
            _commands.Clear();
            return Win32.S_OK;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return Win32.E_FAIL;
        }
    }

    /// <summary>Initialises the handler from paths instead of a data object (tests and the modern menu).</summary>
    internal void InitializeFrom(string? folder, IReadOnlyList<string> items, ItemDropEffects effects)
    {
        _folder = folder;
        _items = [.. items];
        _effects = effects;
        _selection = null;
        _commands.Clear();
    }

    /// <inheritdoc />
    public int QueryContextMenu(nint menu, uint indexMenu, uint firstCommand, uint lastCommand, uint flags)
    {
        try
        {
            _commands.Clear();
            SelectionMode mode = ModeOf(_folder, _items);
            bool defaultOnly = (flags & Win32.CMF_DEFAULTONLY) != 0;
            if (defaultOnly && mode != SelectionMode.DragDrop)
            {
                return Result(0);
            }

            _selection = Shell.Selection.Classify(mode, _folder, _items, _effects, MarkerReader.Read, Shell.Selection.IsFolderOnDisk);
            if (_selection is null || !ShellPipeClient.Exists(_selection.PipeName))
            {
                // Not a drive of the product, or one whose engine is gone (EXP-002).
                _selection = null;
                return Result(0);
            }

            List<MenuItem> entries = mode == SelectionMode.DragDrop
                ? DropMenu(_selection, defaultOnly)
                : ContextMenu(_selection);
            if (entries.Count == 0)
            {
                return Result(0);
            }

            uint next = firstCommand;
            uint position = indexMenu;
            if (mode == SelectionMode.DragDrop)
            {
                foreach (MenuItem entry in entries)
                {
                    Insert(menu, ref position, entry, ref next, lastCommand);
                }
            }
            else
            {
                var group = new MenuItem { Title = MenuModel.GroupTitle, Children = entries };
                Insert(menu, ref position, group, ref next, lastCommand);
            }

            return Result(next - firstCommand);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _commands.Clear();
            return Result(0);
        }
    }

    /// <inheritdoc />
    public unsafe int InvokeCommand(nint commandInfo)
    {
        try
        {
            if (commandInfo == 0 || _selection is null)
            {
                return Win32.E_INVALIDARG;
            }

            var info = (Win32.CMINVOKECOMMANDINFOEX*)commandInfo;
            nint verb = info->lpVerb;
            bool unicode = (info->fMask & Win32.CMIC_MASK_UNICODE) != 0 && info->cbSize >= (uint)sizeof(Win32.CMINVOKECOMMANDINFOEX);
            if (unicode && (info->lpVerbW >> 16) == 0 && info->lpVerbW != 0)
            {
                verb = info->lpVerbW;
            }

            if ((verb >> 16) != 0)
            {
                return Win32.E_INVALIDARG; // A verb by name: the extension has no canonical verbs.
            }

            int offset = (int)(verb & 0xFFFF);
            if (offset < 0 || offset >= _commands.Count)
            {
                return Win32.E_INVALIDARG;
            }

            return Invoke(_commands[offset], _selection, info->hwnd, (info->fMask & Win32.CMIC_MASK_FLAG_NO_UI) != 0);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return Win32.E_FAIL;
        }
    }

    /// <inheritdoc />
    public int GetCommandString(nuint command, uint type, nint reserved, nint name, uint maxLength) => Win32.E_NOTIMPL;

    /// <inheritdoc />
    public int HandleMenuMsg(uint message, nint wParam, nint lParam) => Win32.S_OK;

    /// <inheritdoc />
    public unsafe int HandleMenuMsg2(uint message, nint wParam, nint lParam, nint result)
    {
        if (result != 0)
        {
            *(nint*)result = 0;
        }

        return Win32.S_OK;
    }

    /// <inheritdoc />
    public int SetSite(nint site)
    {
        if (site != 0)
        {
            Marshal.AddRef(site);
        }

        nint previous = Interlocked.Exchange(ref _site, site);
        if (previous != 0)
        {
            Marshal.Release(previous);
        }

        return Win32.S_OK;
    }

    /// <inheritdoc />
    public int GetSite(in Guid iid, out nint site)
    {
        site = 0;
        nint current = _site;
        return current == 0 ? Win32.E_FAIL : Marshal.QueryInterface(current, iid, out site);
    }

    /// <summary>Runs a chosen entry: at once and silently without user interface, otherwise on a thread of its own.</summary>
    internal static int Invoke(MenuItem item, Selection selection, nint owner, bool noUi)
    {
        if (item.Verb == ItemMenuVerb.None && item.Operation is null)
        {
            return Win32.S_OK; // The placeholder that swallows a cancelled drop.
        }

        if (noUi)
        {
            return VerbRunner.Run(item, selection, owner, new SilentShellUi());
        }

        IShellUi ui = Ui;
        StaThread.Start(() => VerbRunner.Run(item, selection, owner, ui));
        return Win32.S_OK;
    }

    /// <summary>Where a menu was asked for, from what Explorer handed over.</summary>
    internal static SelectionMode ModeOf(string? folder, IReadOnlyList<string> items)
    {
        if (folder is not null && (items.Count == 0
            || (items.Count == 1 && string.Equals(ShellPath.Normalise(items[0]), ShellPath.Normalise(folder), StringComparison.OrdinalIgnoreCase))))
        {
            return SelectionMode.Background;
        }

        return folder is null ? SelectionMode.Items : SelectionMode.DragDrop;
    }

    /// <summary>The entries of a drag-and-drop; for a plain drop only the default entry, decided by the setting.</summary>
    internal static List<MenuItem> DropMenu(Selection selection, bool defaultOnly)
    {
        List<MenuItem> entries = MenuModel.DropEntries(selection);
        if (entries.Count == 0)
        {
            return entries;
        }

        (bool control, bool shift) = KeyStateOverride?.Invoke()
            ?? (Win32.GetKeyState(Win32.VK_CONTROL) < 0, Win32.GetKeyState(Win32.VK_SHIFT) < 0);
        MenuItem? preferred = MenuModel.DefaultDropEntry(entries, selection, control, shift);
        QuickOperationDefaultAction action = selection.Marker.Capabilities.DefaultAction;
        if (!defaultOnly)
        {
            if (preferred is not null && action == QuickOperationDefaultAction.Storage && !MenuModel.UsesExplorerTransfer(selection, preferred.Operation))
            {
                preferred.IsDefault = true;
            }

            return entries;
        }

        if (preferred is null || action == QuickOperationDefaultAction.System || MenuModel.UsesExplorerTransfer(selection, preferred.Operation))
        {
            // Windows owns this drop, including its progress and conflict prompts.
            return [];
        }

        if (action == QuickOperationDefaultAction.Ask)
        {
            switch (Ui.AskDropChoice(Win32.GetForegroundWindow(), preferred.Title))
            {
                case DropChoice.System:
                    return [];
                case DropChoice.Cancel:
                    // A default entry that does nothing: Explorer runs it instead of its own drop.
                    return [new MenuItem { Title = Texts.Get("ui.common.cancel", "Cancel"), Verb = ItemMenuVerb.None, IsDefault = true }];
            }
        }

        preferred.IsDefault = true;
        return [preferred];
    }

    /// <summary>The entries of a menu on items or a background: one round trip for the engine's entries when the marker announces them.</summary>
    internal static List<MenuItem> ContextMenu(Selection selection)
    {
        IReadOnlyList<ItemMenuEntry> engineEntries = [];
        if (selection.Marker.HasCustomMenu)
        {
            var request = new ItemMenuRequest
            {
                Paths = selection.Items.Count > MaxMenuPaths ? [.. selection.Items.Take(MaxMenuPaths)] : selection.Items,
                TargetFolder = selection.Mode == SelectionMode.Background ? selection.Folder : null,
                IsBackground = selection.Mode == SelectionMode.Background,
                TotalCount = selection.Items.Count,
                FileCount = selection.FileCount,
                FolderCount = selection.FolderCount,
            };
            ShellCallResult<ItemMenuResult> result = ShellPipeClient.Call(selection.PipeName, ShellMethods.GetMenu, request, ShellPipeClient.OneShotReplyTimeout);
            if (result.Failure == ShellCallFailure.Unreachable)
            {
                return []; // No live pipe: not (or no longer) a drive of the product (EXP-002 (4)).
            }

            if (result.Value is { Error: null } menu)
            {
                engineEntries = menu.Entries;
            }
        }

        return MenuModel.ContextEntries(selection, engineEntries);
    }

    /// <summary>The most paths a menu request lists; the counts carry the real size.</summary>
    internal const int MaxMenuPaths = 64;

    private unsafe void Insert(nint menu, ref uint position, MenuItem entry, ref uint next, uint last)
    {
        var info = new Win32.MENUITEMINFOW { cbSize = (uint)sizeof(Win32.MENUITEMINFOW) };
        if (entry.IsSeparator)
        {
            info.fMask = Win32.MIIM_FTYPE;
            info.fType = Win32.MFT_SEPARATOR;
            Win32.InsertMenuItem(menu, position++, true, &info);
            return;
        }

        nint subMenu = 0;
        if (entry.IsGroup)
        {
            subMenu = Win32.CreatePopupMenu();
            uint childPosition = 0;
            foreach (MenuItem child in entry.Children)
            {
                Insert(subMenu, ref childPosition, child, ref next, last);
            }
        }
        else if (next > last)
        {
            return; // No command ids left.
        }

        string title = entry.Title.Replace("&", "&&", StringComparison.Ordinal);
        fixed (char* text = title)
        {
            info.fMask = Win32.MIIM_STRING | Win32.MIIM_FTYPE | Win32.MIIM_STATE;
            info.dwTypeData = text;
            info.fState = entry.IsDefault ? Win32.MFS_DEFAULT : 0;
            if (entry.IsGroup)
            {
                info.fMask |= Win32.MIIM_SUBMENU;
                info.hSubMenu = subMenu;
            }
            else
            {
                info.fMask |= Win32.MIIM_ID;
                info.wID = next++;
                _commands.Add(entry);
            }

            if (!Win32.InsertMenuItem(menu, position, true, &info))
            {
                if (subMenu != 0)
                {
                    Win32.DestroyMenu(subMenu);
                }

                return;
            }
        }

        position++;
        if (entry.IsDefault && !entry.IsGroup)
        {
            Win32.SetMenuDefaultItem(menu, info.wID, Win32.MF_BYCOMMAND);
        }
    }

    private static int Result(uint count) => (int)(count & 0xFFFF);
}

/// <summary>What the extension reads from Explorer's data objects.</summary>
internal static unsafe class DataObjects
{
    private const uint DROPEFFECT_COPY = 1;
    private const uint DROPEFFECT_MOVE = 2;
    private const uint DROPEFFECT_LINK = 4;
    private static uint _preferredEffectFormat;

    /// <summary>The file-system paths of a data object (CF_HDROP).</summary>
    public static List<string> ReadPaths(nint dataObject)
    {
        var paths = new List<string>();
        var format = new Win32.FORMATETC { cfFormat = Win32.CF_HDROP, dwAspect = Win32.DVASPECT_CONTENT, lindex = -1, tymed = Win32.TYMED_HGLOBAL };
        Win32.STGMEDIUM medium;
        if (ComCalls.GetData(dataObject, &format, &medium) < 0)
        {
            return paths;
        }

        try
        {
            uint count = Win32.DragQueryFile(medium.unionmember, 0xFFFFFFFF, null, 0);
            for (uint index = 0; index < count; index++)
            {
                uint length = Win32.DragQueryFile(medium.unionmember, index, null, 0);
                if (length == 0)
                {
                    continue;
                }

                char[] buffer = new char[length + 1];
                fixed (char* text = buffer)
                {
                    uint copied = Win32.DragQueryFile(medium.unionmember, index, text, length + 1);
                    paths.Add(new string(text, 0, (int)copied));
                }
            }
        }
        finally
        {
            Win32.ReleaseStgMedium(&medium);
        }

        return paths;
    }

    /// <summary>The effects the source prefers ("Preferred DropEffect"); none when it does not say.</summary>
    public static ItemDropEffects ReadPreferredEffects(nint dataObject)
    {
        if (_preferredEffectFormat == 0)
        {
            _preferredEffectFormat = Win32.RegisterClipboardFormat("Preferred DropEffect");
        }

        var format = new Win32.FORMATETC { cfFormat = (ushort)_preferredEffectFormat, dwAspect = Win32.DVASPECT_CONTENT, lindex = -1, tymed = Win32.TYMED_HGLOBAL };
        Win32.STGMEDIUM medium;
        if (ComCalls.GetData(dataObject, &format, &medium) < 0)
        {
            return ItemDropEffects.None;
        }

        try
        {
            nint data = Win32.GlobalLock(medium.unionmember);
            if (data == 0)
            {
                return ItemDropEffects.None;
            }

            uint effect = *(uint*)data;
            Win32.GlobalUnlock(medium.unionmember);
            ItemDropEffects effects = ItemDropEffects.None;
            if ((effect & DROPEFFECT_COPY) != 0)
            {
                effects |= ItemDropEffects.Copy;
            }

            if ((effect & DROPEFFECT_MOVE) != 0)
            {
                effects |= ItemDropEffects.Move;
            }

            if ((effect & DROPEFFECT_LINK) != 0)
            {
                effects |= ItemDropEffects.Link;
            }

            return effects;
        }
        finally
        {
            Win32.ReleaseStgMedium(&medium);
        }
    }
}
