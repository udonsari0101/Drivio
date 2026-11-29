using System.Runtime.InteropServices;
using System.Text;
using Drivio.ShellExtension.Interop;

namespace Drivio.ShellExtension.Ui;

/// <summary>Builds a dialog template in memory (DLGTEMPLATE with DS_SETFONT and its items), so that the extension needs no resources.</summary>
internal sealed class DialogTemplate
{
    public const uint WS_CHILD = 0x40000000;
    public const uint WS_VISIBLE = 0x10000000;
    public const uint WS_TABSTOP = 0x00010000;
    public const uint WS_BORDER = 0x00800000;
    public const uint WS_VSCROLL = 0x00200000;
    public const uint WS_POPUP = 0x80000000;
    public const uint WS_CAPTION = 0x00C00000;
    public const uint WS_SYSMENU = 0x00080000;
    public const uint WS_MINIMIZEBOX = 0x00020000;
    public const uint DS_SETFONT = 0x40;
    public const uint DS_MODALFRAME = 0x80;
    public const uint DS_CENTER = 0x800;
    public const uint DS_SHELLFONT = 0x48;
    public const uint BS_PUSHBUTTON = 0x0;
    public const uint BS_DEFPUSHBUTTON = 0x1;
    public const uint BS_AUTOCHECKBOX = 0x3;
    public const uint ES_MULTILINE = 0x4;
    public const uint ES_AUTOVSCROLL = 0x40;
    public const uint ES_AUTOHSCROLL = 0x80;
    public const uint ES_WANTRETURN = 0x1000;
    public const uint SS_LEFT = 0x0;
    public const uint SS_NOPREFIX = 0x80;
    public const uint LVS_REPORT = 0x1;
    public const uint LVS_SINGLESEL = 0x4;
    public const uint LVS_SHOWSELALWAYS = 0x8;
    public const uint WS_EX_CLIENTEDGE = 0x200;
    public const uint WS_EX_APPWINDOW = 0x40000;

    public const ushort ButtonClass = 0x0080;
    public const ushort EditClass = 0x0081;
    public const ushort StaticClass = 0x0082;

    private readonly List<(uint Style, uint ExStyle, short X, short Y, short Width, short Height, ushort Id, object Class, string Text)> _items = [];
    private readonly string _title;
    private readonly uint _style;
    private readonly uint _exStyle;
    private readonly short _width;
    private readonly short _height;

    public DialogTemplate(string title, short width, short height, uint extraStyle = 0, uint exStyle = 0)
    {
        _title = title;
        _width = width;
        _height = height;
        _style = WS_POPUP | WS_CAPTION | WS_SYSMENU | DS_SETFONT | DS_MODALFRAME | DS_CENTER | extraStyle;
        _exStyle = exStyle;
    }

    /// <summary>Adds a control of a predefined class (button, edit, static).</summary>
    public DialogTemplate Add(ushort atom, ushort id, string text, short x, short y, short width, short height, uint style, uint exStyle = 0)
    {
        _items.Add((style | WS_CHILD | WS_VISIBLE, exStyle, x, y, width, height, id, atom, text));
        return this;
    }

    /// <summary>Adds a control of a registered class by name (for example the list view).</summary>
    public DialogTemplate Add(string className, ushort id, short x, short y, short width, short height, uint style, uint exStyle = 0)
    {
        _items.Add((style | WS_CHILD | WS_VISIBLE, exStyle, x, y, width, height, id, className, string.Empty));
        return this;
    }

    /// <summary>The template as bytes, DWORD-aligned as Windows expects.</summary>
    public byte[] Build()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.Unicode);
        writer.Write(_style);
        writer.Write(_exStyle);
        writer.Write((ushort)_items.Count);
        writer.Write((short)0);
        writer.Write((short)0);
        writer.Write(_width);
        writer.Write(_height);
        writer.Write((ushort)0); // no menu
        writer.Write((ushort)0); // default class
        WriteString(writer, _title);
        writer.Write((ushort)9); // point size
        WriteString(writer, "Segoe UI");
        foreach ((uint style, uint exStyle, short x, short y, short width, short height, ushort id, object controlClass, string text) in _items)
        {
            Align(writer);
            writer.Write(style);
            writer.Write(exStyle);
            writer.Write(x);
            writer.Write(y);
            writer.Write(width);
            writer.Write(height);
            writer.Write(id);
            if (controlClass is ushort atom)
            {
                writer.Write((ushort)0xFFFF);
                writer.Write(atom);
            }
            else
            {
                WriteString(writer, (string)controlClass);
            }

            WriteString(writer, text);
            writer.Write((ushort)0); // no creation data
        }

        writer.Flush();
        return stream.ToArray();
    }

    private static void WriteString(BinaryWriter writer, string text)
    {
        foreach (char c in text)
        {
            writer.Write((ushort)c);
        }

        writer.Write((ushort)0);
    }

    private static void Align(BinaryWriter writer)
    {
        while (writer.BaseStream.Position % 4 != 0)
        {
            writer.Write((byte)0);
        }
    }
}

/// <summary>
/// A modal dialog built from a <see cref="DialogTemplate"/> and driven by a managed object. Runs its own
/// message loop on the calling thread (which must be a thread with a single-threaded apartment).
/// </summary>
internal abstract unsafe class Win32Dialog
{
    protected const uint WM_INITDIALOG = 0x0110;
    protected const uint WM_COMMAND = 0x0111;
    protected const uint WM_TIMER = 0x0113;
    protected const uint WM_NOTIFY = 0x004E;
    protected const uint WM_CLOSE = 0x0010;
    protected const uint WM_APP = 0x8000;
    private const int DWLP_USER = 16;

    /// <summary>The dialog window while it is shown.</summary>
    protected nint Handle { get; private set; }

    /// <summary>Shows the dialog and returns when it is closed.</summary>
    /// <param name="owner">The owner window; 0 for none.</param>
    /// <returns>The value passed to <see cref="Close"/>; -1 when the dialog could not be created.</returns>
    public nint ShowModal(nint owner)
    {
        byte[] template = CreateTemplate().Build();
        GCHandle self = GCHandle.Alloc(this);
        try
        {
            fixed (byte* bytes = template)
            {
                return Win32.DialogBoxIndirectParam(0, bytes, owner, &DialogProc, GCHandle.ToIntPtr(self));
            }
        }
        finally
        {
            self.Free();
        }
    }

    /// <summary>Closes the dialog with a result.</summary>
    protected void Close(nint result) => Win32.EndDialog(Handle, result);

    /// <summary>The template of the dialog.</summary>
    protected abstract DialogTemplate CreateTemplate();

    /// <summary>Called once the controls exist.</summary>
    protected virtual void OnInit()
    {
    }

    /// <summary>A command of a control (a button press). Returns true when handled.</summary>
    protected virtual bool OnCommand(int id, int code) => false;

    /// <summary>A timer of the dialog.</summary>
    protected virtual void OnTimer(nuint id)
    {
    }

    /// <summary>A notification of a control.</summary>
    protected virtual void OnNotify(nint header)
    {
    }

    /// <summary>A message of the application range (posted from other threads).</summary>
    protected virtual void OnApp(uint message, nint wParam, nint lParam)
    {
    }

    /// <summary>The text of a control.</summary>
    protected string GetText(int id)
    {
        nint control = Win32.GetDlgItem(Handle, id);
        int length = Win32.GetWindowTextLength(control);
        if (length <= 0)
        {
            return string.Empty;
        }

        char[] buffer = new char[length + 1];
        fixed (char* text = buffer)
        {
            int read = Win32.GetWindowText(control, text, buffer.Length);
            return new string(text, 0, read);
        }
    }

    /// <summary>Sets the text of a control.</summary>
    protected void SetText(int id, string text) => Win32.SetWindowText(Win32.GetDlgItem(Handle, id), text);

    /// <summary>Enables or disables a control.</summary>
    protected void Enable(int id, bool enabled) => Win32.EnableWindow(Win32.GetDlgItem(Handle, id), enabled);

    [UnmanagedCallersOnly]
    private static nint DialogProc(nint window, uint message, nint wParam, nint lParam)
    {
        try
        {
            Win32Dialog? dialog;
            if (message == WM_INITDIALOG)
            {
                Win32.SetWindowLongPtr(window, DWLP_USER, lParam);
                dialog = GCHandle.FromIntPtr(lParam).Target as Win32Dialog;
                if (dialog is null)
                {
                    return 0;
                }

                dialog.Handle = window;
                dialog.OnInit();
                return 1;
            }

            nint stored = Win32.GetWindowLongPtr(window, DWLP_USER);
            dialog = stored == 0 ? null : GCHandle.FromIntPtr(stored).Target as Win32Dialog;
            if (dialog is null)
            {
                return 0;
            }

            switch (message)
            {
                case WM_COMMAND:
                    int id = (int)(wParam & 0xFFFF);
                    int code = (int)((wParam >> 16) & 0xFFFF);
                    if (dialog.OnCommand(id, code))
                    {
                        return 1;
                    }

                    if (id == Win32.IDCANCEL)
                    {
                        dialog.Close(Win32.IDCANCEL);
                        return 1;
                    }

                    return 0;
                case WM_TIMER:
                    dialog.OnTimer((nuint)wParam);
                    return 1;
                case WM_NOTIFY:
                    dialog.OnNotify(lParam);
                    return 0;
                case WM_CLOSE:
                    dialog.Close(Win32.IDCANCEL);
                    return 1;
                default:
                    if (message >= WM_APP && message < WM_APP + 0x100)
                    {
                        dialog.OnApp(message, wParam, lParam);
                        return 1;
                    }

                    return 0;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A failure inside a window procedure must never reach Explorer.
            return 0;
        }
    }
}
