using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Drivio.Service.Interop;

/// <summary>The Windows functions the service calls directly.</summary>
internal static partial class NativeMethods
{
    // ------------------------------------------------------------------ errors

    public const int ErrorSuccess = 0;
    public const int ErrorFileNotFound = 2;
    public const int ErrorAccessDenied = 5;
    public const int ErrorInvalidParameter = 87;
    public const int ErrorAlreadyExists = 183;
    public const int ErrorServiceAlreadyRunning = 1056;
    public const int ErrorServiceDoesNotExist = 1060;
    public const int ErrorServiceNotActive = 1062;
    public const int ErrorServiceMarkedForDelete = 1072;
    public const int ErrorServiceExists = 1073;
    public const int ErrorNoToken = 1008;
    public const int NerrNetNameNotFound = 2310;
    public const int NerrDuplicateShare = 2118;

    // ------------------------------------------------------------------ tokens

    public const uint TokenQuery = 0x0008;
    public const uint TokenDuplicate = 0x0002;
    public const uint TokenImpersonate = 0x0004;

    public const int TokenUserClass = 1;
    public const int TokenGroupsClass = 2;
    public const int TokenStatisticsClass = 10;
    public const int TokenSessionIdClass = 12;
    public const int TokenElevationTypeClass = 18;
    public const int TokenLinkedTokenClass = 19;
    public const int TokenElevationClass = 20;

    public const uint SeGroupEnabled = 0x0000_0004;
    public const uint SeGroupUseForDenyOnly = 0x0000_0010;

    [LibraryImport("kernel32.dll")]
    public static partial IntPtr GetCurrentThread();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseHandle(IntPtr handle);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ImpersonateNamedPipeClient(SafePipeHandle pipe);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ImpersonateLoggedOnUser(SafeAccessTokenHandle token);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool RevertToSelf();

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool OpenThreadToken(IntPtr thread, uint access, [MarshalAs(UnmanagedType.Bool)] bool openAsSelf, out SafeAccessTokenHandle token);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass, IntPtr information, int length, out int returnLength);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ProcessIdToSessionId(uint processId, out uint sessionId);

    // ------------------------------------------------------------------ sessions and DOS devices

    public const uint DddRawTargetPath = 0x0000_0001;
    public const uint DddRemoveDefinition = 0x0000_0002;
    public const uint DddExactMatchOnRemove = 0x0000_0004;
    public const uint DddNoBroadcastSystem = 0x0000_0008;

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool WTSQueryUserToken(uint sessionId, out SafeAccessTokenHandle token);

    [LibraryImport("wtsapi32.dll", EntryPoint = "WTSEnumerateSessionsW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool WTSEnumerateSessions(IntPtr server, uint reserved, uint version, out IntPtr sessions, out uint count);

    [LibraryImport("wtsapi32.dll")]
    public static partial void WTSFreeMemory(IntPtr memory);

    [LibraryImport("kernel32.dll", EntryPoint = "DefineDosDeviceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DefineDosDevice(uint flags, string deviceName, string? targetPath);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint QueryDosDevice(string deviceName, [Out] char[] targetPath, uint max);

    [StructLayout(LayoutKind.Sequential)]
    public struct WtsSessionInfo
    {
        public uint SessionId;
        public IntPtr WinStationName;
        public int State;
    }

    // ------------------------------------------------------------------ network shares

    public const uint StypeDisktree = 0;
    public const uint ShareInfoLevel502 = 502;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct ShareInfo502
    {
        public IntPtr NetName;
        public uint Type;
        public IntPtr Remark;
        public uint Permissions;
        public int MaxUses;
        public uint CurrentUses;
        public IntPtr Path;
        public IntPtr Password;
        public uint Reserved;
        public IntPtr SecurityDescriptor;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ShareInfo2
    {
        public IntPtr NetName;
        public uint Type;
        public IntPtr Remark;
        public uint Permissions;
        public int MaxUses;
        public uint CurrentUses;
        public IntPtr Path;
        public IntPtr Password;
    }

    [LibraryImport("netapi32.dll")]
    public static partial int NetShareAdd(IntPtr server, uint level, IntPtr buffer, out uint parameterError);

    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int NetShareDel(IntPtr server, string netName, uint reserved);

    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int NetShareGetInfo(IntPtr server, string netName, uint level, out IntPtr buffer);

    [LibraryImport("netapi32.dll")]
    public static partial int NetApiBufferFree(IntPtr buffer);

    // ------------------------------------------------------------------ service control manager

    public const uint ScManagerConnect = 0x0001;
    public const uint ScManagerCreateService = 0x0002;
    public const uint ServiceQueryStatus = 0x0004;
    public const uint ServiceChangeConfig = 0x0002;
    public const uint ServiceStart = 0x0010;
    public const uint ServiceStop = 0x0020;
    public const uint Delete = 0x0001_0000;
    public const uint ServiceAllAccess = 0x000F_01FF;

    public const uint ServiceWin32OwnProcess = 0x0000_0010;
    public const uint ServiceAutoStart = 0x0000_0002;
    public const uint ServiceErrorNormal = 0x0000_0001;
    public const uint ServiceControlStop = 0x0000_0001;
    public const int ScStatusProcessInfo = 0;

    public const uint ServiceConfigDescription = 1;
    public const uint ServiceConfigFailureActions = 2;
    public const uint ServiceConfigDelayedAutoStartInfo = 3;
    public const uint ServiceConfigServiceSidInfo = 5;
    public const uint ServiceConfigPreshutdownInfo = 7;
    public const uint ServiceSidTypeUnrestricted = 1;

    public const int ScActionRestart = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct ServiceStatusProcess
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
        public uint ProcessId;
        public uint ServiceFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ServiceStatusInfo
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ScAction
    {
        public int Type;
        public uint Delay;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ServiceFailureActions
    {
        public uint ResetPeriod;
        public IntPtr RebootMessage;
        public IntPtr Command;
        public uint ActionCount;
        public IntPtr Actions;
    }

    [LibraryImport("advapi32.dll", EntryPoint = "OpenSCManagerW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial IntPtr OpenSCManager(string? machineName, string? databaseName, uint access);

    [LibraryImport("advapi32.dll", EntryPoint = "CreateServiceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial IntPtr CreateService(
        IntPtr manager, string serviceName, string displayName, uint access, uint serviceType, uint startType, uint errorControl,
        string binaryPath, string? loadOrderGroup, IntPtr tagId, string? dependencies, string? account, string? password);

    [LibraryImport("advapi32.dll", EntryPoint = "OpenServiceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial IntPtr OpenService(IntPtr manager, string serviceName, uint access);

    [LibraryImport("advapi32.dll", EntryPoint = "ChangeServiceConfig2W", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ChangeServiceConfig2(IntPtr service, uint infoLevel, IntPtr info);

    [LibraryImport("advapi32.dll", EntryPoint = "StartServiceW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool StartService(IntPtr service, uint argumentCount, IntPtr arguments);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ControlService(IntPtr service, uint control, out ServiceStatusInfo status);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool QueryServiceStatusEx(IntPtr service, int infoLevel, out ServiceStatusProcess buffer, int bufferSize, out int needed);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeleteService(IntPtr service);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseServiceHandle(IntPtr handle);
}
