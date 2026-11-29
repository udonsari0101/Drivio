using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Drivio.ShellExtension.Interop;

// The COM interfaces the extension implements. Pointers to interfaces it only consumes are passed as nint
// and called through their vtables (ComCalls), so that no run-time marshalling is involved.

/// <summary>IClassFactory.</summary>
[GeneratedComInterface]
[Guid("00000001-0000-0000-C000-000000000046")]
internal partial interface IClassFactory
{
    [PreserveSig]
    int CreateInstance(nint outer, in Guid iid, out nint instance);

    [PreserveSig]
    int LockServer(int doLock);
}

/// <summary>IShellExtInit.</summary>
[GeneratedComInterface]
[Guid("000214E8-0000-0000-C000-000000000046")]
internal partial interface IShellExtInit
{
    [PreserveSig]
    int Initialize(nint folderIdList, nint dataObject, nint progIdKey);
}

/// <summary>IContextMenu.</summary>
[GeneratedComInterface]
[Guid("000214E4-0000-0000-C000-000000000046")]
internal partial interface IContextMenu
{
    [PreserveSig]
    int QueryContextMenu(nint menu, uint indexMenu, uint firstCommand, uint lastCommand, uint flags);

    [PreserveSig]
    int InvokeCommand(nint commandInfo);

    [PreserveSig]
    int GetCommandString(nuint command, uint type, nint reserved, nint name, uint maxLength);
}

/// <summary>IContextMenu2.</summary>
[GeneratedComInterface]
[Guid("000214F4-0000-0000-C000-000000000046")]
internal partial interface IContextMenu2 : IContextMenu
{
    [PreserveSig]
    int HandleMenuMsg(uint message, nint wParam, nint lParam);
}

/// <summary>IContextMenu3.</summary>
[GeneratedComInterface]
[Guid("BCFCE0A0-EC17-11D0-8D10-00A0C90F2719")]
internal partial interface IContextMenu3 : IContextMenu2
{
    [PreserveSig]
    int HandleMenuMsg2(uint message, nint wParam, nint lParam, nint result);
}

/// <summary>IObjectWithSite.</summary>
[GeneratedComInterface]
[Guid("FC4801A3-2BA9-11CF-A229-00AA003D7352")]
internal partial interface IObjectWithSite
{
    [PreserveSig]
    int SetSite(nint site);

    [PreserveSig]
    int GetSite(in Guid iid, out nint site);
}

/// <summary>IExplorerCommand: a command of the modern context menu.</summary>
[GeneratedComInterface]
[Guid("A08CE4D0-FA25-44AB-B57C-C7B1C323E0B9")]
internal partial interface IExplorerCommand
{
    [PreserveSig]
    int GetTitle(nint items, out nint name);

    [PreserveSig]
    int GetIcon(nint items, out nint icon);

    [PreserveSig]
    int GetToolTip(nint items, out nint toolTip);

    [PreserveSig]
    int GetCanonicalName(out Guid name);

    [PreserveSig]
    int GetState(nint items, int okToBeSlow, out uint state);

    [PreserveSig]
    int Invoke(nint items, nint bindContext);

    [PreserveSig]
    int GetFlags(out uint flags);

    [PreserveSig]
    int EnumSubCommands(out nint enumerator);
}

/// <summary>IEnumExplorerCommand.</summary>
[GeneratedComInterface]
[Guid("A88826F8-186F-4987-AADE-EA0CEF8FBFE8")]
internal partial interface IEnumExplorerCommand
{
    [PreserveSig]
    int Next(uint count, nint commands, nint fetched);

    [PreserveSig]
    int Skip(uint count);

    [PreserveSig]
    int Reset();

    [PreserveSig]
    int Clone(out nint enumerator);
}

/// <summary>Calls on interfaces the extension consumes, through their vtables.</summary>
internal static unsafe class ComCalls
{
    public static readonly Guid IID_IUnknown = new("00000000-0000-0000-C000-000000000046");
    public static readonly Guid IID_IShellItem = new("43826D1E-E718-42EE-BC55-A1E261C37BFE");
    public static readonly Guid IID_IFileDialog = new("42F85136-DB7E-439C-85F1-E4075D135FC8");
    public static readonly Guid CLSID_FileSaveDialog = new("C0B4E2F3-BA21-4773-8DBA-335EC946EB8B");
    public static readonly Guid CLSID_FileOpenDialog = new("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7");
    public static readonly Guid CLSID_ProgressDialog = new("F8383852-FCD3-11D1-A6B9-006097DF5BD4");
    public static readonly Guid IID_IOperationsProgressDialog = new("0C9FB851-E5C9-43EB-A370-F0677B13874C");
    public static readonly Guid IID_IExplorerCommand = new("A08CE4D0-FA25-44AB-B57C-C7B1C323E0B9");
    public static readonly Guid IID_IEnumExplorerCommand = new("A88826F8-186F-4987-AADE-EA0CEF8FBFE8");
    public static readonly Guid IID_IContextMenu = new("000214E4-0000-0000-C000-000000000046");
    public static readonly Guid IID_IShellExtInit = new("000214E8-0000-0000-C000-000000000046");
    public static readonly Guid IID_IClassFactory = new("00000001-0000-0000-C000-000000000046");

    private static void** Vtable(nint instance) => *(void***)instance;

    /// <summary>IUnknown::Release.</summary>
    public static void Release(nint instance)
    {
        if (instance != 0)
        {
            ((delegate* unmanaged[Stdcall]<nint, uint>)Vtable(instance)[2])(instance);
        }
    }

    /// <summary>IDataObject::GetData.</summary>
    public static int GetData(nint dataObject, Win32.FORMATETC* format, Win32.STGMEDIUM* medium) =>
        ((delegate* unmanaged[Stdcall]<nint, Win32.FORMATETC*, Win32.STGMEDIUM*, int>)Vtable(dataObject)[3])(dataObject, format, medium);

    /// <summary>IShellItemArray::GetCount.</summary>
    public static int GetCount(nint items, out uint count)
    {
        uint value = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint*, int>)Vtable(items)[7])(items, &value);
        count = value;
        return hr;
    }

    /// <summary>IShellItemArray::GetItemAt.</summary>
    public static int GetItemAt(nint items, uint index, out nint item)
    {
        nint value = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Vtable(items)[8])(items, index, &value);
        item = value;
        return hr;
    }

    /// <summary>IShellItem::GetDisplayName with SIGDN_FILESYSPATH: the item's file-system path, or <see langword="null"/>.</summary>
    public static string? GetFileSystemPath(nint item)
    {
        nint name = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Vtable(item)[5])(item, Win32.SIGDN_FILESYSPATH, &name);
        if (hr < 0 || name == 0)
        {
            return null;
        }

        try
        {
            return new string((char*)name);
        }
        finally
        {
            Win32.CoTaskMemFree(name);
        }
    }

    /// <summary>The file-system paths of the items of an IShellItemArray.</summary>
    public static List<string> PathsOf(nint items)
    {
        var paths = new List<string>();
        if (items == 0 || GetCount(items, out uint count) < 0)
        {
            return paths;
        }

        for (uint index = 0; index < count; index++)
        {
            if (GetItemAt(items, index, out nint item) < 0 || item == 0)
            {
                continue;
            }

            try
            {
                if (GetFileSystemPath(item) is { } path)
                {
                    paths.Add(path);
                }
            }
            finally
            {
                Release(item);
            }
        }

        return paths;
    }

    /// <summary>Calls a method of a COM object by vtable slot with no argument besides the object.</summary>
    public static int Call(nint instance, int slot) =>
        ((delegate* unmanaged[Stdcall]<nint, int>)Vtable(instance)[slot])(instance);

    /// <summary>Calls a method with one pointer-sized argument.</summary>
    public static int Call(nint instance, int slot, nint argument) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, int>)Vtable(instance)[slot])(instance, argument);

    /// <summary>Calls a method with one 32-bit argument.</summary>
    public static int Call(nint instance, int slot, uint argument) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, int>)Vtable(instance)[slot])(instance, argument);

    /// <summary>Calls a method with two arguments.</summary>
    public static int Call(nint instance, int slot, nint first, uint second) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, int>)Vtable(instance)[slot])(instance, first, second);

    /// <summary>Calls a method with three pointer-sized arguments.</summary>
    public static int Call(nint instance, int slot, nint first, nint second, nint third) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, nint, nint, int>)Vtable(instance)[slot])(instance, first, second, third);

    /// <summary>Calls a method with one output pointer.</summary>
    public static int CallOut(nint instance, int slot, out nint result)
    {
        nint value = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)Vtable(instance)[slot])(instance, &value);
        result = value;
        return hr;
    }

    /// <summary>Calls a method with one output 32-bit value.</summary>
    public static int CallOut(nint instance, int slot, out uint result)
    {
        uint value = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint*, int>)Vtable(instance)[slot])(instance, &value);
        result = value;
        return hr;
    }

    /// <summary>Calls a method with six 64-bit arguments (IOperationsProgressDialog::UpdateProgress).</summary>
    public static int Call(nint instance, int slot, ulong a, ulong b, ulong c, ulong d, ulong e, ulong f) =>
        ((delegate* unmanaged[Stdcall]<nint, ulong, ulong, ulong, ulong, ulong, ulong, int>)Vtable(instance)[slot])(instance, a, b, c, d, e, f);
}
