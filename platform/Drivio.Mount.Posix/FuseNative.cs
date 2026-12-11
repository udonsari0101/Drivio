using System.Runtime.InteropServices;

namespace Drivio.Platform.Posix;

internal static unsafe class FuseNative
{
    private const string Library = "drivio_fuse";
    internal const int Abi = 4;

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, EntryPoint = "drivio_fuse_abi")]
    internal static extern int GetAbi();

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, EntryPoint = "drivio_fuse_version")]
    internal static extern int GetVersion();

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, EntryPoint = "drivio_fuse_open")]
    internal static extern nint Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int readOnly,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? macOptions, delegate* unmanaged[Cdecl]<nint, Request*, int> dispatch,
        nint context, out int error);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, EntryPoint = "drivio_fuse_run")]
    internal static extern int Run(nint mount);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, EntryPoint = "drivio_fuse_darwin_detach")]
    internal static extern int DarwinDetach(nint mount, int force);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, EntryPoint = "drivio_fuse_force_detach")]
    internal static extern void ForceDetach(nint mount);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, EntryPoint = "drivio_fuse_destroy")]
    internal static extern void Destroy(nint mount);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, EntryPoint = "drivio_fuse_fill")]
    internal static extern int FillDirectory(nint sink, byte* name, long offset);

    internal enum Operation
    {
        Initialize = 1, Lookup, Open, Create, Read, Write, Flush, Release, List, Mkdir, Remove, Rename,
        Truncate, SetTimes, Space, SetMode
    }

    internal enum Error
    {
        NotFound = 1, Exists, Invalid, NameTooLong, NotDirectory, IsDirectory, Denied, Busy, NotEmpty,
        ReadOnly, Full, TooLarge, BadHandle, NotSupported, Cancelled, Timeout, Io, Offline, Resource, Retry,
        Quota, TooManyFiles, CrossDevice
    }

    [Flags]
    internal enum OpenFlags
    {
        Read = 1, Write = 2, Append = 4, Truncate = 8, Directory = 16, Exclusive = 32, Sync = 64
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Request
    {
        internal Operation Operation;
        internal int Process;
        internal nint Path;
        internal nint Target;
        internal nint Data;
        internal ulong Handle;
        internal long Offset;
        internal long Length;
        internal OpenFlags Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Attributes
    {
        internal long Size, Allocation, AccessSeconds, WriteSeconds, ChangeSeconds;
        internal ulong Inode;
        internal int Directory, ReadOnly, Mode;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Space
    {
        internal long Total, Free;
        internal int AllocationUnit, NameLimit;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Times
    {
        internal long AccessSeconds, AccessNanoseconds, WriteSeconds, WriteNanoseconds;
    }
}
