using System.Runtime.InteropServices;
using Drivio.ShellExtension.Interop;
using Drivio.ShellExtension.Shell;

namespace Drivio.ShellExtension.Ui;

/// <summary>One row of a list window: its cells and the object behind it.</summary>
internal sealed record ListRow(IReadOnlyList<string> Cells, object Tag);

/// <summary>One button of a list window.</summary>
/// <param name="Id">The control id (200 and up).</param>
/// <param name="Caption">The caption.</param>
internal sealed record ListButton(int Id, string Caption);

/// <summary>What a list window shows and does: its columns, its rows (loaded from the drive's pipe) and its buttons.</summary>
internal abstract class ListWindowModel
{
    /// <summary>The window title.</summary>
    public abstract string Title { get; }

    /// <summary>The columns: header and width in pixels.</summary>
    public abstract IReadOnlyList<(string Header, int Width)> Columns { get; }

    /// <summary>The buttons besides Refresh and Close.</summary>
    public abstract IReadOnlyList<ListButton> Buttons { get; }

    /// <summary>True when several rows can be selected.</summary>
    public virtual bool MultipleSelection => false;

    /// <summary>Loads the rows.</summary>
    /// <returns>The rows and a status text (empty list, error), or <see langword="null"/> for none.</returns>
    public abstract (IReadOnlyList<ListRow> Rows, string? Status) Load();

    /// <summary>Tells whether a button applies to the selected rows.</summary>
    public abstract bool IsEnabled(int buttonId, IReadOnlyList<ListRow> selected);

    /// <summary>Runs a button on the selected rows; returns true when the list must be loaded again.</summary>
    public abstract bool Run(int buttonId, IReadOnlyList<ListRow> selected, nint window, IShellUi ui);
}

/// <summary>
/// A small window with a list and buttons, used for the version history of a file (EXP-010) and for the
/// trash of a drive. It runs on its own thread with its own message loop and is not modal to Explorer; it
/// closes when the Explorer window it was opened from disappears (every
/// <see cref="Drivio.Ipc.IpcProtocol.ShellOwnerWatchdogMilliseconds"/> ms). One action runs at a time; the
/// list is loaded again after each action.
/// </summary>
internal sealed unsafe class ListWindow(ListWindowModel model, nint explorerWindow, IShellUi ui) : Win32Dialog
{
    private const ushort ListId = 100;
    private const ushort StatusId = 101;
    private const ushort RefreshId = 190;
    private const uint LVM_DELETEALLITEMS = 0x1009;
    private const uint LVM_GETNEXTITEM = 0x100C;
    private const uint LVM_SETEXTENDEDLISTVIEWSTYLE = 0x1036;
    private const uint LVM_INSERTITEMW = 0x104D;
    private const uint LVM_INSERTCOLUMNW = 0x1061;
    private const uint LVM_SETITEMTEXTW = 0x1074;
    private const int LVNI_SELECTED = 0x2;
    private const int LVN_ITEMCHANGED = -101;
    private const uint LVS_EX_FULLROWSELECT = 0x20;
    private const nuint WatchdogTimer = 1;

    private List<ListRow> _rows = [];
    private bool _busy;

    [StructLayout(LayoutKind.Sequential)]
    private struct LvColumn
    {
        public uint Mask;
        public int Format;
        public int Width;
        public char* Text;
        public int TextMax;
        public int SubItem;
        public int Image;
        public int Order;
        public int MinWidth;
        public int DefaultWidth;
        public int IdealWidth;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LvItem
    {
        public uint Mask;
        public int Item;
        public int SubItem;
        public uint State;
        public uint StateMask;
        public char* Text;
        public int TextMax;
        public int Image;
        public nint Param;
        public int Indent;
        public int GroupId;
        public uint Columns;
        public nint ColumnList;
        public nint ColumnFormats;
        public int Group;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyHeader
    {
        public nint From;
        public nuint Id;
        public int Code;
    }

    /// <inheritdoc />
    protected override DialogTemplate CreateTemplate()
    {
        const short Width = 380;
        const short Height = 230;
        var template = new DialogTemplate(model.Title, Width, Height, DialogTemplate.WS_MINIMIZEBOX, DialogTemplate.WS_EX_APPWINDOW);
        uint listStyle = DialogTemplate.LVS_REPORT | DialogTemplate.LVS_SHOWSELALWAYS | DialogTemplate.WS_TABSTOP | DialogTemplate.WS_BORDER
            | (model.MultipleSelection ? 0 : DialogTemplate.LVS_SINGLESEL);
        template.Add("SysListView32", ListId, 6, 6, Width - 12, Height - 48, listStyle);
        template.Add(DialogTemplate.StaticClass, StatusId, string.Empty, 6, Height - 38, Width - 12, 10, DialogTemplate.SS_LEFT | DialogTemplate.SS_NOPREFIX);
        short x = 6;
        foreach (ListButton button in model.Buttons)
        {
            template.Add(DialogTemplate.ButtonClass, (ushort)button.Id, button.Caption, x, Height - 22, 62, 14, DialogTemplate.BS_PUSHBUTTON | DialogTemplate.WS_TABSTOP);
            x += 66;
        }

        template.Add(DialogTemplate.ButtonClass, RefreshId, Texts.Get("ui.common.refresh", "Refresh"), Width - 134, Height - 22, 62, 14, DialogTemplate.BS_PUSHBUTTON | DialogTemplate.WS_TABSTOP);
        template.Add(DialogTemplate.ButtonClass, (ushort)Win32.IDCANCEL, Texts.Get("ui.common.close", "Close"), Width - 68, Height - 22, 62, 14, DialogTemplate.BS_PUSHBUTTON | DialogTemplate.WS_TABSTOP);
        return template;
    }

    /// <inheritdoc />
    protected override void OnInit()
    {
        nint list = Win32.GetDlgItem(Handle, ListId);
        Win32.SendMessage(list, LVM_SETEXTENDEDLISTVIEWSTYLE, (nint)LVS_EX_FULLROWSELECT, (nint)LVS_EX_FULLROWSELECT);
        int index = 0;
        foreach ((string header, int width) in model.Columns)
        {
            fixed (char* text = header)
            {
                var column = new LvColumn { Mask = 0x2 | 0x4 | 0x8, Width = width, Text = text, SubItem = index };
                Win32.SendMessage(list, LVM_INSERTCOLUMNW, index, (nint)(&column));
            }

            index++;
        }

        if (explorerWindow != 0)
        {
            Win32.SetTimer(Handle, WatchdogTimer, (uint)Drivio.Ipc.IpcProtocol.ShellOwnerWatchdogMilliseconds, 0);
        }

        Reload();
    }

    /// <inheritdoc />
    protected override void OnTimer(nuint id)
    {
        if (id == WatchdogTimer && !Win32.IsWindow(explorerWindow))
        {
            Win32.KillTimer(Handle, WatchdogTimer);
            Close(Win32.IDCANCEL);
        }
    }

    /// <inheritdoc />
    protected override void OnNotify(nint header)
    {
        var notify = (NotifyHeader*)header;
        if (notify->Id == ListId && notify->Code == LVN_ITEMCHANGED)
        {
            UpdateButtons();
        }
    }

    /// <inheritdoc />
    protected override bool OnCommand(int id, int code)
    {
        if (id == Win32.IDCANCEL)
        {
            Win32.KillTimer(Handle, WatchdogTimer);
            return false;
        }

        if (_busy)
        {
            SetText(StatusId, Texts.Get(Drivio.Core.Engine.EngineStringKeys.Items.RevisionsBusy, "Another action is still in progress."));
            return true;
        }

        if (id == RefreshId)
        {
            Reload();
            return true;
        }

        if (!model.Buttons.Any(button => button.Id == id))
        {
            return false;
        }

        IReadOnlyList<ListRow> selected = Selected();
        if (!model.IsEnabled(id, selected))
        {
            return true;
        }

        _busy = true;
        SetAllButtons(false);
        nint cursor = Win32.SetCursor(Win32.LoadCursor(0, 32514)); // IDC_WAIT
        bool reload;
        try
        {
            reload = model.Run(id, selected, Handle, ui);
        }
        finally
        {
            Win32.SetCursor(cursor);
            _busy = false;
            SetAllButtons(true);
        }

        if (reload)
        {
            Reload();
        }
        else
        {
            UpdateButtons();
        }

        return true;
    }

    private void Reload()
    {
        SetText(StatusId, Texts.Get("ui.common.loading", "Loading…"));
        nint cursor = Win32.SetCursor(Win32.LoadCursor(0, 32514));
        (IReadOnlyList<ListRow> rows, string? status) = model.Load();
        Win32.SetCursor(cursor);
        _rows = [.. rows];
        nint list = Win32.GetDlgItem(Handle, ListId);
        Win32.SendMessage(list, LVM_DELETEALLITEMS, 0, 0);
        for (int row = 0; row < _rows.Count; row++)
        {
            IReadOnlyList<string> cells = _rows[row].Cells;
            for (int column = 0; column < cells.Count; column++)
            {
                fixed (char* text = cells[column])
                {
                    var item = new LvItem { Mask = 0x1 | (column == 0 ? 0x4u : 0), Item = row, SubItem = column, Text = text, Param = row };
                    Win32.SendMessage(list, column == 0 ? LVM_INSERTITEMW : LVM_SETITEMTEXTW, row, (nint)(&item));
                }
            }
        }

        SetText(StatusId, status ?? string.Empty);
        UpdateButtons();
    }

    private IReadOnlyList<ListRow> Selected()
    {
        var selected = new List<ListRow>();
        nint list = Win32.GetDlgItem(Handle, ListId);
        nint index = -1;
        while ((index = Win32.SendMessage(list, LVM_GETNEXTITEM, index, LVNI_SELECTED)) >= 0)
        {
            if (index < _rows.Count)
            {
                selected.Add(_rows[(int)index]);
            }
        }

        return selected;
    }

    private void UpdateButtons()
    {
        IReadOnlyList<ListRow> selected = Selected();
        foreach (ListButton button in model.Buttons)
        {
            Enable(button.Id, !_busy && model.IsEnabled(button.Id, selected));
        }
    }

    private void SetAllButtons(bool enabled)
    {
        foreach (ListButton button in model.Buttons)
        {
            Enable(button.Id, enabled);
        }

        Enable(RefreshId, enabled);
    }
}

/// <summary>Threads with a single-threaded apartment for the extension's own windows and operations.</summary>
internal static class StaThread
{
    /// <summary>Runs an action on a new background thread with a single-threaded apartment; a failure of the action is swallowed so that it can never reach Explorer.</summary>
    public static void Start(Action action)
    {
        var thread = new Thread(() =>
        {
            int hr = Win32.CoInitializeEx(0, Win32.COINIT_APARTMENTTHREADED);
            try
            {
                action();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // Nothing more can be done here; the user saw the outcome the action itself reported.
            }
            finally
            {
                if (hr >= 0)
                {
                    Win32.CoUninitialize();
                }
            }
        })
        {
            IsBackground = true,
            Name = "Drivio shell action",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }
}
