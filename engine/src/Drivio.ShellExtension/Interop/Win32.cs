using System.Runtime.InteropServices;

namespace Drivio.ShellExtension.Interop;

/// <summary>The Windows functions, structures and constants the extension uses. No managed run-time library beyond the native image is involved.</summary>
internal static unsafe partial class Win32
{
    public const int S_OK = 0;
    public const int S_FALSE = 1;
    public const int E_NOTIMPL = unchecked((int)0x80004001);
    public const int E_NOINTERFACE = unchecked((int)0x80004002);
    public const int E_POINTER = unchecked((int)0x80004003);
    public const int E_ABORT = unchecked((int)0x80004004);
    public const int E_FAIL = unchecked((int)0x80004005);
    public const int E_INVALIDARG = unchecked((int)0x80070057);
    public const int E_PENDING = unchecked((int)0x8000000A);
    public const int CLASS_E_NOAGGREGATION = unchecked((int)0x80040110);
    public const int CLASS_E_CLASSNOTAVAILABLE = unchecked((int)0x80040111);
    public const int SELFREG_E_CLASS = unchecked((int)0x80040201);
    public const int HRESULT_CANCELLED = unchecked((int)0x800704C7);

    public const int ERROR_SUCCESS = 0;
    public const int ERROR_FILE_NOT_FOUND = 2;
    public const int ERROR_SEM_TIMEOUT = 121;

    public const nint HKEY_CURRENT_USER = unchecked((nint)(int)0x80000001);
    public const int KEY_READ = 0x20019;
    public const int KEY_ALL_ACCESS = 0xF003F;
    public const int REG_SZ = 1;

    public const ushort CF_UNICODETEXT = 13;
    public const ushort CF_HDROP = 15;
    public const uint TYMED_HGLOBAL = 1;
    public const uint DVASPECT_CONTENT = 1;

    public const uint MIIM_STATE = 0x1;
    public const uint MIIM_ID = 0x2;
    public const uint MIIM_SUBMENU = 0x4;
    public const uint MIIM_FTYPE = 0x100;
    public const uint MIIM_STRING = 0x40;
    public const uint MFT_SEPARATOR = 0x800;
    public const uint MFS_DEFAULT = 0x1000;
    public const uint MF_BYCOMMAND = 0x0;

    public const uint CMF_DEFAULTONLY = 0x1;
    public const uint CMF_VERBSONLY = 0x2;
    public const uint CMF_NOVERBS = 0x8;
    public const uint CMF_OPTIMIZEFORINVOKE = 0x800;

    public const uint CMIC_MASK_FLAG_NO_UI = 0x400;
    public const uint CMIC_MASK_UNICODE = 0x4000;

    public const uint MB_OK = 0x0;
    public const uint MB_OKCANCEL = 0x1;
    public const uint MB_YESNOCANCEL = 0x3;
    public const uint MB_YESNO = 0x4;
    public const uint MB_ICONERROR = 0x10;
    public const uint MB_ICONQUESTION = 0x20;
    public const uint MB_ICONWARNING = 0x30;
    public const uint MB_ICONINFORMATION = 0x40;
    public const uint MB_DEFBUTTON2 = 0x100;
    public const uint MB_DEFBUTTON3 = 0x200;
    public const uint MB_SETFOREGROUND = 0x10000;
    public const int IDOK = 1;
    public const int IDCANCEL = 2;
    public const int IDYES = 6;
    public const int IDNO = 7;

    public const uint DRIVE_REMOVABLE = 2;
    public const uint DRIVE_FIXED = 3;
    public const uint DRIVE_REMOTE = 4;
    public const uint DRIVE_CDROM = 5;
    public const uint DRIVE_RAMDISK = 6;

    public const int SHCNE_UPDATEDIR = 0x1000;
    public const uint SHCNF_PATHW = 0x5;
    public const uint SHCNF_FLUSHNOWAIT = 0x3000;

    public const uint SIGDN_FILESYSPATH = 0x80058000;
    public const uint COINIT_APARTMENTTHREADED = 0x2;
    public const uint CLSCTX_INPROC_SERVER = 0x1;

    public const int VK_SHIFT = 0x10;
    public const int VK_CONTROL = 0x11;

    [StructLayout(LayoutKind.Sequential)]
    public struct FORMATETC
    {
        public ushort cfFormat;
        public nint ptd;
        public uint dwAspect;
        public int lindex;
        public uint tymed;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct STGMEDIUM
    {
        public uint tymed;
        public nint unionmember;
        public nint pUnkForRelease;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MENUITEMINFOW
    {
        public uint cbSize;
        public uint fMask;
        public uint fType;
        public uint fState;
        public uint wID;
        public nint hSubMenu;
        public nint hbmpChecked;
        public nint hbmpUnchecked;
        public nint dwItemData;
        public char* dwTypeData;
        public uint cch;
        public nint hbmpItem;
    }

    /// <summary>The common part of CMINVOKECOMMANDINFO and CMINVOKECOMMANDINFOEX.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CMINVOKECOMMANDINFOEX
    {
        public uint cbSize;
        public uint fMask;
        public nint hwnd;
        public nint lpVerb;
        public nint lpParameters;
        public nint lpDirectory;
        public int nShow;
        public uint dwHotKey;
        public nint hIcon;
        public nint lpTitle;
        public nint lpVerbW;
        public nint lpParametersW;
        public nint lpDirectoryW;
        public nint lpTitleW;
        public int ptInvokeX;
        public int ptInvokeY;
    }

    // ------------------------------------------------------------------ kernel32

    [LibraryImport("kernel32.dll", EntryPoint = "WaitNamedPipeW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool WaitNamedPipe(string name, uint timeout);

    [LibraryImport("kernel32.dll", EntryPoint = "GetDriveTypeW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint GetDriveType(string root);

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleExW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetModuleHandleEx(uint flags, nint address, out nint module);

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleFileNameW", SetLastError = true)]
    public static partial uint GetModuleFileName(nint module, char* buffer, uint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial nint GlobalAlloc(uint flags, nuint bytes);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial nint GlobalLock(nint memory);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GlobalUnlock(nint memory);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial nint GlobalFree(nint memory);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial nint LocalFree(nint memory);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [LibraryImport("kernel32.dll", EntryPoint = "GetUserDefaultLocaleName")]
    public static partial int GetUserDefaultLocaleName(char* buffer, int size);

    [LibraryImport("kernel32.dll")]
    public static partial ushort GetUserDefaultUILanguage();

    [LibraryImport("kernel32.dll", EntryPoint = "LCIDToLocaleName")]
    public static partial int LCIDToLocaleName(uint locale, char* name, int size, uint flags);

    [LibraryImport("kernel32.dll")]
    public static partial nint GetCurrentProcess();

    // ------------------------------------------------------------------ advapi32

    [LibraryImport("advapi32.dll", EntryPoint = "RegCreateKeyExW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int RegCreateKeyEx(nint key, string subKey, int reserved, string? className, int options, int desired, nint security, out nint result, out int disposition);

    [LibraryImport("advapi32.dll", EntryPoint = "RegOpenKeyExW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int RegOpenKeyEx(nint key, string subKey, int options, int desired, out nint result);

    [LibraryImport("advapi32.dll", EntryPoint = "RegSetValueExW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int RegSetValueEx(nint key, string? valueName, int reserved, int type, char* data, int bytes);

    [LibraryImport("advapi32.dll", EntryPoint = "RegQueryValueExW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int RegQueryValueEx(nint key, string? valueName, nint reserved, out int type, byte* data, ref int bytes);

    [LibraryImport("advapi32.dll", EntryPoint = "RegDeleteTreeW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int RegDeleteTree(nint key, string? subKey);

    [LibraryImport("advapi32.dll", EntryPoint = "RegDeleteKeyW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int RegDeleteKey(nint key, string subKey);

    [LibraryImport("advapi32.dll", EntryPoint = "RegDeleteValueW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int RegDeleteValue(nint key, string? valueName);

    [LibraryImport("advapi32.dll")]
    public static partial int RegCloseKey(nint key);

    [LibraryImport("advapi32.dll", EntryPoint = "RegQueryInfoKeyW")]
    public static partial int RegQueryInfoKey(nint key, nint className, nint classLength, nint reserved, out int subKeys, nint maxSubKeyLength, nint maxClassLength, out int values, nint maxValueNameLength, nint maxValueLength, nint securityDescriptor, nint lastWriteTime);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool OpenProcessToken(nint process, uint access, out nint token);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetTokenInformation(nint token, int informationClass, byte* information, int length, out int returned);

    [LibraryImport("advapi32.dll")]
    public static partial uint GetSecurityInfo(nint handle, int objectType, uint securityInfo, out nint owner, nint group, nint dacl, nint sacl, out nint descriptor);

    [LibraryImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool EqualSid(nint first, nint second);

    [LibraryImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsWellKnownSid(nint sid, int wellKnownSidType);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseHandle(nint handle);

    // ------------------------------------------------------------------ user32

    [LibraryImport("user32.dll", SetLastError = true)]
    public static partial nint CreatePopupMenu();

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DestroyMenu(nint menu);

    [LibraryImport("user32.dll", EntryPoint = "InsertMenuItemW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool InsertMenuItem(nint menu, uint item, [MarshalAs(UnmanagedType.Bool)] bool byPosition, MENUITEMINFOW* info);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetMenuDefaultItem(nint menu, uint item, uint byPosition);

    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int MessageBox(nint owner, string text, string caption, uint type);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool OpenClipboard(nint owner);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool EmptyClipboard();

    [LibraryImport("user32.dll", SetLastError = true)]
    public static partial nint SetClipboardData(uint format, nint memory);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseClipboard();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsWindow(nint window);

    [LibraryImport("user32.dll")]
    public static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    public static partial nint GetAncestor(nint window, uint flags);

    [LibraryImport("user32.dll")]
    public static partial short GetKeyState(int key);

    [LibraryImport("user32.dll", EntryPoint = "DialogBoxIndirectParamW", SetLastError = true)]
    public static partial nint DialogBoxIndirectParam(nint instance, void* template, nint owner, delegate* unmanaged<nint, uint, nint, nint, nint> dialogProc, nint initParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool EndDialog(nint dialog, nint result);

    [LibraryImport("user32.dll")]
    public static partial nint GetDlgItem(nint dialog, int id);

    [LibraryImport("user32.dll", EntryPoint = "SendMessageW")]
    public static partial nint SendMessage(nint window, uint message, nint wParam, nint lParam);

    [LibraryImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool PostMessage(nint window, uint message, nint wParam, nint lParam);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowTextW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetWindowText(nint window, string text);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowTextW")]
    public static partial int GetWindowText(nint window, char* buffer, int size);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowTextLengthW")]
    public static partial int GetWindowTextLength(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool EnableWindow(nint window, [MarshalAs(UnmanagedType.Bool)] bool enable);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    public static partial nint SetWindowLongPtr(nint window, int index, nint value);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    public static partial nint GetWindowLongPtr(nint window, int index);

    [LibraryImport("user32.dll")]
    public static partial nuint SetTimer(nint window, nuint id, uint elapse, nint timerProc);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool KillTimer(nint window, nuint id);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsDlgButtonChecked(nint dialog, int id);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CheckDlgButton(nint dialog, int id, uint check);

    [LibraryImport("user32.dll", EntryPoint = "LoadCursorW")]
    public static partial nint LoadCursor(nint instance, nint name);

    [LibraryImport("user32.dll")]
    public static partial nint SetCursor(nint cursor);

    // ------------------------------------------------------------------ shell32

    [LibraryImport("shell32.dll", EntryPoint = "DragQueryFileW")]
    public static partial uint DragQueryFile(nint drop, uint index, char* file, uint size);

    [LibraryImport("shell32.dll", EntryPoint = "SHGetPathFromIDListEx")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SHGetPathFromIDListEx(nint idList, char* path, uint size, uint options);

    [LibraryImport("shell32.dll", EntryPoint = "ShellExecuteW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint ShellExecute(nint owner, string? operation, string file, string? parameters, string? directory, int show);

    [LibraryImport("shell32.dll", EntryPoint = "SHChangeNotify", StringMarshalling = StringMarshalling.Utf16)]
    public static partial void SHChangeNotify(int eventId, uint flags, string item1, nint item2);

    [LibraryImport("shell32.dll", EntryPoint = "SHCreateItemFromParsingName", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int SHCreateItemFromParsingName(string path, nint bindContext, in Guid riid, out nint item);

    // ------------------------------------------------------------------ ole32 / comctl32

    [LibraryImport("ole32.dll")]
    public static partial void ReleaseStgMedium(STGMEDIUM* medium);

    [LibraryImport("ole32.dll")]
    public static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint instance);

    [LibraryImport("ole32.dll")]
    public static partial int CoInitializeEx(nint reserved, uint flags);

    [LibraryImport("ole32.dll")]
    public static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    public static partial void CoTaskMemFree(nint memory);

    [LibraryImport("ole32.dll")]
    public static partial nint CoTaskMemAlloc(nuint bytes);

    [LibraryImport("user32.dll", EntryPoint = "RegisterClipboardFormatW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint RegisterClipboardFormat(string name);

    [LibraryImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool InitCommonControlsEx(long* init);

    /// <summary>The path of a folder id list, or <see langword="null"/> when it names no file-system folder.</summary>
    public static string? PathOfIdList(nint idList)
    {
        if (idList == 0)
        {
            return null;
        }

        const int Size = 32 * 1024;
        char* buffer = stackalloc char[Size];
        return SHGetPathFromIDListEx(idList, buffer, Size, 0) ? new string(buffer) : null;
    }

    /// <summary>Allocates a zero-terminated copy of a text with the COM task allocator; the caller hands it to COM, which frees it.</summary>
    public static nint CoTaskString(string text)
    {
        nint memory = CoTaskMemAlloc((nuint)((text.Length + 1) * sizeof(char)));
        if (memory == 0)
        {
            return 0;
        }

        var target = new Span<char>((void*)memory, text.Length + 1);
        text.AsSpan().CopyTo(target);
        target[text.Length] = '\0';
        return memory;
    }

    /// <summary>The full path of the module (DLL) that contains this code.</summary>
    public static string? GetOwnModulePath()
    {
        const uint FromAddress = 0x4;
        const uint UnchangedRefCount = 0x2;
        delegate* unmanaged<int> marker = &Com.ComServer.DllCanUnloadNow;
        if (!GetModuleHandleEx(FromAddress | UnchangedRefCount, (nint)marker, out nint module))
        {
            return null;
        }

        const int Size = 32 * 1024;
        char* buffer = stackalloc char[Size];
        uint length = GetModuleFileName(module, buffer, Size);
        return length == 0 || length >= Size ? null : new string(buffer, 0, (int)length);
    }
}
