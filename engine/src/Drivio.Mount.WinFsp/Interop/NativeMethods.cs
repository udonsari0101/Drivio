using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Microsoft.Win32.SafeHandles;

namespace Drivio.Mount.WinFsp.Interop;

/// <summary>The Windows functions the mounter calls directly. Thin declarations; the wrappers live in <see cref="Win32"/>.</summary>
internal static unsafe partial class NativeMethods
{
    // ------------------------------------------------------------------ DOS devices and volumes

    internal const uint DDD_RAW_TARGET_PATH = 0x1;
    internal const uint DDD_REMOVE_DEFINITION = 0x2;
    internal const uint DDD_EXACT_MATCH_ON_REMOVE = 0x4;
    internal const uint DDD_NO_BROADCAST_SYSTEM = 0x8;

    internal const uint DRIVE_UNKNOWN = 0;
    internal const uint DRIVE_NO_ROOT_DIR = 1;
    internal const uint DRIVE_REMOVABLE = 2;
    internal const uint DRIVE_FIXED = 3;
    internal const uint DRIVE_REMOTE = 4;
    internal const uint DRIVE_CDROM = 5;
    internal const uint DRIVE_RAMDISK = 6;

    internal const uint FILE_SUPPORTS_REPARSE_POINTS = 0x80;

    internal const int ERROR_FILE_NOT_FOUND = 2;
    internal const int ERROR_PATH_NOT_FOUND = 3;
    internal const int ERROR_ACCESS_DENIED = 5;
    internal const int ERROR_NOT_READY = 21;
    internal const int ERROR_BAD_NETPATH = 53;
    internal const int ERROR_INVALID_PARAMETER = 87;
    internal const int ERROR_INSUFFICIENT_BUFFER = 122;
    internal const int ERROR_INVALID_NAME = 123;
    internal const int ERROR_ALREADY_EXISTS = 183;
    internal const int ERROR_ALREADY_ASSIGNED = 85;
    internal const int ERROR_MORE_DATA = 234;
    internal const int ERROR_NOT_CONNECTED = 2250;
    internal const int ERROR_CONNECTION_UNAVAIL = 1201;
    internal const int ERROR_NO_NET_OR_BAD_PATH = 1203;
    internal const int ERROR_DIR_NOT_EMPTY = 145;

    [LibraryImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    internal static partial uint QueryDosDevice(string deviceName, char* targetPath, uint ucchMax);

    [LibraryImport("kernel32.dll", EntryPoint = "DefineDosDeviceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool DefineDosDevice(uint flags, string deviceName, string? targetPath);

    [LibraryImport("kernel32.dll", EntryPoint = "GetDriveTypeW", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial uint GetDriveType(string rootPathName);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial uint GetLogicalDrives();

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetVolumeInformation(
        string rootPathName,
        char* volumeNameBuffer,
        uint volumeNameSize,
        out uint volumeSerialNumber,
        out uint maximumComponentLength,
        out uint fileSystemFlags,
        char* fileSystemNameBuffer,
        uint fileSystemNameSize);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumePathNameW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetVolumePathName(string fileName, char* volumePathName, uint bufferLength);

    [LibraryImport("kernel32.dll", EntryPoint = "SetErrorMode")]
    internal static partial uint SetErrorMode(uint mode);

    [LibraryImport("kernel32.dll", EntryPoint = "SetThreadErrorMode", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SetThreadErrorMode(uint newMode, out uint oldMode);

    internal const uint SEM_FAILCRITICALERRORS = 0x0001;
    internal const uint SEM_NOOPENFILEERRORBOX = 0x8000;

    // ------------------------------------------------------------------ network connections

    [LibraryImport("mpr.dll", EntryPoint = "WNetGetConnectionW", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial int WNetGetConnection(string localName, char* remoteName, ref uint length);

    // ------------------------------------------------------------------ shell

    internal const int SHCNE_DRIVEREMOVED = 0x00000080;
    internal const int SHCNE_DRIVEADD = 0x00000100;
    internal const int SHCNE_MEDIAINSERTED = 0x00000020;
    internal const int SHCNE_UPDATEDIR = 0x00001000;
    internal const int SHCNE_UPDATEITEM = 0x00002000;
    internal const int SHCNE_RENAMEFOLDER = 0x00020000;

    internal const uint SHCNF_PATHW = 0x0005;
    internal const uint SHCNF_FLUSH = 0x1000;
    internal const uint SHCNF_FLUSHNOWAIT = 0x3000;

    [LibraryImport("shell32.dll", EntryPoint = "SHChangeNotify", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial void SHChangeNotify(int eventId, uint flags, string? item1, string? item2);

    internal const uint WM_DEVICECHANGE = 0x0219;
    internal const nint DBT_DEVICEARRIVAL = 0x8000;
    internal const nint DBT_DEVICEREMOVECOMPLETE = 0x8004;
    internal const uint DBT_DEVTYP_VOLUME = 0x2;
    internal const ushort DBTF_NET = 0x2;

    internal const uint BSF_IGNORECURRENTTASK = 0x00000002;
    internal const uint BSF_NOHANG = 0x00000008;
    internal const uint BSF_FORCEIFHUNG = 0x00000020;
    internal const uint BSM_APPLICATIONS = 0x00000008;

    [StructLayout(LayoutKind.Sequential)]
    internal struct DEV_BROADCAST_VOLUME
    {
        public uint dbcv_size;
        public uint dbcv_devicetype;
        public uint dbcv_reserved;
        public uint dbcv_unitmask;
        public ushort dbcv_flags;
    }

    [LibraryImport("user32.dll", EntryPoint = "BroadcastSystemMessageW", SetLastError = true)]
    internal static partial int BroadcastSystemMessage(uint flags, ref uint recipients, uint message, nint wParam, nint lParam);

    // ------------------------------------------------------------------ registry change notification

    internal const uint REG_NOTIFY_CHANGE_NAME = 0x00000001;
    internal const uint REG_NOTIFY_CHANGE_LAST_SET = 0x00000004;
    internal const uint REG_NOTIFY_THREAD_AGNOSTIC = 0x10000000;

    [LibraryImport("advapi32.dll", EntryPoint = "RegNotifyChangeKeyValue")]
    internal static partial int RegNotifyChangeKeyValue(
        SafeRegistryHandle key,
        [MarshalAs(UnmanagedType.Bool)] bool watchSubtree,
        uint notifyFilter,
        SafeWaitHandle eventHandle,
        [MarshalAs(UnmanagedType.Bool)] bool asynchronous);
}
