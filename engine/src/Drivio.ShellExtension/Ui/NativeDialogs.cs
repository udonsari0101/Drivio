using System.Runtime.InteropServices;
using Drivio.Core.Engine;
using Drivio.ShellExtension.Interop;

namespace Drivio.ShellExtension.Ui;

/// <summary>The common file dialogs (save a file, pick a folder) through IFileDialog, called by vtable.</summary>
internal static unsafe class FileDialogs
{
    private const uint FOS_OVERWRITEPROMPT = 0x2;
    private const uint FOS_PICKFOLDERS = 0x20;
    private const uint FOS_FORCEFILESYSTEM = 0x40;
    private const uint FOS_PATHMUSTEXIST = 0x800;
    private const uint FOS_NOREADONLYRETURN = 0x8000;

    // IFileDialog vtable slots (IUnknown 0-2, IModalWindow::Show 3).
    private const int Show = 3;
    private const int SetOptions = 9;
    private const int GetOptions = 10;
    private const int SetDefaultFolder = 11;
    private const int SetFileName = 15;
    private const int SetTitle = 17;
    private const int GetResult = 20;

    /// <summary>Asks where to save a file; the initial folder is the user's documents folder.</summary>
    /// <returns>The chosen path, or <see langword="null"/>.</returns>
    public static string? ChooseSaveFile(nint owner, string suggestedName, string? title) =>
        Run(ComCalls.CLSID_FileSaveDialog, owner, FOS_OVERWRITEPROMPT | FOS_FORCEFILESYSTEM | FOS_NOREADONLYRETURN, suggestedName, title);

    /// <summary>Asks for a folder.</summary>
    /// <returns>The chosen folder, or <see langword="null"/>.</returns>
    public static string? ChooseFolder(nint owner, string? title) =>
        Run(ComCalls.CLSID_FileOpenDialog, owner, FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST, null, title);

    private static string? Run(Guid classId, nint owner, uint options, string? fileName, string? title)
    {
        if (Win32.CoCreateInstance(classId, 0, Win32.CLSCTX_INPROC_SERVER, ComCalls.IID_IFileDialog, out nint dialog) < 0 || dialog == 0)
        {
            return null;
        }

        try
        {
            if (ComCalls.CallOut(dialog, GetOptions, out uint current) >= 0)
            {
                ComCalls.Call(dialog, SetOptions, current | options);
            }

            string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (!string.IsNullOrEmpty(documents) && Win32.SHCreateItemFromParsingName(documents, 0, ComCalls.IID_IShellItem, out nint folder) >= 0)
            {
                ComCalls.Call(dialog, SetDefaultFolder, folder);
                ComCalls.Release(folder);
            }

            if (fileName is not null)
            {
                fixed (char* name = fileName)
                {
                    ComCalls.Call(dialog, SetFileName, (nint)name);
                }
            }

            if (title is not null)
            {
                fixed (char* text = title)
                {
                    ComCalls.Call(dialog, SetTitle, (nint)text);
                }
            }

            if (ComCalls.Call(dialog, Show, owner) < 0 || ComCalls.CallOut(dialog, GetResult, out nint item) < 0 || item == 0)
            {
                return null;
            }

            try
            {
                return ComCalls.GetFileSystemPath(item);
            }
            finally
            {
                ComCalls.Release(item);
            }
        }
        finally
        {
            ComCalls.Release(dialog);
        }
    }
}

/// <summary>
/// The standard shell operations-progress dialog (IOperationsProgressDialog, EXP-006 / EXP-008): the action
/// (copying, moving, deleting, downloading, uploading), the counts and bytes, the current item, and a cancel
/// button that the operation polls.
/// </summary>
internal sealed class OperationProgressDialog : Shell.IOperationUi
{
    private const int StartProgressDialog = 3;
    private const int StopProgressDialog = 4;
    private const int SetOperation = 5;
    private const int SetMode = 6;
    private const int UpdateProgress = 7;
    private const int UpdateLocations = 8;
    private const int GetOperationStatus = 13;
    private const uint PDM_RUN = 1;
    private const uint PDM_PREFLIGHT = 2;
    private const uint PDOPS_CANCELLED = 3;
    private const uint PDOPS_STOPPED = 4;
    private static readonly TimeSpan LocationInterval = TimeSpan.FromMilliseconds(250);

    private nint _dialog;
    private string? _lastLocation;
    private DateTime _lastLocationUtc;
    private bool _cancelled;

    private OperationProgressDialog(nint dialog) => _dialog = dialog;

    /// <summary>Opens the dialog; a dialog that cannot be created yields an operation without visible progress.</summary>
    public static Shell.IOperationUi Open(nint owner, ItemOperationKind kind, string? source, string? destination)
    {
        if (Win32.CoCreateInstance(ComCalls.CLSID_ProgressDialog, 0, Win32.CLSCTX_INPROC_SERVER, ComCalls.IID_IOperationsProgressDialog, out nint dialog) < 0 || dialog == 0)
        {
            return new Shell.SilentShellUi().BeginOperation(owner, kind, source, destination);
        }

        var progress = new OperationProgressDialog(dialog);
        ComCalls.Call(dialog, StartProgressDialog, owner, 0u);
        ComCalls.Call(dialog, SetOperation, kind switch
        {
            ItemOperationKind.Copy => 2u,     // SPACTION_COPYING
            ItemOperationKind.Move => 1u,     // SPACTION_MOVING
            ItemOperationKind.Delete => 10u,  // SPACTION_DELETING
            ItemOperationKind.Download => 5u, // SPACTION_DOWNLOADING
            _ => 8u,                          // SPACTION_UPLOADING
        });
        ComCalls.Call(dialog, SetMode, PDM_RUN | PDM_PREFLIGHT);
        progress.SetLocations(source, destination, null);
        return progress;
    }

    /// <inheritdoc />
    public bool IsCancelled
    {
        get
        {
            if (!_cancelled && _dialog != 0 && ComCalls.CallOut(_dialog, GetOperationStatus, out uint status) >= 0)
            {
                _cancelled = status is PDOPS_CANCELLED or PDOPS_STOPPED;
            }

            return _cancelled;
        }
    }

    /// <inheritdoc />
    public void Report(ItemOperationProgress progress)
    {
        if (_dialog == 0)
        {
            return;
        }

        if (progress.State != ItemOperationState.Preparing)
        {
            ComCalls.Call(_dialog, SetMode, PDM_RUN);
        }

        ulong itemsTotal = (ulong)Math.Max(progress.ItemsTotal, progress.ItemsDone);
        ulong bytesTotal = (ulong)Math.Max(progress.BytesTotal, progress.BytesDone);
        bool byBytes = bytesTotal > 0;
        ComCalls.Call(
            _dialog,
            UpdateProgress,
            byBytes ? (ulong)progress.BytesDone : (ulong)progress.ItemsDone,
            byBytes ? bytesTotal : itemsTotal,
            (ulong)progress.BytesDone,
            bytesTotal,
            (ulong)progress.ItemsDone,
            itemsTotal);
        if (progress.CurrentSource is { } current && !string.Equals(current, _lastLocation, StringComparison.Ordinal)
            && DateTime.UtcNow - _lastLocationUtc >= LocationInterval)
        {
            SetLocations(null, null, current);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        nint dialog = _dialog;
        _dialog = 0;
        if (dialog != 0)
        {
            ComCalls.Call(dialog, StopProgressDialog);
            ComCalls.Release(dialog);
        }
    }

    private void SetLocations(string? source, string? destination, string? current)
    {
        nint sourceItem = ItemOf(source is null ? null : Shell.ShellPath.Parent(source) ?? source);
        nint destinationItem = ItemOf(destination);
        nint currentItem = ItemOf(current);
        try
        {
            if (sourceItem != 0 || destinationItem != 0 || currentItem != 0)
            {
                ComCalls.Call(_dialog, UpdateLocations, sourceItem, destinationItem, currentItem);
            }
        }
        finally
        {
            ComCalls.Release(sourceItem);
            ComCalls.Release(destinationItem);
            ComCalls.Release(currentItem);
        }

        _lastLocation = current;
        _lastLocationUtc = DateTime.UtcNow;
    }

    private static nint ItemOf(string? path) =>
        path is not null && Win32.SHCreateItemFromParsingName(path, 0, ComCalls.IID_IShellItem, out nint item) >= 0 ? item : 0;
}

/// <summary>The clipboard and the browser.</summary>
internal static unsafe class Desktop
{
    private const uint GMEM_MOVEABLE = 0x2;

    /// <summary>Puts a text on the clipboard.</summary>
    /// <returns>True when it is there.</returns>
    public static bool CopyText(nint owner, string text)
    {
        bool opened = false;
        for (int attempt = 0; attempt < 10 && !(opened = Win32.OpenClipboard(owner)); attempt++)
        {
            Thread.Sleep(20);
        }

        if (!opened)
        {
            return false;
        }

        try
        {
            Win32.EmptyClipboard();
            nuint bytes = (nuint)((text.Length + 1) * sizeof(char));
            nint memory = Win32.GlobalAlloc(GMEM_MOVEABLE, bytes);
            if (memory == 0)
            {
                return false;
            }

            nint target = Win32.GlobalLock(memory);
            if (target == 0)
            {
                Win32.GlobalFree(memory);
                return false;
            }

            var span = new Span<char>((void*)target, text.Length + 1);
            text.AsSpan().CopyTo(span);
            span[text.Length] = '\0';
            Win32.GlobalUnlock(memory);
            if (Win32.SetClipboardData(Win32.CF_UNICODETEXT, memory) == 0)
            {
                Win32.GlobalFree(memory);
                return false;
            }

            return true;
        }
        finally
        {
            Win32.CloseClipboard();
        }
    }

    /// <summary>Opens a web address (http or https only) with the default browser.</summary>
    public static void OpenUrl(nint owner, Uri url)
    {
        if (url.IsAbsoluteUri && url.Scheme is "https" or "http")
        {
            Win32.ShellExecute(owner, "open", url.AbsoluteUri, null, null, 1);
        }
    }
}

/// <summary>The three-button question of a plain drop (EXP-007): the task dialog where the common controls of version 6 are present, a yes / no / cancel box otherwise.</summary>
internal static unsafe partial class DropChoiceDialog
{
    private const int QuickButton = 1001;
    private const int SystemButton = 1002;
    private const int TDF_ALLOW_DIALOG_CANCELLATION = 0x8;
    private const int TDF_USE_COMMAND_LINKS = 0x10;
    private const int TDCBF_CANCEL_BUTTON = 0x8;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct TaskDialogButton
    {
        public int Id;
        public char* Text;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct TaskDialogConfig
    {
        public uint Size;
        public nint Parent;
        public nint Instance;
        public int Flags;
        public int CommonButtons;
        public char* WindowTitle;
        public nint MainIcon;
        public char* MainInstruction;
        public char* Content;
        public uint ButtonCount;
        public TaskDialogButton* Buttons;
        public int DefaultButton;
        public uint RadioButtonCount;
        public nint RadioButtons;
        public int DefaultRadioButton;
        public char* VerificationText;
        public char* ExpandedInformation;
        public char* ExpandedControlText;
        public char* CollapsedControlText;
        public nint FooterIcon;
        public char* Footer;
        public nint Callback;
        public nint CallbackData;
        public uint Width;
    }

    [LibraryImport("comctl32.dll", EntryPoint = "TaskDialogIndirect")]
    private static partial int TaskDialogIndirect(TaskDialogConfig* config, int* button, int* radio, int* verification);

    /// <summary>Asks the user.</summary>
    public static Shell.DropChoice Ask(nint owner, string quickCaption)
    {
        string title = "Drivio";
        string instruction = Shell.Texts.Get(EngineStringKeys.Items.DropChoiceTitle, "How should the items be copied or moved?");
        string quick = Shell.Texts.Get(EngineStringKeys.Items.DropChoiceQuick, "Quick operation inside the storage") + "\n" + quickCaption;
        string system = Shell.Texts.Get(EngineStringKeys.Items.DropChoiceSystem, "Windows copy or move");
        try
        {
            fixed (char* titleText = title)
            fixed (char* instructionText = instruction)
            fixed (char* quickText = quick)
            fixed (char* systemText = system)
            {
                TaskDialogButton* buttons = stackalloc TaskDialogButton[2];
                buttons[0] = new TaskDialogButton { Id = QuickButton, Text = quickText };
                buttons[1] = new TaskDialogButton { Id = SystemButton, Text = systemText };
                var config = new TaskDialogConfig
                {
                    Size = (uint)sizeof(TaskDialogConfig),
                    Parent = owner,
                    Flags = TDF_ALLOW_DIALOG_CANCELLATION | TDF_USE_COMMAND_LINKS,
                    CommonButtons = TDCBF_CANCEL_BUTTON,
                    WindowTitle = titleText,
                    MainInstruction = instructionText,
                    ButtonCount = 2,
                    Buttons = buttons,
                    DefaultButton = QuickButton,
                };
                int pressed = 0;
                if (TaskDialogIndirect(&config, &pressed, null, null) >= 0)
                {
                    return pressed switch
                    {
                        QuickButton => Shell.DropChoice.Quick,
                        SystemButton => Shell.DropChoice.System,
                        _ => Shell.DropChoice.Cancel,
                    };
                }
            }
        }
        catch (EntryPointNotFoundException)
        {
            // Common controls of version 5 in this process: fall back to the message box below.
        }

        string text = instruction + "\n\n"
            + Shell.Texts.Get("ui.common.yes", "Yes") + ": " + Shell.Texts.Get(EngineStringKeys.Items.DropChoiceQuick, "Quick operation inside the storage") + "\n"
            + Shell.Texts.Get("ui.common.no", "No") + ": " + system;
        return Win32.MessageBox(owner, text, title, Win32.MB_YESNOCANCEL | Win32.MB_ICONQUESTION | Win32.MB_SETFOREGROUND) switch
        {
            Win32.IDYES => Shell.DropChoice.Quick,
            Win32.IDNO => Shell.DropChoice.System,
            _ => Shell.DropChoice.Cancel,
        };
    }
}
